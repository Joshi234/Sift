//! Building an index: read/decode files, chunk, tokenise, rank the dictionary by
//! frequency, encode postings, compress chunks with a trained zstd dictionary,
//! write one file.

use super::format::*;
use super::read::{ChunkReader, Index};
use crate::chunk::{split_chunks, CHUNK_TARGET};
use crate::decode::decode;
use crate::error::{Error, Result};
use crate::filters::FileFilter;
use crate::postings::encode_postings;
use crate::tokenize::{for_each_token, lowercase_into, MAX_TOKEN};
use hashbrown::{HashMap, HashSet};
use parking_lot::Mutex;
use rayon::prelude::*;
use rustc_hash::{FxBuildHasher, FxHasher};
use serde::Serialize;
use std::hash::Hasher;
use std::io::Write;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::time::Instant;
use zstd::bulk::Compressor;
use zstd::dict::EncoderDictionary;

#[derive(Clone, Debug)]
pub struct BuildOptions {
    pub chunk_target: usize,
    pub zstd_level: i32,
    pub dict_size: usize,
    pub max_sample_bytes: usize,
    /// Hash stored in the header (hash of the normalised root).
    pub root_hash: u64,
}

impl Default for BuildOptions {
    fn default() -> Self {
        BuildOptions {
            chunk_target: CHUNK_TARGET,
            zstd_level: 3,
            dict_size: 112_640,
            max_sample_bytes: 8 << 20,
            root_hash: 0,
        }
    }
}

/// Where a file's text comes from.
#[derive(Clone, Debug)]
pub enum Source {
    /// Read from disk.
    Disk(PathBuf),
    /// Reuse the text of this file in the old index (unchanged file).
    Old(u32),
}

#[derive(Clone, Debug)]
pub struct BuildFile {
    /// Relative path, `/`-separated.
    pub rel: String,
    pub size: u64,
    pub mtime_ns: i64,
    pub source: Source,
}

#[derive(Clone, Debug, Default, Serialize)]
pub struct BuildStats {
    pub files: u64,
    pub binary_files: u64,
    pub reused_files: u64,
    pub chunks: u64,
    pub tokens: u64,
    pub raw_bytes: u64,
    pub disk_bytes: u64,
    pub dict_bytes: u64,
    pub elapsed_ms: u64,
}

// ---------------------------------------------------------------------------
// Token interner (sharded so that workers rarely contend)
// ---------------------------------------------------------------------------

const NSHARD: usize = 64;

#[derive(Default)]
struct Shard {
    map: HashMap<Box<[u8]>, u32, FxBuildHasher>,
    df: Vec<u32>,
}

struct Interner {
    shards: Vec<Mutex<Shard>>,
}

impl Interner {
    fn new() -> Interner {
        Interner {
            shards: (0..NSHARD).map(|_| Mutex::new(Shard::default())).collect(),
        }
    }
}

#[inline]
fn shard_of(tok: &[u8]) -> usize {
    let mut h = FxHasher::default();
    h.write(tok);
    ((h.finish() >> 24) & (NSHARD as u64 - 1)) as usize
}

/// Tokenise a chunk: distinct lowercased tokens interned into the shared
/// dictionary (document frequency counted). Returns packed temp ids and
/// whether the chunk has a token longer than `MAX_TOKEN`.
fn index_chunk(
    interner: &Interner,
    lower: &mut Vec<u8>,
    buckets: &mut [Vec<(u32, u32)>],
    text: &[u8],
) -> (Vec<u32>, bool) {
    lowercase_into(text, lower);
    let lower: &[u8] = lower;
    let base = lower.as_ptr() as usize;
    let mut set: HashSet<&[u8], FxBuildHasher> =
        HashSet::with_capacity_and_hasher(text.len() / 24 + 16, FxBuildHasher);
    let mut long = false;
    for_each_token(lower, |t| {
        if t.len() > MAX_TOKEN {
            long = true;
        } else {
            set.insert(t);
        }
    });
    for b in buckets.iter_mut() {
        b.clear();
    }
    for t in &set {
        buckets[shard_of(t)].push(((t.as_ptr() as usize - base) as u32, t.len() as u32));
    }
    let mut toks = Vec::with_capacity(set.len());
    for (si, b) in buckets.iter().enumerate() {
        if b.is_empty() {
            continue;
        }
        let mut guard = interner.shards[si].lock();
        let Shard { map, df } = &mut *guard;
        for &(o, l) in b {
            let tok = &lower[o as usize..(o + l) as usize];
            let local = match map.get(tok) {
                Some(&id) => {
                    df[id as usize] += 1;
                    id
                }
                None => {
                    let id = df.len() as u32;
                    df.push(1);
                    map.insert(tok.into(), id);
                    id
                }
            };
            toks.push((local << 6) | si as u32);
        }
    }
    (toks, long)
}

