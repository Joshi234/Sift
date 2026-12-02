//! One search: walk, freshness check against the index, plan, parallel scan of
//! candidate chunks (index) and of changed/new files (disk), limits, batching.

use crate::cache::ChunkCache;
use crate::decode::{decode, is_utf16};
use crate::error::{Error, Result};
use crate::filters::FileFilter;
use crate::hit::{format_hit, FileResult};
use crate::index::{Index, FILE_BINARY};
use crate::matcher::{Matcher, QuerySpec, Scratch};
use crate::plan;
use crate::postings::BitSet;
use crate::walk::{walk, WalkEntry};
use rayon::prelude::*;
use std::path::PathBuf;
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::Arc;
use std::time::{Duration, Instant};

/// What to search and how to name the results.
#[derive(Clone, Debug)]
pub struct Target {
    /// Folder the index (if any) is keyed on; relative paths are relative to it.
    pub cache_root: PathBuf,
    /// `/`-separated folder below `cache_root` to search (empty = all of it).
    pub sub: String,
    /// The folder as the user wrote it; result paths start with this.
    pub display_root: String,
}

impl Target {
    pub fn plain(root: &str) -> Target {
        Target {
            cache_root: PathBuf::from(root),
            sub: String::new(),
            display_root: root.to_string(),
        }
    }
}

#[derive(Clone, Debug)]
pub struct SearchParams {
    pub spec: QuerySpec,
    pub filter: FileFilter,
    pub max_per_file: usize,
    pub max_total: usize,
}

#[derive(Clone, Debug, Default)]
pub struct Summary {
    /// Files with at least one match.
    pub files: u64,
    /// Total matches (all counted, also past the limits).
    pub matches: u64,
    pub lines_sent: u64,
    /// "index" | "scan" | "disk"
    pub plan: &'static str,
    pub candidates: u64,
    pub total_chunks: u64,
    pub cancelled: bool,
    pub elapsed_ms: f64,
    /// Relative paths of files that were new or changed compared to the index.
    pub stale: Vec<String>,
    /// Indexed files in scope that no longer exist (or no longer pass the filter).
    pub missing: u64,
    /// Files found by the walk.
    pub walked: u64,
    /// Files read from disk during this search.
    pub disk_files: u64,
}

pub struct Ctx<'a> {
    pub index: Option<&'a Index>,
    pub cache: Option<&'a ChunkCache>,
}

enum Task {
    Index { file: u32, chunks: Vec<u32> },
    Disk { entry: usize },
}

struct Acc {
    cap: usize,
    matches: u64,
    truncated: bool,
    hits: Vec<crate::hit::Hit>,
}

impl Acc {
    fn new(cap: usize) -> Acc {
        Acc {
            cap,
            matches: 0,
            truncated: false,
            hits: Vec::new(),
        }
    }
}

struct Worker<'a> {
    scratch: Scratch,
    buf: Vec<u8>,
    reader: Option<crate::index::ChunkReader<'a>>,
    tx: crossbeam_channel::Sender<FileResult>,
}

struct Shared<'a> {
    matcher: &'a Matcher,
    params: &'a SearchParams,
    ctx: &'a Ctx<'a>,
    target: &'a Target,
    entries: &'a [WalkEntry],
    remaining: AtomicU64,
    matches: AtomicU64,
    files: AtomicU64,
    lines_sent: AtomicU64,
    disk_files: AtomicU64,
    cancel: &'a AtomicBool,
}

