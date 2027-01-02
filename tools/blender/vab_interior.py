"""VAB high-bay interior model for Project Turtle (`--vab` / `--vab-demo` in the Viewer).

Modelled live in Blender 5.3 through Blender MCP (`execute_blender_code`), matching the game room
`TSP.Core.Editor.VabRoom` (96 m wide x 72 m deep x 135 m high, floor at z=0, origin at floor centre).
Blender axes: +X = room width (east = +48 wall with the roll-up door / control-room side), +Y = depth
(the big high-bay door is on y = +36, the control-room mezzanine on y = -36), +Z = up.  glTF export converts
to Y-up, so in the Viewer x = Blender x, y = Blender z, z = -Blender y.

Contents:
  * floor slab with painted markings (texture-baked: road loop, crosswalks, hazard hatching, station
    crosshair, walkways, drains, oil/tire stains) plus 3D floor stencils
  * corrugated steel wall shell, H-columns + girts, lattice wall-truss columns, roof Warren trusses,
    purlins, ducts, sprinkler mains, cable tray, high-bay light fixtures
  * six-tier steel work-platform galleries with guard rails along both side walls, switchback stair
    towers in a deck opening, fixed ladders, under-deck lighting
  * glazed freight elevator tower against the east wall just past the +y end of the platform stack:
    steel frame + dark-glass curtain wall, 7 stops (floor + six galleries) with landing doors, call
    stations and illuminated floor numbers, landing bridges to the gallery decks, a lit car parked
    with open doors at the ground stop, rooftop machine room (louvers, service door, vent, beacon)
  * twin-girder overhead bridge crane: runway girders + rails, end trucks with wheels, box girders with
    stiffeners and dark end blocks, maintenance walkway, trolley with hoist drum/motor/gearbox, reevied
    cables, hook block + hook, hanging operator cab, beacons, "SWL 250 t" stencil
  * giant high-bay door (6 stacked leaves per side, stiffener ribs, guide rails, hoist sheaves, "HIGH BAY 1")
  * fictional TSP placeholder flag hung on the west wall with folded cloth: white field, flat black ringed
    planet + rocket icon, "TSP" wordmark in Achieve Bold (OFL 1.1, tools/blender/fonts)
  * near-wall control room window band + mezzanine gallery + stairs + equipment cabinets + EXIT doors
  * ground props: cones, tool chests, drums, gas-cylinder rack, pallets/crates, workbench, scissor lift,
    cable reel, rolling stairs, fire extinguisher boxes, safety/wall lettering

Materials / texture slots (10 new PNGs -> renderer texture table 83 -> 93 / 96):
  VabFloor  (floor albedo/normal/orm)     VabWall (wall albedo/normal/orm)
  VabMetal* (shared metal albedo/normal/orm, tinted via baseColorFactor + roughness/metallic factors)
  VabFlag   (flag albedo)                 plus untextured glass / emissive / wood / rubber / concrete.

Usage (live Blender via MCP):
    import vab_interior as v; v.build_all()
    v.export_gltf()
    v.render_preview("default")
"""

import math
import os
import sys

import bmesh
import bpy
from mathutils import Matrix, Vector

_HERE = os.path.dirname(os.path.abspath(__file__))
if _HERE not in sys.path:
    sys.path.insert(0, _HERE)
import vab_interior_tex as vt  # noqa: E402

ROOM_W, ROOM_D, ROOM_H = 96.0, 72.0, 135.0
HX, HY, HZ = 48.0, 36.0, 135.0
OUT_DIR = os.path.join(vt.ROOT, "data", "models", "vab-interior")
TEX_DIR = OUT_DIR
GLTF_PATH = os.path.join(OUT_DIR, "vab-interior.gltf")
COLLECTION = "VAB_Interior"

# ── shared layout constants ──────────────────────────────────────────────────────────────────────────

PLAT_D_IN = 6.4          # platform deck depth from the wall plane (m)
PLAT_D_OUT = 0.4
PLAT_Y0, PLAT_Y1 = -32.0, 6.0
GAP_Y0, GAP_Y1 = -22.0, -12.0     # deck opening that holds the switchback stair tower
LEVELS = (16.0, 32.0, 48.0, 64.0, 80.0, 96.0)
COL_YS = (-30.0, -18.0, -6.0, 6.0, 18.0, 30.0)
GIRT_Z = (5.5, 12.0, 24.0, 36.0, 48.0, 60.0, 72.0, 84.0, 96.0, 108.0, 120.0)
SEGMENTS = ((PLAT_Y0, GAP_Y0), (GAP_Y1, PLAT_Y1))

FLAG_Y0, FLAG_Y1 = 10.0, 32.4
FLAG_W = FLAG_Y1 - FLAG_Y0
FLAG_H = FLAG_W / 1.9
FLAG_Z0 = 46.0
FLAG_Z1 = FLAG_Z0 + FLAG_H
FLAG_X = -46.62      # hanging clear in front of the wall columns (column face at -47.0)

DOOR_HALF = 28.0
DOOR_TOP = 98.8

FONT_BOLD = r"C:\Windows\Fonts\arialbd.ttf"
FONT_IMPACT = r"C:\Windows\Fonts\impact.ttf"
FONT_COND = r"C:\Windows\Fonts\bahnschrift.ttf"


def px(sgn, d):
    """World x for a point `d` metres in from the side wall (x = +-48)."""
    return sgn * (HX - d)


# ── materials ────────────────────────────────────────────────────────────────────────────────────────


def _lin(c):
    """sRGB 0..1 -> linear."""
    def f(u):
        u = max(0.0, min(1.0, u))
        return u / 12.92 if u <= 0.04045 else ((u + 0.055) / 1.055) ** 2.4
    return (f(c[0]), f(c[1]), f(c[2]))


# `set`: texture set key from vab_interior_tex; `tint` linear RGB baseColorFactor; `rough`/`metal`
# multiply the ORM texture (glTF factors).  Plain entries carry `color` (linear) / `emissive` (linear).
MATERIALS = {
    "VabFloor": dict(set="floor", tint=(1.0, 1.0, 1.0), rough=1.0, metal=1.0),
    "VabWall": dict(set="wall", tint=(1.0, 1.0, 1.0), rough=1.0, metal=1.0),
    "VabMetalGalv": dict(set="metal", tint=_lin((0.84, 0.86, 0.89)), rough=0.80, metal=1.0),
    "VabMetalGray": dict(set="metal", tint=_lin((0.56, 0.59, 0.63)), rough=1.0, metal=0.40),
    "VabMetalDark": dict(set="metal", tint=_lin((0.27, 0.29, 0.33)), rough=1.0, metal=0.45),
    "VabMetalYellow": dict(set="metal", tint=_lin((0.93, 0.70, 0.10)), rough=0.95, metal=0.18),
    "VabMetalOrange": dict(set="metal", tint=_lin((0.92, 0.40, 0.07)), rough=0.95, metal=0.18),
    "VabMetalRed": dict(set="metal", tint=_lin((0.68, 0.11, 0.09)), rough=0.95, metal=0.20),
    "VabMetalBlue": dict(set="metal", tint=_lin((0.14, 0.31, 0.58)), rough=0.95, metal=0.30),
    "VabMetalWhite": dict(set="metal", tint=_lin((0.86, 0.87, 0.86)), rough=0.95, metal=0.22),
    "VabMetalGreen": dict(set="metal", tint=_lin((0.16, 0.42, 0.24)), rough=0.95, metal=0.22),
    "VabFlag": dict(set="flag", tint=(1.0, 1.0, 1.0), rough=1.0, metal=0.0, double_sided=True),
    "VabGlassDark": dict(color=_lin((0.05, 0.07, 0.10)), rough=0.07, metal=0.45),
    "VabConcrete": dict(color=_lin((0.48, 0.48, 0.46)), rough=0.90, metal=0.0),
    "VabWood": dict(color=_lin((0.55, 0.42, 0.27)), rough=0.85, metal=0.0),
    "VabRubber": dict(color=_lin((0.05, 0.05, 0.055)), rough=0.92, metal=0.0),
    "VabEmissiveWarm": dict(color=(0.0, 0.0, 0.0), emissive=(1.0, 0.80, 0.52), rough=1.0, metal=0.0),
    "VabEmissiveWhite": dict(color=(0.0, 0.0, 0.0), emissive=(0.95, 0.94, 0.90), rough=1.0, metal=0.0),
    "VabEmissiveRed": dict(color=(0.0, 0.0, 0.0), emissive=(0.90, 0.04, 0.02), rough=1.0, metal=0.0),
    "VabEmissiveGreen": dict(color=(0.0, 0.0, 0.0), emissive=(0.06, 0.72, 0.18), rough=1.0, metal=0.0),
    "VabEmissiveBlue": dict(color=(0.0, 0.0, 0.0), emissive=(0.10, 0.32, 0.90), rough=1.0, metal=0.0),
}

MAT_SPEC = MATERIALS  # alias used by the JSON patch

# ── mesh buffers ─────────────────────────────────────────────────────────────────────────────────────

_BUFS = {}
_OBJECTS = []


def buf(mat):
    b = _BUFS.get(mat)
    if b is None:
        b = {"name": "vab_" + mat, "verts": [], "faces": []}
        _BUFS[mat] = b
    return b


class BufProxy:
    """Thin handle so primitives can append into one material group."""

    def __init__(self, key):
        self.key = key

    @property
    def verts(self):
        return _BUFS[self.key]["verts"]

    @property
    def faces(self):
        return _BUFS[self.key]["faces"]

    def add_face(self, pts):
        b = buf(self.key)
        base = len(b["verts"])
        for p in pts:
            b["verts"].append((float(p[0]), float(p[1]), float(p[2])))
        b["faces"].append(tuple(range(base, base + len(pts))))

    def add_raw(self, verts, faces):
        b = buf(self.key)
        base = len(b["verts"])
        for p in verts:
            b["verts"].append((float(p[0]), float(p[1]), float(p[2])))
        for f in faces:
            b["faces"].append(tuple(base + i for i in f))


def mb(mat):
    """BufProxy for a material key."""
    return BufProxy(mat)


# ── primitives ───────────────────────────────────────────────────────────────────────────────────────

def _identity(x, y, z):
    return (x, y, z)


def _box_local(g, P, x0, x1, y0, y1, z0, z1, faces="all"):
    if x0 > x1:
        x0, x1 = x1, x0
    if y0 > y1:
        y0, y1 = y1, y0
    if z0 > z1:
        z0, z1 = z1, z0
    if faces in ("all", "sides"):
        g.add_face([P(x0, y0, z0), P(x1, y0, z0), P(x1, y0, z1), P(x0, y0, z1)])  # -Y
        g.add_face([P(x1, y1, z0), P(x0, y1, z0), P(x0, y1, z1), P(x1, y1, z1)])  # +Y
        g.add_face([P(x0, y1, z0), P(x0, y0, z0), P(x0, y0, z1), P(x0, y1, z1)])  # -X
        g.add_face([P(x1, y0, z0), P(x1, y1, z0), P(x1, y1, z1), P(x1, y0, z1)])  # +X
    if faces == "all":
        g.add_face([P(x0, y0, z0), P(x0, y1, z0), P(x1, y1, z0), P(x1, y0, z0)])  # -Z
        g.add_face([P(x0, y0, z1), P(x1, y0, z1), P(x1, y1, z1), P(x0, y1, z1)])  # +Z


def box(g, x0, x1, y0, y1, z0, z1, faces="all"):
    _box_local(g, _identity, x0, x1, y0, y1, z0, z1, faces)


def box_rot(g, cx, cy, z0, z1, sx, sy, angle):
    ca, sa = math.cos(angle), math.sin(angle)

    def P(x, y, z):
        return (cx + x * ca - y * sa, cy + x * sa + y * ca, z)

    _box_local(g, P, -sx * 0.5, sx * 0.5, -sy * 0.5, sy * 0.5, z0, z1)


def quad(g, p0, p1, p2, p3):
    g.add_face([p0, p1, p2, p3])


def _frame(p0, p1, ref=(0.0, 0.0, 1.0)):
    o = Vector(p0)
    a = Vector(p1) - o
    L = a.length
    if L < 1e-9:
        return None
    a.normalize()
    r = Vector(ref)
    if abs(r.dot(a)) > 0.95:
        r = Vector((1.0, 0.0, 0.0)) if abs(a.x) < 0.9 else Vector((0.0, 1.0, 0.0))
    u = (r - a * r.dot(a)).normalized()
    s = u.cross(a)  # s x u = a -> right-handed (s, u, a)
    return o, s, u, a, L


def bar(g, p0, p1, w, h, ref=(0.0, 0.0, 1.0)):
    """Rectangular-section prism from p0 to p1: `w` across the side axis, `h` across the up-ish axis."""
    f = _frame(p0, p1, ref)
    if f is None:
        return
    o, s, u, a, L = f

    def P(x, y, z):
        return tuple(o + s * x + u * y + a * z)

    _box_local(g, P, -w * 0.5, w * 0.5, -h * 0.5, h * 0.5, 0.0, L)


def cyl(g, p0, p1, r0, seg=12, r1=None, caps=True, ref=(0.0, 0.0, 1.0)):
    if r1 is None:
        r1 = r0
    f = _frame(p0, p1, ref)
    if f is None:
        return
    o, s, u, a, L = f
    ang = [2.0 * math.pi * i / seg for i in range(seg)]
    ring0 = [tuple(o + s * (r0 * math.cos(t)) + u * (r0 * math.sin(t))) for t in ang]
    ring1 = [tuple(o + a * L + s * (r1 * math.cos(t)) + u * (r1 * math.sin(t))) for t in ang]
    base = len(buf(g.key)["verts"])
    b = buf(g.key)
    for p in ring0 + ring1:
        b["verts"].append((float(p[0]), float(p[1]), float(p[2])))
    for i in range(seg):
        j = (i + 1) % seg
        b["faces"].append((base + i, base + j, base + seg + j, base + seg + i))
    if caps:
        b["faces"].append(tuple(base + i for i in range(seg - 1, -1, -1)))  # -a cap
        b["faces"].append(tuple(base + seg + i for i in range(seg)))         # +a cap


