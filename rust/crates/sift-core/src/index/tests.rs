use super::*;
use crate::filters::FileFilter;
use crate::tokenize::{for_each_token, MAX_TOKEN};
use std::collections::{BTreeMap, BTreeSet};
use std::path::Path;
use std::sync::atomic::AtomicBool;

fn files_of(root: &Path, names: &[&str]) -> Vec<BuildFile> {
    names
        .iter()
        .map(|n| {
            let md = std::fs::metadata(root.join(n)).unwrap();
            BuildFile {
                rel: n.to_string(),
                size: md.len(),
                mtime_ns: crate::walk::mtime_ns(&md),
                source: Source::Disk(root.join(n)),
            }
        })
        .collect()
}

fn build_with(
    files: Vec<BuildFile>,
    old: Option<&Index>,
    opts: &BuildOptions,
) -> (Index, BuildStats) {
    let (v, st) = build_to_vec(
        "r",
        &FileFilter::new("*", ""),
        files,
        old,
        opts,
        &|_, _| {},
        &AtomicBool::new(false),
    )
    .unwrap();
    (Index::from_vec(v).unwrap(), st)
}

fn build(root: &Path, names: &[&str], chunk: usize) -> Index {
    let opts = BuildOptions {
        chunk_target: chunk,
        ..Default::default()
    };
    build_with(files_of(root, names), None, &opts).0
}

fn put(root: &Path, name: &str, data: &[u8]) {
    let p = root.join(name);
    std::fs::create_dir_all(p.parent().unwrap()).unwrap();
    std::fs::write(p, data).unwrap();
}

fn file_text(ix: &Index, fid: usize) -> String {
    let rec = ix.file_rec(fid);
    let mut r = ix.reader().unwrap();
    let mut out = Vec::new();
    let mut buf = Vec::new();
    for c in rec.first_chunk..rec.first_chunk + rec.n_chunks {
        let cr = r.read(c as usize, &mut buf).unwrap();
        assert_eq!(cr.byte_off as usize, out.len());
        assert_eq!(cr.file_id as usize, fid);
        out.extend_from_slice(&buf);
    }
    assert_eq!(out.len() as u64, rec.text_len);
    String::from_utf8(out).unwrap()
}

#[test]
fn roundtrip_text_and_line_numbers() {
    let d = tempfile::tempdir().unwrap();
    let big = format!("short\n{}\ntail\n", "x".repeat(300));
    put(d.path(), "a.txt", b"one\ntwo\r\nthree\nfour no newline");
    put(d.path(), "b.txt", big.as_bytes());
    put(
        d.path(),
        "c.txt",
        "caf\u{e9} \u{1F600}\n\n\nlast\n".as_bytes(),
    );
    put(d.path(), "empty.txt", b"");
    let ix = build(d.path(), &["a.txt", "b.txt", "c.txt", "empty.txt"], 16);
    assert_eq!(ix.n_files(), 4);
    let fid = |n: &str| ix.find_file(n).unwrap();
    assert_eq!(
        file_text(&ix, fid("a.txt")),
        "one\ntwo\r\nthree\nfour no newline"
    );
    assert_eq!(file_text(&ix, fid("b.txt")), big);
    assert_eq!(
        file_text(&ix, fid("c.txt")),
        "caf\u{e9} \u{1F600}\n\n\nlast\n"
    );
    assert_eq!(ix.file_rec(fid("empty.txt")).n_chunks, 0);
    let mut r = ix.reader().unwrap();
    let mut buf = Vec::new();
    for name in ["a.txt", "b.txt", "c.txt"] {
        let rec = ix.file_rec(fid(name));
        let mut lines_before = 0u32;
        for c in rec.first_chunk..rec.first_chunk + rec.n_chunks {
            let cr = r.read(c as usize, &mut buf).unwrap();
            assert_eq!(cr.first_line, lines_before);
            lines_before += buf.iter().filter(|&&b| b == b'\n').count() as u32;
            if cr.byte_off as usize + buf.len() < rec.text_len as usize {
                assert_eq!(*buf.last().unwrap(), b'\n', "chunks are cut on line breaks");
            }
        }
    }
    let rec = ix.file_rec(fid("b.txt"));
    let sizes: Vec<u32> = (rec.first_chunk..rec.first_chunk + rec.n_chunks)
        .map(|c| ix.chunk_rec(c as usize).raw_len)
        .collect();
    assert!(
        sizes.contains(&301),
        "huge line is a chunk of its own: {sizes:?}"
    );
}

