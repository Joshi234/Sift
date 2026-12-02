use serde_json::Value;
use std::io::{BufRead, BufReader, Write};
use std::path::Path;
use std::process::{Command, Stdio};

fn bin() -> Command {
    Command::new(env!("CARGO_BIN_EXE_sift-engine"))
}

fn tree() -> tempfile::TempDir {
    let d = tempfile::tempdir().unwrap();
    std::fs::write(
        d.path().join("a.txt"),
        "hello world\nsecond FindMe(12) line\n",
    )
    .unwrap();
    std::fs::create_dir(d.path().join("sub")).unwrap();
    std::fs::write(d.path().join("sub").join("b.txt"), "Hello again\nnothing\n").unwrap();
    d
}

fn run(args: &[&str], cache: &Path) -> (i32, String, String) {
    let o = bin()
        .args(args)
        .arg("--cache-dir")
        .arg(cache)
        .output()
        .unwrap();
    (
        o.status.code().unwrap_or(-1),
        String::from_utf8_lossy(&o.stdout).into_owned(),
        String::from_utf8_lossy(&o.stderr).into_owned(),
    )
}

#[test]
fn search_prints_matches_and_exit_codes() {
    let d = tree();
    let c = tempfile::tempdir().unwrap();
    let root = d.path().to_str().unwrap();
    let (code, out, _) = run(&["search", root, "hello", "-i", "txt"], c.path());
    assert_eq!(code, 0);
    assert_eq!(out.lines().count(), 2, "{out}");
    assert!(out.contains("a.txt:1:1:"), "{out}");
    let (code, out, _) = run(&["search", root, "hello", "-c", "-i", "txt"], c.path());
    assert_eq!(code, 0);
    assert_eq!(out.lines().count(), 1, "{out}");
    let (code, out, _) = run(&["search", root, "zzzzqq", "-i", "txt"], c.path());
    assert_eq!(code, 1);
    assert!(out.is_empty());
    let (code, _, err) = run(&["search", root, "(", "-r", "-i", "txt"], c.path());
    assert_eq!(code, 2, "{err}");
    let (code, out, _) = run(
        &["search", root, r"FindMe\(\d+\)", "-r", "-i", "txt"],
        c.path(),
    );
    assert_eq!(code, 0);
    assert!(out.contains("a.txt:2:"), "{out}");
}

#[test]
fn index_then_search_uses_cache_and_json_is_valid() {
    let d = tree();
    let c = tempfile::tempdir().unwrap();
    let root = d.path().to_str().unwrap();
    let (code, out, err) = run(&["index", root, "-i", "txt", "--json"], c.path());
    assert_eq!(code, 0, "{err}");
    let v: Value = serde_json::from_str(out.lines().last().unwrap()).unwrap();
    assert!(v.is_object(), "{out}");
    assert!(std::fs::read_dir(c.path()).unwrap().any(|e| e
        .unwrap()
        .path()
        .extension()
        .is_some_and(|x| x == "sidx")));
    let (code, out, _) = run(&["search", root, "hello", "-i", "txt", "--json"], c.path());
    assert_eq!(code, 0);
    let evs: Vec<Value> = out
        .lines()
        .map(|l| serde_json::from_str(l).unwrap())
        .collect();
    assert!(evs.iter().any(|e| e["ev"] == "files"), "{out}");
    assert_eq!(evs.iter().filter(|e| e["ev"] == "done").count(), 1);
    let (code, out, _) = run(
        &["search", root, "hello", "-i", "txt", "--no-index"],
        c.path(),
    );
    assert_eq!(code, 0);
    assert_eq!(out.lines().count(), 2);
}

#[test]
fn serve_protocol_over_a_child_process() {
    let d = tree();
    let c = tempfile::tempdir().unwrap();
    let root = d.path().to_str().unwrap().to_string();
    let mut child = bin()
        .args(["serve", "--cache-dir"])
        .arg(c.path())
        .stdin(Stdio::piped())
        .stdout(Stdio::piped())
        .stderr(Stdio::null())
        .spawn()
        .unwrap();
    let mut stdin = child.stdin.take().unwrap();
    let mut out = BufReader::new(child.stdout.take().unwrap());
    let mut send = |v: Value| {
        writeln!(stdin, "{v}").unwrap();
        stdin.flush().unwrap();
    };
    let mut read_until = |id: i64, terminal: &[&str]| -> Vec<Value> {
        let mut evs = vec![];
        loop {
            let mut l = String::new();
            assert!(out.read_line(&mut l).unwrap() > 0, "server closed early");
            let v: Value = serde_json::from_str(&l).expect("stdout is JSON lines only");
            let mine = v["id"] == id;
            evs.push(v.clone());
            if mine && terminal.contains(&v["ev"].as_str().unwrap_or("")) {
                return evs;
            }
        }
    };
    send(serde_json::json!({"cmd":"search","id":1,"root":root,"query":"hello","include":"txt"}));
    let evs = read_until(1, &["done"]);
    let total: u64 = evs
        .iter()
        .filter(|e| e["ev"] == "files")
        .map(|e| {
            e["files"].as_array().map_or(0, |f| {
                f.iter()
                    .map(|x| x["hits"].as_array().map_or(0, |h| h.len() as u64))
                    .sum()
            })
        })
        .sum();
    assert_eq!(total, 2, "{evs:?}");
    send(
        serde_json::json!({"cmd":"search","id":2,"root":root,"query":"(","regex":true,"include":"txt"}),
    );
    let evs = read_until(2, &["error", "done"]);
    let last = evs.last().unwrap();
    assert_eq!(last["ev"], "error");
    assert_eq!(last["kind"], "query");
    send(serde_json::json!({"cmd":"bogus","id":3}));
    let evs = read_until(3, &["error"]);
    assert_eq!(evs.last().unwrap()["kind"], "protocol");
    send(serde_json::json!({"cmd":"status","id":4}));
    let evs = read_until(4, &["status"]);
    assert_eq!(evs.last().unwrap()["ev"], "status");
    send(serde_json::json!({"cmd":"shutdown","id":5}));
    drop(stdin);
    let st = child.wait().unwrap();
    assert!(st.success());
}