def tube(g, pts, radius, seg=10, caps=True):
    """Swept circular tube along a polyline with a fixed-up frame (good for cables / hooks)."""
    rings = []
    prev_s = None
    n = len(pts)
    for i, p in enumerate(pts):
        p = Vector(p)
        if i == 0:
            t = Vector(pts[1]) - p
        elif i == n - 1:
            t = p - Vector(pts[i - 1])
        else:
            t = Vector(pts[i + 1]) - Vector(pts[i - 1])
        if t.length < 1e-9:
            t = Vector((0, 0, 1))
        t.normalize()
        if prev_s is None:
            ref = Vector((0.0, 0.0, 1.0)) if abs(t.z) < 0.9 else Vector((1.0, 0.0, 0.0))
            s = ref.cross(t).normalized()
            u = t.cross(s)
        else:
            s = (prev_s - t * prev_s.dot(t))
            if s.length < 1e-6:
                s = Vector((1.0, 0.0, 0.0))
            s.normalize()
            u = t.cross(s)
        prev_s = s
        ring = [tuple(p + s * (radius * math.cos(2 * math.pi * k / seg)) + u * (radius * math.sin(2 * math.pi * k / seg)))
                for k in range(seg)]
        rings.append(ring)
    b = buf(g.key)
    base = len(b["verts"])
    for ring in rings:
        for p in ring:
            b["verts"].append((float(p[0]), float(p[1]), float(p[2])))
    for ri in range(n - 1):
        a0 = base + ri * seg
        a1 = base + (ri + 1) * seg
        for k in range(seg):
            k2 = (k + 1) % seg
            b["faces"].append((a0 + k, a0 + k2, a1 + k2, a1 + k))
    if caps:
        b["faces"].append(tuple(base + k for k in range(seg - 1, -1, -1)))
        b["faces"].append(tuple(base + (n - 1) * seg + k for k in range(seg)))


def cone(g, cx, cy, z0, r0, r1, seg=16):
    cyl(g, (cx, cy, z0), (cx, cy, z0 + (r0 - r1) * 0.0 + 0.0001) if False else (cx, cy, z0 + 1e-3), r0, seg, r1)


def cone_axis(g, cx, cy, z0, z1, r0, r1, seg=16):
    cyl(g, (cx, cy, z0), (cx, cy, z1), r0, seg, r1)


# ── text helpers ─────────────────────────────────────────────────────────────────────────────────────

_FONT_CACHE = {}


def _font(path):
    if path is None:
        return None
    f = _FONT_CACHE.get(path)
    if f is None:
        f = bpy.data.fonts.load(path, check_existing=True)
        _FONT_CACHE[path] = f
    return f


def _text_mesh(text, size, font_path, extrude, bevel, spacing, resolution):
    curve = bpy.data.curves.new("_vab_tmp_text", type="FONT")
    curve.body = text
    curve.size = size
    curve.extrude = extrude
    curve.bevel_depth = bevel
    curve.bevel_resolution = 1
    curve.align_x = "CENTER"
    curve.align_y = "CENTER"
    curve.space_character = spacing
    curve.resolution_u = resolution
    curve.fill_mode = "BOTH" if extrude > 0 else "FRONT"
    f = _font(font_path)
    if f is not None:
        curve.font = f
    obj = bpy.data.objects.new("_vab_tmp_text", curve)
    bpy.context.scene.collection.objects.link(obj)
    deps = bpy.context.evaluated_depsgraph_get()
    ev = obj.evaluated_get(deps)
    mesh = ev.to_mesh()
    verts = [tuple(v.co) for v in mesh.vertices]
    faces = [tuple(p.vertices) for p in mesh.polygons]
    ev.to_mesh_clear()
    bpy.data.objects.remove(obj, do_unlink=True)
    bpy.data.curves.remove(curve)
    return verts, faces


def _mat_floor(x, y, z):
    return Matrix.Translation((x, y, z))


def _mat_wall(origin, facing):
    """Text plane on a wall: `facing` is '+x', '-x', '+y' or '-y' (outward normal into the room)."""
    ox, oy, oz = origin
    if facing == "-y":      # wall y = +36 (door wall), viewer looks +y: right = +x
        cols = ((1, 0, 0), (0, 0, 1), (0, -1, 0))
    elif facing == "+y":    # wall y = -36 (control room wall), viewer looks -y: right = -x
        cols = ((-1, 0, 0), (0, 0, 1), (0, 1, 0))
    elif facing == "+x":    # wall x = -48 (flag wall), viewer looks -x: right = +y
        cols = ((0, 1, 0), (0, 0, 1), (1, 0, 0))
    elif facing == "-x":    # wall x = +48, viewer looks +x: right = -y
        cols = ((0, -1, 0), (0, 0, 1), (-1, 0, 0))
    else:
        raise ValueError(facing)
    m = Matrix.Identity(4)
    for ci, col in enumerate(cols):
        m[0][ci], m[1][ci], m[2][ci] = col
    m[0][3], m[1][3], m[2][3] = ox, oy, oz
    return m


def add_text(g, text, origin, facing, size=1.0, font=FONT_BOLD, extrude=0.03, bevel=0.0, spacing=1.0, rot_z=0.0):
    """Append extruded 3D text to material group `g`. `facing` as in _mat_wall, or 'floor' (lying flat)."""
    verts, faces = _text_mesh(text, size, font, extrude, bevel, spacing, 3)
    if facing == "floor":
        m = Matrix.Translation(origin) @ Matrix.Rotation(rot_z, 4, "Z")
    else:
        m = _mat_wall(origin, facing)
    verts2 = [tuple(m @ Vector(v)) for v in verts]
    g.add_raw(verts2, faces)


# ── shell: floor, walls, ceiling ─────────────────────────────────────────────────────────────────────

def build_shell():
    quad(mb("VabFloor"), (-HX, -HY, 0.0), (HX, -HY, 0.0), (HX, HY, 0.0), (-HX, HY, 0.0))

    w = mb("VabWall")
    quad(w, (-HX, -HY, 0.0), (-HX, HY, 0.0), (-HX, HY, HZ), (-HX, -HY, HZ))      # west wall, faces +x
    quad(w, (HX, HY, 0.0), (HX, -HY, 0.0), (HX, -HY, HZ), (HX, HY, HZ))          # east wall, faces -x
    quad(w, (-HX, HY, 0.0), (HX, HY, 0.0), (HX, HY, HZ), (-HX, HY, HZ))          # door wall, faces -y
    quad(w, (HX, -HY, 0.0), (-HX, -HY, 0.0), (-HX, -HY, HZ), (HX, -HY, HZ))      # control wall, faces +y

    quad(mb("VabMetalGray"), (-HX, -HY, HZ), (-HX, HY, HZ), (HX, HY, HZ), (HX, -HY, HZ))  # ceiling, faces -z


# ── wall structure: columns, wall girts, lattice wall-truss columns, braces ──────────────────────────

def _lattice_column(y_wall, sign_y, xc, z0=0.0, z1=HZ, gap=0.55, panel=3.2):
    g = mb("VabMetalGray")
    y_in = y_wall + sign_y * 0.62
    ya, yb = sorted((y_in, y_in - sign_y * 0.36))
    for sxx in (-gap, gap):
        box(g, xc + sxx - 0.16, xc + sxx + 0.16, ya, yb, z0, z1)
    # base plate
    box(mb("VabMetalDark"), xc - gap - 0.36, xc + gap + 0.36, min(ya, y_in + sign_y * 0.12) - 0.0,
        max(yb, y_in + sign_y * 0.12), 0.0, 0.14)
    yw = y_in + sign_y * 0.02
    n = max(1, int(round((z1 - z0) / panel)))
    for k in range(n):
        za = z0 + (z1 - z0) * k / n
        zb = z0 + (z1 - z0) * (k + 1) / n
        if k % 2 == 0:
            bar(g, (xc - gap, yw, za + 0.10), (xc + gap, yw, zb - 0.10), 0.12, 0.12, ref=(0, 1, 0))
        else:
            bar(g, (xc - gap, yw, zb - 0.10), (xc + gap, yw, za + 0.10), 0.12, 0.12, ref=(0, 1, 0))
        bar(g, (xc - gap, yw, za), (xc + gap, yw, za), 0.14, 0.16, ref=(0, 0, 1))


def build_wall_structure():
    g = mb("VabMetalGray")
    d = mb("VabMetalDark")

    # side walls: H-columns + girts + upper diagonal bracing
    for sgn in (-1.0, 1.0):
        for yc in COL_YS:
            xa, xb = sorted((px(sgn, 0.06), px(sgn, 0.92)))
            box(g, xa, xb, yc - 0.45, yc + 0.45, 0.0, HZ)
            # column flanges (thin face plates facing the room)
            fx = px(sgn, 0.96)
            box(g, fx - 0.06, fx + 0.06, yc - 0.62, yc + 0.62, 0.0, HZ)
            bx = px(sgn, 0.62)
            box(d, bx - 0.80, bx + 0.80, yc - 0.78, yc + 0.78, 0.0, 0.16)
        for gz in GIRT_Z:
            xa, xb = sorted((px(sgn, 0.46), px(sgn, 0.14)))
            box(g, xa, xb, -HY, HY, gz - 0.18, gz + 0.18)
        xd = px(sgn, 0.34)
        for i in range(len(COL_YS) - 1):
            y0_, y1_ = COL_YS[i], COL_YS[i + 1]
            if i % 2 == 0:
                bar(g, (xd, y0_, 101.0), (xd, y1_, 125.0), 0.22, 0.22, ref=(1, 0, 0))
            else:
                bar(g, (xd, y0_, 125.0), (xd, y1_, 101.0), 0.22, 0.22, ref=(1, 0, 0))

    # end-wall girts (door wall y=+36: interrupted by the door; control wall y=-36: full)
    for gz in GIRT_Z:
        ya, yb = sorted((HY - 0.14, HY - 0.46))
        box(g, -HX + 0.4, -30.6, ya, yb, gz - 0.18, gz + 0.18)
        box(g, 30.6, HX - 0.4, ya, yb, gz - 0.18, gz + 0.18)
        if gz > 101.0:
            box(g, -30.6, 30.6, ya, yb, gz - 0.18, gz + 0.18)
        ya, yb = sorted((-HY + 0.14, -HY + 0.46))
        box(g, -HX + 0.4, HX - 0.4, ya, yb, gz - 0.18, gz + 0.18)

    # lattice wall-truss columns
    for xc in (-34.0, 34.0, -42.0, 42.0):
        _lattice_column(HY, -1.0, xc)
    for xc in (-42.0, -30.0, -18.0, -6.0, 6.0, 18.0, 30.0, 42.0):
        _lattice_column(-HY, 1.0, xc)


# ── work platforms along both side walls ─────────────────────────────────────────────────────────────

# Freight elevator tower beside the east platform stack (x = +48 wall, just past the +y deck end).
# It serves the floor (stop 1) and the six gallery levels (stops 2..7).  The wall H-column at y = 6
# (flange x 46.98..47.10, y 5.38..6.62) stands just outside the hoistway; the back panel stops 6 cm
# short of the wall girts (x 47.54) and the machine-room roof (z ~104.6) stays below the crane runway.
ELV_X0, ELV_X1 = 44.55, 47.48       # hoistway outer envelope in x (wall side)
ELV_Y0, ELV_Y1 = 6.72, 10.02        # outer envelope in y; the -y face carries the landing doors
ELV_FLOOR_Z = 100.25                # machine-room floor
ELV_ROOF_Z = 103.30                 # machine-room wall top (roof slab above)
ELV_DOOR_X0, ELV_DOOR_X1 = 45.01, 46.93   # clear landing / car opening (1.92 m, centred on 45.97)
ELV_DOOR_CX = 0.5 * (ELV_DOOR_X0 + ELV_DOOR_X1)
ELV_DOOR_H = 2.30
ELV_STOPS = (0.0,) + LEVELS          # stop 1 = floor, stops 2..7 = the six galleries
ELV_RAIL_X_END = 44.72               # the gallery end rail stops here (landing access opening)
ELV_BRIDGE_X0, ELV_BRIDGE_X1 = 44.80, 46.96


def _deck(sgn, y0, y1, z):
    galv = mb("VabMetalGalv")
    gy = mb("VabMetalGray")
    xa, xb = sorted((px(sgn, PLAT_D_OUT), px(sgn, PLAT_D_IN)))
    box(galv, xa, xb, y0, y1, z - 0.08, z)
    ex = px(sgn, PLAT_D_IN)
    box(gy, min(ex, ex - sgn * 0.22), max(ex, ex - sgn * 0.22), y0, y1, z - 0.44, z - 0.08)
    y = y0 + 0.7
    while y < y1 - 0.3:
        jxa, jxb = sorted((px(sgn, 0.55), px(sgn, PLAT_D_IN - 0.06)))
        box(gy, jxa, jxb, y - 0.05, y + 0.05, z - 0.30, z - 0.08)
        y += 2.0


def _rail_line(x0, y0, x1, y1, z, mat="VabMetalYellow", height=1.10, spacing=2.4, toe=True, mid=True):
    g = mb(mat)
    length = math.hypot(x1 - x0, y1 - y0)
    if length < 0.05:
        return
    n = max(1, int(round(length / spacing)))
    for i in range(n + 1):
        t = i / n
        x = x0 + (x1 - x0) * t
        y = y0 + (y1 - y0) * t
        box(g, x - 0.028, x + 0.028, y - 0.028, y + 0.028, z, z + height + 0.05)
    bar(g, (x0, y0, z + height), (x1, y1, z + height), 0.062, 0.062)
    if mid:
        bar(g, (x0, y0, z + height * 0.52), (x1, y1, z + height * 0.52), 0.044, 0.044)
    if toe:
        bar(g, (x0, y0, z + 0.09), (x1, y1, z + 0.09), 0.022, 0.16)


