"""
In-memory file cache for Sift, with a compressed on-disk copy.

Almost all of a search's time is spent *reading files*; once the bytes are in
RAM a scan of a big source tree takes tens of milliseconds. So when a folder is
opened we read every searchable file into memory in the background and keep it
there. Design, and why:

  * Shared memory, not a Python dict. The scanning happens in worker
    *processes* (see engine.py); bytes held in this process would have to be
    pickled to them. Instead the contents live in `multiprocessing.shared_memory`
    segments that every worker maps directly and slices without copying the
    whole thing. A cache hit sent to a worker is just (path, segment, offset,
    length). Segments are big (64 MB) and filled by a bump allocator, so a
    100k-file tree needs a handful of segments, not 100k.
  * Entries are validated with size + mtime_ns from the directory walk, which
    costs nothing extra (scandir already has them). Entries are never
    overwritten in place; a changed file gets a fresh region and the old one is
    counted as garbage, so a worker that is mid-read never sees torn data.
  * The cache is persisted per root in one "pack" file: files sorted by
    extension and concatenated into solid ~64 KB blocks, each deflated with a
    preset dictionary trained on the project itself (zlib's `zdict`; zlib is in
    the standard library and decompresses at GB/s, which matters because
    loading must be faster than re-reading thousands of small files). Source
    code compresses ~5x, so the pack is small and loading it is mostly a
    memcpy. The format is lossless: bytes come back exactly as they went in.
  * Saves are incremental. Old compressed blocks are copied verbatim when
    every file inside them is unchanged, so after a few edits only the touched
    blocks are recompressed.
  * Windows: a shared-memory segment lives while any handle is open and
    `unlink` does nothing, so we never rely on it. The owner keeps its handles
    until `release()`; workers drop theirs when the engine tells them which
    segments are still live. Retired segments are only released once no
    search is running, so a search never loses a segment under its feet.

  * A second index groups the entries by directory, and the cache remembers
    every directory the preload walked (even those with nothing cached). A
    search hands whole directories to its workers; they validate the files they
    list against `snapshot_dirs()` instead of the main process doing a
    `lookup()` per file.

One background thread owns all mutation (preload, adding files, saving), which
keeps the locking trivial: `lookup()` only takes the index lock.
"""

from __future__ import annotations

import hashlib
import json
import os
import re
import secrets
import struct
import sys
import threading
import time
import zlib
from collections import Counter, deque
from concurrent.futures import ThreadPoolExecutor
from dataclasses import dataclass, field
from multiprocessing import shared_memory

MB = 1024 * 1024
DEFAULT_MEMORY_LIMIT = 2048 * MB
DEFAULT_DISK_LIMIT = 1024 * MB
DEFAULT_LEVEL = 6
SEGMENT_SIZE = 64 * MB
BLOCK_SIZE = 64 * 1024              # raw bytes per compressed block (solid unit)
DICT_SIZE = 32 * 1024               # deflate's window is 32 KB, so a dictionary can't be bigger
PACK_EXT = ".siftcache"

PACK_MAGIC = b"SIFTPACK"
PACK_VERSION = 1
_FOOTER = struct.Struct("<QQQQ8s")  # dict_off, dict_len, index_off, index_len, magic
_HEADER_LEN = len(PACK_MAGIC) + 4

TRAIN_CAP = 4 * MB                  # training input is capped so training stays ~1 s
TRAIN_FILE_CAP = 32 * 1024
SAVE_DELAY = 2.0                    # debounce between a change and writing the pack
_WINDOWS = os.name == "nt"


# --------------------------------------------------------------------------- #
# Locations
# --------------------------------------------------------------------------- #

_CASE_SENSITIVE_FS = os.path.normcase("A") == "A"   # False on Windows


def _threads(io: bool = False) -> int:
    """Threads for compressing / decompressing / reading: all usable cores.
    zlib and file reads release the GIL, so these really run in parallel.
    Disk reads use few threads (2..4): this runs inside the GUI process, and every
    extra thread that wakes up after a read competes with the UI thread for the GIL."""
    from engine import usable_cpus
    n = usable_cpus()
    return min(4, max(2, n)) if io else max(2, n)


def default_cache_dir() -> str:
    """Static per-user location of the pack files (the user may override it)."""
    if _WINDOWS:
        base = os.environ.get("LOCALAPPDATA") or os.path.join(os.path.expanduser("~"), "AppData", "Local")
        return os.path.join(base, "Sift", "Cache")
    if sys.platform == "darwin":
        return os.path.join(os.path.expanduser("~"), "Library", "Caches", "Sift")
    base = os.environ.get("XDG_CACHE_HOME") or os.path.join(os.path.expanduser("~"), ".cache")
    return os.path.join(base, "sift")


def _root_key(root: str) -> str:
    return os.path.normcase(os.path.abspath(root))


def pack_path(cache_dir: str, root: str) -> str:
    """One pack per root; the name is a hash so it is filesystem-safe everywhere."""
    h = hashlib.sha1(_root_key(root).encode("utf-8", "surrogatepass")).hexdigest()[:20]
    return os.path.join(cache_dir, h + PACK_EXT)


# --------------------------------------------------------------------------- #
# Shared memory
# --------------------------------------------------------------------------- #

# Segments created by this process. Attaching to one of these (the thread-pool
# fallback of the engine runs "workers" in-process) must reuse the owner's
# object instead of opening a second handle.
_own: dict[str, shared_memory.SharedMemory] = {}


def attach_segment(name: str) -> shared_memory.SharedMemory:
    """Map an existing segment (called in worker processes)."""
    shm = _own.get(name)
    if shm is not None:
        return shm
    if sys.version_info >= (3, 13):
        # track=False: the owner is responsible for the segment, a worker that
        # exits must not make the resource tracker unlink it.
        return shared_memory.SharedMemory(name=name, track=False)
    # Python < 3.13 registers every attach with the resource tracker. Do NOT unregister: workers
    # started by multiprocessing share the owner's tracker, so unregistering here would remove the
    # owner's own registration and make its later unlink() fail with a KeyError. A duplicate
    # register is a no-op in the shared tracker.
    return shared_memory.SharedMemory(name=name)


