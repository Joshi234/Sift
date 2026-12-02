//! The `serve` protocol: JSON lines over a reader/writer pair (stdin/stdout in
//! the binary). See docs/DESIGN.md section 3.

use crate::cache_dir::default_cache_dir;
use crate::engine::{Engine, IndexInfo, UpdateRequest};
use crate::error::Error;
use crate::filters::{default_skip, FileFilter};
use crate::matcher::QuerySpec;
use crate::search::{SearchParams, Summary};
use parking_lot::Mutex;
use serde_json::{json, Map, Value};
use std::io::{BufRead, Write};
use std::path::PathBuf;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::mpsc;
use std::sync::Arc;
use std::thread::JoinHandle;
use std::time::{Duration, Instant};

type Tx = mpsc::Sender<String>;

struct Server {
    engine: Arc<Engine>,
    tx: Tx,
    current: Mutex<Option<(i64, Arc<AtomicBool>)>>,
    workers: Mutex<Vec<JoinHandle<()>>>,
    shutdown: Arc<AtomicBool>,
}

pub fn event(id: &Value, ev: &str, fields: Value) -> String {
    let mut m = Map::new();
    m.insert("id".into(), id.clone());
    m.insert("ev".into(), Value::String(ev.into()));
    if let Value::Object(o) = fields {
        for (k, v) in o {
            m.insert(k, v);
        }
    }
    Value::Object(m).to_string()
}

fn round1(x: f64) -> f64 {
    (x * 10.0).round() / 10.0
}

fn get_bool(v: &Value, k: &str, d: bool) -> bool {
    v.get(k).and_then(Value::as_bool).unwrap_or(d)
}

fn get_u64(v: &Value, k: &str, d: u64) -> u64 {
    v.get(k).and_then(Value::as_u64).unwrap_or(d)
}

fn filter_of(v: &Value) -> FileFilter {
    let include = v.get("include").and_then(Value::as_str).unwrap_or("");
    let skip = match v.get("skip") {
        Some(Value::String(s)) => s.clone(),
        _ => default_skip(),
    };
    FileFilter::new(include, &skip)
}

impl Server {
    fn send(&self, s: String) {
        let _ = self.tx.send(s);
    }

    fn protocol_error(&self, id: &Value, msg: &str) {
        self.send(event(
            id,
            "error",
            json!({"kind": "protocol", "message": msg}),
        ));
    }

    fn spawn(&self, name: &str, f: impl FnOnce() + Send + 'static) {
        if let Ok(h) = std::thread::Builder::new().name(name.into()).spawn(f) {
            let mut w = self.workers.lock();
            w.retain(|h| !h.is_finished());
            w.push(h);
        }
    }