// ---------------------------------------------------------------------------
// Per-file work
// ---------------------------------------------------------------------------

struct ChunkBuilt {
    byte_off: u64,
    first_line: u32,
    raw_len: u32,
    flags: u32,
    frame: Vec<u8>,
    toks: Vec<u32>,
}

struct FileBuilt {
    rel: String,
    size: u64,
    mtime_ns: i64,
    flags: u32,
    text_len: u64,
    reused: bool,
    chunks: Vec<ChunkBuilt>,
}

struct Worker<'a> {
    lower: Vec<u8>,
    buf: Vec<u8>,
    comp: Vec<u8>,
    buckets: Vec<Vec<(u32, u32)>>,
    compressor: Compressor<'a>,
    reader: Option<ChunkReader<'a>>,
}

struct Shared<'a> {
    interner: Interner,
    old: Option<&'a Index>,
    reuse_frames: bool,
    opts: &'a BuildOptions,
    cancel: &'a AtomicBool,
}

impl Worker<'_> {
    fn compress(&mut self, data: &[u8]) -> Result<Vec<u8>> {
        self.comp.clear();
        self.comp
            .reserve(zstd::zstd_safe::compress_bound(data.len()));
        self.compressor.compress_to_buffer(data, &mut self.comp)?;
        Ok(self.comp.clone())
    }
}

fn binary_record(f: &BuildFile) -> FileBuilt {
    FileBuilt {
        rel: f.rel.clone(),
        size: f.size,
        mtime_ns: f.mtime_ns,
        flags: FILE_BINARY,
        text_len: 0,
        reused: false,
        chunks: Vec::new(),
    }
}

fn process_file(sh: &Shared<'_>, w: &mut Worker<'_>, f: &BuildFile) -> Result<FileBuilt> {
    if sh.cancel.load(Ordering::Relaxed) {
        return Err(Error::Other("cancelled".into()));
    }
    match &f.source {
        Source::Disk(path) => {
            let Ok(data) = std::fs::read(path) else {
                return Ok(binary_record(f));
            };
            let Some(text) = decode(&data) else {
                return Ok(binary_record(f));
            };
            let bytes = text.as_bytes();
            let mut chunks = Vec::new();
            for span in split_chunks(bytes, sh.opts.chunk_target) {
                let piece = &bytes[span.start..span.end];
                let (toks, long) = index_chunk(&sh.interner, &mut w.lower, &mut w.buckets, piece);
                let frame = w.compress(piece)?;
                chunks.push(ChunkBuilt {
                    byte_off: span.start as u64,
                    first_line: span.first_line,
                    raw_len: piece.len() as u32,
                    flags: if long { CHUNK_LONG } else { 0 },
                    frame,
                    toks,
                });
            }
            Ok(FileBuilt {
                rel: f.rel.clone(),
                size: f.size,
                mtime_ns: f.mtime_ns,
                flags: 0,
                text_len: bytes.len() as u64,
                reused: false,
                chunks,
            })
        }
        Source::Old(fid) => {
            let old = sh.old.ok_or_else(|| Error::Other("no old index".into()))?;
            let rec = old.file_rec(*fid as usize);
            if rec.flags & FILE_BINARY != 0 {
                return Ok(FileBuilt {
                    reused: true,
                    ..binary_record(f)
                });
            }
            let mut chunks = Vec::with_capacity(rec.n_chunks as usize);
            for cid in rec.first_chunk..rec.first_chunk + rec.n_chunks {
                let mut buf = std::mem::take(&mut w.buf);
                let crec = w
                    .reader
                    .as_mut()
                    .ok_or_else(|| Error::Other("no reader".into()))?
                    .read(cid as usize, &mut buf)?;
                let (toks, long) = index_chunk(&sh.interner, &mut w.lower, &mut w.buckets, &buf);
                let frame = if sh.reuse_frames {
                    old.chunk_frame(&crec)?.to_vec()
                } else {
                    w.compress(&buf)?
                };
                w.buf = buf;
                chunks.push(ChunkBuilt {
                    byte_off: crec.byte_off,
                    first_line: crec.first_line,
                    raw_len: crec.raw_len,
                    flags: if long { CHUNK_LONG } else { 0 },
                    frame,
                    toks,
                });
            }
            Ok(FileBuilt {
                rel: f.rel.clone(),
                size: f.size,
                mtime_ns: f.mtime_ns,
                flags: 0,
                text_len: rec.text_len,
                reused: true,
                chunks,
            })
        }
    }
}