#[test]
fn dictionary_is_frequency_ordered_and_lookups_match_bruteforce() {
    let d = tempfile::tempdir().unwrap();
    let mut names = vec![];
    for i in 0..12 {
        let n = format!("f{i}.rs");
        let body = format!(
            "fn common_{i}() {{ let value = Value::new(\"Hello\"); println!(value); }}\nstruct S{i};\nwithin_{} xx_{i}\n",
            i % 3
        );
        put(d.path(), &n, body.as_bytes());
        names.push(n);
    }
    let refs: Vec<&str> = names.iter().map(String::as_str).collect();
    let ix = build(d.path(), &refs, 64);
    let dfs: Vec<usize> = (0..ix.n_tokens()).map(|t| ix.postings(t).df()).collect();
    assert!(dfs.windows(2).all(|w| w[0] >= w[1]), "{dfs:?}");
    let mut want: BTreeMap<Vec<u8>, BTreeSet<u32>> = BTreeMap::new();
    let mut r = ix.reader().unwrap();
    let mut buf = Vec::new();
    for c in 0..ix.n_chunks() {
        r.read(c, &mut buf).unwrap();
        for_each_token(&buf.to_ascii_lowercase(), |t| {
            if t.len() <= MAX_TOKEN {
                want.entry(t.to_vec()).or_default().insert(c as u32);
            }
        });
    }
    assert_eq!(want.len(), ix.n_tokens());
    for t in 0..ix.n_tokens() {
        let tok = ix.token(t).to_vec();
        assert_eq!(ix.lookup_exact(&tok), Some(t as u32));
        let got: BTreeSet<u32> = ix.postings(t).to_vec().into_iter().collect();
        assert_eq!(
            got,
            want[&tok],
            "postings of {}",
            String::from_utf8_lossy(&tok)
        );
    }
    assert_eq!(ix.lookup_exact(b"nope_nope"), None);
    let sorted = |mut v: Vec<u32>| {
        v.sort();
        v
    };
    for needle in [
        "val", "common", "e", "within_", "_1", "xx", "s1", "zzz", "hello", "o",
    ] {
        let n = needle.as_bytes();
        let ids = |f: &dyn Fn(&[u8]) -> bool| -> Vec<u32> {
            (0..ix.n_tokens() as u32)
                .filter(|&t| f(ix.token(t as usize)))
                .collect()
        };
        assert_eq!(
            sorted(ix.lookup_prefix(n)),
            ids(&|t| t.starts_with(n)),
            "prefix {needle}"
        );
        assert_eq!(
            sorted(ix.lookup_scan(n, true)),
            ids(&|t| t.ends_with(n)),
            "suffix {needle}"
        );
        assert_eq!(
            sorted(ix.lookup_scan(n, false)),
            ids(&|t| t.windows(n.len()).any(|w| w == n)),
            "substring {needle}"
        );
    }
}

#[test]
fn long_tokens_are_flagged_not_indexed() {
    let d = tempfile::tempdir().unwrap();
    let t64 = "a".repeat(64);
    let t65 = "b".repeat(65);
    put(d.path(), "x.txt", format!("{t64}\nshort\n").as_bytes());
    put(d.path(), "y.txt", format!("{t65}\nshort\n").as_bytes());
    let ix = build(d.path(), &["x.txt", "y.txt"], 1 << 20);
    assert!(ix.lookup_exact(t64.as_bytes()).is_some());
    assert!(ix.lookup_exact(t65.as_bytes()).is_none());
    let long: Vec<u32> = ix.long_chunks().collect();
    assert_eq!(long.len(), 1);
    let cr = ix.chunk_rec(long[0] as usize);
    assert_eq!(cr.file_id as usize, ix.find_file("y.txt").unwrap());
    assert_eq!(cr.flags & CHUNK_LONG, CHUNK_LONG);
}

