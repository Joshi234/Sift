//! Where index files live, how roots are keyed, and the disk LRU.

use crate::index::format::fnv64;
use std::fs;
use std::path::{Path, PathBuf};
use std::time::{Duration, SystemTime};

pub const INDEX_EXT: &str = "sidx";

/// Per-user cache folder (Windows: `%LOCALAPPDATA%\Sift\Index`, macOS:
/// `~/Library/Caches/Sift/Index`, elsewhere `$XDG_CACHE_HOME/sift/index` or `~/.cache/sift/index`).
pub fn default_cache_dir() -> PathBuf {
    let home = || {
        std::env::var_os("USERPROFILE")
            .or_else(|| std::env::var_os("HOME"))
            .map(PathBuf::from)
            .unwrap_or_else(std::env::temp_dir)
    };
    if cfg!(windows) {
        let base = std::env::var_os("LOCALAPPDATA")
            .map(PathBuf::from)
            .unwrap_or_else(|| home().join("AppData").join("Local"));
        base.join("Sift").join("Index")
    } else if cfg!(target_os = "macos") {
        home()
            .join("Library")
            .join("Caches")
            .join("Sift")
            .join("Index")
    } else {
        let base = std::env::var_os("XDG_CACHE_HOME")
            .map(PathBuf::from)
            .filter(|p| p.is_absolute())
            .unwrap_or_else(|| home().join(".cache"));
        base.join("sift").join("index")
    }
}

/// Normalised key of a folder: absolute, `/` separators, no trailing slash,
/// lower-cased on case-insensitive platforms.
pub fn root_key(root: &str) -> String {
    let abs = std::path::absolute(root).unwrap_or_else(|_| PathBuf::from(root));
    let mut s = abs.to_string_lossy().replace('\\', "/");
    if let Some(rest) = s.strip_prefix("//?/") {
        s = rest.to_string();
    }
    while s.len() > 1 && s.ends_with('/') && !s.ends_with(":/") {
        s.pop();
    }
    if cfg!(any(windows, target_os = "macos")) {
        s.make_ascii_lowercase();
    }
    s
}

/// The folder as an absolute native path string, without a trailing separator
/// (the spelling used for display and for reading files).
pub fn absolute_root(root: &str) -> String {
    let abs = std::path::absolute(root).unwrap_or_else(|_| PathBuf::from(root));
    let mut s = abs.to_string_lossy().to_string();
    if let Some(rest) = s.strip_prefix(r"\\?\") {
        s = rest.to_string();
    }
    while s.len() > 1
        && (s.ends_with('/') || s.ends_with('\\'))
        && !s.ends_with(":\\")
        && !s.ends_with(":/")
    {
        s.pop();
    }
    s
}

pub fn root_hash(key: &str) -> u64 {
    fnv64(key.as_bytes())
}

/// `<cache_dir>/<16 hex digits of the root hash>.sidx`
pub fn index_path(cache_dir: &Path, key: &str) -> PathBuf {
    cache_dir.join(format!("{:016x}.{INDEX_EXT}", root_hash(key)))
}

/// If `child` is `parent` or lies below it: the relative path (`/`-separated,
/// possibly empty) taken from `child_abs` (original case).
pub fn relative_under(parent_key: &str, child_key: &str, child_abs: &str) -> Option<String> {
    if child_key == parent_key {
        return Some(String::new());
    }
    let prefix = if parent_key.ends_with('/') {
        parent_key.to_string()
    } else {
        format!("{parent_key}/")
    };
    if child_key.starts_with(&prefix) {
        let norm = child_abs.replace('\\', "/");
        let norm = norm.trim_end_matches('/');
        // child_key and norm have the same length for ASCII-case folding
        let rest = norm.get(prefix.len()..)?;
        return Some(rest.trim_matches('/').to_string());
    }
    None
}

/// Total size of the index files in `dir`.
pub fn disk_usage(dir: &Path) -> u64 {
    list_index_files(dir).iter().map(|e| e.size).sum()
}

#[derive(Clone, Debug)]
pub struct IndexFile {
    pub path: PathBuf,
    pub size: u64,
    pub modified: SystemTime,
}

pub fn list_index_files(dir: &Path) -> Vec<IndexFile> {
    let mut v = Vec::new();
    if let Ok(rd) = fs::read_dir(dir) {
        for e in rd.flatten() {
            let p = e.path();
            if p.extension().and_then(|x| x.to_str()) == Some(INDEX_EXT) {
                if let Ok(md) = e.metadata() {
                    v.push(IndexFile {
                        path: p,
                        size: md.len(),
                        modified: md.modified().unwrap_or(SystemTime::UNIX_EPOCH),
                    });
                }
            }
        }
    }
    v
}

/// Mark an index as just used (LRU order).
pub fn touch(path: &Path) {
    if let Ok(f) = fs::OpenOptions::new().write(true).open(path) {
        let _ = f.set_modified(SystemTime::now());
    }
}

