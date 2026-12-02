//! Differential property test: results planned through the index (and mixed
//! with direct disk scans of changed files) must equal a naive brute-force
//! line search exactly - for literals, case, whole word, regexes, substrings
//! that cut words, multi-token and punctuation-only queries.

mod common;

use common::*;
use proptest::prelude::*;
use sift_core::decode::decode;
use sift_core::filters::FileFilter;
use sift_core::hit::{format_hit, Hit};
use sift_core::matcher::{is_word_char, QuerySpec};
use sift_core::search::SearchParams;
use std::collections::BTreeMap;
use std::path::Path;

const LONG70: &str =
    "abcdefghijklmnopqrstuvwxyzabcdefghijklmnopqrstuvwxyzabcdefghijklmnopqrstuvwxyz";
const LONG_FOO: &str =
    "xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxfoobarxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx";

const PIECES: &[&str] = &[
    "foo",
    "bar",
    "Foo",
    "FOO",
    "fooBar",
    "foo_bar",
    "x",
    "y1",
    "é",
    "É",
    "日本",
    "naïve",
    "a_b",
    "123",
    " ",
    " ",
    "  ",
    "\t",
    ".",
    "(",
    ")",
    "->",
    "::",
    ",",
    "{",
    "-",
    "→",
    "😀",
    "\n",
    "\n",
    "\n",
    "\r\n",
    "\n\n",
    "foo.bar(",
    "Find12(",
    "FindThing(42)",
    "ab",
    "ba",
    "oo",
    "kK",
    "caf",
    "_",
    LONG70,
    LONG_FOO,
    "Hello",
    "hello",
    "HELLO world",
];

const REGEXES: &[&str] = &[
    "fo+",
    "foo\\w*",
    "\\bfoo\\b",
    "foo|bar",
    "(foo|bar)_?\\w",
    "x\\d*",
    "a.b",
    "^foo",
    "bar$",
    "\\w+\\(",
    "[A-Z]\\w+",
    "-> *\\w+",
    "é+",
    "日本.",
    "(?i)foo",
    "f[o0]+",
    "Find\\w+\\(\\d+\\)",
    "\\d+",
    "\\s+foo",
    "foo\\s*\\(",
    ".",
    "[^a-z ]+",
    "ba?r",
    "(a_b|a)+",
    "foo.*bar",
    "hel+o",
    "[Hh]ello\\b",
    "(?-i)Foo",
    "foo(bar)?",
    "a|ab",
    "->|::",
    "\\.\\w+",
];

const NAMES: &[&str] = &[
    "a.rs",
    "b.txt",
    "dir/c.rs",
    "dir/sub/d.txt",
    "e.py",
    "dir/sub/deeper/f.md",
];

fn piece() -> impl Strategy<Value = &'static str> {
    prop::sample::select(PIECES)
}

fn content() -> impl Strategy<Value = String> {
    prop::collection::vec(piece(), 0..70).prop_map(|v| v.concat())
}

fn tree_strategy() -> impl Strategy<Value = Vec<(String, String)>> {
    prop::collection::btree_map(prop::sample::select(NAMES), content(), 1..5)
        .prop_map(|m| m.into_iter().map(|(k, v)| (k.to_string(), v)).collect())
}

#[derive(Clone, Debug)]
struct Q {
    kind: u8,
    a: usize,
    b: usize,
    case: bool,
    word: bool,
    free: String,
}

fn q_strategy() -> impl Strategy<Value = Q> {
    (
        0u8..5,
        any::<usize>(),
        any::<usize>(),
        any::<bool>(),
        any::<bool>(),
        "[a-zA-Z_.()>: ,{-]{1,5}",
    )
        .prop_map(|(kind, a, b, case, word, free)| Q {
            kind,
            a,
            b,
            case,
            word,
            free,
        })
}