#[test]
fn binary_files_are_recorded_and_not_indexed() {
    let d = tempfile::tempdir().unwrap();
    put(d.path(), "bin.txt", b"abc\0def");
    put(d.path(), "ok.txt", b"hello\n");
    let ix = build(d.path(), &["bin.txt", "ok.txt"], 1 << 20);
    let fid = ix.find_file("bin.txt").unwrap();
    assert_eq!(ix.file_rec(fid).flags & FILE_BINARY, FILE_BINARY);
    assert_eq!(ix.file_rec(fid).n_chunks, 0);
    assert_eq!(ix.lookup_exact(b"abc"), None);
    assert_eq!(ix.find_file("zzz"), None);
    assert_eq!(ix.lower_bound_file("c"), ix.find_file("ok.txt").unwrap());
}

#[test]
fn files_are_sorted_by_path() {
    let d = tempfile::tempdir().unwrap();
    put(d.path(), "b.txt", b"b\n");
    put(d.path(), "a/z.txt", b"z\n");
    put(d.path(), "a.txt", b"a\n");
    let mut files = files_of(d.path(), &["b.txt", "a/z.txt", "a.txt"]);
    files.reverse();
    let (ix, _) = build_with(files, None, &BuildOptions::default());
    let names: Vec<&str> = (0..ix.n_files()).map(|i| ix.file_name(i)).collect();
    let mut sorted = names.clone();
    sorted.sort();
    assert_eq!(names, sorted);
    assert_eq!(names.len(), 3);
}

#[test]
fn corrupt_files_are_rejected() {
    let d = tempfile::tempdir().unwrap();
    put(d.path(), "a.txt", b"hello world\n");
    let (v, _) = build_to_vec(
        "r",
        &FileFilter::new("*", ""),
        files_of(d.path(), &["a.txt"]),
        None,
        &BuildOptions::default(),
        &|_, _| {},
        &AtomicBool::new(false),
    )
    .unwrap();
    assert!(Index::from_vec(v.clone()).is_ok());
    assert!(Index::from_vec(v[..v.len() - 1].to_vec()).is_err());
    assert!(Index::from_vec(v[..100].to_vec()).is_err());
    assert!(Index::from_vec(vec![]).is_err());
    let mut bad = v.clone();
    bad[3] ^= 0xff;
    assert!(Index::from_vec(bad).is_err(), "magic");
    let mut bad = v.clone();
    bad[16] ^= 0x01;
    assert!(Index::from_vec(bad).is_err(), "header checksum");
    let mut bad = v.clone();
    let n = bad.len();
    bad[n - 3] ^= 1;
    assert!(Index::from_vec(bad).is_err(), "trailer");
    let mut bad = v;
    bad.extend_from_slice(&[0; 8]);
    assert!(Index::from_vec(bad).is_err(), "length");
}

#[test]
fn incremental_build_equals_full_build() {
    let d = tempfile::tempdir().unwrap();
    let mut names = vec![];
    for i in 0..40 {
        let n = format!("f{i}.txt");
        put(
            d.path(),
            &n,
            format!("file {i}\nshared words are shared\nunique_{i} token\n")
                .repeat(5)
                .as_bytes(),
        );
        names.push(n);
    }
    let refs: Vec<&str> = names.iter().map(String::as_str).collect();
    let opts = BuildOptions {
        chunk_target: 128,
        ..Default::default()
    };
    let old = build(d.path(), &refs, 128);
    put(d.path(), "f7.txt", b"changed content only\n");
    put(d.path(), "new.txt", b"brand new file\n");
    let mut all = refs.clone();
    all.push("new.txt");
    let mut files = files_of(d.path(), &all);
    for f in files.iter_mut() {
        if f.rel != "f7.txt" && f.rel != "new.txt" {
            f.source = Source::Old(old.find_file(&f.rel).unwrap() as u32);
        }
    }
    let (inc, stats) = build_with(files, Some(&old), &opts);
    assert_eq!(stats.reused_files, 39);
    let (full, _) = build_with(files_of(d.path(), &all), None, &opts);
    assert_eq!(inc.n_files(), full.n_files());
    assert_eq!(inc.n_tokens(), full.n_tokens());
    for t in 0..full.n_tokens() {
        assert_eq!(inc.token(t), full.token(t));
        assert_eq!(inc.postings(t).to_vec(), full.postings(t).to_vec());
    }
    for f in 0..full.n_files() {
        assert_eq!(inc.file_name(f), full.file_name(f));
        assert_eq!(file_text(&inc, f), file_text(&full, f));
    }
}

