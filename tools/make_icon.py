"""Regenerate assets/sift.ico from the icon drawn in gui.make_icon()."""

import os
import struct
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.dirname(HERE))

from PySide6.QtCore import QBuffer, QByteArray, QIODevice  # noqa: E402
from PySide6.QtGui import QGuiApplication  # noqa: E402

from gui import make_icon  # noqa: E402


def main(out=os.path.join(os.path.dirname(HERE), "assets", "sift.ico")):
    app = QGuiApplication.instance() or QGuiApplication(sys.argv[:1])
    assert app is not None  # must stay alive while drawing
    sizes = (16, 20, 24, 32, 40, 48, 64, 128, 256)
    images = []
    for s in sizes:
        ba = QByteArray()
        buf = QBuffer(ba)
        buf.open(QIODevice.OpenModeFlag.WriteOnly)
        make_icon(s).save(buf, "PNG")
        images.append(bytes(ba))
    # ICO container with PNG-compressed entries (supported since Vista).
    header = struct.pack("<HHH", 0, 1, len(sizes))
    offset = 6 + 16 * len(sizes)
    entries, blobs = b"", b""
    for s, data in zip(sizes, images):
        dim = 0 if s >= 256 else s
        entries += struct.pack("<BBBBHHII", dim, dim, 0, 0, 1, 32, len(data), offset + len(blobs))
        blobs += data
    with open(out, "wb") as fh:
        fh.write(header + entries + blobs)
    print("wrote", out)


if __name__ == "__main__":
    main(*sys.argv[1:])
