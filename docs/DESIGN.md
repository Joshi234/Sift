# Sift — design contract

This file is the contract between the Rust engine (`rust/`) and the C#/Avalonia
frontend (`app/`). Both sides implement exactly what is written here. If a
detail is missing, pick the simplest option and document it in this file.

The earlier Python version (see git history) is the behavioural reference: same file-type
lists, same default skip folders, same result limits, same One Dark Pro look.

## 1. Idea: a dictionary index, "compression in reverse"

A compressor builds a dictionary of frequent strings so that the text can be
replaced by *pointers into the dictionary*. Sift does the reverse: it builds
a dictionary of the words in the project, and each dictionary entry holds
*pointers into the cached text*. A query is first compared against the
dictionary; when its words are found there, only the pointed-to pieces of the
cache are decompressed and checked. Nothing else is read.

### Tokens
* A token is a maximal run of `[A-Za-z0-9_]` bytes or of non-ASCII bytes
  (`>= 0x80`, i.e. whole UTF-8 sequences), lowercased with ASCII rules.
  `PlayerController.Update(x)` → `playercontroller`, `update`, `x`.
* Tokens longer than `MAX_TOKEN = 64` bytes are not put in the dictionary;
  the chunk containing one is flagged `has_long_token` (see fallback).

### Chunks (the unit a pointer points at)
* Each cached file is split into chunks of at most `CHUNK_TARGET = 16 KiB`,
  cut on a line boundary (a single line longer than that becomes its own
  chunk). A chunk never spans two files.
* Each chunk is compressed on its own as one zstd frame with a shared trained
  dictionary (`zstd` dictionary training over samples from the project, seeded
  with the most frequent tokens). Independent frames = random access to exactly
  the chunks a pointer names; the shared dictionary keeps small frames small.
* Chunk table entry: `file_id, byte_offset_in_file, first_line (0-based),
  compressed_offset, compressed_len, raw_len, flags`.

