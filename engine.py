"""
Search engine for Sift.

Pure Python, no third-party dependencies. Designed around a few ideas that
matter for speed on large source trees:

  * Directory pruning happens during the walk (node_modules, .git, bin, obj...
    are never descended into), and files are filtered by extension and size
    using the stat info os.scandir already has, so no extra syscalls.
  * Files are read as raw bytes and checked with a bytes-level prefilter
    (`needle in data`, implemented in C) before anything is decoded. The vast
    majority of files don't contain the query and are rejected here without
    paying for UTF-8 decoding or line splitting.
  * For files that do match, the pattern runs once over the whole text and line
    numbers are computed incrementally from match offsets -- the file is never
    split into a list of lines.
  * Files are scanned in batches on a pool of worker *processes* (not threads,
    which serialize on the GIL), kept warm between searches. The walker runs
    on its own thread and keeps a bounded number of batches in flight.
  * With a file cache attached the walk itself is farmed out too: workers get
    whole *directories* (scandir, filter, validate against the cache, scan),
    so the listing and stat work spreads over every core instead of running
    in the one process that coordinates the search.
  * The result list is budgeted: once enough lines are on screen, workers only
    keep the first hit per file and count the rest with a fast path, so a
    query that hits a million lines doesn't build a million objects.
"""

from __future__ import annotations

import concurrent.futures as cf
import multiprocessing
import os
import queue
import re
import sys
import threading
import time
from collections import deque
from dataclasses import dataclass, field
from typing import NamedTuple

# --------------------------------------------------------------------------- #
# File type configuration
# --------------------------------------------------------------------------- #

DEFAULT_EXTENSIONS = (
    # C / C++ / C# / .NET
    "c h cpp cc cxx hpp hh hxx inl ipp cs csx vb fs fsi fsx xaml axaml razor cshtml vbhtml "
    "csproj vbproj fsproj vcxproj props targets sln slnx resx config settings manifest nuspec "
    # JVM
    "java kt kts groovy gradle scala sc clj cljs edn "
    # Web
    "js mjs cjs jsx ts mts cts tsx vue svelte astro html htm xhtml css scss sass less styl "
    "ejs hbs handlebars mustache pug twig liquid "
    # Scripting
    "py pyi pyw rb erb php pl pm t lua r jl tcl ps1 psm1 psd1 bat cmd sh bash zsh fish ksh "
    # Systems / other languages
    "go rs swift m mm d zig nim v dart ex exs erl hrl hs lhs ml mli elm cr asm s "
    "hlsl glsl vert frag shader compute cginc usf ush wgsl metal cu cuh "
    # Data / config / markup
    "json jsonc json5 yaml yml toml ini cfg conf env properties xml xsd xsl xslt plist "
    "csv tsv sql graphql gql proto thrift avsc tf tfvars hcl nix bzl bazel cmake mk "
    "md markdown mdx rst txt text log adoc tex bib org editorconfig gitignore gitattributes "
    "dockerignore npmrc lock"
).split()

# Files without a useful extension that are still source.
DEFAULT_FILENAMES = frozenset({
    "makefile", "dockerfile", "jenkinsfile", "vagrantfile", "gemfile", "rakefile",
    "procfile", "cmakelists.txt", "license", "readme", "changelog", "codeowners",
})

# Never opened, even in "all text files" mode.
BINARY_EXTENSIONS = set(
    "exe dll so dylib a lib o obj pdb ilk exp pch ipch idb class jar war ear pyc pyo pyd "
    "wasm bin dat db sqlite sqlite3 mdb accdb cache nupkg snupkg vsix msi msix appx cab "
    "zip 7z rar gz tgz bz2 xz zst lz4 tar iso img dmg vhd vhdx "
    "png jpg jpeg gif bmp ico icns tif tiff webp psd ai svgz heic raw tga dds exr hdr "
    "mp3 wav ogg flac aac m4a wma mp4 mkv avi mov wmv webm flv "
    "ttf otf woff woff2 eot pdf doc docx xls xlsx ppt pptx odt ods "
    "fbx blend uasset umap pak bundle assetbundle resource"
    .split()
)

DEFAULT_EXCLUDED_DIRS = (
    ".git .hg .svn .vs .vscode .idea node_modules bin obj packages __pycache__ "
    ".mypy_cache .pytest_cache .tox .venv venv env dist build out target .gradle "
    ".next .nuxt .cache coverage Library Temp Logs"
).split()

