"""GUI responsiveness tests (offscreen). Run:  QT_QPA_PLATFORM=offscreen python tests/test_gui_responsiveness.py  (or pytest)

Covers: folders that must not be preloaded (roots, home, too many files, typing on the way to a path),
the time-sliced result drain, and an event-loop latency probe during a big search.
Timing assertions are skipped when the CI environment variable is set (the scenario still runs).
"""

import os
import queue
import sys
import tempfile
import threading
import time
from types import SimpleNamespace

os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")
ROOT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..")
sys.path.insert(0, ROOT)

from PySide6.QtCore import QSettings, QTimer  # noqa: E402
from PySide6.QtWidgets import QApplication  # noqa: E402

import engine  # noqa: E402
import gui  # noqa: E402
from engine import FileResult, LineHit  # noqa: E402

_app = QApplication.instance() or QApplication(sys.argv[:1])
ON_CI = bool(os.environ.get("CI"))
MAX_STALL_MS = 250          # generous bound for the longest event-loop stall during a big search
BIG_FILES = int(os.environ.get("SIFT_TEST_FILES", "6000"))


def pump(seconds=0.0, cond=None, timeout=30.0):
    """Run the event loop for `seconds`, or until `cond()` (at most `timeout`)."""
    end = time.perf_counter() + (seconds if cond is None else timeout)
    while time.perf_counter() < end:
        _app.processEvents()
        if cond is not None and cond():
            return True
        time.sleep(0.002)
    return cond is None


def window(tmp, folder=""):
    qs = QSettings(os.path.join(tmp, "s.ini"), QSettings.Format.IniFormat)
    gui.save_cache_settings(qs, dict(gui.cache_defaults(), cache_dir=os.path.join(tmp, "cache")))
    w = gui.MainWindow(folder or None, settings=qs)
    w.RESUME_DELAY_MS = 50
    return w


def recording(w):
    """Replace cache.open_folder by a recorder that still calls through."""
    calls = []
    real = w.cache.open_folder

    def rec(root, opts, max_files=None):
        calls.append(root)
        real(root, opts, max_files)
    w.cache.open_folder = rec
    return calls


def make_files(root, n, sub=20, text="def f(self):\n    return self.value + 1  # hello\n" * 6):
    for i in range(n):
        d = os.path.join(root, f"d{i % sub}")
        os.makedirs(d, exist_ok=True)
        with open(os.path.join(d, f"f{i}.py"), "w") as f:
            f.write(text)


class Probe:
    """QTimer firing every 10 ms; records how late each tick is."""

    def __init__(self):
        self.timer = QTimer()
        self.timer.setInterval(10)
        self.timer.timeout.connect(self._tick)
        self.late = []
        self.last = 0.0

    def start(self):
        self.late = []
        self.last = time.perf_counter()
        self.timer.start()

    def _tick(self):
        now = time.perf_counter()
        self.late.append(max(0.0, now - self.last - 0.010) * 1000)
        self.last = now

    def stop(self):
        self.timer.stop()

    @property
    def max_ms(self):
        return max(self.late, default=0.0)


# --------------------------------------------------------------------------- #
# What is (not) preloaded
# --------------------------------------------------------------------------- #

def test_broad_folders():
    assert gui.is_broad_folder(os.path.abspath(os.sep))
    assert gui.is_broad_folder(os.path.expanduser("~"))
    with tempfile.TemporaryDirectory() as tmp:
        assert not gui.is_broad_folder(tmp)


def test_roots_are_not_preloaded():
    with tempfile.TemporaryDirectory() as tmp:
        w = window(tmp)
        try:
            calls = recording(w)
            for broad in (os.path.abspath(os.sep), os.path.expanduser("~")):
                w.folder.setText(broad)
                w._preload_now()
                pump(0.3)
                assert calls == [], (broad, calls)
                assert "Not preloaded" in w.cache_label.text(), w.cache_label.text()
        finally:
            w.close()


def test_typing_a_path_does_not_preload_intermediate_folders():
    with tempfile.TemporaryDirectory() as tmp:
        tree = os.path.join(tmp, "a", "b", "c")
        make_files(tree, 5, sub=1)
        w = window(tmp)
        try:
            calls = recording(w)
            w.preload_timer.setInterval(20)
            for i in range(1, len(tree) + 1):           # type the path; pause at every separator
                w.folder.setText(tree[:i])
                pump(0.06 if tree[i - 1] == os.sep else 0.0)
            pump(0.5)                                   # ... and a long pause at the end
            assert calls == [], calls                   # typing alone never preloads
            w.folder.editingFinished.emit()             # Enter / focus lost
            assert pump(cond=lambda: calls, timeout=5), "preload did not start when editing finished"
            assert [os.path.normcase(c) for c in calls] == [os.path.normcase(tree)], calls
            w.folder.editingFinished.emit()             # the same folder again: no restart
            pump(0.2)
            assert len(calls) == 1, calls
        finally:
            w.close()


def test_too_many_files_are_not_preloaded():
    with tempfile.TemporaryDirectory() as tmp:
        tree = os.path.join(tmp, "t")
        make_files(tree, 40)
        w = window(tmp)
        try:
            calls = recording(w)
            w.max_preload_files = 10
            w.folder.setText(tree)
            w._preload_now()
            assert pump(cond=lambda: "Not preloaded" in w.cache_label.text(), timeout=10), w.cache_label.text()
            st = w.cache.status()
            assert st.skipped_too_many and st.state == "ready" and st.files == 0, st   # the cache's walk gave up
            assert w.cache_label.text() != "" and "10" in w.cache_label.text()
            w.max_preload_files = 1000
            w._preload_now()
            assert pump(cond=lambda: w.cache.status().files == 40, timeout=10)
            assert w.cache.wait_idle(30)
            assert w.cache.status().files == 40 and not w.cache.status().skipped_too_many
            assert len(calls) == 2
        finally:
            w.close()


