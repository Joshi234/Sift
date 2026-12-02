"""File-cache tests. Run:  python tests/test_cache.py   (or: python -m pytest tests/test_cache.py -q)

Plain asserts, stdlib only. Every test uses its own temp dirs and closes every
FileCache it creates. The last test checks no shared-memory segment is leaked.
"""

import atexit
import concurrent.futures as cf
import contextlib
import json
import multiprocessing
import ntpath
import os
import random
import struct
import sys
import tempfile
import threading
import time
import traceback
import zlib

sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), ".."))

import cache  # noqa: E402
import engine  # noqa: E402
from cache import (  # noqa: E402
    BLOCK_SIZE, DICT_SIZE, PACK_EXT, CorruptPack, FileCache, MemoryStore,
    choose_dictionary, enforce_disk_limit, pack_path, read_pack, train_dictionary, write_pack,
)
from engine import SearchOptions, search_blocking, walk_files  # noqa: E402


def _shm_names():
    try:
        return {n for n in os.listdir("/dev/shm") if n.startswith("sift_")}
    except OSError:
        return None


_SHM_BEFORE = _shm_names()


# --------------------------------------------------------------------------- #
# Helpers
# --------------------------------------------------------------------------- #

@contextlib.contextmanager
def tmp():
    with tempfile.TemporaryDirectory(prefix="sift_test_") as d:
        yield d


@contextlib.contextmanager
def patched(obj, **attrs):
    old = {k: getattr(obj, k) for k in attrs}
    for k, v in attrs.items():
        setattr(obj, k, v)
    try:
        yield
    finally:
        for k, v in old.items():
            setattr(obj, k, v)


@contextlib.contextmanager
def patched_env(**kv):
    old = {k: os.environ.get(k) for k in kv}
    for k, v in kv.items():
        if v is None:
            os.environ.pop(k, None)
        else:
            os.environ[k] = v
    try:
        yield
    finally:
        for k, v in old.items():
            if v is None:
                os.environ.pop(k, None)
            else:
                os.environ[k] = v


@contextlib.contextmanager
def filecache(cache_dir, **kw):
    c = FileCache(cache_dir=cache_dir, **kw)
    try:
        yield c
    finally:
        c.close()


_POOLS = {}


def proc_pool():
    if "p" not in _POOLS:
        ctx = multiprocessing.get_context("spawn")
        _POOLS["p"] = cf.ProcessPoolExecutor(max_workers=2, mp_context=ctx)
    return _POOLS["p"]


def thread_pool():
    if "t" not in _POOLS:
        _POOLS["t"] = cf.ThreadPoolExecutor(max_workers=4)
    return _POOLS["t"]


def _shutdown_pools():
    for p in _POOLS.values():
        p.shutdown(wait=False, cancel_futures=True)
    _POOLS.clear()


atexit.register(_shutdown_pools)


def make_tree(root):
    """The tree of test_engine.py."""
    files = {
        "src/App.cs": "using System;\r\nclass App {\r\n    void Run() { Console.WriteLine(\"Hello\"); }\r\n}\r\n",
        "src/util/helpers.py": "def hello():\n    return 'hello hello'\n\nHELLO = 1\n",
        "data/config.json": '{"greeting": "Hello world", "n": 3}',
        "notes.txt": "nothing here\n",
        "unicode.txt": "café \U0001F600 hello\n",
        "utf16.txt": "﻿hello from utf16\n".encode("utf-16-le").decode("latin-1"),
        "image.png": "hello",
        "fake.txt": "hello\x00\x00\x00binary",
        "node_modules/lib/index.js": "hello",
        "bin/Debug/out.cs": "hello",
        "Makefile": "all:\n\techo hello\n",
        "minified.js": "x" * 5000 + "hello" + "y" * 5000,
    }
    for rel, content in files.items():
        p = os.path.join(root, rel)
        os.makedirs(os.path.dirname(p), exist_ok=True)
        data = content.encode("latin-1") if rel == "utf16.txt" else content.encode("utf-8")
        with open(p, "wb") as fh:
            fh.write(data)


def write_files(root, mapping):
    for rel, data in mapping.items():
        p = os.path.join(root, *rel.split("/"))
        os.makedirs(os.path.dirname(p), exist_ok=True)
        with open(p, "wb") as fh:
            fh.write(data if isinstance(data, bytes) else data.encode("utf-8"))


def bump_mtime(path, secs=10):
    st = os.stat(path)
    t = st.st_mtime_ns + secs * 10 ** 9
    os.utime(path, ns=(t, t))


def opts_for(root, query="hello", **kw):
    kw.setdefault("extensions", set(engine.DEFAULT_EXTENSIONS))
    return SearchOptions(root=root, query=query, **kw)


def preload_opts(root):
    return opts_for(root, extensions=None)


def walk_list(opts):
    return list(walk_files(opts))


def load(c, root, opts=None, timeout=60):
    c.open_folder(root, opts or preload_opts(root))
    assert c.wait_idle(timeout), "preload did not finish"
    return c.status()


def cached_bytes(c, path):
    st = os.stat(path)
    loc = c.lookup(path, st.st_size, st.st_mtime_ns)
    if loc is None:
        return None
    _p, name, off, n = loc
    shm = cache.attach_segment(name)
    try:
        return bytes(shm.buf[off:off + n])
    finally:
        cache.detach_segment(shm)


def search_plain(opts):
    return search_blocking(opts, executor=thread_pool())


def code_corpus(n, seed=1, size=2000):
    rng = random.Random(seed)
    header = ("// Copyright (c) Example Corp. All rights reserved.\n"
              "// Licensed under the MIT license.\n\nusing System;\nusing System.Collections.Generic;\n"
              "using System.Linq;\n\nnamespace Example.Core.Services\n{\n")
    names = ["Account", "Order", "Invoice", "Customer", "Product", "Shipment", "Payment", "Report"]
    verbs = ["Load", "Save", "Delete", "Update", "Validate", "Create", "Find", "Render"]
    out = {}
    for i in range(n):
        parts = [header]
        while sum(map(len, parts)) < size:
            a, v = rng.choice(names), rng.choice(verbs)
            parts.append(
                f"    public class {a}{v}Handler{rng.randrange(50)} : IHandler<{a}>\n    {{\n"
                f"        public async Task<Result> Handle({a} item, CancellationToken token)\n        {{\n"
                f"            if (item == null) throw new ArgumentNullException(nameof(item));\n"
                f"            var value = await _repository.{v}Async(item.Id, token);\n"
                f"            return Result.Ok(value);\n        }}\n    }}\n\n")
        parts.append("}\n")
        out[f"src/mod{i // 20}/File{i}.cs"] = "".join(parts).encode()
    return out


def pack_entries(files, mtime=1000):
    return [(rel, len(d), mtime + i, d) for i, (rel, d) in enumerate(sorted(files.items()))]


def write_test_pack(path, files, **kw):
    return write_pack(path, "/root", pack_entries(files), lambda ref: ref, **kw)


def verify_pack(pack, files):
    assert set(pack.files) == set(files)
    blocks = {}
    for rel, data in files.items():
        size, _mt, b, off = pack.files[rel]
        assert size == len(data)
        if b not in blocks:
            blocks[b] = pack.block(b)
        assert blocks[b][off:off + size] == data, rel


def mutate_index(raw, fn):
    total = len(raw)
    do, dl, io, il, m = cache._FOOTER.unpack_from(raw, total - cache._FOOTER.size)
    idx = json.loads(zlib.decompress(raw[io:io + il]))
    fn(idx)
    new = zlib.compress(json.dumps(idx).encode())
    return raw[:io] + new + cache._FOOTER.pack(do, dl, io, len(new), m)


def read_bytes(path):
    with open(path, "rb") as fh:
        return fh.read()


def write_bytes(path, data):
    with open(path, "wb") as fh:
        fh.write(data)


def expect_corrupt(path):
    try:
        p = read_pack(path)
        for i in range(len(p.blocks)):
            p.block(i)
    except CorruptPack:
        return
    raise AssertionError("expected CorruptPack")


def segment_exists(name):
    try:
        shm = cache.shared_memory.SharedMemory(name=name)
    except FileNotFoundError:
        return False
    shm.close()
    return True


def packs_in(d):
    try:
        return sorted(n for n in os.listdir(d) if n.endswith(PACK_EXT))
    except OSError:
        return []


# --------------------------------------------------------------------------- #
# Locations
# --------------------------------------------------------------------------- #

def test_default_cache_dir_linux():
    with patched(cache, _WINDOWS=False), patched(sys, platform="linux"):
        with patched_env(XDG_CACHE_HOME="/xdg/cache", HOME="/home/u", USERPROFILE="/home/u"):
            assert cache.default_cache_dir() == os.path.join("/xdg/cache", "sift")
        with patched_env(XDG_CACHE_HOME=None, HOME="/home/u", USERPROFILE="/home/u"):
            assert cache.default_cache_dir() == os.path.join("/home/u", ".cache", "sift")
        with patched_env(XDG_CACHE_HOME="", HOME="/home/u", USERPROFILE="/home/u"):
            assert cache.default_cache_dir() == os.path.join("/home/u", ".cache", "sift")


def test_default_cache_dir_macos():
    with patched(cache, _WINDOWS=False), patched(sys, platform="darwin"):
        with patched_env(HOME="/Users/u", USERPROFILE="/Users/u", XDG_CACHE_HOME="/ignored"):
            assert cache.default_cache_dir() == os.path.join("/Users/u", "Library", "Caches", "Sift")


def test_default_cache_dir_windows():
    with patched(cache, _WINDOWS=True), patched(sys, platform="win32"):
        with patched_env(LOCALAPPDATA="C:\\Users\\u\\AppData\\Local"):
            assert cache.default_cache_dir() == os.path.join("C:\\Users\\u\\AppData\\Local", "Sift", "Cache")
        with patched_env(LOCALAPPDATA=None, HOME="/home/u", USERPROFILE="/home/u"):
            assert cache.default_cache_dir() == os.path.join("/home/u", "AppData", "Local", "Sift", "Cache")


def test_pack_path_stable_and_distinct():
    with tmp() as d:
        a = pack_path(d, "/some/root")
        assert a == pack_path(d, "/some/root")
        assert a == pack_path(d, "/some/root/")           # abspath normalises the trailing slash
        assert a == pack_path(d, "/some/other/../root")
        assert a != pack_path(d, "/some/root2")
        assert a != pack_path(d, "/some")
        assert os.path.dirname(a) == d
        name = os.path.basename(a)
        assert name.endswith(PACK_EXT) and len(name) == 20 + len(PACK_EXT)
        assert all(ch in "0123456789abcdef" for ch in name[:20])
        assert pack_path(d, "/x") != pack_path(os.path.join(d, "sub"), "/x")
        assert os.path.basename(pack_path(d, "/x")) == os.path.basename(pack_path(os.path.join(d, "sub"), "/x"))


def test_pack_path_case_insensitive_with_windows_normcase():
    with tmp() as d:
        if os.path.normcase("A") == "A":                                     # POSIX: case matters
            assert pack_path(d, "/Some/Root") != pack_path(d, "/some/root")
        with patched(os.path, normcase=ntpath.normcase):
            assert pack_path(d, "/Some/Root") == pack_path(d, "/some/ROOT")
            assert pack_path(d, "/Some/Root") != pack_path(d, "/some/other")


def test_pack_path_unicode_and_surrogates():
    with tmp() as d:
        assert pack_path(d, "/données/日本語") != pack_path(d, "/données/中文")
        pack_path(d, "/bad\udcff/name")                  # undecodable names must not raise


# --------------------------------------------------------------------------- #
# Shared memory / MemoryStore
# --------------------------------------------------------------------------- #

def test_memorystore_put_view_roundtrip():
    s = MemoryStore(10 * cache.MB)
    try:
        blobs = [os.urandom(n) for n in (1, 10, 1000, 4096, 12345)]
        locs = [s.put(b) for b in blobs]
        assert all(loc is not None for loc in locs)
        for b, (name, off, n) in zip(blobs, locs):
            assert n == len(b)
            assert bytes(s.view(name, off, n)) == b
            assert name in s.names() and name in cache._own
        assert s.used == sum(map(len, blobs)) and s.garbage == 0 and not s.full
        assert s.put(b"") is None and not s.full
        s.discard(10)
        assert s.used == sum(map(len, blobs)) - 10 and s.garbage == 10
        # entries never overlap
        spans = sorted((off, off + n) for (name, off, n) in locs if name == locs[0][0])
        assert all(a[1] <= b[0] for a, b in zip(spans, spans[1:]))
    finally:
        s.release()


def test_memorystore_memoryview_and_bytearray_input():
    s = MemoryStore(cache.MB)
    try:
        data = bytes(range(256)) * 4
        l1 = s.put(memoryview(data)[10:500])
        l2 = s.put(bytearray(data[:100]))
        assert bytes(s.view(*l1)) == data[10:500]
        assert bytes(s.view(*l2)) == data[:100]
    finally:
        s.release()