PREFILTER_PROBE = 8192          # bytes inspected for NUL when detecting binaries
MAX_DISPLAY_LINE = 400          # long lines (minified files) are trimmed around the match


# --------------------------------------------------------------------------- #
# Data types
# --------------------------------------------------------------------------- #

@dataclass(slots=True)
class LineHit:
    line: int                       # 1-based line number
    column: int                     # 1-based column of the first match on the line
    text: str                       # line text, possibly trimmed for display
    spans: list[tuple[int, int]]    # match ranges inside `text`


@dataclass(slots=True)
class FileResult:
    path: str
    hits: list[LineHit]
    match_count: int
    truncated: bool = False


@dataclass(slots=True)
class SearchOptions:
    root: str
    query: str
    regex: bool = False
    case_sensitive: bool = False
    whole_word: bool = False
    extensions: set[str] | None = None          # None = any non-binary file
    filenames: frozenset[str] | set[str] | None = None  # exact names to include; None = built-in list
    excluded_dirs: set[str] = field(default_factory=lambda: {d.lower() for d in DEFAULT_EXCLUDED_DIRS})
    max_file_size: int = 20 * 1024 * 1024
    max_hits_per_file: int = 1000               # lines kept per file (all matches are still counted)
    max_total_hits: int = 50_000                # after this, keep only the first line per file
    workers: int = 0                            # 0 = auto


@dataclass(slots=True)
class SearchStats:
    files_scanned: int = 0
    files_matched: int = 0
    matches: int = 0
    bytes_read: int = 0
    skipped_binary: int = 0
    errors: int = 0
    files_cached: int = 0           # files served from the in-memory cache
    worker_cpu: float = 0.0         # CPU seconds of directory tasks in the workers (coarse on Windows)
    elapsed: float = 0.0
    cancelled: bool = False


class QueryError(ValueError):
    pass


# --------------------------------------------------------------------------- #
# Matching
# --------------------------------------------------------------------------- #

def compile_pattern(opts: SearchOptions) -> re.Pattern[str]:
    if not opts.query:
        raise QueryError("Empty search")
    src = opts.query if opts.regex else re.escape(opts.query)
    if opts.whole_word:
        src = rf"(?<!\w)(?:{src})(?!\w)"
    flags = re.MULTILINE
    if not opts.case_sensitive:
        flags |= re.IGNORECASE
    try:
        return re.compile(src, flags)
    except re.error as exc:
        raise QueryError(f"Invalid regex: {exc}") from None


def build_prefilter(opts: SearchOptions):
    """Return a fast bytes predicate, or None if no safe prefilter exists.

    The predicate may return false positives (the real pattern runs afterwards)
    but must never return a false negative for UTF-8 / ASCII-compatible files.
    """
    if opts.regex:
        literal = _required_literal(opts.query)
        if literal is None:
            return None
        needle = literal
    else:
        needle = opts.query

    try:
        nb = needle.encode("utf-8")
    except UnicodeEncodeError:
        return None

    if opts.case_sensitive:
        return lambda data: nb in data
    if nb.isascii():
        nl = nb.lower()
        # bytes.lower() only folds ASCII, which is exactly what we want here.
        return lambda data: nl in data.lower()
    return None


_REGEX_META = set(".^$*+?{}[]\\|()")


def _required_literal(pattern: str) -> str | None:
    """Longest run of plain characters that every match must contain.

    Deliberately conservative: only used when the pattern has no alternation
    or groups that could make the literal optional.
    """
    unescaped = re.sub(r"\\.", "", pattern)
    if "|" in unescaped or "(" in unescaped or "[" in unescaped:
        return None
    best, cur, i = "", "", 0
    while i < len(pattern):
        ch = pattern[i]
        if ch == "\\":
            # Escaped metachar is a literal; anything else (\d, \w...) breaks the run.
            nxt = pattern[i + 1] if i + 1 < len(pattern) else ""
            if nxt and nxt in _REGEX_META:
                cur += nxt
                i += 2
                continue
            best, cur = max(best, cur, key=len), ""
            i += 2
            continue
        if ch in _REGEX_META:
            # A quantifier makes the previous char optional/repeatable.
            if ch in "*?{" and cur:
                cur = cur[:-1]
            best, cur = max(best, cur, key=len), ""
            if ch == "{":
                close = pattern.find("}", i)
                i = close + 1 if close != -1 else len(pattern)
            else:
                i += 1
            continue
        cur += ch
        i += 1
    best = max(best, cur, key=len)
    return best if len(best) >= 2 else None