def detach_segment(shm) -> None:
    """Drop a worker's mapping (never the owner's)."""
    if _own.get(getattr(shm, "name", None)) is shm:
        return
    try:
        shm.close()
    except Exception:
        pass


class MemoryStore:
    """Append-only bump allocator over shared-memory segments."""

    def __init__(self, limit: int):
        self.limit = limit
        self.segments: dict[str, shared_memory.SharedMemory] = {}
        self._caps: dict[str, int] = {}
        self._cur: str | None = None        # segment currently being filled
        self._cur_used = 0
        self.allocated = 0                  # sum of segment sizes (counts against the limit)
        self.used = 0                       # bytes of live entries
        self.garbage = 0                    # bytes of replaced / removed entries
        self.full = False
        self._closed = False
        self._lock = threading.Lock()

    def put(self, data) -> tuple[str, int, int] | None:
        """Copy `data` in. Returns (segment, offset, length), or None if the memory limit would be exceeded."""
        loc = self.reserve(len(data))
        if loc is not None and not self.write(loc, data):
            return None
        return loc

    def write(self, loc: tuple[str, int, int], data) -> bool:
        """Fill space handed out by reserve(). False if the store was released meanwhile."""
        name, off, n = loc
        assert len(data) == n
        with self._lock:
            if self._closed:
                return False
            self.segments[name].buf[off:off + n] = data
            return True

    def reserve(self, n: int) -> tuple[str, int, int] | None:
        """Allocate n bytes without filling them, or None if the memory limit would be exceeded.

        Preloading reserves space for every file in walk order first and fills
        it in parallel afterwards, so files a search visits one after another
        sit next to each other in memory (the search prefilters such runs in
        one pass)."""
        if n == 0:
            return None
        with self._lock:
            if self._closed:
                return None
            if self._cur is None or self._cur_used + n > self._caps[self._cur]:
                remaining = self.limit - self.allocated
                if n > remaining:
                    self.full = True
                    return None
                # A file bigger than a segment gets a segment of exactly its size.
                size = n if n > SEGMENT_SIZE else min(SEGMENT_SIZE, remaining)
                try:
                    shm = shared_memory.SharedMemory(
                        create=True, size=size, name=f"sift_{os.getpid()}_{secrets.token_hex(4)}")
                except OSError:
                    self.full = True
                    return None
                _own[shm.name] = shm
                self.segments[shm.name] = shm
                self._caps[shm.name] = size
                self.allocated += size
                self._cur, self._cur_used = shm.name, 0
            name, off = self._cur, self._cur_used
            self._cur_used += n
            self.used += n
            return name, off, n

    def discard(self, n: int) -> None:
        """An entry of n bytes is no longer referenced."""
        with self._lock:
            self.used -= n
            self.garbage += n

    def names(self) -> tuple[str, ...]:
        return tuple(self.segments)

    def view(self, name: str, off: int, n: int) -> memoryview:
        return self.segments[name].buf[off:off + n]

    def release(self) -> None:
        """Close every segment and unlink it (a no-op on Windows, where closing the last handle frees it)."""
        with self._lock:
            self._closed = True
            for name, shm in list(self.segments.items()):
                _own.pop(name, None)
                try:
                    shm.close()
                except Exception:
                    pass
                try:
                    shm.unlink()
                except Exception:
                    pass
            self.segments.clear()
            self._caps.clear()
            self._cur = None


# --------------------------------------------------------------------------- #
# Dictionary training
# --------------------------------------------------------------------------- #

_TOKEN_RE = re.compile(rb"[A-Za-z_][A-Za-z0-9_]{3,}(?:[ .(][A-Za-z_]\w*)?")


def train_dictionary(samples: list[bytes], size: int = DICT_SIZE) -> bytes:
    """Build a deflate preset dictionary from sample file contents.

    Candidates are whole (stripped) lines and identifier-ish tokens. Each is
    scored by document frequency x length saved (a string in many files pays
    off many times); candidates seen in a single file are dropped. The best are
    taken greedily until `size` is filled, skipping ones already contained in
    what was taken. Deflate finds nearer matches more cheaply, so the best
    strings go LAST in the dictionary. Deterministic: ties break on the bytes.
    """
    if not samples:
        return b""
    samples = [s[:TRAIN_FILE_CAP] for s in samples]
    total = sum(len(s) for s in samples)
    if total > TRAIN_CAP:
        step = total / TRAIN_CAP
        samples = [samples[int(i * step)] for i in range(int(len(samples) / step))] or samples[:1]

    df: Counter = Counter()
    for s in samples:
        seen: set[bytes] = set()
        for line in s.split(b"\n"):
            line = line.strip()
            if 4 <= len(line) <= 120:
                seen.add(line + b"\n")
        seen.update(m.group() for m in _TOKEN_RE.finditer(s))
        df.update(seen)

    ranked = sorted(((c, n) for c, n in df.items() if n >= 2),
                    key=lambda cn: (-cn[1] * (len(cn[0]) - 3), cn[0]))
    taken: list[bytes] = []
    joined = bytearray()
    for cand, _n in ranked[:200_000]:
        if len(joined) + len(cand) > size:
            if size - len(joined) < 4:
                break
            continue
        if cand in joined:
            continue
        taken.append(cand)
        joined += cand
    taken.reverse()
    return b"".join(taken)


def _compress(data: bytes, level: int, zdict: bytes) -> bytes:
    if zdict:
        c = zlib.compressobj(level, zlib.DEFLATED, 15, 9, zlib.Z_DEFAULT_STRATEGY, zdict)
    else:
        c = zlib.compressobj(level, zlib.DEFLATED, 15, 9)
    return c.compress(data) + c.flush()


