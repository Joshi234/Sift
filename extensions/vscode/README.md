# Sift for VS Code

Fast find-in-files, powered by the Sift search engine. Sift keeps an index of your folder, so repeat searches
over large source trees come back in milliseconds, and results stream into a native tree view as they are found.

## Features

* **Sift** view in the activity bar: query box with Match Case (Alt+C), Whole Word (Alt+W) and Regex (Alt+R),
  a **Files** filter, a **Skip folders** filter, and a folder picker for your workspace folders (or any folder).
* Results grouped by file, with the matched text highlighted. Click a line to open the file with the match
  selected.
* The index is built and refreshed in the background when you open a workspace. Progress shows in the status
  bar and in the Sift view.
* Searches never block the editor: **Enter** searches, **Esc** stops, and a new search replaces a running one.

## Usage

* **Sift: Search in Files** (`Ctrl+Alt+F`, `Cmd+Alt+F` on macOS) focuses the search box, prefilled with the
  editor selection.
* Right-click a folder in the Explorer and choose **Search with Sift**.
* In the results: `F4` / `Shift+F4` jump to the next / previous match, and the view toolbar has stop, clear and
  collapse-all buttons. Right-click a file to copy its path.
* **Sift: Rebuild Index** discards the cached indexes and builds the current folder again.

## Settings

| Setting | Default | |
|---|---|---|
| `sift.enginePath` | `""` | Path to `sift-engine`. Empty: the bundled engine, then `sift-engine` on `PATH`. |
| `sift.useIndex` | `true` | Keep an index for fast repeat searches. Off: files are read from disk. |
| `sift.indexOnStartup` | `true` | Index the first workspace folder in the background when VS Code opens. |
| `sift.include` | `""` | Default Files filter (extensions or names; `*` = every text file). Empty: built-in list. |
| `sift.skip` | `null` | Default Skip folders. `null`: built-in list (`node_modules`, `.git`, ...). `""`: skip nothing. |
| `sift.maxFiles` | `2000` | Most files kept in the results tree. |
| `sift.maxPerFile` | `1000` | Most matching lines listed per file. |
| `sift.maxTotal` | `50000` | Most matching lines listed per search. |

The Files and Skip boxes in the view override `sift.include` and `sift.skip` when they are not empty.

## What gets searched

Source and text files (about 170 types). Compiled output, images, archives and other binary files are never
opened. See the [Sift project](https://github.com/joshi234/sift) for the engine, the desktop app and the full
file-type list.
