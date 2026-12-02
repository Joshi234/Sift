//! The stateful engine: per-root indexes, the decompressed-chunk cache, search,
//! incremental index updates, preloading. Everything the server and the CLI use.
//!
//! Caching rules (docs/DESIGN.md, "Caching and memory"):
//! * everything read from disk ends up in the root's index, which is persisted;
//! * an ancestor root that is already cached serves searches of its sub-folders;
//! * changed files (size/mtime) are re-read for the search and then updated;
//!   new files are added after the search that found them; deleted files drop out;
//! * `open_folder` maps the index and loads decompressed chunks into RAM up to
//!   the memory limit (files passing the current filter first).

use crate::cache::ChunkCache;
use crate::cache_dir::{
    self, absolute_root, default_cache_dir, index_path, relative_under, root_hash, root_key,
};
use crate::chunk::CHUNK_TARGET;
use crate::error::{Error, Result};
use crate::filters::FileFilter;
use crate::hit::FileResult;
use crate::index::format::{Header, IndexMeta, HEADER_LEN};
use crate::index::{self, BuildFile, BuildOptions, BuildStats, Index, Source};
use crate::search::{self, Ctx, SearchParams, Summary, Target};
use crate::walk::walk;
use parking_lot::{Mutex, RwLock};
use std::io::{Read, Seek, SeekFrom};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::Arc;
use std::time::{Duration, Instant};

#[derive(Clone, Debug)]
pub struct Config {
    pub cache_enabled: bool,
    /// Load decompressed chunks into memory when a folder is opened.
    pub preload: bool,
    /// Keep indexes on disk between sessions (false = memory only).
    pub persist: bool,
    pub cache_dir: PathBuf,
    pub disk_limit: u64,
    pub memory_limit: u64,
    /// 0 = one per core.
    pub threads: usize,
    pub zstd_level: i32,
    pub chunk_target: usize,
}

impl Default for Config {
    fn default() -> Self {
        Config {
            cache_enabled: true,
            preload: true,
            persist: true,
            cache_dir: default_cache_dir(),
            disk_limit: 1 << 30,
            memory_limit: 2048 << 20,
            threads: 0,
            zstd_level: 3,
            chunk_target: CHUNK_TARGET,
        }
    }
}

/// Per-root state.
pub struct RootState {
    pub key: String,
    /// Absolute native path of the root.
    pub abs: String,
    pub path: PathBuf,
    index: RwLock<Option<Arc<Index>>>,
    build: Mutex<()>,
    building: AtomicBool,
    pending: Mutex<Option<(String, FileFilter)>>,
    preload_gen: AtomicU64,
    loading: AtomicBool,
    preloaded_chunks: AtomicU64,
}

impl RootState {
    pub fn index(&self) -> Option<Arc<Index>> {
        self.index.read().clone()
    }
    pub fn is_building(&self) -> bool {
        self.building.load(Ordering::Relaxed)
    }
    pub fn is_loading(&self) -> bool {
        self.loading.load(Ordering::Relaxed)
    }
    pub fn preloaded_chunks(&self) -> u64 {
        self.preloaded_chunks.load(Ordering::Relaxed)
    }
}

/// A root resolved for a user-given folder.
pub struct Resolved {
    pub state: Arc<RootState>,
    /// Folder below the cached root (`/`-separated, may be empty).
    pub sub: String,
    pub display_root: String,
}

/// Why/what to refresh after a search.
#[derive(Clone)]
pub struct UpdateRequest {
    pub state: Arc<RootState>,
    pub sub: String,
    pub filter: FileFilter,
}

#[derive(Clone, Debug, Default)]
pub struct IndexInfo {
    pub files: u64,
    pub raw_bytes: u64,
    pub disk_bytes: u64,
    pub tokens: u64,
    pub chunks: u64,
    pub elapsed_ms: u64,
    /// True if this call (re)built the index.
    pub rebuilt: bool,
}

#[derive(Clone, Debug)]
pub struct Status {
    pub root: String,
    pub indexed: bool,
    pub files: u64,
    pub raw_bytes: u64,
    pub disk_bytes: u64,
    pub memory_bytes: u64,
    pub disk_usage_bytes: u64,
    pub building: bool,
    pub loading: bool,
}

pub struct Engine {
    cfg: RwLock<Config>,
    pool: RwLock<Arc<rayon::ThreadPool>>,
    preload_pool: Arc<rayon::ThreadPool>,
    roots: Mutex<Vec<Arc<RootState>>>,
    pub cache: Arc<ChunkCache>,
}

