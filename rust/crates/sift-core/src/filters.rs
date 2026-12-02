//! File-type lists, include/skip parsing and binary detection.
//!
//! The lists are copied from Sift 1 (Python, see git history: `engine.py`).

use serde::{Deserialize, Serialize};
use std::collections::BTreeSet;

pub const DEFAULT_EXTENSIONS: &str = "\
c h cpp cc cxx hpp hh hxx inl ipp cs csx vb fs fsi fsx xaml axaml razor cshtml vbhtml \
csproj vbproj fsproj vcxproj props targets sln slnx resx config settings manifest nuspec \
java kt kts groovy gradle scala sc clj cljs edn \
js mjs cjs jsx ts mts cts tsx vue svelte astro html htm xhtml css scss sass less styl \
ejs hbs handlebars mustache pug twig liquid \
py pyi pyw rb erb php pl pm t lua r jl tcl ps1 psm1 psd1 bat cmd sh bash zsh fish ksh \
go rs swift m mm d zig nim v dart ex exs erl hrl hs lhs ml mli elm cr asm s \
hlsl glsl vert frag shader compute cginc usf ush wgsl metal cu cuh \
json jsonc json5 yaml yml toml ini cfg conf env properties xml xsd xsl xslt plist \
csv tsv sql graphql gql proto thrift avsc tf tfvars hcl nix bzl bazel cmake mk \
md markdown mdx rst txt text log adoc tex bib org editorconfig gitignore gitattributes \
dockerignore npmrc lock";

pub const DEFAULT_FILENAMES: &[&str] = &[
    "makefile",
    "dockerfile",
    "jenkinsfile",
    "vagrantfile",
    "gemfile",
    "rakefile",
    "procfile",
    "cmakelists.txt",
    "license",
    "readme",
    "changelog",
    "codeowners",
];

pub const BINARY_EXTENSIONS: &str = "\
exe dll so dylib a lib o obj pdb ilk exp pch ipch idb class jar war ear pyc pyo pyd \
wasm bin dat db sqlite sqlite3 mdb accdb cache nupkg snupkg vsix msi msix appx cab \
zip 7z rar gz tgz bz2 xz zst lz4 tar iso img dmg vhd vhdx \
png jpg jpeg gif bmp ico icns tif tiff webp psd ai svgz heic raw tga dds exr hdr \
mp3 wav ogg flac aac m4a wma mp4 mkv avi mov wmv webm flv \
ttf otf woff woff2 eot pdf doc docx xls xlsx ppt pptx odt ods \
fbx blend uasset umap pak bundle assetbundle resource";

pub const DEFAULT_EXCLUDED_DIRS: &str = "\
.git .hg .svn .vs .vscode .idea node_modules bin obj packages __pycache__ \
.mypy_cache .pytest_cache .tox .venv venv env dist build out target .gradle \
.next .nuxt .cache coverage Library Temp Logs";

/// Largest file that is ever opened.
pub const MAX_FILE_SIZE: u64 = 32 * 1024 * 1024;
/// Bytes inspected for NUL when detecting binaries.
pub const BINARY_PROBE: usize = 8192;

fn is_binary_ext(ext: &str) -> bool {
    use std::sync::OnceLock;
    static SET: OnceLock<BTreeSet<&'static str>> = OnceLock::new();
    SET.get_or_init(|| BINARY_EXTENSIONS.split_whitespace().collect())
        .contains(ext)
}

/// The skip list used when the caller gives none.
pub fn default_skip() -> String {
    DEFAULT_EXCLUDED_DIRS.to_string()
}

/// Which files and folders a search looks at.
///
/// `exts == None` means "every non-binary file".
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub struct FileFilter {
    pub exts: Option<BTreeSet<String>>,
    pub names: BTreeSet<String>,
    pub skip: BTreeSet<String>,
    pub max_size: u64,
}