def decode(data: bytes) -> str | None:
    """Decode file bytes, or return None if the file looks binary."""
    if data.startswith(b"\xef\xbb\xbf"):
        return data[3:].decode("utf-8", errors="replace")
    if data.startswith((b"\xff\xfe", b"\xfe\xff")):
        return data.decode("utf-16", errors="replace")
    if b"\x00" in data[:PREFILTER_PROBE]:
        return None
    try:
        return data.decode("utf-8")
    except UnicodeDecodeError:
        return data.decode("cp1252", errors="replace")


def find_hits(text: str, pattern: re.Pattern[str], limit: int) -> tuple[list[LineHit], int, bool]:
    """Run `pattern` over `text` once and group matches by line.

    Keeps at most `limit` lines; matches beyond that are counted, not stored.
    """
    hits: list[LineHit] = []
    append = hits.append
    count = 0
    line_no = 1
    counted_to = 0
    line_start = 0
    line_end = -1
    spans: list[tuple[int, int]] = []
    tcount, tfind, trfind = text.count, text.find, text.rfind
    n_text = len(text)

    for m in pattern.finditer(text):
        s, e = m.span()
        if s == e:
            continue
        count += 1
        if s > line_end:
            if spans:
                append(_make_hit(text, line_no, line_start, line_end, spans))
                if len(hits) >= limit:
                    # Count the remainder without building anything.
                    count += len(pattern.findall(text, s)) - 1
                    return hits, count, True
            line_no += tcount("\n", counted_to, s)
            counted_to = s
            line_start = trfind("\n", 0, s) + 1
            line_end = tfind("\n", s)
            if line_end == -1:
                line_end = n_text
            spans = [(s - line_start, (e if e < line_end else line_end) - line_start)]
        else:
            spans.append((s - line_start, (e if e < line_end else line_end) - line_start))
    if spans:
        append(_make_hit(text, line_no, line_start, line_end, spans))
    return hits, count, False


def _make_hit(text: str, line_no: int, start: int, end: int, spans: list[tuple[int, int]]) -> LineHit:
    line = text[start:end]
    if line[-1:] == "\r":
        line = line[:-1]
    column = spans[0][0] + 1
    if line[:1] not in (" ", "\t") and len(line) <= MAX_DISPLAY_LINE:
        return LineHit(line_no, column, line, spans)

    # Strip leading indentation so results line up nicely.
    stripped = len(line) - len(line.lstrip(" \t"))
    if stripped:
        line = line[stripped:]
        spans = [(max(0, a - stripped), max(0, b - stripped)) for a, b in spans]

    if len(line) > MAX_DISPLAY_LINE:
        first = spans[0][0]
        offset = max(0, first - 80)
        window = line[offset:offset + MAX_DISPLAY_LINE]
        prefix = "…" if offset else ""
        suffix = "…" if offset + MAX_DISPLAY_LINE < len(line) else ""
        shift = len(prefix) - offset
        new_spans = []
        for a, b in spans:
            a2, b2 = a + shift, min(b + shift, len(prefix) + len(window))
            if a2 >= len(prefix) and a2 < b2:
                new_spans.append((a2, b2))
        line, spans = prefix + window + suffix, new_spans

    return LineHit(line_no, column, line, list(spans))


# --------------------------------------------------------------------------- #
# Search driver
# --------------------------------------------------------------------------- #

def parse_extensions(text: str) -> set[str] | None:
    """'cs, *.json .txt' -> {'cs', 'json', 'txt'}; '*' or blank -> None (all text files)."""
    parts = [p.strip().lstrip("*").lstrip(".").lower() for p in re.split(r"[,;\s]+", text)]
    parts = [p for p in parts if p]
    if not parts or "*" in text.split():
        return None
    return set(parts)


# --------------------------------------------------------------------------- #
# Worker side (runs in pool processes)
# --------------------------------------------------------------------------- #

# (query, regex, case, word) -> (pattern, prefilter). Lives per worker process.
_matcher_cache: dict[tuple, tuple] = {}


def _matcher(key: tuple):
    m = _matcher_cache.get(key)
    if m is None:
        q, rx, case, word = key
        o = SearchOptions(root="", query=q, regex=rx, case_sensitive=case, whole_word=word)
        m = (compile_pattern(o), build_prefilter(o))
        if len(_matcher_cache) > 32:
            _matcher_cache.clear()
        _matcher_cache[key] = m
    return m


