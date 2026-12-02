//! Protocol tests: drive `serve` in-process through a pipe.

mod common;

use common::*;
use serde_json::{json, Value};
use sift_core::server::serve;
use std::io::{BufReader, Read, Write};
use std::sync::mpsc;
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

struct Pipe {
    rx: mpsc::Receiver<Vec<u8>>,
    buf: Vec<u8>,
    pos: usize,
}

impl Read for Pipe {
    fn read(&mut self, out: &mut [u8]) -> std::io::Result<usize> {
        if self.pos >= self.buf.len() {
            match self.rx.recv() {
                Ok(b) => {
                    self.buf = b;
                    self.pos = 0;
                }
                Err(_) => return Ok(0),
            }
        }
        let n = out.len().min(self.buf.len() - self.pos);
        out[..n].copy_from_slice(&self.buf[self.pos..self.pos + n]);
        self.pos += n;
        Ok(n)
    }
}

#[derive(Clone)]
struct Out(Arc<Mutex<Vec<u8>>>);
impl Write for Out {
    fn write(&mut self, b: &[u8]) -> std::io::Result<usize> {
        self.0.lock().unwrap().extend_from_slice(b);
        Ok(b.len())
    }
    fn flush(&mut self) -> std::io::Result<()> {
        Ok(())
    }
}

struct Srv {
    tx: Option<mpsc::Sender<Vec<u8>>>,
    out: Out,
    h: Option<std::thread::JoinHandle<()>>,
}

impl Srv {
    fn start(engine: Arc<sift_core::Engine>) -> Srv {
        let (tx, rx) = mpsc::channel();
        let out = Out(Arc::new(Mutex::new(Vec::new())));
        let o2 = out.clone();
        let h = std::thread::spawn(move || {
            serve(
                engine,
                BufReader::new(Pipe {
                    rx,
                    buf: vec![],
                    pos: 0,
                }),
                o2,
            )
            .unwrap();
        });
        Srv {
            tx: Some(tx),
            out,
            h: Some(h),
        }
    }

    fn send(&self, v: Value) {
        let mut s = v.to_string();
        s.push('\n');
        self.tx.as_ref().unwrap().send(s.into_bytes()).unwrap();
    }

    fn send_raw(&self, s: &str) {
        self.tx
            .as_ref()
            .unwrap()
            .send(format!("{s}\n").into_bytes())
            .unwrap();
    }

    fn events(&self) -> Vec<Value> {
        let b = self.out.0.lock().unwrap().clone();
        String::from_utf8(b)
            .unwrap()
            .lines()
            .map(|l| {
                serde_json::from_str(l)
                    .unwrap_or_else(|e| panic!("stdout line is not JSON: {l:?}: {e}"))
            })
            .collect()
    }

    fn wait(&self, what: &str, f: impl Fn(&[Value]) -> bool) -> Vec<Value> {
        let t = Instant::now();
        loop {
            let ev = self.events();
            if f(&ev) {
                return ev;
            }
            assert!(
                t.elapsed() < Duration::from_secs(30),
                "timeout waiting for {what}; got {ev:#?}"
            );
            std::thread::sleep(Duration::from_millis(5));
        }
    }

    fn wait_ev(&self, id: i64, ev: &str) -> Value {
        let all = self.wait(&format!("{ev} of {id}"), |e| {
            e.iter().any(|x| x["id"] == id && x["ev"] == ev)
        });
        all.into_iter()
            .find(|x| x["id"] == id && x["ev"] == ev)
            .unwrap()
    }

    fn finish(mut self) -> Vec<Value> {
        drop(self.tx.take());
        self.h.take().unwrap().join().unwrap();
        self.events()
    }
}

fn of(ev: &[Value], id: i64, name: &str) -> Vec<Value> {
    ev.iter()
        .filter(|e| e["id"] == id && e["ev"] == name)
        .cloned()
        .collect()
}

fn search_req(id: i64, root: &std::path::Path, q: &str) -> Value {
    json!({"id": id, "cmd": "search", "root": root.to_str().unwrap(), "query": q, "case": false, "word": false,
           "regex": false, "include": "", "skip": ".git node_modules", "max_per_file": 1000, "max_total": 50000})
}

fn sample(root: &std::path::Path) {
    write(
        root,
        "src/Player.cs",
        b"class Player : MonoBehaviour\n{\n    void Update() {}\n}\n",
    );
    write(root, "src/Enemy.cs", b"class Enemy : Player\n{\n}\n");
    write(root, "readme.md", b"# game\nPlayer docs\n");
}