def build_platforms():
    galv = mb("VabMetalGalv")
    gy = mb("VabMetalGray")
    dk = mb("VabMetalDark")

    for sgn in (-1.0, 1.0):
        # deck segments + inner-edge guard rails
        for z in LEVELS:
            for (y0, y1) in SEGMENTS:
                _deck(sgn, y0, y1, z)
                _rail_line(px(sgn, PLAT_D_IN - 0.04), y0 + 0.05, px(sgn, PLAT_D_IN - 0.04), y1 - 0.05, z)
            # deck end rails (far ends, gap edges)
            for ye, inward in ((PLAT_Y0 + 0.05, 1.0), (PLAT_Y1 - 0.05, -1.0)):
                rx0, rx1 = sorted((px(sgn, 0.55), px(sgn, PLAT_D_IN - 0.06)))
                if sgn > 0 and ye > 0.0:
                    # east +y end: leave the lift landing opening clear (bridge + door bay)
                    rx1 = ELV_RAIL_X_END
                _rail_line(rx0, ye, rx1, ye, z, spacing=1.9)
            # gap edge of the second segment faces the open stairwell
            rx0, rx1 = sorted((px(sgn, 0.55), px(sgn, PLAT_D_IN - 0.06)))
            _rail_line(rx0, GAP_Y1 - 0.05, rx1, GAP_Y1 - 0.05, z, spacing=1.9)
            # gap edge of the first segment: open at the stair landing (d 1.95..6.25), short piece at wall
            _rail_line(px(sgn, 0.55), GAP_Y0 + 0.05, px(sgn, 1.86), GAP_Y0 + 0.05, z, spacing=2.0)

            # under-deck light fixtures
            for yl in (-27.0, -9.0, -3.0, 3.0):
                xx = px(sgn, 4.2)
                box(dk, xx - 0.55, xx + 0.55, yl - 0.16, yl + 0.16, z - 0.52, z - 0.42)
                box(mb("VabEmissiveWarm"), xx - 0.48, xx + 0.48, yl - 0.12, yl + 0.12, z - 0.55, z - 0.52)

        # posts + ties + bracing
        all_posts = [(-32.0, -27.0, -22.0), (-12.0, -6.0, 0.0, 6.0)]
        for ys in all_posts:
            for yc in ys:
                for dd in (6.12, 0.75):
                    xc = px(sgn, dd)
                    box(gy, xc - 0.12, xc + 0.12, yc - 0.12, yc + 0.12, 0.0, 96.6)
                    box(dk, xc - 0.28, xc + 0.28, yc - 0.28, yc + 0.28, 0.0, 0.07)
                for z in LEVELS:
                    xa, xb = sorted((px(sgn, 6.12), px(sgn, 0.75)))
                    box(gy, xa, xb, yc - 0.08, yc + 0.08, z - 0.58, z - 0.36)

        for ys in all_posts:
            for bi in range(len(ys) - 1):
                ya_, yb_ = ys[bi], ys[bi + 1]
                for k, ztop in enumerate(LEVELS):
                    zbot = 0.0 if k == 0 else LEVELS[k - 1]
                    # inner post row: even (k + bay) bays; outer row: odd bays
                    if (k + bi) % 2 == 0:
                        xx = px(sgn, 6.12)
                        bar(gy, (xx, ya_ + 0.15, zbot + 0.25), (xx, yb_ - 0.15, ztop - 0.55), 0.13, 0.13, ref=(1, 0, 0))
                    if (k + bi) % 2 == 1:
                        xx = px(sgn, 0.75)
                        bar(gy, (xx, ya_ + 0.15, ztop - 0.55), (xx, yb_ - 0.15, zbot + 0.25), 0.13, 0.13, ref=(1, 0, 0))

        # fixed vertical ladders (floor -> level 0) on an inner post
        for ly in (-27.0, 0.0):
            xx = px(sgn, 6.38)
            for dx in (-0.24, 0.24):
                bar(gy, (xx + dx, ly, 0.15), (xx + dx, ly, 16.6), 0.05, 0.05, ref=(0, 1, 0))
            z = 0.45
            while z < 16.3:
                bar(gy, (xx - 0.24, ly, z), (xx + 0.24, ly, z), 0.035, 0.035, ref=(0, 1, 0))
                z += 0.32


# ── switchback stair towers inside the deck opening ──────────────────────────────────────────────────

WELL_A_D = 2.90
WELL_B_D = 5.30
WELL_W = 1.70
LAND_D0, LAND_D1 = 1.95, 6.25
LAND_Y_LO = -22.0
LAND_Y_HI = -12.0
LAND_DEPTH = 2.1
FLIGHT_Y0 = -19.9    # flight zone y in [-19.9, -14.1]
FLIGHT_Y1 = -14.1
FLIGHT_STEPS = 22


def _stair_flight(sgn, d_center, y_start, z_start, y_end, z_end, width=WELL_W):
    xc = px(sgn, d_center)
    xa, xb = xc - width * 0.5, xc + width * 0.5
    gy = mb("VabMetalGray")
    galv = mb("VabMetalGalv")
    yl = mb("VabMetalYellow")
    dy = y_end - y_start
    dz = z_end - z_start
    steps = FLIGHT_STEPS
    rise = dz / steps
    run = dy / steps

    # stringers
    for xs in (xa, xb):
        bar(gy, (xs, y_start, z_start - 0.02), (xs, y_end, z_end - 0.02), 0.30, 0.07, ref=(1, 0, 0))
        bar(gy, (xs, y_start, z_start - 0.24), (xs, y_end, z_end - 0.24), 0.12, 0.06, ref=(1, 0, 0))

    # treads (open risers, grating look)
    for i in range(steps):
        za = z_start + (i + 1) * rise
        ya_ = y_start + i * run
        yb_ = y_start + (i + 1) * run
        ya2, yb2 = sorted((ya_, yb_))
        box(galv, xa + 0.03, xb - 0.03, ya2 - 0.015, yb2 + 0.015, za - 0.035, za)

    # handrails both sides
    for xs in (xa - 0.03, xb + 0.03):
        for f in (0.02, 0.33, 0.66, 0.98):
            py_ = y_start + dy * f
            pz_ = z_start + dz * f
            box(yl, xs - 0.03, xs + 0.03, py_ - 0.03, py_ + 0.03, pz_, pz_ + 1.06)
        bar(yl, (xs, y_start, z_start + 1.06), (xs, y_end, z_end + 1.06), 0.056, 0.056, ref=(1, 0, 0))
        bar(yl, (xs, y_start, z_start + 0.56), (xs, y_end, z_end + 0.56), 0.042, 0.042, ref=(1, 0, 0))


def _stair_landing(sgn, y0, y1, z, rail_minus_y, rail_plus_y):
    xa, xb = sorted((px(sgn, LAND_D0), px(sgn, LAND_D1)))
    box(mb("VabMetalGalv"), xa, xb, y0, y1, z - 0.08, z)
    dk = mb("VabMetalDark")
    for ex in (xa, xb):
        box(dk, ex - 0.06, ex + 0.06, y0, y1, z - 0.28, z - 0.08)
    for ey in (y0, y1):
        box(dk, xa, xb, ey - 0.06, ey + 0.06, z - 0.28, z - 0.08)
    # rails along the two x edges (room side and wall side)
    _rail_line(xa + 0.05 * sgn, y0 + 0.04, xa + 0.05 * sgn, y1 - 0.04, z, spacing=1.1, toe=False)
    _rail_line(xb - 0.05 * sgn, y0 + 0.04, xb - 0.05 * sgn, y1 - 0.04, z, spacing=1.1, toe=False)
    # short rail between the two stair wells on the stairwell-facing y edge
    xa2, xb2 = sorted((px(sgn, WELL_A_D + WELL_W * 0.5 + 0.02), px(sgn, WELL_B_D - WELL_W * 0.5 - 0.02)))
    if rail_minus_y:
        x0_, x1_ = sorted((xa + 0.06, xb - 0.06))
        _rail_line(x0_, y0 + 0.05, x1_, y0 + 0.05, z, spacing=1.2, toe=False)
    else:
        _rail_line(xa2, y0 + 0.05, xb2, y0 + 0.05, z, spacing=1.1, toe=False)
    if rail_plus_y:
        x0_, x1_ = sorted((xa + 0.06, xb - 0.06))
        _rail_line(x0_, y1 - 0.05, x1_, y1 - 0.05, z, spacing=1.2, toe=False)
    else:
        _rail_line(xa2, y1 - 0.05, xb2, y1 - 0.05, z, spacing=1.1, toe=False)


def build_stairs():
    gy = mb("VabMetalGray")
    dk = mb("VabMetalDark")
    for sgn in (-1.0, 1.0):
        # tower posts
        for dpost in (1.82, 6.38):
            for ypost in (-21.85, -12.15):
                xc = px(sgn, dpost)
                box(gy, xc - 0.11, xc + 0.11, ypost - 0.11, ypost + 0.11, 0.0, 96.6)
                box(dk, xc - 0.26, xc + 0.26, ypost - 0.26, ypost + 0.26, 0.0, 0.07)

        for k, ztop in enumerate(LEVELS):
            zb = 0.0 if k == 0 else LEVELS[k - 1]
            # flight 1: well A, +y
            _stair_flight(sgn, WELL_A_D, FLIGHT_Y0, zb, FLIGHT_Y1, zb + 4.0)
            # flight 2: well B, -y
            _stair_flight(sgn, WELL_B_D, FLIGHT_Y1, zb + 4.0, FLIGHT_Y0, zb + 8.0)
            # flight 3: well A, +y
            _stair_flight(sgn, WELL_A_D, FLIGHT_Y0, zb + 8.0, FLIGHT_Y1, zb + 12.0)
            # flight 4: well B, -y
            _stair_flight(sgn, WELL_B_D, FLIGHT_Y1, zb + 12.0, FLIGHT_Y0, zb + 16.0)

        # landings at every 4 m offset: +y end at z = 4, 12, ... 92; -y end at z = 8, 16, ... 96
        for zl in range(4, 96, 8):
            _stair_landing(sgn, FLIGHT_Y1, LAND_Y_HI, float(zl), rail_minus_y=False, rail_plus_y=True)
        for zl in range(8, 97, 8):
            on_level = zl in LEVELS
            _stair_landing(sgn, LAND_Y_LO, FLIGHT_Y0, float(zl), rail_minus_y=not on_level, rail_plus_y=False)


# ── freight elevator tower beside the east platform stack ────────────────────────────────────────────