_UTF16_BOMS = (b"\xff\xfe", b"\xfe\xff")
MAX_RUN = 8 * 1024 * 1024        # largest stretch of cached bytes checked in one go


class _Scanner:
    """Scans files for one task and collects the results and counters.

    Items are either a path (read from disk) or a ``(path, segment, offset,
    length)`` tuple pointing at the file's bytes in a shared-memory segment of
    the file cache. `live` names the cache segments that currently exist, so a
    worker can let go of segments the cache has retired.

    Cached files sit next to each other in memory in walk order, so runs of
    adjacent files are copied out in one piece and the prefilter runs once
    over the whole run: for a rare query, dozens of files are rejected with a
    single C-level scan. (Concatenating can only add false positives, which
    the per-file check removes.)
    """

    def __init__(self, key: tuple, per_file_limit: int, live: tuple | None, budget: int | None = None):
        self.pattern, self.prefilter = _matcher(key)
        self.limit = per_file_limit
        # Lines this task may keep at full `limit`; past it, one line per file (all matches are still
        # counted and every matching file is still reported). Bounds what is pickled back per task.
        self.budget = budget
        self.kept = 0
        self.results: list[FileResult] = []
        self.counts = [0, 0, 0, 0, 0]          # scanned, bytes, binary, errors, cached
        if live is not None:
            _release_segments(live)

    def scan(self, path: str, data: bytes):
        counts = self.counts
        counts[0] += 1
        counts[1] += len(data)
        prefilter = self.prefilter
        if prefilter is not None and data[:2] not in _UTF16_BOMS and not prefilter(data):
            return
        text = decode(data)
        if text is None:
            counts[2] += 1
            return
        limit = self.limit
        if self.budget is not None:
            limit = min(limit, max(1, self.budget - self.kept))
        hits, count, truncated = find_hits(text, self.pattern, limit)
        if hits:
            self.kept += len(hits)
            self.results.append(FileResult(path, hits, count, truncated))

    def from_disk(self, path: str):
        try:
            with open(path, "rb") as fh:
                data = fh.read()
        except OSError:
            self.counts[3] += 1
            return
        self.scan(path, data)

    def flush(self, run: list):
        counts = self.counts
        _p, seg, start, _n = run[0]
        _p, _s, last_off, last_n = run[-1]
        chunk = _cached_range(seg, start, last_off + last_n)
        if chunk is None:                       # segment gone: use the disk
            for item in run:
                self.from_disk(item[0])
            return
        counts[4] += len(run)
        if self.prefilter is not None and len(run) > 1 and not self.prefilter(chunk):
            if not any(chunk[off - start:off - start + 2] in _UTF16_BOMS for _p, _s, off, _n in run):
                counts[0] += len(run)
                counts[1] += len(chunk)
                return
        for path, _s, off, n in run:
            self.scan(path, chunk[off - start:off - start + n])

    def scan_items(self, items):
        run: list = []
        for item in items:
            if type(item) is tuple:
                if run:
                    _p, seg, off, n = run[-1]
                    if item[1] != seg or item[2] != off + n or item[2] + item[3] - run[0][2] > MAX_RUN:
                        self.flush(run)
                        run = []
                run.append(item)
            else:
                if run:
                    self.flush(run)
                    run = []
                self.from_disk(item)
        if run:
            self.flush(run)


def scan_batch(items: list, key: tuple, per_file_limit: int, live: tuple = (), budget: int | None = None):
    """Scan a batch of files (paths, or cache locations: see _Scanner).

    `budget` caps the lines kept by this task (see _Scanner).
    Returns (results, scanned, bytes, binary, errors, cached).
    """
    sc = _Scanner(key, per_file_limit, live, budget)
    sc.scan_items(items)
    return (sc.results, *sc.counts)


_FOLD_NAMES = os.path.normcase if os.path.normcase("A") != "A" else None   # case-insensitive file systems