// ---------------------------------------------------------------------------
// Dictionary training
// ---------------------------------------------------------------------------

fn train_dictionary(files: &[BuildFile], opts: &BuildOptions) -> Vec<u8> {
    let disk: Vec<&BuildFile> = files
        .iter()
        .filter(|f| matches!(f.source, Source::Disk(_)))
        .collect();
    if disk.is_empty() || opts.dict_size == 0 {
        return Vec::new();
    }
    let step = (disk.len() / 400).max(1);
    let picked: Vec<&BuildFile> = disk.iter().step_by(step).copied().collect();
    let target = opts.chunk_target;
    let per_file: Vec<Vec<Vec<u8>>> = picked
        .par_iter()
        .map(|f| {
            let Source::Disk(p) = &f.source else {
                return Vec::new();
            };
            let Ok(data) = std::fs::read(p) else {
                return Vec::new();
            };
            let Some(text) = decode(&data) else {
                return Vec::new();
            };
            let spans = split_chunks(text.as_bytes(), target);
            let mut out = Vec::new();
            if let Some(s) = spans.first() {
                out.push(text.as_bytes()[s.start..s.end].to_vec());
            }
            if spans.len() > 2 {
                let s = &spans[spans.len() / 2];
                out.push(text.as_bytes()[s.start..s.end].to_vec());
            }
            out
        })
        .collect();
    let mut samples: Vec<Vec<u8>> = Vec::new();
    let mut total = 0usize;
    for s in per_file.into_iter().flatten() {
        if total + s.len() > opts.max_sample_bytes {
            break;
        }
        total += s.len();
        samples.push(s);
    }
    if total < 16 * 1024 || samples.len() < 8 {
        return Vec::new();
    }
    let size = opts.dict_size.min((total / 16).max(4096));
    zstd::dict::from_samples(&samples, size).unwrap_or_default()
}

// ---------------------------------------------------------------------------
// The build
// ---------------------------------------------------------------------------

fn align8(n: u64) -> u64 {
    (n + 7) & !7
}

struct CountingWriter<'a, W: Write> {
    inner: &'a mut W,
    pos: u64,
}

impl<W: Write> CountingWriter<'_, W> {
    fn write_all(&mut self, b: &[u8]) -> std::io::Result<()> {
        self.inner.write_all(b)?;
        self.pos += b.len() as u64;
        Ok(())
    }
    fn pad_to(&mut self, target: u64) -> std::io::Result<()> {
        while self.pos < target {
            let n = ((target - self.pos) as usize).min(64);
            self.write_all(&[0u8; 64][..n])?;
        }
        Ok(())
    }
}

