"""Cache settings + GUI wiring tests. Run:  QT_QPA_PLATFORM=offscreen python tests/test_settings.py  (or pytest)"""

import os
import subprocess
import sys
import tempfile
import time

os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")
ROOT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..")
sys.path.insert(0, ROOT)

from PySide6.QtCore import QSettings  # noqa: E402
from PySide6.QtWidgets import QApplication  # noqa: E402

import gui  # noqa: E402
from cache import MB, FileCache, default_cache_dir  # noqa: E402

_app = QApplication.instance() or QApplication(sys.argv[:1])


def ini(tmp):
    return QSettings(os.path.join(tmp, "s.ini"), QSettings.Format.IniFormat)


def make_tree(root, n=12):
    os.makedirs(os.path.join(root, "src"), exist_ok=True)
    for i in range(n):
        with open(os.path.join(root, "src", f"f{i}.py"), "w") as f:
            f.write(f"def hello_{i}():\n    return 'hello world {i}'\n" * 20)


def test_defaults():
    with tempfile.TemporaryDirectory() as tmp:
        d = gui.load_cache_settings(ini(tmp))
    assert d == {"enabled": True, "preload": True, "memory_mb": 2048, "persist": True,
                 "cache_dir": default_cache_dir(), "disk_mb": 1024, "level": 6, "workers": 0}, d


def test_round_trip():
    with tempfile.TemporaryDirectory() as tmp:
        want = {"enabled": False, "preload": False, "memory_mb": 512, "persist": False,
                "cache_dir": os.path.join(tmp, "c"), "disk_mb": 64, "level": 3, "workers": 2}
        gui.save_cache_settings(ini(tmp), want)
        assert gui.load_cache_settings(ini(tmp)) == want


def test_clamping():
    n = gui.normalize_cache_settings
    d = n({"memory_mb": 1, "disk_mb": 10**12, "level": 99, "enabled": "false", "preload": "garbage",
           "cache_dir": "   "})
    assert d["memory_mb"] == 64 and d["disk_mb"] == 1048576 and d["level"] == 9
    assert d["enabled"] is False and d["preload"] is True and d["cache_dir"] == default_cache_dir()
    d = n({"memory_mb": "abc", "level": "0", "disk_mb": None})
    assert d["memory_mb"] == 2048 and d["level"] == 1 and d["disk_mb"] == 1024
    assert n({"memory_mb": 99999})["memory_mb"] == 65536
    assert n({"workers": -5})["workers"] == 0
    assert n({"workers": 10**6})["workers"] == gui.max_workers()
    assert n({"workers": "x"})["workers"] == 0


def test_workers_key_and_dialog():
    with tempfile.TemporaryDirectory() as tmp:
        qs = ini(tmp)
        gui.save_cache_settings(qs, dict(gui.cache_defaults(), workers=1))
        assert str(qs.value("search/workers")) == "1"
        cache = FileCache(cache_dir=os.path.join(tmp, "a"))
        try:
            dlg = gui.CacheSettingsDialog(None, cache, gui.cache_defaults())
            assert dlg.workers.value() == 0 and dlg.workers.text().startswith("Auto (")
            dlg.workers.setValue(1)
            assert dlg.values()["workers"] == 1
        finally:
            cache.close()


def test_dialog_applies_values():
    with tempfile.TemporaryDirectory() as tmp:
        cache = FileCache(cache_dir=os.path.join(tmp, "a"))
        try:
            dlg = gui.CacheSettingsDialog(None, cache, gui.cache_defaults())
            assert dlg.memory.value() == 2048 and dlg.level.value() == 6 and "on disk" in dlg.usage.text()
            dlg.memory.setValue(256)
            dlg.disk.setValue(100)
            dlg.level.setValue(2)
            dlg.dir.setText(os.path.join(tmp, "b"))
            dlg.preload.setChecked(False)
            v = dlg.values()
            assert v["memory_mb"] == 256 and v["disk_mb"] == 100 and v["level"] == 2 and v["preload"] is False
            cache.configure(**gui.cache_kwargs(v))
            assert cache.memory_limit == 256 * MB and cache.disk_limit == 100 * MB
            assert cache.level == 2 and cache.cache_dir == os.path.join(tmp, "b")
            dlg.reset_btn.click()
            assert dlg.dir.text() == default_cache_dir()
            dlg.enabled.setChecked(False)
            assert not dlg.memory.isEnabled()
        finally:
            cache.close()


def _window(tmp, folder):
    qs = ini(tmp)
    gui.save_cache_settings(qs, dict(gui.cache_defaults(), cache_dir=os.path.join(tmp, "cache")))
    return gui.MainWindow(folder, settings=qs)


def test_mainwindow_preloads_and_searches():
    with tempfile.TemporaryDirectory() as tmp:
        tree = os.path.join(tmp, "tree")
        make_tree(tree)
        w = _window(tmp, tree)
        try:
            assert w.cache.wait_idle(30)
            st = w.cache.status()
            assert st.files >= 12, st
            w._poll_cache()
            assert "Cached" in w.cache_label.text(), w.cache_label.text()
            w.query.setText("hello")
            w.start_search()
            deadline = time.time() + 30
            while not w.search.done.is_set() and time.time() < deadline:
                _app.processEvents()
                time.sleep(0.01)
            for _ in range(20):
                _app.processEvents()
                time.sleep(0.01)
            assert w.search.stats.files_cached > 0, w.search.stats
            assert "from memory" in w.status.text(), w.status.text()
            # applying new settings re-triggers preload; disabling clears the label
            w.apply_cache_settings(dict(w.cache_settings, enabled=False))
            assert w.cache_label.text() == ""
            assert gui.load_cache_settings(w.settings)["enabled"] is False
        finally:
            w.close()


def test_cli_cache_twice():
    with tempfile.TemporaryDirectory() as tmp:
        tree, cdir = os.path.join(tmp, "tree"), os.path.join(tmp, "cache")
        make_tree(tree)
        outs = []
        for _ in range(2):
            p = subprocess.run([sys.executable, os.path.join(ROOT, "sift.py"), "--cli", tree, "hello",
                                "--cache", "--cache-dir", cdir],
                               capture_output=True, text=True, timeout=120)
            assert p.returncode == 0, p.stderr
            outs.append(p.stderr)
        import re
        for o in outs:
            m = re.search(r"(\d+) from memory", o)
            assert m and int(m.group(1)) > 0, o
        assert any(f.endswith(".siftcache") for f in os.listdir(cdir))


if __name__ == "__main__":
    failed = 0
    for name, fn in sorted(globals().items()):
        if name.startswith("test_") and callable(fn):
            try:
                fn()
                print("ok  ", name)
            except Exception:
                import traceback
                failed += 1
                print("FAIL", name)
                traceback.print_exc()
    sys.exit(1 if failed else 0)