    fn handle(self: &Arc<Self>, line: &str) {
        let v: Value = match serde_json::from_str(line) {
            Ok(v) => v,
            Err(e) => {
                self.protocol_error(&Value::Null, &format!("invalid JSON: {e}"));
                return;
            }
        };
        let id = match v.get("id") {
            Some(i) if i.is_i64() || i.is_u64() => i.clone(),
            _ => {
                self.protocol_error(&Value::Null, "missing integer id");
                return;
            }
        };
        let Some(cmd) = v.get("cmd").and_then(Value::as_str) else {
            self.protocol_error(&id, "missing cmd");
            return;
        };
        match cmd {
            "open_folder" => self.open_folder(id, &v),
            "search" => self.search(id, &v),
            "cancel" => {
                let target = v.get("target").and_then(Value::as_i64);
                if let Some(t) = target {
                    if let Some((cur, flag)) = self.current.lock().as_ref() {
                        if *cur == t {
                            flag.store(true, Ordering::Relaxed);
                        }
                    }
                }
            }
            "status" => {
                let root = v.get("root").and_then(Value::as_str);
                let s = self.engine.status(root);
                self.send(event(
                    &id,
                    "status",
                    json!({
                        "root": s.root, "indexed": s.indexed, "files": s.files,
                        "raw_bytes": s.raw_bytes, "disk_bytes": s.disk_bytes,
                        "memory_bytes": s.memory_bytes, "disk_usage_bytes": s.disk_usage_bytes,
                        "building": s.building, "loading": s.loading
                    }),
                ));
            }
            "configure" => {
                let old_dir = self.engine.config().cache_dir;
                self.engine.configure(|c| {
                    if let Some(b) = v.get("cache_enabled").and_then(Value::as_bool) {
                        c.cache_enabled = b;
                    }
                    if let Some(b) = v.get("preload").and_then(Value::as_bool) {
                        c.preload = b;
                    }
                    if let Some(b) = v.get("persist").and_then(Value::as_bool) {
                        c.persist = b;
                    }
                    match v.get("cache_dir") {
                        Some(Value::String(s)) if !s.is_empty() => c.cache_dir = PathBuf::from(s),
                        Some(Value::Null) => c.cache_dir = default_cache_dir(),
                        _ => {}
                    }
                    if let Some(n) = v.get("disk_limit_mb").and_then(Value::as_u64) {
                        c.disk_limit = n << 20;
                    }
                    if let Some(n) = v.get("memory_limit_mb").and_then(Value::as_u64) {
                        c.memory_limit = n << 20;
                    }
                    if let Some(n) = v.get("threads").and_then(Value::as_u64) {
                        c.threads = n as usize;
                    }
                    if let Some(n) = v.get("zstd_level").and_then(Value::as_i64) {
                        c.zstd_level = n.clamp(-5, 19) as i32;
                    }
                });
                if self.engine.config().cache_dir != old_dir {
                    self.engine.forget_roots();
                }
                self.send(event(&id, "ok", json!({})));
            }
            "clear_cache" => {
                self.engine.clear_cache();
                self.send(event(&id, "ok", json!({})));
            }
            "shutdown" => {
                self.shutdown.store(true, Ordering::Relaxed);
                if let Some((_, f)) = self.current.lock().as_ref() {
                    f.store(true, Ordering::Relaxed);
                }
                self.send(event(&id, "ok", json!({})));
            }
            other => self.protocol_error(&id, &format!("unknown cmd: {other}")),
        }
    }

    fn progress_fn(&self, id: Value, root: String) -> impl Fn(u64, u64) + Sync + Send + 'static {
        let tx = Mutex::new(self.tx.clone());
        let last = Mutex::new(Instant::now() - Duration::from_secs(1));
        move |done, total| {
            let mut l = last.lock();
            if done == total || l.elapsed() >= Duration::from_millis(100) {
                *l = Instant::now();
                let _ = tx.lock().send(event(
                    &id,
                    "index_progress",
                    json!({"root": root, "files_done": done, "files_total": total}),
                ));
            }
        }
    }

    fn index_ready(id: &Value, root: &str, i: &IndexInfo) -> String {
        event(
            id,
            "index_ready",
            json!({
                "root": root, "files": i.files, "raw_bytes": i.raw_bytes, "disk_bytes": i.disk_bytes,
                "tokens": i.tokens, "chunks": i.chunks, "elapsed_ms": i.elapsed_ms
            }),
        )
    }

    fn open_folder(self: &Arc<Self>, id: Value, v: &Value) {
        let Some(root) = v.get("root").and_then(Value::as_str).map(str::to_string) else {
            self.protocol_error(&id, "open_folder needs root");
            return;
        };
        let filter = filter_of(v);
        let me = self.clone();
        self.spawn("sift-open", move || {
            let progress = me.progress_fn(id.clone(), root.clone());
            match me
                .engine
                .open_folder(&root, &filter, &progress, &me.shutdown)
            {
                Ok(Some(info)) => me.send(Self::index_ready(
                    &id,
                    &crate::cache_dir::absolute_root(&root),
                    &info,
                )),
                Ok(None) => me.send(event(&id, "ok", json!({}))),
                Err(e) => me.send(event(
                    &id,
                    "error",
                    json!({"kind": e.kind(), "message": e.to_string()}),
                )),
            }
        });
    }

    fn search(self: &Arc<Self>, id: Value, v: &Value) {
        let (Some(root), Some(query)) = (
            v.get("root").and_then(Value::as_str).map(str::to_string),
            v.get("query").and_then(Value::as_str).map(str::to_string),
        ) else {
            self.protocol_error(&id, "search needs root and query");
            return;
        };
        let params = SearchParams {
            spec: QuerySpec {
                query,
                case: get_bool(v, "case", false),
                word: get_bool(v, "word", false),
                regex: get_bool(v, "regex", false),
            },
            filter: filter_of(v),
            max_per_file: get_u64(v, "max_per_file", 1000) as usize,
            max_total: get_u64(v, "max_total", 50_000) as usize,
        };
        let num = id.as_i64().unwrap_or(0);
        let cancel = Arc::new(AtomicBool::new(false));
        if let Some((_, old)) = self.current.lock().replace((num, cancel.clone())) {
            old.store(true, Ordering::Relaxed);
        }
        let me = self.clone();
        self.spawn("sift-search", move || {
            let tx = Mutex::new(me.tx.clone());
            let id2 = id.clone();
            let on_files = move |batch: Vec<crate::hit::FileResult>| {
                let files = serde_json::to_value(&batch).unwrap_or(Value::Null);
                let _ = tx
                    .lock()
                    .send(event(&id2, "files", json!({ "files": files })));
            };
            match me.engine.search(&root, &params, &cancel, &on_files) {
                Ok((s, upd)) => {
                    me.send(done_event(&id, &s));
                    me.clear_current(num, &cancel);
                    if let Some(u) = upd {
                        me.run_update(u);
                    }
                }
                Err(Error::Query(m)) => {
                    me.send(event(&id, "error", json!({"kind": "query", "message": m})));
                    me.clear_current(num, &cancel);
                }
                Err(e) => {
                    me.send(event(
                        &id,
                        "error",
                        json!({"kind": e.kind(), "message": e.to_string()}),
                    ));
                    me.send(done_event(
                        &id,
                        &Summary {
                            plan: "disk",
                            ..Default::default()
                        },
                    ));
                    me.clear_current(num, &cancel);
                }
            }
        });
    }

    fn clear_current(&self, num: i64, flag: &Arc<AtomicBool>) {
        let mut c = self.current.lock();
        if c.as_ref()
            .is_some_and(|(n, f)| *n == num && Arc::ptr_eq(f, flag))
        {
            *c = None;
        }
    }

    /// Refresh the cache after a search (runs on the search's thread; the
    /// `done` event has already been sent).
    fn run_update(&self, u: UpdateRequest) {
        let progress = self.progress_fn(Value::Null, u.state.abs.clone());
        match self.engine.update(&u, &progress, &self.shutdown) {
            Ok(Some(info)) => self.send(Self::index_ready(&Value::Null, &u.state.abs, &info)),
            Ok(None) => {}
            Err(e) => eprintln!("sift: index update failed: {e}"),
        }
    }
}