### Dictionary
* Every distinct token (≤ 64 bytes) of the indexed files, **ordered by
  frequency, most common first**; the token id is its rank, so frequent tokens
  get the smallest ids (exactly like a compressor's code table).
* Lookup structure: an FST (`fst` crate) mapping token bytes → token id, plus
  the raw key blob for substring scans.
* Each token id → posting list: sorted global chunk ids, delta + varint
  encoded (or a bitmap when the token is in > 1/8 of all chunks).

### Query planning
For a literal query (case-insensitive is the default; matching is always
re-verified on the real text, so the index only has to be a *superset*):
1. Tokenize the lowercased query into `t0 … tn` and note whether the query
   starts/ends in the middle of a word.
2. Inner tokens (`t1 … tn-1`) must be exact dictionary keys → FST lookup.
3. `t0` must be a *suffix* of a dictionary key (unless the query starts at a
   word boundary, then exact or prefix rules apply), `tn` a *prefix* of one;
   a single token query must be a *substring* of a key. Prefix: FST range.
   Suffix/substring: a memmem scan over the key blob (the dictionary is small,
   this takes milliseconds) collecting every matching token id.
4. Candidate chunks = ⋂ over query tokens of (⋃ postings of matching keys),
   ∪ every chunk flagged `has_long_token` whose file could match.
5. Decompress only the candidate chunks (in parallel, with an LRU cache of
   decompressed chunks in the server) and verify with the real matcher.
   Match → line number = `first_line` + newlines before the hit in the chunk.

A query with no word characters (e.g. `->`, `{`) cannot use the dictionary:
it scans every chunk (still from the compressed cache, in parallel).
Regex queries use `regex-syntax` literal extraction: if every match must
contain one of a small set of literals, plan on those literals (union);
otherwise scan all chunks. A match is never allowed to cross a chunk
boundary except across a line break, and chunks are cut on line breaks, so
line-based matching per chunk is exact. Regexes that can match `\n` are
rewritten/limited to single lines (same as the earlier Python version: matches are
reported per line).

### Freshness
Before every search the folder is walked (parallel, pruned by the skip list,
filtered by the include list). For each file: same size and mtime as in the
index → use the index; otherwise (changed or new) → read it from disk and
scan it directly. Files that disappeared are dropped from results. After the
search, if anything was stale, the server rebuilds the index in the
background (unchanged files' text comes from the old cache, not disk).

### Caching and memory (same logic as the earlier Python version)
* **Everything ever seen is saved.** Every file the engine reads from disk
  (indexing, a stale/new file during a search, a file in a sub-folder search)
  is added to the cache and the index and persisted. Nothing read is thrown
  away; only the disk LRU limit evicts whole roots. Searching a sub-folder of
  an already-cached root uses that root's cache (no second copy).
* **Changed files update the cache.** A file whose size/mtime differs is read
  from disk for the search, and the cache/index then picks up the new version.
  New files are added after the search that found them. Deleted files are
  dropped.
* **Load into memory when the folder is selected.** `open_folder` immediately
  (while the user is still typing) maps the root's index and loads the
  decompressed chunks into RAM, up to `memory_limit_mb` (default 2048), most
  likely-needed first (the files that pass the current include/skip filters).
  Files beyond the memory limit stay compressed on disk and are decompressed
  on demand. If no index exists yet, `open_folder` builds it (reading files
  from disk into memory as it goes) and saves it. Searches during loading
  work and use whatever is already loaded.
* Settings mirror the earlier Python version: cache on/off, preload on folder open, keep on disk
  between sessions, memory limit, cache folder, disk limit, compression level.
  `configure` carries these (`preload` and `persist` booleans added).

### On disk
One index file per searched root, in the cache folder
(`%LOCALAPPDATA%\Sift\Index` / `~/Library/Caches/Sift/Index` / `~/.cache/sift/index`),
name = hex of a 64-bit hash of the normalized root path + `.sidx`. The whole
file is memory-mapped. Layout and versioning are documented in
`docs/INDEX_FORMAT.md` (written by the engine author). LRU deletion keeps the
folder under the disk limit (default 1 GB).

## 2. Search semantics (same as the earlier Python version)
* Options: `case` (match case), `word` (whole word), `regex`.
* `include`: comma/space separated extensions or exact file names; empty =
  the built-in source/text list; `*` = every non-binary file.
* `skip`: comma/space separated folder names never entered; empty = skip
  nothing. Default = the earlier Python version's default excluded folders.
* Files with a NUL byte in the first 8 KiB are binary and skipped. Binary
  extensions are never opened. Max file size 32 MiB.
* Text is decoded as UTF-8 (invalid sequences → U+FFFD), falling back to
  Latin-1 if more than 1 % of it is invalid.
* Limits: `max_per_file` lines (default 1000) and `max_total` lines (default
  50 000). Past the limits every match is still **counted** and every matching
  file still **listed**, but extra lines are not sent.
* Long lines are trimmed to 400 chars around the first match on the line.

## 3. Engine binary and protocol

Binary: `sift-engine` (from `rust/crates/sift-cli`).

* `sift-engine search <root> <query> [-c] [-w] [-r] [-i cs,json] [--skip ...] [--json]`
  grep-style output (`path:line:col:text`), or JSON lines with `--json`.
* `sift-engine index <root>` — build/refresh the index, print stats.
* `sift-engine serve` — the protocol below over stdin/stdout. The GUI starts
  one `serve` process and keeps it for its lifetime.

### Protocol: JSON lines, UTF-8, one object per line

Requests (frontend → engine). Every request has an integer `id`.

```json
{"id":1,"cmd":"open_folder","root":"D:\\code\\game","include":"","skip":".git node_modules"}
{"id":2,"cmd":"search","root":"D:\\code\\game","query":"Player","case":false,"word":false,"regex":false,"include":"","skip":".git node_modules","max_per_file":1000,"max_total":50000}
{"id":3,"cmd":"cancel","target":2}
{"id":4,"cmd":"status"}
{"id":5,"cmd":"configure","cache_enabled":true,"cache_dir":null,"disk_limit_mb":1024,"memory_limit_mb":2048,"threads":0,"zstd_level":3}
{"id":6,"cmd":"clear_cache"}
{"id":7,"cmd":"shutdown"}
```

> Note (C# frontend): the app sends `configure` with `"preload":bool,"persist":bool` appended after
> `zstd_level`; the sample above predates them. There is no `max_preload_files` field, so the app
> does not send one.

Events (engine → frontend). Every event names the request `id` it belongs to
(`id` is `null` for unsolicited events).

```json
{"id":2,"ev":"files","files":[{"path":"D:\\code\\game\\Player.cs","matches":3,"truncated":false,"hits":[{"line":12,"col":7,"text":"class Player : MonoBehaviour","spans":[[6,12]]}]}]}
{"id":2,"ev":"done","files":41,"matches":120,"lines_sent":120,"elapsed_ms":8.4,"plan":"index","candidates":57,"total_chunks":9120,"cancelled":false}
{"id":2,"ev":"error","message":"invalid regex: unclosed group","kind":"query"}
{"id":1,"ev":"index_progress","root":"D:\\code\\game","files_done":1200,"files_total":5000}
{"id":1,"ev":"index_ready","root":"D:\\code\\game","files":5000,"raw_bytes":104857600,"disk_bytes":20971520,"tokens":81234,"chunks":9120,"elapsed_ms":2100}
{"id":4,"ev":"status","root":"D:\\code\\game","indexed":true,"files":5000,"raw_bytes":104857600,"disk_bytes":20971520,"memory_bytes":31457280,"disk_usage_bytes":40000000,"building":false}
{"id":6,"ev":"ok"}
```

* `line` is 1-based; `col` is the 1-based column of the first match in UTF-16
  code units; `spans` are `[start,end)` UTF-16 code-unit offsets into `text`
  (after trimming). The frontend never re-runs the matcher.
* `files` events are batched (≈ every 20 ms or 200 files, whichever first),
  ordered by path within a search for the index plan when practical but the
  frontend must not rely on ordering.
* `plan` is `"index"`, `"scan"` (all chunks) or `"disk"` (no index yet).
* A new `search` implicitly cancels the previous one. `cancel` of a finished
  search is a no-op. Every search ends with exactly one `done` (or one
  `error` of kind `query` and no `done`).
* Unknown commands → `{"id":N,"ev":"error","kind":"protocol","message":...}`.
* stdout carries only protocol lines; logs go to stderr.

> **Implementation notes (Rust engine, additive; no field or event renamed).**
> * `done` carries extra fields `stale`, `walked`, `disk_files`; `status` carries extra `loading`.
> * A search that fails for a non-query reason (I/O) emits `error` (kind `io`) followed by `done`;
>   a query error emits `error` (kind `query`) and no `done`, as specified.
> * `cancel`, `configure`, `clear_cache`, `shutdown` and `open_folder` with the cache disabled reply `ok`
>   (`cancel` of a running search is silent).
> * The background update after a search emits unsolicited `index_progress` / `index_ready` with `id` null.
> * File-type matching takes the extension after the last `.`, so `.gitignore` matches `gitignore`.
> * Case-insensitive literals with an ASCII query use ASCII folding; non-ASCII ones use Unicode folding.
> * Whole word: neighbours must be non-word characters (`regex_syntax::is_word_character`).
> * Details of the file format, caching and measured numbers: `docs/INDEX_FORMAT.md`.

## 4. Repository layout

```
rust/                 Cargo workspace
  crates/sift-core/   library: walk, filters, tokenizer, index build/read, planner, matcher
  crates/sift-cli/    the sift-engine binary (CLI + serve)
  benches/ or crates/sift-core/benches/  criterion benchmarks
app/                  .NET solution (Sift.sln)
  src/Sift.App/       Avalonia app (MVVM, CommunityToolkit.Mvvm)
  tests/Sift.App.Tests/ xUnit tests (view models, protocol client, highlighting)
docs/                 DESIGN.md (this), INDEX_FORMAT.md, PROTOCOL.md, ARCHITECTURE.md, TESTING.md
```