/// Build an index and write it to `out`.
///
/// `files` may be in any order (they are sorted by `rel`; duplicates removed).
/// Files with `Source::Old(i)` take their text from `old` (which must be given).
pub fn build_to_writer<W: Write>(
    root: &str,
    filter: &FileFilter,
    mut files: Vec<BuildFile>,
    old: Option<&Index>,
    opts: &BuildOptions,
    out: &mut W,
    progress: &(dyn Fn(u64, u64) + Sync),
    cancel: &AtomicBool,
) -> Result<BuildStats> {
    let t0 = Instant::now();
    files.sort_unstable_by(|a, b| a.rel.cmp(&b.rel));
    files.dedup_by(|a, b| a.rel == b.rel);
    let n_old = files
        .iter()
        .filter(|f| matches!(f.source, Source::Old(_)))
        .count();
    if n_old > 0 && old.is_none() {
        return Err(Error::Other("Source::Old needs an old index".into()));
    }

    // Dictionary: keep the old one when most of the data is reused.
    let dict: Vec<u8> = match old {
        Some(o) if n_old * 2 >= files.len() && n_old > 0 => o.dict_bytes().to_vec(),
        _ => train_dictionary(&files, opts),
    };
    let reuse_frames = old.is_some_and(|o| o.dict_bytes() == dict.as_slice());
    let enc_dict = if dict.is_empty() {
        None
    } else {
        Some(EncoderDictionary::copy(&dict, opts.zstd_level))
    };

    let shared = Shared {
        interner: Interner::new(),
        old,
        reuse_frames,
        opts,
        cancel,
    };
    let total = files.len() as u64;
    let done = AtomicU64::new(0);

    // Phase A: read, decode, chunk, tokenise, compress (parallel, file order kept).
    let built: Vec<FileBuilt> = files
        .par_iter()
        .map_init(
            || {
                let mut compressor = match &enc_dict {
                    Some(d) => Compressor::with_prepared_dictionary(d).expect("zstd compressor"),
                    None => Compressor::new(opts.zstd_level).expect("zstd compressor"),
                };
                let _ = compressor.include_dictid(false);
                let _ = compressor.include_contentsize(false);
                Worker {
                    lower: Vec::new(),
                    buf: Vec::new(),
                    comp: Vec::new(),
                    buckets: vec![Vec::new(); NSHARD],
                    compressor,
                    reader: old.and_then(|o| o.reader().ok()),
                }
            },
            |w, f| {
                let r = process_file(&shared, w, f);
                let d = done.fetch_add(1, Ordering::Relaxed) + 1;
                progress(d, total);
                r
            },
        )
        .collect::<Result<Vec<_>>>()?;
    drop(files);

    // Phase B: rank tokens by frequency.
    let mut entries: Vec<(Box<[u8]>, u32, u32)> = Vec::new();
    let mut remap: Vec<Vec<u32>> = Vec::with_capacity(NSHARD);
    for (si, sh) in shared.interner.shards.into_iter().enumerate() {
        let Shard { map, df } = sh.into_inner();
        remap.push(vec![0; df.len()]);
        entries.reserve(map.len());
        for (k, local) in map {
            entries.push((k, df[local as usize], (local << 6) | si as u32));
        }
    }
    entries.par_sort_unstable_by(|a, b| b.1.cmp(&a.1).then_with(|| a.0.cmp(&b.0)));
    for (rank, e) in entries.iter().enumerate() {
        remap[(e.2 & 63) as usize][(e.2 >> 6) as usize] = rank as u32;
    }
    let n_tokens = entries.len();

    // Phase C: postings (counting sort by token rank, chunk ids ascending).
    let n_chunks: usize = built.iter().map(|f| f.chunks.len()).sum();
    let mut starts: Vec<usize> = Vec::with_capacity(n_tokens + 1);
    let mut acc = 0usize;
    for e in &entries {
        starts.push(acc);
        acc += e.1 as usize;
    }
    starts.push(acc);
    let mut flat = vec![0u32; acc];
    let mut fill = vec![0u32; n_tokens];
    let mut long_chunks: Vec<u32> = Vec::new();
    let mut built = built;
    let mut gid = 0u32;
    for f in built.iter_mut() {
        for c in f.chunks.iter_mut() {
            if c.flags & CHUNK_LONG != 0 {
                long_chunks.push(gid);
            }
            for &p in &c.toks {
                let r = remap[(p & 63) as usize][(p >> 6) as usize] as usize;
                flat[starts[r] + fill[r] as usize] = gid;
                fill[r] += 1;
            }
            c.toks = Vec::new();
            gid += 1;
        }
    }
    drop(remap);
    drop(fill);

    const BATCH: usize = 4096;
    let ranges: Vec<(usize, usize)> = (0..n_tokens)
        .step_by(BATCH)
        .map(|s| (s, (s + BATCH).min(n_tokens)))
        .collect();
    let encoded: Vec<(Vec<u8>, Vec<(u32, bool)>)> = ranges
        .par_iter()
        .map(|&(a, b)| {
            let mut data = Vec::new();
            let mut lens = Vec::with_capacity(b - a);
            for t in a..b {
                let before = data.len();
                let bm = encode_postings(&flat[starts[t]..starts[t + 1]], n_chunks, &mut data);
                lens.push(((data.len() - before) as u32, bm));
            }
            (data, lens)
        })
        .collect();
    drop(flat);
    let mut post_data: Vec<u8> = Vec::new();
    let mut post_offsets: Vec<u8> = Vec::with_capacity((n_tokens + 1) * 8);
    for (data, lens) in &encoded {
        let mut local = 0usize;
        for &(len, bm) in lens {
            let off = (post_data.len() + local) as u64;
            post_offsets.extend_from_slice(&(off | (u64::from(bm) << 63)).to_le_bytes());
            local += len as usize;
        }
        post_data.extend_from_slice(data);
    }
    post_offsets.extend_from_slice(&(post_data.len() as u64).to_le_bytes());
    drop(encoded);

    // Phase D: dictionary blob, offsets and FST.
    let mut tok_blob: Vec<u8> =
        Vec::with_capacity(entries.iter().map(|e| e.0.len() + 1).sum::<usize>() + 1);
    let mut tok_offsets: Vec<u8> = Vec::with_capacity((n_tokens + 1) * 4);
    tok_blob.push(0);
    for e in &entries {
        tok_offsets.extend_from_slice(&(tok_blob.len() as u32).to_le_bytes());
        tok_blob.extend_from_slice(&e.0);
        tok_blob.push(0);
    }
    tok_offsets.extend_from_slice(&(tok_blob.len() as u32).to_le_bytes());
    let mut order: Vec<u32> = (0..n_tokens as u32).collect();
    order.par_sort_unstable_by(|&a, &b| entries[a as usize].0.cmp(&entries[b as usize].0));
    let mut fb = fst::MapBuilder::memory();
    for &r in &order {
        fb.insert(&entries[r as usize].0, u64::from(r))
            .map_err(|e| Error::Other(format!("fst: {e}")))?;
    }
    let fst_bytes = fb
        .into_inner()
        .map_err(|e| Error::Other(format!("fst: {e}")))?;
    drop(order);
    drop(entries);

    // Phase E: tables.
    let mut names: Vec<u8> = Vec::new();
    let mut file_tab: Vec<u8> = Vec::with_capacity(built.len() * FILE_REC);
    let mut chunk_tab: Vec<u8> = Vec::with_capacity(n_chunks * CHUNK_REC);
    let mut comp_off = 0u64;
    let mut gid = 0u32;
    let mut raw_bytes = 0u64;
    let mut stats = BuildStats {
        files: built.len() as u64,
        ..Default::default()
    };
    for (fid, f) in built.iter().enumerate() {
        let rec = FileRec {
            name_off: names.len() as u32,
            name_len: f.rel.len() as u32,
            size: f.size,
            mtime_ns: f.mtime_ns,
            first_chunk: gid,
            n_chunks: f.chunks.len() as u32,
            text_len: f.text_len,
            flags: f.flags,
        };
        names.extend_from_slice(f.rel.as_bytes());
        rec.encode(&mut file_tab);
        raw_bytes += f.text_len;
        if f.flags & FILE_BINARY != 0 {
            stats.binary_files += 1;
        }
        if f.reused {
            stats.reused_files += 1;
        }
        for c in &f.chunks {
            ChunkRec {
                file_id: fid as u32,
                flags: c.flags,
                first_line: c.first_line,
                raw_len: c.raw_len,
                byte_off: c.byte_off,
                comp_off,
                comp_len: c.frame.len() as u32,
            }
            .encode(&mut chunk_tab);
            comp_off += c.frame.len() as u64;
            gid += 1;
        }
    }
    let meta = serde_json::to_vec(&IndexMeta {
        root: root.to_string(),
        filter: filter.clone(),
        builder: format!("sift-core {}", env!("CARGO_PKG_VERSION")),
    })
    .map_err(|e| Error::Other(e.to_string()))?;
    let long_bytes: Vec<u8> = long_chunks.iter().flat_map(|c| c.to_le_bytes()).collect();

    let bodies: [&[u8]; N_SECTIONS - 1] = [
        &meta,
        &file_tab,
        &names,
        &chunk_tab,
        &tok_offsets,
        &tok_blob,
        &fst_bytes,
        &post_offsets,
        &post_data,
        &long_bytes,
        &dict,
    ];
    let mut sections = [(0u64, 0u64); N_SECTIONS];
    let mut pos = HEADER_LEN as u64;
    for (i, b) in bodies.iter().enumerate() {
        let off = align8(pos);
        sections[i] = (off, b.len() as u64);
        pos = off + b.len() as u64;
    }
    let cd_off = align8(pos);
    sections[Sec::ChunkData as usize] = (cd_off, comp_off);
    pos = cd_off + comp_off;
    let trailer_off = align8(pos);
    let total_len = trailer_off + TRAILER_LEN as u64;

    let header = Header {
        version: VERSION,
        total_len,
        n_files: built.len() as u64,
        n_chunks: n_chunks as u64,
        n_tokens: n_tokens as u64,
        raw_bytes,
        chunk_target: opts.chunk_target as u32,
        zstd_level: opts.zstd_level,
        max_token: MAX_TOKEN as u32,
        root_hash: opts.root_hash,
        created: std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .map_or(0, |d| d.as_secs()),
        sections,
    };

    let mut w = CountingWriter { inner: out, pos: 0 };
    w.write_all(&header.encode())?;
    for (i, b) in bodies.iter().enumerate() {
        w.pad_to(sections[i].0)?;
        w.write_all(b)?;
    }
    w.pad_to(cd_off)?;
    for f in &built {
        for c in &f.chunks {
            w.write_all(&c.frame)?;
        }
    }
    w.pad_to(trailer_off)?;
    w.write_all(&total_len.to_le_bytes())?;
    w.write_all(END_MAGIC)?;
    debug_assert_eq!(w.pos, total_len);
    w.inner.flush()?;

    stats.chunks = n_chunks as u64;
    stats.tokens = n_tokens as u64;
    stats.raw_bytes = raw_bytes;
    stats.disk_bytes = total_len;
    stats.dict_bytes = dict.len() as u64;
    stats.elapsed_ms = t0.elapsed().as_millis() as u64;
    Ok(stats)
}