def scan_dirs(dirs: list, key: tuple, per_file_limit: int, live: tuple, filt: WalkFilter,
              cached: dict, check_links: bool = True, budget: int | None = None):
    """Scan whole directories (each one non-recursively): list, filter, validate, search.

    `cached` maps a directory path to ``{name: (size, mtime_ns, segment,
    offset, length)}`` for the files the cache holds there (names are
    normcased like the cache's own index). A file is served from shared memory
    when its size and mtime from the directory listing match; anything else is
    read from disk and reported as a miss so the caller can cache it. Cached
    files of all the directories are put in memory order first, so files that
    were preloaded side by side form long runs for the one-pass prefilter no
    matter in which order the file system listed them.

    A directory that can't be listed (deleted since the cache was filled) is
    skipped. `check_links` skips directories that are symlinks now: the walker
    never follows them, but a directory the cache remembers may have been
    replaced by one. It is off for the search root, which is entered even if
    it is a link.

    Returns (results, scanned, bytes, binary, errors, cached,
             subdirs, misses, cpu_seconds); subdirs are the folders found
    (already filtered by excluded_dirs), misses are (path, size, mtime_ns).
    """
    t0 = time.thread_time()
    sc = _Scanner(key, per_file_limit, live, budget)
    subdirs: list[str] = []
    misses: list[tuple[str, int, int]] = []
    hits: list[tuple] = []
    disk: list[str] = []
    fold = _FOLD_NAMES
    for d in dirs:
        if check_links and os.path.islink(d):
            continue
        listing = list_dir(d, filt)
        if listing is None:
            continue
        files, subs = listing
        subdirs.extend(subs)
        known = cached.get(d)
        for name, path, size, mtime in files:
            e = known.get(name if fold is None else fold(name)) if known else None
            if e is not None and e[0] == size and e[1] == mtime:
                hits.append((path, e[2], e[3], e[4]))
            else:
                misses.append((path, size, mtime))
                disk.append(path)
    hits.sort(key=lambda t: (t[1], t[2]))
    sc.scan_items(hits)
    sc.scan_items(disk)
    return (sc.results, *sc.counts, subdirs, misses, time.thread_time() - t0)


# Shared-memory segments of the file cache this process has mapped.
_segments: dict = {}
_segments_live: tuple = ()


def _cached_range(name: str, start: int, end: int) -> bytes | None:
    shm = _segments.get(name)
    if shm is None:
        try:
            import cache
            shm = cache.attach_segment(name)
        except Exception:
            return None                  # segment gone: fall back to the disk
        _segments[name] = shm
    try:
        return bytes(shm.buf[start:end])
    except Exception:
        return None


def _release_segments(live: tuple) -> int:
    """Unmap segments that are no longer in `live`. Returns how many were released."""
    global _segments_live
    if live == _segments_live:
        return 0
    _segments_live = live
    keep = set(live)
    released = 0
    for name in [n for n in _segments if n not in keep]:
        shm = _segments.pop(name)
        try:
            import cache
            cache.detach_segment(shm)
        except Exception:
            pass
        released += 1
    return released


def _noop():
    return os.getpid()


# --------------------------------------------------------------------------- #
# Pool management
# --------------------------------------------------------------------------- #

_pool: cf.Executor | None = None
_pool_lock = threading.Lock()


def usable_cpus() -> int:
    """Cores this process may run on (respects affinity masks and container limits)."""
    n = None
    if hasattr(os, "process_cpu_count"):          # 3.13+
        n = os.process_cpu_count()
    elif hasattr(os, "sched_getaffinity"):
        try:
            n = len(os.sched_getaffinity(0))
        except OSError:
            n = None
    return max(1, n or os.cpu_count() or 4)


# Windows' ProcessPoolExecutor can't wait on more than 61 worker handles.
_MAX_WINDOWS_WORKERS = 61


_worker_override = 0     # 0 = one per usable core


def set_worker_count(n: int) -> None:
    """Use `n` search processes (0 = all usable cores). Restarts the pool if it changes."""
    global _worker_override
    n = max(0, int(n))
    if n != _worker_override:
        _worker_override = n
        shutdown_pool()


def worker_count() -> int:
    """One search worker process per usable core: searching is CPU-bound once
    files are in memory, so every core gets a share of the batches."""
    n = _worker_override or usable_cpus()
    if sys.platform == "win32":
        n = min(n, _MAX_WINDOWS_WORKERS)
    return n


def get_pool(kind: str = "process") -> cf.Executor:
    """Shared executor, created once and reused by every search."""
    global _pool
    with _pool_lock:
        if _pool is None:
            if kind == "process":
                try:
                    ctx = multiprocessing.get_context("spawn")
                    _pool = cf.ProcessPoolExecutor(max_workers=worker_count(), mp_context=ctx)
                except (OSError, NotImplementedError):
                    _pool = None
            if _pool is None:
                _pool = cf.ThreadPoolExecutor(max_workers=worker_count() + 4)
        return _pool