def build_elevator():
    galv = mb("VabMetalGalv")
    gy = mb("VabMetalGray")
    dk = mb("VabMetalDark")
    yl = mb("VabMetalYellow")
    gl = mb("VabGlassDark")
    warm = mb("VabEmissiveWarm")
    grn = mb("VabEmissiveGreen")
    red = mb("VabEmissiveRed")
    con = mb("VabConcrete")
    rub = mb("VabRubber")
    wh = mb("VabMetalWhite")

    x0, x1, y0, y1 = ELV_X0, ELV_X1, ELV_Y0, ELV_Y1
    dx0, dx1, dcx = ELV_DOOR_X0, ELV_DOOR_X1, ELV_DOOR_CX
    stops = ELV_STOPS

    # ── concrete pit curb at the base (door bay left open) ──
    box(con, x0 - 0.10, dx0 - 0.01, y0 - 0.10, y1 + 0.10, 0.0, 0.22)
    box(con, dx1 + 0.01, x1 + 0.03, y0 - 0.10, y1 + 0.10, 0.0, 0.22)
    box(con, dx0 - 0.01, dx1 + 0.01, y1 - 0.10, y1 + 0.10, 0.0, 0.22)

    # ── steel frame: four corner columns with base plates ──
    for (ca, cb, da, db) in (
        (x0, x0 + 0.22, y0, y0 + 0.22),
        (x0, x0 + 0.22, y1 - 0.22, y1),
        (x1 - 0.22, x1, y1 - 0.22, y1),
        (x1 - 0.22, x1, y0, y0 + 0.22),
    ):
        box(galv, ca, cb, da, db, 0.10, ELV_FLOOR_Z)
        box(dk, ca - 0.07, cb + 0.07, da - 0.07, db + 0.07, 0.0, 0.12)

    # wall ties back to the corrugated wall (the wall girts stop just short of the back panel)
    for zt in (0.34, 8.0, 24.0, 40.0, 56.0, 72.0, 88.0, 99.85, 101.6):
        box(gy, x1 - 0.04, HX + 0.02, 9.84, 10.10, zt - 0.09, zt + 0.09)

    # ── curtain-wall grid: base band, transoms every 4 m, stop-level bands ──
    for zz0, zz1 in ((0.22, 0.40),):
        box(gy, x0 - 0.05, x0 + 0.08, y0 - 0.05, y1 + 0.05, zz0, zz1)
        box(gy, x0 - 0.05, x1 + 0.05, y1 - 0.08, y1 + 0.05, zz0, zz1)
        box(gy, x0 - 0.05, x1 + 0.05, y0 - 0.05, y0 + 0.08, zz0, zz1)
    for zt in range(4, 96, 4):
        if zt in LEVELS:
            continue
        box(galv, x0 - 0.04, x0 + 0.08, y0 + 0.20, y1 - 0.20, zt - 0.05, zt + 0.05)
        box(galv, x0 + 0.20, x1 - 0.20, y1 - 0.08, y1 + 0.04, zt - 0.05, zt + 0.05)
        box(galv, x0 + 0.20, x1 - 0.20, y0 - 0.04, y0 + 0.08, zt - 0.05, zt + 0.05)
    for z in LEVELS:
        box(gy, x0 - 0.06, x0 + 0.08, y0 + 0.20, y1 - 0.20, z - 0.10, z + 0.10)
        box(gy, x0 + 0.20, x1 - 0.20, y1 - 0.08, y1 + 0.06, z - 0.10, z + 0.10)
    # full-height centre mullions on the two side faces
    box(galv, x0 - 0.05, x0 + 0.08, 8.33, 8.41, 0.22, ELV_FLOOR_Z)
    box(galv, 45.98, 46.06, y1 - 0.08, y1 + 0.05, 0.22, ELV_FLOOR_Z)

    # ── dark-glass curtain wall (front glazing is cut per storey to leave the door bays open) ──
    box(gl, x0 + 0.02, x0 + 0.05, y0 + 0.20, y1 - 0.20, 0.22, ELV_FLOOR_Z)
    box(gl, x0 + 0.20, x1 - 0.20, y1 - 0.05, y1 - 0.02, 0.22, ELV_FLOOR_Z)
    for i, z in enumerate(stops):
        z_next = stops[i + 1] if i + 1 < len(stops) else ELV_FLOOR_Z
        z_lo = z + 2.56
        if z_next - z_lo > 0.2:
            box(gl, x0 + 0.20, x1 - 0.20, y0 + 0.03, y0 + 0.06, z_lo, z_next)
            box(galv, dcx - 0.04, dcx + 0.04, y0 - 0.05, y0 + 0.08, z_lo, z_next)
    # solid back panel toward the wall
    box(galv, x1 - 0.06, x1 - 0.01, y0 + 0.02, y1 - 0.02, 0.10, ELV_FLOOR_Z)

    # ── overhead fascia + machine-room floor slab ──
    box(galv, x0 - 0.07, x1 + 0.07, y0 - 0.07, y1 + 0.07, 99.60, 100.10)
    box(dk, x0 - 0.16, x1 + 0.08, y0 - 0.16, y1 + 0.16, 100.10, ELV_FLOOR_Z)

    # ── machine room (100.25..103.30): sheet-steel walls, louvers, service door ──
    mz0, mz1 = ELV_FLOOR_Z, ELV_ROOF_Z
    box(galv, x0, x0 + 0.09, y0, y1, mz0, mz1)
    box(galv, x0, x1, y1 - 0.09, y1, mz0, mz1)
    box(galv, x0, x1, y0, y0 + 0.09, mz0, mz1)
    box(galv, x1 - 0.09, x1, y0, y1, mz0, mz1)
    for (cx, cy) in ((x0 + 0.07, y0 + 0.07), (x0 + 0.07, y1 - 0.07),
                     (x1 - 0.07, y0 + 0.07), (x1 - 0.07, y1 - 0.07)):
        box(gy, cx - 0.10, cx + 0.10, cy - 0.10, cy + 0.10, mz0, mz1)
    # service door on the front face + handle
    box(dk, 45.42, 46.42, y0 - 0.04, y0 + 0.05, mz0, mz0 + 2.10)
    box(galv, 45.48, 46.36, y0 - 0.055, y0 + 0.05, mz0, mz0 + 2.02)
    box(wh, 46.20, 46.30, y0 - 0.075, y0 - 0.05, mz0 + 0.95, mz0 + 1.12)
    # louver bank on the -x face (dark recess + horizontal galv slats)
    box(dk, x0 - 0.05, x0 + 0.05, 7.40, 9.34, mz0 + 0.85, mz0 + 2.20)
    z = mz0 + 0.93
    while z < mz0 + 2.15:
        box(galv, x0 - 0.09, x0 + 0.02, 7.45, 9.29, z, z + 0.075)
        z += 0.155
    # louver bank on the +y face
    box(dk, 45.30, 46.70, y1 - 0.05, y1 + 0.05, mz0 + 0.85, mz0 + 2.20)
    z = mz0 + 0.93
    while z < mz0 + 2.15:
        box(galv, 45.35, 46.65, y1 - 0.02, y1 + 0.09, z, z + 0.075)
        z += 0.155

    # ── roof slab + parapet + rooftop equipment ──
    box(dk, x0 - 0.16, x1 + 0.08, y0 - 0.16, y1 + 0.16, mz1, mz1 + 0.22)
    rp0, rp1 = mz1 + 0.22, mz1 + 0.38
    box(galv, x0 - 0.16, x1 + 0.08, y0 - 0.16, y0 - 0.06, rp0, rp1)
    box(galv, x0 - 0.16, x1 + 0.08, y1 + 0.06, y1 + 0.16, rp0, rp1)
    box(galv, x0 - 0.16, x0 - 0.06, y0 - 0.06, y1 + 0.06, rp0, rp1)
    box(galv, x1 - 0.02, x1 + 0.08, y0 - 0.06, y1 + 0.06, rp0, rp1)
    # vent stack with weather cap
    cyl(galv, (45.16, 9.28, rp0), (45.16, 9.28, mz1 + 1.05), 0.15, seg=14, ref=(1, 0, 0))
    cyl(galv, (45.16, 9.28, mz1 + 1.05), (45.16, 9.28, mz1 + 1.24), 0.15, seg=14, r1=0.24, ref=(1, 0, 0))
    # condensing unit with louvered face + conduit run
    box(gy, 45.80, 46.86, 7.30, 8.14, rp0, rp0 + 0.62)
    box(dk, 45.76, 46.90, 7.26, 8.18, rp0 + 0.62, rp0 + 0.72)
    for k in range(4):
        zc = rp0 + 0.10 + k * 0.12
        box(dk, 45.74, 45.80, 7.38, 8.06, zc, zc + 0.055)
    bar(dk, (46.30, 8.14, rp0 + 0.24), (46.30, 9.86, rp0 + 0.24), 0.09, 0.09)
    # obstruction beacon on the front-left corner
    cyl(dk, (44.86, 6.98, rp0), (44.86, 6.98, rp0 + 0.08), 0.13, seg=12)
    cyl(red, (44.86, 6.98, rp0 + 0.08), (44.86, 6.98, rp0 + 0.30), 0.085, seg=12)
    cyl(dk, (44.86, 6.98, rp0 + 0.30), (44.86, 6.98, rp0 + 0.34), 0.10, seg=12)

    # ── landing door assemblies at each stop ──
    for idx, z in enumerate(stops):
        ground = idx == 0
        # threshold sill plate
        box(galv, dx0 - 0.02, dx1 + 0.02, y0 - 0.12, y0 + 0.14, z - 0.06, z + 0.004)
        # dark door frame: jambs + header
        box(dk, x0 + 0.22, dx0, y0 - 0.02, y0 + 0.10, z, z + 2.56)
        box(dk, dx1, x1 - 0.22, y0 - 0.02, y0 + 0.10, z, z + 2.56)
        box(dk, x0 + 0.22, x1 - 0.22, y0 - 0.02, y0 + 0.10, z + ELV_DOOR_H, z + 2.56)
        # floor number on the header
        add_text(wh, str(idx + 1), (dcx, y0 - 0.014, z + 2.43), "-y", size=0.19, extrude=0.010)
        # hall lantern on the left jamb
        box(dk, x0 + 0.26, x0 + 0.38, y0 - 0.035, y0 + 0.02, z + 2.35, z + 2.50)
        box(grn if ground else warm, x0 + 0.28, x0 + 0.36, y0 - 0.041, y0 - 0.035, z + 2.38, z + 2.47)
        # landing call station on the left jamb
        box(dk, x0 + 0.26, x0 + 0.38, y0 - 0.035, y0 + 0.02, z + 1.10, z + 1.36)
        box(grn if ground else warm, x0 + 0.29, x0 + 0.35, y0 - 0.041, y0 - 0.035, z + 1.20, z + 1.27)
        if ground:
            # leaves retracted into the wall pockets: only their leading-edge nosings show
            box(galv, dx0, dx0 + 0.055, y0 + 0.01, y0 + 0.07, z + 0.02, z + ELV_DOOR_H - 0.01)
            box(galv, dx1 - 0.055, dx1, y0 + 0.01, y0 + 0.07, z + 0.02, z + ELV_DOOR_H - 0.01)
            box(rub, dx0 + 0.050, dx0 + 0.062, y0 + 0.005, y0 + 0.075, z + 0.02, z + ELV_DOOR_H - 0.01)
            box(rub, dx1 - 0.062, dx1 - 0.050, y0 + 0.005, y0 + 0.075, z + 0.02, z + ELV_DOOR_H - 0.01)
        else:
            # closed centre-opening leaves: dark centre seam, kick band, reveal line, push bar
            mid = dcx
            box(galv, dx0 + 0.012, mid - 0.010, y0 + 0.005, y0 + 0.040, z + 0.02, z + ELV_DOOR_H - 0.01)
            box(galv, mid + 0.010, dx1 - 0.012, y0 + 0.005, y0 + 0.040, z + 0.02, z + ELV_DOOR_H - 0.01)
            box(dk, mid - 0.010, mid + 0.010, y0 + 0.000, y0 + 0.045, z + 0.02, z + ELV_DOOR_H - 0.01)
            for lx0, lx1 in ((dx0 + 0.012, mid - 0.011), (mid + 0.011, dx1 - 0.012)):
                box(dk, lx0, lx1, y0 - 0.006, y0 + 0.010, z + 0.05, z + 0.30)
                box(dk, lx0, lx1, y0 + 0.001, y0 + 0.008, z + 1.10, z + 1.13)
                box(gy, lx0 + 0.04, lx1 - 0.04, y0 - 0.002, y0 + 0.008, z + 0.42, z + 0.45)

    # ── landing bridges from each gallery deck end to the lift opening ──
    for z in LEVELS:
        box(galv, ELV_BRIDGE_X0, ELV_BRIDGE_X1, PLAT_Y1 + 0.02, y0 + 0.03, z - 0.07, z)
        box(dk, ELV_BRIDGE_X0, ELV_BRIDGE_X0 + 0.10, PLAT_Y1 + 0.02, y0 + 0.03, z - 0.30, z - 0.07)
        box(dk, ELV_BRIDGE_X1 - 0.10, ELV_BRIDGE_X1, PLAT_Y1 + 0.02, y0 + 0.03, z - 0.30, z - 0.07)
        box(gy, ELV_BRIDGE_X0, ELV_BRIDGE_X1, PLAT_Y1 + 0.34, PLAT_Y1 + 0.48, z - 0.32, z - 0.07)
        _rail_line(ELV_BRIDGE_X0 + 0.045, PLAT_Y1 - 0.03, ELV_BRIDGE_X0 + 0.045, y0 + 0.03, z,
                   spacing=0.85, toe=False)

    # ── ground entrance: hazard-striped keep-clear pad + steel threshold plate ──
    hx0, hx1 = x0 + 0.23, x1 - 0.29
    hy0, hy1 = 5.30, 6.24
    n = 8
    ws = (hx1 - hx0) / n
    for i in range(n):
        g = yl if i % 2 == 0 else rub
        box(g, hx0 + i * ws, hx0 + (i + 1) * ws, hy0, hy1, 0.004, 0.012)
    box(galv, dx0 - 0.03, dx1 + 0.03, hy1, 6.62, 0.004, 0.016)

    # ── sign board above the ground door ──
    box(galv, dcx - 0.92, dcx + 0.92, y0 - 0.035, y0 + 0.02, 2.62, 3.20)
    add_text(dk, "FREIGHT LIFT", (dcx, y0 - 0.040, 2.98), "-y", size=0.21, extrude=0.012)
    add_text(dk, "3000 kg", (dcx, y0 - 0.040, 2.77), "-y", size=0.14, extrude=0.010)

    # ── car parked at the ground stop, doors open, cabin lit ──
    cx0, cx1 = dx0 - 0.06, dx1 + 0.06          # 44.95 .. 46.99
    cy0, cy1 = 7.12, 9.64
    box(gy, cx0 + 0.05, cx1 - 0.05, y0 + 0.06, cy0 + 0.06, -0.05, 0.0)   # shaft-floor infill (z = 0)
    box(galv, cx0 + 0.06, cx1 - 0.06, cy0 + 0.06, cy1 - 0.06, -0.10, 0.0)   # floor pan
    box(rub, cx0 + 0.12, cx1 - 0.12, cy0 + 0.24, cy1 - 0.12, 0.0, 0.008)     # rubber floor mat
    box(yl, cx0 + 0.08, cx1 - 0.08, cy0 + 0.07, cy0 + 0.17, 0.0, 0.006)      # yellow door nosing strip
    box(galv, cx0, cx0 + 0.06, cy0, cy1, 0.0, 2.44)                          # left wall
    box(galv, cx1 - 0.06, cx1, cy0, cy1, 0.0, 2.44)                          # right wall
    box(galv, cx0, cx1, cy1 - 0.06, cy1, 0.0, 2.44)                          # back wall
    box(galv, cx0, cx1, cy0, cy0 + 0.06, 2.26, 2.44)                         # door header
    box(galv, cx0, cx1, cy0, cy1, 2.38, 2.44)                                # ceiling
    box(dk, cx0 + 0.06, cx1 - 0.06, 7.50, 9.20, 2.34, 2.385)                 # light housing
    box(warm, cx0 + 0.12, cx1 - 0.12, 7.56, 9.14, 2.325, 2.345)              # ceiling light panel
    # back wall panel seams + handrail
    for sx in (45.32, 45.64, 45.97, 46.30, 46.62):
        box(dk, sx - 0.006, sx + 0.006, cy1 - 0.068, cy1 - 0.058, 0.08, 2.28)
    cyl(galv, (cx0 + 0.12, 9.50, 1.02), (cx1 - 0.12, 9.50, 1.02), 0.026, seg=12, ref=(0, 0, 1))
    for rx in (cx0 + 0.24, cx1 - 0.24):
        box(gy, rx - 0.025, rx + 0.025, 9.47, 9.58, 0.99, 1.05)
    box(dk, cx0 + 0.06, cx1 - 0.06, cy1 - 0.075, cy1 - 0.06, 0.01, 0.15)     # dark kick band
    # car operating panel on the right wall, two lit buttons
    box(dk, cx1 - 0.062, cx1 - 0.004, 8.56, 8.92, 1.04, 1.52)
    box(warm, cx1 - 0.072, cx1 - 0.062, 8.74, 8.84, 1.34, 1.41)
    box(grn, cx1 - 0.072, cx1 - 0.062, 8.62, 8.72, 1.34, 1.41)


# ── roof structure & services: trusses, purlins, lamps, ducts, sprinklers, cable tray ────────────────

TRUSS_YS = (-30.0, -18.0, -6.0, 6.0, 18.0, 30.0)