/// Build into memory.
#[allow(clippy::too_many_arguments)]
pub fn build_to_vec(
    root: &str,
    filter: &FileFilter,
    files: Vec<BuildFile>,
    old: Option<&Index>,
    opts: &BuildOptions,
    progress: &(dyn Fn(u64, u64) + Sync),
    cancel: &AtomicBool,
) -> Result<(Vec<u8>, BuildStats)> {
    let mut v = Vec::new();
    let stats = build_to_writer(root, filter, files, old, opts, &mut v, progress, cancel)?;
    Ok((v, stats))
}

/// Build into a temporary file next to `final_path`; the caller renames it into
/// place (after unmapping any old mapping of `final_path`) with [`commit`].
#[allow(clippy::too_many_arguments)]
pub fn build_to_temp(
    final_path: &Path,
    root: &str,
    filter: &FileFilter,
    files: Vec<BuildFile>,
    old: Option<&Index>,
    opts: &BuildOptions,
    progress: &(dyn Fn(u64, u64) + Sync),
    cancel: &AtomicBool,
) -> Result<(PathBuf, BuildStats)> {
    if let Some(dir) = final_path.parent() {
        std::fs::create_dir_all(dir)?;
    }
    static N: AtomicU64 = AtomicU64::new(0);
    let tmp = final_path.with_extension(format!(
        "tmp{}-{}",
        std::process::id(),
        N.fetch_add(1, Ordering::Relaxed)
    ));
    let res = (|| {
        let f = std::fs::File::create(&tmp)?;
        let mut bw = std::io::BufWriter::with_capacity(1 << 20, f);
        let stats = build_to_writer(root, filter, files, old, opts, &mut bw, progress, cancel)?;
        bw.flush()?;
        Ok::<_, Error>(stats)
    })();
    match res {
        Ok(stats) => Ok((tmp, stats)),
        Err(e) => {
            let _ = std::fs::remove_file(&tmp);
            Err(e)
        }
    }
}

/// Atomically move a finished temp file into place.
pub fn commit(tmp: &Path, final_path: &Path) -> Result<()> {
    std::fs::rename(tmp, final_path).map_err(|e| {
        let _ = std::fs::remove_file(tmp);
        Error::Io(e)
    })
}