fn build_spec(q: &Q, tree: &[(String, String)]) -> QuerySpec {
    let all: Vec<&str> = tree
        .iter()
        .map(|(_, c)| c.as_str())
        .filter(|c| !c.is_empty())
        .collect();
    let (query, regex) = match q.kind {
        // a substring of real content (may cut words, cross punctuation)
        0 | 1 if !all.is_empty() => {
            let text = all[q.a % all.len()];
            let chars: Vec<(usize, char)> = text.char_indices().collect();
            let start = q.b % chars.len();
            let len = 1 + (q.a / 7) % 12;
            let end = (start + len).min(chars.len());
            let s = chars[start].0;
            let e = if end == chars.len() {
                text.len()
            } else {
                chars[end].0
            };
            (text[s..e].replace(['\n', '\r'], ""), false)
        }
        2 => (PIECES[q.a % PIECES.len()].trim().to_string(), false),
        3 => (REGEXES[q.a % REGEXES.len()].to_string(), true),
        _ => (q.free.clone(), false),
    };
    let query = if query.is_empty() {
        "foo".to_string()
    } else {
        query
    };
    QuerySpec {
        query,
        case: q.case,
        word: q.word,
        regex,
    }
}

// ---- the oracle -------------------------------------------------------------

fn oracle_line(spec: &QuerySpec, line: &str) -> Vec<(usize, usize)> {
    let mut out = Vec::new();
    if !spec.regex && (spec.case || spec.query.is_ascii()) {
        let (hay, needle) = if spec.case {
            (line.to_string(), spec.query.clone())
        } else {
            (line.to_ascii_lowercase(), spec.query.to_ascii_lowercase())
        };
        let mut pos = 0;
        while pos <= hay.len() {
            let Some(i) = hay[pos..].find(&needle) else {
                break;
            };
            let (s, e) = (pos + i, pos + i + needle.len());
            if spec.word {
                let b = line[..s].chars().next_back();
                let a = line[e..].chars().next();
                if b.is_some_and(is_word_char) || a.is_some_and(is_word_char) {
                    pos = s + line[s..].chars().next().map_or(1, char::len_utf8);
                    continue;
                }
            }
            out.push((s, e));
            pos = e;
        }
        return out;
    }
    let src = if spec.regex {
        spec.query.clone()
    } else {
        regex::escape(&spec.query)
    };
    if !spec.word {
        let re = regex::RegexBuilder::new(&src)
            .case_insensitive(!spec.case)
            .build()
            .unwrap();
        for m in re.find_iter(line) {
            if !m.is_empty() {
                out.push((m.start(), m.end()));
            }
        }
    } else {
        let flags = if spec.case { "" } else { "(?i)" };
        let re = fancy_regex::Regex::new(&format!("{flags}(?<!\\w)(?:{src})(?!\\w)")).unwrap();
        for m in re.find_iter(line) {
            let m = m.unwrap();
            if m.start() != m.end() {
                out.push((m.start(), m.end()));
            }
        }
    }
    out
}

type Expect = BTreeMap<String, (u64, Vec<Hit>)>;

fn walk_rel(root: &Path, dir: &Path, out: &mut Vec<String>) {
    for e in std::fs::read_dir(dir).unwrap().flatten() {
        let p = e.path();
        if p.is_dir() {
            walk_rel(root, &p, out);
        } else {
            out.push(
                p.strip_prefix(root)
                    .unwrap()
                    .to_string_lossy()
                    .replace('\\', "/"),
            );
        }
    }
}

fn oracle(root: &Path, spec: &QuerySpec) -> Expect {
    let filter = FileFilter::new("", "");
    let mut rels = Vec::new();
    walk_rel(root, root, &mut rels);
    rels.sort();
    let mut out = Expect::new();
    for rel in rels {
        let data = std::fs::read(root.join(&rel)).unwrap();
        if !filter.accepts_rel_path(&rel, data.len() as u64) {
            continue;
        }
        let Some(text) = decode(&data) else { continue };
        let mut lines: Vec<&str> = text.split('\n').collect();
        if text.ends_with('\n') || text.is_empty() {
            lines.pop();
        }
        let mut matches = 0u64;
        let mut hits = Vec::new();
        for (i, raw) in lines.iter().enumerate() {
            let line = raw.strip_suffix('\r').unwrap_or(raw);
            let spans = oracle_line(spec, line);
            if !spans.is_empty() {
                matches += spans.len() as u64;
                hits.push(format_hit(line, i as u32 + 1, &spans));
            }
        }
        if matches > 0 {
            out.insert(rel, (matches, hits));
        }
    }
    out
}

