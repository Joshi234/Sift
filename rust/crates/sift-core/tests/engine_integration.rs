mod common;

use common::*;
use sift_core::engine::Config;
use sift_core::filters::FileFilter;
use sift_core::search::SearchParams;
use sift_core::QuerySpec;
use std::sync::atomic::{AtomicBool, Ordering};
use std::time::Duration;

fn tree(root: &std::path::Path) {
    write(root, "src/App.cs", b"using System;\r\nclass App {\r\n    void Run() { Console.WriteLine(\"Hello\"); }\r\n}\r\n");
    write(
        root,
        "src/util/helpers.py",
        b"def hello():\n    return 'hello hello'\n\nHELLO = 1\n",
    );
    write(
        root,
        "data/config.json",
        br#"{"greeting": "Hello world", "n": 3}"#,
    );
    write(root, "notes.txt", b"nothing here\n");
    write(
        root,
        "unicode.txt",
        "caf\u{e9} \u{1F600} hello\n".as_bytes(),
    );
    write(root, "image.png", b"hello");
    write(root, "fake.txt", b"hello\0\0\0binary");
    write(root, "node_modules/lib/index.js", b"hello");
    write(root, "bin/Debug/out.cs", b"hello");
    write(root, "Makefile", b"all:\n\techo hello\n");
    let mut min = "x".repeat(5000);
    min.push_str("hello");
    min.push_str(&"y".repeat(5000));
    write(root, "minified.js", min.as_bytes());
}

fn default_skip_params(q: &str) -> SearchParams {
    let mut p = lit(q);
    p.filter = FileFilter::default_filter();
    p
}

#[test]
fn index_then_search_matches_python_reference_tree() {
    let d = tempfile::tempdir().unwrap();
    let c = tempfile::tempdir().unwrap();
    tree(d.path());
    let e = engine(c.path());
    let info = open(&e, d.path());
    assert!(info.rebuilt && info.files >= 7);
    let o = search(&e, d.path(), &default_skip_params("hello"));
    assert_eq!(o.summary.plan, "index");
    assert_eq!(
        names(d.path(), &o),
        vec![
            "Makefile",
            "data/config.json",
            "minified.js",
            "src/App.cs",
            "src/util/helpers.py",
            "unicode.txt"
        ]
    );
    assert_eq!(o.summary.disk_files, 0);
    let helpers = o
        .files
        .iter()
        .find(|f| f.path.ends_with("helpers.py"))
        .unwrap();
    assert_eq!(helpers.matches, 4);
    assert_eq!(
        helpers.hits.iter().map(|h| h.line).collect::<Vec<_>>(),
        vec![1, 2, 4]
    );
    assert_eq!(helpers.hits[1].text, "return 'hello hello'");
    assert_eq!(helpers.hits[1].spans, vec![[8, 13], [14, 19]]);
    assert_eq!(helpers.hits[1].col, 13);
    let app = o.files.iter().find(|f| f.path.ends_with("App.cs")).unwrap();
    assert_eq!(app.hits[0].line, 3);
    assert!(!app.hits[0].text.ends_with('\r'));
    let min = o
        .files
        .iter()
        .find(|f| f.path.ends_with("minified.js"))
        .unwrap();
    assert!(min.hits[0].text.starts_with('\u{2026}'));
    let [a, b] = min.hits[0].spans[0];
    let u: Vec<u16> = min.hits[0].text.encode_utf16().collect();
    assert_eq!(
        String::from_utf16(&u[a as usize..b as usize]).unwrap(),
        "hello"
    );
}