#[test]
fn open_folder_search_done_shapes() {
    let d = tempfile::tempdir().unwrap();
    let c = tempfile::tempdir().unwrap();
    sample(d.path());
    let s = Srv::start(engine(c.path()));
    s.send(json!({"id": 1, "cmd": "open_folder", "root": d.path().to_str().unwrap(), "include": "", "skip": ".git node_modules"}));
    let ready = s.wait_ev(1, "index_ready");
    for k in [
        "root",
        "files",
        "raw_bytes",
        "disk_bytes",
        "tokens",
        "chunks",
        "elapsed_ms",
    ] {
        assert!(ready.get(k).is_some(), "index_ready misses {k}");
    }
    assert_eq!(ready["files"], 3);
    s.send(search_req(2, d.path(), "Player"));
    let done = s.wait_ev(2, "done");
    for k in [
        "files",
        "matches",
        "lines_sent",
        "elapsed_ms",
        "plan",
        "candidates",
        "total_chunks",
        "cancelled",
    ] {
        assert!(done.get(k).is_some(), "done misses {k}");
    }
    assert_eq!(done["files"], 3);
    assert_eq!(done["matches"], 3);
    assert_eq!(done["lines_sent"], 3);
    assert_eq!(done["plan"], "index");
    assert_eq!(done["cancelled"], false);
    let ev = s.finish();
    let files: Vec<Value> = of(&ev, 2, "files")
        .into_iter()
        .flat_map(|e| e["files"].as_array().unwrap().clone())
        .collect();
    assert_eq!(files.len(), 3);
    let p = files
        .iter()
        .find(|f| f["path"].as_str().unwrap().ends_with("Player.cs"))
        .unwrap();
    assert_eq!(p["matches"], 1);
    assert_eq!(p["truncated"], false);
    assert_eq!(p["hits"][0]["line"], 1);
    assert_eq!(p["hits"][0]["col"], 7);
    assert_eq!(p["hits"][0]["text"], "class Player : MonoBehaviour");
    assert_eq!(p["hits"][0]["spans"], json!([[6, 12]]));
    // done comes after every files event of that search
    let pos_done = ev
        .iter()
        .position(|e| e["id"] == 2 && e["ev"] == "done")
        .unwrap();
    assert!(ev
        .iter()
        .enumerate()
        .filter(|(_, e)| e["id"] == 2 && e["ev"] == "files")
        .all(|(i, _)| i < pos_done));
    // every event line carries an id and an ev
    assert!(ev
        .iter()
        .all(|e| e.get("id").is_some() && e["ev"].is_string()));
}

#[test]
fn every_search_ends_with_exactly_one_done() {
    let d = tempfile::tempdir().unwrap();
    let c = tempfile::tempdir().unwrap();
    for i in 0..150 {
        write(
            d.path(),
            &format!("d{}/f{i}.txt", i % 5),
            "needle in a haystack\n".repeat(200).as_bytes(),
        );
    }
    let s = Srv::start(engine(c.path()));
    s.send(json!({"id": 1, "cmd": "open_folder", "root": d.path().to_str().unwrap()}));
    s.wait_ev(1, "index_ready");
    for id in 10..18 {
        s.send(search_req(id, d.path(), "needle"));
    }
    s.send(json!({"id": 99, "cmd": "cancel", "target": 12}));
    s.wait("all dones", |e| {
        (10..18).all(|id| e.iter().any(|x| x["id"] == id && x["ev"] == "done"))
    });
    let ev = s.finish();
    for id in 10..18 {
        assert_eq!(of(&ev, id, "done").len(), 1, "search {id}");
        assert!(of(&ev, id, "error").is_empty());
    }
    // the last search was never cancelled by a later one and ran to the end
    let last = &of(&ev, 17, "done")[0];
    assert_eq!(last["cancelled"], false);
    assert_eq!(last["matches"], 150 * 200);
    // earlier ones that ended early say so
    for id in 10..17 {
        let d = &of(&ev, id, "done")[0];
        assert!(
            d["cancelled"] == true || d["matches"] == 150 * 200,
            "search {id}: {d}"
        );
    }
}

#[test]
fn cancel_of_finished_search_is_noop() {
    let d = tempfile::tempdir().unwrap();
    let c = tempfile::tempdir().unwrap();
    sample(d.path());
    let s = Srv::start(engine(c.path()));
    s.send(search_req(1, d.path(), "Player"));
    s.wait_ev(1, "done");
    s.send(json!({"id": 2, "cmd": "cancel", "target": 1}));
    s.send(json!({"id": 3, "cmd": "cancel", "target": 777}));
    s.send(json!({"id": 4, "cmd": "status"}));
    s.wait_ev(4, "status");
    let ev = s.finish();
    assert_eq!(of(&ev, 1, "done").len(), 1);
    assert!(ev.iter().all(|e| e["ev"] != "error"));
}

