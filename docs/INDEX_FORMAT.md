# Sift index format (`.sidx`, version 1)

Implemented in `rust/crates/sift-core/src/index/{format,build,read}.rs`.
All integers are little-endian. Every section starts at an 8-byte aligned offset
(padded with zeros). One index file per root folder.

## 1. File layout

```
0      Header            320 bytes
...    12 sections       in the order below, each 8-aligned
end-16 Trailer           u64 total_len, then the 8 bytes "SIFTEND2"
```

### Header (320 bytes)

| offset | size | field |
|---|---|---|
| 0 | 8 | magic `SIFTIDX2` |
| 8 | 4 | version (1) |
| 12 | 4 | header length (320) |
| 16 | 8 | reserved (0) |
| 24 | 8 | total file length (including trailer) |
| 32 | 8 | n_files |
| 40 | 8 | n_chunks |
| 48 | 8 | n_tokens |
| 56 | 8 | raw_bytes (sum of decoded text lengths) |
| 64 | 4 | chunk_target |
| 68 | 4 | zstd level (i32) |
| 72 | 4 | max_token (64) |
| 80 | 8 | root_hash (FNV-1a 64 of the normalised root key) |
| 88 | 8 | created (unix seconds) |
| 96 | 12 x 16 | section table: `(offset u64, length u64)` per section |
| 288 | 8 | FNV-1a 64 checksum of bytes 0..288 |
| 296 | 24 | zero padding |

`Index::open` rejects: bad magic, unknown version, header checksum mismatch, a
section outside the file, `total_len` different from the file length, a wrong
trailer. A rejected file is treated as "no index" and rebuilt by the engine.
Chunk payloads are not checksummed (zstd frames carry their own validation of
structure, and a size mismatch on decode is an error).

### Sections (order = section table order)

| # | name | content |
|---|---|---|
| 0 | Meta | JSON: `{root, filter, builder}`. `root` is the absolute root, `filter` the union of all include/skip filters the index was built with (extension set or all, names, skip dirs, max size). |
| 1 | Files | `n_files` x 48-byte records, sorted by relative path (bytewise) |
| 2 | FileNames | concatenated UTF-8 relative paths (`/` separated), addressed by `name_off,name_len` |
| 3 | Chunks | `n_chunks` x 40-byte records, in file order then text order |
| 4 | TokOffsets | `n_tokens + 1` x u32 offsets into TokBlob |
| 5 | TokBlob | all tokens, each followed by a NUL byte, in id order |
| 6 | Fst | `fst::Map` token -> id (exact and prefix lookups) |
| 7 | PostOffsets | `n_tokens + 1` x u64 offsets into PostData; top bit set = bitmap encoding |
| 8 | PostData | postings lists |
| 9 | LongChunks | u32 ascending list of chunks flagged `CHUNK_LONG` |
| 10 | ZDict | trained zstd dictionary (may be empty) |
| 11 | ChunkData | the zstd frames, back to back |

**File record (48 bytes):** `name_off u32, name_len u32, size u64, mtime_ns i64,
first_chunk u32, n_chunks u32, text_len u64, flags u32, pad u32`.
`flags & 1` = `FILE_BINARY` (binary or unreadable; recorded so the file is not
reported stale, has zero chunks). `size`/`mtime_ns` are the on-disk values at
index time and are the freshness key.

**Chunk record (40 bytes):** `file_id u32, flags u32, first_line u32, raw_len u32,
byte_off u64, comp_off u64, comp_len u32, pad u32`. `first_line` is the number of
lines before the chunk in its file (0-based), `byte_off` the offset of the chunk in
the file's decoded UTF-8 text, `comp_off` the offset inside ChunkData.
`flags & 1` = `CHUNK_LONG` (contains a token longer than 64 bytes).

## 2. Text, tokens, chunks

* Files are decoded to UTF-8 first (UTF-8/16 BOMs, UTF-16 without BOM by heuristic,
  invalid-UTF-8 files with more than 1 % bad bytes as Latin-1, otherwise lossy
  UTF-8). A NUL byte in the first 8 KiB makes a file binary. Indexed text is the
  decoded text, so the matcher never sees raw encodings.