#[test]
fn case_word_regex_and_unicode() {
    let d = tempfile::tempdir().unwrap();
    let c = tempfile::tempdir().unwrap();
    tree(d.path());
    let e = engine(c.path());
    open(&e, d.path());
    let mut p = params("Hello", true, false, false);
    p.filter = FileFilter::default_filter();
    let o = search(&e, d.path(), &p);
    assert_eq!(names(d.path(), &o), vec!["data/config.json", "src/App.cs"]);
    let mut p = params("hello", true, true, false);
    p.filter = FileFilter::default_filter();
    let o = search(&e, d.path(), &p);
    let h = o
        .files
        .iter()
        .find(|f| f.path.ends_with("helpers.py"))
        .unwrap();
    assert_eq!(h.matches, 3);
    let mut p = params(r"def \w+\(", false, false, true);
    p.filter = FileFilter::default_filter();
    assert_eq!(
        names(d.path(), &search(&e, d.path(), &p)),
        vec!["src/util/helpers.py"]
    );
    let mut p = params("greet(ing)?", false, false, true);
    p.filter = FileFilter::default_filter();
    assert_eq!(
        names(d.path(), &search(&e, d.path(), &p)),
        vec!["data/config.json"]
    );
    let mut p = params("café", false, false, false);
    p.filter = FileFilter::default_filter();
    assert_eq!(
        names(d.path(), &search(&e, d.path(), &p)),
        vec!["unicode.txt"]
    );
    // emoji span math: "café 😀 hello" -> hello at utf16 offset 8
    let o = search(&e, d.path(), &default_skip_params("hello"));
    let u = o
        .files
        .iter()
        .find(|f| f.path.ends_with("unicode.txt"))
        .unwrap();
    assert_eq!(u.hits[0].spans, vec![[8, 13]]);
    assert_eq!(u.hits[0].col, 9);
}

#[test]
fn include_and_skip_are_honoured() {
    let d = tempfile::tempdir().unwrap();
    let c = tempfile::tempdir().unwrap();
    tree(d.path());
    let e = engine(c.path());
    open(&e, d.path());
    let mut p = lit("hello");
    p.filter = FileFilter::new("json", "");
    assert_eq!(
        names(d.path(), &search(&e, d.path(), &p)),
        vec!["data/config.json"]
    );
    let mut p = lit("hello");
    p.filter = FileFilter::new("*", ".git node_modules bin");
    let o = search(&e, d.path(), &p);
    let n = names(d.path(), &o);
    assert!(!n.contains(&"image.png".to_string()));
    assert!(!n.contains(&"fake.txt".to_string()));
    assert!(!n
        .iter()
        .any(|x| x.starts_with("node_modules") || x.starts_with("bin")));
    // no skip list: node_modules is searched
    let mut p = lit("hello");
    p.filter = FileFilter::new("js", "");
    let n = names(d.path(), &search(&e, d.path(), &p));
    assert!(
        n.contains(&"node_modules/lib/index.js".to_string()),
        "{n:?}"
    );
    // skip honoured
    let mut p = lit("hello");
    p.filter = FileFilter::new("js", "node_modules");
    let n = names(d.path(), &search(&e, d.path(), &p));
    assert_eq!(n, vec!["minified.js"]);
}

#[test]
fn modified_file_is_found_via_disk_and_cache_is_updated() {
    let d = tempfile::tempdir().unwrap();
    let c = tempfile::tempdir().unwrap();
    write(d.path(), "a.txt", b"alpha one\n");
    write(d.path(), "b.txt", b"beta two\n");
    let e = engine(c.path());
    open(&e, d.path());
    assert!(search(&e, d.path(), &lit("gamma")).files.is_empty());
    // change b.txt (different size)
    write(d.path(), "b.txt", b"beta two\ngamma three is new\n");
    let o = search_only(&e, d.path(), &lit("gamma"));
    assert_eq!(names(d.path(), &o), vec!["b.txt"]);
    assert_eq!(o.summary.stale, vec!["b.txt".to_string()]);
    assert_eq!(o.summary.disk_files, 1);
    assert!(o.update.is_some());
    e.update(
        o.update.as_ref().unwrap(),
        &|_, _| {},
        &AtomicBool::new(false),
    )
    .unwrap();
    // now served from the (updated) index
    let o = search_only(&e, d.path(), &lit("gamma"));
    assert_eq!(names(d.path(), &o), vec!["b.txt"]);
    assert!(o.summary.stale.is_empty());
    assert_eq!(o.summary.disk_files, 0);
    assert!(o.update.is_none());
    assert_eq!(o.files[0].hits[0].line, 2);
    // old content is gone from the index
    assert!(search_only(&e, d.path(), &lit("beta two")).files.len() == 1);
}