def test_memorystore_segment_rollover():
    with patched(cache, SEGMENT_SIZE=1000):
        s = MemoryStore(10_000)
        try:
            locs = [s.put(bytes([i]) * 400) for i in range(5)]
            assert all(locs)
            names = [loc[0] for loc in locs]
            assert names[0] == names[1] != names[2]       # 2 fit in a 1000 byte segment
            assert names[2] == names[3] != names[4]
            assert len(s.names()) == 3
            for i, loc in enumerate(locs):
                assert bytes(s.view(*loc)) == bytes([i]) * 400
            assert s.allocated == 3000
        finally:
            s.release()


def test_memorystore_file_larger_than_segment():
    with patched(cache, SEGMENT_SIZE=1000):
        s = MemoryStore(20_000)
        try:
            small = s.put(b"a" * 100)
            big_data = os.urandom(3500)
            big = s.put(big_data)
            assert big is not None and big[1] == 0 and big[2] == 3500
            assert big[0] != small[0]
            assert s.allocated == 1000 + 3500
            assert bytes(s.view(*big)) == big_data
            after = s.put(b"b" * 50)                       # does not go into the (full) big segment
            assert after[0] not in (small[0], big[0]) or after[1] > 0
            assert bytes(s.view(*after)) == b"b" * 50
            assert bytes(s.view(*small)) == b"a" * 100
        finally:
            s.release()


def test_memorystore_limit_reached():
    with patched(cache, SEGMENT_SIZE=1000):
        s = MemoryStore(2500)
        try:
            ok = []
            for _ in range(20):
                loc = s.put(b"z" * 400)
                if loc is None:
                    break
                ok.append(loc)
            assert 4 <= len(ok) <= 6 and s.full
            assert s.allocated <= 2500
            assert s.put(b"q" * 3000) is None              # bigger than the whole budget
            for loc in ok:
                assert bytes(s.view(*loc)) == b"z" * 400   # earlier entries untouched
        finally:
            s.release()
    s = MemoryStore(100)
    try:
        assert s.put(b"x" * 101) is None and s.full
        assert s.names() == ()
        s2 = MemoryStore(0)
        assert s2.put(b"x") is None
        s2.release()
    finally:
        s.release()


def test_memorystore_release_frees_segments():
    s = MemoryStore(cache.MB)
    locs = [s.put(b"x" * 100) for _ in range(3)]
    names = list(s.names())
    assert names and all(n in cache._own for n in names)
    s.release()
    assert s.names() == ()
    assert not any(n in cache._own for n in names)
    for n in names:
        assert not segment_exists(n)
    assert s.put(b"x") is None                             # a released store hands out nothing
    s.release()                                            # idempotent
    assert locs[0] is not None


def test_memorystore_reserve_and_write():
    s = MemoryStore(cache.MB)
    try:
        loc = s.reserve(5)
        assert loc is not None and loc[2] == 5
        assert s.write(loc, b"hello")
        assert bytes(s.view(*loc)) == b"hello"
        assert s.reserve(0) is None
    finally:
        s.release()


def test_memorystore_concurrent_puts():
    s = MemoryStore(64 * cache.MB)
    try:
        results = {}

        def work(t):
            for i in range(200):
                data = bytes([t]) * (50 + i)
                results[(t, i)] = (s.put(data), data)

        ts = [threading.Thread(target=work, args=(t,)) for t in range(8)]
        for t in ts:
            t.start()
        for t in ts:
            t.join()
        assert len(results) == 1600
        for loc, data in results.values():
            assert loc is not None and bytes(s.view(*loc)) == data
    finally:
        s.release()


def test_attach_detach_in_process():
    s = MemoryStore(cache.MB)
    try:
        name, off, n = s.put(b"abc")
        shm = cache.attach_segment(name)
        assert shm is s.segments[name]                     # created here: same object
        cache.detach_segment(shm)                          # must not close the owner's handle
        assert bytes(s.view(name, off, n)) == b"abc"
        assert bytes(cache.attach_segment(name).buf[off:off + n]) == b"abc"
    finally:
        s.release()
    try:
        cache.attach_segment(name)
        raise AssertionError("attach to a released segment must fail")
    except FileNotFoundError:
        pass


def test_attach_foreign_segment_and_detach_closes():
    raw = cache.shared_memory.SharedMemory(create=True, size=64, name=f"sift_{os.getpid()}_foreign")
    try:
        raw.buf[:3] = b"xyz"
        assert raw.name not in cache._own
        h = cache.attach_segment(raw.name)
        assert h is not raw and bytes(h.buf[:3]) == b"xyz"
        cache.detach_segment(h)
        try:
            h.buf[0]
            closed = False
        except Exception:
            closed = True
        assert closed or h.buf is None
    finally:
        raw.close()
        try:
            raw.unlink()
        except FileNotFoundError:
            pass


def _child_read(name_off_n, q):
    import cache as c
    out = []
    for name, off, n in name_off_n:
        shm = c.attach_segment(name)
        out.append(bytes(shm.buf[off:off + n]))
        c.detach_segment(shm)
    q.put(out)


def test_attach_from_other_process():
    with patched(cache, SEGMENT_SIZE=2000):
        s = MemoryStore(100_000)
        try:
            blobs = [os.urandom(700), os.urandom(1500), os.urandom(5000), bytes(range(256)) * 3]
            locs = [s.put(b) for b in blobs]
            assert len({loc[0] for loc in locs}) >= 3
            ctx = multiprocessing.get_context("spawn")
            q = ctx.Queue()
            p = ctx.Process(target=_child_read, args=(list(locs), q))
            p.start()
            got = q.get(timeout=60)
            p.join(60)
            assert p.exitcode == 0
            assert got == blobs
            # the child exiting must not have destroyed the segments
            for b, loc in zip(blobs, locs):
                assert bytes(s.view(*loc)) == b
                assert segment_exists(loc[0])
        finally:
            s.release()


# --------------------------------------------------------------------------- #
# Dictionary
# --------------------------------------------------------------------------- #

def test_dictionary_deterministic_and_bounded():
    files = list(code_corpus(40).values())
    d1 = train_dictionary(files)
    d2 = train_dictionary(list(files))
    assert d1 == d2 and d1
    assert len(d1) <= DICT_SIZE
    d3 = train_dictionary(files, size=1000)
    assert 0 < len(d3) <= 1000
    assert train_dictionary(files, size=64) == train_dictionary(files, size=64)
    assert len(train_dictionary(files, size=64)) <= 64
    assert train_dictionary(files[::-1]) == d1 or len(train_dictionary(files[::-1])) <= DICT_SIZE


def test_dictionary_most_valuable_last():
    high = b"    return highvalue_common_line_for_every_single_file(argument_one, argument_two);"
    low = b"    rare_statement_only_in_two(x);"
    samples = []
    for i in range(50):
        body = b"int unique_%d = %d;\n" % (i, i * 7919) + high + b"\n"
        if i < 2:
            body += low + b"\n"
        samples.append(body)
    d = train_dictionary(samples)
    high, low = high.strip(), low.strip()               # the trainer keeps stripped lines
    assert high + b"\n" in d and low + b"\n" in d
    assert d.rfind(high) > d.rfind(low)
    assert d.endswith(high + b"\n")
    assert b"unique_3 " not in d                            # single-file strings are dropped


def test_dictionary_empty_and_tiny_samples():
    assert train_dictionary([]) == b""
    assert train_dictionary([b""]) == b""
    assert train_dictionary([b"a"]) == b""
    assert train_dictionary([b"just one file with some content\n"]) == b""    # df == 1 everywhere
    assert train_dictionary([b"ab\n", b"ab\n"]) == b""                         # lines too short
    d = train_dictionary([b"hello_world_line\n", b"hello_world_line\n"])
    assert d and len(d) <= DICT_SIZE
    assert choose_dictionary([]) == b""
    assert choose_dictionary([b"x"]) == b""


def test_dictionary_caps_huge_training_input():
    big = [b"line number %d of a very repetitive and long file\n" % (i % 50) * 800 for i in range(300)]
    assert sum(map(len, big)) > cache.TRAIN_CAP
    t = time.time()
    d = train_dictionary(big)
    assert len(d) <= DICT_SIZE and time.time() - t < 20


def test_dictionary_improves_compression():
    files = code_corpus(60, seed=3, size=2500)
    samples = list(files.values())
    d = choose_dictionary(samples, 6)
    assert d, "a code-like corpus must get a dictionary"
    plain = with_dict = 0
    for s in samples[:30]:
        plain += len(cache._compress(s, 6, b""))
        with_dict += len(cache._compress(s, 6, d))
    assert with_dict < plain * 0.9, (with_dict, plain)
    # and the compressed data decompresses with that dictionary only
    c = cache._compress(samples[0], 6, d)
    assert zlib.decompressobj(15, d).decompress(c) == samples[0]


def test_choose_dictionary_random_data_is_empty():
    rng = random.Random(7)
    samples = [rng.randbytes(20_000) for _ in range(20)]
    assert choose_dictionary(samples, 6) == b""
    assert choose_dictionary([rng.randbytes(500) for _ in range(5)], 1) == b""


# --------------------------------------------------------------------------- #
# Pack
# --------------------------------------------------------------------------- #

def tricky_files():
    rng = random.Random(42)
    f = {
        "crlf.txt": b"line1\r\nline2\r\n\r\nline4\rline5\n",
        "bom.txt": b"\xef\xbb\xbfhello bom\n",
        "utf16.txt": "hello utf16 \u00e9\u4e2d\n".encode("utf-16"),
        "utf16be.txt": "\ufeffhello be\n".encode("utf-16-be"),
        "cp1252.txt": b"caf\xe9 \x93quoted\x94 \x80 \x99\n",
        "nul.bin": b"a\x00b\x00" * 100 + b"\x00\x00\x00",
        "allbytes.dat": bytes(range(256)) * 5,
        "dir/日本語/файл é.txt": "unicode name \u2603\n".encode(),
        "with space/and,comma/\"quote\".txt": b"quoted\n",
        "back\\slash.txt": b"bs\n",
        "Makefile": b"all:\n\techo\n",
        ".gitignore": b"*.o\n",
        "one.txt": b"x",
        "empty.txt": b"",
        "exact.txt": rng.randbytes(BLOCK_SIZE),
        "minus1.txt": rng.randbytes(BLOCK_SIZE - 1),
        "plus1.txt": rng.randbytes(BLOCK_SIZE + 1),
        "huge.txt": (b"some repeated text line\n" * 20000) + rng.randbytes(300_000),
    }
    for i in range(1500):
        f[f"tiny/f{i:04d}.txt"] = rng.randbytes(rng.randrange(1, 40))
    return f


def test_pack_lossless_roundtrip_tricky_content():
    files = tricky_files()
    with tmp() as d:
        path = os.path.join(d, "p" + PACK_EXT)
        size = write_test_pack(path, files)
        assert size == os.path.getsize(path)
        pack = read_pack(path)
        assert pack.size == size
        verify_pack(pack, files)
        raw_total = sum(len(v) for v in files.values())
        assert sum(b[2] for b in pack.blocks) == raw_total
        assert not [n for n in os.listdir(d) if n.endswith(".tmp")]


def test_pack_index_fields():
    files = {"a/b.py": b"print(1)\n" * 50, "a/c.py": b"print(2)\n" * 50, "z.txt": b"zzz\n" * 10}
    entries = [("a/b.py", len(files["a/b.py"]), 111, files["a/b.py"]),
               ("a/c.py", len(files["a/c.py"]), 222, files["a/c.py"]),
               ("z.txt", len(files["z.txt"]), 333, files["z.txt"])]
    with tmp() as d:
        path = os.path.join(d, "p" + PACK_EXT)
        write_pack(path, "/my/root", entries, lambda r: r, level=3)
        raw = read_bytes(path)
        assert raw[:8] == b"SIFTPACK" and struct.unpack_from("<I", raw, 8)[0] == 1
        assert raw[-8:] == b"SIFTPACK"
        pack = read_pack(path)
        assert pack.root == "/my/root" and pack.level == 3
        assert pack.files["a/b.py"][:2] == (len(files["a/b.py"]), 111)
        assert pack.files["z.txt"][:2] == (len(files["z.txt"]), 333)
        assert pack.files["a/c.py"][1] == 222
        # files are sorted by (extension, rel) and concatenated: .py before .txt in one block
        order = sorted(pack.files, key=lambda r: (pack.files[r][2], pack.files[r][3]))
        assert order == ["a/b.py", "a/c.py", "z.txt"]
        assert len(pack.blocks) == 1 and pack.blocks[0][2] == sum(len(v) for v in files.values())
        verify_pack(pack, files)


def test_pack_sorted_by_extension_then_name_and_no_spanning():
    rng = random.Random(5)
    files = {f"d{i % 3}/f{i:03d}{ext}": rng.randbytes(rng.randrange(1000, 30000))
             for i, ext in zip(range(60), [".c", ".h", ".PY", ".txt"] * 15)}
    with tmp() as d:
        path = os.path.join(d, "p" + PACK_EXT)
        write_test_pack(path, files)
        pack = read_pack(path)
        order = sorted(pack.files, key=lambda r: (pack.files[r][2], pack.files[r][3]))
        assert order == sorted(files, key=lambda r: (os.path.splitext(r)[1].lower(), r))
        assert len(pack.blocks) > 3
        for rel, (size, _m, b, off) in pack.files.items():
            assert off + size <= pack.blocks[b][2]
        for b in pack.blocks[:-1]:
            assert b[2] >= BLOCK_SIZE
        verify_pack(pack, files)


