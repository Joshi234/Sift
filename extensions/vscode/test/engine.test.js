// Drives the real sift-engine over a temp folder. Set SIFT_ENGINE to the executable
// (default: ../../rust/target/release/sift-engine[.exe]); tests are skipped when it is missing.
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const esbuild = require('esbuild');

const exe = process.platform === 'win32' ? 'sift-engine.exe' : 'sift-engine';
const ENGINE = process.env.SIFT_ENGINE || path.resolve(__dirname, '../../../rust/target/release', exe);
const skip = fs.existsSync(ENGINE) ? false : `engine not found at ${ENGINE} (set SIFT_ENGINE)`;

// Bundle the (vscode-free) client so plain node can load the TypeScript source.
const tmp = fs.mkdtempSync(path.join(os.tmpdir(), 'sift-vscode-test-'));
esbuild.buildSync({
  entryPoints: [path.resolve(__dirname, '../src/engine.ts')],
  outfile: path.join(tmp, 'engine.cjs'),
  bundle: true, platform: 'node', format: 'cjs', logLevel: 'silent',
});
const { EngineClient } = require(path.join(tmp, 'engine.cjs'));
const { resolveEngine } = (() => {
  esbuild.buildSync({
    entryPoints: [path.resolve(__dirname, '../src/resolve.ts')],
    outfile: path.join(tmp, 'resolve.cjs'),
    bundle: true, platform: 'node', format: 'cjs', logLevel: 'silent',
  });
  return require(path.join(tmp, 'resolve.cjs'));
})();

const root = path.join(tmp, 'proj');
fs.mkdirSync(path.join(root, 'sub'), { recursive: true });
fs.mkdirSync(path.join(root, 'node_modules', 'dep'), { recursive: true });
fs.writeFileSync(path.join(root, 'a.txt'), 'first line\n    indented needle here\nlast\n');
// U+1F600 is two UTF-16 units: the match starts at UTF-16 column 6 (1-based 6 -> offset 5).
fs.writeFileSync(path.join(root, 'sub', 'b.txt'), 'x\n\u{1F600}ab needle!\n');
fs.writeFileSync(path.join(root, 'node_modules', 'dep', 'c.txt'), 'needle in skipped folder\n');
for (let i = 0; i < 300; i++) fs.writeFileSync(path.join(root, 'sub', `many${i}.txt`), `word${i} common\n`);

/** Collect events of one request until `isEnd`. */
function run(client, cmd, isEnd) {
  return new Promise((resolve) => {
    const evs = [];
    client.request(cmd, (ev) => {
      evs.push(ev);
      if (isEnd(ev)) resolve(evs);
    });
  });
}
const isDone = (ev) => ev.ev === 'done' || ev.ev === 'error';
const search = (extra) => ({ cmd: 'search', root, query: 'needle', case: false, word: false, regex: false, include: '', ...extra });

const opts = { skip };
test('resolveEngine: setting, missing setting, bundled, PATH', () => {
  const ext = fs.mkdtempSync(path.join(tmp, 'ext-'));
  assert.equal(resolveEngine({ extensionPath: ext, pathEnv: '' }).ok, false);
  const bad = resolveEngine({ extensionPath: ext, enginePath: path.join(ext, 'nope'), pathEnv: '' });
  assert.equal(bad.ok, false);
  assert.match(bad.error, /sift\.enginePath/);

  fs.mkdirSync(path.join(ext, 'bin'));
  const name = process.platform === 'win32' ? 'sift-engine.exe' : 'sift-engine';
  const bundled = path.join(ext, 'bin', name);
  fs.writeFileSync(bundled, '#!/bin/sh\n');
  if (process.platform !== 'win32') fs.chmodSync(bundled, 0o644);
  const r = resolveEngine({ extensionPath: ext, pathEnv: '' });
  assert.deepEqual([r.ok, r.source], [true, 'bundled']);
  if (process.platform !== 'win32') assert.ok(fs.statSync(bundled).mode & 0o100, 'made executable');

  const other = fs.mkdtempSync(path.join(tmp, 'ext-'));
  const onPath = resolveEngine({ extensionPath: other, pathEnv: path.dirname(bundled) });
  assert.deepEqual([onPath.ok, onPath.source], [true, 'path']);
  const set = resolveEngine({ extensionPath: ext, enginePath: bundled, pathEnv: '' });
  assert.equal(set.source, 'setting');
});