#[test]
fn same_size_new_mtime_is_stale() {
    let d = tempfile::tempdir().unwrap();
    let c = tempfile::tempdir().unwrap();
    write(d.path(), "a.txt", b"aaaa\n");
    let e = engine(c.path());
    open(&e, d.path());
    write(d.path(), "a.txt", b"bbbb\n");
    let f = std::fs::OpenOptions::new()
        .write(true)
        .open(d.path().join("a.txt"))
        .unwrap();
    f.set_modified(std::time::SystemTime::now() + Duration::from_secs(5000))
        .unwrap();
    drop(f);
    let o = search_only(&e, d.path(), &lit("bbbb"));
    assert_eq!(names(d.path(), &o), vec!["a.txt"]);
    assert_eq!(o.summary.stale.len(), 1);
    let o = search_only(&e, d.path(), &lit("aaaa"));
    assert!(o.files.is_empty());
}

#[test]
fn deleted_file_disappears_and_is_dropped_from_cache() {
    let d = tempfile::tempdir().unwrap();
    let c = tempfile::tempdir().unwrap();
    write(d.path(), "a.txt", b"needle here\n");
    write(d.path(), "b.txt", b"needle there\n");
    let e = engine(c.path());
    open(&e, d.path());
    assert_eq!(search(&e, d.path(), &lit("needle")).files.len(), 2);
    std::fs::remove_file(d.path().join("a.txt")).unwrap();
    let o = search_only(&e, d.path(), &lit("needle"));
    assert_eq!(names(d.path(), &o), vec!["b.txt"]);
    assert_eq!(o.summary.missing, 1);
    e.update(
        o.update.as_ref().expect("update wanted"),
        &|_, _| {},
        &AtomicBool::new(false),
    )
    .unwrap();
    let o = search_only(&e, d.path(), &lit("needle"));
    assert_eq!(o.summary.missing, 0);
    assert!(o.update.is_none());
    assert_eq!(e.status(Some(d.path().to_str().unwrap())).files, 1);
}

#[test]
fn new_file_is_found_and_added_after_the_search() {
    let d = tempfile::tempdir().unwrap();
    let c = tempfile::tempdir().unwrap();
    write(d.path(), "a.txt", b"one\n");
    let e = engine(c.path());
    open(&e, d.path());
    write(d.path(), "sub/new.txt", b"fresh content\n");
    let o = search_only(&e, d.path(), &lit("fresh"));
    assert_eq!(names(d.path(), &o), vec!["sub/new.txt"]);
    assert_eq!(o.summary.disk_files, 1);
    e.update(
        o.update.as_ref().unwrap(),
        &|_, _| {},
        &AtomicBool::new(false),
    )
    .unwrap();
    let o = search_only(&e, d.path(), &lit("fresh"));
    assert_eq!(names(d.path(), &o), vec!["sub/new.txt"]);
    assert_eq!(o.summary.disk_files, 0);
}

#[test]
fn no_index_yet_searches_disk_then_builds() {
    let d = tempfile::tempdir().unwrap();
    let c = tempfile::tempdir().unwrap();
    write(d.path(), "a.txt", b"hello world\n");
    let e = engine(c.path());
    let o = search_only(&e, d.path(), &lit("hello"));
    assert_eq!(o.summary.plan, "disk");
    assert_eq!(o.files.len(), 1);
    assert!(o.update.is_some(), "everything seen must be saved");
    e.update(
        o.update.as_ref().unwrap(),
        &|_, _| {},
        &AtomicBool::new(false),
    )
    .unwrap();
    assert_eq!(index_files(c.path()).len(), 1);
    let o = search_only(&e, d.path(), &lit("hello"));
    assert_eq!(o.summary.plan, "index");
}