fn make_pool(threads: usize) -> Arc<rayon::ThreadPool> {
    Arc::new(
        rayon::ThreadPoolBuilder::new()
            .num_threads(threads)
            .thread_name(|i| format!("sift-{i}"))
            .build()
            .expect("thread pool"),
    )
}

fn read_meta(path: &Path) -> Option<IndexMeta> {
    let mut f = std::fs::File::open(path).ok()?;
    let mut hb = [0u8; HEADER_LEN];
    f.read_exact(&mut hb).ok()?;
    let h = Header::decode(&hb).ok()?;
    let (off, len) = h.sections[index::format::Sec::Meta as usize];
    if len > 16 << 20 {
        return None;
    }
    f.seek(SeekFrom::Start(off)).ok()?;
    let mut buf = vec![0u8; len as usize];
    f.read_exact(&mut buf).ok()?;
    serde_json::from_slice(&buf).ok()
}

impl Engine {
    pub fn new(cfg: Config) -> Arc<Engine> {
        let pool = make_pool(cfg.threads);
        let cores = std::thread::available_parallelism().map_or(4, |n| n.get());
        let preload_pool = make_pool((cores / 4).max(2));
        let cache = Arc::new(ChunkCache::new(cfg.memory_limit as usize));
        Arc::new(Engine {
            cfg: RwLock::new(cfg),
            pool: RwLock::new(pool),
            preload_pool,
            roots: Mutex::new(Vec::new()),
            cache,
        })
    }

    pub fn config(&self) -> Config {
        self.cfg.read().clone()
    }

    /// Change settings. Thread count and memory budget apply immediately.
    pub fn configure(&self, f: impl FnOnce(&mut Config)) {
        let (old_threads, new) = {
            let mut c = self.cfg.write();
            let old = c.threads;
            f(&mut c);
            (old, c.clone())
        };
        if new.threads != old_threads {
            *self.pool.write() = make_pool(new.threads);
        }
        self.cache.set_budget(new.memory_limit as usize);
        if !new.cache_enabled {
            // Nothing is read from the cache any more; free the memory.
            self.cache.clear();
        }
    }

    pub fn pool(&self) -> Arc<rayon::ThreadPool> {
        self.pool.read().clone()
    }

    fn get_or_create(&self, key: &str, abs: &str) -> Arc<RootState> {
        let mut roots = self.roots.lock();
        if let Some(r) = roots.iter().find(|r| r.key == key) {
            return r.clone();
        }
        let dir = self.cfg.read().cache_dir.clone();
        let st = Arc::new(RootState {
            key: key.to_string(),
            abs: abs.to_string(),
            path: index_path(&dir, key),
            index: RwLock::new(None),
            build: Mutex::new(()),
            building: AtomicBool::new(false),
            pending: Mutex::new(None),
            preload_gen: AtomicU64::new(0),
            loading: AtomicBool::new(false),
            preloaded_chunks: AtomicU64::new(0),
        });
        roots.push(st.clone());
        st
    }

    /// Find the root whose cache serves `root`: a known ancestor (or the folder
    /// itself), else an ancestor that has an index file on disk, else a new root.
    pub fn resolve(&self, root: &str) -> Resolved {
        let key = root_key(root);
        let abs = absolute_root(root);
        let cfg = self.config();
        let mut best: Option<(Arc<RootState>, String)> = None;
        {
            let roots = self.roots.lock();
            for r in roots.iter() {
                // Only roots that actually hold (or may soon hold) an index.
                if let Some(rel) = relative_under(&r.key, &key, &abs) {
                    if best.as_ref().is_none_or(|(b, _)| r.key.len() > b.key.len()) {
                        best = Some((r.clone(), rel));
                    }
                }
            }
        }
        if cfg.cache_enabled && cfg.persist {
            let mut disk_best: Option<(String, String, usize)> = None; // (meta root abs, rel, key len)
            for f in cache_dir::list_index_files(&cfg.cache_dir) {
                let Some(meta) = read_meta(&f.path) else {
                    continue;
                };
                let mkey = root_key(&meta.root);
                if let Some(rel) = relative_under(&mkey, &key, &abs) {
                    if disk_best.as_ref().is_none_or(|(_, _, l)| mkey.len() > *l)
                        && best.as_ref().is_none_or(|(b, _)| mkey.len() > b.key.len())
                    {
                        disk_best = Some((meta.root.clone(), rel, mkey.len()));
                    }
                }
            }
            if let Some((mroot, rel, _)) = disk_best {
                let mkey = root_key(&mroot);
                best = Some((self.get_or_create(&mkey, &absolute_root(&mroot)), rel));
            }
        }
        match best {
            Some((state, sub)) => Resolved {
                state,
                sub,
                display_root: abs,
            },
            None => Resolved {
                state: self.get_or_create(&key, &abs),
                sub: String::new(),
                display_root: abs,
            },
        }
    }