fn split_list(text: &str) -> impl Iterator<Item = &str> {
    text.split(|c: char| c == ',' || c == ';' || c.is_whitespace())
        .filter(|s| !s.is_empty())
}

impl FileFilter {
    /// Build a filter from the user's include / skip strings.
    ///
    /// * include: empty = built-in list, `*` = every non-binary file, otherwise
    ///   extensions (`cs`, `.cs`, `*.cs`) or exact file names.
    /// * skip: folder names never entered (case-insensitive); empty = nothing.
    pub fn new(include: &str, skip: &str) -> FileFilter {
        let raw: Vec<&str> = split_list(include).collect();
        let (exts, names): (Option<BTreeSet<String>>, BTreeSet<String>) = if raw.contains(&"*") {
            (None, BTreeSet::new())
        } else {
            let parts: BTreeSet<String> = raw
                .iter()
                .map(|p| {
                    p.trim_start_matches('*')
                        .trim_start_matches('.')
                        .to_lowercase()
                })
                .filter(|p| !p.is_empty())
                .collect();
            if parts.is_empty() {
                (
                    Some(
                        DEFAULT_EXTENSIONS
                            .split_whitespace()
                            .map(String::from)
                            .collect(),
                    ),
                    DEFAULT_FILENAMES.iter().map(|s| s.to_string()).collect(),
                )
            } else {
                (Some(parts.clone()), parts)
            }
        };
        FileFilter {
            exts,
            names,
            skip: split_list(skip).map(|s| s.to_lowercase()).collect(),
            max_size: MAX_FILE_SIZE,
        }
    }

    /// Filter with the built-in include list and the default skip list.
    pub fn default_filter() -> FileFilter {
        FileFilter::new("", DEFAULT_EXCLUDED_DIRS)
    }

    /// A filter accepting everything either filter accepts (used so that one
    /// index can hold everything ever searched under a root).
    pub fn union(&self, other: &FileFilter) -> FileFilter {
        let exts = match (&self.exts, &other.exts) {
            (Some(a), Some(b)) => Some(a.union(b).cloned().collect()),
            _ => None,
        };
        FileFilter {
            exts,
            names: self.names.union(&other.names).cloned().collect(),
            skip: self.skip.intersection(&other.skip).cloned().collect(),
            max_size: self.max_size.max(other.max_size),
        }
    }

    /// True when every file/folder accepted by `other` is accepted by `self`.
    pub fn covers(&self, other: &FileFilter) -> bool {
        let exts_ok = match (&self.exts, &other.exts) {
            (None, _) => true,
            (Some(_), None) => false,
            (Some(a), Some(b)) => b.is_subset(a),
        };
        exts_ok
            && (self.exts.is_none() || other.names.is_subset(&self.names))
            && self.skip.is_subset(&other.skip)
            && self.max_size >= other.max_size
    }

    pub fn skips_dir(&self, name: &str) -> bool {
        !self.skip.is_empty() && self.skip.contains(&name.to_lowercase())
    }

    /// Does the file name pass the include rules (size not considered)?
    pub fn accepts_name(&self, name: &str) -> bool {
        let lname = name.to_lowercase();
        let ext = match lname.rfind('.') {
            Some(i) => &lname[i + 1..],
            None => "",
        };
        match &self.exts {
            None => !is_binary_ext(ext),
            Some(exts) => exts.contains(ext) || self.names.contains(&lname),
        }
    }

    /// Name and size rules together (files of size 0 are never searched).
    pub fn accepts_file(&self, name: &str, size: u64) -> bool {
        size != 0 && size <= self.max_size && self.accepts_name(name)
    }

    /// Does a relative path (`a/b/c.rs`, `/`-separated) pass, including skipped
    /// folders on the way?
    pub fn accepts_rel_path(&self, rel: &str, size: u64) -> bool {
        let mut parts = rel.split('/').peekable();
        while let Some(p) = parts.next() {
            if parts.peek().is_some() {
                if self.skips_dir(p) {
                    return false;
                }
            } else {
                return self.accepts_file(p, size);
            }
        }
        false
    }
}