fn engine_result(root: &Path, o: &Out) -> Expect {
    let names = names(root, o);
    o.files
        .iter()
        .zip(names)
        .map(|(f, n)| {
            assert!(!f.truncated, "no limit should be hit");
            (n, (f.matches, f.hits.clone()))
        })
        .collect()
}

fn params_of(spec: &QuerySpec) -> SearchParams {
    SearchParams {
        spec: spec.clone(),
        filter: FileFilter::new("", ""),
        max_per_file: 1_000_000,
        max_total: 10_000_000,
    }
}

fn write_tree(root: &Path, tree: &[(String, String)]) {
    for (n, c) in tree {
        write(root, n, c.as_bytes());
    }
}

fn check(
    root: &Path,
    e: &std::sync::Arc<sift_core::Engine>,
    spec: &QuerySpec,
    label: &str,
) -> Result<(), TestCaseError> {
    let o = search_only(e, root, &params_of(spec));
    let got = engine_result(root, &o);
    let want = oracle(root, spec);
    prop_assert_eq!(
        &got,
        &want,
        "{} spec={:?} plan={} cand={}/{}",
        label,
        spec,
        o.summary.plan,
        o.summary.candidates,
        o.summary.total_chunks
    );
    Ok(())
}

fn engine_with(cache: &Path, chunk: usize, enabled: bool) -> std::sync::Arc<sift_core::Engine> {
    let mut c = cfg(cache);
    c.chunk_target = chunk;
    c.cache_enabled = enabled;
    sift_core::Engine::new(c)
}

proptest! {
    #![proptest_config(ProptestConfig { cases: 120, max_shrink_iters: 200, .. ProptestConfig::default() })]

    #[test]
    fn index_equals_bruteforce(
        tree in tree_strategy(),
        qs in prop::collection::vec(q_strategy(), 1..5),
        chunk in 24usize..700,
        edits in (any::<usize>(), content(), content()),
    ) {
        let root_dir = tempfile::tempdir().unwrap();
        let cache_dir = tempfile::tempdir().unwrap();
        let root = root_dir.path();
        write_tree(root, &tree);
        let specs: Vec<QuerySpec> = qs.iter().map(|q| build_spec(q, &tree)).collect();

        let e = engine_with(cache_dir.path(), chunk, true);
        let info = open(&e, root);
        prop_assert!(info.files as usize <= tree.len());
        let plain = engine_with(cache_dir.path(), chunk, false);

        // 1. fresh index
        for s in &specs {
            check(root, &e, s, "index")?;
            check(root, &plain, s, "disk")?;
        }

        // 2. change one file, add one, delete one: index + disk scans must agree
        let (pick, new_content, added) = edits;
        let victim = &tree[pick % tree.len()].0;
        write(root, victim, new_content.as_bytes());
        write(root, "added/new.rs", added.as_bytes());
        if tree.len() > 1 {
            let gone = &tree[(pick / 3 + 1) % tree.len()].0;
            if gone != victim {
                let _ = std::fs::remove_file(root.join(gone));
            }
        }
        for s in &specs {
            check(root, &e, s, "stale")?;
        }

        // 3. after the update everything is served from the index again
        let o = search(&e, root, &params_of(&specs[0]));
        let _ = o;
        for s in &specs {
            let o = search_only(&e, root, &params_of(s));
            prop_assert!(o.summary.stale.is_empty(), "stale after update: {:?}", o.summary.stale);
            prop_assert_eq!(o.summary.missing, 0);
            let got = engine_result(root, &o);
            prop_assert_eq!(&got, &oracle(root, s), "after update spec={:?}", s);
        }
    }
}

// ---- hand-written regressions of tricky cases ---------------------------------

fn run_fixed(files: &[(&str, &str)], chunk: usize, spec: QuerySpec) {
    let root_dir = tempfile::tempdir().unwrap();
    let cache_dir = tempfile::tempdir().unwrap();
    let root = root_dir.path();
    for (n, c) in files {
        write(root, n, c.as_bytes());
    }
    let e = engine_with(cache_dir.path(), chunk, true);
    open(&e, root);
    let o = search_only(&e, root, &params_of(&spec));
    assert_eq!(engine_result(root, &o), oracle(root, &spec), "{spec:?}");
}

fn spec(q: &str, case: bool, word: bool, regex: bool) -> QuerySpec {
    QuerySpec {
        query: q.into(),
        case,
        word,
        regex,
    }
}

