"""Regenerate the installer wizard bitmaps in installer/ (NSIS needs 24-bit BMP)."""

import os
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(HERE)
sys.path.insert(0, ROOT)

from PySide6.QtCore import QRectF, Qt  # noqa: E402
from PySide6.QtGui import QColor, QFont, QGuiApplication, QImage, QPainter  # noqa: E402

from gui import make_icon  # noqa: E402


def to_bmp(img: QImage, path: str):
    # 24-bit BMP: Qt writes 32-bit for ARGB images, which older NSIS UIs reject.
    img.convertToFormat(QImage.Format.Format_RGB888).save(path, "BMP")


def wizard(path, scale=1):
    w, h = 164 * scale, 314 * scale
    img = QImage(w, h, QImage.Format.Format_RGB32)
    img.fill(QColor("#21252b"))
    p = QPainter(img)
    p.setRenderHint(QPainter.RenderHint.Antialiasing)
    # faint "code lines" texture
    p.setPen(Qt.PenStyle.NoPen)
    cols = ["#2c313a", "#2c313a", "#323842", "#2c313a"]
    widths = [70, 104, 52, 88, 120, 64, 96, 40, 110, 76, 58, 92]
    for i, lw in enumerate(widths):
        y = (172 + i * 11) * scale
        if y > h - 12 * scale:
            break
        indent = (i % 3) * 10 * scale
        p.setBrush(QColor(cols[i % len(cols)]))
        p.drawRoundedRect(QRectF(18 * scale + indent, y, lw * scale * 0.9, 4 * scale), 2 * scale, 2 * scale)
    icon = make_icon(88 * scale)
    p.drawPixmap(int((w - icon.width()) / 2), int(44 * scale), icon)
    f = QFont("Segoe UI")
    f.setPixelSize(22 * scale)
    f.setWeight(QFont.Weight.DemiBold)
    p.setFont(f)
    p.setPen(QColor("#d7dae0"))
    p.drawText(QRectF(0, 140 * scale, w, 30 * scale), Qt.AlignmentFlag.AlignHCenter, "Sift")
    p.end()
    to_bmp(img, path)


def header(path, scale=1):
    w, h = 150 * scale, 57 * scale
    img = QImage(w, h, QImage.Format.Format_RGB32)
    img.fill(QColor("#ffffff"))
    p = QPainter(img)
    p.setRenderHint(QPainter.RenderHint.Antialiasing)
    icon = make_icon(40 * scale)
    p.drawPixmap(w - icon.width() - 10 * scale, (h - icon.height()) // 2, icon)
    p.end()
    to_bmp(img, path)


if __name__ == "__main__":
    app = QGuiApplication(sys.argv[:1])
    assert app is not None
    out = os.path.join(ROOT, "installer")
    wizard(os.path.join(out, "wizard.bmp"))
    header(os.path.join(out, "header.bmp"))
    print("wrote installer/wizard.bmp, installer/header.bmp")
