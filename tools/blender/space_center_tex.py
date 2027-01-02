"""Procedural albedo textures for the TSP Space Center model (`tools/blender/space_center.py`).

numpy only (plus Blender's FONT tessellation for stencilled lettering), written as PNG into
`data/models/space-center/` next to the glTF files (GLTF_SEPARATE).  The model re-uses the VAB
interior tiling sets (metal / wall / flag) through relative URIs, so this module only adds:

  sc_concrete.png   1024x1024  tiling 8 m x 8 m neutral cast-concrete slabs (tinted per material)
  sc_road.png        512x1024  tiling 16.4 m wide x 24 m long two-lane asphalt road incl. shoulders
  sc_runway.png     4096x 512  unique 1500 m x 45 m runway strip: asphalt, edge/centre lines, threshold
                               bars, touchdown-zone marks, aiming points, "09" / "27", rubber skid
  sc_pad.png        1024x1024  unique 170 m x 170 m launch-pad deck: soot-scorched concrete, trench
                               hazard stripes, safety box, "LAUNCH PAD" / "KEEP CLEAR"
  sc_forecourt.png  2048x1536  unique 236 m x 181 m VAB forecourt slab: slab joints, yellow hazard
                               border, landing target ring/crosshair, lane + arrows, "TSP SPACE CENTER"

Row 0 of every PNG is v = 1 (north / +Y in Blender).  All colours are display-referred sRGB like
the VAB floor map; tiling concrete is neutral light grey so material `tint` factors can darken it.

Run inside Blender (live session via MCP or headless):

    import space_center_tex as st; st.build_all()
"""

import math
import os

import numpy as np

import vab_interior_tex as vt

_HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = vt.ROOT
DEFAULT_TEX_DIR = os.path.join(ROOT, "data", "models", "space-center")

FONT_BOLD = r"C:\Windows\Fonts\arialbd.ttf"
FONT_IMPACT = r"C:\Windows\Fonts\impact.ttf"
FONT_COND = r"C:\Windows\Fonts\bahnschrift.ttf"

C_YELLOW = np.array([0.84, 0.64, 0.09], np.float32)
C_WHITE = np.array([0.84, 0.84, 0.80], np.float32)
C_BLACK = np.array([0.075, 0.075, 0.08], np.float32)
C_RED = np.array([0.66, 0.13, 0.10], np.float32)
C_GREEN = np.array([0.17, 0.44, 0.27], np.float32)


# ── helpers ──────────────────────────────────────────────────────────────────────────────────────────


def _band(dist, half_w, px):
    """1 inside |dist| <= half_w, anti-aliased over one pixel footprint `px` (metres)."""
    return np.clip((half_w + 0.5 * px - np.abs(dist)) / px, 0.0, 1.0).astype(np.float32)


def _rect(X, Y, x0, x1, y0, y1, px_x, px_y):
    """Anti-aliased axis-aligned rectangle mask in metre coordinates."""
    fx = np.clip(np.minimum(X - x0, x1 - X) / px_x + 0.5, 0.0, 1.0)
    fy = np.clip(np.minimum(Y - y0, y1 - Y) / px_y + 0.5, 0.0, 1.0)
    return (fx * fy).astype(np.float32)


def _paint(alb, mask, color, alpha=1.0, wear=0.0, noise=None):
    m = mask if noise is None else mask * (1.0 - wear + wear * noise)
    m = np.clip(m * alpha, 0.0, 1.0)[..., None].astype(np.float32)
    alb[:] = alb * (1.0 - m) + color[None, None, :] * m