    /// Map the root's index file if it is not mapped yet.
    pub fn ensure_loaded(&self, st: &Arc<RootState>) -> Option<Arc<Index>> {
        if let Some(i) = st.index() {
            return Some(i);
        }
        let cfg = self.config();
        if !cfg.persist || !st.path.exists() {
            return None;
        }
        let mut g = st.index.write();
        if let Some(i) = g.as_ref() {
            return Some(i.clone());
        }
        match Index::open(&st.path) {
            Ok(ix) if root_key(&ix.meta.root) == st.key => {
                cache_dir::touch(&st.path);
                let a = Arc::new(ix);
                *g = Some(a.clone());
                Some(a)
            }
            Ok(_) => None, // hash collision: someone else's index
            Err(_) => {
                // damaged or from another version: drop it, it will be rebuilt
                let _ = std::fs::remove_file(&st.path);
                None
            }
        }
    }

    /// Run a search. Returns the summary and, if the cache should be refreshed
    /// (changed/new/deleted files, or no index yet), the update to run.
    pub fn search(
        &self,
        root: &str,
        params: &SearchParams,
        cancel: &AtomicBool,
        on_files: &(dyn Fn(Vec<FileResult>) + Sync),
    ) -> Result<(Summary, Option<UpdateRequest>)> {
        // Fail on bad queries before touching the disk.
        crate::matcher::Matcher::new(&params.spec)?;
        let cfg = self.config();
        let res = self.resolve(root);
        if !Path::new(&res.state.abs).is_dir() {
            return Err(Error::Io(std::io::Error::new(
                std::io::ErrorKind::NotFound,
                format!("folder not found: {root}"),
            )));
        }
        let index = if cfg.cache_enabled {
            self.ensure_loaded(&res.state)
        } else {
            None
        };
        let target = Target {
            cache_root: PathBuf::from(&res.state.abs),
            sub: res.sub.clone(),
            display_root: res.display_root.clone(),
        };
        let ctx = Ctx {
            index: index.as_deref(),
            cache: if cfg.cache_enabled {
                Some(&*self.cache)
            } else {
                None
            },
        };
        let pool = self.pool();
        let summary = pool.install(|| search::run(&target, params, &ctx, cancel, on_files))?;
        let want_update = cfg.cache_enabled
            && !summary.cancelled
            && (index.is_none() || !summary.stale.is_empty() || summary.missing > 0);
        let upd = want_update.then(|| UpdateRequest {
            state: res.state.clone(),
            sub: res.sub,
            filter: params.filter.clone(),
        });
        Ok((summary, upd))
    }

    fn build_options(&self, st: &RootState) -> BuildOptions {
        let c = self.config();
        BuildOptions {
            chunk_target: c.chunk_target,
            zstd_level: c.zstd_level,
            root_hash: root_hash(&st.key),
            ..Default::default()
        }
    }

    /// Bring the root's index up to date with the disk: re-read changed files,
    /// add new ones, drop deleted ones (scope: `sub`, all of the root if empty),
    /// reusing unchanged files' text from the old index. Builds the index if
    /// there is none. Returns `Ok(None)` if nothing had to change or another
    /// update is running (it will pick this request up afterwards).
    pub fn update(
        self: &Arc<Self>,
        req: &UpdateRequest,
        progress: &(dyn Fn(u64, u64) + Sync),
        cancel: &AtomicBool,
    ) -> Result<Option<IndexInfo>> {
        let st = &req.state;
        let Some(guard) = st.build.try_lock() else {
            let mut p = st.pending.lock();
            *p = Some(match p.take() {
                Some((sub, f)) => (
                    if sub == req.sub { sub } else { String::new() },
                    f.union(&req.filter),
                ),
                None => (req.sub.clone(), req.filter.clone()),
            });
            return Ok(None);
        };
        st.building.store(true, Ordering::Relaxed);
        let mut result = Ok(None);
        let mut cur = (req.sub.clone(), req.filter.clone());
        loop {
            let r = self.update_locked(st, &cur.0, &cur.1, progress, cancel);
            let failed = r.is_err();
            // keep the most informative result
            if !matches!((&result, &r), (Ok(Some(_)), Ok(None))) {
                result = r;
            }
            if failed || cancel.load(Ordering::Relaxed) {
                break;
            }
            match st.pending.lock().take() {
                Some(p) => cur = p,
                None => break,
            }
        }
        st.building.store(false, Ordering::Relaxed);
        drop(guard);
        result
    }