#[test]
fn limits_with_exact_counts() {
    let d = tempfile::tempdir().unwrap();
    let c = tempfile::tempdir().unwrap();
    for f in 0..5 {
        let body: String = (0..30)
            .map(|i| format!("line {i} needle needle\n"))
            .collect();
        write(d.path(), &format!("f{f}.txt"), body.as_bytes());
    }
    let e = engine(c.path());
    open(&e, d.path());
    let mut p = lit("needle");
    p.max_per_file = 7;
    p.max_total = 20;
    let o = search(&e, d.path(), &p);
    assert_eq!(o.summary.files, 5);
    assert_eq!(o.summary.matches, 5 * 30 * 2);
    assert_eq!(o.summary.lines_sent, 20);
    assert_eq!(o.files.len(), 5, "every matching file is listed");
    assert_eq!(o.files.iter().map(|f| f.hits.len() as u64).sum::<u64>(), 20);
    assert!(o.files.iter().all(|f| f.matches == 60 && f.truncated));
    assert!(o.files.iter().all(|f| f.hits.len() <= 7));
    // per-file only
    let mut p = lit("needle");
    p.max_per_file = 7;
    let o = search(&e, d.path(), &p);
    assert!(o
        .files
        .iter()
        .all(|f| f.hits.len() == 7 && f.truncated && f.matches == 60));
    assert_eq!(o.summary.lines_sent, 35);
    // first lines are kept
    assert_eq!(
        o.files[0].hits.iter().map(|h| h.line).collect::<Vec<_>>(),
        (1..=7).collect::<Vec<_>>()
    );
    // same counts without an index
    let c2 = tempfile::tempdir().unwrap();
    let mut cfgd = cfg(c2.path());
    cfgd.cache_enabled = false;
    let e2 = sift_core::Engine::new(cfgd);
    let o2 = search(&e2, d.path(), &p);
    assert_eq!(o2.summary.matches, o.summary.matches);
    assert_eq!(o2.summary.plan, "disk");
}

#[test]
fn zero_total_still_lists_files() {
    let d = tempfile::tempdir().unwrap();
    let c = tempfile::tempdir().unwrap();
    write(d.path(), "a.txt", b"x x x\n");
    let e = engine(c.path());
    open(&e, d.path());
    let mut p = lit("x");
    p.max_total = 0;
    let o = search(&e, d.path(), &p);
    assert_eq!(o.files.len(), 1);
    assert_eq!(o.files[0].matches, 3);
    assert!(o.files[0].hits.is_empty() && o.files[0].truncated);
    assert_eq!(o.summary.lines_sent, 0);
}

#[test]
fn cancel_flag_stops_search() {
    let d = tempfile::tempdir().unwrap();
    let c = tempfile::tempdir().unwrap();
    for i in 0..200 {
        write(d.path(), &format!("d{}/f{i}.txt", i % 7), b"needle\n");
    }
    let e = engine(c.path());
    open(&e, d.path());
    let cancel = AtomicBool::new(true);
    let (s, _) = e
        .search(d.path().to_str().unwrap(), &lit("needle"), &cancel, &|_| {})
        .unwrap();
    assert!(s.cancelled);
    assert!(s.files < 200);
}

#[test]
fn bad_regex_is_a_query_error() {
    let d = tempfile::tempdir().unwrap();
    let c = tempfile::tempdir().unwrap();
    write(d.path(), "a.txt", b"x\n");
    let e = engine(c.path());
    let cancel = AtomicBool::new(false);
    let r = e.search(
        d.path().to_str().unwrap(),
        &params("(unclosed", false, false, true),
        &cancel,
        &|_| {},
    );
    match r {
        Err(sift_core::Error::Query(m)) => assert!(m.contains("invalid regex")),
        _ => panic!("expected a query error"),
    }
    let r = e.search(d.path().to_str().unwrap(), &lit(""), &cancel, &|_| {});
    assert!(matches!(r, Err(sift_core::Error::Query(_))));
    let r = e.search("/no/such/folder/anywhere", &lit("x"), &cancel, &|_| {});
    assert!(matches!(r, Err(sift_core::Error::Io(_))));
}