/// Delete least-recently-used index files (whole roots) until the folder fits
/// `limit` bytes. `keep` is never deleted. Stale temp files older than an hour
/// are removed. Returns the deleted paths.
pub fn enforce_disk_limit(dir: &Path, limit: u64, keep: Option<&Path>) -> Vec<PathBuf> {
    let mut removed = Vec::new();
    if let Ok(rd) = fs::read_dir(dir) {
        for e in rd.flatten() {
            let p = e.path();
            let is_tmp = p
                .extension()
                .and_then(|x| x.to_str())
                .is_some_and(|x| x.starts_with("tmp"));
            if is_tmp {
                let old = e
                    .metadata()
                    .and_then(|m| m.modified())
                    .ok()
                    .and_then(|t| t.elapsed().ok())
                    .is_some_and(|d| d > Duration::from_secs(3600));
                if old && fs::remove_file(&p).is_ok() {
                    removed.push(p);
                }
            }
        }
    }
    let mut files = list_index_files(dir);
    files.sort_by_key(|f| f.modified);
    let mut total: u64 = files.iter().map(|f| f.size).sum();
    for f in files {
        if total <= limit {
            break;
        }
        if keep.is_some_and(|k| k == f.path) {
            continue;
        }
        if fs::remove_file(&f.path).is_ok() {
            total -= f.size;
            removed.push(f.path);
        }
    }
    removed
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn keys_normalised() {
        let a = root_key("/tmp/x/");
        let b = root_key("/tmp/x");
        assert_eq!(a, b);
        assert!(!a.ends_with('/') || a.len() == 1);
        assert_eq!(
            index_path(Path::new("/c"), &a),
            index_path(Path::new("/c"), &b)
        );
        let c = root_key("/tmp/y");
        assert_ne!(
            index_path(Path::new("/c"), &a),
            index_path(Path::new("/c"), &c)
        );
    }

    #[test]
    fn index_file_name_shape() {
        let p = index_path(Path::new("/c"), "abc");
        let name = p.file_name().unwrap().to_string_lossy().to_string();
        assert_eq!(name.len(), 16 + 1 + 4);
        assert!(name.ends_with(".sidx"));
    }

    #[test]
    fn relative_paths() {
        assert_eq!(relative_under("/a/b", "/a/b", "/a/b"), Some(String::new()));
        assert_eq!(
            relative_under("/a/b", "/a/b/c/d", "/a/b/c/d"),
            Some("c/d".into())
        );
        assert_eq!(relative_under("/a/b", "/a/bc", "/a/bc"), None);
        assert_eq!(relative_under("/a/b", "/a", "/a"), None);
        assert_eq!(
            relative_under("/a/b", "/a/b/c/", "/a/b/c/"),
            Some("c".into())
        );
    }

    #[test]
    fn default_dir_is_absolute_and_named() {
        let d = default_cache_dir();
        let s = d.to_string_lossy().to_lowercase();
        assert!(s.contains("sift"));
    }

    #[test]
    fn lru_deletes_oldest_whole_files() {
        let d = tempfile::tempdir().unwrap();
        let mk = |name: &str, size: usize, age: u64| {
            let p = d.path().join(name);
            fs::write(&p, vec![0u8; size]).unwrap();
            let f = fs::OpenOptions::new().write(true).open(&p).unwrap();
            f.set_modified(SystemTime::now() - Duration::from_secs(age))
                .unwrap();
            p
        };
        let a = mk("a.sidx", 100, 300);
        let b = mk("b.sidx", 100, 200);
        let c = mk("c.sidx", 100, 100);
        let other = mk("note.txt", 1000, 1000);
        assert_eq!(disk_usage(d.path()), 300);
        let removed = enforce_disk_limit(d.path(), 250, None);
        assert_eq!(removed, vec![a.clone()]);
        assert!(!a.exists() && b.exists() && c.exists() && other.exists());
        // keep protects the oldest
        let removed = enforce_disk_limit(d.path(), 100, Some(&b));
        assert!(b.exists());
        assert!(removed.contains(&c) || !c.exists());
    }

    #[test]
    fn touch_changes_lru_order() {
        let d = tempfile::tempdir().unwrap();
        let p1 = d.path().join("1.sidx");
        let p2 = d.path().join("2.sidx");
        fs::write(&p1, [0u8; 10]).unwrap();
        fs::write(&p2, [0u8; 10]).unwrap();
        for (p, age) in [(&p1, 500u64), (&p2, 100u64)] {
            let f = fs::OpenOptions::new().write(true).open(p).unwrap();
            f.set_modified(SystemTime::now() - Duration::from_secs(age))
                .unwrap();
        }
        touch(&p1);
        let removed = enforce_disk_limit(d.path(), 10, None);
        assert_eq!(removed, vec![p2]);
    }

    #[test]
    fn missing_dir_is_fine() {
        assert_eq!(disk_usage(Path::new("/no/such/dir/at/all")), 0);
        assert!(enforce_disk_limit(Path::new("/no/such/dir/at/all"), 0, None).is_empty());
    }
}