* A **token** is a maximal run of one of two byte classes: `[A-Za-z0-9_]`, or
  bytes >= 0x80. Tokens are ASCII-lowercased. So `café` and `café` split into
  `caf` + `é`. Tokens longer than 64 bytes are not stored; the chunk gets `CHUNK_LONG`.
* A **chunk** is at most `chunk_target` (default 16 KiB) of whole lines. A line longer
  than the target becomes its own chunk. Each chunk is an independent zstd frame
  (no dict id, no content size in the frame header; the size is in the chunk record),
  compressed with the shared trained dictionary, so any chunk can be decoded alone.
* Dictionary training samples chunks (at most 8 MiB, evenly spread), dict size
  110 KiB; trees too small to train get no dictionary (`ZDict` empty).

## 3. Dictionary and postings

* Token ids are **ranks by document frequency** (chunks containing the token),
  descending, ties by bytes. Id 0 is the most common token.
* Lookup: exact and prefix through the FST; suffix and substring through a parallel
  `memmem` scan of TokBlob (NUL-delimited, so a match never crosses a token).
* Postings of a token = sorted distinct chunk ids. Encoding: `varint(count)` and then
  - **list** (default): delta varints (first id absolute, then gaps), LEB128;
  - **bitmap** (when `count * 8 > n_chunks`): `ceil(n_chunks/8)` bytes, bit `i&7` of
    byte `i>>3`. The PostOffsets entry has bit 63 set for bitmaps.
* The planner turns a query into a conjunction of clauses (sets of alternative
  literals), maps each literal to dictionary tokens (exact / prefix / suffix /
  substring depending on whether the needle has word neighbours), ORs postings per
  clause, ANDs the clauses and adds the `CHUNK_LONG` chunks for non-exact
  lookups. The result is a superset of the true chunks; the matcher then runs only
  on those. Regexes are analysed through `regex-syntax`'s HIR (literal extraction
  with caps of 32 alternatives); unanalysable regexes get the "scan" plan (all
  chunks). Once at most 32 candidate chunks remain the planner stops doing
  expensive dictionary scans (still a sound superset).

## 4. Freshness

Every search walks the folder (parallel, filter-aware) and compares each file's
`(size, mtime_ns)` with the index record (binary search by relative path).
* Unchanged: served from the index.
* Changed or new: read from disk and searched there, then the index is updated after
  the search (`done` is emitted first).
* Indexed and in scope but no longer walked: dropped (counted as `missing`; removed
  at the next update).
A same-size edit with a new mtime is detected; an edit that preserves both size and
mtime is not (the same limit as the earlier Python version).

## 5. Caching and memory (DESIGN.md "Caching and memory")

1. **Everything seen is persisted.** The cache is one `.sidx` per root under
   `%LOCALAPPDATA%\Sift\Index` (macOS `~/Library/Caches/Sift/Index`, Linux
   `$XDG_CACHE_HOME/sift/index` or `~/.cache/sift/index`); file name = 16 hex digits of the
   FNV-1a 64 of the normalised root + `.sidx`. Only the **disk LRU** evicts, by whole
   root file (mtime based, `touch`ed on open) when `disk_limit` is exceeded. A search of
   a sub-folder resolves to the nearest cached ancestor root and searches inside
   its index restricted to the sub-path: no second copy is created. The sub-folder's
   freshness walk covers only the sub-folder.
2. **Changes.** Changed files are read from disk for the search, then merged into the
   index incrementally (unchanged files are copied from the old index: compressed
   frames verbatim when the dictionary is unchanged, otherwise decompress and
   re-tokenise; out-of-scope files are carried over). New files are added after the
   search that found them; deleted ones are dropped. On Windows a mapped file cannot be
   replaced, so the engine drops its mapping, writes a temp file, renames it, and re-maps.