#[test]
fn latin1_utf16_binary_and_bom() {
    let d = tempfile::tempdir().unwrap();
    let c = tempfile::tempdir().unwrap();
    write(d.path(), "latin.txt", b"caf\xe9 caf\xe9 caf\xe9 needle\n");
    let mut u16 = vec![0xffu8, 0xfe];
    for u in "utf16 needle\n".encode_utf16() {
        u16.extend_from_slice(&u.to_le_bytes());
    }
    write(d.path(), "wide.txt", &u16);
    write(d.path(), "bom.txt", b"\xef\xbb\xbfbom needle\n");
    write(d.path(), "bin.txt", b"needle\0\0\0");
    let e = engine(c.path());
    open(&e, d.path());
    for build in [true, false] {
        let o = if build {
            search(&e, d.path(), &lit("needle"))
        } else {
            search_only(&e, d.path(), &lit("needle"))
        };
        assert_eq!(
            names(d.path(), &o),
            vec!["bom.txt", "latin.txt", "wide.txt"]
        );
        let o = search_only(&e, d.path(), &lit("café"));
        assert_eq!(names(d.path(), &o), vec!["latin.txt"]);
        assert_eq!(o.files[0].hits[0].text, "café café café needle");
    }
    let o = search_only(&e, d.path(), &lit("bom needle"));
    assert_eq!(o.files[0].hits[0].text, "bom needle");
    // binary files are known to the index: not stale, not re-read
    let o = search_only(&e, d.path(), &lit("zzz"));
    assert!(o.summary.stale.is_empty());
}

#[test]
fn subfolder_search_reuses_parent_cache() {
    let d = tempfile::tempdir().unwrap();
    let c = tempfile::tempdir().unwrap();
    write(d.path(), "top.txt", b"needle top\n");
    write(d.path(), "sub/a.txt", b"needle a\n");
    write(d.path(), "sub/deep/b.txt", b"needle b\n");
    write(d.path(), "other/c.txt", b"needle c\n");
    let e = engine(c.path());
    open(&e, d.path());
    assert_eq!(index_files(c.path()).len(), 1);
    let sub = d.path().join("sub");
    let o = search(&e, &sub, &lit("needle"));
    assert_eq!(o.summary.plan, "index");
    assert_eq!(o.summary.disk_files, 0);
    assert_eq!(names(&sub, &o), vec!["a.txt", "deep/b.txt"]);
    assert!(o.update.is_none());
    assert_eq!(index_files(c.path()).len(), 1, "no second copy");
    // deep sub-folder too
    let deep = d.path().join("sub/deep");
    let o = search(&e, &deep, &lit("needle"));
    assert_eq!(names(&deep, &o), vec!["b.txt"]);
    assert_eq!(index_files(c.path()).len(), 1);
}

#[test]
fn subfolder_search_finds_new_file_and_updates_parent_index() {
    let d = tempfile::tempdir().unwrap();
    let c = tempfile::tempdir().unwrap();
    write(d.path(), "top.txt", b"needle top\n");
    write(d.path(), "sub/a.txt", b"needle a\n");
    let e = engine(c.path());
    open(&e, d.path());
    write(d.path(), "sub/new.txt", b"needle new\n");
    write(d.path(), "top2.txt", b"needle top2 not in scope\n");
    let sub = d.path().join("sub");
    let o = search_only(&e, &sub, &lit("needle"));
    assert_eq!(names(&sub, &o), vec!["a.txt", "new.txt"]);
    assert_eq!(o.summary.stale, vec!["sub/new.txt".to_string()]);
    e.update(
        o.update.as_ref().unwrap(),
        &|_, _| {},
        &AtomicBool::new(false),
    )
    .unwrap();
    assert_eq!(index_files(c.path()).len(), 1);
    // the folder-scope update added sub/new.txt, files outside the scope are untouched
    let o = search_only(&e, &sub, &lit("needle"));
    assert!(o.summary.stale.is_empty() && o.summary.disk_files == 0);
    // whole-root search still sees top2.txt as new
    let o = search_only(&e, d.path(), &lit("needle"));
    assert_eq!(o.summary.stale, vec!["top2.txt".to_string()]);
    assert_eq!(o.files.len(), 4);
}

#[test]
fn subfolder_with_wider_include_adds_files_to_the_cache() {
    let d = tempfile::tempdir().unwrap();
    let c = tempfile::tempdir().unwrap();
    write(d.path(), "sub/a.rs", b"needle rs\n");
    write(d.path(), "sub/b.zzz", b"needle zzz\n");
    let e = engine(c.path());
    open(&e, d.path()); // default include: .zzz is not indexed
    let sub = d.path().join("sub");
    let mut p = lit("needle");
    p.filter = FileFilter::new("*", "");
    let o = search(&e, &sub, &p);
    assert_eq!(names(&sub, &o), vec!["a.rs", "b.zzz"]);
    assert_eq!(o.summary.stale, vec!["sub/b.zzz".to_string()]);
    // now persisted: a second search reads nothing from disk
    let o = search_only(&e, &sub, &p);
    assert_eq!(o.summary.disk_files, 0);
    assert_eq!(names(&sub, &o), vec!["a.rs", "b.zzz"]);
    // and a default-include search does not see the .zzz file
    let o = search_only(&e, &sub, &lit("needle"));
    assert_eq!(names(&sub, &o), vec!["a.rs"]);
}

