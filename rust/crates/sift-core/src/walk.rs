//! Parallel, pruned directory walk.
//!
//! Skipped folders are never entered, files are filtered by name and size using
//! the metadata `read_dir` already has (free on Windows). Symlinks are not
//! followed. Results are sorted by relative path (`/`-separated, byte order);
//! the same ordering is used by the index.

use crate::filters::FileFilter;
use parking_lot::Mutex;
use std::fs;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, Ordering};
use std::time::UNIX_EPOCH;

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct WalkEntry {
    /// Path relative to the walk's base root, `/`-separated.
    pub rel: String,
    pub size: u64,
    pub mtime_ns: i64,
}

struct Ctx<'a> {
    filter: &'a FileFilter,
    out: Mutex<Vec<Vec<WalkEntry>>>,
    cancel: &'a AtomicBool,
}

pub fn mtime_ns(md: &fs::Metadata) -> i64 {
    match md.modified() {
        Ok(t) => match t.duration_since(UNIX_EPOCH) {
            Ok(d) => i64::try_from(d.as_nanos()).unwrap_or(i64::MAX),
            Err(e) => -i64::try_from(e.duration().as_nanos()).unwrap_or(i64::MAX),
        },
        Err(_) => 0,
    }
}

fn visit<'s>(scope: &rayon::Scope<'s>, dir: PathBuf, prefix: String, ctx: &'s Ctx<'s>) {
    if ctx.cancel.load(Ordering::Relaxed) {
        return;
    }
    let Ok(rd) = fs::read_dir(&dir) else { return };
    let mut files = Vec::new();
    let mut subs: Vec<(PathBuf, String)> = Vec::new();
    for entry in rd.flatten() {
        let Ok(ft) = entry.file_type() else { continue };
        let name_os = entry.file_name();
        let name = name_os.to_string_lossy();
        if ft.is_dir() {
            if !ctx.filter.skips_dir(&name) {
                subs.push((entry.path(), format!("{prefix}{name}/")));
            }
            continue;
        }
        if !ft.is_file() || !ctx.filter.accepts_name(&name) {
            continue;
        }
        let Ok(md) = entry.metadata() else { continue };
        let size = md.len();
        if size == 0 || size > ctx.filter.max_size {
            continue;
        }
        files.push(WalkEntry {
            rel: format!("{prefix}{name}"),
            size,
            mtime_ns: mtime_ns(&md),
        });
    }
    if !files.is_empty() {
        ctx.out.lock().push(files);
    }
    for (p, pre) in subs {
        scope.spawn(move |s| visit(s, p, pre, ctx));
    }
}

/// Walk `base/sub` (`sub` is a `/`-separated relative folder or empty). Entries
/// carry paths relative to `base`.
pub fn walk(base: &Path, sub: &str, filter: &FileFilter, cancel: &AtomicBool) -> Vec<WalkEntry> {
    let ctx = Ctx {
        filter,
        out: Mutex::new(Vec::new()),
        cancel,
    };
    let (start, prefix) = if sub.is_empty() {
        (base.to_path_buf(), String::new())
    } else {
        let mut p = base.to_path_buf();
        for part in sub.split('/').filter(|s| !s.is_empty()) {
            p.push(part);
        }
        (p, format!("{}/", sub.trim_matches('/')))
    };
    rayon::scope(|s| {
        let ctx = &ctx;
        s.spawn(move |s| visit(s, start, prefix, ctx));
    });
    let mut all: Vec<WalkEntry> = ctx.out.into_inner().into_iter().flatten().collect();
    all.sort_unstable_by(|a, b| a.rel.cmp(&b.rel));
    all
}

#[cfg(test)]
mod tests {
    use super::*;

    fn write(root: &Path, rel: &str, content: &str) {
        let p = root.join(rel);
        fs::create_dir_all(p.parent().unwrap()).unwrap();
        fs::write(p, content).unwrap();
    }

    #[test]
    fn walk_filters_and_sorts() {
        let d = tempfile::tempdir().unwrap();
        let r = d.path();
        write(r, "b.rs", "x");
        write(r, "a/c.rs", "x");
        write(r, "a/d.png", "x");
        write(r, "node_modules/x.rs", "x");
        write(r, "empty.rs", "");
        write(r, "z/deep/deeper/f.rs", "x");
        let f = FileFilter::new("rs", "node_modules");
        let w = walk(r, "", &f, &AtomicBool::new(false));
        let names: Vec<_> = w.iter().map(|e| e.rel.as_str()).collect();
        assert_eq!(names, vec!["a/c.rs", "b.rs", "z/deep/deeper/f.rs"]);
        assert!(w.iter().all(|e| e.size == 1 && e.mtime_ns != 0));
    }

    #[test]
    fn walk_subfolder_keeps_base_relative_paths() {
        let d = tempfile::tempdir().unwrap();
        let r = d.path();
        write(r, "a/b/c.rs", "x");
        write(r, "a/x.rs", "x");
        write(r, "q.rs", "x");
        let f = FileFilter::new("rs", "");
        let w = walk(r, "a", &f, &AtomicBool::new(false));
        let names: Vec<_> = w.iter().map(|e| e.rel.as_str()).collect();
        assert_eq!(names, vec!["a/b/c.rs", "a/x.rs"]);
    }

    #[test]
    fn missing_root_is_empty() {
        let f = FileFilter::new("rs", "");
        let w = walk(
            Path::new("/definitely/not/here/xyz"),
            "",
            &f,
            &AtomicBool::new(false),
        );
        assert!(w.is_empty());
    }

    #[test]
    fn cancel_stops() {
        let d = tempfile::tempdir().unwrap();
        write(d.path(), "a.rs", "x");
        let f = FileFilter::new("rs", "");
        let w = walk(d.path(), "", &f, &AtomicBool::new(true));
        assert!(w.is_empty());
    }

    #[test]
    fn many_dirs() {
        let d = tempfile::tempdir().unwrap();
        for i in 0..50 {
            for j in 0..5 {
                write(d.path(), &format!("d{i}/s{j}/f.rs"), "x");
            }
        }
        let f = FileFilter::new("rs", "");
        let w = walk(d.path(), "", &f, &AtomicBool::new(false));
        assert_eq!(w.len(), 250);
        assert!(w.windows(2).all(|p| p[0].rel < p[1].rel));
    }
}