impl Shared<'_> {
    fn display_path(&self, rel: &str) -> String {
        let r = if self.target.sub.is_empty() {
            rel
        } else {
            rel.get(self.target.sub.len() + 1..).unwrap_or(rel)
        };
        let mut s = String::with_capacity(self.target.display_root.len() + r.len() + 1);
        s.push_str(&self.target.display_root);
        if !s.ends_with('/') && !s.ends_with('\\') {
            s.push(std::path::MAIN_SEPARATOR);
        }
        if std::path::MAIN_SEPARATOR == '\\' {
            s.push_str(&r.replace('/', "\\"));
        } else {
            s.push_str(r);
        }
        s
    }

    fn cap(&self) -> usize {
        let rem = self.remaining.load(Ordering::Relaxed) as usize;
        self.params.max_per_file.min(rem)
    }

    /// Take up to `want` lines from the global budget.
    fn reserve(&self, want: usize) -> usize {
        let mut cur = self.remaining.load(Ordering::Relaxed);
        loop {
            let take = (want as u64).min(cur);
            match self.remaining.compare_exchange_weak(
                cur,
                cur - take,
                Ordering::Relaxed,
                Ordering::Relaxed,
            ) {
                Ok(_) => return take as usize,
                Err(c) => cur = c,
            }
        }
    }

    fn finish(&self, w: &Worker<'_>, rel: &str, mut acc: Acc) {
        if acc.matches == 0 {
            return;
        }
        let want = acc.hits.len();
        let got = self.reserve(want);
        if got < want {
            acc.hits.truncate(got);
            acc.truncated = true;
        }
        self.matches.fetch_add(acc.matches, Ordering::Relaxed);
        self.files.fetch_add(1, Ordering::Relaxed);
        self.lines_sent.fetch_add(got as u64, Ordering::Relaxed);
        let _ = w.tx.send(FileResult {
            path: self.display_path(rel),
            matches: acc.matches,
            truncated: acc.truncated,
            hits: acc.hits,
        });
    }

    fn scan_text(&self, w: &mut Worker<'_>, text: &str, first_line: u32, acc: &mut Acc) {
        self.matcher
            .scan(text, first_line, &mut w.scratch, &mut |lm| {
                acc.matches += lm.count;
                if acc.hits.len() < acc.cap {
                    acc.hits.push(format_hit(lm.line, lm.line_no, lm.spans));
                } else {
                    acc.truncated = true;
                }
            });
    }

    fn run_task(&self, w: &mut Worker<'_>, task: &Task) {
        if self.cancel.load(Ordering::Relaxed) {
            return;
        }
        match task {
            Task::Disk { entry } => {
                let e = &self.entries[*entry];
                let path = self.target.cache_root.join(&e.rel);
                let Ok(data) = std::fs::read(&path) else {
                    return;
                };
                self.disk_files.fetch_add(1, Ordering::Relaxed);
                if !is_utf16(&data) {
                    if let Some(rf) = self.matcher.raw_prefilter() {
                        if !rf.may_match(&data, &mut w.scratch) {
                            return;
                        }
                    }
                }
                let Some(text) = decode(&data) else { return };
                let mut acc = Acc::new(self.cap());
                self.scan_text(w, &text, 0, &mut acc);
                self.finish(w, &e.rel, acc);
            }
            Task::Index { file, chunks } => {
                let Some(index) = self.ctx.index else { return };
                let rec = index.file_rec(*file as usize);
                let rel = index.file_name_of(&rec).to_string();
                let mut acc = Acc::new(self.cap());
                for &cid in chunks {
                    if self.cancel.load(Ordering::Relaxed) {
                        return;
                    }
                    let crec = index.chunk_rec(cid as usize);
                    let holder: Arc<Vec<u8>>;
                    let bytes: &[u8] = match self.ctx.cache {
                        Some(c) => match c.get(index.uid, cid) {
                            Some(a) => {
                                holder = a;
                                &holder
                            }
                            None => {
                                let Some(r) = w.reader.as_mut() else { return };
                                if r.read(cid as usize, &mut w.buf).is_err() {
                                    continue;
                                }
                                holder = Arc::new(std::mem::take(&mut w.buf));
                                c.put(index.uid, cid, holder.clone());
                                &holder
                            }
                        },
                        None => {
                            let Some(r) = w.reader.as_mut() else { return };
                            if r.read(cid as usize, &mut w.buf).is_err() {
                                continue;
                            }
                            &w.buf
                        }
                    };
                    match std::str::from_utf8(bytes) {
                        Ok(t) => {
                            // `bytes` borrows `w.buf` or `holder`; scan needs `w` mutably,
                            // so copy the borrow's pointer out through a raw slice-free path.
                            let t: &str = t;
                            let mut scratch = std::mem::take(&mut w.scratch);
                            self.matcher
                                .scan(t, crec.first_line, &mut scratch, &mut |lm| {
                                    acc.matches += lm.count;
                                    if acc.hits.len() < acc.cap {
                                        acc.hits.push(format_hit(lm.line, lm.line_no, lm.spans));
                                    } else {
                                        acc.truncated = true;
                                    }
                                });
                            w.scratch = scratch;
                        }
                        Err(_) => {
                            let owned = String::from_utf8_lossy(bytes).into_owned();
                            self.scan_text(w, &owned, crec.first_line, &mut acc);
                        }
                    }
                }
                self.finish(w, &rel, acc);
            }
        }
    }
}