#[test]
fn index_persists_across_engine_restart() {
    let d = tempfile::tempdir().unwrap();
    let c = tempfile::tempdir().unwrap();
    write(d.path(), "a.txt", b"persistent needle\n");
    {
        let e = engine(c.path());
        open(&e, d.path());
        assert_eq!(search(&e, d.path(), &lit("needle")).summary.plan, "index");
    }
    let e2 = engine(c.path());
    // no open_folder: the first search maps the index from disk
    let o = search_only(&e2, d.path(), &lit("needle"));
    assert_eq!(o.summary.plan, "index");
    assert_eq!(o.summary.disk_files, 0);
    assert!(o.update.is_none());
    assert_eq!(names(d.path(), &o), vec!["a.txt"]);
    // a sub-folder of a persisted root also finds it after restart
    write(d.path(), "s/b.txt", b"needle b\n");
    let e3 = engine(c.path());
    open(&e3, d.path());
    let sub = d.path().join("s");
    let e4 = engine(c.path());
    let o = search_only(&e4, &sub, &lit("needle"));
    assert_eq!(o.summary.plan, "index");
    assert_eq!(index_files(c.path()).len(), 1);
}

#[test]
fn persist_false_keeps_cache_in_memory_only() {
    let d = tempfile::tempdir().unwrap();
    let c = tempfile::tempdir().unwrap();
    write(d.path(), "a.txt", b"memory needle\n");
    let mut cf = cfg(c.path());
    cf.persist = false;
    let e = sift_core::Engine::new(cf.clone());
    open(&e, d.path());
    assert!(index_files(c.path()).is_empty(), "nothing written");
    let o = search(&e, d.path(), &lit("needle"));
    assert_eq!(o.summary.plan, "index");
    // changed file still updates the in-memory cache
    write(d.path(), "a.txt", b"memory needle changed\n");
    let o = search(&e, d.path(), &lit("changed"));
    assert_eq!(o.summary.disk_files, 1);
    let o = search_only(&e, d.path(), &lit("changed"));
    assert_eq!(o.summary.plan, "index");
    assert_eq!(o.summary.disk_files, 0);
    assert!(index_files(c.path()).is_empty());
    // a new engine starts cold
    let e2 = sift_core::Engine::new(cf);
    let o = search_only(&e2, d.path(), &lit("changed"));
    assert_eq!(o.summary.plan, "disk");
    // persist=false ignores an index file that exists
    let c2 = tempfile::tempdir().unwrap();
    let ep = engine(c2.path());
    open(&ep, d.path());
    assert_eq!(index_files(c2.path()).len(), 1);
    let mut cf2 = cfg(c2.path());
    cf2.persist = false;
    let e3 = sift_core::Engine::new(cf2);
    assert_eq!(
        search_only(&e3, d.path(), &lit("changed")).summary.plan,
        "disk"
    );
}

#[test]
fn cache_disabled_searches_disk() {
    let d = tempfile::tempdir().unwrap();
    let c = tempfile::tempdir().unwrap();
    write(d.path(), "a.txt", b"needle\n");
    let mut cf = cfg(c.path());
    cf.cache_enabled = false;
    let e = sift_core::Engine::new(cf);
    assert!(e
        .open_folder(
            d.path().to_str().unwrap(),
            &FileFilter::new("", ""),
            &|_, _| {},
            &AtomicBool::new(false)
        )
        .unwrap()
        .is_none());
    let o = search_only(&e, d.path(), &lit("needle"));
    assert_eq!(o.summary.plan, "disk");
    assert!(o.update.is_none());
    assert!(index_files(c.path()).is_empty());
    assert_eq!(o.files.len(), 1);
}