    fn update_locked(
        self: &Arc<Self>,
        st: &Arc<RootState>,
        sub: &str,
        filter: &FileFilter,
        progress: &(dyn Fn(u64, u64) + Sync),
        cancel: &AtomicBool,
    ) -> Result<Option<IndexInfo>> {
        let t0 = Instant::now();
        let cfg = self.config();
        let old = st.index().or_else(|| self.ensure_loaded(st));
        let filter = match &old {
            Some(o) => o.meta.filter.union(filter),
            None => filter.clone(),
        };
        let root_path = PathBuf::from(&st.abs);
        let pool = self.pool();
        let (entries, files, unchanged) = pool.install(|| {
            let entries = walk(&root_path, sub, &filter, cancel);
            let mut files: Vec<BuildFile> = Vec::with_capacity(entries.len());
            let mut reused = 0usize;
            for e in &entries {
                let src = match old
                    .as_ref()
                    .and_then(|o| o.find_file(&e.rel).map(|f| (o, f)))
                {
                    Some((o, fid)) => {
                        let rec = o.file_rec(fid);
                        if rec.size == e.size && rec.mtime_ns == e.mtime_ns {
                            reused += 1;
                            Source::Old(fid as u32)
                        } else {
                            Source::Disk(root_path.join(&e.rel))
                        }
                    }
                    None => Source::Disk(root_path.join(&e.rel)),
                };
                files.push(BuildFile {
                    rel: e.rel.clone(),
                    size: e.size,
                    mtime_ns: e.mtime_ns,
                    source: src,
                });
            }
            // Files outside the scope are carried over untouched.
            let mut carried = 0usize;
            if let (Some(o), false) = (old.as_ref(), sub.is_empty()) {
                let prefix = format!("{sub}/");
                for fid in 0..o.n_files() {
                    let rec = o.file_rec(fid);
                    let name = o.file_name_of(&rec);
                    if !name.starts_with(&prefix) {
                        files.push(BuildFile {
                            rel: name.to_string(),
                            size: rec.size,
                            mtime_ns: rec.mtime_ns,
                            source: Source::Old(fid as u32),
                        });
                        carried += 1;
                    }
                }
            }
            let all_old = files.iter().all(|f| matches!(f.source, Source::Old(_)));
            let unchanged = old.as_ref().is_some_and(|o| {
                all_old
                    && files.len() == o.n_files()
                    && filter == o.meta.filter
                    && reused + carried == files.len()
            });
            (entries, files, unchanged)
        });
        let _ = entries;
        if cancel.load(Ordering::Relaxed) {
            return Ok(None);
        }
        if unchanged {
            if let Some(o) = &old {
                return Ok(Some(info_of(o, t0, false)));
            }
        }
        // A folder that became empty/unreadable and has no index: nothing to save.
        let opts = self.build_options(st);
        let root_str = st.abs.clone();
        let new_index: Index;
        if cfg.persist {
            let (tmp, _stats) = pool.install(|| {
                index::build_to_temp(
                    &st.path,
                    &root_str,
                    &filter,
                    files,
                    old.as_deref(),
                    &opts,
                    progress,
                    cancel,
                )
            })?;
            new_index = self.install_temp(st, old, &tmp)?;
        } else {
            let (bytes, _stats) = pool.install(|| {
                index::build_to_vec(
                    &root_str,
                    &filter,
                    files,
                    old.as_deref(),
                    &opts,
                    progress,
                    cancel,
                )
            })?;
            let ix = Index::from_vec(bytes)?;
            self.swap_in_memory(st, old);
            new_index = ix;
        }
        let a = Arc::new(new_index);
        let info = info_of(&a, t0, true);
        *st.index.write() = Some(a);
        if cfg.persist {
            cache_dir::enforce_disk_limit(&cfg.cache_dir, cfg.disk_limit, Some(&st.path));
        }
        if cfg.preload {
            self.start_preload(st, &filter);
        }
        Ok(Some(info))
    }

