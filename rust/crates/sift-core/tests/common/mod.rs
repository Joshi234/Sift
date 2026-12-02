#![allow(dead_code)]

use parking_lot::Mutex;
use sift_core::engine::{Config, Engine, UpdateRequest};
use sift_core::filters::FileFilter;
use sift_core::hit::FileResult;
use sift_core::search::{SearchParams, Summary};
use sift_core::QuerySpec;
use std::path::Path;
use std::sync::atomic::AtomicBool;
use std::sync::Arc;

pub fn write(root: &Path, rel: &str, content: &[u8]) {
    let p = root.join(rel);
    std::fs::create_dir_all(p.parent().unwrap()).unwrap();
    std::fs::write(p, content).unwrap();
}

pub fn cfg(cache: &Path) -> Config {
    Config {
        cache_dir: cache.to_path_buf(),
        threads: 4,
        preload: false,
        memory_limit: 256 << 20,
        ..Config::default()
    }
}

pub fn engine(cache: &Path) -> Arc<Engine> {
    Engine::new(cfg(cache))
}

pub fn params(q: &str, case: bool, word: bool, regex: bool) -> SearchParams {
    SearchParams {
        spec: QuerySpec {
            query: q.into(),
            case,
            word,
            regex,
        },
        filter: FileFilter::new("", ""),
        max_per_file: 1000,
        max_total: 50_000,
    }
}

pub fn lit(q: &str) -> SearchParams {
    params(q, false, false, false)
}

pub struct Out {
    pub files: Vec<FileResult>,
    pub summary: Summary,
    pub update: Option<UpdateRequest>,
}

/// Search without applying the follow-up update.
pub fn search_only(e: &Arc<Engine>, root: &Path, p: &SearchParams) -> Out {
    let out = Mutex::new(Vec::new());
    let cancel = AtomicBool::new(false);
    let (summary, update) = e
        .search(root.to_str().unwrap(), p, &cancel, &|b| {
            out.lock().extend(b)
        })
        .expect("search");
    let mut files = out.into_inner();
    files.sort_by(|a, b| a.path.cmp(&b.path));
    Out {
        files,
        summary,
        update,
    }
}

/// Search, then run the update the way the server does.
pub fn search(e: &Arc<Engine>, root: &Path, p: &SearchParams) -> Out {
    let o = search_only(e, root, p);
    if let Some(u) = &o.update {
        e.update(u, &|_, _| {}, &AtomicBool::new(false))
            .expect("update");
    }
    o
}

pub fn open(e: &Arc<Engine>, root: &Path) -> sift_core::engine::IndexInfo {
    e.open_folder(
        root.to_str().unwrap(),
        &FileFilter::new("", ""),
        &|_, _| {},
        &AtomicBool::new(false),
    )
    .expect("open_folder")
    .expect("cache enabled")
}

/// `rel/path:line` style names of the files in the result, relative to root.
pub fn names(root: &Path, o: &Out) -> Vec<String> {
    let base = sift_core::cache_dir::absolute_root(root.to_str().unwrap());
    o.files
        .iter()
        .map(|f| {
            f.path
                .strip_prefix(&base)
                .unwrap_or(&f.path)
                .trim_start_matches(['/', '\\'])
                .replace('\\', "/")
        })
        .collect()
}

pub fn index_files(cache: &Path) -> Vec<std::path::PathBuf> {
    sift_core::cache_dir::list_index_files(cache)
        .into_iter()
        .map(|f| f.path)
        .collect()
}