def test_pausing_a_preload_does_not_leave_caching_shown():
    with tempfile.TemporaryDirectory() as tmp:
        tree = os.path.join(tmp, "t")
        make_files(tree, 3000, sub=30)
        w = window(tmp)
        try:
            w.folder.setText(tree)
            w._preload_now()
            assert w.cache.status().state == "loading"
            w._pause_preload()
            assert pump(cond=lambda: w.cache.status().state != "loading", timeout=30)
            w._poll_cache()
            assert "Caching" not in w.cache_label.text(), w.cache_label.text()
            assert w._preload_paused
        finally:
            w.close()


# --------------------------------------------------------------------------- #
# The drain
# --------------------------------------------------------------------------- #

def _results(n):
    return [FileResult(f"/x/dir{i % 50}/file{i}.py", [LineHit(1, 1, "hit", [(0, 3)])], 1) for i in range(n)]


def _fake_search(n, finish=True):
    q = queue.SimpleQueue()
    for r in _results(n):
        q.put(r)
    if finish:
        q.put(None)
    return SimpleNamespace(results=q, stats=engine.SearchStats(), done=threading.Event(), elapsed=0.0,
                           cancel=lambda: None)


def test_drain_respects_its_time_slice():
    with tempfile.TemporaryDirectory() as tmp:
        w = window(tmp)
        try:
            w.model.reset("/x")
            w.search = _fake_search(20000, finish=False)
            w.DRAIN_BUDGET = 0.0                        # no budget: exactly one chunk per call
            w._drain()
            assert w.search.results.qsize() == 20000 - w.DRAIN_CHUNK, w.search.results.qsize()
            assert len(w.model.files) == w.DRAIN_CHUNK
            w.DRAIN_BUDGET = 0.008                      # a real budget: bounded calls, several of them
            calls, worst = 0, 0.0
            while w.search.results.qsize() and calls < 5000:
                t = time.perf_counter()
                w._drain()
                worst = max(worst, time.perf_counter() - t)
                calls += 1
            assert len(w.model.files) == 20000
            assert calls > 1
            if not ON_CI:
                assert worst < 0.1, f"one _drain took {worst * 1000:.0f} ms (budget 8 ms)"
        finally:
            w.search = None
            w.close()


def test_drain_finishes_and_publishes_everything():
    with tempfile.TemporaryDirectory() as tmp:
        w = window(tmp)
        try:
            w.model.reset("/x")
            s = w.search = _fake_search(8000)
            s.done.set()
            for _ in range(500):
                w._drain()
                if s.results.empty():
                    break
            assert w.model.rowCount() == 8000 == len(w.model.files)     # nothing left unpublished
            assert "8,000" in w.summary.text(), w.summary.text()
        finally:
            w.search = None
            w.close()


def test_big_lists_are_published_in_steps():
    with tempfile.TemporaryDirectory() as tmp:
        w = window(tmp)
        try:
            w.model.reset("/x")
            w.model.append(_results(30000))
            w._published_at = time.perf_counter()
            w.model.add_pending(_results(100))
            w._publish()                                # too soon after refreshing a big list
            assert w.model.rowCount() == 30000 and len(w.model.files) == 30100
            w._publish(force=True)
            assert w.model.rowCount() == 30100
        finally:
            w.close()


def test_uniform_row_heights():
    with tempfile.TemporaryDirectory() as tmp:
        w = window(tmp)
        try:
            assert w.view.uniformRowHeights()           # the view must not ask the delegate about every row
        finally:
            w.close()


# --------------------------------------------------------------------------- #
# Event loop latency during a big search
# --------------------------------------------------------------------------- #

def test_event_loop_stall_during_big_search():
    with tempfile.TemporaryDirectory() as tmp:
        tree = os.path.join(tmp, "big")
        make_files(tree, BIG_FILES, sub=60)
        w = window(tmp)
        probe = Probe()
        try:
            w.folder.setText(tree)
            w._preload_now()
            assert pump(cond=lambda: w.cache.status().state == "ready", timeout=60)
            worst = {}
            for q in ("self", "e"):
                w.query.setText(q)
                probe.start()
                w.start_search()
                assert pump(cond=lambda: w.search.done.is_set() and not w.pump.isActive(), timeout=60)
                pump(0.2)
                probe.stop()
                assert w.model.rowCount() == BIG_FILES, (q, w.model.rowCount())
                worst[q] = probe.max_ms
                probe.start()                           # scroll and select through the results
                n = w.model.rowCount()
                for i in range(0, n, max(1, n // 40)):
                    idx = w.model.index(i, 0)
                    w.view.scrollTo(idx)
                    w.view.setCurrentIndex(idx)
                    _app.processEvents()
                pump(0.1)
                probe.stop()
                worst[q + " scroll"] = probe.max_ms
            print("   max event-loop stall (ms):", {k: round(v) for k, v in worst.items()})
            if not ON_CI:
                for k, v in worst.items():
                    assert v < MAX_STALL_MS, f"event loop stalled {v:.0f} ms during {k!r}: {worst}"
        finally:
            w.close()


if __name__ == "__main__":
    failed = 0
    for name, fn in sorted(globals().items()):
        if name.startswith("test_") and callable(fn):
            try:
                fn()
                print("ok  ", name, flush=True)
            except Exception:
                import traceback
                failed += 1
                print("FAIL", name, flush=True)
                traceback.print_exc()
    sys.exit(1 if failed else 0)
