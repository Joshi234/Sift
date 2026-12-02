# Serve protocol

`sift-engine serve` runs the protocol on stdin and stdout. The Sift app starts one
engine process and keeps it for its lifetime. Source: `rust/crates/sift-core/src/server.rs`
(the handler and the event builders), `app/src/Sift.App/Protocol/` (the client side).
The design rationale is in `docs/DESIGN.md` section 3.

## 1. Framing

* One JSON object per line, UTF-8, `\n` terminated (`\r\n` is accepted). Each line is trimmed;
  blank lines are ignored.
* Requests go to stdin, events come back on stdout, one object per line. Nothing else is written
  to stdout. Logs go to stderr.
* Output is compact JSON (`serde_json`). Non-ASCII text is written as UTF-8, not escaped.
* Unknown properties in a request are ignored. A property with the wrong JSON type is treated as
  missing, so the default applies.

## 2. Requests

Every request is an object with an integer `id` and a string `cmd`. The engine echoes that `id`
on every event the request produces.

| cmd | purpose | reply |
|---|---|---|
| `open_folder` | map, load and update the index of a folder | `index_progress`*, then `index_ready`, `ok` or `error` |
| `search` | search a folder | `files`*, then `done`, or `error` (see 5) |
| `cancel` | stop a running search | none |
| `status` | report the index state of a folder | `status` |
| `configure` | change cache and engine settings | `ok` |
| `clear_cache` | forget every index and delete the index files | `ok` |
| `shutdown` | stop after running work ends | `ok` |

### 2.1 `open_folder`

| field | type | default | notes |
|---|---|---|---|
| `root` | string | required | missing: protocol error `open_folder needs root` |
| `include` | string | `""` | file types and names, same syntax as the app's Files field. `""` = built-in list, `*` = every non-binary file |
| `skip` | string | built-in skip list | folder names never entered. Absent or not a string = built-in list. `""` = skip nothing |

What it does: resolves `root` to the cached root that serves it (see `docs/ARCHITECTURE.md`),
maps that root's index, starts loading decompressed chunks into memory (when `preload` is on),
then updates the index against the disk. If no index exists it builds one.

Replies:
* `index_progress` events while a build or update runs (throttled to about one per 100 ms, the
  last one always sent).
* `index_ready` when the index is current (built or unchanged).
* `ok` if the update was skipped because another update was running or the engine was shutting
  down, and when the cache is disabled (`configure` `cache_enabled: false`).
* `error` with kind `io` for a folder that does not exist (`folder not found: <root>`) or cannot be
  read. No `done` follows; `open_folder` never sends `done`.

### 2.2 `search`

| field | type | default | notes |
|---|---|---|---|
| `root` | string | required | folder to search |
| `query` | string | required | an empty string gives a query error (`Empty search`) |
| `case` | bool | `false` | match case |
| `word` | bool | `false` | whole word |
| `regex` | bool | `false` | `query` is a regular expression |
| `include` | string | `""` | as in `open_folder` |
| `skip` | string | built-in skip list | as in `open_folder` |
| `max_per_file` | integer | `1000` | most lines sent for one file |
| `max_total` | integer | `50000` | most lines sent for the whole search |

Limits: every match is still counted and every matching file is still listed past a limit.
Only the lines are withheld. `done.lines_sent` counts the lines actually sent.

Starting a search cancels the previous search (see 6). The search runs on a worker thread. After
its `done` it may refresh the index, which can produce unsolicited `index_progress` and
`index_ready` events (see 4).

### 2.3 `cancel`

| field | type | notes |
|---|---|---|
| `target` | integer | `id` of a search |

Only the current search can be cancelled. If `target` is some other request, or the search has
already finished, nothing happens. No reply is sent either way. `cancel` does not affect
`open_folder` or other commands.

### 2.4 `status`

| field | type | default | notes |
|---|---|---|---|
| `root` | string | none | folder to report on. Absent = the most recently used root |

