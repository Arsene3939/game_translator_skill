"""Offline replica of BlueArchiveDetector.DetectChoiceBars for debugging a screenshot.
Usage: python tools/sim_choices.py <png> [weak_cov]
Prints every candidate band and why it was kept or dropped."""
import sys
from PIL import Image

im = Image.open(sys.argv[1]).convert('RGB')
weak = float(sys.argv[2]) if len(sys.argv) > 2 else 0.30
W, H = im.size
px = im.load()
L = lambda p: (p[0] * 77 + p[1] * 150 + p[2] * 29) >> 8
light = lambda p: L(p) >= 205 and max(p) - min(p) <= 35

y0, y1 = int(H * 0.22), int(H * 0.72)
cx0, cx1 = int(W * .3), int(W * .7)
step = max(2, (cx1 - cx0) // 100)
cov = []
for y in range(y0, y1):
    c = t = 0
    for x in range(cx0, cx1, step):
        t += 1
        c += light(px[x, y])
    cov.append(c / t)
minH = max(14, round(H * 0.028))
maxH = max(minH + 10, round(H * 0.095))
tol = max(3, H // 260)
sl, sr = int(W * 0.16), int(W * 0.84)


def edge(ya, yb, from_left):
    st = max(2, W // 640)
    rng = range(sl, sr, st) if from_left else range(sr - 1, sl - 1, -st)
    run = 0
    for x in rng:
        if light(px[x, ya]) or light(px[x, yb]):
            run += 1
            if run >= 3:
                return x - (st if from_left else -st) * 2
        else:
            run = 0
    return sr if from_left else sl


def dark(xa, ya, xb, yb):
    n = 0
    sx = max(1, (xb - xa) // 160)
    sy = max(1, (yb - ya) // 24)
    for y in range(ya, yb, sy):
        for x in range(xa, xb, sx):
            n += L(px[x, y]) < 145
    return n


print(W, H, 'minH', minH, 'maxH', maxH)
i, n = 0, len(cov)
while i < n:
    if cov[i] < 0.65:
        i += 1
        continue
    s = i
    gap = 0
    ls = i
    while i < n:
        if cov[i] >= 0.65:
            gap = 0
            ls = i
            i += 1
        elif cov[i] >= weak:
            gap = 0
            i += 1
        else:
            gap += 1
            if gap > tol:
                break
            i += 1
    e = ls + 1
    i = max(i, e)
    bh = e - s
    top = y0 + s
    if not (minH <= bh <= maxH):
        print('band', top, bh, 'DROP height')
        continue
    p1 = top + max(2, bh // 5)
    p2 = top + bh - max(2, bh // 5)
    lx = edge(p1, p2, True)
    rx = edge(p1, p2, False)
    bw = rx - lx
    d = dark(lx + bw // 12, top + bh // 6, rx - bw // 12, top + bh - bh // 6)
    need = max(12, bw * bh // 9000)
    print('band', top, bh, 'lx', lx, 'rx', rx, 'bw', bw, 'center_off', abs((lx + rx) // 2 - W // 2),
          'dark', d, 'need', need, 'OK' if d >= need else 'DROP dark')