    /// Replace the persisted index: unmap the old one (Windows cannot replace a
    /// mapped file), move the new file into place and map it.
    fn install_temp(
        &self,
        st: &Arc<RootState>,
        old: Option<Arc<Index>>,
        tmp: &Path,
    ) -> Result<Index> {
        st.preload_gen.fetch_add(1, Ordering::Relaxed);
        let taken = st.index.write().take();
        drop(old);
        if let Some(mut a) = taken {
            let uid = a.uid;
            let start = Instant::now();
            loop {
                match Arc::try_unwrap(a) {
                    Ok(ix) => {
                        drop(ix);
                        break;
                    }
                    Err(back) => {
                        a = back;
                        if start.elapsed() > Duration::from_secs(20) {
                            *st.index.write() = Some(a);
                            let _ = std::fs::remove_file(tmp);
                            return Err(Error::Other("index is busy".into()));
                        }
                        std::thread::sleep(Duration::from_millis(5));
                    }
                }
            }
            self.cache.purge(uid);
        }
        if let Err(e) = index::commit(tmp, &st.path) {
            // keep working with whatever is on disk
            if let Ok(ix) = Index::open(&st.path) {
                *st.index.write() = Some(Arc::new(ix));
            }
            return Err(e);
        }
        let mut ix = Index::open(&st.path)?;
        ix.path = Some(st.path.clone());
        Ok(ix)
    }

    fn swap_in_memory(&self, st: &Arc<RootState>, old: Option<Arc<Index>>) {
        st.preload_gen.fetch_add(1, Ordering::Relaxed);
        let taken = st.index.write().take();
        drop(old);
        if let Some(a) = taken {
            self.cache.purge(a.uid);
        }
    }

    /// Open a folder: map its index (building it if needed, reading the files
    /// into memory as it goes), start loading chunks into RAM and make sure the
    /// index is current. Returns the index info for `index_ready`.
    pub fn open_folder(
        self: &Arc<Self>,
        root: &str,
        filter: &FileFilter,
        progress: &(dyn Fn(u64, u64) + Sync),
        cancel: &AtomicBool,
    ) -> Result<Option<IndexInfo>> {
        let cfg = self.config();
        if !cfg.cache_enabled {
            return Ok(None);
        }
        let res = self.resolve(root);
        if !Path::new(&res.state.abs).is_dir() {
            return Err(Error::Io(std::io::Error::new(
                std::io::ErrorKind::NotFound,
                format!("folder not found: {root}"),
            )));
        }
        let st = res.state.clone();
        if self.ensure_loaded(&st).is_some() && cfg.preload {
            self.start_preload(&st, filter);
        }
        let req = UpdateRequest {
            state: st.clone(),
            sub: res.sub,
            filter: filter.clone(),
        };
        match self.update(&req, progress, cancel)? {
            Some(info) => Ok(Some(info)),
            None => Ok(st.index().map(|i| info_of(&i, Instant::now(), false))),
        }
    }

    /// Load decompressed chunks into the memory cache, files passing `filter`
    /// first, until the memory limit is reached. Runs on a background thread.
    pub fn start_preload(self: &Arc<Self>, st: &Arc<RootState>, filter: &FileFilter) {
        let gen = st.preload_gen.fetch_add(1, Ordering::Relaxed) + 1;
        let Some(index) = st.index() else { return };
        let me = self.clone();
        let st = st.clone();
        let filter = filter.clone();
        st.loading.store(true, Ordering::Relaxed);
        std::thread::Builder::new()
            .name("sift-preload".into())
            .spawn(move || {
                me.preload_now(&st, &index, &filter, gen);
                if st.preload_gen.load(Ordering::Relaxed) == gen {
                    st.loading.store(false, Ordering::Relaxed);
                }
            })
            .ok();
    }

    /// Load chunks into the memory cache on the calling thread (a newer call or
    /// an index replacement cancels it).
    pub fn preload_blocking(&self, st: &Arc<RootState>, filter: &FileFilter) {
        let gen = st.preload_gen.fetch_add(1, Ordering::Relaxed) + 1;
        let Some(index) = st.index() else { return };
        self.preload_now(st, &index, filter, gen);
    }