def warm_pool():
    """Start worker processes ahead of the first search (call from a background thread)."""
    pool = get_pool()
    n = getattr(pool, "_max_workers", 1)
    for f in [pool.submit(_noop) for _ in range(n * 2)]:
        try:
            f.result(timeout=30)
        except Exception:
            break


def shutdown_pool():
    global _pool
    with _pool_lock:
        if _pool is not None:
            _pool.shutdown(wait=False, cancel_futures=True)
            _pool = None


# --------------------------------------------------------------------------- #
# Search driver
# --------------------------------------------------------------------------- #

_nc = os.path.normcase if os.path.normcase("A") != "A" else (lambda p: p)


def seed_dirs(opts: SearchOptions, known: list[str]) -> list[str]:
    """Folders from `known` (a file cache's folders) a search of `opts.root` may start from.

    A folder qualifies if it lies below the root and no folder between the root
    and it (itself included) is excluded by this search's options, so the
    result is a subset of what walking from the root would reach. Paths are
    re-spelled from the root as the search was given it, so results look the
    same as in an uncached search. The root itself is not returned.
    """
    root = opts.root
    prefix = _nc(root)
    if not prefix.endswith(os.sep):
        prefix += os.sep
    excluded = opts.excluded_dirs
    out = []
    for d in known:
        if not _nc(d).startswith(prefix):
            continue
        rel = d[len(prefix):]
        if rel and not any(part.lower() in excluded for part in rel.split(os.sep)):
            out.append(os.path.join(root, rel))
    return out