`status` does not load an index. `indexed` is true only if the root's index is mapped in memory
(for example after `open_folder` or a search).

### 2.5 `configure`

All fields are optional. A missing field leaves that setting unchanged.

| field | type | effect |
|---|---|---|
| `cache_enabled` | bool | `false`: searches read files from disk, nothing is built or kept, and the memory cache is cleared |
| `preload` | bool | `true`: `open_folder` loads decompressed chunks into memory |
| `persist` | bool | `false`: indexes are built in memory and never written. Index files are not read either |
| `cache_dir` | string or null | a non-empty string sets the cache folder. `null` sets the default folder. `""` leaves it unchanged. Changing the folder forgets all roots (indexes are unmapped, memory is cleared, files stay on disk) |
| `disk_limit_mb` | integer | disk LRU limit, in MiB. The engine applies it as given. The app clamps it to 16 to 1048576 |
| `memory_limit_mb` | integer | budget for decompressed chunks in memory, in MiB. Applied at once, and shrinks the cache if needed. Default 2048 |
| `threads` | integer | worker threads for searches and builds. `0` = one per core. A change rebuilds the pool |
| `zstd_level` | integer | compression level for index builds, clamped to -5..19. Default 3 |

Negative values for the integer fields are not valid and are ignored (the setting is unchanged).
`preload` and `persist` apply to later requests. Running work keeps the settings it started with.

Reply: `ok`.

### 2.6 `clear_cache`

No fields. Unmaps every index, clears the memory cache and deletes every `*.sidx` file in the cache
folder. Reply: `ok`. Call it when no search is running.

### 2.7 `shutdown`

No fields. Cancels the current search, replies `ok`, and stops reading requests. Work that is
still running finishes (cancelled) before the process exits. Lines sent after `shutdown` are not
read.

Closing stdin (end of input) also ends the loop, but in that case running work is not cancelled:
the process waits for it, then exits with code 0.

## 3. Events

Every event has `ev` and `id`. `id` is the request's `id`, or `null` for unsolicited events.
Field names are exact. Fields that are not listed are not sent.

### 3.1 `files`

```json
{"id":2,"ev":"files","files":[ FileResult, ... ]}
```

Each `FileResult`:

| field | type | notes |
|---|---|---|
| `path` | string | absolute path of the file, in the platform's separator style |
| `matches` | integer | every match in the file, including those not sent |
| `truncated` | bool | `true` if some matching lines were not sent (per-file or total limit) |
| `hits` | array of `Hit` | matching lines sent, in file order within the batch (see 6 on ordering) |

Each `Hit`:

| field | type | notes |
|---|---|---|
| `line` | integer | 1-based line number |
| `col` | integer | 1-based UTF-16 column of the first match, in the original line (before indentation is removed and before trimming) |
| `text` | string | the line, without its line break. Leading spaces and tabs are removed when the line is indented. A line longer than 400 characters is cut to a 400-character window that starts 80 characters before the first match. Each cut end is marked with `…` (U+2026) |
| `spans` | array of `[start, end]` | match ranges as UTF-16 offsets into `text`, `start` inclusive, `end` exclusive. Sorted, at most 512 per line |

Batching: the engine sends a `files` event about every 20 ms or every 200 files, whichever comes
first. A `files` event never has an empty `files` array.

The frontend never runs the matcher again, so `spans` and `col` are the only match positions it
gets.

### 3.2 `done`

Ends a search that did not fail with a query error (see 5).

| field | type | notes |
|---|---|---|
| `files` | integer | files with at least one match |
| `matches` | integer | all matches, including those not sent |
| `lines_sent` | integer | lines included in `files` events |
| `elapsed_ms` | number | wall time, rounded to 0.1 ms |
| `plan` | string | `index` (the dictionary narrowed the candidates), `scan` (no usable word: every chunk was checked), or `disk` (no index: files were read from disk) |
| `candidates` | integer | `index`: candidate chunks. `scan`: chunks of fresh files. `disk`: files found by the walk |
| `total_chunks` | integer | chunks in the index. `0` when there is no index |
| `cancelled` | bool | `true` if the search was cancelled. The `files` events already sent are valid |
| `stale` | integer | how many walked files were new or changed compared with the index. A count, not a list |
| `walked` | integer | files found by the walk (after the skip and include filters) |
| `disk_files` | integer | files read from disk during this search |