#[test]
fn invalid_regex_gives_query_error_and_no_done() {
    let d = tempfile::tempdir().unwrap();
    let c = tempfile::tempdir().unwrap();
    sample(d.path());
    let s = Srv::start(engine(c.path()));
    let mut r = search_req(5, d.path(), "(unclosed");
    r["regex"] = json!(true);
    s.send(r);
    let e = s.wait_ev(5, "error");
    assert_eq!(e["kind"], "query");
    assert!(e["message"].as_str().unwrap().starts_with("invalid regex"));
    s.send(search_req(6, d.path(), ""));
    assert_eq!(s.wait_ev(6, "error")["kind"], "query");
    let ev = s.finish();
    assert!(of(&ev, 5, "done").is_empty());
    assert!(of(&ev, 6, "done").is_empty());
}

#[test]
fn unknown_command_and_garbage_are_protocol_errors() {
    let c = tempfile::tempdir().unwrap();
    let s = Srv::start(engine(c.path()));
    s.send(json!({"id": 7, "cmd": "frobnicate"}));
    let e = s.wait_ev(7, "error");
    assert_eq!(e["kind"], "protocol");
    assert!(e["message"].as_str().unwrap().contains("frobnicate"));
    s.send_raw("this is not json");
    s.send(json!({"cmd": "status"}));
    s.send(json!({"id": 8}));
    s.send(json!({"id": 9, "cmd": "search", "root": "x"}));
    s.wait("protocol errors", |e| {
        e.iter().filter(|x| x["kind"] == "protocol").count() >= 5
    });
    let ev = s.finish();
    let protocol: Vec<&Value> = ev.iter().filter(|x| x["kind"] == "protocol").collect();
    assert_eq!(protocol.len(), 5);
    assert!(protocol.iter().any(|e| e["id"].is_null()));
    assert!(protocol.iter().any(|e| e["id"] == 8));
    assert!(protocol.iter().any(|e| e["id"] == 9));
}

#[test]
fn status_configure_clear_and_shutdown() {
    let d = tempfile::tempdir().unwrap();
    let c = tempfile::tempdir().unwrap();
    sample(d.path());
    let s = Srv::start(engine(c.path()));
    s.send(json!({"id": 1, "cmd": "open_folder", "root": d.path().to_str().unwrap()}));
    s.wait_ev(1, "index_ready");
    s.send(json!({"id": 4, "cmd": "status", "root": d.path().to_str().unwrap()}));
    let st = s.wait_ev(4, "status");
    assert_eq!(st["indexed"], true);
    assert_eq!(st["files"], 3);
    for k in [
        "root",
        "raw_bytes",
        "disk_bytes",
        "memory_bytes",
        "disk_usage_bytes",
        "building",
    ] {
        assert!(st.get(k).is_some(), "status misses {k}");
    }
    assert!(st["disk_usage_bytes"].as_u64().unwrap() > 0);
    s.send(json!({"id": 5, "cmd": "configure", "cache_enabled": true, "cache_dir": null, "disk_limit_mb": 1024,
                  "memory_limit_mb": 2048, "threads": 2, "zstd_level": 3, "preload": true, "persist": true}));
    s.wait_ev(5, "ok");
    s.send(json!({"id": 6, "cmd": "configure", "cache_dir": c.path().to_str().unwrap()}));
    s.wait_ev(6, "ok");
    s.send(json!({"id": 7, "cmd": "clear_cache"}));
    s.wait_ev(7, "ok");
    assert!(index_files(c.path()).is_empty());
    s.send(json!({"id": 8, "cmd": "status", "root": d.path().to_str().unwrap()}));
    assert_eq!(s.wait_ev(8, "status")["indexed"], false);
    s.send(json!({"id": 9, "cmd": "shutdown"}));
    s.wait_ev(9, "ok");
    // the server stops reading after shutdown: finish() joins without needing EOF
    let ev = s.finish();
    assert_eq!(of(&ev, 9, "ok").len(), 1);
}