def build_roof_services():
    gy = mb("VabMetalGray")
    galv = mb("VabMetalGalv")
    dk = mb("VabMetalDark")
    warm = mb("VabEmissiveWarm")

    # Warren roof trusses spanning x across the bay
    for ty in TRUSS_YS:
        box(gy, -HX, HX, ty - 0.25, ty + 0.25, 134.15, 134.62)
        box(gy, -HX, HX, ty - 0.22, ty + 0.22, 127.6, 128.06)
        n_panels = 16
        xs = [-HX + (2.0 * HX) * i / n_panels for i in range(n_panels + 1)]
        for i, x in enumerate(xs):
            box(gy, x - 0.11, x + 0.11, ty - 0.11, ty + 0.11, 128.06, 134.15)
            if i < n_panels:
                if i % 2 == 0:
                    bar(gy, (x + 0.2, ty, 128.2), (xs[i + 1] - 0.2, ty, 134.0), 0.20, 0.20, ref=(0, 1, 0))
                else:
                    bar(gy, (x + 0.2, ty, 134.0), (xs[i + 1] - 0.2, ty, 128.2), 0.20, 0.20, ref=(0, 1, 0))

    # purlins running along y
    for x in range(-46, 47, 4):
        box(gy, x - 0.08, x + 0.08, -HY, HY, 134.55, 134.85)

    # high-bay light fixtures hung from the bottom chords
    for lx in (-36.0, -18.0, 0.0, 18.0, 36.0):
        for ly in (-24.0, -8.0, 8.0, 24.0):
            for dx in (-0.9, 0.9):
                cyl(gy, (lx + dx, ly, 127.72), (lx + dx, ly, 124.28), 0.03, seg=8)
            box(dk, lx - 1.3, lx + 1.3, ly - 0.55, ly + 0.55, 124.0, 124.28)
            box(warm, lx - 1.18, lx + 1.18, ly - 0.44, ly + 0.44, 123.94, 124.0)

    # ventilation ducts: two mains along y + branches to the side walls
    for sgn in (-1.0, 1.0):
        xd = sgn * 23.0
        cyl(galv, (xd, -35.6, 130.4), (xd, 35.6, 130.4), 0.95, seg=20, ref=(1, 0, 0))
        y = -33.0
        while y <= 33.5:
            cyl(galv, (xd, y - 0.05, 130.4), (xd, y + 0.05, 130.4), 1.06, seg=20, ref=(1, 0, 0))
            y += 3.0
        y = -30.0
        while y <= 30.5:
            box(gy, xd - 1.08, xd + 1.08, y - 0.045, y + 0.045, 129.30, 129.42)
            box(gy, xd - 1.045, xd - 0.995, y - 0.025, y + 0.025, 129.42, 134.5)
            box(gy, xd + 0.995, xd + 1.045, y - 0.025, y + 0.025, 129.42, 134.5)
            y += 6.0
        for by in (-24.0, 0.0, 24.0):
            cyl(galv, (sgn * 23.6, by, 130.4), (sgn * 47.9, by, 130.4), 0.55, seg=16, ref=(1, 0, 0))
            cyl(galv, (sgn * 24.55, by, 130.4), (sgn * 24.75, by, 130.4), 0.65, seg=16, ref=(1, 0, 0))
            xa, xb = sorted((sgn * 47.25, sgn * 47.95))
            box(dk, xa, xb, by - 0.8, by + 0.8, 129.5, 131.3)
            for k in range(4):
                zz = 129.75 + k * 0.33
                xa2, xb2 = sorted((sgn * 47.12, sgn * 47.28))
                box(gy, xa2, xb2, by - 0.68, by + 0.68, zz, zz + 0.12)

    # fire sprinkler mains (red) and drop heads
    red = mb("VabMetalRed")
    for py in (-14.0, 14.0):
        cyl(red, (-47.6, py, 133.3), (47.6, py, 133.3), 0.14, seg=12, ref=(0, 1, 0))
        x = -44.0
        while x <= 44.5:
            box(gy, x - 0.03, x + 0.03, py - 0.03, py + 0.03, 133.44, 134.72)
            x += 6.0
    for bx in (-36.0, -24.0, -12.0, 0.0, 12.0, 24.0, 36.0):
        cyl(red, (bx, -34.0, 133.0), (bx, 34.0, 133.0), 0.06, seg=8, ref=(1, 0, 0))
        y = -30.0
        while y <= 30.5:
            cyl(red, (bx, y, 133.0), (bx, y, 132.62), 0.045, seg=8)
            cyl(red, (bx, y, 132.62), (bx, y, 132.52), 0.11, seg=10, r1=0.03)
            y += 6.0

    # cable tray with power cables along the door wall side
    ty = 20.5
    for dy_ in (-0.3, 0.3):
        box(galv, -47.0, 47.0, ty + dy_ - 0.03, ty + dy_ + 0.03, 132.15, 132.32)
    x = -46.5
    while x <= 46.5:
        box(galv, x - 0.03, x + 0.03, ty - 0.27, ty + 0.27, 132.10, 132.15)
        x += 0.62
    rub = mb("VabRubber")
    for cy, cz in ((ty - 0.12, 132.22), (ty + 0.04, 132.24), (ty + 0.16, 132.20)):
        cyl(rub, (-46.8, cy, cz), (46.8, cy, cz), 0.036, seg=8, ref=(0, 1, 0))
    x = -42.0
    while x <= 42.5:
        box(gy, x - 0.03, x + 0.03, ty - 0.03, ty + 0.03, 132.10, 134.6)
        x += 6.0


# ── overhead bridge crane ────────────────────────────────────────────────────────────────────────────

CRANE_RUN_X = 44.0
CRANE_G1, CRANE_G2 = -8.0, -3.0
CRANE_TROLLEY_X = 8.0


def build_crane():
    yl = mb("VabMetalYellow")
    gy = mb("VabMetalGray")
    dk = mb("VabMetalDark")
    galv = mb("VabMetalGalv")
    org = mb("VabMetalOrange")
    blu = mb("VabMetalBlue")

    # runways on both side walls
    for sgn in (-1.0, 1.0):
        xr = sgn * CRANE_RUN_X
        xa, xb = xr - 0.45, xr + 0.45
        box(gy, xa, xb, -35.4, 35.4, 115.6, 118.2)
        box(gy, xa - 0.10, xb + 0.10, -35.4, 35.4, 115.45, 115.72)
        box(gy, xa - 0.10, xb + 0.10, -35.4, 35.4, 118.08, 118.2)
        box(dk, xr - 0.075, xr + 0.075, -35.4, 35.4, 118.2, 118.55)
        for yc in COL_YS:
            x0_, x1_ = sorted((px(sgn, 0.0), px(sgn, 4.65)))
            box(gy, x0_, x1_, yc - 0.24, yc + 0.24, 114.55, 115.6)
            bar(gy, (px(sgn, 0.25), yc, 112.9), (px(sgn, 3.7), yc, 115.3), 0.20, 0.20, ref=(0, 1, 0))
            box(gy, xr - 0.22, xr + 0.22, yc - 0.22, yc + 0.22, 96.0, 115.6)
        for ye in (-34.2, 34.2):
            box(org, xa - 0.06, xb + 0.06, ye - 0.3, ye + 0.3, 118.55, 119.35)

    # bridge girders
    for yc in (CRANE_G1, CRANE_G2):
        box(yl, -43.0, 43.0, yc - 0.35, yc + 0.35, 120.2, 122.2)
        box(yl, -43.0, 43.0, yc - 0.48, yc + 0.48, 122.2, 122.34)
        box(yl, -43.0, 43.0, yc - 0.46, yc + 0.46, 120.06, 120.2)
        for i in range(34):
            x = -41.25 + i * 2.48
            box(yl, x - 0.055, x + 0.055, yc - 0.42, yc + 0.42, 120.36, 122.08)
        box(dk, -43.02, -41.42, yc - 0.50, yc + 0.50, 120.02, 122.38)
        box(dk, 41.42, 43.02, yc - 0.50, yc + 0.50, 120.02, 122.38)
        box(dk, -43.0, 43.0, yc - 0.075, yc + 0.075, 122.34, 122.50)

    # end trucks + wheels + beacons
    for sgn in (-1.0, 1.0):
        xc = sgn * CRANE_RUN_X
        box(yl, xc - 0.65, xc + 0.65, -9.7, -1.3, 118.95, 120.2)
        box(gy, xc - 0.74, xc + 0.74, -9.86, -1.14, 118.95, 119.25)
        for yc in (CRANE_G1, CRANE_G2):
            for dy_ in (-0.55, 0.55):
                cyl(dk, (xc - 0.42, yc + dy_, 118.97), (xc + 0.42, yc + dy_, 118.97), 0.42, seg=18)
            box(dk, xc - 0.52, xc + 0.52, yc - 0.78, yc + 0.78, 118.9, 119.02)
        box(gy, xc - 0.15, xc + 0.15, -5.65, -5.35, 120.2, 120.28)
        cyl(mb("VabEmissiveRed"), (xc, -5.5, 120.28), (xc, -5.5, 120.5), 0.11, seg=10)

    # maintenance walkway along the outer face of girder G1
    box(galv, -42.6, 42.6, -9.55, -8.36, 122.34, 122.40)
    x = -40.0
    while x <= 40.5:
        bar(gy, (x, -8.36, 122.14), (x, -9.5, 122.30), 0.08, 0.08, ref=(0, 0, 1))
        x += 4.0
    _rail_line(-42.5, -9.5, 42.5, -9.5, 122.40, height=1.05, spacing=2.5)

    # trolley + hoist machinery
    tx = CRANE_TROLLEY_X
    box(gy, tx - 2.1, tx + 2.1, -8.55, -2.45, 122.50, 123.2)
    box(dk, tx - 2.15, tx + 2.15, -8.60, -2.40, 122.50, 122.62)
    for xw in (tx - 1.45, tx + 1.45):
        for yc in (CRANE_G1, CRANE_G2):
            cyl(dk, (xw, yc - 0.15, 122.78), (xw, yc + 0.15, 122.78), 0.26, seg=16)
    # hoist drum (axis along y) + flanges
    cyl(dk, (tx - 0.8, -7.7, 123.86), (tx - 0.8, -3.3, 123.86), 0.72, seg=24, ref=(0, 0, 1))
    for yy_ in (-7.76, -3.24):
        cyl(dk, (tx - 0.8, yy_ - 0.06, 123.86), (tx - 0.8, yy_ + 0.06, 123.86), 0.86, seg=24, ref=(0, 0, 1))
    # drum guard
    box(yl, tx - 1.74, tx + 0.14, -7.96, -3.04, 124.58, 124.72)
    for yy_ in (-7.92, -3.08):
        box(yl, tx - 1.70, tx - 1.56, yy_ - 0.06, yy_ + 0.06, 123.2, 124.72)
    # motor / gearbox / brake / control cabinet
    box(blu, tx + 0.62, tx + 2.62, -7.65, -6.35, 123.2, 124.35)
    box(dk, tx + 0.62, tx + 2.72, -7.72, -6.28, 124.35, 124.47)
    box(gy, tx + 0.45, tx + 1.75, -5.75, -4.15, 123.2, 124.0)
    box(dk, tx + 1.85, tx + 2.35, -5.4, -4.5, 123.2, 123.78)
    box(gy, tx + 0.6, tx + 1.7, -3.12, -2.52, 123.2, 124.25)
    box(mb("VabEmissiveGreen"), tx + 1.1, tx + 1.42, -3.14, -3.10, 123.85, 123.92)
    box(mb("VabEmissiveRed"), tx + 0.86, tx + 1.02, -3.14, -3.10, 123.85, 123.92)

    # reeved cables to the hook block
    hx, hy = tx - 0.4, -5.5
    for wx in (hx - 0.45, hx + 0.45):
        for wy in (hy - 0.6, hy + 0.6):
            cyl(dk, (wx, wy, 123.34), (wx, wy, 102.95), 0.035, seg=8)
    # hook block
    box(dk, hx - 0.95, hx + 0.95, hy - 0.85, hy + 0.85, 101.98, 103.02)
    for yy_ in (hy - 0.92, hy + 0.84):
        box(yl, hx - 1.06, hx + 1.06, yy_, yy_ + 0.08, 101.86, 103.14)
    for dx_ in (-0.34, 0.34):
        cyl(dk, (hx + dx_, hy - 0.9, 102.46), (hx + dx_, hy + 0.9, 102.46), 0.45, seg=18, ref=(0, 0, 1))
    box(gy, hx - 0.11, hx + 0.11, hy - 0.11, hy + 0.11, 101.98, 102.05)
    # shank + hook
    cyl(dk, (hx, hy, 102.0), (hx, hy, 99.95), 0.15, seg=12)
    box(gy, hx - 0.21, hx + 0.21, hy - 0.21, hy + 0.21, 100.12, 100.3)
    hook_pts = [(hx, hy, 100.0)]
    for k in range(13):
        th = math.radians(180.0 + k * 20.0)
        hook_pts.append((hx + 0.70 + 0.70 * math.cos(th), hy, 99.9 + 0.70 * math.sin(th)))
    tube(dk, hook_pts, 0.135, seg=12)
    # safety latch across the hook mouth
    box(gy, hx + 0.05, hx + 0.78, hy - 0.035, hy + 0.035, 100.42, 100.52)

    # operator cab hung under the bridge
    cx0, cx1, cy0, cy1 = -21.5, -18.5, -6.8, -4.2
    for hx_ in (cx0 + 0.32, cx1 - 0.32):
        for hy_ in (cy0 + 0.32, cy1 - 0.32):
            box(gy, hx_ - 0.06, hx_ + 0.06, hy_ - 0.06, hy_ + 0.06, 117.6, 120.2)
    box(yl, cx0, cx1, cy0, cy1, 115.1, 117.6)
    box(dk, cx0 - 0.09, cx1 + 0.09, cy0 - 0.09, cy1 + 0.09, 117.6, 117.76)
    box(dk, cx0 - 0.07, cx1 + 0.07, cy0 - 0.07, cy1 + 0.07, 114.94, 115.1)
    gd = mb("VabGlassDark")
    box(gd, cx1 - 0.01, cx1 + 0.03, cy0 + 0.26, cy1 - 0.26, 115.95, 117.18)
    box(gd, cx0 + 0.26, cx1 - 0.26, cy1 - 0.01, cy1 + 0.03, 115.95, 117.18)
    box(gd, cx0 + 0.26, cx1 - 0.26, cy0 - 0.03, cy0 + 0.01, 115.95, 117.18)
    box(gd, cx0 - 0.03, cx0 + 0.01, cy0 + 0.5, cy1 - 0.5, 115.95, 117.18)
    # door seam + grab rail on the -y face
    box(dk, cx0 + 0.35, cx0 + 1.25, cy0 - 0.035, cy0 - 0.005, 115.12, 117.45)
    cyl(gy, (cx0 + 0.15, cy0 - 0.09, 115.5), (cx0 + 0.15, cy0 - 0.09, 117.3), 0.025, seg=8)
    cyl(mb("VabEmissiveRed"), (-20.0, -5.5, 117.76), (-20.0, -5.5, 117.96), 0.09, seg=10)

    # stencil on the outer face of girder G1 (faces -y, toward the default camera)
    add_text(mb("VabMetalDark"), "SWL 250 t", (-15.0, CRANE_G1 - 0.36, 121.2), "-y", size=0.72, extrude=0.03)
    add_text(mb("VabMetalDark"), "CRANE 1", (15.0, CRANE_G1 - 0.36, 121.2), "-y", size=0.60, extrude=0.03)


# ── big high-bay door on the y = +36 wall ────────────────────────────────────────────────────────────

