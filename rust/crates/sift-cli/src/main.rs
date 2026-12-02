//! `sift-engine`: command line front end of the Sift 2 engine.
//!
//!   sift-engine search ROOT QUERY [-c] [-w] [-r] [-i cs,json] [--skip ...] [--json]
//!   sift-engine index ROOT
//!   sift-engine serve

use clap::{Parser, Subcommand};
use serde_json::json;
use sift_core::cache_dir::absolute_root;
use sift_core::engine::{Config, Engine, UpdateRequest};
use sift_core::filters::{default_skip, FileFilter};
use sift_core::hit::FileResult;
use sift_core::search::SearchParams;
use sift_core::server::{done_event, event, serve};
use sift_core::QuerySpec;
use std::io::{BufWriter, Write};
use std::path::PathBuf;
use std::process::ExitCode;
use std::sync::atomic::AtomicBool;
use std::sync::Mutex;

#[derive(Parser)]
#[command(
    name = "sift-engine",
    version,
    about = "Fast find-in-files engine (dictionary index over compressed chunks)"
)]
struct Cli {
    #[command(subcommand)]
    cmd: Cmd,
}

#[derive(Subcommand)]
enum Cmd {
    /// Search a folder.
    Search {
        root: String,
        query: String,
        /// Match case.
        #[arg(short = 'c', long)]
        case: bool,
        /// Whole word.
        #[arg(short = 'w', long)]
        word: bool,
        /// Treat the query as a regular expression.
        #[arg(short = 'r', long)]
        regex: bool,
        /// Extensions or file names, e.g. "cs,json" ('*' = every text file).
        #[arg(short = 'i', long, default_value = "")]
        include: String,
        /// Folder names never entered (default: the built-in list; "" = none).
        #[arg(long)]
        skip: Option<String>,
        /// Print JSON lines (the serve protocol's files/done events).
        #[arg(long)]
        json: bool,
        #[arg(long, default_value_t = 1000)]
        max_per_file: usize,
        #[arg(long, default_value_t = 50_000)]
        max_total: usize,
        /// Cache folder (default: per-user location).
        #[arg(long)]
        cache_dir: Option<PathBuf>,
        /// Ignore the index, read files from disk.
        #[arg(long)]
        no_index: bool,
        /// Do not refresh the index after the search.
        #[arg(long)]
        no_update: bool,
        /// Build the index if there is none (otherwise a one-shot search does not).
        #[arg(long)]
        build: bool,
        /// Worker threads (0 = one per core).
        #[arg(short = 'j', long, default_value_t = 0)]
        threads: usize,
    },
    /// Build or refresh the index of a folder and print statistics.
    Index {
        root: String,
        #[arg(short = 'i', long, default_value = "")]
        include: String,
        #[arg(long)]
        skip: Option<String>,
        #[arg(long)]
        cache_dir: Option<PathBuf>,
        /// zstd level.
        #[arg(long, default_value_t = 3)]
        level: i32,
        /// Delete the existing index first.
        #[arg(long)]
        force: bool,
        #[arg(long)]
        json: bool,
        #[arg(short = 'j', long, default_value_t = 0)]
        threads: usize,
    },
    /// Run the JSON-lines protocol on stdin/stdout.
    Serve {
        #[arg(long)]
        cache_dir: Option<PathBuf>,
    },
}