    /// The blocking part of [`start_preload`].
    pub fn preload_now(
        &self,
        st: &Arc<RootState>,
        index: &Arc<Index>,
        filter: &FileFilter,
        gen: u64,
    ) {
        use rayon::prelude::*;
        let mut first: Vec<u32> = Vec::new();
        let mut rest: Vec<u32> = Vec::new();
        for fid in 0..index.n_files() {
            let rec = index.file_rec(fid);
            let wanted = filter.accepts_rel_path(index.file_name_of(&rec), rec.size);
            let list = if wanted { &mut first } else { &mut rest };
            list.extend(rec.first_chunk..rec.first_chunk + rec.n_chunks);
        }
        let stop = AtomicBool::new(false);
        let uid = index.uid;
        let cache = &self.cache;
        let counter = &st.preloaded_chunks;
        counter.store(0, Ordering::Relaxed);
        for list in [first, rest] {
            self.preload_pool.install(|| {
                list.par_iter().for_each_init(
                    || (index.reader().ok(), Vec::<u8>::new()),
                    |(reader, buf), &cid| {
                        if stop.load(Ordering::Relaxed)
                            || st.preload_gen.load(Ordering::Relaxed) != gen
                        {
                            return;
                        }
                        if cache.contains(uid, cid) {
                            return;
                        }
                        let Some(r) = reader.as_mut() else { return };
                        if r.read(cid as usize, buf).is_err() {
                            return;
                        }
                        if cache.put_if_room(uid, cid, Arc::new(std::mem::take(buf))) {
                            counter.fetch_add(1, Ordering::Relaxed);
                        } else {
                            stop.store(true, Ordering::Relaxed);
                        }
                    },
                );
            });
            if stop.load(Ordering::Relaxed) {
                break;
            }
        }
    }

    pub fn status(&self, root: Option<&str>) -> Status {
        let cfg = self.config();
        let state = match root {
            Some(r) => Some(self.resolve(r).state),
            None => self.roots.lock().last().cloned(),
        };
        let usage = cache_dir::disk_usage(&cfg.cache_dir);
        match state {
            Some(st) => {
                let ix = st.index();
                Status {
                    root: root.map(str::to_string).unwrap_or_else(|| st.abs.clone()),
                    indexed: ix.is_some(),
                    files: ix.as_ref().map_or(0, |i| i.n_files() as u64),
                    raw_bytes: ix.as_ref().map_or(0, |i| i.raw_bytes()),
                    disk_bytes: ix.as_ref().map_or(0, |i| i.disk_bytes()),
                    memory_bytes: self.cache.bytes() as u64,
                    disk_usage_bytes: usage,
                    building: st.is_building(),
                    loading: st.is_loading(),
                }
            }
            None => Status {
                root: root.unwrap_or("").to_string(),
                indexed: false,
                files: 0,
                raw_bytes: 0,
                disk_bytes: 0,
                memory_bytes: self.cache.bytes() as u64,
                disk_usage_bytes: usage,
                building: false,
                loading: false,
            },
        }
    }

    /// Unmap every index and drop the memory cache (files stay on disk).
    pub fn forget_roots(&self) {
        let roots: Vec<Arc<RootState>> = std::mem::take(&mut *self.roots.lock());
        for st in roots {
            st.preload_gen.fetch_add(1, Ordering::Relaxed);
            drop(st.index.write().take());
        }
        self.cache.clear();
    }

    /// Forget everything: unmap indexes, free memory, delete the index files.
    pub fn clear_cache(&self) {
        let roots: Vec<Arc<RootState>> = std::mem::take(&mut *self.roots.lock());
        for st in roots {
            st.preload_gen.fetch_add(1, Ordering::Relaxed);
            let taken = st.index.write().take();
            if let Some(mut a) = taken {
                let start = Instant::now();
                loop {
                    match Arc::try_unwrap(a) {
                        Ok(_) => break,
                        Err(back) => {
                            a = back;
                            if start.elapsed() > Duration::from_secs(10) {
                                break;
                            }
                            std::thread::sleep(Duration::from_millis(5));
                        }
                    }
                }
            }
        }
        self.cache.clear();
        let dir = self.config().cache_dir;
        for f in cache_dir::list_index_files(&dir) {
            let _ = std::fs::remove_file(&f.path);
        }
    }
}

fn info_of(ix: &Index, t0: Instant, rebuilt: bool) -> IndexInfo {
    IndexInfo {
        files: ix.n_files() as u64,
        raw_bytes: ix.raw_bytes(),
        disk_bytes: ix.disk_bytes(),
        tokens: ix.n_tokens() as u64,
        chunks: ix.n_chunks() as u64,
        elapsed_ms: t0.elapsed().as_millis() as u64,
        rebuilt,
    }
}

#[allow(dead_code)]
pub(crate) fn _unused(_: BuildStats) {}