#[test]
fn index_survives_server_restart() {
    let d = tempfile::tempdir().unwrap();
    let c = tempfile::tempdir().unwrap();
    sample(d.path());
    {
        let s = Srv::start(engine(c.path()));
        s.send(json!({"id": 1, "cmd": "open_folder", "root": d.path().to_str().unwrap()}));
        s.wait_ev(1, "index_ready");
        s.send(json!({"id": 2, "cmd": "shutdown"}));
        s.wait_ev(2, "ok");
        s.finish();
    }
    let s = Srv::start(engine(c.path()));
    s.send(json!({"id": 1, "cmd": "open_folder", "root": d.path().to_str().unwrap()}));
    let ready = s.wait_ev(1, "index_ready");
    assert_eq!(ready["files"], 3);
    s.send(search_req(2, d.path(), "Player"));
    let done = s.wait_ev(2, "done");
    assert_eq!(done["plan"], "index");
    assert_eq!(done["disk_files"], 0);
    assert_eq!(done["matches"], 3);
    s.finish();
}

#[test]
fn changed_file_search_then_background_update() {
    let d = tempfile::tempdir().unwrap();
    let c = tempfile::tempdir().unwrap();
    sample(d.path());
    let s = Srv::start(engine(c.path()));
    s.send(json!({"id": 1, "cmd": "open_folder", "root": d.path().to_str().unwrap()}));
    s.wait_ev(1, "index_ready");
    write(
        d.path(),
        "src/Enemy.cs",
        b"class Enemy : Player\n{\n    // freshly added Zebra\n}\n",
    );
    s.send(search_req(2, d.path(), "Zebra"));
    let done = s.wait_ev(2, "done");
    assert_eq!(done["matches"], 1);
    assert_eq!(done["stale"], 1);
    // the background rebuild announces itself with an unsolicited index_ready
    s.wait("update ready", |e| {
        e.iter()
            .any(|x| x["id"].is_null() && x["ev"] == "index_ready")
    });
    s.send(search_req(3, d.path(), "Zebra"));
    let done = s.wait_ev(3, "done");
    assert_eq!(done["matches"], 1);
    assert_eq!(done["disk_files"], 0);
    assert_eq!(done["stale"], 0);
    s.finish();
}

#[test]
fn search_without_open_folder_uses_disk_then_builds() {
    let d = tempfile::tempdir().unwrap();
    let c = tempfile::tempdir().unwrap();
    sample(d.path());
    let s = Srv::start(engine(c.path()));
    s.send(search_req(1, d.path(), "Player"));
    let done = s.wait_ev(1, "done");
    assert_eq!(done["plan"], "disk");
    assert_eq!(done["matches"], 3);
    s.wait("built", |e| {
        e.iter()
            .any(|x| x["id"].is_null() && x["ev"] == "index_ready")
    });
    s.send(search_req(2, d.path(), "Player"));
    assert_eq!(s.wait_ev(2, "done")["plan"], "index");
    s.finish();
}

#[test]
fn cache_disabled_means_disk_search_and_ok_for_open_folder() {
    let d = tempfile::tempdir().unwrap();
    let c = tempfile::tempdir().unwrap();
    sample(d.path());
    let s = Srv::start(engine(c.path()));
    s.send(json!({"id": 1, "cmd": "configure", "cache_enabled": false}));
    s.wait_ev(1, "ok");
    s.send(json!({"id": 2, "cmd": "open_folder", "root": d.path().to_str().unwrap()}));
    s.wait_ev(2, "ok");
    s.send(search_req(3, d.path(), "Player"));
    let done = s.wait_ev(3, "done");
    assert_eq!(done["plan"], "disk");
    assert_eq!(done["matches"], 3);
    s.finish();
    assert!(index_files(c.path()).is_empty());
}

#[test]
fn persist_false_writes_nothing() {
    let d = tempfile::tempdir().unwrap();
    let c = tempfile::tempdir().unwrap();
    sample(d.path());
    let s = Srv::start(engine(c.path()));
    s.send(json!({"id": 1, "cmd": "configure", "persist": false}));
    s.wait_ev(1, "ok");
    s.send(json!({"id": 2, "cmd": "open_folder", "root": d.path().to_str().unwrap()}));
    s.wait_ev(2, "index_ready");
    s.send(search_req(3, d.path(), "Player"));
    assert_eq!(s.wait_ev(3, "done")["plan"], "index");
    s.finish();
    assert!(index_files(c.path()).is_empty());
}