/// True if `data` looks binary (NUL in the first 8 KiB).
pub fn looks_binary(data: &[u8]) -> bool {
    let n = data.len().min(BINARY_PROBE);
    memchr::memchr(0, &data[..n]).is_some()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn include_parsing() {
        let f = FileFilter::new("cs, *.json .TXT", "");
        assert_eq!(
            f.exts.as_ref().unwrap().iter().cloned().collect::<Vec<_>>(),
            vec!["cs", "json", "txt"]
        );
        assert!(f.accepts_name("A.CS"));
        assert!(f.accepts_name("x.json"));
        assert!(!f.accepts_name("x.rs"));
        // explicit list also accepts exact names
        let f = FileFilter::new("makefile", "");
        assert!(f.accepts_name("Makefile"));
        assert!(!f.accepts_name("a.rs"));
    }

    #[test]
    fn include_star_and_default() {
        let all = FileFilter::new("*", "");
        assert!(all.exts.is_none());
        assert!(all.accepts_name("weird.xyz"));
        assert!(all.accepts_name("noext"));
        assert!(!all.accepts_name("a.png"));
        assert!(!all.accepts_name("a.DLL"));
        let d = FileFilter::new("  ", "");
        assert!(d.accepts_name("main.rs"));
        assert!(d.accepts_name("Makefile"));
        assert!(d.accepts_name("CMakeLists.txt"));
        assert!(d.accepts_name(".gitignore"));
        assert!(!d.accepts_name("foo.xyz"));
        assert!(!d.accepts_name("image.png"));
        let s = FileFilter::new("cs,*", "");
        assert!(s.exts.is_none());
    }

    #[test]
    fn skip_parsing() {
        let f = FileFilter::new("", ".git node_modules,Bin;obj");
        assert!(f.skips_dir(".GIT"));
        assert!(f.skips_dir("bin"));
        assert!(f.skips_dir("OBJ"));
        assert!(!f.skips_dir("src"));
        let none = FileFilter::new("", "");
        assert!(!none.skips_dir(".git"));
        let d = FileFilter::default_filter();
        assert!(d.skips_dir("node_modules"));
        assert!(d.skips_dir("Library"));
    }

    #[test]
    fn size_rules() {
        let f = FileFilter::new("", "");
        assert!(!f.accepts_file("a.rs", 0));
        assert!(f.accepts_file("a.rs", 1));
        assert!(f.accepts_file("a.rs", MAX_FILE_SIZE));
        assert!(!f.accepts_file("a.rs", MAX_FILE_SIZE + 1));
    }

    #[test]
    fn rel_paths() {
        let f = FileFilter::new("rs", ".git");
        assert!(f.accepts_rel_path("src/a.rs", 5));
        assert!(!f.accepts_rel_path(".git/x/a.rs", 5));
        assert!(!f.accepts_rel_path("src/a.txt", 5));
        assert!(f.accepts_rel_path("a.rs", 5));
    }

    #[test]
    fn union_and_covers() {
        let a = FileFilter::new("rs", ".git bin");
        let b = FileFilter::new("cs", ".git");
        let u = a.union(&b);
        assert!(u.covers(&a) && u.covers(&b));
        assert!(!a.covers(&b));
        assert!(u.skip.contains(".git") && !u.skip.contains("bin"));
        let star = FileFilter::new("*", "");
        assert!(star.union(&a).exts.is_none());
        assert!(star.covers(&a));
        assert!(!a.covers(&star));
    }

    #[test]
    fn binary_detection() {
        assert!(looks_binary(b"ab\0cd"));
        assert!(!looks_binary(b"abcd"));
        let mut v = vec![b'a'; 9000];
        v[8500] = 0; // beyond the probe window
        assert!(!looks_binary(&v));
        v[8191] = 0;
        assert!(looks_binary(&v));
        assert!(!looks_binary(b""));
    }
}