#[test]
fn word_mode_with_non_ascii_neighbours() {
    let f = [("a.txt", "foo→ é→ →é foo é foo日本 x→foo→y\n")];
    for q in ["foo", "é", "→", "日本", "foo→"] {
        for w in [true, false] {
            for c in [true, false] {
                run_fixed(&f, 16, spec(q, c, w, false));
            }
        }
    }
}

#[test]
fn word_mode_non_ascii_token_glued_to_other_non_ascii_chars() {
    // "é→" is one dictionary token; whole-word "é" must still find it.
    let f = [
        (
            "a.txt", "é→
",
        ),
        (
            "b.txt", "→é
",
        ),
        (
            "c.txt", "zzz
",
        ),
        (
            "d.txt",
            "→日本→x
",
        ),
    ];
    for q in ["é", "→", "日本", "x"] {
        for c in [true, false] {
            run_fixed(&f, 8, spec(q, c, true, false));
            run_fixed(&f, 8, spec(q, c, false, false));
        }
    }
}

#[test]
fn query_cuts_long_token() {
    let long = format!("{}needle{}", "z".repeat(70), "q".repeat(20));
    let f = [("a.txt", long.as_str()), ("b.txt", "needle\nother\n")];
    for q in ["needle", "zzneedleqq", "needleq", "zneedle"] {
        run_fixed(&f, 32, spec(q, true, false, false));
        run_fixed(&f, 32, spec(q, false, true, false));
    }
    run_fixed(&f, 32, spec("z+needle", false, false, true));
}

#[test]
fn token_boundary_edge_cases() {
    let text = "foo.bar(x) foo_bar foo bar foobar barfoo\nFOO.BAR(X)\n";
    let f = [("a.rs", text)];
    for q in [
        "foo.bar(", ".bar(", "oo.ba", "bar(x", "o b", "foo bar", " foo", "foo ", "(x)", "r(", ".b",
    ] {
        for c in [true, false] {
            for w in [true, false] {
                run_fixed(&f, 20, spec(q, c, w, false));
            }
        }
    }
}

#[test]
fn punctuation_only_queries_scan_everything() {
    let f = [
        ("a.rs", "a->b\nc-d\n->\n{ }\n"),
        ("b.txt", "x => y\n:: ::\n"),
    ];
    for q in ["->", "{", "::", " ", "=>", "- ", ".", ">"] {
        run_fixed(&f, 8, spec(q, false, false, false));
        run_fixed(&f, 8, spec(q, true, true, false));
    }
}

#[test]
fn regex_edge_cases() {
    let f = [
        (
            "a.rs",
            "FindFoo(12)\nFind(1)\nxFindBar(3) FindBaz(4)\nfind7(9)\n",
        ),
        ("b.txt", "a\r\nb\r\nfoo bar\r\n"),
    ];
    for q in [
        r"Find\w+\(\d+\)",
        r"^$",
        r"x*",
        r"(?m)^b$",
        r"foo.*",
        r"a\sb",
        r"\r",
        r"[^a]\r?$",
        r"(?i)FIND\d",
        r"\bFind",
        "a|ab|abc",
    ] {
        for c in [true, false] {
            for w in [true, false] {
                run_fixed(&f, 24, spec(q, c, w, true));
            }
        }
    }
}

#[test]
fn unicode_case_folding_paths() {
    let f = [(
        "a.txt",
        "École école ÉCOLE ecole \u{212A}elvin Kelvin kelvin ſtop stop\n",
    )];
    for q in ["école", "École", "kelvin", "stop", "k", "ſ"] {
        for c in [true, false] {
            for w in [true, false] {
                run_fixed(&f, 30, spec(q, c, w, false));
                run_fixed(&f, 30, spec(q, c, w, true));
            }
        }
    }
}

#[test]
fn huge_line_and_crlf_and_no_trailing_newline() {
    let big = format!(
        "{}needle{}\r\nshort needle\r\nlast needle",
        "w".repeat(20_000),
        "v".repeat(3000)
    );
    let f = [("a.txt", big.as_str())];
    for chunk in [16, 4096, 65_536] {
        run_fixed(&f, chunk, spec("needle", false, false, false));
        run_fixed(&f, chunk, spec("needle", true, true, true));
    }
}