def build_door_wall():
    gy = mb("VabMetalGray")
    dk = mb("VabMetalDark")
    yl = mb("VabMetalYellow")
    wh = mb("VabMetalWhite")
    yw = HY

    # frame jambs + header
    for sgn in (-1.0, 1.0):
        xa, xb = sorted((sgn * (DOOR_HALF + 0.55), sgn * (DOOR_HALF + 1.95)))
        box(gy, xa, xb, 34.55, yw, 0.0, DOOR_TOP + 1.9)
        xg0, xg1 = sorted((sgn * (DOOR_HALF + 0.06), sgn * (DOOR_HALF + 0.52)))
        box(yl, xg0, xg1, 34.7, 35.66, 0.14, DOOR_TOP + 0.95)
        # jamb hazard strip (alternating black blocks)
        for k in range(6):
            z0_ = 1.0 + k * 0.9
            xb0, xb1 = sorted((sgn * (DOOR_HALF + 1.06), sgn * (DOOR_HALF + 1.44)))
            box(dk, xb0, xb1, 34.48, 34.56, z0_, z0_ + 0.45)
    box(gy, -(DOOR_HALF + 1.95), DOOR_HALF + 1.95, 34.55, yw, DOOR_TOP + 0.55, DOOR_TOP + 1.9)
    box(dk, -(DOOR_HALF + 0.5), DOOR_HALF + 0.5, 34.85, yw, 0.0, 0.16)
    box(dk, -DOOR_HALF - 0.3, DOOR_HALF + 0.3, 35.70, 35.96, 0.16, DOOR_TOP + 0.55)

    # leaves: 2 x 6 stacked panels, vertical ribs, horizontal mid stiffeners
    z_bot, z_top, n, gap = 0.5, DOOR_TOP, 6, 0.14
    ph = (z_top - z_bot - gap * (n - 1)) / n
    for sx_ in (-1.0, 1.0):
        lx0, lx1 = sorted((sx_ * 0.22, sx_ * DOOR_HALF))
        for k in range(n):
            z0 = z_bot + k * (ph + gap)
            z1 = z0 + ph
            box(wh, lx0, lx1, 35.30, 35.66, z0, z1)
            for i in range(9):
                xr = lx0 + (lx1 - lx0) * (i + 0.5) / 9.0
                box(gy, xr - 0.08, xr + 0.08, 35.13, 35.32, z0 + 0.18, z1 - 0.18)
            box(gy, lx0 + 0.1, lx1 - 0.1, 35.16, 35.32, z0 + ph * 0.5 - 0.09, z0 + ph * 0.5 + 0.09)
            # lifting lug eyes at the top corners of each leaf panel
            if k == n - 1:
                for dx_ in (-0.6, 0.6):
                    box(gy, lx0 + (lx1 - lx0) * 0.5 + dx_ - 0.14, lx0 + (lx1 - lx0) * 0.5 + dx_ + 0.14,
                        35.1, 35.34, z1 - 0.35, z1 - 0.1)
        # dark kick strip with a yellow hazard band along the bottom of each leaf
        box(dk, lx0 - 0.02, lx1 + 0.02, 35.255, 35.30, 0.60, 2.45)
        box(yl, lx0 - 0.02, lx1 + 0.02, 35.215, 35.26, 1.86, 2.14)

    # hoist beam, sheaves and cables above the door
    box(gy, -DOOR_HALF - 2.4, DOOR_HALF + 2.4, 34.75, yw, DOOR_TOP + 1.9, DOOR_TOP + 3.6)
    box(dk, -DOOR_HALF - 2.0, DOOR_HALF + 2.0, 34.70, 34.9, DOOR_TOP + 3.6, DOOR_TOP + 3.85)
    for px_ in (-21.0, -7.0, 7.0, 21.0):
        cyl(dk, (px_, 34.32, DOOR_TOP + 0.86), (px_, 34.72, DOOR_TOP + 0.86), 0.62, seg=20, ref=(0, 0, 1))
        cyl(dk, (px_, 34.36, DOOR_TOP + 0.86), (px_, 34.68, DOOR_TOP + 0.86), 0.18, seg=12, ref=(0, 0, 1))
        for dx_ in (-0.28, 0.28):
            cyl(dk, (px_ + dx_, 34.55, DOOR_TOP + 0.3), (px_ + dx_, 34.55, DOOR_TOP - 0.02), 0.04, seg=8)

    # stencilled bay lettering on the leaves
    add_text(mb("VabMetalDark"), "HIGH BAY 1", (0.0, 35.08, 86.0), "-y", size=6.4, extrude=0.04)
    add_text(mb("VabMetalDark"), "VEHICLE ASSEMBLY BUILDING", (0.0, 35.08, 76.0), "-y", size=2.3, extrude=0.03)


# ── control-room wall (y = -36): mezzanine, stairs, window band, cabinets, exit doors ────────────────

def build_control_wall():
    gy = mb("VabMetalGray")
    galv = mb("VabMetalGalv")
    dk = mb("VabMetalDark")
    gd = mb("VabGlassDark")
    MZ = 8.0
    MW_X0, MW_X1 = -42.0, 42.0
    MW_Y1 = -31.6

    # mezzanine deck + edge beam + joists + posts/braces
    box(galv, MW_X0, MW_X1, -HY, MW_Y1, MZ - 0.08, MZ)
    box(gy, MW_X0, MW_X1, MW_Y1 - 0.04, MW_Y1 + 0.20, MZ - 0.42, MZ - 0.08)
    x = MW_X0 + 0.8
    while x < MW_X1 - 0.4:
        box(gy, x - 0.05, x + 0.05, -35.6, -31.75, MZ - 0.30, MZ - 0.08)
        x += 2.0
    for xc in (-40.0, -30.0, -20.0, -10.0, 0.0, 10.0, 20.0, 30.0, 40.0):
        box(gy, xc - 0.12, xc + 0.12, -32.4, -32.16, 0.0, MZ - 0.08)
        box(dk, xc - 0.26, xc + 0.26, -32.54, -32.02, 0.0, 0.07)
        for dxb in (-2.0, 2.0):
            bar(gy, (xc, -32.3, 5.1), (xc + dxb, -32.3, 7.75), 0.10, 0.10, ref=(0, 1, 0))

    # gallery front railing, open at the two stair landings
    ry = MW_Y1 + 0.06
    _rail_line(MW_X0 + 0.06, ry, -28.12, ry, MZ, spacing=2.0)
    _rail_line(-26.28, ry, 26.28, ry, MZ, spacing=2.0)
    _rail_line(28.12, ry, MW_X1 - 0.06, ry, MZ, spacing=2.0)
    _rail_line(MW_X0 + 0.06, -HY + 0.3, MW_X0 + 0.06, ry, MZ, spacing=2.0, toe=False)
    _rail_line(MW_X1 - 0.06, -HY + 0.3, MW_X1 - 0.06, ry, MZ, spacing=2.0, toe=False)

    # two straight stairs floor -> mezzanine (along x, in front of the gallery)
    for sgn in (-1.0, 1.0):
        x_far, x_top = sgn * 38.0, sgn * 28.0
        yc0, yc1 = -31.6, -29.6
        steps = 40
        rise = 8.0 / steps
        run = (x_top - x_far) / steps
        for i in range(steps):
            xa_ = x_far + i * run
            xb_ = x_far + (i + 1) * run
            zt = (i + 1) * rise
            box(galv, min(xa_, xb_), max(xa_, xb_), yc0 + 0.03, yc1 - 0.03, zt - 0.04, zt)
        for ys in (yc0 + 0.03, yc1 - 0.03):
            bar(gy, (x_far, ys, -0.05), (x_top, ys, 7.95), 0.30, 0.07, ref=(0, 1, 0))
        for ys in (yc0 - 0.02, yc1 + 0.02):
            for f in (0.03, 0.34, 0.66, 0.98):
                xp = x_far + (x_top - x_far) * f
                zp = 8.0 * f
                box(mb("VabMetalYellow"), xp - 0.03, xp + 0.03, ys - 0.03, ys + 0.03, zp, zp + 1.06)
            bar(mb("VabMetalYellow"), (x_far, ys, 1.06), (x_top, ys, 9.06), 0.056, 0.056, ref=(0, 1, 0))
            bar(mb("VabMetalYellow"), (x_far, ys, 0.56), (x_top, ys, 8.56), 0.042, 0.042, ref=(0, 1, 0))
        for f in (0.33, 0.66):
            xp = x_far + (x_top - x_far) * f
            zp = 8.0 * f
            box(gy, xp - 0.07, xp + 0.07, yc0 + 0.08, yc0 + 0.22, 0.0, zp - 0.12)
            box(gy, xp - 0.07, xp + 0.07, yc1 - 0.22, yc1 - 0.08, 0.0, zp - 0.12)
        # top landing bridging onto the gallery
        lx0, lx1 = sorted((sgn * 28.0, sgn * 26.4))
        box(galv, lx0, lx1, yc0, yc1, MZ - 0.08, MZ)
        box(gy, lx0, lx1, yc0, yc1, MZ - 0.28, MZ - 0.08)
        _rail_line(lx0, yc1 - 0.05, lx1, yc1 - 0.05, MZ, spacing=1.6, toe=False)
        for yy_ in (yc0 + 0.18, yc1 - 0.18):
            box(gy, sgn * 26.7 - 0.09, sgn * 26.7 + 0.09, yy_ - 0.09, yy_ + 0.09, 0.0, MZ - 0.1)

    # control-room window band on the wall behind the mezzanine
    WX, WZ0, WZ1 = 24.0, 11.4, 15.2
    for z0_, z1_ in ((WZ0 - 0.5, WZ0), (WZ1, WZ1 + 0.5)):
        box(gy, -WX - 0.55, WX + 0.55, -HY, -HY + 0.9, z0_, z1_)
    for sx_ in (-1.0, 1.0):
        xa, xb = sorted((sx_ * WX, sx_ * (WX + 0.5)))
        box(gy, xa, xb, -HY, -HY + 0.9, WZ0 - 0.5, WZ1 + 0.5)
    for i in range(21):
        xm = -WX + (2.0 * WX) * i / 20.0
        box(gy, xm - 0.06, xm + 0.06, -HY, -HY + 0.8, WZ0, WZ1)
    quad(gd, (WX, -35.62, WZ0), (-WX, -35.62, WZ0), (-WX, -35.62, WZ1), (WX, -35.62, WZ1))
    box(gy, -WX - 0.6, WX + 0.6, -HY + 0.9, -HY + 1.14, WZ0 - 0.62, WZ0 - 0.5)

    # equipment cabinets (two groups on the floor against the wall)
    for i in range(8):
        _cabinet(11.5 + i * 1.26, -35.0, body="VabMetalGray", led=True)
    for i in range(5):
        _cabinet(-27.2 + i * 1.26, -35.0, body="VabMetalBlue", led=True)

    # personnel doors with EXIT signs
    for dxc in (-8.0, 3.0):
        box(gy, dxc - 0.92, dxc + 0.92, -HY, -35.72, 0.0, 2.62)
        box(mb("VabMetalBlue"), dxc - 0.7, dxc + 0.7, -35.80, -35.74, 0.02, 2.45)
        box(galv, dxc - 0.6, dxc + 0.6, -35.74, -35.68, 1.05, 1.15)
        box(gd, dxc - 0.28, dxc + 0.28, -35.74, -35.70, 1.55, 2.15)
        box(mb("VabEmissiveGreen"), dxc - 0.55, dxc + 0.55, -35.96, -35.86, 2.85, 3.25)
        add_text(mb("VabEmissiveWhite"), "EXIT", (dxc, -35.855, 3.05), "+y", size=0.30, extrude=0.0)

    # wall lettering
    add_text(dk, "VEHICLE ASSEMBLY BUILDING", (0.0, -35.905, 108.0), "+y", size=3.6, extrude=0.075)
    add_text(dk, "HIGH BAY 1", (0.0, -35.905, 98.6), "+y", size=1.95, extrude=0.05)
    add_text(dk, "CONTROL ROOM", (0.0, -35.60, 16.25), "+y", size=0.95, extrude=0.04)

    # wall-mounted service pipes above the gallery
    for pz in (9.4, 9.85):
        cyl(galv, (-41.0, -35.62, pz), (41.0, -35.62, pz), 0.085, seg=10, ref=(1, 0, 0))
        x = -39.0
        while x <= 39.5:
            box(gy, x - 0.03, x + 0.03, -35.95, -35.45, pz - 0.11, pz + 0.11)
            x += 6.0
    cyl(mb("VabMetalRed"), (-28.5, -35.6, 0.0), (-28.5, -35.6, 16.0), 0.075, seg=10)
    cyl(mb("VabMetalRed"), (-28.5, -35.6, 15.6), (-24.6, -35.6, 15.6), 0.075, seg=10, ref=(0, 1, 0))


def _cabinet(x, y_front, w=1.24, d=0.92, h=2.1, body="VabMetalGray", led=True):
    gy = mb(body)
    dk = mb("VabMetalDark")
    galv = mb("VabMetalGalv")
    yf = y_front
    yb = y_front - d
    box(gy, x - w * 0.5, x + w * 0.5, yb, yf, 0.12, h)
    box(dk, x - w * 0.5 + 0.05, x + w * 0.5 - 0.05, yb + 0.02, yf - 0.02, 0.0, 0.12)
    box(galv, x - w * 0.5 + 0.07, x + w * 0.5 - 0.07, yf - 0.02, yf + 0.025, 0.30, h - 0.18)
    for k in range(5):
        zz = h - 0.55 + k * 0.085
        box(dk, x - w * 0.5 + 0.18, x + w * 0.5 - 0.18, yf + 0.02, yf + 0.05, zz, zz + 0.035)
    box(galv, x - 0.045, x + 0.015, yf + 0.02, yf + 0.075, 0.8, 1.35)
    if led:
        box(mb("VabEmissiveGreen"), x + w * 0.5 - 0.24, x + w * 0.5 - 0.15, yf + 0.02, yf + 0.05, 1.72, 1.78)
        box(mb("VabEmissiveBlue"), x + w * 0.5 - 0.36, x + w * 0.5 - 0.27, yf + 0.02, yf + 0.05, 1.72, 1.78)


# ── fictional TSP placeholder flag banner on the west wall ───────────────────────────────────────────