#[test]
fn dictionary_shrinks_chunk_data() {
    let d = tempfile::tempdir().unwrap();
    let mut names = vec![];
    for i in 0..300 {
        let n = format!("m{i}.cs");
        let body = format!(
            "using System;\nnamespace Game.Module{i}\n{{\n    public class Component{i} : MonoBehaviour\n    {{\n        private int value{i};\n        public void Update() {{ Debug.Log(\"tick {i}\"); }}\n    }}\n}}\n"
        );
        put(d.path(), &n, body.as_bytes());
        names.push(n);
    }
    let refs: Vec<&str> = names.iter().map(String::as_str).collect();
    let with = build(d.path(), &refs, 16384);
    let opts = BuildOptions {
        dict_size: 0,
        ..Default::default()
    };
    let (without, _) = build_with(files_of(d.path(), &refs), None, &opts);
    assert_eq!(without.dict_len(), 0);
    if with.dict_len() > 0 {
        let cd = |i: &Index| i.header.sections[format::Sec::ChunkData as usize].1;
        assert!(
            cd(&with) < cd(&without),
            "{} !< {}",
            cd(&with),
            cd(&without)
        );
    }
    for f in [0usize, 150, 299] {
        assert_eq!(file_text(&with, f), file_text(&without, f));
    }
}

#[test]
fn file_backed_index_commit_and_open() {
    let d = tempfile::tempdir().unwrap();
    let c = tempfile::tempdir().unwrap();
    put(d.path(), "a.txt", b"hello world\nsecond line\n");
    let final_path = c.path().join("x.sidx");
    let (tmp, _) = build_to_temp(
        &final_path,
        "r",
        &FileFilter::new("*", ""),
        files_of(d.path(), &["a.txt"]),
        None,
        &BuildOptions::default(),
        &|_, _| {},
        &AtomicBool::new(false),
    )
    .unwrap();
    assert!(tmp.exists() && !final_path.exists());
    commit(&tmp, &final_path).unwrap();
    assert!(!tmp.exists());
    let ix = Index::open(&final_path).unwrap();
    assert_eq!(ix.meta.root, "r");
    assert_eq!(file_text(&ix, 0), "hello world\nsecond line\n");
}

#[test]
fn cancelled_build_leaves_no_file() {
    let d = tempfile::tempdir().unwrap();
    let c = tempfile::tempdir().unwrap();
    put(d.path(), "a.txt", b"x\n");
    let final_path = c.path().join("x.sidx");
    let r = build_to_temp(
        &final_path,
        "r",
        &FileFilter::new("*", ""),
        files_of(d.path(), &["a.txt"]),
        None,
        &BuildOptions::default(),
        &|_, _| {},
        &AtomicBool::new(true),
    );
    assert!(r.is_err());
    assert_eq!(std::fs::read_dir(c.path()).unwrap().count(), 0);
}

#[test]
fn common_tokens_get_smallest_ids() {
    let d = tempfile::tempdir().unwrap();
    let mut names = vec![];
    for i in 0..64 {
        let n = format!("f{i}.txt");
        put(d.path(), &n, format!("everywhere rare{i}\n").as_bytes());
        names.push(n);
    }
    let refs: Vec<&str> = names.iter().map(String::as_str).collect();
    let ix = build(d.path(), &refs, 1 << 20);
    let t = ix.lookup_exact(b"everywhere").unwrap() as usize;
    assert_eq!(t, 0);
    assert_eq!(ix.postings(t).df(), 64);
    assert_eq!(ix.n_chunks(), 64);
}