test('engine session: index, search, errors, cancel, supersede, shutdown', opts, async (t) => {
  const log = [];
  const client = new EngineClient({ path: ENGINE, log: (s) => log.push(s) });
  const unsolicited = [];
  client.on('unsolicited', (e) => unsolicited.push(e));

  await t.test('configure + open_folder -> index_ready', async () => {
    const cfg = await run(client, { cmd: 'configure', cache_enabled: true, persist: false }, (e) => e.ev === 'ok');
    assert.equal(cfg.at(-1).ev, 'ok');
    const evs = await run(client, { cmd: 'open_folder', root, include: '' }, (e) => e.ev === 'index_ready' || e.ev === 'error');
    const last = evs.at(-1);
    assert.equal(last.ev, 'index_ready', JSON.stringify(last));
    assert.ok(last.files >= 302);
    for (const e of evs.slice(0, -1)) assert.equal(e.ev, 'index_progress');
  });

  await t.test('search: positions are UTF-16, text is dedented, skipped folders are not entered', async () => {
    const evs = await run(client, search({}), isDone);
    const done = evs.at(-1);
    assert.equal(done.ev, 'done', JSON.stringify(done));
    assert.equal(done.matches, 2);
    assert.equal(done.files, 2);
    assert.equal(done.cancelled, false);
    const files = evs.filter((e) => e.ev === 'files').flatMap((e) => e.files);
    const byName = Object.fromEntries(files.map((f) => [path.basename(f.path), f]));
    assert.deepEqual(Object.keys(byName).sort(), ['a.txt', 'b.txt']);

    const a = byName['a.txt'].hits[0];
    assert.equal(a.line, 2);
    assert.equal(a.col, 14); // 4 spaces + "indented " = 13 chars before the match, original line
    assert.equal(a.text, 'indented needle here');
    assert.deepEqual(a.spans, [[9, 15]]);

    const b = byName['b.txt'].hits[0];
    assert.equal(b.line, 2);
    assert.equal(b.col, 6); // 1-based: emoji (2 units) + "ab " = 5 units before the match
    assert.equal(b.text, '\u{1F600}ab needle!');
    assert.deepEqual(b.spans, [[5, 11]]);
    // What the extension does: select from col-1 for the span length.
    const line = fs.readFileSync(path.join(root, 'sub', 'b.txt'), 'utf8').split('\n')[1];
    assert.equal(line.substr(b.col - 1, b.spans[0][1] - b.spans[0][0]), 'needle');
  });

  await t.test('case / word / regex flags', async () => {
    let evs = await run(client, search({ query: 'NEEDLE', case: true }), isDone);
    assert.equal(evs.at(-1).matches, 0);
    evs = await run(client, search({ query: 'need', word: true }), isDone);
    assert.equal(evs.at(-1).matches, 0);
    evs = await run(client, search({ query: 'n[e]+dle!', regex: true }), isDone);
    assert.equal(evs.at(-1).matches, 1);
  });

  await t.test('skip "" skips nothing; max_per_file truncates', async () => {
    let evs = await run(client, search({ skip: '' }), isDone);
    assert.equal(evs.at(-1).files, 3);
    fs.writeFileSync(path.join(root, 'sub', 'rep.txt'), 'zz\nzz\nzz\n');
    evs = await run(client, search({ query: 'zz', max_per_file: 2 }), isDone);
    const f = evs.filter((e) => e.ev === 'files').flatMap((e) => e.files)[0];
    assert.equal(f.matches, 3);
    assert.equal(f.hits.length, 2);
    assert.equal(f.truncated, true);
  });

  await t.test('bad regex and empty query give a query error, no done', async () => {
    let evs = await run(client, search({ query: '(unclosed', regex: true }), isDone);
    assert.equal(evs.length, 1);
    assert.deepEqual([evs[0].ev, evs[0].kind], ['error', 'query']);
    assert.match(evs[0].message, /regex/i);
    evs = await run(client, search({ query: '' }), isDone);
    assert.equal(evs.at(-1).kind, 'query');
  });

  await t.test('missing folder: io error', async () => {
    const evs = await run(client, search({ root: path.join(tmp, 'does-not-exist') }), (e) => e.ev === 'done');
    assert.equal(evs[0].ev, 'error');
    assert.equal(evs[0].kind, 'io');
  });

  await t.test('cancel stops a search; done has cancelled', async () => {
    // Many files + a regex that cannot use the dictionary keeps the search busy for a moment.
    const big = path.join(tmp, 'big');
    fs.mkdirSync(big);
    const text = ('lorem ipsum dolor sit amet '.repeat(40) + '\n').repeat(200);
    for (let i = 0; i < 400; i++) fs.writeFileSync(path.join(big, `f${i}.txt`), text);
    await run(client, { cmd: 'open_folder', root: big }, (e) => e.ev === 'index_ready' || e.ev === 'ok' || e.ev === 'error');
    const evs = [];
    const id = await new Promise((resolve) => {
      const id = client.request({ cmd: 'search', root: big, query: '[a-z]+ ipsum', regex: true }, (ev) => {
        evs.push(ev);
        if (ev.ev === 'done') resolve(id);
      });
      client.cancel(id);
    });
    const done = evs.at(-1);
    assert.equal(done.cancelled, true, JSON.stringify(done));
    assert.ok(typeof id === 'number');
  });

  await t.test('a new search supersedes the old one', async () => {
    const big = path.join(tmp, 'big');
    const first = [];
    let firstId;
    const firstDone = new Promise((resolve) => {
      firstId = client.request({ cmd: 'search', root: big, query: '[a-z]+ ipsum', regex: true }, (ev) => {
        first.push(ev);
        if (ev.ev === 'done') resolve();
      });
    });
    const second = await run(client, search({}), isDone);
    await firstDone;
    assert.equal(second.at(-1).ev, 'done');
    assert.equal(second.at(-1).cancelled, false);
    assert.equal(second.at(-1).matches, 2);
    assert.ok(second.every((e) => e.id !== firstId));
    assert.equal(first.at(-1).cancelled, true);
  });

  await t.test('shutdown ends the process', async () => {
    assert.equal(client.running, true);
    const exited = new Promise((r) => client.once('exit', r));
    await client.shutdown(5000);
    await exited;
    assert.equal(client.running, false);
  });

  await t.test('restarts lazily after exit and emits start again', async () => {
    let starts = 0;
    client.on('start', () => starts++);
    const evs = await run(client, search({}), isDone);
    assert.equal(starts, 1);
    assert.equal(evs.at(-1).ev, 'done');
    await client.shutdown(5000);
  });
});

