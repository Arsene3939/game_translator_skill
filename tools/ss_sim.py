"""Lightweight Python replica of StellaSoraDetector (src/Detectors.StellaSora.cs) for tuning thresholds.
Usage: python tools/ss_sim.py <png> [<png> ...]      (any 16:9 size; coordinates are relative)
Prints every gate feature value, the layout (box / cinema / center / none; the 'cg' layout is C#-only) and every
choice-band candidate with the reason it was kept ('OK') or dropped.
The authoritative offline check is tools/ss_detect.ps1 (compiles the real C# detector + Windows OCR)."""
import sys
import numpy as np
from PIL import Image

# --- defaults mirror detector_config in games/stella_sora/profile.json ---
CFG = dict(
    btn_q=(0.8906, 0.0451, 0.9172, 0.0938), btn_x=(0.9406, 0.0451, 0.9672, 0.0938), btn_min_light=0.45, btn_min_navy=0.12, dim_min_body=0.40, dim_min_icon=0.12,
    box_top=(0.43, 0.7535, 0.82, 0.7675), box_bot=(0.39, 0.948, 0.80, 0.964), box_min_light=0.85,
    tab_a=(0.203, 0.7265, 0.387, 0.736), tab_b=(0.203, 0.7725, 0.387, 0.778), tab_min_light=0.85,
    portrait=(0.168, 0.833, 0.32, 0.958), portrait_min_sat=0.12,
    pin=(0.8125, 0.889, 0.84, 0.952), pin_min_px=0.004,
    cine_bottom=(0.0, 0.986, 1.0, 0.998), cine_top=(0.0, 0.882, 1.0, 0.896), cine_min_dark=0.97,
    cine_text=(0.20, 0.90, 0.80, 0.975),
    choice_center=dict(search=(0.15, 0.15, 0.85, 0.74), core=(0.42, 0.58), max_center_off=0.06, text_left=0.0),
    choice_right=dict(search=(0.45, 0.15, 0.995, 0.74), core=(0.80, 0.92), right_edge=0.969, max_edge_off=0.03, text_left=0.09),
    choice_min_luma=185, choice_max_sat=45,
    choice_row_strong=0.65, choice_row_weak=0.30, choice_min_h=0.045, choice_max_h=0.095,
    choice_min_w=0.22, choice_max_w=0.70, choice_max_center_off=0.08, choice_min_contrast=50,
    center=(0.03, 0.29, 0.97, 0.71), center_max_busy=0.015, center_min_text=0.003, center_max_text=0.20, center_min_row_conc=0.70,
)


def px(r, W, H):
    return int(round(r[0] * W)), int(round(r[1] * H)), int(round(r[2] * W)), int(round(r[3] * H))