Results that were not sent are not repeated in `done`. Use `lines_sent` and `truncated` to see what
was withheld.

### 3.3 `error`

| field | type | notes |
|---|---|---|
| `kind` | string | `query`, `protocol`, `io`, `index` or `internal` (see 5) |
| `message` | string | human-readable text. Not a stable format |

### 3.4 `index_progress`

| field | type | notes |
|---|---|---|
| `root` | string | for `open_folder`: the `root` exactly as sent. For background updates: the absolute path of the cached root |
| `files_done` | integer | files processed so far |
| `files_total` | integer | files to process |

The last event of a build always has `files_done == files_total`.

### 3.5 `index_ready`

| field | type | notes |
|---|---|---|
| `root` | string | for `open_folder`: the absolute path of the folder. For background updates: the absolute path of the cached root |
| `files` | integer | files in the index |
| `raw_bytes` | integer | decoded text size of all files |
| `disk_bytes` | integer | size of the index file |
| `tokens` | integer | distinct words in the dictionary |
| `chunks` | integer | chunks in the index |
| `elapsed_ms` | integer | time taken by the build or update |

### 3.6 `status`

| field | type | notes |
|---|---|---|
| `root` | string or `""` | the `root` as sent. When `root` was absent: the absolute path of the most recently used root, or `""` if there is none |
| `indexed` | bool | the root's index is mapped in memory |
| `files` | integer | files in the index (0 if not indexed) |
| `raw_bytes` | integer | decoded text size (0 if not indexed) |
| `disk_bytes` | integer | size of the index file (0 if not indexed) |
| `memory_bytes` | integer | bytes of decompressed chunks held in memory (all roots) |
| `disk_usage_bytes` | integer | total size of every `*.sidx` file in the cache folder |
| `building` | bool | a build or update is running for this root |
| `loading` | bool | chunks are still being loaded into memory for this root |

### 3.7 `ok`

```json
{"id":5,"ev":"ok"}
```

Replies to `configure`, `clear_cache`, `shutdown`, and to `open_folder` when there is nothing to
report (see 2.1). It has no other fields.

## 4. Unsolicited events (`id` is `null`)

After a search finishes, the engine may update the index in the background. It then sends:

* `index_progress` (with `root` the absolute path of the cached root, which may be a parent of the
  folder that was searched);
* `index_ready` when the update completes.

These are not tied to a request. Clients should accept them at any time.

## 5. Errors

Each error is an `error` event. Its `kind` says which of these applies.

| kind | when | `id` | what follows |
|---|---|---|---|
| `protocol` | the line is not JSON, has no integer `id`, has no `cmd`, has an unknown `cmd`, or is missing a required field | the request `id`, or `null` when no `id` could be read | nothing |
| `query` | the query cannot be run (empty `query`, invalid regex) | the search `id` | nothing. No `done` |
| `io` | the folder does not exist or cannot be read, or another I/O failure | the request `id` | for a search: `done` with `plan: "disk"` and zero counts. For `open_folder`: nothing |
| `index` | an index error. A damaged or other-version index file is normally deleted and rebuilt without an error event | the request `id` | as for `io` |
| `internal` | anything else (for example `index is busy` when an index could not be replaced in 20 s) | the request `id` | as for `io` |

Messages seen in practice:

* `invalid JSON: <parser message>`, `missing integer id`, `missing cmd`, `unknown cmd: <cmd>`
* `open_folder needs root`, `search needs root and query`
* `Empty search`, `invalid regex: <regex parser message>`
* `folder not found: <root>`