3. **`open_folder`** maps the index and starts a preload on a separate thread pool:
   decompressed chunks are put into the in-memory chunk cache (second-chance eviction,
   global byte budget `memory_limit_mb`, default 2048) until the budget is full. Files
   that pass the include/skip filter go first, the rest second; chunks that do not fit
   stay compressed and are decompressed on demand. Searches never wait for the preload
   (they read the mmap and use whatever is cached). With no index the engine builds one
   while reading and then saves it; until it exists searches read from disk
   (`plan: "disk"`). A newer `open_folder` cancels a stale preload.
4. **Switches** (`configure`): `cache_enabled` false = search from disk, nothing built or kept;
   `preload` false = no preload (on-demand caching only); `persist` false = the index
   is built into memory (`Vec<u8>`) and never written; it is lost when the engine ends.
   `memory_limit_mb` shrinks the chunk cache immediately.

The mmap'd index itself is OS page cache, not counted against `memory_limit_mb`.

## 6. Performance (measured)

Machine: Windows 11, 24 logical cores, NVMe, warm OS file cache. Corpus:
`~/.cargo/registry/src` (18,844 text files, 561 MB raw). Release build
(`lto=fat`, `codegen-units=1`).

**Index build** (`sift-engine index`, all text files, level 3):
1.9 s; 47,991 chunks; 1,156,747 distinct tokens; **153.1 MB on disk = 27.3 % of raw**
(zstd + dictionary + postings + FST all included). Very small trees are
proportionally larger (fixed dictionary and header cost).

**Query wall time** of a one-shot CLI process (`--no-update`, warm cache; includes ~90 ms
process start + mapping + the freshness walk of 18.8k files, which alone is ~70 ms in
process). "naive" = `--no-index`: the same matcher over a parallel full read of every
file (not single-threaded grep, so it is a strong baseline).

| query | indexed | naive | hits |
|---|---|---|---|
| rare literal (`zzqxv_unlikely_ident`) | 171 ms | 409 ms | 0 |
| rare identifier (`CreateFileMappingW`) | 175 ms | 418 ms | 26 |
| common word (`value`, 100k cap) | 283 ms | 443 ms | 100000 |
| mid-word substring (`ompute_hash`) | 180 ms | 424 ms | 143 |
| multi-token (`foo.bar(`) | 166 ms | 420 ms | 0 |
| case-sensitive (`-c HashMap`) | 171 ms | 413 ms | 4286 |
| whole word (`-w widget`) | 159 ms | 413 ms | 26 |
| regex `Find\w+\(\d+\)` | 194 ms | 408 ms | 28 |
| regex `fn\s+\w+\s*\(` (50k cap) | 434 ms | 443 ms | 50000 |
| non-word `->` (100k cap) | 374 ms | 437 ms | 100000 |

In-process (what the GUI sees on a warm `serve`), the rare literal is **82 ms** total:
walk 70 ms, freshness 5 ms, planning 2 ms, 958 of 47,991 chunks decompressed and scanned
in about 5 ms. So for selective queries the time is dominated by the freshness walk,
not by the index. Honest reading: the index gives ~2.4x over a parallel full scan on this
corpus (a 560 MB tree that fits in the OS cache and 24 cores); the gap grows with a
cold disk, fewer cores or a larger tree. Queries that match most chunks (`fn\s+...`,
`->`, `value`) get no benefit. The synthetic corpus bench is
`cargo bench -p sift-core` (`SIFT_BENCH_ROOT` selects a real tree).

Not measured: comparison with the earlier Python version (too slow on 560 MB to be a
useful number to wait for); cold-disk numbers.

## 7. Verification

`cargo test --workspace --release`: 168 tests (113 unit incl. index round-trip,
corruption and incremental-build tests; 27 engine integration; 9 differential,
including a proptest asserting index-planned results == brute force over random
trees, queries and regexes, also for stale/new/deleted files; 16 protocol; 3 CLI
child-process tests). `cargo clippy --workspace --all-targets -- -D warnings` is clean.