#[test]
fn memory_limit_is_honoured_and_search_still_correct() {
    let d = tempfile::tempdir().unwrap();
    let c = tempfile::tempdir().unwrap();
    // ~600 KB of text
    for f in 0..60 {
        let body: String = (0..400)
            .map(|i| format!("file {f} line {i} some filler words here needle{}\n", i % 5))
            .collect();
        write(d.path(), &format!("f{f}.txt"), body.as_bytes());
    }
    let mut cf = cfg(c.path());
    cf.preload = false;
    cf.memory_limit = 128 * 1024;
    let e = sift_core::Engine::new(cf);
    open(&e, d.path());
    let res = e.resolve(d.path().to_str().unwrap());
    let ix = res.state.index().unwrap();
    e.preload_blocking(&res.state, &FileFilter::new("", ""));
    let held = e.cache.bytes();
    assert!(held > 0, "something was preloaded");
    assert!(held <= 128 * 1024, "limit honoured: {held}");
    assert!((held as u64) < ix.raw_bytes(), "not everything fits");
    // searches stay correct while much of the data is only compressed
    let o = search(&e, d.path(), &lit("needle3"));
    assert_eq!(o.summary.matches, 60 * 80);
    assert!(e.cache.bytes() <= 128 * 1024);
    // raising the limit lets the next preload load everything
    e.configure(|c| c.memory_limit = 64 << 20);
    e.preload_blocking(&res.state, &FileFilter::new("", ""));
    assert!(e.cache.bytes() as u64 >= ix.raw_bytes());
    // lowering it evicts
    e.configure(|c| c.memory_limit = 64 * 1024);
    assert!(e.cache.bytes() <= 64 * 1024);
}

#[test]
fn preload_prefers_files_passing_the_filter() {
    let d = tempfile::tempdir().unwrap();
    let c = tempfile::tempdir().unwrap();
    for f in 0..20 {
        let body: String = (0..300)
            .map(|i| format!("py file {f} line {i} text\n"))
            .collect();
        write(d.path(), &format!("a{f}.py"), body.as_bytes());
        write(d.path(), &format!("b{f}.rs"), body.as_bytes());
    }
    let mut cf = cfg(c.path());
    cf.chunk_target = 1024;
    cf.preload = false;
    cf.memory_limit = 16 * 12 * 1024; // room for roughly the .rs files only
    let e = sift_core::Engine::new(cf);
    open(&e, d.path());
    let res = e.resolve(d.path().to_str().unwrap());
    let ix = res.state.index().unwrap();
    e.preload_blocking(&res.state, &FileFilter::new("rs", ""));
    let mut rs_loaded = 0;
    let mut py_loaded = 0;
    for fid in 0..ix.n_files() {
        let rec = ix.file_rec(fid);
        let loaded = (rec.first_chunk..rec.first_chunk + rec.n_chunks)
            .filter(|&c| e.cache.contains(ix.uid, c))
            .count();
        if ix.file_name(fid).ends_with(".rs") {
            rs_loaded += loaded;
        } else {
            py_loaded += loaded;
        }
    }
    assert!(rs_loaded > py_loaded, "rs {rs_loaded} py {py_loaded}");
}

#[test]
fn searching_during_preload_works() {
    let d = tempfile::tempdir().unwrap();
    let c = tempfile::tempdir().unwrap();
    for f in 0..80 {
        let body: String = (0..500)
            .map(|i| format!("f{f} l{i} common words and needle{} here\n", i % 9))
            .collect();
        write(d.path(), &format!("d{}/f{f}.txt", f % 4), body.as_bytes());
    }
    let mut cf = cfg(c.path());
    cf.preload = true;
    let e = sift_core::Engine::new(cf);
    open(&e, d.path());
    let res = e.resolve(d.path().to_str().unwrap());
    let ix = res.state.index().unwrap();
    // preload on a thread while several searches run
    let e2 = e.clone();
    let st = res.state.clone();
    let ix2 = ix.clone();
    let stop = std::sync::Arc::new(AtomicBool::new(false));
    let stop2 = stop.clone();
    let h = std::thread::spawn(move || {
        for g in 0..5 {
            e2.cache.clear();
            let _ = (&ix2, g);
            e2.preload_blocking(&st, &FileFilter::new("", ""));
        }
        stop2.store(true, Ordering::Relaxed);
    });
    let mut n = 0;
    while !stop.load(Ordering::Relaxed) || n < 3 {
        let o = search_only(&e, d.path(), &lit("needle4"));
        assert_eq!(o.summary.matches, 80 * 56, "run {n}");
        n += 1;
    }
    h.join().unwrap();
}