def build_flag():
    nx, ny = 48, 26
    g = mb("VabFlag")
    verts = []
    for j in range(ny + 1):
        v = j / ny
        for i in range(nx + 1):
            u = i / nx
            yy_ = FLAG_Y0 + FLAG_W * u
            zz_ = FLAG_Z0 + FLAG_H * v
            slack = (1.0 - v) ** 0.65
            disp = 0.16 * math.sin(2 * math.pi * u * 5.5 + 0.7 * math.sin(v * 3.1)) * (0.30 + 0.70 * slack)
            disp += 0.09 * math.sin(2 * math.pi * u * 11.0 + 1.7) * (0.2 + 0.8 * slack)
            disp += 0.05 * math.sin(2 * math.pi * v * 1.6 + u * 7.0)
            verts.append((FLAG_X + disp, yy_, zz_))
    faces = []
    for j in range(ny):
        for i in range(nx):
            a = j * (nx + 1) + i
            faces.append((a, a + 1, a + nx + 2, a + nx + 1))
    g.add_raw(verts, faces)

    gy = mb("VabMetalGray")
    dk = mb("VabMetalDark")
    yl = mb("VabMetalYellow")
    rz = FLAG_Z1 + 0.16
    rx = FLAG_X + 0.30
    cyl(gy, (rx, FLAG_Y0 - 0.45, rz), (rx, FLAG_Y1 + 0.45, rz), 0.085, seg=12, ref=(1, 0, 0))
    for yy_ in (FLAG_Y0 - 0.1, 0.5 * (FLAG_Y0 + FLAG_Y1), FLAG_Y1 + 0.1):
        box(gy, -47.96, rx + 0.10, yy_ - 0.06, yy_ + 0.06, rz - 0.09, rz + 0.09)
        bar(gy, (-47.9, yy_, rz - 1.4), (rx - 0.4, yy_, rz - 0.2), 0.09, 0.09, ref=(0, 1, 0))
    for yy_ in (FLAG_Y0 - 0.5, FLAG_Y1 + 0.5):
        cyl(yl, (rx, yy_, rz), (rx, yy_ + (0.16 if yy_ > 0 else -0.16), rz), 0.15, seg=14, r1=0.03)
    # wall-mounted flood lights around the banner
    for (ly, lz) in ((FLAG_Y0 - 1.1, FLAG_Z1 + 0.4), (FLAG_Y1 + 1.1, FLAG_Z1 + 0.4),
                     (FLAG_Y0 - 1.1, FLAG_Z0 - 0.9), (FLAG_Y1 + 1.1, FLAG_Z0 - 0.9)):
        box(gy, -47.95, -46.55, ly - 0.05, ly + 0.05, lz - 0.05, lz + 0.05)
        box(dk, -46.66, -46.30, ly - 0.24, ly + 0.24, lz - 0.17, lz + 0.17)
        box(mb("VabEmissiveWarm"), -46.31, -46.25, ly - 0.18, ly + 0.18, lz - 0.12, lz + 0.12)


# ── ground props ─────────────────────────────────────────────────────────────────────────────────────

def _cone(x, y):
    org = mb("VabMetalOrange")
    wh = mb("VabMetalWhite")
    box(org, x - 0.19, x + 0.19, y - 0.19, y + 0.19, 0.0, 0.045)
    cyl(org, (x, y, 0.045), (x, y, 0.56), 0.155, seg=14, r1=0.05)
    cyl(wh, (x, y, 0.30), (x, y, 0.42), 0.104, seg=14, r1=0.079)


def _tool_chest(x, y, face=-1.0):
    rd = mb("VabMetalRed")
    dk = mb("VabMetalDark")
    galv = mb("VabMetalGalv")
    box(rd, x - 0.31, x + 0.31, y - 0.58, y + 0.58, 0.15, 1.10)
    box(dk, x - 0.33, x + 0.33, y - 0.60, y + 0.60, 1.10, 1.16)
    for dy_ in (-0.48, 0.48):
        for dx_ in (-0.22, 0.22):
            cyl(dk, (x + dx_ - 0.04, y + dy_, 0.08), (x + dx_ + 0.04, y + dy_, 0.08), 0.08, seg=12)
    for k in range(5):
        zz = 0.22 + k * 0.168
        box(dk, x + (face * 0.31) - 0.012, x + (face * 0.31) + 0.012, y - 0.52, y + 0.52, zz, zz + 0.018)
        box(galv, x + (face * 0.315) - 0.012, x + (face * 0.315) + 0.012, y - 0.34, y + 0.34, zz + 0.07, zz + 0.095)
    # side handle
    box(galv, x - 0.34, x + 0.34, y - 0.62, y - 0.58, 0.98, 1.02)


def _drum(x, y, mat="VabMetalBlue"):
    g = mb(mat)
    dk = mb("VabMetalDark")
    cyl(g, (x, y, 0.01), (x, y, 0.89), 0.29, seg=18)
    for zz in (0.02, 0.86):
        cyl(dk, (x, y, zz - 0.015), (x, y, zz + 0.015), 0.305, seg=18)
    cyl(dk, (x, y, 0.44), (x, y, 0.46), 0.30, seg=18)


def _gas_rack(x, y0, n=6):
    gy = mb("VabMetalGray")
    dk = mb("VabMetalDark")
    for z in (0.55, 1.15):
        box(gy, x - 0.20, x + 0.20, y0 - 0.15, y0 + n * 0.42 + 0.05, z - 0.03, z + 0.03)
    for y_ in (y0 - 0.12, y0 + n * 0.42 + 0.02):
        box(gy, x - 0.20, x - 0.14, y_ - 0.03, y_ + 0.03, 0.0, 1.2)
        box(gy, x + 0.14, x + 0.20, y_ - 0.03, y_ + 0.03, 0.0, 1.2)
    cols = ("VabMetalGreen", "VabMetalRed", "VabMetalBlue", "VabMetalGreen", "VabMetalRed", "VabMetalGreen")
    for i in range(n):
        cy = y0 + 0.21 + i * 0.42
        m = mb(cols[i % len(cols)])
        cyl(m, (x, cy, 0.02), (x, cy, 1.18), 0.115, seg=16)
        cyl(m, (x, cy, 1.18), (x, cy, 1.32), 0.115, seg=16, r1=0.045)
        cyl(dk, (x, cy, 1.32), (x, cy, 1.47), 0.032, seg=10)
        cyl(dk, (x, cy, 1.47), (x, cy, 1.53), 0.048, seg=10)
        cyl(gy, (x - 0.06, cy, 1.08), (x + 0.06, cy, 1.08), 0.135, seg=14, ref=(0, 1, 0))


def _pallet(x, y, lx=1.2, ly=1.0, z0=0.0):
    w = mb("VabWood")
    for dy_ in (-ly * 0.5 + 0.08, 0.0, ly * 0.5 - 0.08):
        box(w, x - lx * 0.5, x + lx * 0.5, y + dy_ - 0.05, y + dy_ + 0.05, z0 + 0.05, z0 + 0.115)
    for dx_ in (-lx * 0.5 + 0.07, 0.0, lx * 0.5 - 0.07):
        box(w, x + dx_ - 0.05, x + dx_ + 0.05, y - ly * 0.5, y + ly * 0.5, z0, z0 + 0.05)
    nb = 6
    for i in range(nb):
        bx_ = x - lx * 0.5 + (i + 0.5) * lx / nb
        box(w, bx_ - lx / nb * 0.42, bx_ + lx / nb * 0.42, y - ly * 0.5, y + ly * 0.5, z0 + 0.115, z0 + 0.145)


def _crate(x, y, z0, s=0.9, h=0.82):
    w = mb("VabWood")
    dk = mb("VabMetalDark")
    box(w, x - s * 0.5, x + s * 0.5, y - s * 0.5, y + s * 0.5, z0, z0 + h)
    for dx_ in (-s * 0.28, s * 0.26):
        box(dk, x + dx_ - 0.025, x + dx_ + 0.025, y - s * 0.5 - 0.012, y + s * 0.5 + 0.012, z0 + 0.01, z0 + h + 0.006)
    box(dk, x - s * 0.5 - 0.012, x + s * 0.5 + 0.012, y - s * 0.5 - 0.012, y + s * 0.5 + 0.012, z0 + h * 0.35, z0 + h * 0.35 + 0.05)


def _workbench(x, y, length=2.0):
    gy = mb("VabMetalGray")
    dk = mb("VabMetalDark")
    w = mb("VabWood")
    box(w, x - 0.36, x + 0.36, y - length * 0.5, y + length * 0.5, 0.86, 0.92)
    for dy_ in (-length * 0.5 + 0.08, length * 0.5 - 0.08):
        for dx_ in (-0.30, 0.30):
            box(gy, x + dx_ - 0.04, x + dx_ + 0.04, y + dy_ - 0.04, y + dy_ + 0.04, 0.0, 0.86)
    box(gy, x - 0.32, x + 0.32, y - length * 0.5 + 0.1, y + length * 0.5 - 0.1, 0.28, 0.32)
    box(dk, x - 0.30, x + 0.28, y + length * 0.5 - 0.62, y + length * 0.5 - 0.12, 0.45, 0.84)
    box(mb("VabMetalBlue"), x - 0.20, x + 0.18, y - length * 0.5 + 0.16, y - length * 0.5 + 0.38, 0.92, 1.06)
    box(mb("VabMetalBlue"), x - 0.22, x + 0.20, y - length * 0.5 + 0.20, y - length * 0.5 + 0.34, 1.06, 1.20)
    box(mb("VabMetalRed"), x - 0.20, x + 0.20, y + 0.25, y + 0.75, 0.92, 1.12)
    box(dk, x - 0.21, x + 0.21, y + 0.35, y + 0.42, 1.12, 1.16)


def _scissor_lift(x, y):
    yl = mb("VabMetalYellow")
    dk = mb("VabMetalDark")
    gy = mb("VabMetalGray")
    galv = mb("VabMetalGalv")
    box(yl, x - 0.62, x + 0.62, y - 1.15, y + 1.15, 0.16, 0.46)
    box(dk, x - 0.66, x + 0.66, y - 1.20, y + 1.20, 0.10, 0.17)
    for dy_ in (-0.85, 0.85):
        for dx_ in (-0.56, 0.56):
            cyl(dk, (x + dx_ - 0.08, y + dy_, 0.13), (x + dx_ + 0.08, y + dy_, 0.13), 0.13, seg=14)
    for dx_ in (-0.60, 0.60):
        bar(gy, (x + dx_, y - 0.8, 0.5), (x + dx_, y + 0.8, 1.5), 0.07, 0.14, ref=(1, 0, 0))
        bar(gy, (x + dx_, y + 0.8, 0.5), (x + dx_, y - 0.8, 1.5), 0.07, 0.14, ref=(1, 0, 0))
    box(yl, x - 0.66, x + 0.66, y - 1.28, y + 1.28, 1.50, 1.62)
    box(galv, x - 0.56, x + 0.56, y - 1.18, y + 1.18, 1.62, 1.64)
    for dx_ in (-0.60, 0.60):
        for dy_ in (-1.22, 0.0, 1.22):
            box(yl, x + dx_ - 0.03, x + dx_ + 0.03, y + dy_ - 0.03, y + dy_ + 0.03, 1.62, 2.72)
        bar(yl, (x + dx_, y - 1.22, 2.70), (x + dx_, y + 1.22, 2.70), 0.055, 0.055, ref=(1, 0, 0))
        bar(yl, (x + dx_, y - 1.22, 2.18), (x + dx_, y + 1.22, 2.18), 0.045, 0.045, ref=(1, 0, 0))
    for dy_ in (-1.22, 1.22):
        bar(yl, (x - 0.60, y + dy_, 2.70), (x + 0.60, y + dy_, 2.70), 0.055, 0.055, ref=(0, 1, 0))
        bar(yl, (x - 0.60, y + dy_, 2.18), (x + 0.60, y + dy_, 2.18), 0.045, 0.045, ref=(0, 1, 0))
    box(dk, x - 0.12, x + 0.12, y + 1.06, y + 1.20, 2.38, 2.56)
    cyl(mb("VabEmissiveRed"), (x, y + 1.32, 2.20), (x, y + 1.32, 2.30), 0.05, seg=10)


def _cable_reel(x, y):
    w = mb("VabWood")
    dk = mb("VabRubber")
    gy = mb("VabMetalGray")
    r = 0.62
    for dx_ in (-0.36, 0.30):
        cyl(w, (x + dx_, y, r), (x + dx_ + 0.06, y, r), r, seg=24, ref=(0, 1, 0))
        cyl(gy, (x + dx_ + 0.06, y, r), (x + dx_ + 0.10, y, r), 0.11, seg=12, ref=(0, 1, 0))
    cyl(dk, (x - 0.30, y, r), (x + 0.30, y, r), 0.42, seg=20, ref=(0, 1, 0))


def _rolling_stairs(x, y):
    yl = mb("VabMetalYellow")
    gy = mb("VabMetalGray")
    galv = mb("VabMetalGalv")
    dk = mb("VabMetalDark")
    for i in range(4):
        zt = 0.28 + i * 0.28
        ya_ = y + 0.55 - i * 0.30
        box(galv, x - 0.5, x + 0.5, ya_ - 0.30, ya_ + 0.02, zt - 0.04, zt)
    for dx_ in (-0.52, 0.52):
        bar(gy, (x + dx_, y + 0.62, 0.1), (x + dx_, y - 0.42, 1.18), 0.20, 0.06, ref=(1, 0, 0))
        bar(yl, (x + dx_, y + 0.62, 1.15), (x + dx_, y - 0.42, 2.22), 0.05, 0.05, ref=(1, 0, 0))
        bar(yl, (x + dx_, y + 0.62, 1.66), (x + dx_, y - 0.42, 2.73), 0.04, 0.04, ref=(1, 0, 0))
        for f in (0.05, 0.5, 0.98):
            px_ = x + dx_
            py_ = (y + 0.62) + ((y - 0.42) - (y + 0.62)) * f
            pz_ = 1.20 + 1.07 * f
            box(yl, px_ - 0.025, px_ + 0.025, py_ - 0.025, py_ + 0.025, pz_ - 1.05, pz_)
        cyl(dk, (x + dx_ - 0.045, y + 0.55, 0.09), (x + dx_ + 0.045, y + 0.55, 0.09), 0.09, seg=14)
        cyl(dk, (x + dx_ - 0.045, y - 0.35, 0.09), (x + dx_ + 0.045, y - 0.35, 0.09), 0.09, seg=14)
    box(yl, x - 0.5, x + 0.5, y - 0.45, y - 0.40, 1.15, 2.25)