test('engine crash fails pending requests with kind "engine"', opts, async () => {
  const client = new EngineClient({ path: ENGINE });
  const exited = new Promise((r) => client.once('exit', (msg, unexpected) => r({ msg, unexpected })));
  const p = new Promise((resolve) => {
    // A request that is never answered quickly: kill the process right after sending.
    client.request({ cmd: 'status' }, () => {}); // starts the process
    client.request({ cmd: 'search', root: path.join(tmp, 'big'), query: '[a-z]+ ipsum', regex: true }, (ev) => {
      if (ev.ev === 'error' && ev.kind === 'engine') resolve(ev);
      if (ev.ev === 'done') resolve(ev); // finished before the kill: still a valid outcome
    });
    client.proc.kill('SIGKILL');
  });
  const ev = await p;
  const info = await exited;
  assert.equal(info.unexpected, true);
  assert.ok(ev.ev === 'error' ? ev.kind === 'engine' : ev.ev === 'done');
  assert.equal(client.running, false);
});

test('spawn failure reports an engine error', async () => {
  const client = new EngineClient({ path: path.join(tmp, 'no-such-engine') });
  const ev = await new Promise((resolve) => client.request({ cmd: 'status' }, resolve));
  assert.deepEqual([ev.ev, ev.kind], ['error', 'engine']);
});

test.after(() => fs.rmSync(tmp, { recursive: true, force: true }));