def _stamp_text(mask, text, cap_px, font, cx, cy, spacing=1.0, ss=2):
    """Stamp upright text (centred at pixel cx, cy) into a float coverage mask (mutates `mask`)."""
    H, W = mask.shape
    est_w = int(max(cap_px * 1.2, cap_px * 0.95 * len(text) * spacing + 8 * cap_px))
    est_h = int(cap_px * 3)
    est_w = min(est_w, max(W * 2, 64))
    est_h = min(est_h, max(H * 2, 64))
    cover = vt._text_mask_1x(text, float(cap_px), font, est_w * 0.5, est_h * 0.5, est_w, est_h, spacing, ss)
    x0 = int(round(cx - est_w * 0.5))
    y0 = int(round(cy - est_h * 0.5))
    sx0, sy0 = max(0, -x0), max(0, -y0)
    dx0, dy0 = max(0, x0), max(0, y0)
    w = min(est_w - sx0, W - dx0)
    h = min(est_h - sy0, H - dy0)
    if w > 0 and h > 0:
        mask[dy0:dy0 + h, dx0:dx0 + w] = np.maximum(mask[dy0:dy0 + h, dx0:dx0 + w], cover[sy0:sy0 + h, sx0:sx0 + w])


def _stamp_text_rot(mask, text, cap_px, font, cx, cy, k=1, spacing=1.0, ss=2):
    """Stamp text rotated by k*90 deg (np.rot90 convention: k=1 CCW, k=-1 CW)."""
    H, W = mask.shape
    side = int(max(cap_px * 1.4, cap_px * 0.95 * len(text) * spacing + 8 * cap_px))
    cover = vt._text_mask_1x(text, float(cap_px), font, side * 0.5, side * 0.5, side, side, spacing, ss)
    rot = np.rot90(cover, k)
    rh, rw = rot.shape
    x0 = int(round(cx - rw * 0.5))
    y0 = int(round(cy - rh * 0.5))
    sx0, sy0 = max(0, -x0), max(0, -y0)
    dx0, dy0 = max(0, x0), max(0, y0)
    w = min(rw - sx0, W - dx0)
    h = min(rh - sy0, H - dy0)
    if w > 0 and h > 0:
        mask[dy0:dy0 + h, dx0:dx0 + w] = np.maximum(mask[dy0:dy0 + h, dx0:dx0 + w], rot[sy0:sy0 + h, sx0:sx0 + w])


def _concrete_field(rng, W, H, tile=True, tone=0.70):
    """Neutral cast concrete base (sRGB-ish float 0..1) with clouds, trowel texture and aggregate."""
    clouds = vt.fbm(rng, W, H, 4, 4, 4, 0.55, tile)
    fine = vt.fbm(rng, W, H, 48, 48, 3, 0.55, tile)
    grain = rng.random((H, W)).astype(np.float32)
    base = tone + (clouds - 0.5) * 0.10 + (fine - 0.5) * 0.05 + (grain - 0.5) * 0.055
    # aggregate specks / pitting
    pit = (grain > 0.991).astype(np.float32) + (grain < 0.006).astype(np.float32)
    base = base - 0.10 * pit
    alb = np.stack([base * 1.005, base * 0.985, base * 0.945], axis=-1).astype(np.float32)
    return alb


# ── 1) tiling concrete slabs: 8 m x 8 m (2 x 2 slabs of 4 m) ─────────────────────────────────────────