fn main() -> ExitCode {
    let cli = Cli::parse();
    match cli.cmd {
        Cmd::Serve { cache_dir } => {
            let mut cfg = Config::default();
            if let Some(d) = cache_dir {
                cfg.cache_dir = d;
            }
            let engine = Engine::new(cfg);
            let stdin = std::io::stdin();
            match serve(engine, stdin.lock(), std::io::stdout()) {
                Ok(()) => ExitCode::SUCCESS,
                Err(e) => {
                    eprintln!("sift-engine: {e}");
                    ExitCode::from(2)
                }
            }
        }
        Cmd::Index {
            root,
            include,
            skip,
            cache_dir,
            level,
            force,
            json,
            threads,
        } => {
            let mut cfg = Config {
                preload: false,
                threads,
                zstd_level: level,
                ..Config::default()
            };
            if let Some(d) = cache_dir {
                cfg.cache_dir = d;
            }
            let filter = FileFilter::new(&include, &skip.unwrap_or_else(default_skip));
            let engine = Engine::new(cfg);
            if force {
                let res = engine.resolve(&root);
                let _ = std::fs::remove_file(&res.state.path);
            }
            let started = std::time::Instant::now();
            let last = Mutex::new(std::time::Instant::now());
            let progress = |done: u64, total: u64| {
                let mut l = last.lock().unwrap();
                if l.elapsed().as_millis() > 500 && !json {
                    *l = std::time::Instant::now();
                    eprint!("\rindexing {done}/{total} files");
                }
            };
            let cancel = AtomicBool::new(false);
            match engine.open_folder(&root, &filter, &progress, &cancel) {
                Ok(Some(i)) => {
                    if !json {
                        eprintln!();
                    }
                    let ratio = if i.raw_bytes > 0 {
                        i.disk_bytes as f64 / i.raw_bytes as f64
                    } else {
                        0.0
                    };
                    if json {
                        println!(
                            "{}",
                            json!({"root": absolute_root(&root), "files": i.files, "raw_bytes": i.raw_bytes,
                                   "disk_bytes": i.disk_bytes, "tokens": i.tokens, "chunks": i.chunks,
                                   "elapsed_ms": started.elapsed().as_millis() as u64, "rebuilt": i.rebuilt})
                        );
                    } else {
                        println!("root:        {}", absolute_root(&root));
                        println!("files:       {}", i.files);
                        println!("raw text:    {} bytes", i.raw_bytes);
                        println!(
                            "index:       {} bytes ({:.1}% of raw)",
                            i.disk_bytes,
                            ratio * 100.0
                        );
                        println!("tokens:      {}", i.tokens);
                        println!("chunks:      {}", i.chunks);
                        println!(
                            "time:        {} ms ({})",
                            started.elapsed().as_millis(),
                            if i.rebuilt {
                                "built"
                            } else {
                                "already current"
                            }
                        );
                    }
                    ExitCode::SUCCESS
                }
                Ok(None) => ExitCode::SUCCESS,
                Err(e) => {
                    eprintln!("sift-engine: {e}");
                    ExitCode::from(2)
                }
            }
        }
        Cmd::Search {
            root,
            query,
            case,
            word,
            regex,
            include,
            skip,
            json,
            max_per_file,
            max_total,
            cache_dir,
            no_index,
            no_update,
            build,
            threads,
        } => {
            let mut cfg = Config {
                preload: false,
                threads,
                cache_enabled: !no_index,
                ..Config::default()
            };
            if let Some(d) = cache_dir {
                cfg.cache_dir = d;
            }
            let engine = Engine::new(cfg);
            let params = SearchParams {
                spec: QuerySpec {
                    query,
                    case,
                    word,
                    regex,
                },
                filter: FileFilter::new(&include, &skip.unwrap_or_else(default_skip)),
                max_per_file,
                max_total,
            };
            let out = Mutex::new(BufWriter::new(std::io::stdout()));
            let display = absolute_root(&root);
            let on_files = |batch: Vec<FileResult>| {
                let mut o = out.lock().unwrap();
                if json {
                    let files = serde_json::to_value(&batch).unwrap();
                    let _ = writeln!(
                        o,
                        "{}",
                        event(&json!(1), "files", json!({ "files": files }))
                    );
                } else {
                    for f in &batch {
                        let rel = f
                            .path
                            .strip_prefix(&display)
                            .unwrap_or(&f.path)
                            .trim_start_matches(['/', '\\']);
                        for h in &f.hits {
                            let _ = writeln!(o, "{rel}:{}:{}: {}", h.line, h.col, h.text);
                        }
                    }
                }
            };
            let cancel = AtomicBool::new(false);
            let res = engine.search(&root, &params, &cancel, &on_files);
            let _ = out.lock().unwrap().flush();
            match res {
                Ok((s, upd)) => {
                    if json {
                        println!("{}", done_event(&json!(1), &s));
                    } else {
                        eprintln!(
                            "{} matches in {} files ({} plan, {}/{} chunks, {} read from disk, {:.1} ms)",
                            s.matches, s.files, s.plan, s.candidates, s.total_chunks, s.disk_files, s.elapsed_ms
                        );
                    }
                    if let Some(u) = upd {
                        let had_index = u.state.index().is_some();
                        if !no_update && (had_index || build) {
                            let u = UpdateRequest { ..u };
                            let p = |_: u64, _: u64| {};
                            if let Err(e) = engine.update(&u, &p, &AtomicBool::new(false)) {
                                eprintln!("sift-engine: index update failed: {e}");
                            }
                        }
                    }
                    if s.matches > 0 {
                        ExitCode::SUCCESS
                    } else {
                        ExitCode::from(1)
                    }
                }
                Err(e) => {
                    eprintln!("{e}");
                    ExitCode::from(2)
                }
            }
        }
    }
}