#[test]
fn memory_limit_from_configure_is_honoured() {
    let d = tempfile::tempdir().unwrap();
    let c = tempfile::tempdir().unwrap();
    for i in 0..40 {
        write(
            d.path(),
            &format!("f{i}.txt"),
            format!("file {i} {}\n", "some words here ".repeat(2000)).as_bytes(),
        );
    }
    let s = Srv::start(engine(c.path()));
    s.send(json!({"id": 1, "cmd": "configure", "memory_limit_mb": 1, "preload": true}));
    s.wait_ev(1, "ok");
    s.send(json!({"id": 2, "cmd": "open_folder", "root": d.path().to_str().unwrap()}));
    s.wait_ev(2, "index_ready");
    s.send(search_req(3, d.path(), "words"));
    let done = s.wait_ev(3, "done");
    assert_eq!(done["matches"], 40 * 2000);
    // let the preload run, then look at memory
    std::thread::sleep(Duration::from_millis(300));
    s.send(json!({"id": 4, "cmd": "status", "root": d.path().to_str().unwrap()}));
    let st = s.wait_ev(4, "status");
    let mem = st["memory_bytes"].as_u64().unwrap();
    assert!(mem <= 1 << 20, "memory {mem}");
    assert!(mem > 0);
    assert!(st["raw_bytes"].as_u64().unwrap() > 1 << 20);
    s.finish();
}

#[test]
fn search_while_loading_uses_whatever_is_there() {
    let d = tempfile::tempdir().unwrap();
    let c = tempfile::tempdir().unwrap();
    for i in 0..300 {
        write(
            d.path(),
            &format!("d{}/f{i}.txt", i % 6),
            format!("alpha beta {i}\n{}\n", "gamma delta ".repeat(500)).as_bytes(),
        );
    }
    let s = Srv::start(engine(c.path()));
    s.send(json!({"id": 1, "cmd": "open_folder", "root": d.path().to_str().unwrap()}));
    // do not wait for the index: search right away, repeatedly, while it builds / loads
    for id in 2..8 {
        s.send(search_req(id, d.path(), "gamma"));
    }
    s.wait("dones", |e| {
        (2..8).all(|id| e.iter().any(|x| x["id"] == id && x["ev"] == "done"))
    });
    s.wait_ev(1, "index_ready");
    let ev = s.finish();
    // searches that were not superseded found everything, whatever the plan
    let last = &of(&ev, 7, "done")[0];
    assert_eq!(last["matches"], 300 * 500);
    for id in 2..8 {
        let d = &of(&ev, id, "done")[0];
        assert!(
            d["cancelled"] == true || d["matches"] == 300 * 500,
            "search {id}: {d}"
        );
    }
    assert!(!of(&ev, 1, "index_progress").is_empty() || !of(&ev, 1, "index_ready").is_empty());
}

#[test]
fn subfolder_open_and_search_share_the_root_cache() {
    let d = tempfile::tempdir().unwrap();
    let c = tempfile::tempdir().unwrap();
    sample(d.path());
    let s = Srv::start(engine(c.path()));
    s.send(json!({"id": 1, "cmd": "open_folder", "root": d.path().to_str().unwrap()}));
    s.wait_ev(1, "index_ready");
    let sub = d.path().join("src");
    s.send(json!({"id": 2, "cmd": "open_folder", "root": sub.to_str().unwrap()}));
    s.wait_ev(2, "index_ready");
    s.send(search_req(3, &sub, "Player"));
    let done = s.wait_ev(3, "done");
    assert_eq!(done["files"], 2);
    assert_eq!(done["plan"], "index");
    s.finish();
    assert_eq!(index_files(c.path()).len(), 1);
}

#[test]
fn open_folder_on_missing_folder_is_an_io_error() {
    let c = tempfile::tempdir().unwrap();
    let s = Srv::start(engine(c.path()));
    s.send(json!({"id": 1, "cmd": "open_folder", "root": "/definitely/not/a/folder"}));
    let e = s.wait_ev(1, "error");
    assert_eq!(e["kind"], "io");
    s.send(search_req(
        2,
        std::path::Path::new("/definitely/not/a/folder"),
        "x",
    ));
    s.wait_ev(2, "done");
    let ev = s.finish();
    assert_eq!(of(&ev, 2, "done").len(), 1);
}

#[test]
fn stdout_carries_only_json_lines() {
    let d = tempfile::tempdir().unwrap();
    let c = tempfile::tempdir().unwrap();
    sample(d.path());
    let s = Srv::start(engine(c.path()));
    s.send(json!({"id": 1, "cmd": "open_folder", "root": d.path().to_str().unwrap()}));
    s.send(search_req(2, d.path(), "Player"));
    s.send_raw("");
    s.send_raw("   ");
    let ev = s.finish();
    assert!(!ev.is_empty()); // events() already asserted every line parses
}