The app also creates its own `error` events with `kind` `engine` when the engine process exits while
requests are pending. The engine never sends that kind.

## 6. Ordering and cancellation

* All events go through one writer, in the order they were queued. The order within one request
  is as described below.
* For one search: zero or more `files` events, then exactly one of `done` or `error` (kind
  `query`, no `done`). Every `files` event of a search comes before its `done`.
* Events from different requests can be interleaved. For example, `index_progress` from an
  `open_folder` can arrive between the `files` of a search. Do not assume ordering across ids.
* Within one `files` event the order of `files` entries is not guaranteed. Clients must not depend
  on it.
* For `open_folder`: `index_progress` events come before the `index_ready`, `ok` or `error`.
* A new `search` cancels the previous search. The old search still ends with its own `done`, with
  `cancelled: true`.
* `cancel` sets a flag. The search checks it between files and between chunks, so it stops
  soon, not instantly. Its `done` arrives with `cancelled: true`. Nothing else is sent.
* Cancellation does not change the index. A cancelled search does not start a background update.

## 7. Example session

The values are examples. The shapes are what the engine sends. Lines starting with `>` are sent by
the app, lines starting with `<` come from the engine.

```
> {"id":1,"cmd":"configure","cache_enabled":true,"cache_dir":null,"disk_limit_mb":1024,"memory_limit_mb":2048,"threads":0,"zstd_level":3,"preload":true,"persist":true}
< {"id":1,"ev":"ok"}
> {"id":2,"cmd":"open_folder","root":"D:\\code\\game","include":"","skip":".git node_modules"}
< {"id":2,"ev":"index_progress","root":"D:\\code\\game","files_done":1200,"files_total":5000}
< {"id":2,"ev":"index_progress","root":"D:\\code\\game","files_done":5000,"files_total":5000}
< {"id":2,"ev":"index_ready","root":"D:\\code\\game","files":5000,"raw_bytes":104857600,"disk_bytes":20971520,"tokens":81234,"chunks":9120,"elapsed_ms":2100}
> {"id":3,"cmd":"search","root":"D:\\code\\game","query":"Player","case":false,"word":false,"regex":false,"include":"","skip":".git node_modules","max_per_file":1000,"max_total":50000}
< {"id":3,"ev":"files","files":[{"path":"D:\\code\\game\\Player.cs","matches":2,"truncated":false,"hits":[{"line":12,"col":7,"text":"class Player : MonoBehaviour","spans":[[6,12]]},{"line":30,"col":17,"text":"var p = new Player();","spans":[[12,18]]}]}]}
< {"id":3,"ev":"done","files":1,"matches":2,"lines_sent":2,"elapsed_ms":8.4,"plan":"index","candidates":12,"total_chunks":9120,"cancelled":false,"stale":0,"walked":5000,"disk_files":0}
> {"id":4,"cmd":"search","root":"D:\\code\\game","query":"(unclosed","regex":true,"case":false,"word":false,"include":"","skip":".git node_modules","max_per_file":1000,"max_total":50000}
< {"id":4,"ev":"error","kind":"query","message":"invalid regex: ..."}
> {"id":5,"cmd":"status","root":"D:\\code\\game"}
< {"id":5,"ev":"status","root":"D:\\code\\game","indexed":true,"files":5000,"raw_bytes":104857600,"disk_bytes":20971520,"memory_bytes":31457280,"disk_usage_bytes":40000000,"building":false,"loading":false}
> {"id":6,"cmd":"shutdown"}
< {"id":6,"ev":"ok"}
```

Notes on the example:

* Request 4 has no `done` because it failed with a query error. Its message is shortened here.
* The second hit's `col` (17) counts the four leading spaces of the original line. Its `text` and
  `spans` are relative to the line with the indentation removed.
* The `index_progress` lines appear only because the index was built in this session. An
  up-to-date index sends only `index_ready`.