def analyze(path, cfg=CFG):
    im = Image.open(path).convert('RGB')
    a = np.asarray(im).astype(int)
    H, W = a.shape[:2]
    L = (a[..., 0] * 77 + a[..., 1] * 150 + a[..., 2] * 29) >> 8
    S = a.max(2) - a.min(2)

    def reg(name):
        x0, y0, x1, y1 = px(cfg[name], W, H)
        return slice(y0, y1), slice(x0, x1)

    def light(name):
        ys, xs = reg(name)
        return float(((L[ys, xs] >= 190) & (S[ys, xs] < 45)).mean())

    out = {}
    # story-player gate: the two round buttons top-right (Q = toolbar toggle, X) are always shown during story
    story = True
    for b in ('btn_q', 'btn_x'):
        ys, xs = reg(b)
        lt = light(b)
        nv = float(((a[ys, xs, 2] - a[ys, xs, 0] > 40) & (L[ys, xs] < 150)).mean())
        out[b] = '%.2f/%.2f' % (lt, nv)
        story = story and lt >= cfg['btn_min_light'] and nv >= cfg['btn_min_navy']
    out['story_ui'] = story
    out['box'] = min(light('box_top'), light('box_bot'))
    ys, xs = reg('pin')
    out['pin'] = float(((a[ys, xs, 1] > 150) & (a[ys, xs, 2] > 150) & (a[ys, xs, 0] < 90)).mean())
    out['tab'] = min(light('tab_a'), light('tab_b'))
    ys, xs = reg('portrait')
    out['portrait'] = float((S[ys, xs] > 60).mean())
    ys, xs = reg('cine_bottom'); cb = float((L[ys, xs] < 25).mean())
    ys, xs = reg('cine_top'); ct = float((L[ys, xs] < 25).mean())
    ys, xs = reg('cine_text'); cine_txt = float((L[ys, xs] > 170).mean())
    ys, xs = reg('center')
    # sample every 4th pixel; text = near-black glyphs on a light vignette, or white/red glyphs on black
    st = max(1, int(round(W / 640.0)))
    c = L[ys, xs][::st, ::st]; rr = a[ys, xs, 0][::st, ::st]
    med = float(np.median(c))
    txt = (c < 70) if med >= 100 else ((c > 110) | (rr > 150))
    ctr_txt = float(txt.mean())
    rowc = txt.sum(1)
    ctr_rows = float(rowc[rowc >= max(3, txt.shape[1] // 100)].sum() / max(1, txt.sum()))
    near = txt.copy()
    for d in (-2, -1, 1, 2):
        near |= np.roll(txt, d, 0)
        near |= np.roll(txt, d, 1)
    # 'busy' = strong horizontal edges away from glyphs: ~0.002 on the plain narration backdrop, >0.02 on scene art
    ctr_busy = float(((np.abs(c[:, 1:] - c[:, :-1]) > 18) & ~near[:, 1:]).mean())
    out.update(cine_dark=min(cb, ct), cine_txt=cine_txt, ctr_med=med, ctr_txt=ctr_txt, ctr_busy=ctr_busy, ctr_rows=ctr_rows)

    layout = 'none'
    if story:
        if out['box'] >= cfg['box_min_light']:
            layout = 'box'
        elif min(cb, ct) >= cfg['cine_min_dark'] and cine_txt >= 0.004:
            layout = 'cinema'
        elif cfg['center_min_text'] <= ctr_txt <= cfg['center_max_text'] and ctr_busy <= cfg['center_max_busy'] and ctr_rows >= cfg['center_min_row_conc']:
            layout = 'center'
    out['layout'] = layout
    # choice overlay gate: the whole screen is dimmed, so the Q button body turns mid-grey (~120) with a dark icon
    ys, xs = reg('btn_q')
    q = L[ys, xs]
    body = float(((q >= 90) & (q <= 150) & (S[ys, xs] < 30)).mean()); icon = float((q < 60).mean())
    out['dim_q'] = '%.2f/%.2f' % (body, icon)
    gate = body >= cfg['dim_min_body'] and icon >= cfg['dim_min_icon']
    out['choice_gate'] = gate
    out['choices'] = [c if (gate or c[5] != 'OK') else c[:5] + ('no dim gate',) for c in find_choices(a, L, S, W, H, cfg)]
    return out


def find_choices(a, L, S, W, H, cfg):
    """Two choice styles, same pill size/height, different horizontal anchor:
       center: plain light pill centred on screen;  right: speech-bubble pill (chat icon at left) hugging the right edge.
       Both sit on a dimmed backdrop. Returns [(x0, y0, x1, y1, style, why)]."""
    out = []
    for style in ('center', 'right'):
        out += _bars(a, L, S, W, H, cfg, style)
    return out


def _bars(a, L, S, W, H, cfg, style):
    p = cfg['choice_' + style]
    x0, y0, x1, y1 = px(p['search'], W, H)
    cx0, cx1 = int(W * p['core'][0]), int(W * p['core'][1])
    lightm = (L >= cfg['choice_min_luma']) & (S <= cfg['choice_max_sat'])
    cov = lightm[y0:y1, cx0:cx1:2].mean(1)
    strong = cov >= cfg['choice_row_strong']; weak = cov >= cfg['choice_row_weak']
    res = []
    i = 0; n = len(cov); gapmax = max(3, H // 260)
    minh, maxh = H * cfg['choice_min_h'], H * cfg['choice_max_h']
    while i < n:
        if not strong[i]:
            i += 1; continue
        st = i; last = i; gap = 0
        while i < n:
            if strong[i]: last = i; gap = 0
            elif weak[i]: gap = 0
            else:
                gap += 1
                if gap > gapmax: break
            i += 1
        top, bot = y0 + st, y0 + last + 1; bh = bot - top
        if not (minh <= bh <= maxh):
            res.append((cx0, top, cx1, bot, style, 'height %d' % bh)); continue
        # horizontal extent on two text-free rows near the top/bottom edge (allow short gaps)
        rows = [top + max(2, bh // 8), bot - 1 - max(2, bh // 8)]
        m = lightm[rows[0], :] | lightm[rows[1], :]
        gapx = max(4, W // 400)
        l = (cx0 + cx1) // 2; miss = 0
        while l > x0 and miss <= gapx:
            miss = 0 if m[l - 1] else miss + 1; l -= 1
        l += miss
        r = (cx0 + cx1) // 2; miss = 0
        while r < x1 - 1 and miss <= gapx:
            miss = 0 if m[r + 1] else miss + 1; r += 1
        r -= miss
        bw = r - l
        pad = max(6, bh // 6)
        above = L[max(0, top - pad), l:r].mean(); below = L[min(H - 1, bot + pad), l:r].mean()
        tx0 = l + int(bw * p['text_left']); tx1 = r - bw // 20
        inner = L[top + bh // 4: bot - bh // 4, tx0:tx1]
        dark = (inner < 120).mean()
        barL = L[rows[0], l:r].mean()
        why = 'OK'
        if not (W * cfg['choice_min_w'] <= bw <= W * cfg['choice_max_w']): why = 'width %d' % bw
        elif style == 'center' and abs((l + r) / 2 - W / 2) > W * p['max_center_off']: why = 'off-center'
        elif style == 'right' and abs(r - W * p['right_edge']) > W * p['max_edge_off']: why = 'right edge %d' % r
        elif dark < 0.01: why = 'no text'
        elif barL - max(above, below) < cfg['choice_min_contrast']:
            why = 'no dim backdrop (bar %.0f above %.0f below %.0f)' % (barL, above, below)
        res.append((tx0 if why == 'OK' else l, top, r, bot, style, why))
    return res


if __name__ == '__main__':
    for p in sys.argv[1:]:
        o = analyze(p)
        print(f"{p}: {o['layout']:6s} " + ' '.join(f"{k}={v:.3f}" if isinstance(v, float) else f"{k}={v}" for k, v in o.items() if k not in ('layout', 'choices')))
        for c in o['choices']:
            print('    choice-band', c)