def choose_dictionary(samples: list[bytes], level: int = DEFAULT_LEVEL) -> bytes:
    """Train a dictionary and keep it only if it shrinks sample blocks by >= 1%."""
    d = train_dictionary(samples)
    if not d:
        return b""
    # Group the samples into block-sized test chunks like the real writer does.
    blocks, cur, cur_n = [], [], 0
    for s in samples:
        cur.append(s)
        cur_n += len(s)
        if cur_n >= BLOCK_SIZE:
            blocks.append(b"".join(cur))
            cur, cur_n = [], 0
    if cur and (not blocks or cur_n >= BLOCK_SIZE // 4):
        blocks.append(b"".join(cur))
    if len(blocks) > 24:
        blocks = [blocks[i * len(blocks) // 24] for i in range(24)]
    plain = sum(len(_compress(b, level, b"")) for b in blocks)
    with_dict = sum(len(_compress(b, level, d)) for b in blocks)
    return d if plain and with_dict <= plain * 0.99 else b""


# --------------------------------------------------------------------------- #
# Pack file
# --------------------------------------------------------------------------- #

class CorruptPack(Exception):
    """The pack is unreadable, truncated or inconsistent; it should be discarded."""


@dataclass(slots=True)
class Pack:
    root: str
    level: int
    zdict: bytes
    blocks: list[tuple[int, int, int]]                  # (file offset, compressed len, raw len)
    files: dict[str, tuple[int, int, int, int]]         # rel -> (size, mtime_ns, block, offset in block)
    raw: bytes                                          # the whole pack file
    size: int = 0

    def compressed(self, i: int) -> memoryview:
        off, clen, _ = self.blocks[i]
        return memoryview(self.raw)[off:off + clen]

    def block(self, i: int) -> bytes:
        """Decompress block i, verifying it is complete and the right length."""
        _, _, rawlen = self.blocks[i]
        try:
            d = zlib.decompressobj(15, self.zdict) if self.zdict else zlib.decompressobj(15)
            out = d.decompress(self.compressed(i))
        except zlib.error as e:
            raise CorruptPack(f"block {i}: {e}") from None
        if not d.eof or d.unused_data or len(out) != rawlen:
            raise CorruptPack(f"block {i}: bad length or truncated")
        return out


def read_pack(path: str) -> Pack:
    """Load and validate a pack. Raises CorruptPack (or OSError if it can't be read)."""
    with open(path, "rb") as fh:
        raw = fh.read()
    try:
        total = len(raw)
        if total < _HEADER_LEN + _FOOTER.size or raw[:8] != PACK_MAGIC:
            raise CorruptPack("bad header")
        if struct.unpack_from("<I", raw, 8)[0] != PACK_VERSION:
            raise CorruptPack("unsupported version")
        dict_off, dict_len, idx_off, idx_len, magic = _FOOTER.unpack_from(raw, total - _FOOTER.size)
        end = total - _FOOTER.size
        if magic != PACK_MAGIC:
            raise CorruptPack("bad footer")
        if not (_HEADER_LEN <= dict_off and dict_off + dict_len <= idx_off and idx_off + idx_len <= end):
            raise CorruptPack("bad offsets")
        zdict = bytes(raw[dict_off:dict_off + dict_len])
        index = json.loads(zlib.decompress(raw[idx_off:idx_off + idx_len]))
        if index["version"] != PACK_VERSION:
            raise CorruptPack("unsupported index version")
        blocks = [(int(o), int(c), int(r)) for o, c, r in index["blocks"]]
        for o, c, _r in blocks:
            if o < _HEADER_LEN or c < 0 or o + c > dict_off:
                raise CorruptPack("block out of range")
        files: dict[str, tuple[int, int, int, int]] = {}
        for rel, size, mtime, b, off in index["files"]:
            if not (0 <= b < len(blocks)) or off < 0 or size < 0 or off + size > blocks[b][2]:
                raise CorruptPack("file out of range")
            files[str(rel)] = (int(size), int(mtime), int(b), int(off))
        return Pack(str(index["root"]), int(index["level"]), zdict, blocks, files, raw, total)
    except CorruptPack:
        raise
    except (zlib.error, ValueError, KeyError, TypeError, struct.error, UnicodeDecodeError) as e:
        raise CorruptPack(str(e)) from None


def _ext(rel: str) -> str:
    return os.path.splitext(rel)[1].lower()


def write_pack(path: str, root: str, entries: list, read, level: int = DEFAULT_LEVEL,
               old: Pack | None = None, workers: int | None = None,
               max_bytes: int | None = None) -> int | None:
    """Write the pack atomically (tmp file + os.replace). Returns its size, or
    None if it would exceed `max_bytes` (nothing is written then).

    entries: list of (rel, size, mtime_ns, ref); read(ref) returns that file's
    bytes (any buffer). `old` enables reuse of compressed blocks whose files are
    all unchanged; if less than half the data can be reused the dictionary is
    retrained and everything is rebuilt.
    """
    workers = workers or _threads()
    cur = {rel: (size, mtime, ref) for rel, size, mtime, ref in entries}
    zdict = b""
    reused: list[int] = []                      # old block indices copied verbatim
    if old is not None:
        groups: dict[int, list] = {}
        for rel, (size, mtime, b, off) in old.files.items():
            groups.setdefault(b, []).append((rel, size, mtime, off))
        reused_raw = 0
        for b, lst in sorted(groups.items()):
            if all(r in cur and cur[r][0] == s and cur[r][1] == m for r, s, m, _o in lst):
                reused.append(b)
                reused_raw += old.blocks[b][2]
        total_raw = sum(size for size, _m, _r in cur.values())
        if total_raw and reused_raw * 2 >= total_raw:
            zdict = old.zdict
        else:
            reused = []

    out_files: list[list] = []
    block_table: list[list[int]] = []
    in_reused = set()
    for new_i, b in enumerate(reused):
        for rel, (size, mtime, ob, off) in old.files.items():
            if ob == b:
                out_files.append([rel, size, mtime, new_i, off])
                in_reused.add(rel)

    rest = sorted((rel for rel in cur if rel not in in_reused), key=lambda r: (_ext(r), r))
    if not reused and rest:
        # Retrain: sample the first 32 KB of evenly spaced files.
        step = max(1, len(rest) // 160)
        samples = []
        for rel in rest[::step][:160]:
            v = read(cur[rel][2])
            try:
                samples.append(bytes(v[:TRAIN_FILE_CAP]))
            finally:
                if isinstance(v, memoryview):
                    v.release()
        zdict = choose_dictionary(samples, level)

    # Group the remaining files into solid blocks of >= BLOCK_SIZE raw bytes.
    chunks: list[list[tuple[str, int]]] = []
    group, group_n = [], 0
    for rel in rest:
        size = cur[rel][0]
        group.append((rel, size))
        group_n += size
        if group_n >= BLOCK_SIZE:
            chunks.append(group)
            group, group_n = [], 0
    if group:
        chunks.append(group)

    def compress_chunk(chunk):
        parts = [read(cur[rel][2]) for rel, _s in chunk]
        try:
            raw = b"".join(parts)
        finally:
            for p in parts:
                if isinstance(p, memoryview):
                    p.release()
        return _compress(raw, level, zdict), len(raw)

    tmp = f"{path}.{os.getpid()}.{secrets.token_hex(3)}.tmp"
    os.makedirs(os.path.dirname(path), exist_ok=True)
    try:
        with open(tmp, "wb") as fh:
            fh.write(PACK_MAGIC + struct.pack("<I", PACK_VERSION))
            pos = _HEADER_LEN
            for b in reused:
                data = old.compressed(b)
                fh.write(data)
                block_table.append([pos, len(data), old.blocks[b][2]])
                pos += len(data)

            def emit(res, chunk):
                nonlocal pos
                data, rawlen = res
                bi = len(block_table)
                fh.write(data)
                block_table.append([pos, len(data), rawlen])
                pos += len(data)
                off = 0
                for rel, size in chunk:
                    out_files.append([rel, size, cur[rel][1], bi, off])
                    off += size

            with ThreadPoolExecutor(workers) as ex:
                pending: deque = deque()
                for chunk in chunks:
                    pending.append((ex.submit(compress_chunk, chunk), chunk))
                    if len(pending) >= workers * 2:
                        fut, ch = pending.popleft()
                        emit(fut.result(), ch)
                while pending:
                    fut, ch = pending.popleft()
                    emit(fut.result(), ch)

            dict_off = pos
            fh.write(zdict)
            index = json.dumps({"version": PACK_VERSION, "root": root, "level": level,
                                "blocks": block_table, "files": out_files},
                               separators=(",", ":")).encode("ascii")
            index_c = zlib.compress(index, 6)
            idx_off = dict_off + len(zdict)
            fh.write(index_c)
            fh.write(_FOOTER.pack(dict_off, len(zdict), idx_off, len(index_c), PACK_MAGIC))
            size_total = fh.tell()
        if max_bytes is not None and size_total > max_bytes:
            os.remove(tmp)
            return None
        for attempt in range(5):                  # Windows: antivirus may hold the file briefly
            try:
                os.replace(tmp, path)
                break
            except PermissionError:
                if attempt == 4:
                    raise
                time.sleep(0.1 * (attempt + 1))
        return size_total
    except BaseException:
        try:
            os.remove(tmp)
        except OSError:
            pass
        raise


def _pack_files(cache_dir: str):
    try:
        with os.scandir(cache_dir) as it:
            for e in it:
                if e.is_file() and e.name.endswith(PACK_EXT):
                    st = e.stat()
                    yield e.path, st.st_size, st.st_mtime
    except OSError:
        return


def enforce_disk_limit(cache_dir: str, limit: int, keep: str | None = None) -> list[str]:
    """Delete least-recently-used packs until the total fits `limit` (never `keep`).
    Leftover *.tmp files older than an hour are removed too. Returns removed paths."""
    removed: list[str] = []
    now = time.time()
    try:
        with os.scandir(cache_dir) as it:
            for e in it:
                if e.name.endswith(".tmp") and e.is_file() and now - e.stat().st_mtime > 3600:
                    try:
                        os.remove(e.path)
                        removed.append(e.path)
                    except OSError:
                        pass
    except OSError:
        return removed
    keep_n = os.path.normcase(os.path.abspath(keep)) if keep else None
    packs = sorted(_pack_files(cache_dir), key=lambda p: p[2])      # oldest first
    total = sum(p[1] for p in packs)
    for p, size, _mt in packs:
        if total <= limit:
            break
        if keep_n and os.path.normcase(os.path.abspath(p)) == keep_n:
            continue
        try:
            os.remove(p)
        except OSError:
            continue
        total -= size
        removed.append(p)
    return removed


# --------------------------------------------------------------------------- #
# FileCache
# --------------------------------------------------------------------------- #

@dataclass(slots=True)
class CacheStatus:
    root: str | None
    state: str                      # "idle" | "loading" | "ready" | "disabled"
    files: int
    bytes: int
    from_pack: int
    from_disk: int
    memory_limit: int
    full: bool                      # memory limit reached; some files are searched from disk
    pack_bytes: int
    error: str | None
    skipped_too_many: bool = False  # open_folder(max_files=...) found more files than allowed; nothing was loaded


class FileCache:
    """Holds file contents in shared memory for fast searches. See the module docstring."""

    def __init__(self, memory_limit: int = DEFAULT_MEMORY_LIMIT, cache_dir: str | None = None,
                 disk_limit: int = DEFAULT_DISK_LIMIT, persist: bool = True,
                 level: int = DEFAULT_LEVEL, enabled: bool = True):
        self.memory_limit = memory_limit
        self.cache_dir = cache_dir
        self.disk_limit = disk_limit
        self.persist = persist
        self.level = level
        self.enabled = enabled

        self._lock = threading.Lock()           # guards _index, _store, _retired, _active
        self._index: dict[str, tuple] = {}      # key -> (size, mtime_ns, segment, off, n, path)
        self._by_dir: dict[str, dict[str, tuple]] = {}   # normcased dir -> {normcased name: (size, mtime_ns, segment, off, n)}
        self._dirs: dict[str, str] = {}         # normcased dir -> dir as walked (every dir the preload saw, in walk order)
        self._version = 0                       # bumped on every change of the three above
        self._snap: tuple | None = None         # (version, dirs, by_dir) copy handed to searches
        self._store: MemoryStore | None = None
        self._retired: list[MemoryStore] = []
        self._active = 0                        # searches (and saves) using segments

        self._cv = threading.Condition()        # guards the job state below
        self._jobs: deque = deque()
        self._thread: threading.Thread | None = None
        self._busy = False
        self._dirty = False
        self._save_due = 0.0
        self._flush = False                     # a waiter wants saves without the debounce
        self._cancel = threading.Event()        # cancels the running preload

        self._root: str | None = None
        self._root_key: str | None = None
        self._prefix: str | None = None         # normcased "root + sep", to derive relative names
        self._opts = None
        self._state = "idle"
        self._from_pack = 0
        self._from_disk = 0
        self._pack_bytes = 0
        self._error: str | None = None
        self._max_files: int | None = None
        self._skipped = False

    # -- settings ---------------------------------------------------------- #

    def configure(self, **kw) -> None:
        """Apply new settings. Shrinking the memory limit or disabling drops the
        memory cache (re-filled from the open folder when still enabled)."""
        allowed = {"memory_limit", "cache_dir", "disk_limit", "persist", "level", "enabled"}
        bad = set(kw) - allowed
        if bad:
            raise TypeError(f"unknown settings: {', '.join(sorted(bad))}")
        was_enabled, old_limit = self.enabled, self.memory_limit
        for k, v in kw.items():
            setattr(self, k, v)
        drop = (not self.enabled) or self.memory_limit < old_limit
        reload = self.enabled and self._opts is not None and (drop or not was_enabled)
        if drop:
            self._cancel.set()
            with self._cv:
                self._jobs.clear()
            self._reset_memory()
        if reload:
            self.open_folder(self._root, self._opts, self._max_files)

    @property
    def _dir(self) -> str:
        return self.cache_dir or default_cache_dir()

    def _can_persist(self) -> bool:
        return bool(self.persist and self.enabled and self._root and self.disk_limit > 0)

    # -- public: lookup / search integration ------------------------------- #

    def lookup(self, path: str, size: int, mtime_ns: int):
        """(path, segment, offset, length) if the file is cached and unchanged, else None."""
        # Runs once per file on every search, so no lock: dict.get is atomic,
        # entries are immutable tuples and the index is only ever replaced or
        # updated key by key. normcase is a no-op outside Windows; skip the call.
        e = self._index.get(path if _CASE_SENSITIVE_FS else os.path.normcase(path))
        if e is not None and e[0] == size and e[1] == mtime_ns:
            return path, e[2], e[3], e[4]
        return None

    def snapshot_dirs(self, root: str) -> tuple[list[str], dict]:
        """What a directory-level search needs, as an immutable copy.

        Returns ``(dirs, by_dir)``. `by_dir` maps a normcased directory path to
        ``{normcased name: (size, mtime_ns, segment, offset, length)}``: the
        files cached there. `dirs` lists every directory the cache's root
        contains, in walk order, to start a search from; it is empty when the
        cache's root does not cover `root` (a search of some other tree must
        discover its directories itself). The copy is rebuilt only after the
        cache changed, so calling this once per search is cheap.
        """
        with self._lock:
            snap = self._snap
            if snap is None or snap[0] != self._version:
                snap = self._snap = (self._version, list(self._dirs.values()),
                                     {d: dict(m) for d, m in self._by_dir.items()})
            rk = self._root_key
        _v, dirs, by_dir = snap
        if rk is None:
            return [], by_dir
        want = _root_key(root)
        sep = os.sep
        if want != rk and not want.startswith(rk if rk.endswith(sep) else rk + sep):
            return [], by_dir
        return dirs, by_dir

    def live_segments(self) -> tuple[str, ...]:
        with self._lock:
            return self._store.names() if self._store is not None else ()

    def begin_search(self) -> None:
        with self._lock:
            self._active += 1

    def end_search(self) -> None:
        with self._lock:
            self._active = max(0, self._active - 1)
            dead = self._take_retired()
        for s in dead:
            s.release()

    def _take_retired(self) -> list[MemoryStore]:
        """Retired stores that may be released now (call with _lock held)."""
        if self._active == 0 and self._retired:
            dead, self._retired = self._retired, []
            return dead
        return []

    def _reset_memory(self) -> None:
        """Drop all cached data. Segments linger until no search is using them."""
        with self._lock:
            if self._store is not None:
                self._retired.append(self._store)
            self._store = None
            self._index = {}
            self._by_dir = {}
            self._dirs = {}
            self._version += 1
            self._from_pack = self._from_disk = 0
            dead = self._take_retired()
        for s in dead:
            s.release()

    # -- public: loading ---------------------------------------------------- #

    def open_folder(self, root: str, opts, max_files: int | None = None) -> None:
        """Start loading `root` into memory in the background; returns immediately.

        With `max_files` the walk stops as soon as it has seen more files than that: nothing is loaded
        (what the cache already holds for the root stays), the state becomes "ready" and
        `status().skipped_too_many` is set."""
        if not self.enabled:
            self._state = "disabled"
            return
        self._cancel.set()                       # supersede any running preload
        cancel = self._cancel = threading.Event()
        self._max_files = max_files
        with self._cv:
            self._jobs = deque(j for j in self._jobs if j[0] not in ("preload", "add"))
            self._jobs.append(("preload", root, opts, cancel, max_files))
            self._state = "loading"
            self._ensure_worker()
            self._cv.notify_all()

    def cancel_preload(self) -> None:
        """Stop the running (or queued) preload. What was loaded stays; the state settles to "ready"
        (or "idle" if nothing is cached) instead of staying "loading"."""
        cancel = self._cancel
        cancel.set()
        with self._cv:
            before = len(self._jobs)
            self._jobs = deque(j for j in self._jobs if j[0] != "preload")
            dropped = len(self._jobs) != before
        if dropped:                              # never started, so nobody else will settle the state
            self._settle(cancel)

    def _settle(self, cancel: threading.Event) -> None:
        """A preload ended early: leave "loading" unless a newer open_folder() took over."""
        if cancel is self._cancel and self._state == "loading":
            self._state = "ready" if self._index else "idle"

    def add_files(self, files: list) -> None:
        """Cache files a search had to read from disk (background)."""
        if not self.enabled or not files:
            return
        with self._cv:
            self._jobs.append(("add", list(files)))
            self._ensure_worker()
            self._cv.notify_all()

    def wait_idle(self, timeout: float | None = None) -> bool:
        """Wait for preload, adds and the pending save to finish (tests / CLI)."""
        deadline = None if timeout is None else time.monotonic() + timeout
        with self._cv:
            self._flush = True
            try:
                while self._jobs or self._busy or (self._dirty and self._can_persist()):
                    self._ensure_worker()
                    self._cv.notify_all()
                    remaining = None if deadline is None else deadline - time.monotonic()
                    if remaining is not None and remaining <= 0:
                        return False
                    self._cv.wait(remaining)
                return True
            finally:
                self._flush = False

    def save(self, wait: bool = True) -> None:
        """Write the pack now (forced, even if nothing changed)."""
        with self._cv:
            if self._can_persist():
                self._dirty = True
                self._save_due = 0.0
                self._ensure_worker()
                self._cv.notify_all()
        if wait:
            self.wait_idle()

    def status(self) -> CacheStatus:
        # No lock: this is polled from the UI thread, which must never wait for a long
        # operation holding _lock. len(dict) and the int attributes are atomic reads.
        store = self._store
        files = len(self._index)
        used = store.used if store else 0
        full = bool(store and store.full)
        state = "disabled" if not self.enabled else self._state
        return CacheStatus(self._root, state, files, used, self._from_pack, self._from_disk,
                           self.memory_limit, full, self._pack_bytes, self._error, self._skipped)

    # -- public: disk -------------------------------------------------------- #

    def disk_usage(self) -> int:
        return sum(size for _p, size, _m in _pack_files(self._dir))

    def clear_disk(self) -> int:
        """Delete every pack in the cache folder; returns the bytes freed."""
        freed = 0
        for p, size, _m in list(_pack_files(self._dir)):
            try:
                os.remove(p)
                freed += size
            except OSError:
                pass
        self._pack_bytes = 0
        return freed

    def close(self) -> None:
        """Cancel work, save if there are unsaved changes, release all memory."""
        self._cancel.set()
        with self._cv:
            self._jobs.clear()
            self._jobs.append(("stop",))
            self._ensure_worker()
            self._cv.notify_all()
            t = self._thread
        if t is not None:
            t.join()
        with self._lock:
            stores = self._retired + ([self._store] if self._store is not None else [])
            self._store, self._retired, self._index = None, [], {}
            self._by_dir, self._dirs, self._snap = {}, {}, None
            self._version += 1
        for s in stores:
            s.release()
        self._state = "idle"
        self._root = self._root_key = self._prefix = self._opts = None

    # -- worker thread -------------------------------------------------------- #

    def _ensure_worker(self) -> None:
        """Start the background thread if needed (call with _cv held)."""
        if self._thread is None or not self._thread.is_alive():
            self._thread = threading.Thread(target=self._loop, daemon=True, name="sift-cache")
            self._thread.start()

    def _loop(self) -> None:
        while True:
            with self._cv:
                while True:
                    if self._jobs:
                        job = self._jobs.popleft()
                        break
                    if self._dirty and self._can_persist():
                        delay = self._save_due - time.monotonic()
                        if self._flush or delay <= 0:
                            job = ("save",)
                            break
                        self._cv.wait(delay)
                    else:
                        self._cv.notify_all()
                        self._cv.wait()
                self._busy = True
            stop = False
            try:
                kind = job[0]
                if kind == "preload":
                    self._do_preload(*job[1:])
                elif kind == "add":
                    self._do_add(job[1])
                elif kind == "save":
                    self._do_save()
                elif kind == "stop":
                    if self._dirty and self._can_persist():
                        self._do_save()
                    stop = True
            except Exception as e:                # never kill the thread; report via status()
                self._error = f"{type(e).__name__}: {e}"
                with self._cv:
                    self._dirty = False
                if job[0] == "preload":
                    self._state = "ready"
            finally:
                with self._cv:
                    self._busy = False
                    if stop:
                        self._thread = None
                    self._cv.notify_all()
            if stop:
                return

    def _mark_dirty(self) -> None:
        if self._can_persist():
            with self._cv:
                self._dirty = True
                self._save_due = time.monotonic() + SAVE_DELAY

    # -- index helpers -------------------------------------------------------- #

    def _get_store(self) -> MemoryStore:
        with self._lock:
            if self._store is None:
                self._store = MemoryStore(self.memory_limit)
            return self._store

    def _publish(self, store: MemoryStore, key: str, path: str, size: int, mtime: int, loc) -> None:
        """Make an entry visible. Its bytes are already in shared memory."""
        with self._lock:
            if self._store is not store:          # retired while we were loading
                return
            old = self._index.get(key)
            self._index[key] = (size, mtime, loc[0], loc[1], loc[2], path)
            nd, nn = os.path.split(key)
            self._by_dir.setdefault(nd, {})[nn] = (size, mtime, loc[0], loc[1], loc[2])
            if nd not in self._dirs:              # a file added later, in a folder the preload hadn't seen
                self._dirs[nd] = os.path.dirname(path)
            self._version += 1
        if old is not None:
            store.discard(old[4])

    def _publish_many(self, store: MemoryStore, entries: list) -> None:
        """_publish() for a whole chunk under one lock acquisition.
        entries: [(key, path, size, mtime, loc)]. Must stay in step with _publish()."""
        if not entries:
            return
        discards = []
        with self._lock:
            if self._store is not store:
                return
            index, by_dir, dirs = self._index, self._by_dir, self._dirs
            for key, path, size, mtime, loc in entries:
                old = index.get(key)
                index[key] = (size, mtime, loc[0], loc[1], loc[2], path)
                nd, nn = os.path.split(key)
                by_dir.setdefault(nd, {})[nn] = (size, mtime, loc[0], loc[1], loc[2])
                if nd not in dirs:
                    dirs[nd] = os.path.dirname(path)
                if old is not None:
                    discards.append(old[4])
            self._version += len(entries)
        for n in discards:
            store.discard(n)

    def _unindex(self, key: str):
        """Remove an entry from both indexes and return it (call with _lock held)."""
        e = self._index.pop(key, None)
        if e is not None:
            nd, nn = os.path.split(key)
            names = self._by_dir.get(nd)
            if names is not None:
                names.pop(nn, None)
                if not names:
                    del self._by_dir[nd]
            self._version += 1
        return e

    def _rel(self, path: str) -> str | None:
        """Name of `path` relative to the open root ('/'-separated), or None if outside it."""
        prefix = self._prefix
        if prefix and os.path.normcase(path).startswith(prefix):
            return path[len(prefix):].replace(os.sep, "/")
        return None

    # -- load from disk / pack -------------------------------------------------- #

    def _load_disk(self, items: list, cancel: threading.Event, slots: dict | None = None) -> int:
        """Read files from disk into memory (thread pool). Returns how many were cached.
        `slots` maps path -> space reserved for it; without it space is allocated as files arrive."""
        store = self._get_store()

        def task(chunk):
            done = []
            for path, size, mtime in chunk:
                if cancel.is_set():
                    break
                try:
                    with open(path, "rb") as fh:
                        data = fh.read()
                except OSError:
                    continue
                if len(data) != size:             # changed while we were looking: leave it uncached
                    continue
                if slots is None:
                    loc = store.put(data)
                else:
                    loc = slots.pop(path, None)
                    if loc is not None and not store.write(loc, data):
                        loc = None
                if loc is None:
                    continue
                done.append((os.path.normcase(path), path, size, mtime, loc))
            self._publish_many(store, done)
            time.sleep(0)                         # let the UI thread take the GIL between chunks
            return len(done)

        threads = _threads(io=True)
        chunks = [items[i:i + 256] for i in range(0, len(items), 256)]
        with ThreadPoolExecutor(threads) as ex:
            return sum(ex.map(task, chunks))

    def _load_pack(self, pack: Pack, groups: dict, cancel: threading.Event,
                   slots: dict) -> tuple[int, list]:
        """Fill memory from decompressed pack blocks. groups: block -> [(path, size, mtime, off)].
        Returns (cached, items that must be read from disk instead because a block was bad)."""
        store = self._get_store()
        failed: list = []
        corrupt = []

        def task(item):
            bi, files = item
            if cancel.is_set():
                return 0
            try:
                block = pack.block(bi)
            except CorruptPack as e:
                corrupt.append(e)
                failed.extend((p, s, m) for p, s, m, _o in files)
                return 0
            done = []
            for path, size, mtime, off in files:
                loc = slots.pop(path, None)
                if loc is None or not store.write(loc, memoryview(block)[off:off + size]):
                    continue
                done.append((os.path.normcase(path), path, size, mtime, loc))
            self._publish_many(store, done)
            time.sleep(0)
            return len(done)

        threads = _threads()
        with ThreadPoolExecutor(threads) as ex:
            cached = sum(ex.map(task, sorted(groups.items())))
        if corrupt:
            self._error = f"cache pack damaged, rebuilding: {corrupt[0]}"
        return cached, failed

    # -- jobs ------------------------------------------------------------------- #

    def _do_preload(self, root: str, opts, cancel: threading.Event, max_files: int | None = None) -> None:
        try:
            self._preload(root, opts, cancel, max_files)
        finally:
            self._settle(cancel)                  # every early return / cancellation leaves "loading"

    def _preload(self, root: str, opts, cancel: threading.Event, max_files: int | None) -> None:
        if not self.enabled or cancel.is_set():
            return
        from engine import walk_files
        key = _root_key(root)
        if self._root_key is not None and key != self._root_key:
            if self._dirty and self._can_persist():
                self._do_save()                   # the old root's pack, before it is replaced
            self._reset_memory()
            with self._cv:
                self._dirty = False
        sep = os.sep
        prefix = os.path.normcase(root)
        self._root, self._root_key, self._opts = root, key, opts
        self._prefix = prefix if prefix.endswith(sep) else prefix + sep
        self._state = "loading"
        self._error = None
        self._skipped = False

        walked_dirs: list[str] = []
        files: list = []
        for path_size_mtime in walk_files(opts, cancel, walked_dirs.append):
            files.append(path_size_mtime)
            if max_files is not None and len(files) > max_files:
                break                             # one past the limit is enough to know
            if not len(files) & 255:
                time.sleep(0)                     # the walk holds the GIL; let the UI thread in
        if cancel.is_set():
            return
        if max_files is not None and len(files) > max_files:
            self._skipped = True                  # too big to preload: searches read from disk
            self._state = "ready"
            return

        # Classify: valid in memory / stale / new; and what vanished. Only a snapshot is taken under
        # the lock; the loop over every file runs outside it (status() and publishers never wait for it).
        with self._lock:
            idx = dict(self._index)
            store = self._store
            store_garbage = store.garbage if store else 0
            used = store.used if store else 0
        seen = set()
        need = []
        stale_bytes = 0
        for path, size, mtime in files:
            k = os.path.normcase(path)
            seen.add(k)
            e = idx.get(k)
            if e is None:
                need.append((path, size, mtime))
            elif e[0] != size or e[1] != mtime:
                need.append((path, size, mtime))
                stale_bytes += e[4]
        gone = [k for k in idx if k not in seen]
        gone_bytes = sum(idx[k][4] for k in gone)
        garbage = store_garbage + stale_bytes + gone_bytes
        changed = bool(gone)
        if idx and garbage * 3 > used:            # too fragmented: start over, nothing is lost
            self._reset_memory()
            need = list(files)
        elif gone:
            for i in range(0, len(gone), 2048):   # in slices, so the lock is never held for long
                with self._lock:
                    for k in gone[i:i + 2048]:
                        e = self._unindex(k)
                        if e is not None and self._store is not None:
                            self._store.discard(e[4])
        with self._lock:                          # the folders as they are now (vanished ones drop out)
            self._dirs = {os.path.normcase(d): d for d in walked_dirs}
            self._version += 1

        pack = None
        pack_file = pack_path(self._dir, root)
        if need and self.persist and self.disk_limit > 0:
            try:
                pack = read_pack(pack_file)
                try:
                    os.utime(pack_file)           # LRU: this pack was just used
                except OSError:
                    pass
            except FileNotFoundError:
                pass
            except CorruptPack as e:
                self._error = f"cache pack damaged, rebuilding: {e}"
                try:
                    os.remove(pack_file)
                except OSError:
                    pass
            except OSError as e:
                self._error = f"cannot read cache pack: {e}"
        self._pack_bytes = pack.size if pack else self._pack_bytes

        groups: dict[int, list] = {}
        from_disk = []
        for path, size, mtime in need:
            rel = self._rel(path)
            pf = pack.files.get(rel) if (pack and rel is not None) else None
            if pf is not None and pf[0] == size and pf[1] == mtime:
                groups.setdefault(pf[2], []).append((path, size, mtime, pf[3]))
            else:
                from_disk.append((path, size, mtime))
        if pack is not None:
            rels = {self._rel(p) for p, _s, _m in files}
            if any(r not in rels for r in pack.files):
                changed = True                    # pack has files that no longer exist

        # Reserve memory in walk order (see MemoryStore.reserve), then fill it.
        store = self._get_store()
        slots: dict = {}
        for path, size, _mtime in need:
            loc = store.reserve(size)
            if loc is None:
                continue                          # doesn't fit (sets store.full); smaller files may still
            slots[path] = loc                     # fit, the rest is read from disk when searched
        groups = {b: [f for f in fs if f[0] in slots] for b, fs in groups.items()}
        groups = {b: fs for b, fs in groups.items() if fs}
        from_disk = [f for f in from_disk if f[0] in slots]

        if groups:
            n, failed = self._load_pack(pack, groups, cancel, slots)
            self._from_pack += n
            from_disk.extend(failed)
            if failed:
                changed = True
                try:                              # a bad block would otherwise be copied verbatim by the
                    os.remove(pack_file)          # incremental save and the pack would stay damaged
                except OSError:
                    pass
        pack = None                             # free the compressed copy
        if cancel.is_set():
            return
        if from_disk:
            self._from_disk += self._load_disk(from_disk, cancel, slots)
            changed = True
        for loc in slots.values():                # reserved but never filled (unreadable, changed)
            store.discard(loc[2])
        if cancel.is_set():
            return                                # partial cache: never written over a good pack
        if changed:
            self._mark_dirty()
        self._state = "ready"

    def _do_add(self, items: list) -> None:
        if not self.enabled:
            return
        store = self._get_store()
        if store.full:
            return
        todo = []
        with self._lock:
            for path, size, mtime in items:
                e = self._index.get(os.path.normcase(path))
                if e is None or e[0] != size or e[1] != mtime:
                    todo.append((path, size, mtime))
        if not todo:
            return
        n = self._load_disk(todo, threading.Event())
        self._from_disk += n
        if n:
            self._mark_dirty()

    def _do_save(self) -> None:
        with self._cv:
            self._dirty = False
        if not self._can_persist():
            return
        root, cache_dir = self._root, self._dir
        path = pack_path(cache_dir, root)
        with self._lock:
            store = self._store
            entries = []
            for e in self._index.values():
                rel = self._rel(e[5])
                if rel is not None:
                    entries.append((rel, e[0], e[1], (e[2], e[3], e[4])))
            self._active += 1                     # keep the segments mapped while we read them
        try:
            if not entries or store is None:
                try:
                    os.remove(path)
                except OSError:
                    pass
                self._pack_bytes = 0
                return
            old = None
            try:
                old = read_pack(path)
            except (OSError, CorruptPack):
                pass
            size = write_pack(path, root, entries, lambda ref: store.view(*ref), self.level,
                              old, max_bytes=self.disk_limit)
            if size is None:                      # alone bigger than the whole budget
                try:
                    os.remove(path)
                except OSError:
                    pass
                self._pack_bytes = 0
                return
            self._pack_bytes = size
            enforce_disk_limit(cache_dir, self.disk_limit, keep=path)
        finally:
            self.end_search()