def test_pack_empty_and_single():
    with tmp() as d:
        path = os.path.join(d, "p" + PACK_EXT)
        write_pack(path, "/r", [], lambda r: r)
        p = read_pack(path)
        assert p.files == {} and p.blocks == []
        write_test_pack(path, {"only.txt": b"only\n"})
        verify_pack(read_pack(path), {"only.txt": b"only\n"})


def test_pack_corrupt_header_variants():
    files = {f"f{i}.txt": os.urandom(5000) for i in range(30)}
    with tmp() as d:
        good = os.path.join(d, "good" + PACK_EXT)
        write_test_pack(good, files)
        raw = read_bytes(good)
        bad = os.path.join(d, "bad" + PACK_EXT)

        write_bytes(bad, b"XIFTPACK" + raw[8:])
        expect_corrupt(bad)
        write_bytes(bad, raw[:8] + struct.pack("<I", 2) + raw[12:])
        expect_corrupt(bad)
        write_bytes(bad, raw[:-8] + b"NOTMAGIC")
        expect_corrupt(bad)
        write_bytes(bad, b"")
        expect_corrupt(bad)
        write_bytes(bad, b"SIFT")
        expect_corrupt(bad)
        write_bytes(bad, b"garbage" * 100)
        expect_corrupt(bad)
        for cut in (len(raw) - 1, len(raw) - 44, len(raw) // 2, 20, 13):
            write_bytes(bad, raw[:cut])
            expect_corrupt(bad)
        write_bytes(bad, raw + b"trailing garbage")      # footer no longer at the end
        expect_corrupt(bad)
        try:
            read_pack(os.path.join(d, "missing" + PACK_EXT))
            raise AssertionError("expected OSError")
        except CorruptPack:
            raise AssertionError("missing file is not corruption")
        except OSError:
            pass


def test_pack_corrupt_flipped_byte_in_block():
    rng = random.Random(9)
    files = {f"f{i}.txt": rng.randbytes(20000) for i in range(12)}
    with tmp() as d:
        path = os.path.join(d, "p" + PACK_EXT)
        write_test_pack(path, files)
        raw = bytearray(read_bytes(path))
        pack = read_pack(path)
        off, clen, _ = pack.blocks[1]
        raw[off + clen // 2] ^= 0xFF
        write_bytes(path, bytes(raw))
        p2 = read_pack(path)                              # index is intact
        p2.block(0)
        try:
            p2.block(1)
            raise AssertionError("expected CorruptPack")
        except CorruptPack:
            pass
        # a block cut short (rawlen no longer matches) is rejected as well
        p3 = read_pack(path)
        bad = list(p3.blocks)
        bad[0] = (bad[0][0], bad[0][1], bad[0][2] + 1)
        p3.blocks = bad
        try:
            p3.block(0)
            raise AssertionError("expected CorruptPack")
        except CorruptPack:
            pass


def test_pack_corrupt_bad_offsets_and_index():
    files = {f"f{i}.txt": os.urandom(3000) for i in range(30)}
    with tmp() as d:
        good = os.path.join(d, "good" + PACK_EXT)
        write_test_pack(good, files)
        raw = read_bytes(good)
        total = len(raw)
        do, dl, io, il, m = cache._FOOTER.unpack_from(raw, total - cache._FOOTER.size)
        bad = os.path.join(d, "bad" + PACK_EXT)

        def footer(*vals):
            return raw[:total - cache._FOOTER.size] + cache._FOOTER.pack(*vals, m)

        for vals in [(do, dl, io, il + 10 ** 6), (do, dl, total, il), (io + 5, dl, io, il),
                     (do, 10 ** 9, io, il), (3, dl, io, il), (do, dl, 0, il), (do, dl, io - 1, il + 1)]:
            write_bytes(bad, footer(*vals))
            expect_corrupt(bad)

        def mut(fn):
            write_bytes(bad, mutate_index(raw, fn))
            expect_corrupt(bad)

        mut(lambda i: i.update(version=2))
        mut(lambda i: i.pop("files"))
        mut(lambda i: i.pop("blocks"))
        mut(lambda i: i.pop("root"))
        mut(lambda i: i.update(files=[["x.txt", 10, 1, 999, 0]]))                  # block index out of range
        mut(lambda i: i.update(files=[["x.txt", 10, 1, -1, 0]]))
        mut(lambda i: i.update(files=[["x.txt", 10, 1, 0, 10 ** 9]]))              # offset beyond block
        mut(lambda i: i.update(files=[["x.txt", -5, 1, 0, 0]]))
        mut(lambda i: i.update(files=[["x.txt", 10 ** 9, 1, 0, 0]]))
        mut(lambda i: i.update(files=[["x.txt", 10]]))                             # wrong arity
        mut(lambda i: i.update(files="nope"))
        mut(lambda i: i.update(blocks=[[0, 10, 10]]))                              # block inside header
        mut(lambda i: i.update(blocks=[[12, 10 ** 9, 10]]))                        # block past the data
        mut(lambda i: i.update(blocks=[[12, -1, 10]]))
        mut(lambda i: i.update(blocks=[["a", "b", "c"]]))
        # index that is not zlib / not json
        new = zlib.compress(b"not json")
        write_bytes(bad, raw[:io] + new + cache._FOOTER.pack(do, dl, io, len(new), m))
        expect_corrupt(bad)
        write_bytes(bad, raw[:io] + b"\x00" * il + cache._FOOTER.pack(do, dl, io, il, m))
        expect_corrupt(bad)


def _block_set(pack):
    return [bytes(pack.compressed(i)) for i in range(len(pack.blocks))]


def test_pack_incremental_reuses_unchanged_blocks():
    files = code_corpus(20, seed=11, size=40_000)         # ~2 files per block
    with tmp() as d:
        path = os.path.join(d, "p" + PACK_EXT)
        entries = pack_entries(files)
        write_pack(path, "/root", entries, lambda r: r, level=6)
        old = read_pack(path)
        old_blocks = _block_set(old)
        assert len(old_blocks) >= 8

        # change one file (new content, new size) and add another
        changed = sorted(files)[3]
        files2 = dict(files)
        files2[changed] = files[changed] + b"// edited\n"
        files2["src/new.cs"] = b"class New {}\n" * 100
        entries2 = []
        old_mt = {e[0]: e[2] for e in entries}
        for rel, data in files2.items():
            entries2.append((rel, len(data), old_mt.get(rel, 5) + (1 if rel == changed else 0), data))
        write_pack(path, "/root", entries2, lambda r: r, level=1, old=old)    # level differs: reuse is visible
        new = read_pack(path)
        verify_pack(new, files2)
        new_blocks = _block_set(new)
        assert new.zdict == old.zdict

        # blocks of the old pack that held no changed file appear byte-for-byte in the new pack
        old_groups = {}
        for rel, (_s, _m, b, _o) in old.files.items():
            old_groups.setdefault(b, []).append(rel)
        untouched = [b for b, rels in old_groups.items() if changed not in rels]
        assert len(untouched) == len(old_groups) - 1
        for b in untouched:
            assert old_blocks[b] in new_blocks, f"block {b} was recompressed"
        touched_block = next(b for b, rels in old_groups.items() if changed in rels)
        assert old_blocks[touched_block] not in new_blocks
        # the neighbours of the changed file are unchanged files that moved to a rebuilt block
        for rel in old_groups[touched_block]:
            if rel != changed:
                assert rel in new.files


def test_pack_deleted_file_invalidates_only_its_block():
    files = code_corpus(20, seed=12, size=40_000)
    with tmp() as d:
        path = os.path.join(d, "p" + PACK_EXT)
        write_test_pack(path, files, level=6)
        old = read_pack(path)
        old_blocks = _block_set(old)
        victim = sorted(files)[0]
        gone_block = old.files[victim][2]
        files2 = {k: v for k, v in files.items() if k != victim}
        entries2 = [(rel, len(files2[rel]), old.files[rel][1], files2[rel]) for rel in files2]
        write_pack(path, "/root", entries2, lambda r: r, level=1, old=old)
        new = read_pack(path)
        verify_pack(new, files2)
        assert victim not in new.files
        nb = _block_set(new)
        for b in range(len(old_blocks)):
            if b != gone_block:
                assert old_blocks[b] in nb


def test_pack_full_rebuild_when_less_than_half_reusable():
    rng = random.Random(13)
    files = {f"f{i:02d}.txt": " ".join(rng.choice(["alpha", "beta", "gamma", "delta", str(rng.random())])
                                        for _ in range(14000)).encode() for i in range(10)}
    with tmp() as d:
        path = os.path.join(d, "p" + PACK_EXT)
        entries = pack_entries(files)
        write_pack(path, "/root", entries, lambda r: r, level=9)
        old = read_pack(path)
        old_blocks = _block_set(old)
        assert len(old_blocks) == 10                       # each file closes a block on its own
        # modify 7 of 10 files: only 30% reusable -> everything is rebuilt (here at level 1)
        files2 = dict(files)
        mts = {e[0]: e[2] for e in entries}
        for rel in sorted(files)[:7]:
            files2[rel] = files[rel] + b" changed"
            mts[rel] += 1
        entries2 = [(rel, len(v), mts[rel], v) for rel, v in files2.items()]
        write_pack(path, "/root", entries2, lambda r: r, level=1, old=old)
        new = read_pack(path)
        verify_pack(new, files2)
        nb = _block_set(new)
        assert not any(b in nb for b in old_blocks), "nothing may be copied from the old pack"
        # while modifying only 2 of 10 reuses the other 8 verbatim
        files3 = dict(files)
        mts3 = {e[0]: e[2] for e in entries}
        for rel in sorted(files)[:2]:
            files3[rel] = files[rel] + b" changed"
            mts3[rel] += 1
        entries3 = [(rel, len(v), mts3[rel], v) for rel, v in files3.items()]
        write_pack(path, "/root", entries3, lambda r: r, level=1, old=old)
        n3 = read_pack(path)
        verify_pack(n3, files3)
        nb3 = _block_set(n3)
        assert sum(1 for b in old_blocks if b in nb3) == 8


def test_pack_write_is_atomic():
    files = {f"f{i}.txt": os.urandom(3000) for i in range(20)}
    with tmp() as d:
        path = os.path.join(d, "sub", "p" + PACK_EXT)       # directory is created on demand
        write_test_pack(path, files)
        assert os.listdir(os.path.dirname(path)) == [os.path.basename(path)]
        before = read_bytes(path)
        calls = [0]

        def exploding(ref):
            calls[0] += 1
            if calls[0] > 5:
                raise RuntimeError("boom")
            return ref

        try:
            write_pack(path, "/root", pack_entries({k: v + b"!" for k, v in files.items()}), exploding)
            raise AssertionError("expected RuntimeError")
        except RuntimeError:
            pass
        assert read_bytes(path) == before            # old pack untouched
        assert os.listdir(os.path.dirname(path)) == [os.path.basename(path)]    # no .tmp left behind


def test_pack_max_bytes_not_written():
    files = {f"f{i}.txt": os.urandom(3000) for i in range(20)}
    with tmp() as d:
        path = os.path.join(d, "p" + PACK_EXT)
        assert write_test_pack(path, files, max_bytes=1000) is None
        assert os.listdir(d) == []
        assert write_test_pack(path, files, max_bytes=10 ** 7) == os.path.getsize(path)


# --------------------------------------------------------------------------- #
# enforce_disk_limit
# --------------------------------------------------------------------------- #

def _fake_pack(d, name, size, age_s):
    p = os.path.join(d, name + PACK_EXT)
    write_bytes(p, b"x" * size)
    t = time.time() - age_s
    os.utime(p, (t, t))
    return p


def test_enforce_disk_limit_lru_order():
    with tmp() as d:
        a = _fake_pack(d, "a", 100, 500)      # oldest
        b = _fake_pack(d, "b", 100, 400)
        c = _fake_pack(d, "c", 100, 300)
        e = _fake_pack(d, "e", 100, 100)      # newest
        assert enforce_disk_limit(d, 1000) == []
        assert enforce_disk_limit(d, 300) == [a]
        assert not os.path.exists(a) and os.path.exists(b)
        assert enforce_disk_limit(d, 150) == [b, c]
        assert os.path.exists(e)
        assert enforce_disk_limit(d, 0) == [e]
        assert packs_in(d) == []


def test_enforce_disk_limit_mtime_touch_changes_order():
    with tmp() as d:
        a = _fake_pack(d, "a", 100, 500)
        b = _fake_pack(d, "b", 100, 400)
        os.utime(a)                            # a was just used
        assert enforce_disk_limit(d, 100) == [b]
        assert os.path.exists(a)


def test_enforce_disk_limit_keep_never_deleted():
    with tmp() as d:
        a = _fake_pack(d, "a", 100, 500)
        b = _fake_pack(d, "b", 100, 400)
        c = _fake_pack(d, "c", 100, 300)
        removed = enforce_disk_limit(d, 0, keep=a)
        assert sorted(removed) == sorted([b, c]) and os.path.exists(a)
        assert enforce_disk_limit(d, 0, keep=os.path.join(d, ".", "a" + PACK_EXT)) == []   # path is normalised


def test_enforce_disk_limit_stale_tmp_cleanup():
    with tmp() as d:
        old_tmp = os.path.join(d, "x.123.tmp")
        new_tmp = os.path.join(d, "y.456.tmp")
        other = os.path.join(d, "notes.txt")
        for p in (old_tmp, new_tmp, other):
            write_bytes(p, b"zz")
        t = time.time() - 7200
        os.utime(old_tmp, (t, t))
        os.utime(other, (t, t))
        p = _fake_pack(d, "a", 50, 10)
        removed = enforce_disk_limit(d, 10 ** 6)
        assert removed == [old_tmp]
        assert os.path.exists(new_tmp) and os.path.exists(other) and os.path.exists(p)


def test_enforce_disk_limit_ignores_non_packs_and_missing_dir():
    with tmp() as d:
        write_bytes(os.path.join(d, "big.dat"), b"x" * 10_000)
        a = _fake_pack(d, "a", 100, 10)
        assert enforce_disk_limit(d, 100) == []
        assert enforce_disk_limit(d, 99) == [a]
        assert os.path.exists(os.path.join(d, "big.dat"))
        assert enforce_disk_limit(os.path.join(d, "nope"), 0) == []
        os.mkdir(os.path.join(d, "dir" + PACK_EXT))               # a directory named like a pack
        assert enforce_disk_limit(d, 0) == []


# --------------------------------------------------------------------------- #
# FileCache
# --------------------------------------------------------------------------- #

def test_status_before_open():
    with tmp() as d, filecache(os.path.join(d, "c")) as c:
        s = c.status()
        assert s.root is None and s.state == "idle" and s.files == 0 and s.bytes == 0
        assert s.from_pack == s.from_disk == 0 and not s.full and s.error is None
        assert c.live_segments() == () and c.lookup("/x", 1, 1) is None
        assert c.disk_usage() == 0 and c.clear_disk() == 0
        assert c.wait_idle(5) is True


def test_preload_from_disk():
    with tmp() as d:
        root = os.path.join(d, "proj")
        os.makedirs(root)
        make_tree(root)
        expected = walk_list(preload_opts(root))
        assert len(expected) >= 8
        with filecache(os.path.join(d, "cache")) as c:
            c.open_folder(root, preload_opts(root))
            st = load(c, root)
            assert st.state == "ready" and st.root == root and st.error is None
            assert st.files == len(expected) == st.from_disk and st.from_pack == 0
            assert st.bytes == sum(s for _p, s, _m in expected) and not st.full
            assert c.live_segments()
            for path, size, mtime in expected:
                loc = c.lookup(path, size, mtime)
                assert loc is not None and loc[0] == path and loc[3] == size
                assert cached_bytes(c, path) == read_bytes(path)
            assert c.lookup(os.path.join(root, "image.png"), 5, 1) is None       # skipped by the walker
            assert packs_in(os.path.join(d, "cache")) == [os.path.basename(pack_path(os.path.join(d, "cache"), root))]
            assert st.pack_bytes == c.disk_usage() > 0


def test_lookup_validates_size_and_mtime():
    with tmp() as d:
        root = os.path.join(d, "p")
        write_files(root, {"a.txt": "hello a\n"})
        with filecache(os.path.join(d, "c")) as c:
            load(c, root)
            (path, size, mtime), = walk_list(preload_opts(root))
            assert c.lookup(path, size, mtime) is not None
            assert c.lookup(path, size + 1, mtime) is None
            assert c.lookup(path, size, mtime + 1) is None
            assert c.lookup(path + "x", size, mtime) is None


def test_lookup_key_is_normcased():
    with tmp() as d, filecache(os.path.join(d, "c"), persist=False) as c:
        with patched(os.path, normcase=ntpath.normcase), patched(cache, _CASE_SENSITIVE_FS=False):
            store = c._get_store()
            loc = store.put(b"data")
            c._publish(store, os.path.normcase("/A/b.TXT"), "/A/b.TXT", 4, 1, loc)
            assert c.lookup("/a/B.txt", 4, 1) is not None
            assert c.lookup("/A\\b.TXT", 4, 1) is not None
            assert c.lookup("/a/B.txt", 5, 1) is None and c.lookup("/a/B.txt", 4, 2) is None
            assert c.lookup("/a/c.txt", 4, 1) is None


def test_preload_from_pack():
    with tmp() as d:
        root = os.path.join(d, "proj")
        os.makedirs(root)
        make_tree(root)
        cd = os.path.join(d, "cache")
        n = len(walk_list(preload_opts(root)))
        with filecache(cd) as c1:
            load(c1, root)
        with filecache(cd) as c2:
            st = load(c2, root)
            assert st.from_pack == n and st.from_disk == 0 and st.files == n and st.error is None
            for path, size, mtime in walk_list(preload_opts(root)):
                assert cached_bytes(c2, path) == read_bytes(path)
            assert c2.status().pack_bytes > 0


def _option_cases():
    for query, regex in (("hello", False), ("hello", True), ("café", False),
                         (r"def \w+\(", True), (r"hel+o\b", True), ("Hello world", False)):
        for case in (False, True):
            for word in (False, True):
                for exts in ("default", None, {"json"}):
                    kw = dict(regex=regex, case_sensitive=case, whole_word=word)
                    if exts is None:
                        kw["extensions"] = None
                    elif exts == "default":
                        kw["extensions"] = set(engine.DEFAULT_EXTENSIONS)
                    else:
                        kw["extensions"] = set(exts)
                        kw["filenames"] = set(exts)
                    yield query, kw


def _compare_all(root, c, executor):
    n = 0
    for query, kw in _option_cases():
        o = opts_for(root, query, **kw)
        plain, ps = search_plain(o)
        got, gs = search_blocking(opts_for(root, query, **kw), executor=executor, cache=c)
        assert got == plain, (query, kw)
        assert gs.files_scanned == ps.files_scanned and gs.matches == ps.matches
        assert gs.files_cached == gs.files_scanned, (query, kw, gs)
        assert ps.files_cached == 0
        n += 1
    return n


def test_cached_results_identical_process_pool_from_pack():
    with tmp() as d:
        root = os.path.join(d, "proj")
        os.makedirs(root)
        make_tree(root)
        cd = os.path.join(d, "cache")
        with filecache(cd) as c1:
            load(c1, root)
        with filecache(cd) as c2:
            st = load(c2, root)
            assert st.from_pack > 0 and st.from_disk == 0
            assert _compare_all(root, c2, proc_pool()) >= 60


def test_cached_results_identical_thread_pool_from_disk():
    with tmp() as d:
        root = os.path.join(d, "proj")
        os.makedirs(root)
        make_tree(root)
        with filecache(os.path.join(d, "cache")) as c:
            st = load(c, root)
            assert st.from_disk > 0
            assert _compare_all(root, c, thread_pool()) >= 60


def test_cached_results_with_preload_matching_search_options():
    with tmp() as d:
        root = os.path.join(d, "proj")
        os.makedirs(root)
        make_tree(root)
        with filecache(os.path.join(d, "cache")) as c:
            load(c, root, opts_for(root))                 # same options as the searches
            res, st = search_blocking(opts_for(root), executor=proc_pool(), cache=c)
            assert st.files_cached == st.files_scanned > 0
            assert {os.path.relpath(r.path, root).replace("\\", "/") for r in res} == {
                "src/App.cs", "src/util/helpers.py", "data/config.json", "unicode.txt",
                "utf16.txt", "Makefile", "minified.js"}


def test_lookup_hit_in_worker_falls_back_to_disk_for_missing_segment():
    with tmp() as d:
        root = os.path.join(d, "p")
        write_files(root, {"a.txt": "hello\n"})
        path = os.path.join(root, "a.txt")
        key = ("hello", False, False, False)
        results, scanned, nbytes, binary, errors, cached = engine.scan_batch(
            [(path, "sift_no_such_segment", 0, 6)], key, 100, ())
        assert scanned == 1 and cached == 0 and errors == 0 and len(results) == 1


def test_modified_file_same_size_new_mtime():
    with tmp() as d:
        root = os.path.join(d, "p")
        write_files(root, {"a.txt": "hello AAAA\n", "b.txt": "nothing\n"})
        a = os.path.join(root, "a.txt")
        with filecache(os.path.join(d, "c")) as c:
            load(c, root)
            write_bytes(a, b"hello BBBB\n")                # same size
            bump_mtime(a)
            res, st = search_blocking(opts_for(root, "BBBB"), executor=thread_pool(), cache=c)
            assert [os.path.basename(r.path) for r in res] == ["a.txt"]
            assert st.files_cached == st.files_scanned - 1
            res, _ = search_blocking(opts_for(root, "AAAA"), executor=thread_pool(), cache=c)
            assert res == []                               # stale bytes are never served
            assert c.wait_idle(30)
            assert cached_bytes(c, a) == b"hello BBBB\n"
            res, st = search_blocking(opts_for(root, "BBBB"), executor=proc_pool(), cache=c)
            assert len(res) == 1 and st.files_cached == st.files_scanned


def test_modified_file_different_size():
    with tmp() as d:
        root = os.path.join(d, "p")
        write_files(root, {"a.txt": "hello\n", "b.txt": "other\n"})
        a = os.path.join(root, "a.txt")
        with filecache(os.path.join(d, "c")) as c:
            load(c, root)
            write_bytes(a, b"hello and a lot more text\n")
            os.utime(a, ns=(os.stat(a).st_atime_ns, os.stat(a).st_mtime_ns))   # mtime untouched: size alone must invalidate
            res, st = search_blocking(opts_for(root, "lot more"), executor=thread_pool(), cache=c)
            assert len(res) == 1 and st.files_cached == st.files_scanned - 1
            assert c.wait_idle(30)
            res, st = search_blocking(opts_for(root, "lot more"), executor=thread_pool(), cache=c)
            assert len(res) == 1 and st.files_cached == st.files_scanned


def test_deleted_file():
    with tmp() as d:
        root = os.path.join(d, "p")
        write_files(root, {"a.txt": "hello a\n", "b.txt": "hello b\n"})
        with filecache(os.path.join(d, "c")) as c:
            load(c, root)
            os.remove(os.path.join(root, "a.txt"))
            res, st = search_blocking(opts_for(root), executor=proc_pool(), cache=c)
            assert [os.path.basename(r.path) for r in res] == ["b.txt"]
            assert st.errors == 0 and st.files_cached == st.files_scanned == 1


def test_new_file():
    with tmp() as d:
        root = os.path.join(d, "p")
        write_files(root, {"a.txt": "hello a\n"})
        with filecache(os.path.join(d, "c")) as c:
            load(c, root)
            write_files(root, {"sub/new.txt": "hello new\n"})
            res, st = search_blocking(opts_for(root), executor=thread_pool(), cache=c)
            assert sorted(os.path.basename(r.path) for r in res) == ["a.txt", "new.txt"]
            assert st.files_scanned == 2 and st.files_cached == 1
            assert c.wait_idle(30)
            _, st = search_blocking(opts_for(root), executor=thread_pool(), cache=c)
            assert st.files_cached == st.files_scanned == 2


def test_file_changed_while_loading_is_left_uncached():
    with tmp() as d:
        root = os.path.join(d, "p")
        write_files(root, {"a.txt": "hello\n"})
        path = os.path.join(root, "a.txt")
        with filecache(os.path.join(d, "c"), persist=False) as c:
            st = os.stat(path)
            n = c._load_disk([(path, st.st_size + 3, st.st_mtime_ns)], threading.Event())
            assert n == 0 and c.lookup(path, st.st_size + 3, st.st_mtime_ns) is None
            assert c.lookup(path, st.st_size, st.st_mtime_ns) is None
            n = c._load_disk([(os.path.join(root, "gone.txt"), 5, 1)], threading.Event())
            assert n == 0                                  # unreadable files are skipped, not fatal


def test_file_changed_between_preload_and_search_and_pack():
    with tmp() as d:
        root = os.path.join(d, "p")
        files = {f"f{i}.txt": f"hello number {i}\n" for i in range(10)}
        write_files(root, files)
        cd = os.path.join(d, "c")
        with filecache(cd) as c:
            load(c, root)
        victim = os.path.join(root, "f3.txt")
        write_bytes(victim, b"hello number 3 but different\n")
        bump_mtime(victim)
        os.remove(os.path.join(root, "f4.txt"))
        write_files(root, {"f10.txt": "hello brand new\n"})
        with filecache(cd) as c2:
            st = load(c2, root)
            assert st.files == 10                          # 9 old - 1 changed + changed + new = 10 on disk
            assert st.from_pack == 8 and st.from_disk == 2 and st.error is None
            assert cached_bytes(c2, victim) == b"hello number 3 but different\n"
        with filecache(cd) as c3:                           # the rewritten pack matches the folder exactly
            st = load(c3, root)
            assert st.from_pack == 10 and st.from_disk == 0
            assert read_pack(pack_path(cd, root)).files.keys() == {f"f{i}.txt" for i in range(10) if i != 4} | {"f10.txt"}


def test_add_files_after_search_caches_misses():
    with tmp() as d:
        root = os.path.join(d, "p")
        os.makedirs(root)
        make_tree(root)
        with filecache(os.path.join(d, "c"), persist=False) as c:       # never opened: everything is a miss
            _, s1 = search_blocking(opts_for(root), executor=thread_pool(), cache=c)
            assert s1.files_cached == 0 and s1.files_scanned > 0
            assert c.wait_idle(30)
            st = c.status()
            assert st.files == s1.files_scanned and st.from_disk == s1.files_scanned
            res, s2 = search_blocking(opts_for(root), executor=proc_pool(), cache=c)
            assert s2.files_cached == s2.files_scanned == s1.files_scanned
            plain, _ = search_plain(opts_for(root))
            assert res == plain
        with filecache(os.path.join(d, "c")) as c:
            c.add_files([])                                # no-op
            c.add_files([(os.path.join(root, "notes.txt"), 14, 1)])   # wrong size: not cached
            assert c.wait_idle(30) and c.status().files == 0


def test_debounced_save_after_add_files():
    with tmp() as d:
        root = os.path.join(d, "p")
        write_files(root, {"a.txt": "hello a\n"})
        cd = os.path.join(d, "c")
        with patched(cache, SAVE_DELAY=0.3), filecache(cd) as c:
            load(c, root)
            pack_file = pack_path(cd, root)
            assert set(read_pack(pack_file).files) == {"a.txt"}
            write_files(root, {"b.txt": "hello b\n", "c.txt": "hello c\n"})
            search_blocking(opts_for(root), executor=thread_pool(), cache=c)      # misses -> add_files
            deadline = time.time() + 20
            while time.time() < deadline:                # no wait_idle: the debounce must fire by itself
                try:
                    if set(read_pack(pack_file).files) == {"a.txt", "b.txt", "c.txt"}:
                        break
                except (OSError, CorruptPack):
                    pass
                time.sleep(0.05)
            else:
                raise AssertionError("debounced save never happened")
            assert c.wait_idle(10)


def test_save_forced_even_if_clean():
    with tmp() as d:
        root = os.path.join(d, "p")
        write_files(root, {"a.txt": "hello a\n"})
        cd = os.path.join(d, "c")
        with filecache(cd) as c:
            load(c, root)
            os.remove(pack_path(cd, root))
            c.save()
            assert os.path.exists(pack_path(cd, root))


def test_small_memory_limit_partial_cache():
    with tmp() as d:
        root = os.path.join(d, "p")
        os.makedirs(root)
        make_tree(root)
        total = sum(s for _p, s, _m in walk_list(preload_opts(root)))
        limit = 6000                                       # minified.js (10 KB) can never fit
        with filecache(os.path.join(d, "c"), memory_limit=limit) as c:
            st = load(c, root)
            assert st.full and st.memory_limit == limit and 0 < st.bytes <= limit < total, (st, total)
            assert 0 < st.files < len(walk_list(preload_opts(root))), st
            for query, kw in list(_option_cases())[::7]:
                plain, ps = search_plain(opts_for(root, query, **kw))
                got, gs = search_blocking(opts_for(root, query, **kw), executor=proc_pool(), cache=c)
                assert got == plain, (query, kw)
                assert gs.files_cached <= gs.files_scanned
            _, gs = search_blocking(opts_for(root, extensions=None), executor=thread_pool(), cache=c)
            assert 0 < gs.files_cached < gs.files_scanned
            c.wait_idle(30)
            assert c.status().bytes <= limit and c.status().full
        # the pack only holds what is in memory; a later cache must still get correct results
        with filecache(os.path.join(d, "c")) as c2:
            load(c2, root)
            res, _ = search_blocking(opts_for(root), executor=thread_pool(), cache=c2)
            assert res == search_plain(opts_for(root))[0]


def test_small_memory_limit_independent_of_walk_order():
    """Files that do not fit are skipped; smaller ones after them are still cached."""
    with tmp() as d:
        root = os.path.join(d, "p")
        os.makedirs(root)
        make_tree(root)
        real = engine.walk_files
        for order in ("biggest_first", "smallest_first"):
            def ordered(opts, cancel=None, on_dir=None, _o=order):
                items = sorted(real(opts, cancel, on_dir), key=lambda t: t[1], reverse=(_o == "biggest_first"))
                yield from items
            with patched(engine, walk_files=ordered), filecache(os.path.join(d, "c_" + order),
                                                               memory_limit=6000) as c:
                st = load(c, root)
                assert st.full and 0 < st.bytes <= 6000 and 0 < st.files, (order, st)
                big = os.path.join(root, "minified.js")
                assert cached_bytes(c, big) is None
                res, s = search_blocking(opts_for(root), executor=thread_pool(), cache=c)
                assert res == search_plain(opts_for(root))[0]
                assert 0 < s.files_cached < s.files_scanned, (order, s)


def test_memory_limit_zero_caches_nothing():
    with tmp() as d:
        root = os.path.join(d, "p")
        write_files(root, {"a.txt": "hello\n"})
        with filecache(os.path.join(d, "c"), memory_limit=0) as c:
            st = load(c, root)
            assert st.files == 0 and st.full and c.live_segments() == ()
            res, s = search_blocking(opts_for(root), executor=thread_pool(), cache=c)
            assert len(res) == 1 and s.files_cached == 0


def test_disabled_cache_uses_disk_only():
    with tmp() as d:
        root = os.path.join(d, "p")
        os.makedirs(root)
        make_tree(root)
        cd = os.path.join(d, "c")
        with filecache(cd, enabled=False) as c:
            c.open_folder(root, preload_opts(root))
            assert c.wait_idle(10)
            st = c.status()
            assert st.state == "disabled" and st.files == 0
            assert c.live_segments() == () and not os.path.exists(cd)
            c.add_files([(os.path.join(root, "notes.txt"), 13, 1)])
            assert c.wait_idle(10) and c.status().files == 0
            res, s = search_blocking(opts_for(root), executor=thread_pool(), cache=c)
            assert s.files_cached == 0 and s.files_scanned > 0
            assert res == search_plain(opts_for(root))[0]
            assert c.lookup(os.path.join(root, "notes.txt"), 13, 1) is None
            assert not os.path.exists(cd) or packs_in(cd) == []


def test_configure_disable_and_reenable():
    with tmp() as d:
        root = os.path.join(d, "p")
        os.makedirs(root)
        make_tree(root)
        with filecache(os.path.join(d, "c")) as c:
            n = load(c, root).files
            assert n > 0
            old_segments = c.live_segments()
            c.configure(enabled=False)
            st = c.status()
            assert st.state == "disabled" and st.files == 0 and c.live_segments() == ()
            for name in old_segments:
                assert not segment_exists(name)           # no search active: released at once
            _, s = search_blocking(opts_for(root), executor=thread_pool(), cache=c)
            assert s.files_cached == 0
            c.configure(enabled=True)
            assert c.wait_idle(30)
            st = c.status()
            assert st.state == "ready" and st.files == n and st.from_pack == n
            _, s = search_blocking(opts_for(root, extensions=None), executor=thread_pool(), cache=c)
            assert s.files_cached == s.files_scanned


def test_configure_lowering_memory_limit_drops_memory():
    with tmp() as d:
        root = os.path.join(d, "p")
        os.makedirs(root)
        make_tree(root)
        with filecache(os.path.join(d, "c")) as c:
            full = load(c, root)
            segs = c.live_segments()
            c.configure(memory_limit=full.memory_limit)    # unchanged limit: nothing dropped
            assert c.live_segments() == segs
            c.configure(memory_limit=full.memory_limit * 2)  # raising: nothing dropped
            assert c.live_segments() == segs and c.status().files == full.files
            c.configure(memory_limit=6000)
            assert c.wait_idle(30)
            st = c.status()
            assert st.memory_limit == 6000 and st.full and 0 < st.files < full.files, (st, full)
            assert st.bytes <= 6000, st
            assert not set(segs) & set(c.live_segments())
            for name in segs:
                assert not segment_exists(name)
            res, _ = search_blocking(opts_for(root), executor=thread_pool(), cache=c)
            assert res == search_plain(opts_for(root))[0]
        with filecache(os.path.join(d, "c")) as c:
            try:
                c.configure(bogus=1)
                raise AssertionError("expected TypeError")
            except TypeError:
                pass


def test_configure_cache_dir_and_persist():
    with tmp() as d:
        root = os.path.join(d, "p")
        write_files(root, {"a.txt": "hello\n"})
        d1, d2 = os.path.join(d, "c1"), os.path.join(d, "c2")
        with filecache(d1) as c:
            load(c, root)
            assert len(packs_in(d1)) == 1
            c.configure(cache_dir=d2)
            assert c.disk_usage() == 0
            c.save()
            assert len(packs_in(d2)) == 1
            c.configure(persist=False)
            c.clear_disk()
            c.save()
            assert packs_in(d2) == []


def test_persist_false_writes_nothing():
    with tmp() as d:
        root = os.path.join(d, "p")
        os.makedirs(root)
        make_tree(root)
        cd = os.path.join(d, "c")
        with filecache(cd, persist=False) as c:
            st = load(c, root)
            assert st.files > 0 and st.pack_bytes == 0
            search_blocking(opts_for(root), executor=thread_pool(), cache=c)
            write_files(root, {"late.txt": "hello late\n"})
            search_blocking(opts_for(root), executor=thread_pool(), cache=c)
            c.save()
            assert c.wait_idle(30)
        assert not os.path.exists(cd) or os.listdir(cd) == []


def test_persist_false_ignores_existing_pack():
    with tmp() as d:
        root = os.path.join(d, "p")
        write_files(root, {"a.txt": "hello\n"})
        cd = os.path.join(d, "c")
        with filecache(cd) as c:
            load(c, root)
        before = read_bytes(pack_path(cd, root))
        with filecache(cd, persist=False) as c:
            st = load(c, root)
            assert st.from_pack == 0 and st.from_disk == 1
        assert read_bytes(pack_path(cd, root)) == before


def test_disk_limit_pack_too_big_not_written():
    with tmp() as d:
        root = os.path.join(d, "p")
        write_files(root, {f"f{i}.txt": "hello " + str(i) * 200 for i in range(5)})
        cd = os.path.join(d, "c")
        with filecache(cd, disk_limit=100) as c:
            st = load(c, root)
            assert st.files == 5 and st.pack_bytes == 0
            assert packs_in(cd) == [] and not [n for n in os.listdir(cd) if n.endswith(".tmp")] if os.path.isdir(cd) else True
            res, s = search_blocking(opts_for(root), executor=thread_pool(), cache=c)
            assert len(res) == 5 and s.files_cached == 5
        with filecache(cd) as c:                           # an existing pack is removed when it no longer fits
            load(c, root)
            assert len(packs_in(cd)) == 1
            c.configure(disk_limit=100)
            c.save()
            assert packs_in(cd) == [] and c.status().pack_bytes == 0


def test_disk_limit_zero_disables_persistence():
    with tmp() as d:
        root = os.path.join(d, "p")
        write_files(root, {"a.txt": "hello\n"})
        cd = os.path.join(d, "c")
        with filecache(cd, disk_limit=0) as c:
            assert load(c, root).files == 1
        assert not os.path.exists(cd) or packs_in(cd) == []


def test_disk_limit_evicts_least_recently_used_pack():
    with tmp() as d:
        cd = os.path.join(d, "c")
        roots = []
        for i in range(3):
            r = os.path.join(d, f"root{i}")
            write_files(r, {"a.txt": "hello " + "word " * 3000 + str(i)})
            roots.append(r)
        sizes = []
        with filecache(cd) as c:
            for r in roots[:2]:
                load(c, r)
                sizes.append(c.status().pack_bytes)
                time.sleep(0.05)
        t = time.time()
        os.utime(pack_path(cd, roots[0]), (t - 1000, t - 1000))
        os.utime(pack_path(cd, roots[1]), (t - 500, t - 500))
        limit = sizes[0] + sizes[1] + 10
        with filecache(cd, disk_limit=limit) as c:
            load(c, roots[2])
            assert os.path.exists(pack_path(cd, roots[2]))
            assert not os.path.exists(pack_path(cd, roots[0]))      # oldest went
            assert os.path.exists(pack_path(cd, roots[1]))
            assert c.disk_usage() <= limit


def test_corrupt_pack_is_recovered_whole_file():
    with tmp() as d:
        root = os.path.join(d, "p")
        os.makedirs(root)
        make_tree(root)
        cd = os.path.join(d, "c")
        with filecache(cd) as c:
            n = load(c, root).files
        pf = pack_path(cd, root)
        good = read_bytes(pf)
        for damaged in (b"this is not a pack", good[:len(good) // 2], b"X" + good[1:], b""):
            write_bytes(pf, damaged)
            with filecache(cd) as c:
                st = load(c, root)
                assert st.error and "damaged" in st.error, st.error
                assert st.files == n and st.from_pack == 0 and st.from_disk == n
                res, s = search_blocking(opts_for(root), executor=thread_pool(), cache=c)
                assert res == search_plain(opts_for(root))[0] and s.files_cached == s.files_scanned
            read_pack(pf)                                   # rebuilt, valid again
            with filecache(cd) as c:
                st = load(c, root)
                assert st.error is None and st.from_pack == n


def test_corrupt_pack_block_is_recovered():
    with tmp() as d:
        root = os.path.join(d, "p")
        write_files(root, {f"f{i}.txt": ("hello " + str(random.Random(i).random())) * 3000 for i in range(8)})
        cd = os.path.join(d, "c")
        with filecache(cd) as c:
            n = load(c, root).files
        pf = pack_path(cd, root)
        raw = bytearray(read_bytes(pf))
        p = read_pack(pf)
        off, clen, _ = p.blocks[2]
        raw[off + clen // 2] ^= 0xFF
        write_bytes(pf, bytes(raw))
        with filecache(cd) as c:
            st = load(c, root)
            assert st.error and "damaged" in st.error
            assert st.files == n and st.from_disk >= 1 and st.from_pack + st.from_disk == n
            res, s = search_blocking(opts_for(root), executor=thread_pool(), cache=c)
            assert res == search_plain(opts_for(root))[0] and s.files_cached == s.files_scanned
        # the pack on disk must be healthy again, not just carry the bad block forward
        p = read_pack(pf)
        for i in range(len(p.blocks)):
            p.block(i)
        with filecache(cd) as c:
            st = load(c, root)
            assert st.error is None and st.from_pack == n and st.from_disk == 0


def test_switching_roots_retires_old_segments():
    with tmp() as d:
        ra, rb = os.path.join(d, "a"), os.path.join(d, "b")
        write_files(ra, {"a1.txt": "hello a1\n", "a2.txt": "hello a2\n"})
        write_files(rb, {"b1.txt": "hello b1\n"})
        cd = os.path.join(d, "c")
        with filecache(cd) as c:
            load(c, ra)
            segs_a = c.live_segments()
            a_path = os.path.join(ra, "a1.txt")
            st_a = os.stat(a_path)
            assert c.lookup(a_path, st_a.st_size, st_a.st_mtime_ns)
            st = load(c, rb)
            assert st.root == rb and st.files == 1
            segs_b = c.live_segments()
            assert segs_b and not set(segs_a) & set(segs_b)
            for n in segs_a:
                assert not segment_exists(n)
            assert c.lookup(a_path, st_a.st_size, st_a.st_mtime_ns) is None
            assert pack_path(cd, ra) != pack_path(cd, rb)
            assert set(read_pack(pack_path(cd, ra)).files) == {"a1.txt", "a2.txt"}   # old root saved
            assert set(read_pack(pack_path(cd, rb)).files) == {"b1.txt"}
            res, s = search_blocking(opts_for(rb), executor=thread_pool(), cache=c)
            assert len(res) == 1 and s.files_cached == 1


def test_switching_roots_keeps_segments_while_search_active():
    with tmp() as d:
        ra, rb = os.path.join(d, "a"), os.path.join(d, "b")
        write_files(ra, {"a1.txt": "hello a1\n"})
        write_files(rb, {"b1.txt": "hello b1\n"})
        with filecache(os.path.join(d, "c")) as c:
            load(c, ra)
            segs_a = c.live_segments()
            c.begin_search()
            try:
                load(c, rb)
                for n in segs_a:
                    assert segment_exists(n)               # a running search still reads from them
                assert not set(segs_a) & set(c.live_segments())
            finally:
                c.end_search()
            for n in segs_a:
                assert not segment_exists(n)
            c.end_search()                                  # extra end must not break the counter
            c.begin_search()
            c.end_search()


def test_switch_root_unsaved_changes_are_saved_first():
    with tmp() as d:
        ra, rb = os.path.join(d, "a"), os.path.join(d, "b")
        write_files(ra, {"a1.txt": "hello a1\n"})
        write_files(rb, {"b1.txt": "hello b1\n"})
        cd = os.path.join(d, "c")
        with patched(cache, SAVE_DELAY=60), filecache(cd) as c:
            c.open_folder(ra, preload_opts(ra))
            deadline = time.time() + 20
            while c.status().state != "ready" and time.time() < deadline:
                time.sleep(0.02)
            assert not os.path.exists(pack_path(cd, ra))       # debounce has not fired
            c.open_folder(rb, preload_opts(rb))
            assert c.wait_idle(30)
            assert set(read_pack(pack_path(cd, ra)).files) == {"a1.txt"}
            assert set(read_pack(pack_path(cd, rb)).files) == {"b1.txt"}


def test_open_folder_same_root_is_incremental():
    with tmp() as d:
        root = os.path.join(d, "p")
        files = {f"f{i}.txt": "hello " + str(i) * 300 for i in range(12)}
        write_files(root, files)
        with filecache(os.path.join(d, "c")) as c:
            load(c, root)
            segs = c.live_segments()
            before = {p: c.lookup(p, s, m) for p, s, m in walk_list(preload_opts(root))}
            assert all(before.values())
            from_disk0 = c.status().from_disk
            write_files(root, {"new.txt": "hello brand new\n"})
            st = load(c, root)
            assert c.live_segments()[:len(segs)] == segs        # same memory kept
            assert st.files == 13 and st.from_disk == from_disk0 + 1
            for p, s, m in walk_list(preload_opts(root)):
                if p in before:
                    assert c.lookup(p, s, m) == before[p]       # untouched entries stay where they were
            # one modified file: only it is reloaded, its old region becomes garbage
            victim = os.path.join(root, "f5.txt")
            old_size = os.path.getsize(victim)
            write_bytes(victim, b"hello changed content\n")
            bump_mtime(victim)
            st = load(c, root)
            assert st.from_disk == from_disk0 + 2 and st.files == 13
            assert cached_bytes(c, victim) == b"hello changed content\n"
            assert c._store.garbage == old_size
            for p, s, m in walk_list(preload_opts(root)):
                if p != victim and p in before:
                    assert c.lookup(p, s, m) == before[p]
            # a removed file leaves the index
            os.remove(os.path.join(root, "f1.txt"))
            st = load(c, root)
            assert st.files == 12
            assert c.lookup(os.path.join(root, "f1.txt"), 1, 1) is None


def test_open_folder_same_root_fragmented_reloads_everything():
    with tmp() as d:
        root = os.path.join(d, "p")
        write_files(root, {f"f{i}.txt": "hello " + str(i) * 300 for i in range(6)})
        with filecache(os.path.join(d, "c")) as c:
            load(c, root)
            segs = c.live_segments()
            for i in range(6):
                p = os.path.join(root, f"f{i}.txt")
                write_bytes(p, ("hello changed " + str(i) * 100).encode())
                bump_mtime(p)
            st = load(c, root)
            assert st.files == 6 and not set(segs) & set(c.live_segments())
            assert c._store.garbage == 0
            for i in range(6):
                p = os.path.join(root, f"f{i}.txt")
                assert cached_bytes(c, p) == ("hello changed " + str(i) * 100).encode()


def test_search_while_preload_runs():
    with tmp() as d:
        root = os.path.join(d, "p")
        files = code_corpus(1200, seed=4, size=1500)
        write_files(root, files)
        o = lambda: opts_for(root, "Handle", extensions={"cs"}, filenames=set())   # noqa: E731
        plain, ps = search_plain(o())
        with filecache(os.path.join(d, "c")) as c:
            c.open_folder(root, preload_opts(root))
            seen = []
            for ex in (thread_pool(), proc_pool(), thread_pool()):
                res, st = search_blocking(o(), executor=ex, cache=c)
                assert res == plain and st.files_scanned == ps.files_scanned
                seen.append(st.files_cached)
            assert c.wait_idle(60)
            res, st = search_blocking(o(), executor=proc_pool(), cache=c)
            assert res == plain and st.files_cached == st.files_scanned == 1200
            assert c.status().files == 1200


def test_lookups_from_threads_during_preload_never_see_torn_data():
    with tmp() as d:
        root = os.path.join(d, "p")
        files = code_corpus(600, seed=8, size=1500)
        write_files(root, files)
        walked = walk_list(preload_opts(root))
        errors = []
        stop = threading.Event()

        with filecache(os.path.join(d, "c")) as c:
            def reader():
                try:
                    while not stop.is_set():
                        for path, size, mtime in walked:
                            loc = c.lookup(path, size, mtime)
                            if loc is None:
                                continue
                            _p, name, off, n = loc
                            shm = cache.attach_segment(name)
                            if bytes(shm.buf[off:off + n]) != files[os.path.relpath(path, root).replace("\\", "/")]:
                                errors.append(path)
                                return
                        # Yield between passes like a real search does. Three
                        # threads spinning on lookup() without ever releasing
                        # the GIL starve the loader on Python 3.10.
                        time.sleep(0.001)
                except Exception as e:                      # pragma: no cover
                    errors.append(repr(e))

            ts = [threading.Thread(target=reader, daemon=True) for _ in range(3)]
            for t in ts:
                t.start()
            try:
                c.open_folder(root, preload_opts(root))
                assert c.wait_idle(60), c.status()
            finally:
                stop.set()                                  # never leave spinning threads behind
                for t in ts:
                    t.join()
            assert not errors, errors[:3]
            assert c.status().files == 600


def test_close_idempotent_and_never_opened():
    with tmp() as d:
        c = FileCache(cache_dir=os.path.join(d, "c"))
        c.close()
        c.close()
        root = os.path.join(d, "p")
        write_files(root, {"a.txt": "hello\n"})
        c = FileCache(cache_dir=os.path.join(d, "c"))
        try:
            load(c, root)
            segs = c.live_segments()
            c.close()
            c.close()
            st = c.status()
            assert st.state == "idle" and st.files == 0 and st.root is None
            assert c.live_segments() == () and all(not segment_exists(n) for n in segs)
            assert c.lookup(os.path.join(root, "a.txt"), 6, 1) is None
            c.add_files([(os.path.join(root, "a.txt"), 6, 1)])        # after close: harmless
            c.begin_search()
            c.end_search()
            # a closed cache can be used again
            st = load(c, root)
            assert st.files == 1 and st.from_pack == 1
        finally:
            c.close()


def test_close_saves_dirty_state():
    with tmp() as d:
        root = os.path.join(d, "p")
        write_files(root, {"a.txt": "hello a\n"})
        cd = os.path.join(d, "c")
        with patched(cache, SAVE_DELAY=300):
            c = FileCache(cache_dir=cd)
            try:
                c.open_folder(root, preload_opts(root))
                deadline = time.time() + 20
                while c.status().state != "ready" and time.time() < deadline:
                    time.sleep(0.02)
                assert not os.path.exists(pack_path(cd, root))      # still waiting for the debounce
                c.close()
                assert set(read_pack(pack_path(cd, root)).files) == {"a.txt"}
            finally:
                c.close()
            c = FileCache(cache_dir=cd)
            try:
                load(c, root)
                write_files(root, {"b.txt": "hello b\n"})
                search_blocking(opts_for(root), executor=thread_pool(), cache=c)
                deadline = time.time() + 20
                while c.status().files < 2 and time.time() < deadline:
                    time.sleep(0.02)
                assert c.status().files == 2
                # wait for the add job, then close before the (300 s) debounce fires
                for _ in range(200):
                    with c._cv:
                        if not c._jobs and not c._busy:
                            break
                    time.sleep(0.01)
                c.close()
                assert set(read_pack(pack_path(cd, root)).files) == {"a.txt", "b.txt"}
            finally:
                c.close()


def test_close_during_preload_does_not_hang_or_write_partial_pack():
    with tmp() as d:
        root = os.path.join(d, "p")
        write_files(root, code_corpus(800, seed=2, size=1500))
        cd = os.path.join(d, "c")
        c = FileCache(cache_dir=cd)
        try:
            c.open_folder(root, preload_opts(root))
            c.close()
            assert c.live_segments() == ()
        finally:
            c.close()
        if packs_in(cd):                                     # if one was written, it must be complete and valid
            p = read_pack(pack_path(cd, root))
            for i in range(len(p.blocks)):
                p.block(i)


def test_clear_disk_and_disk_usage():
    with tmp() as d:
        ra, rb = os.path.join(d, "a"), os.path.join(d, "b")
        write_files(ra, {"a.txt": "hello a\n" * 50})
        write_files(rb, {"b.txt": "hello b\n" * 50})
        cd = os.path.join(d, "c")
        with filecache(cd) as c:
            load(c, ra)
            s1 = c.status().pack_bytes
            load(c, rb)
            s2 = c.status().pack_bytes
            c.wait_idle(10)
            assert c.disk_usage() == s1 + s2 and len(packs_in(cd)) == 2
            write_bytes(os.path.join(cd, "keep.txt"), b"not a pack")
            assert c.clear_disk() == s1 + s2
            assert c.disk_usage() == 0 and packs_in(cd) == []
            assert os.path.exists(os.path.join(cd, "keep.txt"))
            assert c.status().pack_bytes == 0
            assert c.clear_disk() == 0


def test_compression_levels():
    with tmp() as d:
        root = os.path.join(d, "p")
        write_files(root, code_corpus(30, seed=21, size=3000))
        sizes = {}
        for level in (1, 9):
            cd = os.path.join(d, f"c{level}")
            with filecache(cd, level=level) as c:
                st = load(c, root)
                assert st.error is None
            p = read_pack(pack_path(cd, root))
            assert p.level == level
            verify_pack(p, {os.path.relpath(pp, root).replace("\\", "/"): read_bytes(pp)
                            for pp, _s, _m in walk_list(preload_opts(root))})
            sizes[level] = os.path.getsize(pack_path(cd, root))
        assert sizes[9] <= sizes[1]


def test_pack_roundtrip_through_filecache_is_lossless():
    with tmp() as d:
        root = os.path.join(d, "p")
        files = {k: v for k, v in tricky_files().items() if len(v) and "huge" not in k and "tiny/" not in k}
        files = {k: v for k, v in files.items() if not k.endswith(".bin")}
        if os.name == "nt":                                  # names Windows cannot create
            files = {k: v for k, v in files.items() if not any(ch in k for ch in '<>:"\\|?*')}
        write_files(root, files)
        cd = os.path.join(d, "c")
        with filecache(cd) as c:
            load(c, root, opts_for(root, extensions=None))
        with filecache(cd) as c:
            st = load(c, root, opts_for(root, extensions=None))
            assert st.from_disk == 0 and st.from_pack > 0
            for path, _s, _m in walk_list(opts_for(root, extensions=None)):
                assert cached_bytes(c, path) == read_bytes(path), path


def test_status_error_reset_on_new_open():
    with tmp() as d:
        root = os.path.join(d, "p")
        write_files(root, {"a.txt": "hello\n"})
        cd = os.path.join(d, "c")
        with filecache(cd) as c:
            load(c, root)
        write_bytes(pack_path(cd, root), b"junk")
        with filecache(cd) as c:
            assert load(c, root).error
            assert load(c, root).error is None             # pack is healthy now


# --------------------------------------------------------------------------- #
# Performance sanity
# --------------------------------------------------------------------------- #

def test_performance_sanity_many_files():
    with tmp() as d:
        root = os.path.join(d, "p")
        n = 3000
        rng = random.Random(77)
        for i in range(n):
            sub = os.path.join(root, f"dir{i % 40}")
            os.makedirs(sub, exist_ok=True)
            body = "".join(f"    int value_{rng.randrange(100)} = Compute({rng.randrange(1000)});\n"
                           for _ in range(rng.randrange(20, 80)))
            write_bytes(os.path.join(sub, f"f{i}.cs"), (f"class C{i} {{\n" + body + "}\n").encode())
        cd = os.path.join(d, "c")
        with filecache(cd) as c1:
            t = time.perf_counter()
            st1 = load(c1, root)
            t_disk = time.perf_counter() - t
            assert st1.files == n and st1.from_disk == n
        with filecache(cd) as c2:
            t = time.perf_counter()
            st2 = load(c2, root)
            t_pack = time.perf_counter() - t
            assert st2.files == n and st2.from_pack == n and st2.from_disk == 0
            assert t_pack < t_disk * 2 + 0.5, (t_pack, t_disk)       # sanity, not a benchmark
            assert os.path.getsize(pack_path(cd, root)) < st2.bytes / 2
            o = opts_for(root, "Compute", extensions={"cs"}, filenames=set(), max_total_hits=10 ** 9)   # budget cut-off is order dependent
            res, st = search_blocking(o, executor=proc_pool(), cache=c2)
            assert st.files_scanned == n and st.files_cached == st.files_scanned
            assert res == search_plain(o)[0]
            print(f"      [perf] {n} files: disk preload {t_disk:.2f}s, pack preload {t_pack:.2f}s", flush=True)


# --------------------------------------------------------------------------- #
# Directory-level scheduling (workers list, validate and scan whole folders)
# --------------------------------------------------------------------------- #

def _same_as_plain(root, c, executor, queries=("hello", "Hello", "greeting")):
    """Cached results must equal an uncached search for a spread of options; returns the last stats."""
    st = None
    for q in queries:
        for kw in ({}, {"case_sensitive": True}, {"whole_word": True}, {"extensions": None},
                   {"excluded_dirs": set()}, {"excluded_dirs": {"src"}}, {"excluded_dirs": {"UTIL", "Data"}},
                   {"max_file_size": 40}, {"extensions": {"txt"}, "filenames": {"makefile"}}):
            got, st = search_blocking(opts_for(root, q, **kw), executor=executor, cache=c)
            want, ws = search_plain(opts_for(root, q, **kw))
            assert got == want, (q, kw)
            assert st.files_scanned == ws.files_scanned and st.matches == ws.matches, (q, kw, st, ws)
    return st


def test_dirs_snapshot_lists_every_walked_dir_and_files_per_dir():
    with tmp() as d:
        root = os.path.join(d, "p")
        os.makedirs(root)
        make_tree(root)
        write_files(root, {"onlybin/pic.png": "x", "empty/readme.nothing": "y"})
        os.makedirs(os.path.join(root, "reallyempty"))
        with filecache(os.path.join(d, "c")) as c:
            assert c.snapshot_dirs(root) == ([], {})
            load(c, root)
            dirs, by_dir = c.snapshot_dirs(root)
            want = {os.path.normcase(p) for p in
                    [root] + [os.path.join(root, x) for x in
                              ("src", os.path.join("src", "util"), "data", "onlybin", "empty", "reallyempty")]}
            assert {os.path.normcase(x) for x in dirs} == want, dirs        # dirs without cached files included
            assert os.path.normcase(os.path.join(root, "node_modules")) not in {os.path.normcase(x) for x in dirs}
            n = sum(len(v) for v in by_dir.values())
            assert n == c.status().files
            names = by_dir[os.path.normcase(os.path.join(root, "src", "util"))]
            assert set(names) == {os.path.normcase("helpers.py")}
            e = names[os.path.normcase("helpers.py")]
            path = os.path.join(root, "src", "util", "helpers.py")
            assert c.lookup(path, e[0], e[1]) == (path, e[2], e[3], e[4])
            assert c.snapshot_dirs(root) == (dirs, by_dir) and c.snapshot_dirs(root)[1] is by_dir   # cached copy
            # a subfolder is covered, a parent or a stranger is not
            assert c.snapshot_dirs(os.path.join(root, "src"))[0] == dirs
            assert c.snapshot_dirs(d)[0] == [] and c.snapshot_dirs(os.path.join(d, "other"))[0] == []
            write_files(root, {"fresh/new.txt": "hello"})
            c.add_files([(os.path.join(root, "fresh", "new.txt"), 5, os.stat(os.path.join(root, "fresh", "new.txt")).st_mtime_ns)])
            assert c.wait_idle(30)
            dirs2, by_dir2 = c.snapshot_dirs(root)          # invalidated by the change
            assert os.path.normcase(os.path.join(root, "fresh")) in {os.path.normcase(x) for x in dirs2}
            assert sum(len(v) for v in by_dir2.values()) == n + 1
            os.remove(os.path.join(root, "fresh", "new.txt"))
            os.rmdir(os.path.join(root, "fresh"))
            c.open_folder(root, preload_opts(root))          # the next preload forgets what is gone
            assert c.wait_idle(30)
            dirs3, by_dir3 = c.snapshot_dirs(root)
            assert os.path.normcase(os.path.join(root, "fresh")) not in {os.path.normcase(x) for x in dirs3}
            assert sum(len(v) for v in by_dir3.values()) == n


def test_dirs_cached_search_is_identical_process_and_thread_pool():
    with tmp() as d:
        root = os.path.join(d, "p")
        os.makedirs(root)
        make_tree(root)
        with filecache(os.path.join(d, "c")) as c:
            load(c, root)
            for ex in (proc_pool(), thread_pool()):
                st = _same_as_plain(root, c, ex)
                assert st.errors == 0
            res, st = search_blocking(opts_for(root), executor=proc_pool(), cache=c)
            assert st.files_cached == st.files_scanned > 0, st
            # Diagnostic only: Windows' thread clock ticks in ~15.6 ms steps,
            # so a tiny tree can legitimately measure 0.
            assert st.worker_cpu >= 0, st


def test_dirs_new_directory_after_preload():
    with tmp() as d:
        root = os.path.join(d, "p")
        os.makedirs(root)
        make_tree(root)
        with filecache(os.path.join(d, "c")) as c:
            load(c, root)
            write_files(root, {"brand/new/deep/x.txt": "hello deep\n", "brand/y.txt": "hello y\n",
                               "src/util/later/z.py": "hello z\n"})
            for ex in (proc_pool(), thread_pool()):
                res, st = search_blocking(opts_for(root), executor=ex, cache=c)
                want, ws = search_plain(opts_for(root))
                assert res == want and st.files_scanned == ws.files_scanned
                assert {os.path.basename(r.path) for r in res} >= {"x.txt", "y.txt", "z.py"}
                if ex is proc_pool():                          # the first search caches the misses afterwards
                    assert st.files_cached == st.files_scanned - 3, st
                assert c.wait_idle(30)
            assert c.wait_idle(30)                                 # the misses get cached ...
            res, st = search_blocking(opts_for(root), executor=proc_pool(), cache=c)
            assert st.files_cached == st.files_scanned            # ... and the new folders are known
            assert os.path.normcase(os.path.join(root, "brand", "new", "deep")) in \
                {os.path.normcase(x) for x in c.snapshot_dirs(root)[0]}


def test_dirs_deleted_directory_and_deleted_file():
    with tmp() as d:
        root = os.path.join(d, "p")
        os.makedirs(root)
        make_tree(root)
        with filecache(os.path.join(d, "c")) as c:
            load(c, root)
            import shutil
            shutil.rmtree(os.path.join(root, "src"))              # a folder with a nested folder
            os.remove(os.path.join(root, "notes.txt"))
            for ex in (proc_pool(), thread_pool()):
                st = _same_as_plain(root, c, ex)
                assert st.errors == 0
            res, st = search_blocking(opts_for(root), executor=thread_pool(), cache=c)
            assert "App.cs" not in {os.path.basename(r.path) for r in res}
            assert st.errors == 0 and st.files_cached == st.files_scanned


def test_dirs_excluded_dirs_differ_from_preload():
    with tmp() as d:
        root = os.path.join(d, "p")
        os.makedirs(root)
        make_tree(root)
        write_files(root, {"src/util/deeper/more.txt": "hello more\n", "Src2/x.txt": "hello x\n"})
        with filecache(os.path.join(d, "c")) as c:
            pre = opts_for(root, extensions=None, excluded_dirs={"node_modules"})   # bin IS preloaded here
            load(c, root, pre)
            assert os.path.normcase(os.path.join(root, "bin", "Debug")) in {os.path.normcase(x) for x in c.snapshot_dirs(root)[0]}
            for ex in (proc_pool(), thread_pool()):
                # stricter than the preload: cached folders must not be searched (case-insensitively, any depth)
                for excl in ({"bin", "node_modules"}, {"UTIL".lower()}, {"debug"}, {"src"}, {"deeper"}):
                    got, st = search_blocking(opts_for(root, excluded_dirs=set(excl)), executor=ex, cache=c)
                    want, ws = search_plain(opts_for(root, excluded_dirs=set(excl)))
                    assert got == want and st.files_scanned == ws.files_scanned, excl
                # looser: node_modules was not preloaded and is found by listing its parent
                got, st = search_blocking(opts_for(root, excluded_dirs=set()), executor=ex, cache=c)
                want, ws = search_plain(opts_for(root, excluded_dirs=set()))
                assert got == want and any("node_modules" in r.path for r in got)
                assert st.files_cached >= st.files_scanned - 1       # at most node_modules/lib/index.js is read from disk
                assert c.wait_idle(30)


def test_dirs_subfolder_root_of_cached_root():
    with tmp() as d:
        root = os.path.join(d, "p")
        os.makedirs(root)
        make_tree(root)
        with filecache(os.path.join(d, "c")) as c:
            load(c, root)
            for sub in ("src", os.path.join("src", "util"), "data", "nothing"):
                for ex in (proc_pool(), thread_pool()):
                    o = opts_for(os.path.join(root, sub))
                    got, st = search_blocking(o, executor=ex, cache=c)
                    want, ws = search_plain(opts_for(os.path.join(root, sub)))
                    assert got == want and st.files_scanned == ws.files_scanned, sub
                    assert st.files_cached == st.files_scanned and st.errors == 0
                    assert all(r.path.startswith(os.path.join(root, sub)) for r in got)
            # an excluded name above the root does not matter, one below it does
            o = opts_for(os.path.join(root, "src"), excluded_dirs={"src"})
            got, _ = search_blocking(o, executor=thread_pool(), cache=c)
            assert got == search_plain(opts_for(os.path.join(root, "src"), excluded_dirs={"src"}))[0] != []
            # a search of the parent of the cached root still serves the cached files
            got, st = search_blocking(opts_for(d), executor=thread_pool(), cache=c)
            assert got == search_plain(opts_for(d))[0] and st.files_cached == st.files_scanned > 0


def test_dirs_changed_file_same_size_new_mtime_and_misses_reported():
    with tmp() as d:
        root = os.path.join(d, "p")
        write_files(root, {"a/x.txt": "hello AAAA\n", "a/y.txt": "nothing\n", "b/z.txt": "hello z\n"})
        x = os.path.join(root, "a", "x.txt")
        with filecache(os.path.join(d, "c")) as c:
            load(c, root)
            write_bytes(x, b"hello BBBB\n")
            bump_mtime(x)
            for ex in (proc_pool(), thread_pool()):
                res, st = search_blocking(opts_for(root, "BBBB"), executor=ex, cache=c)
                assert [os.path.basename(r.path) for r in res] == ["x.txt"]
                if ex is proc_pool():                       # afterwards the new bytes are cached
                    assert st.files_cached == st.files_scanned - 1
                res, _ = search_blocking(opts_for(root, "AAAA"), executor=ex, cache=c)
                assert res == []
                assert c.wait_idle(30)
            assert cached_bytes(c, x) == b"hello BBBB\n"


def test_dirs_directory_replaced_by_symlink_is_not_followed():
    with tmp() as d:
        root = os.path.join(d, "p")
        write_files(root, {"a/x.txt": "hello a\n", "b/y.txt": "hello b\n"})
        write_files(d, {"elsewhere/q.txt": "hello q\n"})
        with filecache(os.path.join(d, "c")) as c:
            load(c, root)
            import shutil
            shutil.rmtree(os.path.join(root, "a"))
            try:
                os.symlink(os.path.join(d, "elsewhere"), os.path.join(root, "a"), target_is_directory=True)
            except (OSError, NotImplementedError, AttributeError):
                return                                          # no symlinks here
            got, st = search_blocking(opts_for(root), executor=thread_pool(), cache=c)
            assert got == search_plain(opts_for(root))[0]
            assert [os.path.basename(r.path) for r in got] == ["y.txt"]
            # a root that is itself a link is still searched
            link = os.path.join(d, "rootlink")
            os.symlink(root, link, target_is_directory=True)
            got, _ = search_blocking(opts_for(link), executor=thread_pool(), cache=c)
            assert got == search_plain(opts_for(link))[0] and len(got) == 1


def test_dirs_pipeline_without_cache_and_with_empty_cache_matches():
    with tmp() as d:
        root = os.path.join(d, "p")
        os.makedirs(root)
        make_tree(root)
        want, ws = search_plain(opts_for(root))
        for ex in (proc_pool(), thread_pool()):
            s = engine.Search(opts_for(root), ex)
            s.dir_pipeline = True                                  # same pipeline, nothing cached
            s.start()
            got = []
            while (r := s.results.get()) is not None:
                got.append(r)
            got.sort(key=lambda r: r.path.lower())
            assert got == want and s.stats.files_scanned == ws.files_scanned and s.stats.files_cached == 0
        with filecache(os.path.join(d, "c")) as c:                 # cache attached but not loaded yet
            res, st = search_blocking(opts_for(root), executor=proc_pool(), cache=c)
            assert res == want and st.files_cached == 0
            assert c.wait_idle(30)
            res, st = search_blocking(opts_for(root), executor=proc_pool(), cache=c)
            assert res == want and st.files_cached == st.files_scanned


def test_seed_dirs_and_walk_filter_helpers():
    root = os.path.join("r", "proj")
    o = SearchOptions(root=root, query="x", excluded_dirs={"bin", "obj"})
    known = [root, os.path.join(root, "src"), os.path.join(root, "src", "BIN", "x"),
             os.path.join(root, "src", "ok"), os.path.join(root, "Obj"), root + "2", os.path.join("r", "other")]
    got = engine.seed_dirs(o, known)
    assert got == [os.path.join(root, "src"), os.path.join(root, "src", "ok")], got
    assert engine.seed_dirs(SearchOptions(root=root + os.sep, query="x", excluded_dirs=set()), known[:2]) == \
        [os.path.join(root + os.sep, "src")]
    f = engine.WalkFilter.from_options(o)
    import pickle
    assert pickle.loads(pickle.dumps(f)) == f
    with tmp() as d:
        write_files(d, {"a.py": "x", "B.TXT": "y", "Makefile": "z", "e.png": "p", "big.py": "q" * 50, "sub/c.py": "x"})
        files, subdirs = engine.list_dir(d, engine.WalkFilter.from_options(
            SearchOptions(root=d, query="x", extensions={"py", "txt"}, max_file_size=10)))
        assert sorted(n for n, _p, _s, _m in files) == ["B.TXT", "Makefile", "a.py"]   # extension, case, size filters
        assert [os.path.basename(p) for p in subdirs] == ["sub"]
        assert engine.list_dir(os.path.join(d, "nope"), f) is None
        seen = []
        got = list(walk_files(opts_for(d), None, seen.append))
        assert seen[0] == d and len(seen) == 2 and {os.path.basename(p) for p, _s, _m in got} == {"a.py", "B.TXT", "Makefile", "big.py", "c.py"}


def test_dirs_cancel_and_stats_consistency():
    with tmp() as d:
        root = os.path.join(d, "p")
        os.makedirs(root)
        write_files(root, {f"d{i}/f{j}.txt": "hello\n" for i in range(40) for j in range(5)})
        with filecache(os.path.join(d, "c")) as c:
            load(c, root)
            s = engine.Search(opts_for(root), proc_pool(), c).start()
            s.cancel()
            while s.results.get() is not None:
                pass
            assert s.done.is_set() and s.stats.cancelled
            res, st = search_blocking(opts_for(root), executor=proc_pool(), cache=c)
            assert len(res) == 200 and st.files_cached == 200 == st.files_matched


# --------------------------------------------------------------------------- #
# cancel_preload, status() without the lock, _publish_many, max_files, hit cap
# --------------------------------------------------------------------------- #

def test_cancel_preload_settles_state():
    with tmp() as d:
        root = os.path.join(d, "p")
        write_files(root, {f"d{i % 20}/f{i}.txt": "hello\n" * 50 for i in range(3000)})
        with filecache(os.path.join(d, "c")) as c:
            c.open_folder(root, preload_opts(root))
            c.cancel_preload()
            deadline = time.time() + 30
            while c.status().state == "loading" and time.time() < deadline:
                time.sleep(0.01)
            st = c.status()
            assert st.state in ("ready", "idle"), st.state
            assert (st.state == "idle") == (st.files == 0)
            c.wait_idle(30)
            # a preload that is queued behind a busy worker and cancelled never starts, and still settles
            c.open_folder(root, preload_opts(root))
            c.cancel_preload()
            c.cancel_preload()                                  # idempotent
            c.wait_idle(30)
            assert c.status().state in ("ready", "idle")
            # and a later open_folder works normally
            assert load(c, root).files == 3000


def test_cancel_superseded_preload_keeps_new_one_loading():
    with tmp() as d:
        root = os.path.join(d, "p")
        write_files(root, {"a.txt": "hello\n"})
        with filecache(os.path.join(d, "c")) as c:
            old = c._cancel
            c.open_folder(root, preload_opts(root))
            c._settle(old)                                      # a superseded job ending must not touch the state
            assert c._state in ("loading", "ready")
            c.wait_idle(30)


def test_status_does_not_wait_for_the_lock():
    with tmp() as d:
        root = os.path.join(d, "p")
        write_files(root, {"a.txt": "hello\n"})
        with filecache(os.path.join(d, "c")) as c:
            load(c, root)
            got = []
            with c._lock:                                       # a long classification holds the lock
                t = threading.Thread(target=lambda: got.append(c.status()))
                t.start()
                t.join(5)
                assert not t.is_alive(), "status() blocked on _lock"
            assert got and got[0].files == 1 and got[0].state == "ready"


def test_publish_many_matches_publish():
    with tmp() as d:
        root = os.path.join(d, "p")
        names = {f"d{i % 3}/f{i}.txt": f"hello {i}\n" * 5 for i in range(30)}
        write_files(root, names)
        items = []
        for p, size, mtime in walk_list(preload_opts(root)):
            items.append((p, size, mtime, open(p, "rb").read()))
        results = []
        for many in (False, True):
            with filecache(os.path.join(d, "c" + str(many)), persist=False) as c:
                store = c._get_store()
                entries = []
                for p, size, mtime, data in items:
                    loc = store.put(data)
                    entries.append((os.path.normcase(p), p, size, mtime, loc))
                if many:
                    c._publish_many(store, entries)
                    c._publish_many(store, [])
                else:
                    for e in entries:
                        c._publish(store, *e)
                for p, size, mtime, data in items:
                    loc = c.lookup(p, size, mtime)
                    assert loc is not None
                dirs, by_dir = c.snapshot_dirs(root)
                total = sum(len(m) for m in by_dir.values())
                assert total == len(items)
                assert c.status().files == len(items)
                v0 = c._version
                # republishing the same keys discards the old regions and keeps both indexes in sync
                store2_entries = [(k, p, sz, mt, store.put(open(p, "rb").read())) for k, p, sz, mt, _l in entries]
                if many:
                    c._publish_many(store, store2_entries)
                else:
                    for e in store2_entries:
                        c._publish(store, *e)
                assert c._version > v0
                results.append((sorted(by_dir), total, store.garbage, sorted(c._dirs)))
                assert store.garbage == sum(e[4][2] for e in entries)
                assert sum(len(m) for m in c.snapshot_dirs(root)[1].values()) == len(items)
                # a retired store publishes nothing
                other = cache.MemoryStore(1 << 20)
                try:
                    c._publish_many(other, [("zz", "zz", 1, 1, (store.names()[0], 0, 1))])
                    assert "zz" not in c._index
                finally:
                    other.release()
        assert results[0] == results[1]                 # same directories, counts, garbage and walk dirs


def test_open_folder_max_files_skips_loading():
    with tmp() as d:
        root = os.path.join(d, "p")
        write_files(root, {f"d{i % 4}/f{i}.txt": "hello\n" for i in range(40)})
        with filecache(os.path.join(d, "c")) as c:
            c.open_folder(root, preload_opts(root), max_files=10)
            assert c.wait_idle(30)
            st = c.status()
            assert st.state == "ready" and st.skipped_too_many and st.files == 0 and st.error is None
            c.open_folder(root, preload_opts(root), max_files=40)       # exactly at the limit is fine
            assert c.wait_idle(30)
            st = c.status()
            assert st.files == 40 and not st.skipped_too_many
            c.open_folder(root, preload_opts(root))
            assert c.wait_idle(30) and not c.status().skipped_too_many


def test_open_folder_max_files_stops_the_walk_early():
    with tmp() as d:
        root = os.path.join(d, "p")
        write_files(root, {f"d{i % 50}/f{i}.txt": "x\n" for i in range(3000)})
        seen = []
        real = engine.walk_files

        def counting(opts, cancel=None, on_dir=None):
            for item in real(opts, cancel, on_dir):
                seen.append(item)
                yield item
        engine.walk_files = counting
        try:
            with filecache(os.path.join(d, "c")) as c:
                c.open_folder(root, preload_opts(root), max_files=100)
                assert c.wait_idle(30)
        finally:
            engine.walk_files = real
        assert len(seen) == 101, len(seen)


def test_hit_cap_keeps_counts_exact_and_lists_every_file():
    with tmp() as d:
        root = os.path.join(d, "p")
        per_file = 300
        n_files = 120
        write_files(root, {f"d{i % 6}/f{i}.txt": "hello\n" * per_file for i in range(n_files)})
        for dir_pipeline in (False, True):
            for total in (10 ** 9, 2000, 50, 0):
                o = opts_for(root, max_total_hits=total, max_hits_per_file=200)

                class S(engine.Search):
                    pass
                S.dir_pipeline = dir_pipeline
                s = S(o, proc_pool()).start()
                res = []
                while (r := s.results.get()) is not None:
                    res.append(r)
                assert len(res) == n_files and s.stats.files_matched == n_files, (dir_pipeline, total)
                assert s.stats.matches == n_files * per_file, (dir_pipeline, total, s.stats.matches)
                assert all(r.match_count == per_file and 1 <= len(r.hits) <= 200 for r in res)
                kept = sum(len(r.hits) for r in res)
                if total == 10 ** 9:
                    assert kept == n_files * 200                  # budget never runs out: the full per-file cap
                else:
                    assert kept < n_files * 200
                    # roughly the budget plus one line for each file past it
                    assert kept <= total * 2 + n_files, (dir_pipeline, total, kept)
                if total == 0:
                    assert all(len(r.hits) == 1 for r in res)


# --------------------------------------------------------------------------- #
# Leak check (keep last)
# --------------------------------------------------------------------------- #

def test_zz_no_shared_memory_segments_leaked():
    assert not cache._own, f"segments still owned by this process: {list(cache._own)}"
    now = _shm_names()
    if now is None or _SHM_BEFORE is None:
        return                                              # no /dev/shm on this platform
    # Only segments created by this process count: names are sift_<pid>_...,
    # and other Sift processes (an open app, a parallel test run) may own some.
    mine = f"sift_{os.getpid()}_"
    leaked = {n for n in now - _SHM_BEFORE if n.startswith(mine)}
    assert not leaked, f"leaked shared memory segments: {sorted(leaked)}"


# --------------------------------------------------------------------------- #

def _run_all():
    tests = [(n, f) for n, f in list(globals().items()) if n.startswith("test_") and callable(f)]
    failed = []
    t0 = time.time()
    for name, fn in tests:
        t = time.time()
        print(f"..    {name}", flush=True)      # shows which test is running if one hangs
        try:
            fn()
            print(f"ok    {name}  ({time.time() - t:.2f}s)", flush=True)
        except Exception:
            failed.append(name)
            print(f"FAIL  {name}", flush=True)
            traceback.print_exc()
    print("..    shutting down worker pools", flush=True)
    _shutdown_pools()
    print(f"\n{len(tests) - len(failed)}/{len(tests)} tests passed in {time.time() - t0:.1f}s")
    if failed:
        print("failed: " + ", ".join(failed))
    return 1 if failed else 0


if __name__ == "__main__":
    multiprocessing.freeze_support()
    sys.exit(_run_all())
