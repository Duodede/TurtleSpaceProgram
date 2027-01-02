"""Procedural PBR textures for the VAB high-bay interior model (`tools/blender/vab_interior.py`).

Everything is generated with numpy only (no PIL) inside Blender's Python, the same way the part textures
in `build_parts.py` are made, and written to `data/models/vab-interior/tex/` so the exported glTF can
reference them as separate PNGs (GLTF_SEPARATE).

Sets (10 texture slots in the renderer table when the model is loaded):
  floor_albedo.png   4096x3072  unique, whole 96x72 m slab: concrete, slab joints, painted road markings,
                                 hazard hatching, walkways, drains, oil/tire stains (sRGB)
  floor_normal.png   2048x1536  tangent-space normal from the concrete / joint / paint height field (linear)
  floor_orm.png      2048x1536  R=AO G=roughness B=metallic (linear)
  wall_albedo/normal/orm.png   1024² tiling 12 m x 12 m painted corrugated steel wall cladding
  metal_albedo/normal/orm.png  1024² tiling 2 m x 2 m neutral painted-steel plate; tinted per material via
                                 glTF baseColorFactor (yellow crane, red, orange, dark structural, galv, ...)
  flag_albedo.png    1520x800   fictional TSP placeholder flag: white field, flat black rocket + ringed
                                 planet icon, "TSP" wordmark in Achieve Bold (OFL 1.1, tools/blender/fonts)

Orientation: PNG row 0 = the top of the image = v = 1 in Blender.  The floor covers world x in [-48, 48],
y in [-36, 36] with u = (x + 48) / 96, v = (y + 36) / 72, so row 0 is y = +36 (the big door wall side)
and column 0 is x = -48 (the flag wall side).

Run through Blender (live session via MCP `execute_blender_code`, or headless):

    import vab_interior_tex as t; t.build_all()
"""

import math
import os
import struct
import zlib

import numpy as np

_HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.normpath(os.path.join(_HERE, "..", ".."))
DEFAULT_TEX_DIR = os.path.join(ROOT, "data", "models", "vab-interior")

ROOM_W = 96.0
ROOM_D = 72.0
ROOM_H = 135.0


# ── PNG / noise helpers ──────────────────────────────────────────────────────────────────────────────