def make_concrete(tex_dir, seed=8101):
    W = H = 1024
    rng = np.random.default_rng(seed)
    alb = _concrete_field(rng, W, H, tile=True, tone=0.73)
    yy, xx = np.mgrid[0:H, 0:W].astype(np.float32)
    # 2 x 2 slabs per tile; each slab a slightly different tone
    slab = np.zeros((H, W), np.float32)
    for sj in range(2):
        for si in range(2):
            tone = float(rng.uniform(-0.035, 0.035))
            slab[sj * (H // 2):(sj + 1) * (H // 2), si * (W // 2):(si + 1) * (W // 2)] = tone
    alb += slab[..., None]
    # slab joints: grooves at the middle and along the (wrapping) tile border
    dx = np.minimum(xx % (W // 2), (W // 2) - (xx % (W // 2)))
    dy = np.minimum(yy % (H // 2), (H // 2) - (yy % (H // 2)))
    d = np.minimum(dx, dy)
    groove = vt.smoothstep(3.2, 1.0, d)
    bevel = vt.smoothstep(7.0, 3.0, d) * (1.0 - groove)
    alb *= (1.0 - 0.48 * groove - 0.08 * bevel)[..., None]
    # dark damp streaks and oil drips (kept low contrast so it tiles without obvious repeats)
    stain = vt.smoothstep(0.60, 0.80, vt.fbm(rng, W, H, 6, 6, 4, 0.55, tile=True))
    alb *= (1.0 - 0.22 * stain)[..., None]
    vt.save_png(os.path.join(tex_dir, "sc_concrete.png"), vt.pack_albedo(alb))
    return {"concrete": os.path.join(tex_dir, "sc_concrete.png")}


# ── 2) tiling two-lane road: 16.4 m across (1.2 m shoulders) x 24 m along ─────────────────────────────


def make_road(tex_dir, seed=8202):
    W, H = 512, 1024
    rng = np.random.default_rng(seed)
    across_m, along_m = 16.4, 24.0
    px_x, px_y = across_m / W, along_m / H
    xx = ((np.arange(W, dtype=np.float32) + 0.5) / W * across_m - across_m * 0.5)[None, :]
    yy = ((np.arange(H, dtype=np.float32) + 0.5) / H * along_m)[:, None]

    clouds = vt.fbm(rng, W, H, 5, 10, 4, 0.55, tile=True)
    fine = vt.fbm(rng, W, H, 40, 80, 3, 0.55, tile=True)
    grain = rng.random((H, W)).astype(np.float32)
    base = 0.265 + (clouds - 0.5) * 0.075 + (fine - 0.5) * 0.055 + (grain - 0.5) * 0.07
    alb = np.stack([base, base * 0.99, base * 0.97], axis=-1).astype(np.float32)

    # wheel-path polish: four slightly darker lanes
    for lane_c in (-4.9, -2.1, 2.1, 4.9):
        wp = np.exp(-(((xx - lane_c) / 0.85) ** 2))
        alb *= (1.0 - 0.10 * wp)[..., None]

    # a couple of asphalt patch repairs (subtle tone shifts)
    for (py0, py1, px0, px1) in ((3.0, 8.2, -5.6, -0.6), (13.5, 19.0, 1.2, 6.0)):
        m = _rect(xx, yy, px0, px1, py0, py1, px_x, px_y)
        alb *= (1.0 - 0.10 * m)[..., None]

    # gravel shoulders beyond the asphalt edge
    shoulder = vt.smoothstep(6.95 - 0.06, 6.95 + 0.06, np.abs(xx))
    g = vt.fbm(rng, W, H, 30, 60, 3, 0.6, tile=True)
    g2 = rng.random((H, W)).astype(np.float32)
    sh = np.stack([0.52 + 0.16 * (g - 0.5) + 0.10 * (g2 - 0.5),
                   0.48 + 0.15 * (g - 0.5) + 0.09 * (g2 - 0.5),
                   0.40 + 0.12 * (g - 0.5) + 0.08 * (g2 - 0.5)], axis=-1).astype(np.float32)
    # dark eroded edge between asphalt and gravel
    edge = np.exp(-(((np.abs(xx) - 6.95) / 0.14) ** 2))
    alb = alb * (1.0 - shoulder[..., None] * 1.0) + sh * shoulder[..., None]
    alb *= (1.0 - 0.35 * edge)[..., None]

    # markings: worn paint
    wear_n = 0.72 + 0.28 * vt.fbm(rng, W, H, 24, 48, 3, 0.6, tile=True)
    paint_a = 0.90 * wear_n
    white = _band(xx - 6.25, 0.075, px_x) + _band(xx + 6.25, 0.075, px_x)
    _paint(alb, np.clip(white, 0, 1), C_WHITE, alpha=1.0, wear=0.35, noise=wear_n)
    # double yellow centre line
    yel = _band(xx - 0.15, 0.055, px_x) + _band(xx + 0.15, 0.055, px_x)
    _paint(alb, np.clip(yel, 0, 1), C_YELLOW, alpha=1.0, wear=0.3, noise=wear_n)

    vt.save_png(os.path.join(tex_dir, "sc_road.png"), vt.pack_albedo(alb))
    return {"road": os.path.join(tex_dir, "sc_road.png")}


# ── 3) unique runway strip: 3200 m (u) x 60 m (v) ────────────────────────────────────────────────────


def make_runway(tex_dir, seed=8303):
    W, H = 4096, 512
    rng = np.random.default_rng(seed)
    L, Wd = 3200.0, 60.0
    px_x, px_y = L / W, Wd / H
    X = ((np.arange(W, dtype=np.float32) + 0.5) / W * L)[None, :]           # 0..3200 along the strip
    Y = ((0.5 - (np.arange(H, dtype=np.float32) + 0.5) / H) * Wd)[:, None]   # +30 north .. -30 south
    X = np.broadcast_to(X, (H, W)).astype(np.float32)
    Y = np.broadcast_to(Y, (H, W)).astype(np.float32)

    # anisotropic asphalt: stretched along the runway, plus blotches
    streak = vt.fbm(rng, W, H, 5, 6, 4, 0.55, tile=False)
    blotch = vt.fbm(rng, W, H, 40, 8, 3, 0.55, tile=False)
    grain = rng.random((H, W)).astype(np.float32)
    base = 0.235 + (streak - 0.5) * 0.085 + (blotch - 0.5) * 0.055 + (grain - 0.5) * 0.065
    alb = np.stack([base * 1.0, base * 0.995, base * 0.985], axis=-1).astype(np.float32)

    # longitudinal construction seams + tar snakes
    seam = np.exp(-(((Y + 6.0) / 0.18) ** 2)) + 0.7 * np.exp(-(((Y - 9.0) / 0.16) ** 2)) + 0.5 * np.exp(-(((Y - 0.5) / 0.14) ** 2))
    alb *= (1.0 - 0.16 * seam)[..., None]

    # rubber skid marks in the touchdown zones (900 m long at both ends)
    skid_n = vt.fbm(rng, W, H, 60, 14, 4, 0.6, tile=False)
    skid_x = vt.smoothstep(40, 110, X) * (1.0 - vt.smoothstep(720, 980, X)) + \
             vt.smoothstep(L - 980, L - 720, X) * (1.0 - vt.smoothstep(L - 110, L - 40, X))
    skid_y = np.exp(-(((np.abs(Y) - 5.5) / 3.2) ** 2))
    skid = skid_x * skid_y * vt.smoothstep(0.40, 0.70, skid_n)
    alb *= (1.0 - 0.40 * skid)[..., None]

    wear = 0.72 + 0.28 * vt.fbm(rng, W, H, 90, 10, 3, 0.6, tile=False)
    lines = np.zeros((H, W), np.float32)        # white paint coverage
    yellow = np.zeros((H, W), np.float32)

    # side stripes
    lines = np.maximum(lines, _band(Y - 28.0, 0.48, px_y))
    lines = np.maximum(lines, _band(Y + 28.0, 0.48, px_y))

    # centreline dashes: 30 m on / 20 m off, clear of thresholds / designators
    dash = ((X - 60.0) % 50.0) < 30.0
    cen = _band(Y, 0.48, px_y) * dash.astype(np.float32)
    cen *= 1.0 - _rect(X, Y, 90, 240, -20, 20, px_x, px_y)
    cen *= 1.0 - _rect(X, Y, L - 240, L - 90, -20, 20, px_x, px_y)
    cen *= 1.0 - _rect(X, Y, 480, 640, -16, 16, px_x, px_y)
    cen *= 1.0 - _rect(X, Y, L - 640, L - 480, -16, 16, px_x, px_y)
    lines = np.maximum(lines, cen)

    # threshold bars: 6 bars per side, 45 m long, 1.8 m wide, 3.0 m pitch, 15 m in from the end
    for (x0, x1) in ((18.0, 63.0), (L - 63.0, L - 18.0)):
        for k in range(6):
            yc = 3.2 + 3.0 * k
            for sgn in (1.0, -1.0):
                lines = np.maximum(lines, _rect(X, Y, x0, x1, sgn * yc - 0.9, sgn * yc + 0.9, px_x, px_y))

    # touchdown-zone marks: 3/2/2/1 bars at 400/800/1200/1600 m, 30 m long
    for base_x, nbars in ((400.0, 3), (800.0, 2), (1200.0, 2), (1600.0, 1)):
        for (x0, x1) in ((base_x, base_x + 30.0), (L - base_x - 30.0, L - base_x)):
            for k in range(nbars):
                yc = 4.5 + 3.2 * k
                for sgn in (1.0, -1.0):
                    lines = np.maximum(lines, _rect(X, Y, x0, x1, sgn * yc - 0.9, sgn * yc + 0.9, px_x, px_y))

    # aiming point blocks: 55 m x 10 m, centred +-8 m from the centreline, 420 m from each threshold
    for (x0, x1) in ((420.0, 475.0), (L - 475.0, L - 420.0)):
        for sgn in (1.0, -1.0):
            lines = np.maximum(lines, _rect(X, Y, x0, x1, sgn * 8.0 - 5.0, sgn * 8.0 + 5.0, px_x, px_y))

    paint = np.clip(lines, 0, 1)
    _paint(alb, paint, C_WHITE, alpha=0.93, wear=0.30, noise=wear)
    _paint(alb, np.clip(yellow, 0, 1), C_YELLOW, alpha=0.9, wear=0.3, noise=wear)

    # runway designators: "09" at the x=0 threshold, "27" at the x=L threshold.
    # The texture is heavily anisotropic (1.28 px/m along the runway, 8.5 px/m across), so the digits are
    # rasterised upright at the fine (across) scale and then squeezed along X to the true 20 m cap height.
    cap_m = 20.0
    m_per_px_fine = Wd / H
    cap_fine = cap_m / m_per_px_fine
    cap_x = cap_m / px_x
    tmask = np.zeros((H, W), np.float32)
    for (text, cx_m, k) in (("09", 160.0, -1), ("27", L - 160.0, 1)):
        side = int(cap_fine * 5.0)
        cover = vt._text_mask_1x(text, cap_fine, FONT_BOLD, side * 0.5, side * 0.5, side, side, 1.08, 3)
        rot = np.rot90(cover, k)                       # now height runs along X (cap_fine px), width along Y
        ys, xs = np.where(rot > 0.01)
        sub = rot[ys.min():ys.max() + 1, xs.min():xs.max() + 1]   # (text width across, text height)
        sw, sh = sub.shape
        new_cols = max(4, int(round(sh * cap_x / cap_fine)))       # squeeze the height axis to cap_x pixels
        idx = np.clip(np.linspace(0.0, sh, new_cols, endpoint=False).astype(int), 0, sh - 1)
        block = sub[:, idx].astype(np.float32)                     # rows = across the runway, cols = along it
        if new_cols > 2:
            block[:, 1:-1] = (block[:, :-2] + block[:, 1:-1] + block[:, 2:]) / 3.0
        bh, bw = block.shape
        cx_px = int(round(cx_m / px_x))
        cy_px = H // 2
        x0 = cx_px - bw // 2
        y0 = cy_px - bh // 2
        xa, xb = max(0, x0), min(W, x0 + bw)
        ya, yb = max(0, y0), min(H, y0 + bh)
        tmask[ya:yb, xa:xb] = np.maximum(tmask[ya:yb, xa:xb],
                                         block[ya - y0:yb - y0, xa - x0:xb - x0])
    _paint(alb, tmask, C_WHITE, alpha=0.94, wear=0.18, noise=wear)

    # soft dusty edges on the outermost 1.5 m
    edge = vt.smoothstep(28.2, 30.0, np.abs(Y))
    dust = np.stack([np.ones_like(edge) * 0.52, np.ones_like(edge) * 0.47, np.ones_like(edge) * 0.38], axis=-1)
    alb = alb * (1.0 - 0.55 * edge[..., None]) + dust * (0.55 * edge[..., None])

    vt.save_png(os.path.join(tex_dir, "sc_runway.png"), vt.pack_albedo(alb))
    return {"runway": os.path.join(tex_dir, "sc_runway.png")}


# ── 4) unique launch-pad deck: 220 m x 220 m ────────────────────────────────────────────────────────


def make_pad(tex_dir, seed=8404):
    W = H = 2048
    rng = np.random.default_rng(seed)
    span = 220.0
    px = span / W
    X = ((np.arange(W, dtype=np.float32) + 0.5) / W * span - span * 0.5)[None, :]
    Y = (span * 0.5 - (np.arange(H, dtype=np.float32) + 0.5) / H * span)[:, None]
    X = np.broadcast_to(X, (H, W))
    Y = np.broadcast_to(Y, (H, W))

    alb = _concrete_field(rng, W, H, tile=False, tone=0.68)

    # joints every 10 m (22 slabs across)
    gx = np.minimum(X % 10.0, 10.0 - (X % 10.0))
    gy = np.minimum((Y + 110.0) % 10.0, 10.0 - ((Y + 110.0) % 10.0))
    jd = np.minimum(gx, gy)
    groove = vt.smoothstep(0.34, 0.08, jd)
    alb *= (1.0 - 0.44 * groove)[..., None]

    # chainage patches: tone variation between slab groups
    patch = vt.fbm(rng, W, H, 10, 10, 4, 0.55, tile=False)
    alb *= (0.90 + 0.20 * patch)[..., None]

    # soot / scorch around the 10 x 10 m square flame hole (half-size 5 m; grate frame ends at 5.38 m)
    soot_n = vt.fbm(rng, W, H, 14, 14, 5, 0.6, tile=False)
    r = np.hypot(X, Y)
    radial = np.exp(-((np.maximum(0.0, r - 7.5) / 26.0) ** 2))
    soot = np.clip(radial * 0.82, 0.0, 1.0) * (0.55 + 0.45 * soot_n)
    soot = np.clip(soot * 0.88, 0.0, 0.78)
    alb = alb * (1.0 - soot[..., None]) + np.array([0.085, 0.08, 0.075], np.float32)[None, None, :] * soot[..., None]

    wear = 0.55 + 0.45 * vt.fbm(rng, W, H, 40, 40, 3, 0.6, tile=False)
    # square yellow / black hazard band painted on the deck just outside the grate frame (5.9 .. 7.5 m)
    sq_d = np.maximum(np.abs(X), np.abs(Y))
    hz_band = ((sq_d >= 5.9) & (sq_d <= 7.5)).astype(np.float32)
    stripe = (((X + Y) / 2.2) % 1.0) < 0.5
    _paint(alb, hz_band * stripe.astype(np.float32), C_YELLOW, alpha=0.95, wear=0.42, noise=wear)
    _paint(alb, hz_band * (~stripe).astype(np.float32), C_BLACK, alpha=0.95, wear=0.42, noise=wear)

    # yellow safety square (half-size 76 m) + dashed red boundary ring (r = 91 m)
    sq_h = 76.0
    sq = np.maximum(_band(np.abs(X) - sq_h, 0.28, px) * (np.abs(Y) <= sq_h),
                    _band(np.abs(Y) - sq_h, 0.28, px) * (np.abs(X) <= sq_h))
    ring = _band(r - 91.0, 0.34, px) * (((np.arctan2(Y, X) / (2.0 * math.pi) + 0.5) * 36.0 % 1.0) < 0.6)
    # corner brackets outside the square
    brackets = np.zeros((H, W), np.float32)
    for sx in (-1.0, 1.0):
        for sy in (-1.0, 1.0):
            bx, by = sx * 98.0, sy * 98.0
            brackets = np.maximum(brackets, _rect(X, Y, bx - 5.0, bx + 5.0, by - 0.32, by + 0.32, px, px))
            brackets = np.maximum(brackets, _rect(X, Y, bx - 0.32, bx + 0.32, by - 5.0, by + 5.0, px, px))
    lines = np.zeros((H, W), np.float32)
    for cy_m in (103.0, -103.0):
        _stamp_text(lines, "KEEP CLEAR", 3.6 / px, FONT_BOLD, W * 0.5, (span * 0.5 - cy_m) / px, spacing=1.10)
    for cy_m in (84.0, -84.0):
        _stamp_text(lines, "LAUNCH PAD", 2.8 / px, FONT_COND, W * 0.5, (span * 0.5 - cy_m) / px, spacing=1.1)

    _paint(alb, np.clip(sq, 0, 1), C_YELLOW, alpha=0.90, wear=0.45, noise=wear)
    _paint(alb, np.clip(ring, 0, 1), C_RED, alpha=0.85, wear=0.45, noise=wear)
    _paint(alb, np.clip(brackets, 0, 1), C_YELLOW, alpha=0.88, wear=0.45, noise=wear)
    _paint(alb, np.clip(lines, 0, 1), C_YELLOW, alpha=0.90, wear=0.42, noise=wear)

    vt.save_png(os.path.join(tex_dir, "sc_pad.png"), vt.pack_albedo(alb))
    return {"pad": os.path.join(tex_dir, "sc_pad.png")}


# ── 5) unique VAB forecourt: 236 m x 181 m (origin at slab centre) ───────────────────────────────────


def make_forecourt(tex_dir, seed=8505):
    W, H = 2048, 1536
    rng = np.random.default_rng(seed)
    Xs, Ys = 236.0, 181.0
    px_x, px_y = Xs / W, Ys / H
    X = ((np.arange(W, dtype=np.float32) + 0.5) / W * Xs - Xs * 0.5)[None, :]
    Y = (Ys * 0.5 - (np.arange(H, dtype=np.float32) + 0.5) / H * Ys)[:, None]
    X = np.broadcast_to(X, (H, W))
    Y = np.broadcast_to(Y, (H, W))

    alb = _concrete_field(rng, W, H, tile=False, tone=0.72)

    # slab joints on a 7.375 m grid; slightly darker slab blocks
    gx = np.minimum(X % 7.375, 7.375 - (X % 7.375))
    gy = np.minimum((Y + 90.5) % 7.375, 7.375 - ((Y + 90.5) % 7.375))
    jd = np.minimum(gx, gy)
    groove = vt.smoothstep(0.16, 0.035, jd)
    alb *= (1.0 - 0.38 * groove)[..., None]
    patch = vt.fbm(rng, W, H, 12, 9, 4, 0.55, tile=False)
    alb *= (0.90 + 0.20 * patch)[..., None]

    # tyre / oil stains: along the lane and under the VAB door
    tyres = np.zeros((H, W), np.float32)
    for xc in (-4.8, 4.8):
        tyres += np.exp(-(((X - xc) / 1.1) ** 2)) * vt.smoothstep(-90.0, -20.0, Y) * 0.55
    oil = vt.smoothstep(0.58, 0.80, vt.fbm(rng, W, H, 22, 18, 4, 0.6, tile=False))
    alb *= (1.0 - 0.10 * tyres - 0.14 * oil)[..., None]

    wear = 0.55 + 0.45 * vt.fbm(rng, W, H, 60, 48, 3, 0.6, tile=False)

    # ── yellow hazard band around the perimeter (1.4 m, 45 deg stripes) ──
    edge_d = np.minimum(Xs * 0.5 - np.abs(X), Ys * 0.5 - np.abs(Y))
    band = _band(edge_d - 2.6, 0.7, px_x)
    # leave the south entrance (x in [-9, 9]) open
    band *= 1.0 - _rect(X, Y, -9.5, 9.5, -95.0, -84.0, px_x, px_y)
    stripe = ((X + Y) / 1.9 % 1.0) < 0.5
    _paint(alb, band * stripe.astype(np.float32), C_YELLOW, alpha=0.92, wear=0.45, noise=wear)
    _paint(alb, band * (~stripe).astype(np.float32), C_BLACK, alpha=0.92, wear=0.45, noise=wear)

    # ── green pedestrian walkways along both sides ──
    for xc in (-104.0, 104.0):
        w = _rect(X, Y, xc - 1.1, xc + 1.1, -80.0, 80.0, px_x, px_y)
        _paint(alb, w, C_GREEN, alpha=0.88, wear=0.40, noise=wear)
        for dx_ in (-1.35, 1.35):
            _paint(alb, _rect(X, Y, xc + dx_ - 0.08, xc + dx_ + 0.08, -80.0, 80.0, px_x, px_y),
                   C_WHITE, alpha=0.85, wear=0.45, noise=wear)

    # ── landing target: the site origin is local (0, +6.5) ──
    tx, ty, tr = 0.0, 6.5, 15.5
    dx, dy = X - tx, Y - ty
    rr = np.hypot(dx, dy)
    ang = np.arctan2(dy, dx) / (2.0 * math.pi) + 0.5
    ring = _band(rr - tr, 0.42, px_x) * ((ang * 24.0 % 1.0) < 0.62)
    cross = (_band(dx, 0.22, px_x) * _band(dy, 4.2, px_y) * (rr > 3.2)) + \
            (_band(dy, 0.22, px_y) * _band(dx, 4.2, px_y) * (rr > 3.2)) + \
            (_band(dx, 0.22, px_x) * _band(dy, 9.0, px_y) * (rr > 13.2)) + \
            (_band(dy, 0.22, px_y) * _band(dx, 9.0, px_y) * (rr > 13.2))
    inner = _band(rr - 3.2, 0.28, px_x)
    # corner brackets at +-27 m
    brackets = np.zeros((H, W), np.float32)
    for sx in (-1.0, 1.0):
        for sy in (-1.0, 1.0):
            bx, by = tx + sx * 27.0, ty + sy * 27.0
            brackets = np.maximum(brackets, _rect(X, Y, bx - 3.2, bx + 3.2, by - 0.24, by + 0.24, px_x, px_y))
            brackets = np.maximum(brackets, _rect(X, Y, bx - 0.24, bx + 0.24, by - 3.2, by + 3.2, px_x, px_y))
    _paint(alb, np.clip(ring + cross + inner + brackets, 0, 1), C_YELLOW, alpha=0.92, wear=0.42, noise=wear)

    # ── approach lane from the south entrance (x=0) up to the target ring ──
    lane_c = _band(X, 0.11, px_x) * (Y > -84.0) * (Y < -13.0)
    lane_c *= (1.0 - _rect(X, Y, -3.0, 3.0, -52.0, -47.0, px_x, px_y))
    lane_e = (_band(X - 3.5, 0.08, px_x) + _band(X + 3.5, 0.08, px_x)) * (Y > -90.5) * (Y < -10.0)
    # two north-pointing arrows on the lane
    arrows = np.zeros((H, W), np.float32)
    for ay in (-70.0, -30.0):
        shaft = _rect(X, Y, -0.42, 0.42, ay - 4.5, ay + 1.2, px_x, px_y)
        head = vt.polygon_mask(X, Y, [(-2.2, ay + 1.0), (2.2, ay + 1.0), (0.0, ay + 5.4)])
        arrows = np.maximum(arrows, shaft + head.astype(np.float32))
    _paint(alb, np.clip(lane_c + lane_e + arrows, 0, 1), C_YELLOW, alpha=0.90, wear=0.42, noise=wear)

    # ── painted lettering ──
    txt = np.zeros((H, W), np.float32)
    _stamp_text(txt, "TSP SPACE CENTER", 9.0 / px_y, FONT_BOLD, W * 0.5, (Ys * 0.5 + 79.0) / px_y, spacing=1.06)
    _stamp_text(txt, "KEEP CLEAR", 6.6 / px_y, FONT_BOLD, W * 0.5, (Ys * 0.5 - 74.0) / px_y, spacing=1.12)
    _stamp_text(txt, "FLIGHT HARDWARE ONLY", 2.4 / px_y, FONT_COND, W * 0.5, (Ys * 0.5 + 63.5) / px_y, spacing=1.1)
    _paint(alb, np.clip(txt, 0, 1), C_YELLOW, alpha=0.92, wear=0.40, noise=wear)

    vt.save_png(os.path.join(tex_dir, "sc_forecourt.png"), vt.pack_albedo(alb))
    return {"forecourt": os.path.join(tex_dir, "sc_forecourt.png")}


def build_all(tex_dir=DEFAULT_TEX_DIR):
    os.makedirs(tex_dir, exist_ok=True)
    out = {}
    out.update(make_concrete(tex_dir))
    out.update(make_road(tex_dir))
    out.update(make_runway(tex_dir))
    out.update(make_pad(tex_dir))
    out.update(make_forecourt(tex_dir))
    for key, path in out.items():
        print(f"[sc-tex] {key}: {os.path.basename(path)} {os.path.getsize(path) / 1024.0:.0f} KiB")
    return out


if __name__ == "__main__":
    build_all()