pub fn done_event(id: &Value, s: &Summary) -> String {
    event(
        id,
        "done",
        json!({
            "files": s.files, "matches": s.matches, "lines_sent": s.lines_sent,
            "elapsed_ms": round1(s.elapsed_ms), "plan": s.plan, "candidates": s.candidates,
            "total_chunks": s.total_chunks, "cancelled": s.cancelled,
            "stale": s.stale.len(), "walked": s.walked, "disk_files": s.disk_files
        }),
    )
}

/// Run the protocol until `shutdown` or end of input.
pub fn serve<R: BufRead, W: Write + Send + 'static>(
    engine: Arc<Engine>,
    input: R,
    mut output: W,
) -> std::io::Result<()> {
    let (tx, rx) = mpsc::channel::<String>();
    let writer = std::thread::Builder::new()
        .name("sift-out".into())
        .spawn(move || {
            while let Ok(first) = rx.recv() {
                let mut buf = first;
                buf.push('\n');
                while let Ok(more) = rx.try_recv() {
                    buf.push_str(&more);
                    buf.push('\n');
                    if buf.len() > 1 << 20 {
                        break;
                    }
                }
                if output.write_all(buf.as_bytes()).is_err() || output.flush().is_err() {
                    break;
                }
            }
        })?;
    let server = Arc::new(Server {
        engine,
        tx,
        current: Mutex::new(None),
        workers: Mutex::new(Vec::new()),
        shutdown: Arc::new(AtomicBool::new(false)),
    });
    for line in input.lines() {
        let Ok(line) = line else { break };
        let line = line.trim();
        if line.is_empty() {
            continue;
        }
        server.handle(line);
        if server.shutdown.load(Ordering::Relaxed) {
            break;
        }
    }
    // Let running work finish (a shutdown has cancelled it already).
    loop {
        let h = server.workers.lock().pop();
        match h {
            Some(h) => {
                let _ = h.join();
            }
            None => break,
        }
    }
    drop(server);
    let _ = writer.join();
    Ok(())
}
