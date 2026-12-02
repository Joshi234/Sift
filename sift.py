"""
Sift - fast find-in-files for source trees.

    python sift.py                      launch the app
    python sift.py C:\\code\\project     launch with a folder preselected
    python sift.py --cli ROOT QUERY     print matches to the terminal (grep-style)

This file is deliberately tiny: search workers are separate processes that
re-import the entry script, and they shouldn't pay for loading Qt.
"""

import multiprocessing
import os
import sys


# --------------------------------------------------------------------------- #
# CLI mode (runs without importing Qt)
# --------------------------------------------------------------------------- #

def run_cli(argv: list[str]) -> int:
    import argparse

    from engine import DEFAULT_EXTENSIONS, QueryError, SearchOptions, parse_extensions, search_blocking
    p = argparse.ArgumentParser(prog="sift --cli", description="Search source files for text.")
    p.add_argument("root")
    p.add_argument("query")
    p.add_argument("-c", "--case", action="store_true", help="case sensitive")
    p.add_argument("-w", "--word", action="store_true", help="whole word")
    p.add_argument("-r", "--regex", action="store_true", help="treat query as a regular expression")
    p.add_argument("-i", "--include", default="", help="extensions, e.g. 'cs,json'  ('*' = any text file)")
    p.add_argument("--cache", action="store_true", help="use the file cache (preload, persist to disk)")
    p.add_argument("--cache-dir", default=None, help="folder for the on-disk cache (implies --cache)")
    a = p.parse_args(argv)

    opts = SearchOptions(
        root=os.path.abspath(a.root), query=a.query, regex=a.regex,
        case_sensitive=a.case, whole_word=a.word,
        extensions=parse_extensions(a.include) if a.include else set(DEFAULT_EXTENSIONS),
    )
    if a.include and opts.extensions is not None:
        opts.filenames = opts.extensions
    cache = None
    if a.cache or a.cache_dir:
        from cache import FileCache
        cache = FileCache(cache_dir=a.cache_dir, persist=True)
        cache.open_folder(opts.root, opts)
        cache.wait_idle()
    try:
        results, stats = search_blocking(opts, cache=cache)
    except QueryError as e:
        print(e, file=sys.stderr)
        return 2
    finally:
        if cache is not None:
            cache.wait_idle()
            cache.close()
    for r in results:
        rel = os.path.relpath(r.path, opts.root)
        for h in r.hits:
            print(f"{rel}:{h.line}:{h.column}: {h.text}")
    print(f"\n{stats.matches} matches in {stats.files_matched} files "
          f"({stats.files_scanned} searched"
          + (f", {stats.files_cached} from memory" if cache is not None else "")
          + f", {stats.elapsed:.2f}s)", file=sys.stderr)
    return 0 if results else 1


def main():
    multiprocessing.freeze_support()
    if len(sys.argv) > 1 and sys.argv[1] == "--cli":
        sys.exit(run_cli(sys.argv[2:]))
    from gui import main as gui_main
    gui_main()


if __name__ == "__main__":
    main()
