//! Criterion benches. Corpus: `$SIFT_BENCH_ROOT` if set, else a synthetic tree.
//! Run: `cargo bench -p sift-core` (set SIFT_BENCH_ROOT to a real source tree).

use criterion::{criterion_group, criterion_main, Criterion};
use parking_lot::Mutex;
use sift_core::engine::{Config, Engine};
use sift_core::filters::FileFilter;
use sift_core::search::SearchParams;
use sift_core::QuerySpec;
use std::path::PathBuf;
use std::sync::atomic::AtomicBool;

fn corpus() -> (PathBuf, Option<tempfile::TempDir>) {
    if let Ok(r) = std::env::var("SIFT_BENCH_ROOT") {
        return (PathBuf::from(r), None);
    }
    let d = tempfile::tempdir().unwrap();
    for i in 0..1500 {
        let dir = d.path().join(format!("pkg{}", i % 30));
        std::fs::create_dir_all(&dir).unwrap();
        let mut s = String::new();
        for j in 0..120 {
            s.push_str(&format!(
                "    public int Compute{i}_{j}(Foo value) {{ return value.bar({j}) + Find{j}({i}); }}\n    // comment about widgets and handlers number {j}\n"
            ));
        }
        std::fs::write(dir.join(format!("File{i}.cs")), s).unwrap();
    }
    (d.path().to_path_buf(), Some(d))
}

fn params(q: &str, case: bool, word: bool, regex: bool) -> SearchParams {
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

fn bench(c: &mut Criterion) {
    let (root, _keep) = corpus();
    let root_s = root.to_string_lossy().into_owned();
    let cache = tempfile::tempdir().unwrap();
    let cfg = |dir: &std::path::Path| Config {
        cache_dir: dir.to_path_buf(),
        preload: false,
        ..Config::default()
    };
    let cancel = AtomicBool::new(false);

    let mut g = c.benchmark_group("index");
    g.sample_size(10);
    g.bench_function("build", |b| {
        b.iter(|| {
            let dir = tempfile::tempdir().unwrap();
            let e = Engine::new(cfg(dir.path()));
            e.open_folder(&root_s, &FileFilter::new("", ""), &|_, _| {}, &cancel)
                .unwrap();
        })
    });
    g.finish();

    let e = Engine::new(cfg(cache.path()));
    e.open_folder(&root_s, &FileFilter::new("", ""), &|_, _| {}, &cancel)
        .unwrap();
    let queries: [(&str, SearchParams); 8] = [
        ("rare_literal", params("Compute7_99(", true, false, false)),
        ("common_word", params("value", false, false, false)),
        ("substring", params("ompute1", false, false, false)),
        ("multi_token", params("value.bar(", false, false, false)),
        ("case_sensitive", params("Foo", true, false, false)),
        ("whole_word", params("widgets", false, true, false)),
        ("regex", params(r"Find\w+\(\d+\)", false, false, true)),
        ("non_word", params("->", false, false, false)),
    ];
    let mut g = c.benchmark_group("query");
    g.sample_size(20);
    for (name, p) in &queries {
        g.bench_function(*name, |b| {
            b.iter(|| {
                let n = Mutex::new(0usize);
                let _ = e.search(&root_s, p, &cancel, &|batch| *n.lock() += batch.len());
                let x = *n.lock();
                x
            })
        });
    }
    g.finish();
}

criterion_group!(benches, bench);
criterion_main!(benches);