def save_png(path, arr):
    """Write an HxWx3 (or HxWx4) uint8 array as an 8-bit PNG."""
    arr = np.ascontiguousarray(arr, dtype=np.uint8)
    height, width, channels = arr.shape
    color_type = 2 if channels == 3 else 6
    raw = b"".join(b"\x00" + arr[y].tobytes() for y in range(height))

    def chunk(tag, data):
        return struct.pack(">I", len(data)) + tag + data + struct.pack(">I", zlib.crc32(tag + data) & 0xFFFFFFFF)

    header = struct.pack(">IIBBBBB", width, height, 8, color_type, 0, 0, 0)
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "wb") as handle:
        handle.write(b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", header) + chunk(b"IDAT", zlib.compress(raw, 6)) + chunk(b"IEND", b""))


def _fade(t):
    return t * t * (3.0 - 2.0 * t)


def value_noise(rng, w, h, cx, cy, tile=False):
    """Bilinear value noise in 0..1; `cx`/`cy` cells across w/h. tile=True wraps seamlessly."""
    if tile:
        grid = rng.random((cy, cx)).astype(np.float32)
        grid = np.concatenate([grid, grid[:1]], axis=0)
        grid = np.concatenate([grid, grid[:, :1]], axis=1)
    else:
        grid = rng.random((cy + 1, cx + 1)).astype(np.float32)
    ys = np.linspace(0.0, cy, h, endpoint=False, dtype=np.float32)
    xs = np.linspace(0.0, cx, w, endpoint=False, dtype=np.float32)
    y0 = np.floor(ys).astype(np.int32)
    x0 = np.floor(xs).astype(np.int32)
    fy = _fade(ys - y0)[:, None]
    fx = _fade(xs - x0)[None, :]
    a = grid[y0][:, x0]
    b = grid[y0][:, x0 + 1]
    c = grid[y0 + 1][:, x0]
    d = grid[y0 + 1][:, x0 + 1]
    return (a * (1.0 - fx) + b * fx) * (1.0 - fy) + (c * (1.0 - fx) + d * fx) * fy


def fbm(rng, w, h, cx, cy, octaves=4, gain=0.5, tile=False):
    total = np.zeros((h, w), np.float32)
    amp = 1.0
    norm = 0.0
    for o in range(octaves):
        total += amp * value_noise(rng, w, h, max(1, cx << o), max(1, cy << o), tile)
        norm += amp
        amp *= gain
    return total / norm


def smoothstep(e0, e1, x):
    t = np.clip((x - e0) / (e1 - e0), 0.0, 1.0)
    return t * t * (3.0 - 2.0 * t)


def normal_from_height(height, strength=2.0):
    """OpenGL (+Y up) tangent-space normal map from a height field; row 0 = top of the image = v = 1.

    Surface P(u,v) = (u, v, h) -> N = (-dh/du, -dh/dv, 1).  With row index growing downward (v shrinking),
    dh/dv = -dh/drow, so ny = +dh/drow and nx = -dh/dcol.
    """
    gy, gx = np.gradient(height.astype(np.float32))
    nx = -gx * strength
    ny = gy * strength
    nz = np.ones_like(nx)
    length = np.sqrt(nx * nx + ny * ny + nz * nz)
    n = np.stack([nx / length, ny / length, nz / length], axis=-1)
    return np.clip((n * 0.5 + 0.5) * 255.0, 0, 255).astype(np.uint8)


def pack_orm(ao, roughness, metallic):
    orm = np.stack(
        [np.clip(ao, 0.0, 1.0), np.clip(roughness, 0.04, 1.0), np.clip(metallic, 0.0, 1.0)], axis=-1
    )
    return np.clip(orm * 255.0, 0, 255).astype(np.uint8)


def pack_albedo(alb):
    return np.clip(alb * 255.0, 0, 255).astype(np.uint8)


def downsample2(arr):
    h, w = arr.shape[:2]
    if arr.ndim == 3:
        return arr.reshape(h // 2, 2, w // 2, 2, arr.shape[2]).mean(axis=(1, 3))
    return arr.reshape(h // 2, 2, w // 2, 2).mean(axis=(1, 3))


def _line_dist(XX, YY, x0, y0, x1, y1):
    dx = x1 - x0
    dy = y1 - y0
    l2 = dx * dx + dy * dy
    if l2 < 1e-12:
        return np.hypot(XX - x0, YY - y0), np.zeros_like(XX)
    t = np.clip(((XX - x0) * dx + (YY - y0) * dy) / l2, 0.0, 1.0)
    return np.hypot(XX - (x0 + t * dx), YY - (y0 + t * dy)), t


def polygon_mask(XX, YY, points):
    # XX / YY may be broadcast views (e.g. a row vector and a column vector) - allocate the full shape.
    inside = np.zeros(np.broadcast_shapes(np.shape(XX), np.shape(YY)), dtype=bool)
    n = len(points)
    for i in range(n):
        x1, y1 = points[i]
        x2, y2 = points[(i + 1) % n]
        crosses = (y1 > YY) != (y2 > YY)
        x_at = (x2 - x1) * (YY - y1) / (y2 - y1 + 1e-12) + x1
        inside ^= crosses & (XX < x_at)
    return inside


def _rrect_info(x, y, ax, ay, r):
    """Signed distance to a rounded rectangle centred at the origin (negative inside) and the arc-length
    parameter s along its boundary (counter-clockwise from the top-right straight end, i.e. heading -x)."""
    cw = ax - r
    ch = ay - r
    qx = np.abs(x) - cw
    qy = np.abs(y) - ch
    outside = np.hypot(np.maximum(qx, 0.0), np.maximum(qy, 0.0))
    inside = np.minimum(np.maximum(qx, qy), 0.0)
    d = outside + inside - r

    cx = np.clip(x, -cw, cw)
    cy = np.clip(y, -ch, ch)
    vx = x - cx
    vy = y - cy
    vl = np.hypot(vx, vy) + 1e-9
    bx = cx + vx / vl * r
    by = cy + vy / vl * r

    l_top = 2.0 * cw
    l_arc = 0.5 * math.pi * r
    l_side = 2.0 * ch
    total = 2.0 * l_top + 2.0 * l_side + 4.0 * l_arc
    s = np.zeros_like(x, dtype=np.float32)

    straight_top = (np.abs(bx) <= cw + 1e-4) & (by > 0)
    straight_bottom = (np.abs(bx) <= cw + 1e-4) & (by < 0)
    straight_left = (np.abs(by) <= ch + 1e-4) & (bx < 0)
    straight_right = (np.abs(by) <= ch + 1e-4) & (bx > 0)

    s = np.where(straight_top, cw - bx, s)
    s = np.where(straight_left, l_top + l_arc + (ch - by), s)
    s = np.where(straight_bottom, l_top + l_arc + l_side + l_arc + (bx + cw), s)
    s = np.where(straight_right, l_top + l_arc + l_side + l_arc + l_top + l_arc + l_side + (by + ch), s)

    tl = (~straight_top) & (~straight_bottom) & (~straight_left) & (~straight_right) & (bx < 0) & (by > 0)
    bl = (~straight_top) & (~straight_bottom) & (~straight_left) & (~straight_right) & (bx < 0) & (by < 0)
    br = (~straight_top) & (~straight_bottom) & (~straight_left) & (~straight_right) & (bx > 0) & (by < 0)
    tr = (~straight_top) & (~straight_bottom) & (~straight_left) & (~straight_right) & (bx > 0) & (by > 0)

    phi_tl = np.arctan2(by - ch, bx + cw)
    s = np.where(tl, l_top + r * (phi_tl - 0.5 * math.pi), s)
    phi_bl = np.arctan2(by + ch, bx + cw)
    phi_bl = np.where(phi_bl < 0.0, phi_bl + 2.0 * math.pi, phi_bl)
    s = np.where(bl, l_top + l_arc + l_side + r * (phi_bl - math.pi), s)
    phi_br = np.arctan2(by + ch, bx - cw)
    phi_br = np.where(phi_br < 0.0, phi_br + 2.0 * math.pi, phi_br)
    s = np.where(br, l_top + l_arc + l_side + l_arc + l_top + r * (phi_br - 1.5 * math.pi), s)
    phi_tr = np.arctan2(by - ch, bx - cw)
    s = np.where(tr, total - r * (0.5 * math.pi - phi_tr), s)
    return d, np.mod(s, total)


# ── floor: 96 x 72 m unique slab with concrete + markings ─────────────────────────────────────────────

FLOOR_W = 4096
FLOOR_H = 3072

# Marking paint colours (sRGB 0..1).
C_YELLOW = np.array([0.86, 0.66, 0.08], np.float32)
C_WHITE = np.array([0.86, 0.86, 0.82], np.float32)
C_GREEN = np.array([0.16, 0.47, 0.28], np.float32)
C_BLACK = np.array([0.085, 0.085, 0.09], np.float32)
C_RED = np.array([0.70, 0.13, 0.10], np.float32)

# Road loop geometry (rounded rectangle centreline), meters.
ROAD_AX = 31.0
ROAD_AY = 19.0
ROAD_R = 7.0
ROAD_HALF = 3.0


def make_floor_maps(tex_dir, seed=7101):
    rng = np.random.default_rng(seed)
    W, H = FLOOR_W, FLOOR_H
    sx = ROOM_W / W
    sy = ROOM_D / H
    xs = (-48.0 + (np.arange(W, dtype=np.float32) + 0.5) * sx)[None, :]
    ys = (36.0 - (np.arange(H, dtype=np.float32) + 0.5) * sy)[:, None]

    # ── concrete base ──
    slab_cols, slab_rows = 16, 12
    slab_tbl = rng.normal(0.0, 0.026, (slab_rows, slab_cols)).astype(np.float32)
    slab_ix = np.clip(((xs + 48.0) / 6.0).astype(np.int32), 0, slab_cols - 1)
    slab_iy = np.clip(((ys + 36.0) / 6.0).astype(np.int32), 0, slab_rows - 1)
    clouds = fbm(rng, W, H, 5, 4, 5)
    mottle = fbm(rng, W, H, 40, 30, 3)
    grain = fbm(rng, W, H, 260, 200, 2)
    tone = (
        0.545
        + 0.075 * (clouds - 0.5)
        + 0.050 * (mottle - 0.5)
        + 0.030 * (grain - 0.5)
        + slab_tbl[slab_iy, slab_ix]
    )
    alb = np.empty((H, W, 3), np.float32)
    alb[..., 0] = tone * 1.012
    alb[..., 1] = tone * 1.000
    alb[..., 2] = tone * 0.978

    height = 0.50 + 0.10 * (grain - 0.5) + 0.07 * (mottle - 0.5)
    rough = np.clip(0.86 + 0.10 * (mottle - 0.5) + 0.05 * (grain - 0.5), 0.05, 1.0).astype(np.float32)
    metal = np.zeros((H, W), np.float32)
    ao = np.ones((H, W), np.float32)

    def region(x0, x1, y0, y1, pad=0.0):
        x0, x1 = (x0, x1) if x0 <= x1 else (x1, x0)
        y0, y1 = (y0, y1) if y0 <= y1 else (y1, y0)
        c0 = max(0, int(math.floor((x0 - pad + 48.0) / sx)))
        c1 = min(W, int(math.ceil((x1 + pad + 48.0) / sx)) + 1)
        r0 = max(0, int(math.floor((36.0 - (y1 + pad)) / sy)))
        r1 = min(H, int(math.ceil((36.0 - (y0 - pad)) / sy)) + 1)
        if c1 <= c0 or r1 <= r0:
            return (slice(0, 0), slice(0, 0)), None, None
        xs_ = (-48.0 + (np.arange(c0, c1, dtype=np.float32) + 0.5) * sx)[None, :]
        ys_ = (36.0 - (np.arange(r0, r1, dtype=np.float32) + 0.5) * sy)[:, None]
        XX = np.broadcast_to(xs_, (r1 - r0, c1 - c0))
        YY = np.broadcast_to(ys_, (r1 - r0, c1 - c0))
        return (slice(r0, r1), slice(c0, c1)), XX, YY

    # wear map: paint chipping / fading multiplier for painted markings (full frame).
    wear_map = np.clip(0.35 + 1.15 * (fbm(rng, W, H, 170, 128, 3) - 0.12), 0.30, 1.0).astype(np.float32)

    # ── slab joints (6 m saw-cut grid) ──
    dxj = np.abs(((xs + 48.0 + 3.0) % 6.0) - 3.0)
    dyj = np.abs(((ys + 36.0 + 3.0) % 6.0) - 3.0)
    joint = 1.0 - smoothstep(0.022, 0.060, np.minimum(dxj, dyj))
    alb *= (1.0 - 0.46 * joint)[..., None]
    height -= 0.72 * joint
    ao *= (1.0 - 0.34 * joint)
    del dxj, dyj

    # ── grime against walls / in corners ──
    edge = np.minimum(48.0 - np.abs(xs), 36.0 - np.abs(ys))
    wall_grime = (1.0 - smoothstep(0.0, 4.5, edge)) * (0.55 + 0.45 * fbm(rng, W, H, 48, 36, 3))
    alb *= (1.0 - 0.20 * wall_grime)[..., None]
    del edge, wall_grime

    # ── cracks (random walks) ──
    for _ in range(20):
        x0 = float(rng.uniform(-45.0, 45.0))
        y0 = float(rng.uniform(-33.0, 33.0))
        ang = float(rng.uniform(0.0, math.tau))
        pts = [(x0, y0)]
        for _s in range(int(rng.integers(6, 16))):
            ang += float(rng.normal(0.0, 0.5))
            x0 += math.cos(ang) * float(rng.uniform(0.35, 0.8))
            y0 += math.sin(ang) * float(rng.uniform(0.35, 0.8))
            pts.append((x0, y0))
        bx0 = min(p[0] for p in pts)
        bx1 = max(p[0] for p in pts)
        by0 = min(p[1] for p in pts)
        by1 = max(p[1] for p in pts)
        sl, XX, YY = region(bx0, bx1, by0, by1, pad=0.15)
        if XX is None:
            continue
        m = np.zeros(XX.shape, np.float32)
        for i in range(len(pts) - 1):
            d, _ = _line_dist(XX, YY, pts[i][0], pts[i][1], pts[i + 1][0], pts[i + 1][1])
            m = np.maximum(m, 1.0 - smoothstep(0.012, 0.05, d))
        alb[sl] *= (1.0 - 0.42 * m)[..., None]
        height[sl] -= 0.55 * m
        ao[sl] *= (1.0 - 0.28 * m)

    # ── oil / fluid stains ──
    for _ in range(26):
        cx = float(rng.uniform(-36.0, 36.0))
        cy = float(rng.uniform(-26.0, 26.0))
        rad = float(rng.uniform(0.35, 1.35))
        sl, XX, YY = region(cx - rad * 1.6, cx + rad * 1.6, cy - rad * 1.6, cy + rad * 1.6, pad=0.1)
        if XX is None:
            continue
        ang = float(rng.uniform(0.0, math.pi))
        dx = XX - cx
        dy = YY - cy
        lx = dx * math.cos(ang) + dy * math.sin(ang)
        ly = -dx * math.sin(ang) + dy * math.cos(ang)
        d = np.sqrt((lx / (rad * 1.25)) ** 2 + (ly / (rad * 0.85)) ** 2)
        n = 0.55 + 0.45 * fbm(rng, XX.shape[1], XX.shape[0], 6, 6, 2)
        blob = np.clip(1.0 - smoothstep(0.45, 1.05, d * (0.8 + 0.4 * n)), 0.0, 1.0)
        blob *= float(rng.uniform(0.35, 0.8))
        alb[sl] *= (1.0 - 0.46 * blob)[..., None]
        rough[sl] = rough[sl] * (1.0 - blob) + 0.32 * blob
        del d, n, blob

    # ── paint primitive ──

    def paint(reg, mask, color, alpha=1.0, wear=0.0, rough_v=0.55, h_add=0.030):
        sl, XX, YY = reg
        if XX is None or mask is None:
            return
        m = np.clip(mask * alpha, 0.0, 1.0)
        if wear > 0.0:
            m = m * (1.0 - wear * (1.0 - wear_map[sl]))
        m3 = m[..., None]
        alb[sl] = alb[sl] * (1.0 - m3) + color * m3
        height[sl] += h_add * m
        rough[sl] = rough[sl] * (1.0 - m) + rough_v * m

    def m_band(reg, x0, y0, x1, y1, w, dash=None):
        sl, XX, YY = reg
        if XX is None:
            return None
        d, t = _line_dist(XX, YY, x0, y0, x1, y1)
        m = 1.0 - smoothstep(w * 0.5 - 0.035, w * 0.5 + 0.035, d)
        if dash is not None:
            s_len = math.hypot(x1 - x0, y1 - y0)
            on = ((t * s_len) % dash[1]) <= dash[0]
            m = m * on
        return m

    def m_arrow(reg, cx, cy, heading, length=3.2, width=1.05, shaft=0.34):
        sl, XX, YY = reg
        if XX is None:
            return None
        ca, sa = math.cos(heading), math.sin(heading)
        lx = (XX - cx) * ca + (YY - cy) * sa
        ly = -(XX - cx) * sa + (YY - cy) * ca
        head_len = length * 0.48
        body = (np.abs(ly) <= shaft * 0.5) & (lx >= -length * 0.5) & (lx <= length * 0.5 - head_len + 0.02)
        head = (lx > length * 0.5 - head_len) & (lx <= length * 0.5) & (
            np.abs(ly) <= (length * 0.5 - lx) / head_len * width * 0.5
        )
        return (body | head).astype(np.float32)

    # ════════════════ 1) road loop markings ════════════════
    rreg = region(-ROAD_AX - 5.0, ROAD_AX + 5.0, -ROAD_AY - 5.0, ROAD_AY + 5.0)
    sl, XX, YY = rreg
    d_road, s_road = _rrect_info(XX, YY, ROAD_AX, ROAD_AY, ROAD_R)

    # outer / inner solid yellow edge lines (3.05 m from centreline)
    for off in (ROAD_HALF + 0.05, -ROAD_HALF - 0.05):
        m = 1.0 - smoothstep(0.075, 0.125, np.abs(d_road - off))
        paint(rreg, m, C_YELLOW, alpha=0.92, wear=0.8)
    # dashed white centreline
    m = (1.0 - smoothstep(0.055, 0.095, np.abs(d_road))) * (((s_road % 6.0) <= 2.6).astype(np.float32))
    paint(rreg, m, C_WHITE, alpha=0.90, wear=0.85)
    # faded tyre tracks along both lanes (dark rubber, also slightly smoother)
    track = np.zeros(XX.shape, np.float32)
    for base in (-1.5, 1.5):
        for wheel in (-0.72, 0.72):
            band = np.exp(-(((d_road - (base + wheel)) / 0.42) ** 2))
            track = np.maximum(track, band)
    track *= (0.35 + 0.65 * (((s_road * 0.23) % 1.0) * 0.6 + 0.4)) * 0.26
    alb[sl] *= (1.0 - track)[..., None]
    rough[sl] = rough[sl] * (1.0 - track * 0.5) + 0.55 * track * 0.5
    del d_road, s_road, track

    # direction arrows: two-way road, one arrow per lane at several stations
    arrows = [
        (-15.0, 20.5, math.pi), (13.0, 20.5, math.pi), (-15.0, 17.5, 0.0), (13.0, 17.5, 0.0),
        (-15.0, -20.5, 0.0), (13.0, -20.5, 0.0), (-15.0, -17.5, math.pi), (13.0, -17.5, math.pi),
        (32.5, -0.5, math.pi / 2), (32.5, 0.5, math.pi / 2),
        (29.5, -0.5, -math.pi / 2), (29.5, 0.5, -math.pi / 2),
        (-32.5, -0.5, -math.pi / 2), (-32.5, 0.5, -math.pi / 2),
        (-29.5, -0.5, math.pi / 2), (-29.5, 0.5, math.pi / 2),
    ]
    for ax_, ay_, heading in arrows:
        areg = region(ax_ - 2.4, ax_ + 2.4, ay_ - 2.4, ay_ + 2.4)
        paint(areg, m_arrow(areg, ax_, ay_, heading), C_WHITE, alpha=0.90, wear=0.8)

    # zebra crossings on the two horizontal straights (bars run along the travel direction)
    def zebra(cx, cy, along_x=True, half_depth=1.75, half_width=3.15):
        reg = region(cx - half_depth - 0.1, cx + half_depth + 0.1, cy - half_width - 0.1, cy + half_width + 0.1)
        sl_, XX_, YY_ = reg
        if along_x:
            bar = (((YY_ - (cy - half_width)) % 1.0) <= 0.52).astype(np.float32)
            inside = ((np.abs(XX_ - cx) <= half_depth) & (np.abs(YY_ - cy) <= half_width)).astype(np.float32)
        else:
            bar = (((XX_ - (cx - half_width)) % 1.0) <= 0.52).astype(np.float32)
            inside = ((np.abs(YY_ - cy) <= half_depth) & (np.abs(XX_ - cx) <= half_width)).astype(np.float32)
        paint(reg, bar * inside, C_WHITE, alpha=0.90, wear=0.85)

    zebra(0.0, 19.0, along_x=True)
    zebra(0.0, -19.0, along_x=True)
    # stop lines before the bottom crossing (into +x lane) and top crossing
    for reg, x0, y0, x1, y1 in [
        (region(-2.6, -1.9, -22.3, -19.1), -2.25, -22.3, -2.25, -19.1),
        (region(1.9, 2.6, 15.9, 19.1), 2.25, 15.9, 2.25, 19.1),
    ]:
        paint(reg, m_band(reg, x0, y0, x1, y1, 0.42), C_WHITE, alpha=0.9, wear=0.85)

    # ════════════════ 2) centre assembly station ════════════════
    # yellow corner brackets (14.4 m square, 2.4 m legs, 0.34 m wide)
    half = 7.2
    leg = 2.4
    for sx_ in (-1.0, 1.0):
        for sy_ in (-1.0, 1.0):
            xa, xb = sorted((sx_ * half, sx_ * (half - leg)))
            ya, yb = sorted((sy_ * half, sy_ * (half - leg)))
            reg = region(xa - 0.3, xb + 0.3, sy_ * half - 0.3, sy_ * half + 0.3)
            paint(reg, m_band(reg, sx_ * half, sy_ * half, sx_ * (half - leg), sy_ * half, 0.34), C_YELLOW, alpha=0.95, wear=0.6)
            reg = region(sx_ * half - 0.3, sx_ * half + 0.3, ya - 0.3, yb + 0.3)
            paint(reg, m_band(reg, sx_ * half, sy_ * half, sx_ * half, sy_ * (half - leg), 0.34), C_YELLOW, alpha=0.95, wear=0.6)
    # centre crosshair
    reg = region(-3.6, 3.6, -0.4, 0.4)
    paint(reg, m_band(reg, -3.4, 0.0, 3.4, 0.0, 0.22), C_YELLOW, alpha=0.95, wear=0.5)
    reg = region(-0.4, 0.4, -3.6, 3.6)
    paint(reg, m_band(reg, 0.0, -3.4, 0.0, 3.4, 0.22), C_YELLOW, alpha=0.95, wear=0.5)
    # dashed white ring r = 4.7 m
    creg = region(-5.1, 5.1, -5.1, 5.1)
    sl_, XX_, YY_ = creg
    rad = np.hypot(XX_, YY_)
    ang = np.arctan2(YY_, XX_)
    ring = (1.0 - smoothstep(0.055, 0.095, np.abs(rad - 4.7))) * (((np.mod(ang * 4.7, 1.9)) <= 1.15).astype(np.float32))
    paint(creg, ring, C_WHITE, alpha=0.85, wear=0.75)

    # ════════════════ 3) hazard hatching ════════════════

    def hazard_box(x0, x1, y0, y1, border=0.26, pitch=0.9, alpha=0.92, border_only=False):
        reg = region(x0 - 0.1, x1 + 0.1, y0 - 0.1, y1 + 0.1)
        sl_, XX_, YY_ = reg
        if XX_ is None:
            return
        inside = (XX_ >= x0) & (XX_ <= x1) & (YY_ >= y0) & (YY_ <= y1)
        stripe = (((XX_ + YY_) / pitch) % 1.0) < 0.5
        edge_d = np.minimum(np.minimum(XX_ - x0, x1 - XX_), np.minimum(YY_ - y0, y1 - YY_))
        if border_only:
            paint(reg, (inside & (edge_d <= border)).astype(np.float32), C_YELLOW, alpha=alpha, wear=0.55)
        else:
            paint(reg, inside.astype(np.float32), C_YELLOW, alpha=alpha, wear=0.6)
            paint(reg, (inside & stripe).astype(np.float32), C_BLACK, alpha=alpha, wear=0.6)
            # crisp yellow frame around it
            frame = inside & (edge_d <= border)
            paint(reg, frame.astype(np.float32), C_YELLOW, alpha=0.95, wear=0.5)

    # door apron (y = +36 wall side is the big door)
    hazard_box(-27.4, 27.4, 33.0, 35.5)
    # equipment bays / exclusion outlines on the floor
    hazard_box(-43.0, -39.2, 14.0, 30.0, border_only=True, border=0.24)
    hazard_box(39.2, 43.0, 14.0, 30.0, border_only=True, border=0.24)
    hazard_box(-43.0, -39.2, 10.0, 13.0, border_only=True, border=0.24)
    # fire point outline near the near wall (red box)
    freg = region(-15.0, -9.0, -35.5, -31.0)
    sl_, XX_, YY_ = freg
    f_inside = (XX_ >= -14.6) & (XX_ <= -9.6) & (YY_ >= -35.2) & (YY_ <= -31.4)
    f_edge = np.minimum(np.minimum(XX_ + 14.6, -9.6 - XX_), np.minimum(YY_ + 35.2, -31.4 - YY_))
    paint(freg, (f_inside & (f_edge <= 0.2)).astype(np.float32), C_RED, alpha=0.9, wear=0.5)

    # ════════════════ 4) pedestrian walkways (green) ════════════════
    for sgn in (-1.0, 1.0):
        xa, xb = sorted((sgn * 36.4, sgn * 38.6))
        reg = region(xa - 0.2, xb + 0.2, -35.3, 35.3)
        sl_, XX_, YY_ = reg
        inside = ((XX_ >= xa) & (XX_ <= xb) & (YY_ >= -35.0) & (YY_ <= 35.0)).astype(np.float32)
        paint(reg, inside, C_GREEN, alpha=0.88, wear=0.75)
        # white edge lines
        for ex in (xa + 0.09, xb - 0.09):
            lreg = region(ex - 0.2, ex + 0.2, -35.3, 35.3)
            paint(lreg, m_band(lreg, ex, -35.0, ex, 35.0, 0.16), C_WHITE, alpha=0.9, wear=0.7)

    # ════════════════ 5) crane / platform work-zone boundary ════════════════
    for sgn in (-1.0, 1.0):
        lx = sgn * 40.7
        reg = region(lx - 0.35, lx + 0.35, -34.0, 8.0)
        paint(reg, m_band(reg, lx, -33.6, lx, 7.6, 0.22), C_YELLOW, alpha=0.92, wear=0.7)
        # short return into the wall at both ends of the platform runs
        reg = region(lx - 0.3, sgn * 47.9, 7.3, 8.0)
        paint(reg, m_band(reg, lx, 7.7, sgn * 47.8, 7.7, 0.22), C_YELLOW, alpha=0.92, wear=0.7)

    # ════════════════ 6) floor drains (steel grating strips) ════════════════
    for sgn in (-1.0, 1.0):
        xa, xb = sorted((sgn * 34.90, sgn * 35.34))
        reg = region(xa - 0.12, xb + 0.12, -35.0, 35.0)
        sl_, XX_, YY_ = reg
        inside = ((XX_ >= xa) & (XX_ <= xb) & (YY_ >= -34.8) & (YY_ <= 34.8)).astype(np.float32)
        # dark recess
        m3 = inside[..., None]
        alb[sl_] = alb[sl_] * (1.0 - m3) + np.array([0.13, 0.14, 0.15], np.float32) * m3
        rough[sl_] = rough[sl_] * (1.0 - inside) + 0.48 * inside
        metal[sl_] = metal[sl_] * (1.0 - inside) + 0.65 * inside
        height[sl_] -= 0.9 * inside
        # grate bars across the strip
        bars = inside * ((((YY_ + 34.8) % 0.26) <= 0.08).astype(np.float32))
        m3 = bars[..., None]
        alb[sl_] = alb[sl_] * (1.0 - m3) + np.array([0.36, 0.37, 0.38], np.float32) * m3
        height[sl_] += 0.6 * bars
        # concrete kerb line either side
        for ex in (xa - 0.06, xb + 0.06):
            kreg = region(ex - 0.2, ex + 0.2, -35.0, 35.0)
            paint(kreg, m_band(kreg, ex, -34.8, ex, 34.8, 0.12), np.array([0.38, 0.38, 0.37], np.float32), alpha=0.6)

    # ── write maps ──
    os.makedirs(tex_dir, exist_ok=True)
    alb8 = pack_albedo(alb)
    save_png(os.path.join(tex_dir, "floor_albedo.png"), alb8)

    h2 = downsample2(height)
    save_png(os.path.join(tex_dir, "floor_normal.png"), normal_from_height(h2, strength=2.4))

    ao2 = downsample2(ao)
    r2 = downsample2(rough)
    m2 = downsample2(metal)
    save_png(os.path.join(tex_dir, "floor_orm.png"), pack_orm(ao2, r2, m2))
    return {
        "albedo": os.path.join(tex_dir, "floor_albedo.png"),
        "normal": os.path.join(tex_dir, "floor_normal.png"),
        "orm": os.path.join(tex_dir, "floor_orm.png"),
    }


# ── wall cladding: 1024² tile, 12 m x 12 m ────────────────────────────────────────────────────────────

WALL_PX = 1024
WALL_TILE_M = 12.0


def make_wall_maps(tex_dir, seed=7202):
    rng = np.random.default_rng(seed)
    S = WALL_PX
    yy, xx = np.mgrid[0:S, 0:S].astype(np.float32)
    px_per_m = S / WALL_TILE_M
    col = xx + 0.5
    row = yy + 0.5

    # corrugated ribs: 40 ribs per 12 m tile (0.30 m pitch)
    pitch = S / 40.0
    rib = 0.5 + 0.5 * np.cos(2.0 * math.pi * (col % pitch) / pitch)
    rib_h = smoothstep(0.15, 0.95, rib)

    # panel seams every 3 m (4 panels per tile), horizontal lap seam every 6 m
    seam_x = np.zeros((S, S), np.float32)
    for k in range(4):
        cx_ = k * (S // 4)
        seam_x = np.maximum(seam_x, np.exp(-((((col - cx_) + S / 2) % S - S / 2) / 1.6) ** 2))
    seam_y = np.zeros((S, S), np.float32)
    for k in range(2):
        ry_ = k * (S // 2)
        seam_y = np.maximum(seam_y, np.exp(-((((row - ry_) + S / 2) % S - S / 2) / 1.7) ** 2))

    # bolt heads along the vertical seams
    bolt = np.zeros((S, S), np.float32)
    for k in range(4):
        cx_ = (k * (S // 4)) % S
        for by_ in range(0, S, 64):
            for off in (-7.0, 7.0):
                dxb = ((col - cx_ - off + S / 2) % S) - S / 2
                dyb = ((row - by_ - 32 + S / 2) % S) - S / 2
                bolt = np.maximum(bolt, 1.0 - smoothstep(2.0, 3.6, np.hypot(dxb, dyb)))

    clouds = fbm(rng, S, S, 5, 5, 4, tile=True)
    mottle = fbm(rng, S, S, 32, 32, 3, tile=True)
    grain = fbm(rng, S, S, 160, 160, 2, tile=True)

    panel_id = (np.floor(col / (S / 4))).astype(np.int32)
    panel_var = (rng.random(4).astype(np.float32) - 0.5) * 0.045

    base = 0.735 + 0.055 * (clouds - 0.5) + 0.035 * (mottle - 0.5) + 0.025 * (grain - 0.5) + panel_var[panel_id]
    base += 0.035 * (rib_h - 0.5)
    alb = np.empty((S, S, 3), np.float32)
    alb[..., 0] = base * 1.005
    alb[..., 1] = base * 1.000
    alb[..., 2] = base * 0.985

    # vertical dirt streaks running down from seams / bolts (periodic in y)
    streak = fbm(rng, S, S, 96, 3, 3, tile=True)
    streak_mask = np.clip((streak - 0.52) * 3.2, 0.0, 1.0) * (0.35 + 0.65 * smoothstep(0.35, 0.95, seam_x))
    alb *= (1.0 - 0.16 * streak_mask)[..., None]

    # rust weeping under bolts (brownish) — strongest just below each bolt row
    rust = np.zeros((S, S), np.float32)
    for k in range(4):
        cx_ = (k * (S // 4)) % S
        for by_ in range(0, S, 64):
            dxb = ((col - cx_ + S / 2) % S) - S / 2
            dyb = (row - (by_ + 32)) % S
            drip = np.exp(-((dxb / 2.2) ** 2)) * np.exp(-(dyb / 16.0)) * (dyb > -1.0)
            rust = np.maximum(rust, drip)
    rust *= 0.35 + 0.65 * streak
    rust_color = np.array([0.52, 0.34, 0.22], np.float32)
    rust_a = np.clip(rust * 0.55, 0.0, 0.75)[..., None]
    alb = alb * (1.0 - rust_a) + rust_color * rust_a

    # seams and bolts
    alb *= (1.0 - 0.40 * np.maximum(seam_x, seam_y * 0.7))[..., None]
    alb *= (1.0 - 0.22 * bolt)[..., None]

    height = 0.5 + 0.62 * (rib_h - 0.5) - 0.55 * np.maximum(seam_x, seam_y * 0.8) + 0.30 * bolt + 0.05 * (grain - 0.5)
    rough = np.clip(0.50 + 0.10 * (mottle - 0.5) + 0.18 * rust + 0.10 * seam_x + 0.08 * streak_mask, 0.05, 1.0)
    metal = np.clip(0.22 - 0.12 * rust - 0.18 * streak_mask + 0.10 * bolt, 0.0, 1.0)
    ao = np.clip(1.0 - 0.28 * np.maximum(seam_x, seam_y) - 0.12 * (1.0 - rib_h), 0.0, 1.0)

    os.makedirs(tex_dir, exist_ok=True)
    save_png(os.path.join(tex_dir, "wall_albedo.png"), pack_albedo(alb))
    save_png(os.path.join(tex_dir, "wall_normal.png"), normal_from_height(downsample2(height) if S > 1024 else height, strength=2.2))
    save_png(os.path.join(tex_dir, "wall_orm.png"), pack_orm(ao, rough, metal))
    return {
        "albedo": os.path.join(tex_dir, "wall_albedo.png"),
        "normal": os.path.join(tex_dir, "wall_normal.png"),
        "orm": os.path.join(tex_dir, "wall_orm.png"),
    }


# ── generic painted metal plate: 1024² tile, 2 m x 2 m ───────────────────────────────────────────────

METAL_PX = 1024
METAL_TILE_M = 2.0


def make_metal_maps(tex_dir, seed=7303):
    rng = np.random.default_rng(seed)
    S = METAL_PX
    yy, xx = np.mgrid[0:S, 0:S].astype(np.float32)

    clouds = fbm(rng, S, S, 4, 4, 4, tile=True)
    mottle = fbm(rng, S, S, 24, 24, 3, tile=True)
    grain = fbm(rng, S, S, 160, 160, 2, tile=True)
    brushed = value_noise(rng, S, S, 8, 220, tile=True)

    base = 0.77 + 0.06 * (clouds - 0.5) + 0.045 * (mottle - 0.5) + 0.025 * (grain - 0.5) + 0.03 * (brushed - 0.5)
    alb = np.empty((S, S, 3), np.float32)
    alb[..., 0] = base * 1.00
    alb[..., 1] = base * 1.00
    alb[..., 2] = base * 1.01

    height = 0.5 + 0.08 * (grain - 0.5) + 0.05 * (mottle - 0.5)
    rough = np.clip(0.48 + 0.12 * (mottle - 0.5) + 0.05 * (grain - 0.5), 0.05, 1.0).astype(np.float32)
    metal = np.clip(0.72 + 0.10 * (clouds - 0.5), 0.0, 1.0).astype(np.float32)
    ao = np.ones((S, S), np.float32)

    # scratches (thin lines, some lighter bare-metal, some dark grime)
    for _ in range(90):
        x0 = float(rng.uniform(0, S))
        y0 = float(rng.uniform(0, S))
        ang = float(rng.uniform(0, math.tau))
        length = float(rng.uniform(20, 180))
        x1 = x0 + math.cos(ang) * length
        y1 = y0 + math.sin(ang) * length
        w = float(rng.uniform(0.7, 1.8))
        bx0 = int(max(0, min(x0, x1) - 4))
        bx1 = int(min(S, max(x0, x1) + 5))
        by0 = int(max(0, min(y0, y1) - 4))
        by1 = int(min(S, max(y0, y1) + 5))
        if bx1 <= bx0 or by1 <= by0:
            continue
        XX = xx[by0:by1, bx0:bx1]
        YY = yy[by0:by1, bx0:bx1]
        d, _t = _line_dist(XX, YY, x0, y0, x1, y1)
        m = 1.0 - smoothstep(w * 0.4, w + 0.6, d)
        bright = float(rng.uniform(-0.07, 0.10))
        alb[by0:by1, bx0:bx1] = np.clip(
            alb[by0:by1, bx0:bx1] + bright * m[..., None], 0.0, 1.0
        )
        height[by0:by1, bx0:bx1] -= 0.25 * m
        rough[by0:by1, bx0:bx1] = rough[by0:by1, bx0:bx1] * (1.0 - m) + (0.28 if bright > 0 else 0.70) * m

    # grime patches and specks
    grime = np.clip((fbm(rng, S, S, 10, 10, 3, tile=True) - 0.58) * 3.5, 0.0, 1.0)
    alb *= (1.0 - 0.16 * grime)[..., None]
    rough = np.clip(rough + 0.16 * grime, 0.05, 1.0)
    metal = np.clip(metal - 0.14 * grime, 0.0, 1.0)
    speck = np.clip((fbm(rng, S, S, 90, 90, 2, tile=True) - 0.74) * 6.0, 0.0, 1.0)
    alb *= (1.0 - 0.10 * speck)[..., None]

    os.makedirs(tex_dir, exist_ok=True)
    save_png(os.path.join(tex_dir, "metal_albedo.png"), pack_albedo(alb))
    save_png(os.path.join(tex_dir, "metal_normal.png"), normal_from_height(height, strength=1.6))
    save_png(os.path.join(tex_dir, "metal_orm.png"), pack_orm(ao, rough, metal))
    return {
        "albedo": os.path.join(tex_dir, "metal_albedo.png"),
        "normal": os.path.join(tex_dir, "metal_normal.png"),
        "orm": os.path.join(tex_dir, "metal_orm.png"),
    }


# ── fictional TSP placeholder flag: 1520 x 800 (1.9 : 1) ─────────────────────────────────────────────
#
# White field, flat solid-black mark: a planet disc with an upright rocket tucked against its right side;
# the rocket's exhaust trail spirals once around the planet (tightening as it goes) so rocket + trail +
# planet read as one compact connected icon.  The "TSP" wordmark sits underneath in
# Achieve Bold (SIL OFL 1.1, tools/blender/fonts/Achieve-Bold.ttf) — an open-licensed geometric face
# inspired by NASA's 1975 "worm" logotype (the worm itself is a hand-drawn mark, not a font; Nasalization
# is free-as-in-desktop-license only and forbids embedding, so an OFL face is used instead).

FLAG_W = 1520
FLAG_H = 800
FLAG_FONT_PATH = os.path.join(_HERE, "fonts", "Achieve-Bold.ttf")


def _downsample_ss(mask, ss):
    h = mask.shape[0] // ss
    w = mask.shape[1] // ss
    return mask.reshape(h, ss, w, ss).mean(axis=(1, 3))


def _text_mask_1x(text, cap_height, font_path, center_x, center_y, canvas_w=FLAG_W, canvas_h=FLAG_H,
                  spacing=1.0, ss=3):
    """Rasterize a Blender FONT curve to an antialiased coverage mask (canvas_h x canvas_w float 0..1).

    The glyph outlines are tessellated by Blender (so no PIL/TTF parser is needed), rasterized by even-odd
    polygon fill at ss x ss supersampling inside a tight box around the text and box-filtered down.
    """
    import bpy

    if not os.path.exists(font_path):
        raise FileNotFoundError("flag font not found: " + font_path)
    curve = bpy.data.curves.new("_flag_txt", type="FONT")
    curve.body = text
    curve.size = 1.0
    curve.extrude = 0.0
    curve.bevel_depth = 0.0
    curve.align_x = "CENTER"
    curve.align_y = "CENTER"
    curve.space_character = spacing
    curve.resolution_u = 12
    curve.fill_mode = "FRONT"
    curve.font = bpy.data.fonts.load(font_path, check_existing=True)
    obj = bpy.data.objects.new("_flag_txt", curve)
    bpy.context.scene.collection.objects.link(obj)
    deps = bpy.context.evaluated_depsgraph_get()
    ev = obj.evaluated_get(deps)
    mesh = ev.to_mesh()
    verts = [(v.co.x, v.co.y) for v in mesh.vertices]
    faces = [tuple(p.vertices) for p in mesh.polygons]
    ev.to_mesh_clear()
    bpy.data.objects.remove(obj, do_unlink=True)
    bpy.data.curves.remove(curve)
    if not verts or not faces:
        raise RuntimeError("flag text produced no geometry: " + text)

    vx = [p[0] for p in verts]
    vy = [p[1] for p in verts]
    scale = cap_height / (max(vy) - min(vy))
    cx = 0.5 * (min(vx) + max(vx))
    cy = 0.5 * (min(vy) + max(vy))
    pts = [((p[0] - cx) * scale + center_x, center_y - (p[1] - cy) * scale) for p in verts]

    min_x = max(0, int(math.floor(min(p[0] for p in pts))) - 1)
    max_x = min(canvas_w, int(math.ceil(max(p[0] for p in pts))) + 2)
    min_y = max(0, int(math.floor(min(p[1] for p in pts))) - 1)
    max_y = min(canvas_h, int(math.ceil(max(p[1] for p in pts))) + 2)
    w = max_x - min_x
    h = max_y - min_y
    big = np.zeros((h * ss, w * ss), np.float32)
    for f in faces:
        fp = [((pts[i][0] - min_x) * ss, (pts[i][1] - min_y) * ss) for i in f]
        fx0 = max(0, int(math.floor(min(p[0] for p in fp))) - 1)
        fx1 = min(w * ss, int(math.ceil(max(p[0] for p in fp))) + 2)
        fy0 = max(0, int(math.floor(min(p[1] for p in fp))) - 1)
        fy1 = min(h * ss, int(math.ceil(max(p[1] for p in fp))) + 2)
        if fx1 <= fx0 or fy1 <= fy0:
            continue
        yy, xx = np.mgrid[fy0:fy1, fx0:fx1].astype(np.float32)
        inside = polygon_mask(xx + 0.5, yy + 0.5, fp)
        sub = big[fy0:fy1, fx0:fx1]
        sub[inside] = 1.0
    out = np.zeros((canvas_h, canvas_w), np.float32)
    out[min_y:max_y, min_x:max_x] = _downsample_ss(big, ss)
    return out


def make_flag_map(tex_dir, seed=7404):
    rng = np.random.default_rng(seed)
    W, H = FLAG_W, FLAG_H
    ss = 3
    Ws, Hs = W * ss, H * ss
    xs = ((np.arange(Ws, dtype=np.float32) + 0.5) / ss)[None, :]
    ys = ((np.arange(Hs, dtype=np.float32) + 0.5) / ss)[:, None]

    # ── planet disc (flat solid) ──
    pcx, pcy, pr = 730.0, 290.0, 105.0
    dx = xs - pcx
    dy = ys - pcy
    planet = (dx * dx + dy * dy) <= pr * pr

    # ── rocket exhaust trail: a spiral that wraps once around the planet, tightening as it goes ──
    r0, r1 = 150.0, 116.0
    t0 = math.asin(25.0 / r0)                # spiral start: just below-right of the disc, under the nozzle
    span = math.radians(325.0)               # wraps 325 deg; the last 35 deg are covered by the rocket itself
    rad = np.sqrt(dx * dx + dy * dy)
    ang = np.arctan2(dy, dx)
    phi = np.mod(ang - t0, 2.0 * math.pi)    # 0 at the nozzle, growing clockwise (down, around, up)
    frac = np.clip(phi / span, 0.0, 1.0)
    r_t = r0 + (r1 - r0) * frac ** 1.1
    w_trail = 16.0 * (1.0 - frac) + 1.4
    ink = planet | ((phi <= span) & (np.abs(rad - r_t) <= w_trail))

    # ── rocket standing upright right beside the planet, nozzle exit at the spiral start ──
    nx0 = pcx + r0 * math.cos(t0)
    ny0 = pcy + r0 * math.sin(t0)
    lx = xs - nx0
    h = ny0 - ys                             # height above the nozzle exit (nose up)
    nose_t = np.clip((h - 187.0) / 71.3, 0.0, 1.0)
    hw_body = np.where(h <= 187.0, 29.5, 29.5 * (1.0 - nose_t ** 1.7) ** 0.62)
    body = (h >= 37.7) & (h <= 258.3) & (np.abs(lx) <= hw_body)
    window = (lx * lx + (h - 142.7) ** 2) <= (12.3 * 12.3)
    ink |= body & ~window
    ink |= polygon_mask(lx, h, [(24.6, 49.2), (59.0, 13.1), (24.6, 13.1)])       # swept fins
    ink |= polygon_mask(lx, h, [(-24.6, 49.2), (-59.0, 13.1), (-24.6, 13.1)])
    ink |= (h >= 0.0) & (h <= 29.5) & (np.abs(lx) <= 15.6 + 10.6 * (1.0 - h / 29.5))   # nozzle bell

    # ── four-point sparkles (flat) ──
    for (spx, spy, sr) in ((600.0, 152.0, 16.0), (962.0, 352.0, 13.0), (566.0, 408.0, 11.0)):
        fx = np.abs(xs - spx)
        fy = np.abs(ys - spy)
        ink |= (np.power(fx, 0.55) + np.power(fy, 0.55)) <= (sr ** 0.55)

    cover = _downsample_ss(ink.astype(np.float32), ss)

    # ── "TSP" wordmark below the icon ──
    text_cover = _text_mask_1x("TSP", 196.0, FLAG_FONT_PATH, 760.0, 614.0, W, H, spacing=1.06, ss=ss)
    cover = np.maximum(cover, text_cover)

    c_white = np.array([0.930, 0.932, 0.918], np.float32)
    c_black = np.array([0.050, 0.055, 0.062], np.float32)
    alb = c_white[None, None, :] * (1.0 - cover[..., None]) + c_black[None, None, :] * cover[..., None]

    # very light fabric character so the flat graphic still reads as cloth: weave, stitched seams, hem, shade
    yy, xx = np.mgrid[0:H, 0:W].astype(np.float32)
    col = xx + 0.5
    row = yy + 0.5
    weave = 1.0 + 0.012 * np.sin(col * math.pi) * np.sin(row * math.pi) + 0.020 * (fbm(rng, W, H, 16, 10, 3) - 0.5)
    alb *= weave[..., None]
    for sx_ in (W / 4.0, W / 2.0, 3.0 * W / 4.0):
        seam = np.exp(-(((col - sx_) / 1.3) ** 2))
        alb *= (1.0 - 0.045 * seam)[..., None]
    hem = np.zeros((H, W), np.float32)
    for ex in (7.0, W - 8.0):
        hem = np.maximum(hem, np.exp(-(((col - ex) / 2.2) ** 2)))
    for ey in (6.0, H - 7.0):
        hem = np.maximum(hem, np.exp(-(((row - ey) / 2.2) ** 2)))
    alb *= (1.0 - 0.05 * hem)[..., None]
    shade = 1.0 - 0.045 * (row / H) ** 1.5 - 0.025 * (col / W)
    alb *= shade[..., None]

    os.makedirs(tex_dir, exist_ok=True)
    save_png(os.path.join(tex_dir, "flag_albedo.png"), pack_albedo(alb))
    return {"albedo": os.path.join(tex_dir, "flag_albedo.png")}


def build_all(tex_dir=DEFAULT_TEX_DIR):
    os.makedirs(tex_dir, exist_ok=True)
    out = {}
    out["floor"] = make_floor_maps(tex_dir)
    out["wall"] = make_wall_maps(tex_dir)
    out["metal"] = make_metal_maps(tex_dir)
    out["flag"] = make_flag_map(tex_dir)
    for key, paths in out.items():
        for kind, path in paths.items():
            print(f"[vab-tex] {key}.{kind}: {os.path.basename(path)} {os.path.getsize(path) / 1024.0:.0f} KiB")
    return out


if __name__ == "__main__":
    build_all()
