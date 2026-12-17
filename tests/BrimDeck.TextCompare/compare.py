"""Compare complete probe rows at the integer alignments used by probe_scale.py.

Usage: python compare.py WEBVIEW_MATRIX RASTER_MATRIX report.csv
Both trees use the directory names produced by Probe.RenderMatrix.
"""
import csv
import sys
from pathlib import Path

import numpy as np
from PIL import Image


def pixels(path, ground):
    rgba = np.asarray(Image.open(path).convert("RGBA"), dtype=np.float32)
    alpha = rgba[:, :, 3:] / 255
    return rgba[:, :, :3] * alpha + ground * (1 - alpha)


def compare(browser, raster, ground):
    # Trim only background beyond every permitted translation. Pad both rows so no
    # ink is lost along the row or image boundary when checking the translated ink.
    ink = (abs(browser - ground).max(2) > 8) | (abs(raster - ground).max(2) > 8)
    ys, xs = np.nonzero(ink)
    if not len(xs):
        raise ValueError("Empty text sample")
    bounds = np.s_[max(0, ys.min()-4):ys.max()+5, max(0, xs.min()-4):xs.max()+5]
    browser = browser[bounds] - ground
    raster = raster[bounds] - ground
    browser = np.pad(browser, ((4, 4), (4, 4), (0, 0)))
    raster = np.pad(raster, ((8, 8), (8, 8), (0, 0)))
    h, w = browser.shape[:2]
    browser_ink = abs(browser).max(2) > 8
    raster_ink = abs(raster).max(2) > 8
    best = None
    for dy in range(-4, 5):
        for dx in range(-4, 5):
            section = np.s_[4-dy:4-dy+h, 4-dx:4-dx+w]
            diff = abs(browser - raster[section])[browser_ink | raster_ink[section]]
            mean = float(diff.mean())
            if best is None or mean < best[0]:
                best = mean, float(diff.max()), int((diff.max(1) > 32).sum()), dx, dy
    return best


def main(web, ours, output):
    with output.open("w", newline="", encoding="utf-8") as file:
        report = csv.writer(file)
        report.writerow("font scale theme surface row weight mean max pixels32 dx dy".split())
        for scale in ("1", "1.25", "1.5", "1.75", "2", "2.25", "2.5", "3"):
            for font in ("default", "DengXian", "Noto Sans SC", "SimHei", "KaiTi", "Microsoft JhengHei", "SimSun"):
                for light in (False, True):
                    name = f"{font}-{scale}-probe" + ("-light" if light else "")
                    ground = np.array([250, 250, 252] if light else [0, 0, 0], dtype=np.float32)
                    for lcd in (False, True):
                        suffix = "-solid.png" if lcd else ".png"
                        b = pixels(web / name / ("browser" + suffix), ground)
                        w = pixels(ours / name / ("browser-way" + suffix), ground)
                        height = round(40 * float(scale))
                        # WebView2 can add a bottom device-pixel strip at fractional window sizes.
                        # Only discard it after proving the strip is entirely background.
                        assert b.shape[1:] == w.shape[1:] and len(w) == (8 if light else 6) * height
                        assert len(b) >= len(w) and not (abs(b[len(w):] - ground) > 2).any()
                        b = b[:len(w)]
                        for i in range(len(b) // height):
                            row = slice(i * height, (i + 1) * height)
                            report.writerow([font, scale, "light" if light else "dark", "solid" if lcd else "transparent", i,
                                             "regular" if i in (2, 4, 5, 6) else "semibold", *compare(b[row], w[row], ground)])
                    file.flush()


if __name__ == "__main__":
    main(*map(Path, sys.argv[1:]))
