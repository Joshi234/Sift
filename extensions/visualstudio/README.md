# Sift for Visual Studio

A Visual Studio 2022 and later extension that puts the Sift find-in-files engine in a tool window.
It runs one `sift-engine.exe serve` process for the whole Visual Studio session, so its index stays warm
between searches. See `docs/PROTOCOL.md` in the repository root for the engine protocol.

## Features

* **Sift Search** tool window: View > Other Windows > Sift Search, or Ctrl+Shift+Alt+F. The query box is
  prefilled from a single-line editor selection.
* **Search with Sift** on the Solution Explorer context menu of the solution, a project, or a folder. It opens
  the tool window rooted at that folder.
* Query box (Enter searches, Esc stops a running search, otherwise clears the query), **Aa** match case,
  **ab** whole word, **.\*** regular expression, **Files** (file types), **Skip** (folder names), **In** folder
  with a browse button, and a Search / Stop button.
* Results grouped by file (relative path, match count, `truncated` when lines were withheld), then
  `123: text` lines with the matches highlighted. The tree is virtualized, results are added in about
  100 ms batches, and sorted by path when the search ends.
* Enter or double-click opens the file at the match and selects it. F8 and Shift+F8 step to the next and
  previous match without leaving the window. The right-click menu has Open, Copy path, Copy line and
  Open containing folder.
* The index of the solution folder (or the open folder) is built in the background as soon as it opens,
  and the progress shows next to the search status. Searching another folder indexes that one too.
* Tools > Options > Sift: engine path override, index on or off, default file types, built-in skip list or
  your own, and the maximum number of files shown (default 2000).

The engine is x64. On Windows on Arm it runs under emulation.

## How it works

* `Core/` has no Visual Studio dependency, so it is compiled and tested on its own:
  `MiniJson` + `Protocol` (requests and events), `EngineClient` (launch, one reader task, per-request
  handlers, restart after a crash), `ProcessTree` (a Windows Job object with kill-on-close, so the engine
  dies with Visual Studio even if Visual Studio crashes), `EngineService` (lazy start, `configure`,
  `open_folder`, one active search, stale events ignored, `cancel`, `shutdown`) and `ResultsModel`.
* JSON is read with a small hand-written parser (`Core/MiniJson.cs`). The extension therefore ships no JSON
  assembly and cannot hit binding conflicts with the Newtonsoft.Json or System.Text.Json that Visual Studio
  itself loads.
* A hit's `col` is a 1-based UTF-16 column in the original line. Visual Studio text views are 0-based, so
  the selection starts at `col - 1` and is as long as the first span (`end - start`).
* The engine is found in this order: Tools > Options > Sift > Engine path, `Engine\sift-engine.exe` in the
  extension folder, then `sift-engine.exe` on PATH.
* Skip: an empty Skip box means the engine's built-in list (the `skip` field is left out), unless
  Tools > Options > Sift has "Use built-in skip list" set to false. Then an empty box sends `""`, which
  skips nothing, and the "Skip folders" option is the default.

## Build

The project is a classic (non-SDK) VSIX project, the same shape as the Visual Studio 2022 "VSIX Project"
template. It needs no Visual Studio SDK workload, only MSBuild and NuGet: the VS SDK and the VSSDK build
tools come from NuGet (`Microsoft.VisualStudio.SDK` 17.0.32112.339, `Microsoft.VSSDK.BuildTools` 17.14.2142).

```
msbuild extensions\visualstudio\Sift.VisualStudio.sln /restore /p:Configuration=Release /p:DeployExtension=false
```

The package is written to `extensions\visualstudio\src\Sift.VisualStudio\bin\Release\Sift.VisualStudio.vsix`.

The extension version is the `Version` attribute of the `Identity` element in
`src\Sift.VisualStudio\source.extension.vsixmanifest`. It matches the repository `VERSION` file, and CI rewrites
it before building.

### How CI provides the engine

`sift-engine.exe` is not committed (it is in `.gitignore`). The build copies the release engine to

```
extensions\visualstudio\src\Sift.VisualStudio\Engine\sift-engine.exe
```

before running MSBuild. The project includes it in the VSIX (under `Engine\`) only when the file exists, so a
build without the engine still succeeds and produces an extension that uses the engine path option or PATH.

### Local development

1. Build the engine (`cargo build --release` in `rust/`) and copy `rust\target\release\sift-engine.exe` to
   `src\Sift.VisualStudio\Engine\`.
2. Open `Sift.VisualStudio.sln` in Visual Studio 2022 (with the "Visual Studio extension development"
   workload) and press F5. It starts the experimental instance.