/// Run a search. `on_files` receives batches (about every 20 ms or 200 files).
pub fn run(
    target: &Target,
    params: &SearchParams,
    ctx: &Ctx<'_>,
    cancel: &AtomicBool,
    on_files: &(dyn Fn(Vec<FileResult>) + Sync),
) -> Result<Summary> {
    let t0 = Instant::now();
    let matcher = Matcher::new(&params.spec)?;
    let needs = plan::needs(&params.spec)?;

    let trace = std::env::var_os("SIFT_TRACE").is_some();
    let entries = walk(&target.cache_root, &target.sub, &params.filter, cancel);
    if trace {
        eprintln!(
            "trace: walk {:.1} ms ({} files)",
            t0.elapsed().as_secs_f64() * 1000.0,
            entries.len()
        );
    }
    let mut summary = Summary {
        walked: entries.len() as u64,
        plan: "disk",
        ..Default::default()
    };

    // Freshness and planning.
    let mut tasks: Vec<Task> = Vec::new();
    let mut disk_entries: Vec<usize> = Vec::new();
    if let Some(index) = ctx.index {
        let n_files = index.n_files();
        let mut fresh = vec![false; n_files];
        let mut walked = vec![false; n_files];
        for (i, e) in entries.iter().enumerate() {
            match index.find_file(&e.rel) {
                Some(fid) => {
                    walked[fid] = true;
                    let rec = index.file_rec(fid);
                    if rec.size == e.size && rec.mtime_ns == e.mtime_ns {
                        fresh[fid] = true;
                    } else {
                        disk_entries.push(i);
                        summary.stale.push(e.rel.clone());
                    }
                }
                None => {
                    disk_entries.push(i);
                    summary.stale.push(e.rel.clone());
                }
            }
        }
        // Indexed files in scope that were not walked: deleted (or filtered out
        // by a skip rule that was added since).
        let prefix = if target.sub.is_empty() {
            String::new()
        } else {
            format!("{}/", target.sub)
        };
        let mut i = index.lower_bound_file(&prefix);
        while i < n_files {
            let rec = index.file_rec(i);
            let name = index.file_name_of(&rec);
            if !name.starts_with(&prefix) {
                break;
            }
            if !walked[i] && params.filter.accepts_rel_path(name, rec.size) {
                summary.missing += 1;
            }
            i += 1;
        }

        summary.total_chunks = index.n_chunks() as u64;
        if trace {
            eprintln!(
                "trace: freshness {:.1} ms",
                t0.elapsed().as_secs_f64() * 1000.0
            );
        }
        let cand: Option<BitSet> = plan::candidates(index, &needs);
        if trace {
            eprintln!("trace: plan {:.1} ms", t0.elapsed().as_secs_f64() * 1000.0);
        }
        summary.plan = if cand.is_some() { "index" } else { "scan" };
        let mut per_file: Vec<(u32, Vec<u32>)> = Vec::new();
        let mut push = |fid: u32, cid: u32| match per_file.last_mut() {
            Some((f, v)) if *f == fid => v.push(cid),
            _ => per_file.push((fid, vec![cid])),
        };
        let mut n_cand = 0u64;
        match &cand {
            Some(bits) => {
                for cid in bits.iter_ones() {
                    let fid = index.chunk_rec(cid).file_id;
                    if (fid as usize) < n_files && fresh[fid as usize] {
                        push(fid, cid as u32);
                        n_cand += 1;
                    }
                }
            }
            None => {
                for fid in 0..n_files {
                    if !fresh[fid] {
                        continue;
                    }
                    let rec = index.file_rec(fid);
                    if rec.flags & FILE_BINARY != 0 {
                        continue;
                    }
                    for cid in rec.first_chunk..rec.first_chunk + rec.n_chunks {
                        push(fid as u32, cid);
                        n_cand += 1;
                    }
                }
            }
        }
        summary.candidates = n_cand;
        tasks.extend(
            per_file
                .into_iter()
                .map(|(file, chunks)| Task::Index { file, chunks }),
        );
    } else {
        disk_entries.extend(0..entries.len());
    }
    tasks.extend(disk_entries.iter().map(|&entry| Task::Disk { entry }));
    if trace {
        eprintln!(
            "trace: tasks ready {:.1} ms ({} tasks)",
            t0.elapsed().as_secs_f64() * 1000.0,
            tasks.len()
        );
    }

    let shared = Shared {
        matcher: &matcher,
        params,
        ctx,
        target,
        entries: &entries,
        remaining: AtomicU64::new(params.max_total as u64),
        matches: AtomicU64::new(0),
        files: AtomicU64::new(0),
        lines_sent: AtomicU64::new(0),
        disk_files: AtomicU64::new(0),
        cancel,
    };

    let (tx, rx) = crossbeam_channel::unbounded::<FileResult>();
    std::thread::scope(|s| {
        let collector = s.spawn(move || {
            let tick = Duration::from_millis(20);
            let mut batch: Vec<FileResult> = Vec::new();
            let mut since = Instant::now();
            loop {
                match rx.recv_timeout(tick) {
                    Ok(r) => {
                        if batch.is_empty() {
                            since = Instant::now();
                        }
                        batch.push(r);
                        if batch.len() >= 200 || since.elapsed() >= tick {
                            on_files(std::mem::take(&mut batch));
                        }
                    }
                    Err(crossbeam_channel::RecvTimeoutError::Timeout) => {
                        if !batch.is_empty() {
                            on_files(std::mem::take(&mut batch));
                        }
                    }
                    Err(crossbeam_channel::RecvTimeoutError::Disconnected) => {
                        if !batch.is_empty() {
                            on_files(std::mem::take(&mut batch));
                        }
                        break;
                    }
                }
            }
        });
        tasks.par_iter().for_each_init(
            || Worker {
                scratch: Scratch::default(),
                buf: Vec::new(),
                reader: ctx.index.and_then(|i| i.reader().ok()),
                tx: tx.clone(),
            },
            |w, t| shared.run_task(w, t),
        );
        drop(tx);
        let _ = collector.join();
    });

    summary.files = shared.files.load(Ordering::Relaxed);
    summary.matches = shared.matches.load(Ordering::Relaxed);
    summary.lines_sent = shared.lines_sent.load(Ordering::Relaxed);
    summary.disk_files = shared.disk_files.load(Ordering::Relaxed);
    summary.cancelled = cancel.load(Ordering::Relaxed);
    summary.elapsed_ms = t0.elapsed().as_secs_f64() * 1000.0;
    if summary.plan == "disk" {
        summary.candidates = entries.len() as u64;
    }
    Ok(summary)
}

/// Convenience: run a search and collect all results (sorted by path).
pub fn run_collect(
    target: &Target,
    params: &SearchParams,
    ctx: &Ctx<'_>,
) -> Result<(Vec<FileResult>, Summary)> {
    let out = parking_lot::Mutex::new(Vec::new());
    let cancel = AtomicBool::new(false);
    let s = run(target, params, ctx, &cancel, &|b| out.lock().extend(b))?;
    let mut v = out.into_inner();
    v.sort_by(|a, b| a.path.cmp(&b.path));
    Ok((v, s))
}

#[allow(dead_code)]
fn _assert_error_is_send(_: Error) {}