class Search:
    """One search run. Results are pushed into `results` (thread-safe queue)
    as FileResult objects; `None` is pushed once the search is finished."""

    BATCH_FILES = 48
    BATCH_BYTES = 4 * 1024 * 1024
    # True: workers walk the folders (default with a cache); False: the walker
    # thread lists files and sends batches of paths (default without one).
    dir_pipeline: bool | None = None

    def __init__(self, opts: SearchOptions, executor: cf.Executor | None = None, cache=None):
        self.opts = opts
        self.cache = cache if cache is not None and cache.enabled else None
        self.cache_misses: list[tuple[str, int, int]] = []   # files the cache didn't have
        self.pattern = compile_pattern(opts)          # validates the query up front
        self.key = (opts.query, opts.regex, opts.case_sensitive, opts.whole_word)
        self.executor = executor
        self.results: queue.SimpleQueue[FileResult | None] = queue.SimpleQueue()
        self.stats = SearchStats()
        self.done = threading.Event()
        self._cancel = threading.Event()
        self._lock = threading.Lock()
        self._lines_kept = 0
        self._t0 = 0.0

    def start(self) -> "Search":
        self._t0 = time.perf_counter()
        if self.executor is None:
            self.executor = get_pool()
        threading.Thread(target=self._run, daemon=True, name="sift-walk").start()
        return self

    def cancel(self):
        self._cancel.set()

    @property
    def cancelled(self) -> bool:
        return self._cancel.is_set()

    @property
    def elapsed(self) -> float:
        return self.stats.elapsed if self.done.is_set() else time.perf_counter() - self._t0

    # -- internals --------------------------------------------------------- #

    def _run(self):
        ex = self.executor
        workers = getattr(ex, "_max_workers", 4)
        slots = threading.BoundedSemaphore(workers * 3)
        pending: set[cf.Future] = set()
        plock = threading.Lock()            # guards pending, todo and seen
        cache = self.cache
        live = None
        if cache is not None:
            cache.begin_search()
            live = cache.live_segments()
        dirs_mode = cache is not None if self.dir_pipeline is None else self.dir_pipeline

        # Directory pipeline state: folders waiting to be scanned, and every
        # folder ever queued (normcased), so each is scanned exactly once.
        todo: deque[tuple[str, int]] = deque()      # (path, expected number of files)
        seen: set[str] = set()
        wake = threading.Event()
        by_dir: dict = {}

        def on_done(fut: cf.Future):
            out = None
            if not (fut.cancelled() or self._cancel.is_set()):
                try:
                    out = fut.result()
                except Exception:
                    with self._lock:
                        self.stats.errors += 1
            slots.release()
            if out is not None:
                results, scanned, nbytes, binary, errors, cached = out[:6]
                with self._lock:
                    st = self.stats
                    st.files_scanned += scanned
                    st.bytes_read += nbytes
                    st.skipped_binary += binary
                    st.errors += errors
                    st.files_cached += cached
                    for r in results:
                        st.files_matched += 1
                        st.matches += r.match_count
                        self._lines_kept += len(r.hits)
                    if len(out) > 6:
                        self.cache_misses.extend(out[7])
                        st.worker_cpu += out[8]
                for r in results:
                    self.results.put(r)
            # Leave `pending` last: the driver treats an empty set as "all results are in".
            with plock:
                if out is not None and len(out) > 6:
                    for d in out[6]:
                        k = _nc(d)
                        if k not in seen:
                            seen.add(k)
                            todo.append((d, len(by_dir.get(k, ())) or self.BATCH_FILES))
                pending.discard(fut)
                wake.set()

        def dispatch(fn, first, *extra):
            """Run fn(first, key, limit, live, *extra) on the pool, once a slot is free."""
            while not slots.acquire(timeout=0.1):
                if self._cancel.is_set():
                    return
            # What is left of the on-screen budget is shared by the tasks that can be in flight, so
            # a task never sends back (and the GUI never unpickles) more than its share of lines;
            # once it is spent, every file keeps just its first line.
            opts = self.opts
            share = max(0, opts.max_total_hits - self._lines_kept) // (workers * 3)
            limit = min(opts.max_hits_per_file, max(1, share))
            try:
                fut = ex.submit(fn, first, self.key, limit, live, *extra, budget=share)
            except RuntimeError:          # pool shut down
                slots.release()
                self._cancel.set()
                return
            with plock:
                pending.add(fut)
            fut.add_done_callback(on_done)

        try:
            if dirs_mode:
                by_dir = self._start_dirs(todo, seen, cache)
                self._drive_dirs(dispatch, todo, seen, pending, plock, wake, by_dir, workers)
            else:
                self._walk(lambda batch: dispatch(scan_batch, batch))
        finally:
            if self._cancel.is_set():
                with plock:
                    queued = list(pending)
                for f in queued:            # outside the lock: cancelling runs on_done, which takes it
                    f.cancel()
            while True:
                with plock:
                    waiting = list(pending)
                if not waiting:
                    break
                cf.wait(waiting, timeout=0.2)
            self.stats.elapsed = time.perf_counter() - self._t0
            self.stats.cancelled = self._cancel.is_set()
            if cache is not None:
                cache.end_search()
                if self.cache_misses and not self.stats.cancelled:
                    cache.add_files(self.cache_misses)   # cache them for the next search
            self.done.set()
            self.results.put(None)

    # -- directory pipeline -------------------------------------------------- #

    def _start_dirs(self, todo: deque, seen: set, cache) -> dict:
        """Queue the folders to start with and return the cache's per-folder index.

        Every folder the cache knows under the search root is queued up front,
        so all workers have something to do from the first moment; folders the
        cache doesn't know (new, or skipped when it was filled) are found by
        the workers as they list their parents. The root itself is dispatched
        separately (it is entered even if it is a symlink)."""
        by_dir: dict = {}
        seeds: list[str] = []
        if cache is not None:
            known, by_dir = cache.snapshot_dirs(self.opts.root)
            seeds = seed_dirs(self.opts, known)
        seen.add(_nc(self.opts.root))
        for d in seeds:
            k = _nc(d)
            if k not in seen:
                seen.add(k)
                todo.append((d, len(by_dir.get(k, ())) or self.BATCH_FILES))
        return by_dir

    def _drive_dirs(self, dispatch, todo, seen, pending, plock, wake, by_dir, workers):
        """Hand queued folders to the pool in small groups until nothing is queued or running."""
        opts = self.opts
        filt = WalkFilter.from_options(opts)
        root = opts.root

        def send(group: list[str], check_links: bool = True):
            cached = {}
            for d in group:
                entries = by_dir.get(_nc(d))
                if entries:
                    cached[d] = entries
            dispatch(scan_dirs, group, filt, cached, check_links)

        send([root], False)
        while not self._cancel.is_set():
            with plock:
                # A group is a few folders, or ~BATCH_FILES*4 known files; when only
                # a few folders are queued each goes alone so every worker gets one.
                group, weight = [], 0
                limit = max(1, min(64, len(todo) // (workers * 2)))
                while todo and len(group) < limit and weight < self.BATCH_FILES * 4:
                    d, n = todo.popleft()
                    group.append(d)
                    weight += n
                if not group:
                    if not pending:
                        return
                    wake.clear()        # set under this lock by on_done: no lost wake-up
            if group:
                send(group)
            else:
                wake.wait(0.2)

    def _walk(self, submit):
        opts = self.opts
        cache = self.cache
        lookup = cache.lookup if cache is not None else None
        misses = self.cache_misses
        batch: list = []
        batch_bytes = 0
        weight = 0          # disk files count 4, cached ones 1: they need no I/O to overlap
        for path, size, mtime in walk_files(opts, self._cancel):
            if lookup is not None:
                loc = lookup(path, size, mtime)
                if loc is None:
                    misses.append((path, size, mtime))
                    batch.append(path)
                    weight += 4
                else:
                    batch.append(loc)
                    weight += 1
            else:
                batch.append(path)
                weight += 4
            batch_bytes += size
            if weight >= self.BATCH_FILES * 4 or batch_bytes >= self.BATCH_BYTES:
                submit(batch)
                batch, batch_bytes, weight = [], 0, 0
        if batch and not self._cancel.is_set():
            submit(batch)


class WalkFilter(NamedTuple):
    """Which files and folders a search looks at. Small and picklable, so
    workers can apply exactly the filtering the walker does."""
    extensions: frozenset | None        # None = any non-binary file
    filenames: frozenset                # exact names (lower case) accepted besides the extensions
    excluded_dirs: frozenset            # folder names (lower case) never entered
    max_file_size: int

    @classmethod
    def from_options(cls, opts: SearchOptions) -> "WalkFilter":
        names = DEFAULT_FILENAMES if opts.filenames is None else opts.filenames
        exts = None if opts.extensions is None else frozenset(opts.extensions)
        return cls(exts, frozenset(names), frozenset(opts.excluded_dirs), opts.max_file_size)


def list_dir(d: str, filt: WalkFilter):
    """Scan one directory (not recursively).

    Returns ``(files, subdirs)`` or None if it can't be listed. `files` holds
    ``(name, path, size, mtime_ns)`` for every file the filter selects and
    `subdirs` the paths of the folders worth entering. Extension, size and
    edit-time checks use the stat info os.scandir already has (free on Windows).
    This is the one place that decides what a search sees: the walker and the
    scanning workers both go through it, so they cannot disagree.
    """
    try:
        it = os.scandir(d)
    except OSError:
        return None
    exts = filt.extensions
    names = filt.filenames
    excluded = filt.excluded_dirs
    max_size = filt.max_file_size
    binary_exts = BINARY_EXTENSIONS
    files = []
    subdirs = []
    with it:
        for entry in it:
            name = entry.name
            try:
                if entry.is_dir(follow_symlinks=False):
                    if name.lower() not in excluded:
                        subdirs.append(entry.path)
                    continue
                if not entry.is_file(follow_symlinks=False):
                    continue
            except OSError:
                continue

            lname = name.lower()
            dot = lname.rfind(".")
            ext = lname[dot + 1:] if dot > 0 else ""
            if exts is None:
                if ext in binary_exts:
                    continue
            elif ext not in exts and lname not in names:
                continue
            try:
                st = entry.stat()   # free on Windows: scandir already has it
            except OSError:
                continue
            size = st.st_size
            if size == 0 or size > max_size:
                continue
            files.append((name, entry.path, size, st.st_mtime_ns))
    return files, subdirs


def walk_files(opts: SearchOptions, cancel: threading.Event | None = None, on_dir=None):
    """Yield (path, size, mtime_ns) for every file the options select.

    Folders in `excluded_dirs` are never entered. `on_dir(path)`, if given, is
    called for every folder that was listed (the root included), before its
    files are yielded: the file cache uses it to learn the tree's folders,
    including those without any file worth caching.
    """
    filt = WalkFilter.from_options(opts)
    stack = [opts.root]
    is_set = cancel.is_set if cancel is not None else (lambda: False)

    while stack and not is_set():
        d = stack.pop()
        listing = list_dir(d, filt)
        if listing is None:
            continue
        if on_dir is not None:
            on_dir(d)
        files, subdirs = listing
        for _name, path, size, mtime in files:
            yield path, size, mtime
        # Stack is LIFO: push reversed so folders are visited in name order.
        subdirs.sort(key=str.lower, reverse=True)
        stack.extend(subdirs)


def search_blocking(opts: SearchOptions, executor: cf.Executor | None = None, cache=None
                    ) -> tuple[list[FileResult], SearchStats]:
    """Convenience wrapper for scripts and tests."""
    s = Search(opts, executor, cache).start()
    out: list[FileResult] = []
    while (r := s.results.get()) is not None:
        out.append(r)
    out.sort(key=lambda r: r.path.lower())
    return out, s.stats