def _fire_box(x, y, on_x_wall=False):
    rd = mb("VabMetalRed")
    wh = mb("VabMetalWhite")
    if on_x_wall:
        # wall is at x = +-48; box protrudes toward the room
        sgn = 1.0 if x > 0 else -1.0
        xa, xb = sorted((x, x - sgn * 0.18))
        box(rd, xa, xb, y - 0.28, y + 0.28, 1.15, 1.9)
        xf = x - sgn * 0.18
        box(wh, min(xf, xf - sgn * 0.012), max(xf, xf - sgn * 0.012), y - 0.16, y + 0.16, 1.36, 1.7)
    else:
        box(rd, x - 0.28, x + 0.28, y, y + 0.18, 1.15, 1.9)
        box(wh, x - 0.16, x + 0.16, y - 0.012, y + 0.012, 1.36, 1.7)


def build_props():
    for (cx, cy) in ((-8.6, 9.2), (8.6, 9.2), (-8.6, -9.2), (8.6, -9.2),
                     (-2.6, 15.0), (2.6, 15.0), (-2.6, -15.0), (2.6, -15.0)):
        _cone(cx, cy)

    _tool_chest(45.5, -4.6, face=-1.0)
    _tool_chest(45.5, -3.2, face=-1.0)
    _tool_chest(-45.5, -17.0, face=1.0)

    _drum(46.7, 13.2, "VabMetalBlue")
    _drum(46.7, 14.1, "VabMetalBlue")
    _drum(45.9, 13.5, "VabMetalRed")
    _drum(46.4, 15.0, "VabMetalGreen")
    _drum(-46.6, 33.0, "VabMetalBlue")
    _drum(-45.8, 33.5, "VabMetalGreen")

    _gas_rack(-44.8, 10.0, n=6)

    _pallet(41.3, 16.2)
    _crate(41.3, 16.2, 0.15, s=0.88, h=0.80)
    _pallet(41.3, 18.0)
    _crate(41.25, 17.95, 0.15, s=0.86, h=0.70)
    _crate(41.35, 18.1, 0.86, s=0.72, h=0.62)
    _pallet(41.5, 22.4)
    _crate(41.5, 22.4, 0.15, s=0.90, h=0.86)

    _workbench(45.3, 11.4, length=2.0)

    _scissor_lift(-41.2, 21.0)

    _cable_reel(-43.2, 31.0)

    _rolling_stairs(20.5, -27.6)

    _fire_box(-20.0, -35.82)
    _fire_box(24.0, -35.82)
    _fire_box(47.80, 12.9, on_x_wall=True)
    _fire_box(-47.80, 8.9, on_x_wall=True)

    # corner safety mirrors? keep it simple: a few floor cable ramps near the road
    yl = mb("VabMetalYellow")
    dk = mb("VabMetalDark")
    for (rx, ry) in ((-26.0, -22.4), (-14.0, -22.4)):
        box(dk, rx - 0.6, rx + 0.6, ry - 0.19, ry + 0.19, 0.0, 0.055)
        box(yl, rx - 0.55, rx + 0.55, ry - 0.10, ry + 0.10, 0.055, 0.065)


def build_floor_stencils():
    yl = mb("VabMetalYellow")
    wh = mb("VabMetalWhite")
    add_text(yl, "BAY 1", (0.0, -10.4, 0.02), "floor", size=2.5, extrude=0.012)
    add_text(yl, "KEEP CLEAR", (0.0, 10.6, 0.02), "floor", size=1.05, extrude=0.010)
    add_text(wh, "SLOW", (-9.0, 20.5, 0.02), "floor", size=1.0, extrude=0.010, rot_z=math.pi)
    add_text(wh, "SLOW", (9.0, -20.5, 0.02), "floor", size=1.0, extrude=0.010)
    add_text(wh, "STOP", (-4.8, -20.7, 0.02), "floor", size=0.85, extrude=0.010)
    add_text(wh, "STOP", (4.8, 20.7, 0.02), "floor", size=0.85, extrude=0.010, rot_z=math.pi)


def _build_details():
    build_roof_services()
    build_crane()
    build_door_wall()
    build_control_wall()
    build_flag()
    build_props()
    build_floor_stencils()


# ── orchestration ────────────────────────────────────────────────────────────────────────────────────

def _reset_buffers():
    _BUFS.clear()
    _OBJECTS.clear()


def ensure_materials(tex_dir=TEX_DIR):
    """Create/update the Blender materials (node graphs that the glTF exporter understands)."""
    paths = {
        "floor": ("floor_albedo.png", "floor_normal.png", "floor_orm.png"),
        "wall": ("wall_albedo.png", "wall_normal.png", "wall_orm.png"),
        "metal": ("metal_albedo.png", "metal_normal.png", "metal_orm.png"),
        "flag": ("flag_albedo.png", None, None),
    }
    mats = {}
    for name, spec in MATERIALS.items():
        mat = bpy.data.materials.get(name)
        if mat is not None:
            bpy.data.materials.remove(mat)
        mat = bpy.data.materials.new(name)
        mat.use_nodes = True
        mat.use_backface_culling = not spec.get("double_sided", False)
        nodes = mat.node_tree.nodes
        links = mat.node_tree.links
        bsdf = nodes["Principled BSDF"]
        bsdf.inputs["Base Color"].default_value = (1.0, 1.0, 1.0, 1.0)

        set_key = spec.get("set")
        if set_key is not None:
            alb_p, nrm_p, orm_p = paths[set_key]
            alb_tex = nodes.new("ShaderNodeTexImage")
            alb_tex.name = "albedo"
            alb_tex.image = bpy.data.images.load(os.path.join(tex_dir, alb_p), check_existing=True)
            tint = spec.get("tint", (1.0, 1.0, 1.0))
            if set_key == "metal":
                mix = nodes.new("ShaderNodeMix")
                mix.data_type = "RGBA"
                mix.blend_type = "MULTIPLY"
                mix.inputs[0].default_value = 1.0
                a_in = next(s for s in mix.inputs if s.name == "A" and s.type == "RGBA")
                b_in = next(s for s in mix.inputs if s.name == "B" and s.type == "RGBA")
                out_rgba = next(s for s in mix.outputs if s.name == "Result" and s.type == "RGBA")
                links.new(alb_tex.outputs["Color"], a_in)
                b_in.default_value = (tint[0], tint[1], tint[2], 1.0)
                links.new(out_rgba, bsdf.inputs["Base Color"])
            else:
                links.new(alb_tex.outputs["Color"], bsdf.inputs["Base Color"])

            if nrm_p is not None:
                ntex = nodes.new("ShaderNodeTexImage")
                ntex.name = "normal"
                ntex.image = bpy.data.images.load(os.path.join(tex_dir, nrm_p), check_existing=True)
                ntex.image.colorspace_settings.name = "Non-Color"
                nmap = nodes.new("ShaderNodeNormalMap")
                nmap.inputs["Strength"].default_value = 1.0
                links.new(ntex.outputs["Color"], nmap.inputs["Color"])
                links.new(nmap.outputs["Normal"], bsdf.inputs["Normal"])
            if orm_p is not None:
                otex = nodes.new("ShaderNodeTexImage")
                otex.name = "orm"
                otex.image = bpy.data.images.load(os.path.join(tex_dir, orm_p), check_existing=True)
                otex.image.colorspace_settings.name = "Non-Color"
                sep = nodes.new("ShaderNodeSeparateColor")
                sep.mode = "RGB"
                links.new(otex.outputs["Color"], sep.inputs["Color"])
                links.new(sep.outputs["Green"], bsdf.inputs["Roughness"])
                links.new(sep.outputs["Blue"], bsdf.inputs["Metallic"])
            else:
                bsdf.inputs["Roughness"].default_value = spec.get("rough", 0.8)
                bsdf.inputs["Metallic"].default_value = spec.get("metal", 0.0)
        else:
            c = spec.get("color", (0.5, 0.5, 0.5))
            bsdf.inputs["Base Color"].default_value = (c[0], c[1], c[2], 1.0)
            bsdf.inputs["Roughness"].default_value = spec.get("rough", 0.8)
            bsdf.inputs["Metallic"].default_value = spec.get("metal", 0.0)
            em = spec.get("emissive")
            if em is not None:
                bsdf.inputs["Emission Color"].default_value = (em[0], em[1], em[2], 1.0)
                bsdf.inputs["Emission Strength"].default_value = 1.0
        mats[name] = mat
    return mats


def _smooth_by_angle(obj, angle_degrees=35.0):
    bpy.ops.object.select_all(action="DESELECT")
    obj.select_set(True)
    bpy.context.view_layer.objects.active = obj
    try:
        bpy.ops.object.shade_smooth_by_angle(angle=math.radians(angle_degrees))
    except Exception as exc:  # pragma: no cover
        print("[vab] shade_smooth_by_angle failed:", exc)


def _uv_for_face(poly, p, matname):
    if matname == "VabFloor":
        return ((p.x + HX) / ROOM_W, (p.y + HY) / ROOM_D)
    if matname == "VabFlag":
        return ((p.y - FLAG_Y0) / FLAG_W, (p.z - FLAG_Z0) / FLAG_H)
    tile = 12.0 if matname == "VabWall" else 2.0
    nx, ny, nz = abs(poly.normal.x), abs(poly.normal.y), abs(poly.normal.z)
    if nz >= nx and nz >= ny:
        return (p.x / tile, p.y / tile)
    if nx >= ny:
        return (p.y / tile, p.z / tile)
    return (p.x / tile, p.z / tile)


def create_objects(collection):
    mats = ensure_materials()
    created = []
    for key, b in _BUFS.items():
        if not b["faces"]:
            continue
        mesh = bpy.data.meshes.new(b["name"])
        mesh.from_pydata(b["verts"], [], b["faces"])
        mesh.update()
        # Triangulate n-gons (>4 verts) so the glTF tangent pass only sees tris/quads; UVs are assigned by
        # position below, so face order does not matter.
        bm = bmesh.new()
        bm.from_mesh(mesh)
        ngons = [f for f in bm.faces if len(f.verts) > 4]
        if ngons:
            bmesh.ops.triangulate(bm, faces=ngons)
            bm.to_mesh(mesh)
            mesh.update()
        bm.free()
        uv = mesh.uv_layers.new(name="UVMap")
        uv_data = uv.data
        loops = mesh.loops
        verts = mesh.vertices
        for poly in mesh.polygons:
            for li in poly.loop_indices:
                co = verts[loops[li].vertex_index].co
                uv_data[li].uv = _uv_for_face(poly, co, key)
        obj = bpy.data.objects.new(b["name"], mesh)
        mesh.materials.append(mats[key])
        collection.objects.link(obj)
        created.append((obj, key))
    for obj, key in created:
        _smooth_by_angle(obj, 35.0)
    return created


def clean_collection():
    col = bpy.data.collections.get(COLLECTION)
    if col is not None:
        for obj in list(col.objects):
            data = obj.data
            bpy.data.objects.remove(obj, do_unlink=True)
            if data is not None and data.users == 0:
                bpy.data.meshes.remove(data)
        bpy.data.collections.remove(col)
    # legacy name from an earlier run
    col = bpy.data.collections.get("VAB_Interior_tmp")
    if col is not None:
        bpy.data.collections.remove(col)


def build_model(rebuild_textures=False):
    if rebuild_textures or not os.path.exists(os.path.join(TEX_DIR, "floor_albedo.png")):
        vt.build_all(TEX_DIR)
    clean_collection()
    _reset_buffers()
    build_shell()
    build_wall_structure()
    build_platforms()
    build_stairs()
    build_elevator()
    _build_details()
    col = bpy.data.collections.new(COLLECTION)
    bpy.context.scene.collection.children.link(col)
    created = create_objects(col)
    tris = 0
    verts = 0
    for obj, _key in created:
        me = obj.data
        verts += len(me.vertices)
        tris += sum(len(p.vertices) - 2 for p in me.polygons)
    print(f"[vab] built {len(created)} objects, {verts} verts, ~{tris} tris")
    for obj, key in created:
        me = obj.data
        print(f"[vab]   {obj.name:26s} verts={len(me.vertices):7d} tris={sum(len(p.vertices) - 2 for p in me.polygons):7d}")
    _OBJECTS.clear()
    _OBJECTS.extend(created)
    return created


def export_gltf(gltf_path=GLTF_PATH):
    objs = [o for o, _k in _OBJECTS]
    if not objs:
        raise RuntimeError("no VAB objects; run build_model() first")
    os.makedirs(os.path.dirname(gltf_path), exist_ok=True)
    bpy.ops.object.select_all(action="DESELECT")
    for o in objs:
        o.select_set(True)
    bpy.context.view_layer.objects.active = objs[0]
    bpy.ops.export_scene.gltf(
        filepath=gltf_path,
        export_format="GLTF_SEPARATE",
        use_selection=True,
        export_apply=True,
        export_tangents=True,
        export_texcoords=True,
        export_normals=True,
        export_materials="EXPORT",
        export_cameras=False,
        export_lights=False,
    )
    print(f"[vab] exported {gltf_path} ({os.path.getsize(gltf_path) / 1024.0:.0f} KiB)")
    patch_gltf_materials(gltf_path)
    return gltf_path


def patch_gltf_materials(gltf_path=GLTF_PATH):
    """Write the per-material metallic/roughness/doubleSided factors the Viewer expects.

    Blender's exporter leaves metallic/roughness factors at their defaults once an ORM texture is wired
    directly into the BSDF, so the tint factors from MATERIALS are written into the glTF JSON here.
    """
    import json

    with open(gltf_path, "r", encoding="utf-8") as fh:
        doc = json.load(fh)
    for mat in doc.get("materials", []):
        spec = MATERIALS.get(mat.get("name", ""))
        if spec is None:
            continue
        pbr = mat.setdefault("pbrMetallicRoughness", {})
        # glTF schema: both factors must stay within [0, 1] (the loader rejects values above 1).
        rough_f = min(1.0, max(0.0, float(spec.get("rough", 1.0))))
        metal_f = min(1.0, max(0.0, float(spec.get("metal", 1.0))))
        if spec.get("set") == "metal":
            pbr["metallicFactor"] = round(metal_f, 4)
            pbr["roughnessFactor"] = round(rough_f, 4)
        elif spec.get("set") is not None:
            pbr["metallicFactor"] = round(min(1.0, max(0.0, float(spec.get("metal", 0.0)))), 4)
            pbr["roughnessFactor"] = round(rough_f, 4)
        mat["doubleSided"] = bool(spec.get("double_sided", False))
    with open(gltf_path, "w", encoding="utf-8") as fh:
        json.dump(doc, fh, ensure_ascii=False, separators=(",", ":"))
    print(f"[vab] patched material factors in {os.path.basename(gltf_path)}")