#[test]
fn disk_limit_evicts_whole_roots_lru() {
    let c = tempfile::tempdir().unwrap();
    let mut cf = cfg(c.path());
    cf.disk_limit = 0; // forces eviction of everything except the root just written
    let e = sift_core::Engine::new(cf);
    let mut roots = Vec::new();
    for i in 0..3 {
        let d = tempfile::tempdir().unwrap();
        write(d.path(), "a.txt", format!("root {i} content\n").as_bytes());
        open(&e, d.path());
        roots.push(d);
        std::thread::sleep(Duration::from_millis(20));
    }
    assert_eq!(
        index_files(c.path()).len(),
        1,
        "only the newest root is kept"
    );
}

#[test]
fn corrupt_index_is_rebuilt() {
    let d = tempfile::tempdir().unwrap();
    let c = tempfile::tempdir().unwrap();
    write(d.path(), "a.txt", b"needle\n");
    {
        let e = engine(c.path());
        open(&e, d.path());
    }
    let f = index_files(c.path()).remove(0);
    let mut bytes = std::fs::read(&f).unwrap();
    let n = bytes.len();
    bytes.truncate(n - 20);
    std::fs::write(&f, bytes).unwrap();
    {
        let e = engine(c.path());
        let o = search(&e, d.path(), &lit("needle"));
        assert_eq!(o.summary.plan, "disk");
        assert_eq!(o.files.len(), 1);
        let o2 = search_only(&e, d.path(), &lit("needle"));
        assert_eq!(o2.summary.plan, "index", "rebuilt after the search");
    } // Windows cannot overwrite a mapped file: everything is dropped here
      // garbage file
    std::fs::write(&f, b"not an index at all").unwrap();
    let e = engine(c.path());
    assert_eq!(search(&e, d.path(), &lit("needle")).summary.plan, "disk");
}

#[test]
fn clear_cache_removes_everything() {
    let d = tempfile::tempdir().unwrap();
    let c = tempfile::tempdir().unwrap();
    write(d.path(), "a.txt", b"needle\n");
    let e = engine(c.path());
    open(&e, d.path());
    search(&e, d.path(), &lit("needle"));
    assert!(!index_files(c.path()).is_empty());
    e.clear_cache();
    assert!(index_files(c.path()).is_empty());
    assert_eq!(e.cache.bytes(), 0);
    let o = search_only(&e, d.path(), &lit("needle"));
    assert_eq!(o.summary.plan, "disk");
}

#[test]
fn rebuild_reuses_unchanged_files_and_keeps_results_exact() {
    let d = tempfile::tempdir().unwrap();
    let c = tempfile::tempdir().unwrap();
    for i in 0..30 {
        write(
            d.path(),
            &format!("f{i}.txt"),
            format!("file {i}\nshared token\nunique{i}\n").as_bytes(),
        );
    }
    let e = engine(c.path());
    open(&e, d.path());
    write(d.path(), "f3.txt", b"file 3 changed\nbrand_new_token\n");
    let o = search(&e, d.path(), &lit("brand_new_token"));
    assert_eq!(o.files.len(), 1);
    let o = search_only(&e, d.path(), &lit("unique29"));
    assert_eq!(o.files.len(), 1);
    assert_eq!(o.summary.plan, "index");
    let o = search_only(&e, d.path(), &lit("unique3"));
    assert!(o.files.is_empty(), "f3's old content is gone");
    let o = search_only(&e, d.path(), &lit("shared token"));
    assert_eq!(o.files.len(), 29);
    assert!(o.summary.stale.is_empty());
}

#[test]
fn config_defaults_are_sane() {
    let c = Config::default();
    assert!(c.cache_enabled && c.preload && c.persist);
    assert_eq!(c.memory_limit, 2048 << 20);
    assert_eq!(c.disk_limit, 1 << 30);
    assert_eq!(c.zstd_level, 3);
    let _ = QuerySpec {
        query: String::new(),
        case: false,
        word: false,
        regex: false,
    };
}
