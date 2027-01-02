"""TSP Space Center site model for Project Turtle (world-placed, outside the VAB).

Modelled live in Blender 5.3 through Blender MCP (`execute_blender_code`).  Blender axes: +X east,
+Y north, +Z up; the site origin (0, 0, 0) is the default spawn point: the centre of launch pad 0's
launch table (Tulth body-fixed uv 0.72210884, 0.500, elevation 36.47 m -- a flat desert plateau).
Every module is built in its own local frame at the origin; the Viewer places copies per the layout
table in `TSP.Core.World.SpaceCenterSite`.

Layout (rocket rows north of the middle band, aircraft district south):
  Rocket district: 4 complexes in 4 east-west rows at forecourt Y = 0 / 900 / 1800 / 2700 (900 m spacing), each with
    complex yaw -90 deg so local +Y points to site +X: forecourt (west) -> VAB -> crawlerway +
    crawler -> pad (east).  All four pads face EAST; pad centres are (0, 0/900/1800/2700) and the
    default spawn is pad 0's launch table at the site origin.
  Middle band: shared comm station, mission control (north-facing glass lobby toward the pads) and
    astronaut training center.
  Aircraft district: two 3200 x 60 m parallel runways with taxiways/connectors/aprons, 2 horizontal
    assembly hangars north of each runway (4 hangars total).
  Roads: entirely orthogonal (straight east-west boulevard, straight west spine with straight
    forecourt spurs, straight shared-facility driveways, straight hangar spurs, straight second
    service road, rectangular perimeter loop).

Modules (one glTF each in data/models/space-center/):
  forecourt  236 x 181 m VAB forecourt slab (baked markings, curbs, bollards, light poles, flag poles)
  vab        116 x 92 x 146 m VAB exterior: high-bay doors now face east/west after the -90 deg yaw
  crawlerway 817.5 m twin-lane track from the VAB east wall to the pad ramp foot
  crawler    crawler + vertical transport platform parked on the crawlerway
  pad        launch pad, local +Y = forward (site east).  Solid 220 x 220 m deck on a 10 m mound with
             a 10 x 10 m square flame hole covered by a steel sewer grate, 8 m pit + deflector cone below; 270 m gentle ramp
             from -Y (site west); big 48 x 8 m exhaust portal house on +Y with dark tunnel interior,
             hazard stripes and wing walls; 92 m lattice service tower on -X with NO crane and NO
             swing arms; two 92 m propellant towers with spheres on +X; ground-level deluge only
             (flush ring + 12 low deck nozzles + 4 low ground monitors, no masts); water tower; flare
             stack (model only); 46 m flag pole; four 150 m lightning masts outside the mound
  hab        220 x 76 x 36 m horizontal assembly building (south sliding doors face the apron)
  runway     3200 x 60 m runway + taxiway + 4 connectors + 2 large aprons, lights, signs, floodlights
  roads      orthogonal grid described above
  comm       comm / observation station: ops building, two parabolic dishes, radar tower, masts
  command    mission control: 3-storey blue glass curtain-wall block, north-facing lobby + lettering
  training   astronaut training center: glazed main block + plaza, centrifuge drum, pool hall

Usage (live Blender via MCP):
    import space_center as sc; sc.build_all(); sc.export_all()
"""

import json
import math
import os
import sys

import bmesh
import bpy
from mathutils import Matrix, Vector

_HERE = os.path.dirname(os.path.abspath(__file__))
if _HERE not in sys.path:
    sys.path.insert(0, _HERE)
import space_center_tex as st  # noqa: E402
import vab_interior_tex as vt  # noqa: E402

OUT_DIR = os.path.join(vt.ROOT, "data", "models", "space-center")
COLLECTION = "Space_Center"
FONT_ACHIEVE = os.path.join(_HERE, "fonts", "Achieve-Bold.ttf")
FONT_BOLD = r"C:\Windows\Fonts\arialbd.ttf"
FONT_COND = r"C:\Windows\Fonts\bahnschrift.ttf"

# ── site layout (must match TSP.Core.World.SpaceCenterSite) ──────────────────────────────────────────
# Rocket district: 4 complexes in 4 rows; complex yaw -90 deg puts the local +Y axis along site +X,
# i.e. VAB on the west, crawlerway/pad east of it (launch complexes face EAST, exhaust portal on +X).
# Complex 0 (Y=0) has its pad centre at the site origin = default spawn point on the launch table.
COMPLEX_ROW_SPACING = 900.0       # must match TSP.Core.World.SpaceCenterSite.ComplexRowSpacing
COMPLEXES = tuple(
    (-1380.0, i * COMPLEX_ROW_SPACING, -90.0) for i in range(4)
)
# complex-local module offsets (x right, y forward toward the pad); rotated by the complex yaw
MODULE_OFFSETS = {
    "forecourt": (0.0, 0.0),
    "vab": (0.0, 136.5),
    "crawlerway": (0.0, 182.5),
    "crawler": (0.0, 446.5),
    "pad": (0.0, 1380.0),        # pad centre = complex origin + 1380 along site +X
}
CRAWLERWAY_LEN = 817.5           # 182.5 -> 1000 (= pad ramp foot at pad local y -380)
# aircraft district (south): two 3200 x 60 m runways, 4 hangars (2 per runway) north of them
RUNWAYS = ((0.0, -1462.0), (0.0, -2450.0))
HANGAR_X = 700.0
HANGAR_OFFSET_Y = 382.0          # hangar centre north of runway centre (south wall at +344)
HANGARS = tuple((sx * HANGAR_X, ry + HANGAR_OFFSET_Y) for (_, ry) in RUNWAYS for sx in (-1.0, 1.0))
# shared facilities in the middle band between rocket rows and the aircraft district
COMM_POS = (-800.0, -890.0)
COMMAND_POS = (250.0, -900.0)    # north glass lobby faces the launch pads
TRAINING_POS = (1450.0, -900.0)
# orthographic road grid parameters (also used by the footprint checker)
BLVD_Y = -990.0
WEST_SPINE_X = -1560.0
PERIMETER_X = 1720.0
PERIMETER_SOUTH_Y = -2700.0
ROW2_SERVICE_Y = -1990.0
FORECOURT_HX, FORECOURT_HY = 118.0, 90.5


def complex_to_site(ci, lx, ly):
    """Complex-local (x right, y forward) -> site-local coordinates."""
    cx, cy, yaw = COMPLEXES[ci]
    th = math.radians(yaw)
    c, sn = math.cos(th), math.sin(th)
    return (cx + lx * c - ly * sn, cy + lx * sn + ly * c)


# preview placement: complex 0, one hangar, runway 1 and the shared modules in site coordinates
def _preview_placement():
    out = {}
    for mod, (lx, ly) in MODULE_OFFSETS.items():
        out[mod] = complex_to_site(0, lx, ly)
    out["hab"] = (-HANGAR_X, RUNWAYS[0][1] + HANGAR_OFFSET_Y)
    out["runway"] = RUNWAYS[0]
    out["roads"] = (0.0, 0.0)
    out["comm"] = COMM_POS
    out["command"] = COMMAND_POS
    out["training"] = TRAINING_POS
    return out


PREVIEW_PLACEMENT = _preview_placement()
PAD_DZ = 10.0
PAD_HALF = 110.0
PAD_RAMP_FOOT = -380.0
PAD_RAMP_TOP = -110.0
PAD_TABLE_TOP = 1.5                 # launch table top above deck (spawn lift = 10 + 1.5 m)


def _lin(c):
    def f(u):
        u = max(0.0, min(1.0, u))
        return u / 12.92 if u <= 0.04045 else ((u + 0.055) / 1.055) ** 2.4
    return (f(c[0]), f(c[1]), f(c[2]))


# `set`: tiling/unique texture set; `tint` linear RGB baseColorFactor; rough/metal factors (glTF).
MATERIALS = {
    # baked / unique sets
    "ScForecourt": dict(set="forecourt", tint=(1.0, 1.0, 1.0)),
    "ScRunway": dict(set="runway", tint=(1.0, 1.0, 1.0)),
    "ScPad": dict(set="pad", tint=(1.0, 1.0, 1.0)),
    "ScRoad": dict(set="road", tint=(1.0, 1.0, 1.0)),
    # tiling concrete (neutral grey, tinted)
    "ScConcrete": dict(set="concrete", tint=_lin((0.80, 0.79, 0.76))),
    "ScConcreteLight": dict(set="concrete", tint=_lin((0.92, 0.91, 0.88))),
    "ScConcreteDark": dict(set="concrete", tint=_lin((0.34, 0.33, 0.32))),
    "ScConcreteRoad": dict(set="concrete", tint=_lin((0.40, 0.40, 0.41))),
    "ScGravel": dict(set="concrete", tint=_lin((0.66, 0.60, 0.50))),
    # cladding / metal (shared VAB sets)
    "ScWall": dict(set="wall", tint=_lin((0.93, 0.94, 0.96)), rough=0.92, metal=0.06),
    "ScWallDark": dict(set="wall", tint=_lin((0.66, 0.70, 0.77)), rough=0.92, metal=0.06),
    "ScWallBlue": dict(set="wall", tint=_lin((0.18, 0.30, 0.48)), rough=0.92, metal=0.06),
    "ScWallRed": dict(set="wall", tint=_lin((0.52, 0.15, 0.12)), rough=0.92, metal=0.06),
    "ScMetalGalv": dict(set="metal", tint=_lin((0.82, 0.84, 0.87)), rough=0.80, metal=1.0),
    "ScMetalGray": dict(set="metal", tint=_lin((0.60, 0.63, 0.67)), rough=1.0, metal=0.22),
    "ScMetalDark": dict(set="metal", tint=_lin((0.30, 0.32, 0.36)), rough=1.0, metal=0.28),
    "ScMetalYellow": dict(set="metal", tint=_lin((0.93, 0.70, 0.10)), rough=0.95, metal=0.10),
    "ScMetalOrange": dict(set="metal", tint=_lin((0.92, 0.40, 0.07)), rough=0.95, metal=0.10),
    "ScMetalRed": dict(set="metal", tint=_lin((0.68, 0.11, 0.09)), rough=0.95, metal=0.10),
    "ScMetalBlue": dict(set="metal", tint=_lin((0.14, 0.31, 0.58)), rough=0.95, metal=0.12),
    "ScMetalWhite": dict(set="metal", tint=_lin((0.91, 0.92, 0.92)), rough=0.95, metal=0.10),
    "ScMetalGreen": dict(set="metal", tint=_lin((0.16, 0.42, 0.24)), rough=0.95, metal=0.10),
    "ScDishWhite": dict(set="metal", tint=_lin((0.90, 0.91, 0.92)), rough=0.90, metal=0.30, double_sided=True),
    "ScFlag": dict(set="flag", tint=(1.0, 1.0, 1.0), rough=1.0, metal=0.0, double_sided=True),
    # untextured
    "ScGlassDark": dict(color=_lin((0.22, 0.29, 0.38)), rough=0.10, metal=0.20),
    "ScGlassBlue": dict(color=_lin((0.50, 0.64, 0.76)), rough=0.08, metal=0.12),
    "ScPaintYellow": dict(color=_lin((0.86, 0.68, 0.12)), rough=0.85, metal=0.0),
    "ScPaintWhite": dict(color=_lin((0.84, 0.84, 0.80)), rough=0.85, metal=0.0),
    "ScRubber": dict(color=_lin((0.055, 0.055, 0.06)), rough=0.92, metal=0.0),
    "ScEmissiveWarm": dict(color=(0.0, 0.0, 0.0), emissive=(1.0, 0.78, 0.50), rough=1.0, metal=0.0),
    "ScEmissiveWhite": dict(color=(0.0, 0.0, 0.0), emissive=(0.92, 0.92, 0.86), rough=1.0, metal=0.0),
    "ScEmissiveRed": dict(color=(0.0, 0.0, 0.0), emissive=(0.90, 0.04, 0.02), rough=1.0, metal=0.0),
    "ScEmissiveBlue": dict(color=(0.0, 0.0, 0.0), emissive=(0.08, 0.24, 0.90), rough=1.0, metal=0.0),
    "ScEmissiveGreen": dict(color=(0.0, 0.0, 0.0), emissive=(0.06, 0.72, 0.18), rough=1.0, metal=0.0),
}
MAT_SPEC = MATERIALS

# set key -> (albedo, normal, orm); None = no map.  Paths are relative to OUT_DIR (../vab-interior = shared).
SET_FILES = {
    "concrete": ("sc_concrete.png", None, None),
    "road": ("sc_road.png", None, None),
    "runway": ("sc_runway.png", None, None),
    "pad": ("sc_pad.png", None, None),
    "forecourt": ("sc_forecourt.png", None, None),
    "metal": ("../vab-interior/metal_albedo.png", "../vab-interior/metal_normal.png", "../vab-interior/metal_orm.png"),
    "wall": ("../vab-interior/wall_albedo.png", "../vab-interior/wall_normal.png", "../vab-interior/wall_orm.png"),
    "flag": ("../vab-interior/flag_albedo.png", None, None),
}
TILE_BY_SET = {"concrete": 8.0, "metal": 2.0, "wall": 12.0}

# ── mesh buffers: one mesh object per (module, material) ─────────────────────────────────────────────

_BUFS = {}
_MODULE_MODS = {}


def buf(mod, mat):
    key = (mod, mat)
    b = _BUFS.get(key)
    if b is None:
        b = {"name": f"{mod}_{mat}", "mod": mod, "mat": mat, "verts": [], "faces": [], "fuv": []}
        _BUFS[key] = b
        _MODULE_MODS.setdefault(mod, [])
        if mat not in _MODULE_MODS[mod]:
            _MODULE_MODS[mod].append(mat)
    return b


class BufProxy:
    def __init__(self, key):
        self.key = key

    def add_face(self, pts, uvs=None):
        b = _BUFS[self.key]
        base = len(b["verts"])
        for p in pts:
            b["verts"].append((float(p[0]), float(p[1]), float(p[2])))
        b["faces"].append(tuple(range(base, base + len(pts))))
        b["fuv"].append(uvs)

    def add_raw(self, verts, faces):
        b = _BUFS[self.key]
        base = len(b["verts"])
        for p in verts:
            b["verts"].append((float(p[0]), float(p[1]), float(p[2])))
        for f in faces:
            b["faces"].append(tuple(base + i for i in f))
            b["fuv"].append(None)


def mb(mod, mat):
    buf(mod, mat)
    return BufProxy((mod, mat))


# ── primitives ───────────────────────────────────────────────────────────────────────────────────────

_ID = lambda x, y, z: (x, y, z)


def _box_local(g, P, x0, x1, y0, y1, z0, z1, faces="all"):
    if x0 > x1:
        x0, x1 = x1, x0
    if y0 > y1:
        y0, y1 = y1, y0
    if z0 > z1:
        z0, z1 = z1, z0
    if faces in ("all", "sides"):
        g.add_face([P(x0, y0, z0), P(x1, y0, z0), P(x1, y0, z1), P(x0, y0, z1)])      # -Y
        g.add_face([P(x1, y1, z0), P(x0, y1, z0), P(x0, y1, z1), P(x1, y1, z1)])      # +Y
        g.add_face([P(x0, y1, z0), P(x0, y0, z0), P(x0, y0, z1), P(x0, y1, z1)])      # -X
        g.add_face([P(x1, y0, z0), P(x1, y1, z0), P(x1, y1, z1), P(x1, y0, z1)])      # +X
    if faces == "all":
        g.add_face([P(x0, y0, z0), P(x0, y1, z0), P(x1, y1, z0), P(x1, y0, z0)])      # -Z
        g.add_face([P(x0, y0, z1), P(x1, y0, z1), P(x1, y1, z1), P(x0, y1, z1)])      # +Z


def box(g, x0, x1, y0, y1, z0, z1, faces="all"):
    _box_local(g, _ID, x0, x1, y0, y1, z0, z1, faces)


def quad(g, p0, p1, p2, p3):
    g.add_face([p0, p1, p2, p3])


def quad_uv(g, p0, p1, p2, p3, uv0, uv1, uv2, uv3):
    g.add_face([p0, p1, p2, p3], [uv0, uv1, uv2, uv3])


def tri_uv(g, p0, p1, p2, uv0, uv1, uv2):
    g.add_face([p0, p1, p2], [uv0, uv1, uv2])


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
    s = u.cross(a)
    return o, s, u, a, L


def bar(g, p0, p1, w, h, ref=(0.0, 0.0, 1.0), caps=True):
    f = _frame(p0, p1, ref)
    if f is None:
        return
    o, s, u, a, L = f

    def P(x, y, z):
        return tuple(o + s * x + u * y + a * z)

    _box_local(g, P, -w * 0.5, w * 0.5, -h * 0.5, h * 0.5, 0.0, L, "all" if caps else "sides")


def cyl(g, p0, p1, r0, seg=10, r1=None, caps=True, ref=(0.0, 0.0, 1.0)):
    if r1 is None:
        r1 = r0
    f = _frame(p0, p1, ref)
    if f is None:
        return
    o, s, u, a, L = f
    ang = [2.0 * math.pi * i / seg for i in range(seg)]
    b = g
    base = len(_BUFS[g.key]["verts"])
    ring0 = [tuple(o + s * (r0 * math.cos(t)) + u * (r0 * math.sin(t))) for t in ang]
    ring1 = [tuple(o + a * L + s * (r1 * math.cos(t)) + u * (r1 * math.sin(t))) for t in ang]
    bufv = _BUFS[g.key]["verts"]
    for p in ring0 + ring1:
        bufv.append((float(p[0]), float(p[1]), float(p[2])))
    faces = _BUFS[g.key]["faces"]
    fuv = _BUFS[g.key]["fuv"]
    for i in range(seg):
        j = (i + 1) % seg
        faces.append((base + i, base + j, base + seg + j, base + seg + i))
        fuv.append(None)
    if caps:
        faces.append(tuple(base + i for i in range(seg - 1, -1, -1)))
        fuv.append(None)
        faces.append(tuple(base + seg + i for i in range(seg)))
        fuv.append(None)


def tube(g, pts, radius, seg=8, caps=True):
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
            s = prev_s - t * prev_s.dot(t)
            if s.length < 1e-6:
                s = Vector((1.0, 0.0, 0.0))
            s.normalize()
            u = t.cross(s)
        prev_s = s
        ring = [tuple(p + s * (radius * math.cos(2 * math.pi * k / seg)) + u * (radius * math.sin(2 * math.pi * k / seg)))
                for k in range(seg)]
        rings.append(ring)
    b = _BUFS[g.key]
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
            b["fuv"].append(None)
    if caps:
        b["faces"].append(tuple(base + k for k in range(seg - 1, -1, -1)))
        b["fuv"].append(None)
        b["faces"].append(tuple(base + (n - 1) * seg + k for k in range(seg)))
        b["fuv"].append(None)


def sphere(g, cx, cy, cz, r, seg=14, rings=8):
    """UV sphere; poles along +Z."""
    b = _BUFS[g.key]
    base = len(b["verts"])
    for ri in range(rings + 1):
        phi = math.pi * ri / rings
        z = math.cos(phi)
        rr = math.sin(phi)
        for si in range(seg):
            th = 2.0 * math.pi * si / seg
            b["verts"].append((cx + r * rr * math.cos(th), cy + r * rr * math.sin(th), cz + r * z))
    for ri in range(rings):
        for si in range(seg):
            s2 = (si + 1) % seg
            a = base + ri * seg + si
            bq = base + ri * seg + s2
            c = base + (ri + 1) * seg + s2
            d = base + (ri + 1) * seg + si
            # outward winding: theta increases CCW seen from +Z, phi from top (+Z) down
            b["faces"].append((a, d, c, bq))
            b["fuv"].append(None)


def annulus(g, cx, cy, r_in, r_out, z0, z1, seg=20, inner=True, outer=True, top=True, bottom=False):
    """Flat ring (top face + skirt walls) centred at (cx, cy)."""
    b = _BUFS[g.key]
    base = len(b["verts"])
    ring = []
    for i in range(seg):
        t = 2.0 * math.pi * i / seg
        ring.append((math.cos(t), math.sin(t)))
    idx = {}
    for name, r, z in (("it", r_in, z1), ("ot", r_out, z1), ("ib", r_in, z0), ("ob", r_out, z0)):
        idx[name] = len(b["verts"])
        for c, s in ring:
            b["verts"].append((cx + r * c, cy + r * s, z))
    fi = idx["it"]
    fo = idx["ot"]
    ib = idx["ib"]
    ob = idx["ob"]
    for i in range(seg):
        j = (i + 1) % seg
        if top:
            b["faces"].append((fi + i, fo + i, fo + j, fi + j))
            b["fuv"].append(None)
        if outer:
            b["faces"].append((fo + i, ob + i, ob + j, fo + j))
            b["fuv"].append(None)
        if inner:
            b["faces"].append((fi + j, ib + j, ib + i, fi + i))
            b["fuv"].append(None)
        if bottom:
            b["faces"].append((ib + j, ob + j, ob + i, ib + i))
            b["fuv"].append(None)


# ── text ─────────────────────────────────────────────────────────────────────────────────────────────

_FONT_CACHE = {}


def _font(path):
    f = _FONT_CACHE.get(path)
    if f is None:
        f = bpy.data.fonts.load(path, check_existing=True)
        _FONT_CACHE[path] = f
    return f


def _text_mesh(text, cap_h, font_path, extrude_m, spacing=1.0, resolution=3):
    """Extruded text normalised so the glyph bbox height equals `cap_h`; lies in XY (normal +Z), centred."""
    curve = bpy.data.curves.new("_sc_tmp_text", type="FONT")
    curve.body = text
    curve.size = 1.0
    curve.extrude = 0.0
    curve.bevel_depth = 0.0
    curve.align_x = "CENTER"
    curve.align_y = "CENTER"
    curve.space_character = spacing
    curve.resolution_u = resolution
    curve.fill_mode = "BOTH"
    f = _font(font_path)
    if f is not None:
        curve.font = f
    obj = bpy.data.objects.new("_sc_tmp_text", curve)
    bpy.context.scene.collection.objects.link(obj)
    deps = bpy.context.evaluated_depsgraph_get()
    ev = obj.evaluated_get(deps)
    mesh = ev.to_mesh()
    verts = [tuple(v.co) for v in mesh.vertices]
    faces = [tuple(p.vertices) for p in mesh.polygons]
    ev.to_mesh_clear()
    bpy.data.objects.remove(obj, do_unlink=True)
    bpy.data.curves.remove(curve)
    if not verts:
        return [], []
    vy = [v[1] for v in verts]
    vx = [v[0] for v in verts]
    h_cur = max(vy) - min(vy)
    scale = cap_h / h_cur if h_cur > 1e-9 else 1.0
    cx = 0.5 * (min(vx) + max(vx))
    cy = 0.5 * (min(vy) + max(vy))
    # glyph z spans +-extrude (extrude of the 1.0-size curve); normalise it to +-extrude_m/2
    zs = [v[2] for v in verts]
    hz = max(zs) - min(zs)
    sz = (extrude_m / hz) if (extrude_m > 0 and hz > 1e-9) else 0.0
    out = [((v[0] - cx) * scale, (v[1] - cy) * scale, v[2] * sz) for v in verts]
    return out, faces


def add_text(g, text, cap_h, origin, font=FONT_BOLD, normal=(0.0, -1.0, 0.0), extrude=0.12, spacing=1.0):
    """Place extruded text centred at `origin`; reads left-to-right for a viewer outside looking along -normal."""
    verts, faces = _text_mesh(text, cap_h, font, extrude, spacing)
    if not verts:
        return
    n = Vector(normal).normalized()
    up = Vector((0.0, 0.0, 1.0)) if abs(n.z) < 0.9 else Vector((0.0, 1.0, 0.0))
    right = up.cross(n).normalized()
    up2 = n.cross(right).normalized()
    o = Vector(origin)
    v2 = [tuple(o + right * v[0] + up2 * v[1] + n * v[2]) for v in verts]
    g.add_raw(v2, faces)


def add_floor_text(g, text, cap_h, cx, cy, z, rot_z=0.0, font=FONT_ACHIEVE, extrude=0.02, spacing=1.0):
    verts, faces = _text_mesh(text, cap_h, font, extrude, spacing)
    if not verts:
        return
    m = Matrix.Translation((cx, cy, z)) @ Matrix.Rotation(rot_z, 4, "Z")
    g.add_raw([tuple(m @ Vector(v)) for v in verts], faces)


# ── flag with wavy cloth ─────────────────────────────────────────────────────────────────────────────

def add_flag(g_flag, g_pole, base, pole_h, flag_w, fly=(1.0, 0.0, 0.0), top_gap=0.8, wave=0.85,
             nx=10, ny=5, pole_r=0.17, finial_mat="ScMetalYellow"):
    bx, by, bz = base
    cyl(g_pole, (bx, by, bz), (bx, by, bz + pole_h), pole_r, 10, pole_r * 0.55)
    sphere(g_pole, bx, by, bz + pole_h + pole_r * 0.9, pole_r * 1.3, 8, 5)
    fw = Vector(fly).normalized()
    side = Vector((0.0, 0.0, 1.0)).cross(fw)            # horizontal, perpendicular to fly
    fh = flag_w / 1.9
    z_top = bz + pole_h - top_gap
    verts = []
    uvs = []
    for j in range(ny + 1):
        v = j / ny
        for i in range(nx + 1):
            u = i / nx
            # amplitude grows toward the fly end; two travelling sine components
            a = wave * (0.15 + 0.85 * u)
            off = a * math.sin(u * 2.0 * math.pi * 1.6 - v * 1.3) + 0.35 * a * math.sin(u * 2.0 * math.pi * 3.1 + v * 2.2)
            droop = 0.03 * flag_w * (u ** 2) * (1.0 - 0.5 * v)
            p = Vector((bx, by, z_top)) + fw * (flag_w * u + 0.15) + side * off - Vector((0, 0, 1)) * (fh * v + droop)
            verts.append(tuple(p))
            uvs.append((u, 1.0 - v))
    faces = []
    for j in range(ny):
        for i in range(nx):
            a = j * (nx + 1) + i
            faces.append((a, a + 1, a + nx + 2, a + nx + 1))
    base_i = len(_BUFS[g_flag.key]["verts"])
    b = _BUFS[g_flag.key]
    for p in verts:
        b["verts"].append((float(p[0]), float(p[1]), float(p[2])))
    for fidx, f in enumerate(faces):
        b["faces"].append(tuple(base_i + k for k in f))
        b["fuv"].append([uvs[i] for i in f])


# ── modules ──────────────────────────────────────────────────────────────────────────────────────────


def build_forecourt():
    mod = "forecourt"
    g = mb(mod, "ScForecourt")
    hx, hy = FORECOURT_HX, FORECOURT_HY
    z0 = 0.05
    quad_uv(g, (-hx, -hy, z0), (hx, -hy, z0), (hx, hy, z0), (-hx, hy, z0),
            (0, 0), (1, 0), (1, 1), (0, 1))

    c = mb(mod, "ScConcrete")
    cw = 0.55
    box(c, -hx - cw, -hx, -hy - cw, hy, -0.4, 0.26)                  # west curb
    box(c, hx, hx + cw, -hy - cw, hy, -0.4, 0.26)                    # east curb
    box(c, -hx - cw, -7.6, -hy - cw, -hy, -0.4, 0.26)                # south curb west of the lane
    box(c, 7.6, hx + cw, -hy - cw, -hy, -0.4, 0.26)                  # south curb east of the lane

    yl = mb(mod, "ScMetalYellow")
    for (bx, by) in ((-8.3, -88.6), (8.3, -88.6), (-8.3, -80.5), (8.3, -80.5),
                     (-113.0, -86.0), (113.0, -86.0), (-113.0, 78.0), (113.0, 78.0)):
        cyl(yl, (bx, by, 0.05), (bx, by, 1.05), 0.30, 8, 0.30)
        cyl(yl, (bx, by, 1.05), (bx, by, 1.25), 0.34, 8, 0.34)

    # light poles (dark pole + emissive head)
    galv = mb(mod, "ScMetalGalv")
    dark = mb(mod, "ScMetalDark")
    warm = mb(mod, "ScEmissiveWarm")
    for (lx, ly, dx) in ((-106.0, -78.0, 1.0), (106.0, -78.0, -1.0), (-106.0, 74.0, 1.0), (106.0, 74.0, -1.0)):
        cyl(galv, (lx, ly, 0.05), (lx, ly, 13.0), 0.22, 8, 0.13)
        bar(galv, (lx, ly, 12.8), (lx + dx * 2.4, ly, 12.8), 0.16, 0.16)
        box(dark, lx + dx * 1.5 - 0.65, lx + dx * 1.5 + 0.65, ly - 0.28, ly + 0.28, 12.62, 12.86)
        box(warm, lx + dx * 1.5 - 0.55, lx + dx * 1.5 + 0.55, ly - 0.20, ly + 0.20, 12.52, 12.63)

    # two small TSP flags flanking the VAB front
    for (fx, fy) in ((-96.0, 80.0), (96.0, 80.0)):
        add_flag(mb(mod, "ScFlag"), mb(mod, "ScMetalWhite"), (fx, fy, 0.05), 15.0, 4.4,
                 fly=(1.0 if fx < 0 else -1.0, 0.0, 0.0), wave=0.35, nx=8, ny=4, pole_r=0.13)


def build_vab():
    mod = "vab"
    HX, HY, H = 58.0, 46.0, 146.0
    DHW, DH = 21.0, 118.0
    wall = mb(mod, "ScWall")
    wdark = mb(mod, "ScWallDark")
    conc = mb(mod, "ScConcrete")
    gray = mb(mod, "ScMetalGray")
    dark = mb(mod, "ScMetalDark")
    yel = mb(mod, "ScMetalYellow")
    white = mb(mod, "ScMetalWhite")
    blue = mb(mod, "ScMetalBlue")

    def wall_quad(g, x0, x1, y, z0, z1, n):
        if n == "-y":
            quad(g, (x0, y, z0), (x1, y, z0), (x1, y, z1), (x0, y, z1))
        else:
            quad(g, (x1, y, z0), (x0, y, z0), (x0, y, z1), (x1, y, z1))

    # main cladding: south (-Y) and north (+Y) faces with high-bay door openings
    for (y, n) in ((-HY, "-y"), (HY, "+y")):
        for (x0, x1) in ((-HX, -DHW), (DHW, HX)):
            wall_quad(wall, x0, x1, y, 1.4, H, n)
        wall_quad(wall, -DHW, DHW, y, DH, H, n)
    # east / west walls
    quad(wall, (HX, -HY, 1.4), (HX, HY, 1.4), (HX, HY, H), (HX, -HY, H))          # east (+X)
    quad(wall, (-HX, HY, 1.4), (-HX, -HY, 1.4), (-HX, -HY, H), (-HX, HY, H))      # west (-X)
    # roof + parapet
    quad(gray, (-HX, -HY, H), (HX, -HY, H), (HX, HY, H), (-HX, HY, H))
    box(gray, -HX - 0.35, HX + 0.35, -HY - 0.35, -HY + 0.7, H - 1.8, H + 0.5)
    box(gray, -HX - 0.35, HX + 0.35, HY - 0.7, HY + 0.35, H - 1.8, H + 0.5)
    box(gray, -HX - 0.35, -HX + 0.7, -HY + 0.7, HY - 0.7, H - 1.8, H + 0.5)
    box(gray, HX - 0.7, HX + 0.35, -HY + 0.7, HY - 0.7, H - 1.8, H + 0.5)

    # concrete plinth around the base (stops flush at the door jambs: no slit between plinth and door)
    box(conc, -HX - 0.3, -DHW, -HY - 0.3, -HY, -0.4, 1.4)
    box(conc, DHW, HX + 0.3, -HY - 0.3, -HY, -0.4, 1.4)
    box(conc, -HX - 0.3, -DHW, HY, HY + 0.3, -0.4, 1.4)
    box(conc, DHW, HX + 0.3, HY, HY + 0.3, -0.4, 1.4)
    # corner infill blocks closing the tiny sliver where the plinth meets the jamb faces (z 0..1.4)
    box(conc, -DHW, -DHW + 0.02, -HY - 0.3, -HY, -0.4, 1.4)
    box(conc, DHW - 0.02, DHW, -HY - 0.3, -HY, -0.4, 1.4)
    box(conc, -DHW, -DHW + 0.02, HY, HY + 0.3, -0.4, 1.4)
    box(conc, DHW - 0.02, DHW, HY, HY + 0.3, -0.4, 1.4)
    box(conc, -HX - 0.3, -HX, -HY, HY, -0.4, 1.4)
    box(conc, HX, HX + 0.3, -HY, HY, -0.4, 1.4)

    # pilasters on all four facades (slightly darker cladding -> relief instead of a flat box)
    for x in (-54.5, -44.0, -34.0, -24.0, 24.0, 34.0, 44.0, 54.5):
        box(wdark, x - 0.85, x + 0.85, -HY - 0.45, -HY, 1.4, H)
        box(wdark, x - 0.85, x + 0.85, HY, HY + 0.45, 1.4, H)
    for y in (-40.0, -29.0, -18.0, -7.0, 4.0, 15.0, 26.0, 37.0):
        box(wdark, HX, HX + 0.45, y - 0.85, y + 0.85, 1.4, H)
        box(wdark, -HX - 0.45, -HX, y - 0.85, y + 0.85, 1.4, H)
    # horizontal girts (bands), kept out of the door openings
    for z in (24.0, 48.0, 72.0, 96.0, 120.0):
        for (x0, x1) in ((-HX, -DHW - 0.8), (DHW + 0.8, HX)):
            box(wdark, x0, x1, -HY - 0.3, -HY, z - 0.35, z + 0.35)
            box(wdark, x0, x1, HY, HY + 0.3, z - 0.35, z + 0.35)
        box(wdark, HX, HX + 0.3, -HY, HY, z - 0.35, z + 0.35)
        box(wdark, -HX - 0.3, -HX, -HY, HY, z - 0.35, z + 0.35)

    # high-bay doors (both ends): recess, jambs, 2 x 8 leaf panels, guides, hood
    for (ywall, sgn) in ((-HY, -1.0), (HY, 1.0)):
        yd = ywall - sgn * 2.6                                # door plane (recessed into the wall)
        # jambs + soffit (true inward-facing reveals: north/south windings were reversed and culled,
        # which left a see-through gap beside the doors)
        y_lo, y_hi = min(yd, ywall), max(yd, ywall)
        quad(dark, (-DHW, y_lo, 0.0), (-DHW, y_hi, 0.0), (-DHW, y_hi, DH), (-DHW, y_lo, DH))            # left jamb faces +X
        quad(dark, (DHW, y_hi, 0.0), (DHW, y_lo, 0.0), (DHW, y_lo, DH), (DHW, y_hi, DH))                # right jamb faces -X
        quad(dark, (-DHW, y_hi, DH), (DHW, y_hi, DH), (DHW, y_lo, DH), (-DHW, y_lo, DH))                # soffit faces -Z
        # back of the recess
        yb_ = yd - sgn * 0.35
        if sgn < 0:
            quad(dark, (-DHW, yb_, 0.0), (DHW, yb_, 0.0), (DHW, yb_, DH), (-DHW, yb_, DH))
        else:
            quad(dark, (DHW, yb_, 0.0), (-DHW, yb_, 0.0), (-DHW, yb_, DH), (DHW, yb_, DH))
        # leaves: full-width panels that seat exactly on both jambs and the soffit (0.02 m seam only)
        lh = DH / 8.0
        for k in range(8):
            z0 = k * lh + 0.02
            z1 = (k + 1) * lh - 0.02
            for (x0, x1) in ((-DHW, -0.35), (0.35, DHW)):
                ya, yb = sorted((yd, yd - sgn * 0.55))
                box(gray if k % 3 else white, x0, x1, ya, yb, z0, z1)
                # horizontal stiffener rib per leaf
                yr0, yr1 = sorted((yd - sgn * 0.55, yd - sgn * 0.85))
                box(dark, x0 + 0.4, x1 - 0.4, yr0, yr1, z0 + lh * 0.45, z0 + lh * 0.55)
        # centre mullion + side guide rails (yellow) + threshold
        ya, yb = sorted((yd, yd - sgn * 0.95))
        box(yel, -0.35, 0.35, ya, yb, 0.0, DH)
        for gx in (-DHW - 0.1, DHW - 0.5):
            box(yel, gx, gx + 0.6, ya, yb, 0.0, DH + 1.2)
        box(conc, -DHW, DHW, yd, ywall, -0.4, 0.12)
        # steel surround frame on the facade closing the wall/opening seam (outer face of the wall)
        fy0, fy1 = sorted((ywall, ywall + sgn * 0.32))
        box(dark, -DHW - 0.55, -DHW + 0.05, fy0, fy1, 0.0, DH + 0.8)
        box(dark, DHW - 0.05, DHW + 0.55, fy0, fy1, 0.0, DH + 0.8)
        box(dark, -DHW - 0.55, DHW + 0.55, fy0, fy1, DH, DH + 0.8)
        # hood beam over the opening + red warning lamps
        y0, y1 = (sorted((ywall - sgn * 0.9, ywall + sgn * 0.55)))
        box(dark, -DHW - 3.0, DHW + 3.0, y0, y1, DH, DH + 2.6)
        red = mb(mod, "ScEmissiveRed")
        for lx in (-15.0, -5.0, 5.0, 15.0):
            ly0, ly1 = sorted((ywall + sgn * 0.55, ywall + sgn * 0.75))
            box(red, lx - 0.35, lx + 0.35, ly0, ly1, DH + 1.0, DH + 1.7)

    # big lettering on the south and north facades
    for (y, n) in ((-HY - 0.1, (0.0, -1.0, 0.0)), (HY + 0.1, (0.0, 1.0, 0.0))):
        add_text(blue, "TSP", 11.0, (0.0, y, 133.0), font=FONT_ACHIEVE, normal=n, extrude=0.7, spacing=1.05)
        add_text(blue, "VEHICLE ASSEMBLY BUILDING", 2.7, (0.0, y + (0.0 if n[1] < 0 else 0.0), 124.6),
                 font=FONT_COND, normal=n, extrude=0.28, spacing=1.18)

    # banner flag on the south facade, right of the door (wavy cloth)
    gf = mb(mod, "ScFlag")
    bx0, bx1, bz0 = 25.5, 55.0, 72.0
    bw, bh = bx1 - bx0, (bx1 - bx0) / 1.9
    bz1 = bz0 + bh
    nx, ny = 10, 5
    fv, fuv = [], []
    for j in range(ny + 1):
        v = j / ny
        for i in range(nx + 1):
            u = i / nx
            wave = 0.30 * math.sin(u * 2.0 * math.pi * 1.5 + v * 0.8) * (0.2 + 0.8 * u)
            fv.append((bx0 + bw * u, -HY - 0.28 - wave, bz0 + bh * v))
            fuv.append((u, v))
    base_i = len(_BUFS[gf.key]["verts"])
    for p in fv:
        _BUFS[gf.key]["verts"].append(p)
    for j in range(ny):
        for i in range(nx):
            a = j * (nx + 1) + i
            f = (a, a + 1, a + nx + 2, a + nx + 1)
            _BUFS[gf.key]["faces"].append(tuple(base_i + k for k in f))
            _BUFS[gf.key]["fuv"].append([fuv[k] for k in f])
    galv = mb(mod, "ScMetalGalv")
    cyl(galv, (bx0 - 0.4, -HY - 0.55, bz1 + 0.35), (bx1 + 0.4, -HY - 0.55, bz1 + 0.35), 0.2, 10)
    cyl(galv, (bx0 - 0.3, -HY - 0.5, bz1 + 0.35), (bx0 - 0.3, -HY - 0.02, bz1 + 0.35), 0.16, 8)
    cyl(galv, (bx1 + 0.3, -HY - 0.5, bz1 + 0.35), (bx1 + 0.3, -HY - 0.02, bz1 + 0.35), 0.16, 8)

    # low annex on the east side: assembly support / offices
    ax0, ax1, ay0, ay1, ah = HX, HX + 40.0, -30.0, 22.0, 22.0
    quad(wall, (ax1, ay0, 1.2), (ax1, ay1, 1.2), (ax1, ay1, ah), (ax1, ay0, ah))            # east
    quad(wall, (ax0, ay0, 1.2), (ax1, ay0, 1.2), (ax1, ay0, ah), (ax0, ay0, ah))            # south
    quad(wall, (ax1, ay1, 1.2), (ax0, ay1, 1.2), (ax0, ay1, ah), (ax1, ay1, ah))            # north
    quad(gray, (ax0, ay0, ah), (ax1, ay0, ah), (ax1, ay1, ah), (ax0, ay1, ah))
    box(gray, ax0, ax1 + 0.3, ay0 - 0.3, ay1 + 0.3, ah - 0.6, ah + 0.45)
    box(conc, ax0, ax1 + 0.3, ay0 - 0.3, ay1 + 0.3, -0.4, 1.2)
    # ribbon window on the annex south face + text
    box(mb(mod, "ScGlassDark"), ax0 + 5.0, ax1 - 4.0, ay0 - 0.16, ay0, 8.2, 12.6)
    for wx in (ax0 + 5.0, ax0 + 15.0, ax0 + 25.0, ax1 - 4.0 - 0.25):
        box(white, wx, wx + 0.25, ay0 - 0.24, ay0, 8.0, 12.8)
    box(white, ax0 + 5.0, ax1 - 4.0, ay0 - 0.24, ay0, 8.0, 8.3)
    box(white, ax0 + 5.0, ax1 - 4.0, ay0 - 0.24, ay0, 12.5, 12.8)
    add_text(blue, "ASSEMBLY SUPPORT", 2.2, (ax0 + 20.0, ay0 - 0.12, 17.0), font=FONT_COND,
             normal=(0.0, -1.0, 0.0), extrude=0.22, spacing=1.15)
    # annex roof plant + door
    for i in range(3):
        cx = ax0 + 8.0 + i * 11.0
        box(gray, cx - 3.2, cx + 3.2, 2.0, 11.0, ah + 0.4, ah + 3.4)
        for zz in (ah + 1.2, ah + 2.2):
            box(dark, cx - 2.8, cx + 2.8, 1.85, 2.0, zz, zz + 0.35)
    box(dark, ax0 + 2.0, ax0 + 5.2, ay0 - 0.1, ay0 + 0.05, 0.0, 3.8)

    # roof plant on the high bay
    for (cx, cy, sx, sy, sh) in ((-36.0, -24.0, 15.0, 9.0, 4.6), (-8.0, -27.0, 12.0, 7.0, 3.8),
                                 (20.0, -24.0, 14.0, 9.0, 4.6), (40.0, 6.0, 11.0, 8.0, 4.2),
                                 (-34.0, 18.0, 13.0, 8.0, 4.2), (4.0, 20.0, 12.0, 7.0, 3.6)):
        box(gray, cx - sx * 0.5, cx + sx * 0.5, cy - sy * 0.5, cy + sy * 0.5, H, H + sh)
        box(dark, cx - sx * 0.5 - 0.2, cx + sx * 0.5 + 0.2, cy - sy * 0.5 - 0.2, cy + sy * 0.5 + 0.2,
            H + sh, H + sh + 0.35)
        for k in range(3):
            zz = H + 1.0 + k * 1.1
            box(dark, cx - sx * 0.5 - 0.06, cx + sx * 0.5 + 0.06, cy - sy * 0.5 + 0.4, cy - sy * 0.5 + 0.62, zz, zz + 0.4)
    cyl(galv, (-49.0, 30.0, H), (-49.0, 30.0, H + 7.0), 1.5, 12)
    cyl(dark, (-49.0, 30.0, H + 7.0), (-49.0, 30.0, H + 8.0), 1.9, 12)
    cyl(galv, (48.0, -34.0, H), (48.0, -34.0, H + 6.0), 1.2, 12)
    cyl(dark, (48.0, -34.0, H + 6.0), (48.0, -34.0, H + 6.9), 1.6, 12)
    for (mx, my, mh) in ((52.0, 40.0, 13.0), (-52.0, 40.0, 10.0), (30.0, 42.0, 8.0)):
        cyl(galv, (mx, my, H), (mx, my, H + mh), 0.22, 6, 0.06)
    red = mb(mod, "ScEmissiveRed")
    for (bx_, by_) in ((-56.0, -44.0), (56.0, -44.0), (-56.0, 44.0), (56.0, 44.0)):
        cyl(dark, (bx_, by_, H), (bx_, by_, H + 3.6), 0.14, 6)
        box(red, bx_ - 0.45, bx_ + 0.45, by_ - 0.45, by_ + 0.45, H + 3.5, H + 4.4)

    # wall fittings: downpipes on the west wall, cable tray along the south base, floodlights over the door
    for py in (-40.0, -10.0, 20.0, 40.0):
        cyl(galv, (-HX - 0.45, py, 0.8), (-HX - 0.45, py, H - 2.0), 0.28, 8)
    box(dark, -HX + 2.0, -DHW - 3.0, -HY - 0.65, -HY - 0.3, 2.4, 3.0)
    box(dark, DHW + 3.0, HX - 2.0, -HY - 0.65, -HY - 0.3, 2.4, 3.0)
    warm = mb(mod, "ScEmissiveWarm")
    for lx in (-38.0, -26.0, 26.0, 38.0):
        box(dark, lx - 1.2, lx + 1.2, -HY - 1.1, -HY - 0.05, DH + 2.7, DH + 3.0)
        box(warm, lx - 1.0, lx + 1.0, -HY - 0.95, -HY - 0.25, DH + 2.62, DH + 2.72)
    # fire-escape style access stair on the west wall
    for k in range(3):
        z = 30.0 + k * 26.0
        bar(dark, (-HX - 0.9, -22.0, z), (-HX - 0.9, -10.0, z + 8.0), 1.4, 0.16)
        box(dark, -HX - 1.6, -HX - 0.4, -10.6, -8.0, z + 8.0, z + 8.18)
        box(dark, -HX - 1.6, -HX - 0.4, -23.0, -20.6, z, z + 0.18)


def build_crawlerway():
    mod = "crawlerway"
    L = CRAWLERWAY_LEN
    g = mb(mod, "ScGravel")
    # twin lanes (12 m each, centres +-10 m), slightly above the terrain plane
    for (x0, x1) in ((-16.0, -4.0), (4.0, 16.0)):
        quad(g, (x0, 0.0, 0.10), (x1, 0.0, 0.10), (x1, L, 0.10), (x0, L, 0.10))
    # median
    gd = mb(mod, "ScConcrete")
    quad(gd, (-4.0, 0.0, 0.04), (4.0, 0.0, 0.04), (4.0, L, 0.04), (-4.0, L, 0.04))
    # berms / curbs along the outer edges and the median
    cl = mb(mod, "ScConcreteLight")
    for x0, x1 in ((-17.5, -16.6), (16.6, 17.5), (-4.55, -4.0), (4.0, 4.55)):
        box(cl, x0, x1, 0.0, L, -0.2, 0.36)
    # catenary-light masts alternating sides
    galv = mb(mod, "ScMetalGalv")
    dark = mb(mod, "ScMetalDark")
    warm = mb(mod, "ScEmissiveWarm")
    cbase = mb(mod, "ScConcrete")
    for i, y in enumerate((60.0, 210.0, 360.0, 510.0, 660.0, 790.0)):
        for sgn in (-1.0, 1.0):
            x = sgn * 21.0
            box(cbase, x - 0.7, x + 0.7, y - 0.7, y + 0.7, -0.3, 0.35)
            cyl(galv, (x, y, 0.35), (x, y, 10.2), 0.17, 8, 0.11)
            bar(galv, (x, y, 10.0), (x - sgn * 2.6, y, 10.0), 0.14, 0.14)
            box(dark, x - sgn * 2.6 - 0.75, x - sgn * 2.6 + 0.75, y - 0.28, y + 0.28, 9.86, 10.06)
            box(warm, x - sgn * 2.6 - 0.6, x - sgn * 2.6 + 0.6, y - 0.2, y + 0.2, 9.76, 9.87)


def build_crawler():
    mod = "crawler"
    dark = mb(mod, "ScMetalDark")
    gray = mb(mod, "ScMetalGray")
    yel = mb(mod, "ScMetalYellow")
    galv = mb(mod, "ScMetalGalv")
    orange = mb(mod, "ScMetalOrange")
    red = mb(mod, "ScEmissiveRed")
    rubber = mb(mod, "ScRubber")
    glass = mb(mod, "ScGlassDark")
    white = mb(mod, "ScMetalWhite")

    # ── crawler transporter base ──
    for sgn in (-1.0, 1.0):
        for sy in (-1.0, 1.0):
            cy = sy * 11.5
            cx = sgn * 10.0
            box(dark, cx - 4.0, cx + 4.0, cy - 7.0, cy + 7.0, 0.0, 3.2)
            # tread shoes: ribs across the track ends
            for k in range(4):
                yy = cy - 7.0 + k * 4.5
                box(gray, cx - 4.15, cx + 4.15, yy, yy + 1.6, -0.02, 3.3)
            # drive housings
            box(gray, cx - 3.4, cx + 3.4, cy - 5.2, cy + 5.2, 3.2, 4.0)
    # main deck slab on the trucks
    box(yel, -14.2, 14.2, -18.0, 18.0, 4.0, 5.0)
    box(gray, -12.0, 12.0, -16.0, 16.0, 5.0, 5.16)
    # 4 corner control cabs
    for sx in (-1.0, 1.0):
        for sy in (-1.0, 1.0):
            cx, cy = sx * 12.6, sy * 16.2
            box(white, cx - 1.25, cx + 1.25, cy - 1.25, cy + 1.25, 5.0, 7.6)
            box(glass, cx - 1.0, cx + 1.0, cy + sy * 1.25, cy + sy * 1.42, 6.2, 7.3)
            box(glass, cx + sx * 1.25, cx + sx * 1.42, cy - 1.0, cy + 1.0, 6.2, 7.3)
            box(gray, cx - 1.45, cx + 1.45, cy - 1.45, cy + 1.45, 7.6, 7.85)
            box(red, cx - 0.18, cx + 0.18, cy - 0.18, cy + 0.18, 7.85, 8.3)
    # perimeter railing + posts on the crawler deck corners
    for sgn in (-1.0, 1.0):
        box(yel, -14.2, 14.2, sgn * 18.0 - 0.07, sgn * 18.0 + 0.07, 5.95, 6.08)
        box(yel, sgn * 14.2 - 0.07, sgn * 14.2 + 0.07, -18.0, 18.0, 5.95, 6.08)
        for sy in (-1.0, 1.0):
            box(yel, sgn * 14.2 - 0.09, sgn * 14.2 + 0.09, sy * 18.0 - 0.09, sy * 18.0 + 0.09, 5.0, 6.1)
    # diesel tanks on deck edges
    for sgn in (-1.0, 1.0):
        cyl(galv, (sgn * 11.0, -6.0, 5.7), (sgn * 11.0, 6.0, 5.7), 1.05, 10)
        for ty in (-5.5, 0.0, 5.5):
            box(yel, sgn * 11.0 - 1.3, sgn * 11.0 + 1.3, ty - 0.3, ty + 0.3, 5.0, 5.5)

    # ── vertical transport platform (stacked on the crawler) ──
    for sgn in (-1.0, 1.0):
        for sy in (-1.0, 1.0):
            box(yel, sgn * 13.0 - 1.2, sgn * 13.0 + 1.2, sy * 11.5 - 1.2, sy * 11.5 + 1.2, 5.0, 6.2)
    box(gray, -21.0, 21.0, -18.0, 18.0, 6.2, 9.4)                       # slab body
    box(yel, -21.4, 21.4, -18.4, -17.4, 6.2, 7.5)                       # yellow lower edge band
    box(yel, -21.4, 21.4, 17.4, 18.4, 6.2, 7.5)
    box(yel, -21.4, -20.4, -17.4, 17.4, 6.2, 7.5)
    box(yel, 20.4, 21.4, -17.4, 17.4, 6.2, 7.5)
    box(white, -21.4, 21.4, -18.4, -17.4, 7.5, 9.9)                     # white upper slab edge
    box(white, -21.4, 21.4, 17.4, 18.4, 7.5, 9.9)
    box(white, -21.4, -20.4, -17.4, 17.4, 7.5, 9.9)
    box(white, 20.4, 21.4, -17.4, 17.4, 7.5, 9.9)
    box(gray, -20.4, 20.4, -17.4, 17.4, 9.4, 9.85)                      # top deck plate
    # two exhaust openings
    for hx in (-8.0, 8.0):
        cyl(rubber, (hx, 0.0, 9.84), (hx, 0.0, 9.97), 4.4, 20)
        annulus(orange, hx, 0.0, 4.4, 5.0, 9.84, 9.95, seg=20, inner=False, bottom=False)
    # deck centre channel + hold-down arms + mast stubs
    box(dark, -17.0, 17.0, -0.7, 0.7, 9.85, 9.93)
    for (hx, hy) in ((-15.5, -12.0), (15.5, -12.0), (-15.5, 12.0), (15.5, 12.0)):
        box(orange, hx - 1.4, hx + 1.4, hy - 1.4, hy + 1.4, 9.85, 11.1)
        cyl(dark, (hx, hy, 11.1), (hx, hy, 12.3), 0.45, 10)
        box(red, hx - 0.22, hx + 0.22, hy - 0.22, hy + 0.22, 12.3, 12.6)
    for (mx, my) in ((-15.0, 0.0), (15.0, 0.0)):
        box(gray, mx - 1.1, mx + 1.1, my - 1.1, my + 1.1, 9.85, 12.6)
        box(dark, mx - 1.3, mx + 1.3, my - 1.3, my + 1.3, 12.6, 12.9)
    # hand rails around the platform deck
    for sgn in (-1.0, 1.0):
        box(yel, -20.6, 20.6, sgn * 17.6 - 0.06, sgn * 17.6 + 0.06, 10.75, 10.87)
        box(yel, sgn * 20.9 - 0.06, sgn * 20.9 + 0.06, -17.6, 17.6, 10.75, 10.87)
        for k in range(-3, 4):
            box(yel, k * 6.8 - 0.07, k * 6.8 + 0.07, sgn * 17.6 - 0.07, sgn * 17.6 + 0.07, 9.85, 10.87)
            box(yel, sgn * 20.9 - 0.07, sgn * 20.9 + 0.07, k * 5.8 - 0.07, k * 5.8 + 0.07, 9.85, 10.87)


def build_pad():
    """Launch pad in complex-local axes: +Y = forward (exhaust exit / site east after the complex -90 deg
    yaw), +X = right, ramp enters from -Y (site west).  Solid deck with a 10 x 10 m square flame hole at
    the rocket station covered by a sewer-style steel grate (8 m pit below with a steel deflector cone
    and a tunnel mouth toward +Y), massive exhaust portal house on the +Y side, 92 m lattice service tower
    (no crane, no swing arms), two 92 m propellant towers, ground-mounted deluge nozzles only (no tall
    water masts), 270 m gentle ramp, flag pole and four lightning masts outside the mound, flare stack."""
    mod = "pad"
    DZ = PAD_DZ                    # 10 m deck height
    TOP = PAD_HALF                 # 110 m deck half extent -> 220 x 220 m pad texture
    BASE = 150.0                   # embankment foot half extent
    FZ = 1.2
    RAMP_B, RAMP_T = PAD_RAMP_FOOT, PAD_RAMP_TOP   # -380 .. -110 m (270 m run for 10 m rise = 2.1 deg)
    RW = 15.0                      # ramp half width
    conc = mb(mod, "ScConcrete")
    cl = mb(mod, "ScConcreteLight")
    cd = mb(mod, "ScConcreteDark")
    gray = mb(mod, "ScMetalGray")
    dark = mb(mod, "ScMetalDark")
    yel = mb(mod, "ScMetalYellow")
    orange = mb(mod, "ScMetalOrange")
    red = mb(mod, "ScMetalRed")
    white = mb(mod, "ScMetalWhite")
    galv = mb(mod, "ScMetalGalv")
    blue = mb(mod, "ScMetalBlue")
    glass = mb(mod, "ScGlassDark")
    warm = mb(mod, "ScEmissiveWarm")
    red_l = mb(mod, "ScEmissiveRed")
    rubber = mb(mod, "ScRubber")

    # ── mound embankment (frustum slope from ±BASE at grade to ±TOP at deck) ──
    quad(conc, (-BASE, -BASE, 0), (BASE, -BASE, 0), (TOP, -TOP, DZ), (-TOP, -TOP, DZ))          # -Y (ramp side)
    quad(conc, (BASE, BASE, 0), (-BASE, BASE, 0), (-TOP, TOP, DZ), (TOP, TOP, DZ))              # +Y (portal side)
    quad(conc, (BASE, -BASE, 0), (BASE, BASE, 0), (TOP, TOP, DZ), (TOP, -TOP, DZ))              # +X
    quad(conc, (-BASE, BASE, 0), (-BASE, -BASE, 0), (-TOP, -TOP, DZ), (-TOP, TOP, DZ))          # -X

    # ── deck top: 220 x 220 unique texture with ONLY a 10 x 10 m square flame hole at the rocket station ──
    gp = mb(mod, "ScPad")
    HOLE = 5.0                     # square flame hole half-size (10 x 10 m)

    def u_(x):
        return (x + TOP) / (2.0 * TOP)

    def v_(y):
        return (y + TOP) / (2.0 * TOP)

    quad_uv(gp, (-TOP, HOLE, DZ), (TOP, HOLE, DZ), (TOP, TOP, DZ), (-TOP, TOP, DZ),
            (0, v_(HOLE)), (1, v_(HOLE)), (1, 1), (0, 1))
    quad_uv(gp, (-TOP, -TOP, DZ), (TOP, -TOP, DZ), (TOP, -HOLE, DZ), (-TOP, -HOLE, DZ),
            (0, 0), (1, 0), (1, v_(-HOLE)), (0, v_(-HOLE)))
    quad_uv(gp, (-TOP, -HOLE, DZ), (-HOLE, -HOLE, DZ), (-HOLE, HOLE, DZ), (-TOP, HOLE, DZ),
            (0, v_(-HOLE)), (u_(-HOLE), v_(-HOLE)), (u_(-HOLE), v_(HOLE)), (0, v_(HOLE)))
    quad_uv(gp, (HOLE, -HOLE, DZ), (TOP, -HOLE, DZ), (TOP, HOLE, DZ), (HOLE, HOLE, DZ),
            (u_(HOLE), v_(-HOLE)), (1, v_(-HOLE)), (1, v_(HOLE)), (u_(HOLE), v_(HOLE)))

    # ── flame trench under the 10 x 10 m hole: 8 m deep dark pit + deflector cone, opening on the +Y wall
    #    into a full underground duct that runs to the back of the outside exhaust portal house ──
    PZ = 2.0                       # pit floor (8 m below the deck)
    DUCT_HALF = 4.0                # duct half width (8 m clear)
    DUCT_TOP = 6.2                 # duct ceiling height = opening top in the pit wall / portal back wall
    PORTAL_Y0 = 150.4              # back face of the exhaust portal house (PY0 + 0.4)
    PORTAL_FLOOR = 1.3             # portal floor height at its back wall (matches the duct floor end)
    # pit walls: +Y wall has a real 8.0 x 4.2 m opening into the duct; other three walls are solid
    quad(cd, (-HOLE, HOLE, PZ), (-DUCT_HALF, HOLE, PZ), (-DUCT_HALF, HOLE, DZ), (-HOLE, HOLE, DZ))          # +Y wall left strip
    quad(cd, (DUCT_HALF, HOLE, PZ), (HOLE, HOLE, PZ), (HOLE, HOLE, DZ), (DUCT_HALF, HOLE, DZ))              # +Y wall right strip
    quad(cd, (-DUCT_HALF, HOLE, DUCT_TOP), (DUCT_HALF, HOLE, DUCT_TOP),
         (DUCT_HALF, HOLE, DZ), (-DUCT_HALF, HOLE, DZ))                                                     # +Y wall above opening
    quad(cd, (HOLE, -HOLE, PZ), (-HOLE, -HOLE, PZ), (-HOLE, -HOLE, DZ), (HOLE, -HOLE, DZ))                  # -Y wall (faces +Y)
    quad(cd, (-HOLE, -HOLE, PZ), (-HOLE, HOLE, PZ), (-HOLE, HOLE, DZ), (-HOLE, -HOLE, DZ))                  # -X wall (faces +X)
    quad(cd, (HOLE, HOLE, PZ), (HOLE, -HOLE, PZ), (HOLE, -HOLE, DZ), (HOLE, HOLE, DZ))                      # +X wall (faces -X)
    quad(cd, (-HOLE, -HOLE, PZ), (HOLE, -HOLE, PZ), (HOLE, HOLE, PZ), (-HOLE, HOLE, PZ))                    # floor
    quad(rubber, (HOLE - 0.03, -HOLE + 0.15, PZ + 0.05), (-HOLE + 0.03, -HOLE + 0.15, PZ + 0.05),
         (-HOLE + 0.03, -HOLE + 0.15, PZ + 1.6), (HOLE - 0.03, -HOLE + 0.15, PZ + 1.6))                    # dark base band (-Y wall)
    # steel lintel over the trench mouth inside the pit
    bar(dark, (-DUCT_HALF - 0.4, HOLE - 0.12, DUCT_TOP + 0.25), (DUCT_HALF + 0.4, HOLE - 0.12, DUCT_TOP + 0.25), 0.5, 0.42)
    # connector duct: sloped floor (PZ -> PORTAL_FLOOR), side walls, ceiling, all the way to the portal back wall
    quad(cd, (-DUCT_HALF, HOLE, PZ), (DUCT_HALF, HOLE, PZ),
         (DUCT_HALF, PORTAL_Y0, PORTAL_FLOOR), (-DUCT_HALF, PORTAL_Y0, PORTAL_FLOOR))                       # duct floor (+Z)
    quad(cd, (-DUCT_HALF, HOLE, PZ), (-DUCT_HALF, PORTAL_Y0, PORTAL_FLOOR),
         (-DUCT_HALF, PORTAL_Y0, DUCT_TOP), (-DUCT_HALF, HOLE, DUCT_TOP))                                  # left wall (faces +X)
    quad(cd, (DUCT_HALF, PORTAL_Y0, PORTAL_FLOOR), (DUCT_HALF, HOLE, PZ),
         (DUCT_HALF, HOLE, DUCT_TOP), (DUCT_HALF, PORTAL_Y0, DUCT_TOP))                                    # right wall (faces -X)
    quad(cd, (-DUCT_HALF, PORTAL_Y0, DUCT_TOP), (DUCT_HALF, PORTAL_Y0, DUCT_TOP),
         (DUCT_HALF, HOLE, DUCT_TOP), (-DUCT_HALF, HOLE, DUCT_TOP))                                        # ceiling (faces -Z)
    # steel flame deflector cone under the hole: base r=3.7 on the pit floor, apex 2 m below the deck
    cone_top = DZ - 2.0
    cyl(gray, (0.0, 0.0, PZ), (0.0, 0.0, cone_top), 3.7, 32, 0.22)
    cyl(dark, (0.0, 0.0, PZ), (0.0, 0.0, PZ + 0.9), 3.78, 32, 3.42)                              # soot skirt at the base
    cyl(rubber, (0.0, 0.0, cone_top - 0.55), (0.0, 0.0, cone_top + 0.02), 0.55, 20, 0.24)        # scorched tip
    for k in range(8):
        a_ = math.pi * (k + 0.5) / 4.0
        cyl(dark, (3.62 * math.cos(a_), 3.62 * math.sin(a_), PZ + 0.15),
            (1.32 * math.cos(a_), 1.32 * math.sin(a_), PZ + 4.10), 0.12, 6)                       # stiffening ribs on the cone

    # ── sewer-style steel grate covering the 10 x 10 m hole (keeps the rocket from falling in) ──
    GF = HOLE + 0.38               # outer half-size of the flush seating frame
    for (x0, x1, y0, y1) in (
            (-GF, GF, HOLE, GF), (-GF, GF, -GF, -HOLE), (-GF, -HOLE, -HOLE, HOLE), (HOLE, GF, -HOLE, HOLE)):
        box(dark, x0, x1, y0, y1, DZ - 0.04, DZ + 0.08)                                          # steel frame (top DZ+0.08)
    n_bars = 15
    for i in range(n_bars):
        yb = -4.2 + i * 0.6
        box(dark, -HOLE, HOLE, yb - 0.075, yb + 0.075, DZ - 0.18, DZ + 0.06)                     # long bearing bars (along X)
    for xb in (-2.6, 0.0, 2.6):
        box(dark, xb - 0.085, xb + 0.085, -HOLE, HOLE, DZ - 0.14, DZ + 0.04)                     # cross bars (along Y)
    # worn yellow edge marks at the four corners of the frame
    for sx in (-1.0, 1.0):
        for sy in (-1.0, 1.0):
            box(yel, sx * GF - 0.55, sx * GF + 0.55, sy * GF - 0.09, sy * GF + 0.09, DZ + 0.08, DZ + 0.10)
            box(yel, sx * GF - 0.09, sx * GF + 0.09, sy * GF - 0.55, sy * GF + 0.55, DZ + 0.08, DZ + 0.10)

    # ── big exhaust portal house on the +Y side of the mound (enlarged 48 x 8 m mouth) ──
    MHW, MHH = 24.0, 8.4            # mouth half-width / height: 48 m wide, 8.0 m clear high
    PY0, PY1 = 150.0, 180.0         # portal house from the mound foot forward 30 m
    PXW = 34.0                      # outer half-width
    PZT = 11.2                      # outer top
    box(conc, -PXW, -MHW, PY0, PY1, -0.2, PZT)                     # left pier (x=-34..-24)
    box(conc, MHW, PXW, PY0, PY1, -0.2, PZT)                       # right pier
    box(conc, -PXW, PXW, PY0, PY1, MHH, PZT)                       # lintel / roof slab
    box(cl, -PXW - 0.4, PXW + 0.4, PY0 - 0.1, PY1 + 0.5, PZT - 0.4, PZT + 0.5)   # coping
    # interior of the portal house: floor sloping down toward the mouth, side walls, ceiling, dark back
    # (the box piers/lintel already give the two side walls and the ceiling; only floor + back wall needed)
    quad(cd, (-MHW, PY0 + 0.4, 1.3), (MHW, PY0 + 0.4, 1.3), (MHW, PY1, 0.35), (-MHW, PY1, 0.35))    # floor
    # back wall (+Y, facing into the portal) with a real 8 m x 4.9 m opening where the underground duct joins
    DUCT_TOP_P = 6.2
    quad(conc, (-DUCT_HALF, PY0 + 0.4, PORTAL_FLOOR), (-MHW, PY0 + 0.4, PORTAL_FLOOR),
         (-MHW, PY0 + 0.4, MHH), (-DUCT_HALF, PY0 + 0.4, MHH))                                     # left back panel
    quad(conc, (MHW, PY0 + 0.4, PORTAL_FLOOR), (DUCT_HALF, PY0 + 0.4, PORTAL_FLOOR),
         (DUCT_HALF, PY0 + 0.4, MHH), (MHW, PY0 + 0.4, MHH))                                       # right back panel
    quad(conc, (DUCT_HALF, PY0 + 0.4, DUCT_TOP_P), (-DUCT_HALF, PY0 + 0.4, DUCT_TOP_P),
         (-DUCT_HALF, PY0 + 0.4, MHH), (DUCT_HALF, PY0 + 0.4, MHH))                                # top back panel
    # soot-dark border bands on the back wall around the duct opening
    quad(rubber, (-DUCT_HALF - 0.25, PY0 + 0.45, PORTAL_FLOOR), (-MHW + 0.2, PY0 + 0.45, PORTAL_FLOOR),
         (-MHW + 0.2, PY0 + 0.45, MHH - 0.1), (-DUCT_HALF - 0.25, PY0 + 0.45, MHH - 0.1))
    quad(rubber, (MHW - 0.2, PY0 + 0.45, PORTAL_FLOOR), (DUCT_HALF + 0.25, PY0 + 0.45, PORTAL_FLOOR),
         (DUCT_HALF + 0.25, PY0 + 0.45, MHH - 0.1), (MHW - 0.2, PY0 + 0.45, MHH - 0.1))
    quad(rubber, (DUCT_HALF + 0.25, PY0 + 0.45, DUCT_TOP_P + 0.22), (-DUCT_HALF - 0.25, PY0 + 0.45, DUCT_TOP_P + 0.22),
         (-DUCT_HALF - 0.25, PY0 + 0.45, MHH - 0.1), (DUCT_HALF + 0.25, PY0 + 0.45, MHH - 0.1))
    # steel frame around the duct mouth on the portal back wall (top + sides)
    box(dark, -DUCT_HALF - 0.35, -DUCT_HALF - 0.05, PY0 + 0.34, PY0 + 0.56, PORTAL_FLOOR, DUCT_TOP_P + 0.3)
    box(dark, DUCT_HALF + 0.05, DUCT_HALF + 0.35, PY0 + 0.34, PY0 + 0.56, PORTAL_FLOOR, DUCT_TOP_P + 0.3)
    box(dark, -DUCT_HALF - 0.35, DUCT_HALF + 0.35, PY0 + 0.34, PY0 + 0.56, DUCT_TOP_P, DUCT_TOP_P + 0.3)
    # rib frames inside the mouth for depth reading
    for yy_ in (PY0 + 8.0, PY0 + 16.0, PY0 + 23.0):
        zz0 = 1.3 - (yy_ - PY0 - 0.4) * (0.95 / (PY1 - PY0 - 0.4))
        for sgn in (-1.0, 1.0):
            box(cd, sgn * (MHW - 0.5) - 0.35, sgn * (MHW - 0.5) + 0.35, yy_ - 0.35, yy_ + 0.35, zz0 + 0.1, MHH - 0.02)
        box(cd, -MHW + 0.02, MHW - 0.02, yy_ - 0.35, yy_ + 0.35, MHH - 0.7, MHH - 0.02)
    # hazard chevrons / piers / lintel on the front face (y = PY1)
    for sgn in (-1.0, 1.0):
        for k in range(7):
            z0_ = 0.35 + k * 1.5
            box(yel, sgn * (MHW + 0.15) - 2.2, sgn * (MHW + 0.15) + 2.2, PY1 - 0.02, PY1 + 0.14, z0_, z0_ + 0.75)
            box(dark, sgn * (MHW + 0.15) - 2.2, sgn * (MHW + 0.15) + 2.2, PY1 - 0.02, PY1 + 0.14, z0_ + 0.75, z0_ + 1.5)
    for k in range(10):
        x0_ = -30.0 + k * 6.0
        box(yel if k % 2 == 0 else dark, x0_, x0_ + 6.0, PY1 - 0.02, PY1 + 0.14, MHH + 0.25, MHH + 1.75)
    # wing walls flaring forward from the piers
    for sgn in (-1.0, 1.0):
        bar(conc, (sgn * 32.0, PY1, 2.4), (sgn * 42.0, PY1 + 32.0, 1.2), 2.0, 4.0, ref=(0, 0, 1))
        box(cl, sgn * 42.0 - 1.0, sgn * 42.0 + 1.0, PY1 + 31.0, PY1 + 33.0, -0.1, 3.4)
    # scorched concrete apron in front of the mouth
    quad(cd, (-34.0, PY1 + 0.2, 0.09), (34.0, PY1 + 0.2, 0.09), (46.0, PY1 + 56.0, 0.09), (-46.0, PY1 + 56.0, 0.09))
    quad(cd, (-13.0, PY1 + 0.3, 0.10), (13.0, PY1 + 0.3, 0.10), (19.0, PY1 + 40.0, 0.10), (-19.0, PY1 + 40.0, 0.10))
    for sgn in (-1.0, 1.0):
        box(cl, sgn * 44.0 - 0.8, sgn * 44.0 + 0.8, PY1 + 20.0, PY1 + 54.0, -0.1, 0.75)
    # big painted label on the lintel front
    add_text(cl, "FLAME TRENCH", 1.55, (0.0, PY1 + 0.14, MHH + 1.45), font=FONT_COND,
             normal=(0.0, 1.0, 0.0), extrude=0.12, spacing=1.12)

    # ── long gentle crawler ramp on the -Y side (270 m run, 10 m rise = 2.1 deg) ──
    quad(cl, (-RW, RAMP_B, 0.14), (RW, RAMP_B, 0.14), (RW, RAMP_T, DZ + 0.02), (-RW, RAMP_T, DZ + 0.02))
    for sgn in (-1.0, 1.0):
        if sgn > 0:
            cl.add_face([(RW, RAMP_B, 0.0), (RW, RAMP_T, 0.0), (RW, RAMP_T, DZ + 0.1), (RW, RAMP_B, 0.2)])
        else:
            cl.add_face([(-RW, RAMP_T, 0.0), (-RW, RAMP_B, 0.0), (-RW, RAMP_B, 0.2), (-RW, RAMP_T, DZ + 0.1)])
        bar(yel, (sgn * (RW - 0.25), RAMP_B, 0.55), (sgn * (RW - 0.25), RAMP_T, DZ + 0.55), 0.32, 0.55, ref=(1, 0, 0))
        for z00 in (1.5, 2.4):
            bar(yel, (sgn * RW, RAMP_B + 2.0, z00), (sgn * RW, RAMP_T - 2.0, DZ + z00 - 0.6), 0.12, 0.12, ref=(0, 0, 1))
        for k in range(10):
            t = k / 9.0
            yy = RAMP_B + (RAMP_T - RAMP_B) * t
            zz = 0.14 + (DZ - 0.12) * t
            box(yel, sgn * RW - 0.07, sgn * RW + 0.07, yy - 0.07, yy + 0.07, zz, zz + 2.5)
    for k in range(8):
        y0 = RAMP_B + 25.0 + k * 30.0
        z0 = 0.14 + (DZ - 0.12) * (y0 - RAMP_B) / (RAMP_T - RAMP_B) + 0.04
        z1 = 0.14 + (DZ - 0.12) * (y0 + 12.0 - RAMP_B) / (RAMP_T - RAMP_B) + 0.04
        quad(yel, (-0.28, y0, z0), (0.28, y0, z0), (0.28, y0 + 12.0, z1), (-0.28, y0 + 12.0, z1))

    # ── deck edge curbs (ramp mouth open on -Y) ──
    box(cl, -TOP, TOP, TOP - 0.45, TOP, DZ, DZ + 0.55)                         # +Y edge (before portal gap? keep)
    for sgn in (-1.0, 1.0):
        ex0, ex1 = (TOP - 0.45, TOP) if sgn > 0 else (-TOP, -TOP + 0.45)
        box(cl, ex0, ex1, -TOP + 0.45, TOP - 0.45, DZ, DZ + 0.55)
    for (x0, x1) in ((-TOP, -RW - 0.5), (RW + 0.5, TOP)):
        box(cl, x0, x1, -TOP, -TOP + 0.45, DZ, DZ + 0.55)

    # ── 92 m lattice service tower on the -X side of the deck (no crane, no swing arms) ──
    ZB = DZ
    TH = 92.0
    TX, TY = -84.0, 0.0
    THW = 5.6
    box(conc, TX - 6.6, TX + 6.6, TY - 6.6, TY + 6.6, DZ - 0.1, DZ + 0.9)
    for sx in (-1.0, 1.0):
        for sy in (-1.0, 1.0):
            box(white, TX + sx * THW - 0.42, TX + sx * THW + 0.42, TY + sy * THW - 0.42, TY + sy * THW + 0.42,
                DZ + 0.9, ZB + TH)
    box(gray, TX - 2.6, TX + 2.6, TY - 2.6, TY + 2.6, DZ + 0.9, ZB + 90.0)                    # lift / cable core
    for k in range(1, 12):
        z = DZ + 0.9 + (TH - 0.9) * k / 11.0
        for sgn in (-1.0, 1.0):
            bar(gray, (TX - THW, TY + sgn * THW, z), (TX + THW, TY + sgn * THW, z), 0.34, 0.34)
            bar(gray, (TX + sgn * THW, TY - THW, z), (TX + sgn * THW, TY + THW, z), 0.34, 0.34)
    for i in range(11):
        z0, z1 = DZ + 0.9 + (TH - 0.9) * i / 11.0, DZ + 0.9 + (TH - 0.9) * (i + 1) / 11.0
        flip = i % 2 == 1
        for sy in (-1.0, 1.0):
            xa, xb = (TX - THW, TX + THW) if not flip else (TX + THW, TX - THW)
            bar(orange, (xa, TY + sy * THW, z0 + 0.2), (xb, TY + sy * THW, z1 - 0.2), 0.24, 0.24, ref=(0, 1, 0))
        for sx in (-1.0, 1.0):
            ya, yb = (TY - THW, TY + THW) if not flip else (TY + THW, TY - THW)
            bar(orange, (TX + sx * THW, ya, z0 + 0.2), (TX + sx * THW, yb, z1 - 0.2), 0.24, 0.24, ref=(1, 0, 0))
    for z in (16.0, 32.0, 48.0, 64.0, 86.0):
        zz = DZ + z
        box(gray, TX - 6.9, TX + 6.9, TY - 6.9, TY + 6.9, zz, zz + 0.3)
        for sgn in (-1.0, 1.0):
            box(yel, TX - 6.9, TX + 6.9, TY + sgn * 6.85 - 0.06, TY + sgn * 6.85 + 0.06, zz + 1.25, zz + 1.37)
            box(yel, TX + sgn * 6.85 - 0.06, TX + sgn * 6.85 + 0.06, TY - 6.85, TY + 6.85, zz + 1.25, zz + 1.37)
    # top machine house + glazed band facing +X (toward the pad) + plain roof + lightning rod
    box(white, TX - 4.2, TX + 4.2, TY - 4.0, TY + 4.0, ZB + TH, ZB + TH + 5.2)
    box(gray, TX - 4.75, TX + 4.75, TY - 4.5, TY + 4.5, ZB + TH + 5.2, ZB + TH + 5.75)
    quad(glass, (TX + 4.28, TY - 3.4, ZB + TH + 1.4), (TX + 4.28, TY + 3.4, ZB + TH + 1.4),
         (TX + 4.28, TY + 3.4, ZB + TH + 4.4), (TX + 4.28, TY - 3.4, ZB + TH + 4.4))
    quad(glass, (TX - 3.8, TY + 4.07, ZB + TH + 1.4), (TX + 3.8, TY + 4.07, ZB + TH + 1.4),
         (TX + 3.8, TY + 4.07, ZB + TH + 4.4), (TX - 3.8, TY + 4.07, ZB + TH + 4.4))
    box(dark, TX - 1.6, TX + 1.6, TY - 1.4, TY + 1.4, ZB + TH + 5.75, ZB + TH + 6.7)          # roof unit
    cyl(galv, (TX - 3.4, TY + 3.0, ZB + TH + 5.75), (TX - 3.4, TY + 3.0, ZB + TH + 18.0), 0.30, 8, 0.05)
    box(red_l, TX - 3.7, TX - 3.1, TY + 2.7, TY + 3.3, ZB + TH + 6.4, ZB + TH + 7.1)
    # cable trays / pipes running down the pad-facing sheathing (no arms)
    for py_ in (-3.2, 3.2):
        cyl(galv, (TX + 6.2, TY + py_, DZ + 2.0), (TX + 6.2, TY + py_, DZ + 86.0), 0.30, 8)
    for zz in (10.0, 34.0, 58.0, 80.0):
        box(gray, TX + 5.8, TX + 6.6, TY - 3.5, TY + 3.5, DZ + zz, DZ + zz + 0.35)

    # ── twin 92 m propellant towers with spheres on top, on the +X side of the deck ──
    for (fx, fy) in ((84.0, -38.0), (84.0, 38.0)):
        box(conc, fx - 6.6, fx + 6.6, fy - 6.6, fy + 6.6, DZ - 0.05, DZ + 0.9)
        for sx in (-1.0, 1.0):
            for sy in (-1.0, 1.0):
                box(white, fx + sx * 4.6 - 0.5, fx + sx * 4.6 + 0.5, fy + sy * 4.6 - 0.5, fy + sy * 4.6 + 0.5,
                    DZ + 0.9, DZ + 92.0)
        nlev = 9
        for lv in range(1, nlev + 1):
            z = DZ + 0.9 + (92.0 - 0.9) * lv / nlev
            for sgn in (-1.0, 1.0):
                bar(gray, (fx - 4.6, fy + sgn * 4.6, z), (fx + 4.6, fy + sgn * 4.6, z), 0.36, 0.36)
                bar(gray, (fx + sgn * 4.6, fy - 4.6, z), (fx + sgn * 4.6, fy + 4.6, z), 0.36, 0.36)
        for lv in range(nlev):
            z0 = DZ + 0.9 + (92.0 - 0.9) * lv / nlev
            z1 = DZ + 0.9 + (92.0 - 0.9) * (lv + 1) / nlev
            flip = lv % 2 == 1
            for sgn in (-1.0, 1.0):
                xa, xb = (fx - 4.6, fx + 4.6) if not flip else (fx + 4.6, fx - 4.6)
                bar(orange, (xa, fy + sgn * 4.6, z0 + 0.3), (xb, fy + sgn * 4.6, z1 - 0.3), 0.28, 0.28, ref=(0, 1, 0))
                ya, yb = (fy - 4.6, fy + 4.6) if not flip else (fy + 4.6, fy - 4.6)
                bar(orange, (fx + sgn * 4.6, ya, z0 + 0.3), (fx + sgn * 4.6, yb, z1 - 0.3), 0.28, 0.28, ref=(1, 0, 0))
        for pz in (DZ + 30.0, DZ + 60.0, DZ + 84.0):
            box(gray, fx - 5.8, fx + 5.8, fy - 5.8, fy + 5.8, pz, pz + 0.28)
        cyl(galv, (fx, fy, DZ + 0.9), (fx, fy, DZ + 92.0), 0.6, 12)
        cyl(white, (fx + 1.3, fy, DZ + 0.9), (fx + 1.3, fy, DZ + 88.0), 0.45, 10)
        cyl(red, (fx, fy + 1.3, DZ + 0.9), (fx, fy + 1.3, DZ + 84.0), 0.4, 10)
        sz = DZ + 92.0 - 5.0
        sphere(white, fx, fy, sz, 5.0, 20, 10)
        annulus(blue, fx, fy, 5.01, 5.07, sz - 0.32, sz + 0.32, seg=20, inner=False, outer=True, top=True, bottom=True)
        box(red_l, fx + 4.0, fx + 4.7, fy - 0.3, fy + 0.3, DZ + 92.2, DZ + 92.9)
    # propellant lines from the towers to the launch table rim
    tube(galv, [(72.0, -32.0, DZ + 1.3), (56.0, -26.0, DZ + 1.2), (32.0, -15.0, DZ + 1.05),
                (16.0, -8.0, DZ + 0.72), (7.9, -3.8, DZ + 0.62)], 0.44, 10)
    tube(galv, [(72.0, 32.0, DZ + 1.3), (56.0, 26.0, DZ + 1.2), (32.0, 15.0, DZ + 1.05),
                (16.0, 8.0, DZ + 0.72), (7.9, 3.8, DZ + 0.62)], 0.38, 10)
    for sy in (-1.0, 1.0):
        box(gray, 6.9, 8.5, sy * 3.8 - 0.8, sy * 3.8 + 0.8, DZ, DZ + 0.95)                       # ground valve box
        box(yel, 6.82, 8.58, sy * 3.8 - 0.88, sy * 3.8 + 0.88, DZ + 0.95, DZ + 1.07)
    for (bx, by) in ((56.0, -26.0), (56.0, 26.0), (32.0, -15.0), (32.0, 15.0)):
        box(gray, bx - 0.5, bx + 0.5, by - 0.5, by + 0.5, DZ, DZ + 1.8)
    # ground-level tanks + pump shed on the deck near the tower
    box(white, -70.0, -60.0, -72.0, -64.0, DZ, DZ + 4.6)
    box(gray, -70.4, -59.6, -72.4, -63.6, DZ + 4.6, DZ + 5.0)
    box(dark, -59.99, -59.82, -69.6, -66.8, DZ + 0.05, DZ + 3.2)
    for (tx, ty) in ((-66.0, -52.0), (-74.0, -52.0)):
        box(gray, tx - 3.0, tx + 3.0, ty - 3.0, ty + 3.0, DZ - 0.1, DZ + 0.7)
        cyl(white, (tx, ty, DZ + 0.7), (tx, ty, DZ + 12.5), 2.4, 18)
        cyl(white, (tx, ty, DZ + 12.5), (tx, ty, DZ + 14.7), 2.4, 18, 0.25)
        annulus(blue, tx, ty, 2.41, 2.5, DZ + 8.8, DZ + 9.8, seg=18, inner=False, outer=True, top=True, bottom=True)

    # ── water tower (storage, corner +X/+Y) ──
    wx, wy = 82.0, 84.0
    for k in range(6):
        a = math.radians(60.0 * k)
        cyl(gray, (wx + 5.2 * math.cos(a), wy + 5.2 * math.sin(a), DZ),
            (wx + 5.2 * math.cos(a), wy + 5.2 * math.sin(a), DZ + 24.0), 0.5, 10)
    cyl(galv, (wx, wy, DZ), (wx, wy, DZ + 21.0), 0.85, 12)
    cyl(white, (wx, wy, DZ + 21.0), (wx, wy, DZ + 24.0), 1.0, 18, 7.2)
    cyl(white, (wx, wy, DZ + 24.0), (wx, wy, DZ + 34.5), 7.2, 20)
    cyl(blue, (wx, wy, DZ + 34.5), (wx, wy, DZ + 37.0), 7.2, 20, 0.3)
    cyl(red_l, (wx, wy, DZ + 37.0), (wx, wy, DZ + 38.2), 0.28, 8)

    # ── GROUND-LEVEL water deluge: flush ring pipe + 12 low deck nozzles + 4 low ground monitors ──
    # (no raised masts / poles)
    RING_R = 15.0
    ring_pts = [(RING_R * math.cos(2.0 * math.pi * k / 32.0), RING_R * math.sin(2.0 * math.pi * k / 32.0), DZ + 0.12)
                for k in range(33)]
    tube(red, ring_pts, 0.16, 8, caps=False)
    for k in range(12):
        a = 2.0 * math.pi * (k + 0.5) / 12.0
        nx_, ny_ = RING_R * math.cos(a), RING_R * math.sin(a)
        cyl(red, (nx_, ny_, DZ + 0.08), (nx_, ny_, DZ + 0.55), 0.30, 8, 0.14)         # low spray nozzle
    for (mx_, my_) in ((-30.0, -30.0), (30.0, -30.0), (-30.0, 30.0), (30.0, 30.0)):
        # concrete pad + stubby ground-mounted monitor aimed up/inward (total height ~1.9 m, no mast)
        box(conc, mx_ - 1.4, mx_ + 1.4, my_ - 1.4, my_ + 1.4, DZ, DZ + 0.22)
        box(yel, mx_ - 0.55, mx_ + 0.55, my_ - 0.55, my_ + 0.55, DZ + 0.22, DZ + 0.55)
        dx_, dy_ = -mx_, -my_
        dl_ = math.hypot(dx_, dy_)
        dx_, dy_ = dx_ / dl_, dy_ / dl_
        tube(red, [(mx_, my_, DZ + 0.55), (mx_, my_, DZ + 1.05),
                   (mx_ + dx_ * 0.55, my_ + dy_ * 0.55, DZ + 1.45)], 0.24, 10)
        cyl(red, (mx_ + dx_ * 0.55, my_ + dy_ * 0.55, DZ + 1.45),
            (mx_ + dx_ * 1.15, my_ + dy_ * 1.15, DZ + 1.95), 0.26, 10, 0.50)
    # flush supply pipes from the water tower to the ring
    tube(red, [(wx, wy, DZ + 0.4), (62.0, 64.0, DZ + 0.25), (46.0, 46.0, DZ + 0.22),
               (30.0, 30.0, DZ + 0.22)], 0.30, 8)

    # ── flare stack (model + material only, no flame effect) at the -X/+Y deck corner ──
    fx, fy, FB = -84.0, 88.0, DZ
    box(conc, fx - 4.6, fx + 4.6, fy - 4.6, fy + 4.6, FB - 0.1, FB + 0.6)
    for sx in (-1.0, 1.0):
        for sy in (-1.0, 1.0):
            box(gray, fx + sx * 2.4 - 0.18, fx + sx * 2.4 + 0.18, fy + sy * 2.4 - 0.18, fy + sy * 2.4 + 0.18,
                FB + 0.6, FB + 38.0)
    fz_levels = [6.0, 10.7, 15.4, 20.1, 24.8, 29.5, 34.2, 37.9]
    for z in fz_levels:
        bar(gray, (fx - 2.4, fy - 2.4, FB + z), (fx + 2.4, fy - 2.4, FB + z), 0.22, 0.22)
        bar(gray, (fx - 2.4, fy + 2.4, FB + z), (fx + 2.4, fy + 2.4, FB + z), 0.22, 0.22)
        bar(gray, (fx - 2.4, fy - 2.4, FB + z), (fx - 2.4, fy + 2.4, FB + z), 0.22, 0.22)
        bar(gray, (fx + 2.4, fy - 2.4, FB + z), (fx + 2.4, fy + 2.4, FB + z), 0.22, 0.22)
    for i in range(len(fz_levels) - 1):
        z0, z1 = FB + fz_levels[i], FB + fz_levels[i + 1]
        flip = i % 2 == 1
        for dy in (-2.4, 2.4):
            xa, xb = (fx - 2.4, fx + 2.4) if not flip else (fx + 2.4, fx - 2.4)
            bar(gray, (xa, fy + dy, z0), (xb, fy + dy, z1), 0.15, 0.15, ref=(0, 1, 0))
        for dx in (-2.4, 2.4):
            ya, yb = (fy - 2.4, fy + 2.4) if not flip else (fy + 2.4, fy - 2.4)
            bar(gray, (fx + dx, ya, z0), (fx + dx, yb, z1), 0.15, 0.15, ref=(1, 0, 0))
    cyl(galv, (fx, fy, FB + 0.6), (fx, fy, FB + 46.0), 0.62, 14)
    cyl(yel, (fx, fy, FB + 18.0), (fx, fy, FB + 20.2), 0.70, 14)
    cyl(dark, (fx, fy, FB + 46.0), (fx, fy, FB + 51.0), 0.78, 14)
    cyl(dark, (fx, fy, FB + 51.0), (fx, fy, FB + 54.0), 0.78, 14, 1.15)
    for k in range(3):
        a = math.radians(90.0 + 120.0 * k)
        px_, py_ = fx + 1.0 * math.cos(a), fy + 1.0 * math.sin(a)
        cyl(orange, (px_, py_, FB + 51.6), (px_, py_, FB + 53.3), 0.16, 8)
        box(warm, px_ - 0.13, px_ + 0.13, py_ - 0.13, py_ + 0.13, FB + 53.3, FB + 53.56)
    for k in range(3):
        a = math.radians(30.0 + 120.0 * k)
        ax, ay = fx + 12.0 * math.cos(a), fy + 12.0 * math.sin(a)
        cyl(dark, (fx, fy, FB + 36.0), (ax, ay, FB + 0.9), 0.045, 5)
        box(conc, ax - 0.6, ax + 0.6, ay - 0.6, ay + 0.6, FB - 0.1, FB + 0.8)

    # ── flag pole beside the ramp, 46 m pole with a 21 m banner ──
    FLX, FLY = -80.0, -300.0
    box(conc, FLX - 3.7, FLX + 3.7, FLY - 3.7, FLY + 3.7, -0.3, 1.4)
    add_flag(mb(mod, "ScFlag"), white, (FLX, FLY, 1.2), 46.0, 21.0,
             fly=(1.0, 0.0, 0.0), top_gap=1.3, wave=1.2, nx=14, ny=6, pole_r=0.38)

    # ── four tall lightning masts far outside the mound ──
    for (lx, ly) in ((-198.0, -90.0), (198.0, -90.0), (-198.0, 150.0), (198.0, 150.0)):
        box(conc, lx - 2.2, lx + 2.2, ly - 2.2, ly + 2.2, -0.3, 1.5)
        cyl(galv, (lx, ly, 1.5), (lx, ly, 136.0), 1.35, 12, 0.32)
        cyl(gray, (lx, ly, 46.0), (lx, ly, 46.8), 1.43, 12, 1.30)
        cyl(gray, (lx, ly, 84.0), (lx, ly, 84.6), 1.15, 12, 1.00)
        cyl(gray, (lx, ly, 118.0), (lx, ly, 118.5), 0.80, 12, 0.68)
        cyl(galv, (lx, ly, 136.0), (lx, ly, 150.0), 0.07, 6, 0.02)
        box(red_l, lx - 0.28, lx + 0.28, ly - 1.25, ly - 0.75, 130.0, 130.7)

    # ── floodlight masts on the deck corners ──
    for (lx, ly) in ((-98.0, -98.0), (98.0, -98.0), (-98.0, 98.0), (98.0, 98.0)):
        dx = -lx / math.hypot(lx, ly)
        dy = -ly / math.hypot(lx, ly)
        cyl(galv, (lx, ly, DZ), (lx, ly, DZ + 24.0), 0.30, 10, 0.18)
        box(dark, lx - 1.6, lx + 1.6, ly - 1.6, ly + 1.6, DZ + 23.4, DZ + 24.8)
        for k in (-1.0, 0.0, 1.0):
            ox_ = dx * 1.55 - dy * k * 0.82
            oy_ = dy * 1.55 + dx * k * 0.82
            sx_, sy_ = lx + ox_, ly + oy_
            box(warm, sx_ - 0.34, sx_ + 0.34, sy_ - 0.34, sy_ + 0.34, DZ + 23.55, DZ + 24.65)


def build_hab():
    mod = "hab"
    X0, X1, HY, WALL_H, RIDGE_H = -104.0, 84.0, 38.0, 24.0, 36.0
    wall = mb(mod, "ScWall")
    wb = mb(mod, "ScWallBlue")
    gray = mb(mod, "ScMetalGray")
    dark = mb(mod, "ScMetalDark")
    yel = mb(mod, "ScMetalYellow")
    white = mb(mod, "ScMetalWhite")
    blue = mb(mod, "ScMetalBlue")
    glass = mb(mod, "ScGlassDark")
    warm = mb(mod, "ScEmissiveWarm")
    red_l = mb(mod, "ScEmissiveRed")
    conc = mb(mod, "ScConcrete")

    DHW, DH = 72.0, 22.0      # hangar door opening half-width / height

    def wall_bay(g, x0, x1, y, z0, z1, south):
        if south:
            quad(g, (x0, y, z0), (x1, y, z0), (x1, y, z1), (x0, y, z1))
        else:
            quad(g, (x1, y, z0), (x0, y, z0), (x0, y, z1), (x1, y, z1))

    # ── main hall walls: blue wainscot (0..4.5) + white cladding (4.5..24) ──
    for (x0, x1) in ((X0, -DHW), (DHW, X1)):
        wall_bay(wb, x0, x1, -HY, 0.0, 4.5, True)
        wall_bay(wall, x0, x1, -HY, 4.5, WALL_H, True)
    wall_bay(wall, -DHW, DHW, -HY, DH, WALL_H, True)                     # lintel above the doors
    wall_bay(wb, X0, X1, HY, 0.0, 4.5, False)
    wall_bay(wall, X0, X1, HY, 4.5, WALL_H, False)
    for (x, n) in ((X0, -1.0), (X1, 1.0)):
        if n < 0:
            quad(wb, (x, HY, 0.0), (x, -HY, 0.0), (x, -HY, 4.5), (x, HY, 4.5))
            quad(wall, (x, HY, 4.5), (x, -HY, 4.5), (x, -HY, WALL_H), (x, HY, WALL_H))
        else:
            quad(wb, (x, -HY, 0.0), (x, HY, 0.0), (x, HY, 4.5), (x, -HY, 4.5))
            quad(wall, (x, -HY, 4.5), (x, HY, 4.5), (x, HY, WALL_H), (x, -HY, WALL_H))
    # trim line between wainscot and cladding
    box(white, X0, X1, -HY - 0.12, -HY, 4.45, 4.75)
    box(white, X0, X1, HY, HY + 0.12, 4.45, 4.75)
    box(white, X0 - 0.12, X0, -HY, HY, 4.45, 4.75)
    box(white, X1, X1 + 0.12, -HY, HY, 4.45, 4.75)

    # ── shallow arched roof (barrel profile) + gable ends ──
    def roof_z(y):
        return WALL_H + (RIDGE_H - WALL_H) * math.cos(0.5 * math.pi * y / HY)

    NY = 14
    ys = [-HY + 2.0 * HY * k / NY for k in range(NY + 1)]
    xs = [X0 + (X1 - X0) * k / 4.0 for k in range(5)]
    for j in range(NY):
        ya, yb = ys[j], ys[j + 1]
        za, zb = roof_z(ya), roof_z(yb)
        for i in range(4):
            xa, xb = xs[i], xs[i + 1]
            quad(wall, (xa, ya, za), (xb, ya, za), (xb, yb, zb), (xa, yb, zb))
    # gable infill above z=WALL_H at both ends
    for (x, n) in ((X0, -1.0), (X1, 1.0)):
        for j in range(NY):
            ya, yb = ys[j], ys[j + 1]
            za, zb = roof_z(ya), roof_z(yb)
            if n < 0:
                quad(wall, (x, ya, WALL_H), (x, ya, za), (x, yb, zb), (x, yb, WALL_H))
            else:
                quad(wall, (x, yb, WALL_H), (x, yb, zb), (x, ya, za), (x, ya, WALL_H))
    # ridge vents
    for rx in (-64.0, -24.0, 20.0):
        box(gray, rx - 8.0, rx + 8.0, -1.6, 1.6, RIDGE_H - 0.3, RIDGE_H + 0.9)
        box(dark, rx - 8.4, rx + 8.4, -2.0, 2.0, RIDGE_H + 0.9, RIDGE_H + 1.25)
    for (bx_, by_) in ((-96.0, 0.0), (76.0, 0.0)):
        cyl(dark, (bx_, by_, RIDGE_H + 0.2), (bx_, by_, RIDGE_H + 1.8), 0.14, 6)
        box(red_l, bx_ - 0.4, bx_ + 0.4, by_ - 0.4, by_ + 0.4, RIDGE_H + 1.7, RIDGE_H + 2.5)
    # lightning masts at the gable corners
    for (mx, my) in ((X0 + 3.0, -HY + 3.0), (X1 - 3.0, HY - 3.0)):
        cyl(gray, (mx, my, roof_z(my) - 1.0), (mx, my, RIDGE_H + 9.0), 0.16, 6, 0.05)

    # ── south sliding hangar doors: 4 leaves 36 m wide x 22 m high ──
    for i in range(4):
        cx = -54.0 + i * 36.0
        box(gray, cx - 17.8, cx + 17.8, -HY - 0.85, -HY - 0.1, 0.25, DH)
        for z in (5.6, 11.2, 16.8):
            box(dark, cx - 17.6, cx + 17.6, -HY - 1.05, -HY - 0.82, z - 0.22, z + 0.22)
        box(yel, cx - 17.8, cx + 17.8, -HY - 0.98, -HY - 0.82, 0.35, 1.15)
        box(dark, cx - 0.14, cx + 0.14, -HY - 0.98, -HY - 0.80, 0.25, DH)
        # door drive unit on the track beam
        box(yel, cx - 0.9, cx + 0.9, -HY - 1.55, -HY - 0.55, DH + 0.1, DH + 1.35)
    box(dark, -DHW - 3.0, DHW + 3.0, -HY - 1.35, -HY - 0.35, DH + 0.2, DH + 1.7)      # track beam
    box(dark, -DHW - 3.0, DHW + 3.0, -HY - 1.2, -HY - 0.55, DH + 1.7, DH + 1.95)
    for bx_ in (-73.5, -37.5, -1.5, 34.5, 74.5):
        box(yel, bx_ - 0.3, bx_ + 0.3, -HY - 1.4, -HY - 0.25, 0.0, DH + 0.05)         # guide mullions
    # hazard bollards in front of the leaf gaps
    for bx_ in (-36.0, 0.0, 36.0):
        box(yel, bx_ - 0.28, bx_ + 0.28, -HY - 1.6, -HY - 1.04, 0.0, 1.5)

    # windows: ribbon glazing on the south flanks, north band, west gable
    for (x0, x1) in ((X0 + 4.0, -DHW - 4.0), (DHW + 4.0, X1 - 4.0)):
        quad(glass, (x0, -HY - 0.05, 8.5), (x1, -HY - 0.05, 8.5), (x1, -HY - 0.05, 12.5), (x0, -HY - 0.05, 12.5))
        box(white, x0, x1, -HY - 0.12, -HY, 8.2, 8.52)
        box(white, x0, x1, -HY - 0.12, -HY, 12.48, 12.8)
    quad(glass, (X0 + 6.0, HY + 0.05, 12.0), (X1 - 6.0, HY + 0.05, 12.0), (X1 - 6.0, HY + 0.05, 16.0),
         (X0 + 6.0, HY + 0.05, 16.0))
    box(white, X0 + 6.0, X1 - 6.0, HY, HY + 0.12, 11.7, 12.02)
    box(white, X0 + 6.0, X1 - 6.0, HY, HY + 0.12, 15.98, 16.3)
    for k in range(24):
        mx = X0 + 6.0 + k * (X1 - X0 - 12.0) / 23.0
        box(white, mx - 0.12, mx + 0.12, HY, HY + 0.16, 12.0, 16.0)
    # three roll-up service doors on the north face
    for dx in (-66.0, -18.0, 30.0):
        box(gray, dx - 6.0, dx + 6.0, HY + 0.02, HY + 0.16, 0.0, 8.5)
        for z in (2.8, 5.6):
            box(dark, dx - 5.8, dx + 5.8, HY + 0.16, HY + 0.24, z - 0.12, z + 0.12)
    add_text(blue, "TSP HORIZONTAL ASSEMBLY", 3.4, (-10.0, HY + 0.12, 19.6), font=FONT_COND,
             normal=(0.0, 1.0, 0.0), extrude=0.3, spacing=1.18)
    add_text(blue, "TSP", 4.6, (X0 - 0.12, 0.0, 17.2), font=FONT_ACHIEVE, normal=(-1.0, 0.0, 0.0),
             extrude=0.35, spacing=1.05)

    # floodlights over the door beam
    for lx in (-60.0, -30.0, 0.0, 30.0, 60.0):
        box(dark, lx - 1.0, lx + 1.0, -HY - 2.4, -HY - 1.9, DH + 2.0, DH + 2.3)
        box(warm, lx - 0.85, lx + 0.85, -HY - 2.35, -HY - 2.0, DH + 1.9, DH + 2.02)

    # ── east annex: workshops + ATC cab on the roof ──
    AX0, AX1, AY, AH = X1, X1 + 32.0, 28.0, 13.0
    quad(wall, (AX0, -AY, 0), (AX1, -AY, 0), (AX1, -AY, AH), (AX0, -AY, AH))
    quad(wall, (AX1, -AY, 0), (AX1, AY, 0), (AX1, AY, AH), (AX1, -AY, AH))
    quad(wall, (AX1, AY, 0), (AX0, AY, 0), (AX0, AY, AH), (AX1, AY, AH))
    quad(gray, (AX0, -AY, AH), (AX1, -AY, AH), (AX1, AY, AH), (AX0, AY, AH))
    box(gray, AX0, AX1 + 0.3, -AY - 0.3, AY + 0.3, AH - 0.5, AH + 0.4)
    box(conc, AX0, AX1 + 0.3, -AY - 0.3, AY + 0.3, -0.4, 1.1)
    quad(wb, (AX0, -AY - 0.04, 0.0), (AX1, -AY - 0.04, 0.0), (AX1, -AY - 0.04, 3.0), (AX0, -AY - 0.04, 3.0))
    quad(glass, (AX0 + 5.0, -AY - 0.06, 5.8), (AX1 - 5.0, -AY - 0.06, 5.8), (AX1 - 5.0, -AY - 0.06, 8.8),
         (AX0 + 5.0, -AY - 0.06, 8.8))
    box(dark, AX0 + 9.0, AX0 + 12.2, -AY - 0.12, -AY, 0.0, 3.6)
    box(gray, AX0 + 4.0, AX0 + 12.0, 2.0, 10.0, AH + 0.4, AH + 3.2)
    box(gray, AX0 + 18.0, AX0 + 26.0, -10.0, 4.0, AH + 0.4, AH + 3.4)
    # ATC cab
    cx, cy = AX0 + 20.0, 10.0
    box(white, cx - 5.0, cx + 5.0, cy - 6.0, cy + 6.0, AH + 0.4, AH + 4.6)
    for (n, dx, dy) in (("-y", 0.0, -6.06), ("+x", 5.06, 0.0)):
        pass
    quad(glass, (cx - 4.6, cy - 6.06, AH + 1.5), (cx + 4.6, cy - 6.06, AH + 1.5),
         (cx + 4.6, cy - 6.06, AH + 3.9), (cx - 4.6, cy - 6.06, AH + 3.9))
    quad(glass, (cx + 5.06, cy - 5.4, AH + 1.5), (cx + 5.06, cy + 5.4, AH + 1.5),
         (cx + 5.06, cy + 5.4, AH + 3.9), (cx + 5.06, cy - 5.4, AH + 3.9))
    box(gray, cx - 5.6, cx + 5.6, cy - 6.6, cy + 6.6, AH + 4.6, AH + 5.1)
    cyl(gray, (cx, cy, AH + 5.1), (cx, cy, AH + 11.0), 0.14, 6, 0.05)
    box(red_l, cx - 0.35, cx + 0.35, cy - 0.35, cy + 0.35, AH + 10.9, AH + 11.6)


def build_runway():
    """3200 x 60 m runway module: runway strip (unique 4096x512 texture), shoulders, parallel taxiway
    (north side, 24 m wide), four connectors, two large concrete aprons for the two hangars of this
    runway, taxi lead-in lines, edge lights, taxiway signs and apron floodlight masts.  Local origin =
    runway centre; site placement puts the hangars' south doors at local y = +344."""
    mod = "runway"
    L = 1600.0                      # runway half length (3200 m total)
    HW = 30.0                       # runway half width (60 m)
    g = mb(mod, "ScRunway")
    quad_uv(g, (-L, -HW, 0.10), (L, -HW, 0.10), (L, HW, 0.10), (-L, HW, 0.10),
            (0, 0), (1, 0), (1, 1), (0, 1))
    gw = mb(mod, "ScGravel")
    for (y0, y1) in ((-34.5, -HW), (HW, 34.5)):
        quad(gw, (-L, y0, 0.075), (L, y0, 0.075), (L, y1, 0.075), (-L, y1, 0.075))

    # parallel taxiway (y 72..96), 24 m wide, full runway length
    tx = mb(mod, "ScConcreteRoad")
    quad(tx, (-L, 72.0, 0.10), (L, 72.0, 0.10), (L, 96.0, 0.10), (-L, 96.0, 0.10))
    # four connectors from the runway to the taxiway
    CONN = (-1250.0, -250.0, 250.0, 1250.0)
    for xc in CONN:
        quad(tx, (xc - 12.0, 34.5, 0.105), (xc + 12.0, 34.5, 0.105),
             (xc + 12.0, 72.0, 0.105), (xc - 12.0, 72.0, 0.105))
        quad(tx, (xc - 12.0, 30.0, 0.10), (xc + 12.0, 30.0, 0.10),
             (xc + 12.0, 34.5, 0.10), (xc - 12.0, 34.5, 0.10))

    # two big concrete aprons north of the taxiway (serving the two hangars on this runway)
    ga = mb(mod, "ScConcrete")
    APRON_C = (-700.0, 700.0)
    AP_W, AP_Y0, AP_Y1 = 330.0, 96.0, 344.0
    for ax in APRON_C:
        quad(ga, (ax - AP_W, AP_Y0, 0.10), (ax + AP_W, AP_Y0, 0.10),
             (ax + AP_W, AP_Y1, 0.10), (ax - AP_W, AP_Y1, 0.10))
        # apron border joints (darker expansion strips as thin concrete-dark boxes just above the slab)
        for yy_ in (174.0, 252.0):
            box(mb(mod, "ScConcreteDark"), ax - AP_W + 0.3, ax + AP_W - 0.3, yy_ - 0.12, yy_ + 0.12, 0.10, 0.125)
        for xx_ in (ax - 110.0, ax, ax + 110.0):
            box(mb(mod, "ScConcreteDark"), xx_ - 0.12, xx_ + 0.12, AP_Y0 + 0.3, AP_Y1 - 0.3, 0.10, 0.125)

    # painted lines: taxiway centreline, connector centrelines, apron lead-in + stop bars + stand box
    py = mb(mod, "ScPaintYellow")
    pw = mb(mod, "ScPaintWhite")
    quad(py, (-L + 20.0, 83.55, 0.13), (L - 20.0, 83.55, 0.13), (L - 20.0, 84.45, 0.13), (-L + 20.0, 84.45, 0.13))
    for xc in CONN:
        quad(py, (xc - 0.45, 30.0, 0.145), (xc + 0.45, 30.0, 0.145), (xc + 0.45, 84.0, 0.145), (xc - 0.45, 84.0, 0.145))
    for ax in APRON_C:
        # lead-in centreline from the taxiway to the hangar door
        quad(py, (ax - 0.42, 72.0, 0.15), (ax + 0.42, 72.0, 0.15), (ax + 0.42, 338.0, 0.15), (ax - 0.42, 338.0, 0.15))
        # stop bar + stand box in front of the doors
        quad(py, (ax - 38.0, 326.0, 0.15), (ax + 38.0, 326.0, 0.15), (ax + 38.0, 327.1, 0.15), (ax - 38.0, 327.1, 0.15))
        quad(pw, (ax - 60.0, 336.0, 0.15), (ax - 59.0, 336.0, 0.15), (ax - 59.0, 342.5, 0.15), (ax - 60.0, 342.5, 0.15))
        quad(pw, (ax + 59.0, 336.0, 0.15), (ax + 60.0, 336.0, 0.15), (ax + 60.0, 342.5, 0.15), (ax + 59.0, 342.5, 0.15))
        # service lane markings on the apron west / east edge
        quad(pw, (ax - AP_W + 5.0, AP_Y0 + 4.0, 0.145), (ax - AP_W + 5.4, AP_Y0 + 4.0, 0.145),
             (ax - AP_W + 5.4, AP_Y1 - 4.0, 0.145), (ax - AP_W + 5.0, AP_Y1 - 4.0, 0.145))
        quad(pw, (ax + AP_W - 5.4, AP_Y0 + 4.0, 0.145), (ax + AP_W - 5.0, AP_Y0 + 4.0, 0.145),
             (ax + AP_W - 5.0, AP_Y1 - 4.0, 0.145), (ax + AP_W - 5.4, AP_Y1 - 4.0, 0.145))

    # runway / taxiway / threshold lights (all tiny emissive cubes)
    lw = mb(mod, "ScEmissiveWhite")
    lb = mb(mod, "ScEmissiveBlue")
    lg = mb(mod, "ScEmissiveGreen")
    lr = mb(mod, "ScEmissiveRed")
    for k in range(-19, 20):
        lx = k * 80.0
        for sgn in (-1.0, 1.0):
            box(lw, lx - 0.32, lx + 0.32, sgn * 31.0 - 0.28, sgn * 31.0 + 0.28, 0.08, 0.46)
    for k in range(-20, 21):
        lx = k * 80.0
        for ly in (71.2, 96.8):
            box(lb, lx - 0.26, lx + 0.26, ly - 0.26, ly + 0.26, 0.08, 0.44)
    for xc in CONN:
        for k in range(3):
            yy_ = 40.0 + k * 12.0
            for sgn in (-1.0, 1.0):
                box(lb, xc + sgn * 12.7 - 0.24, xc + sgn * 12.7 + 0.24, yy_ - 0.24, yy_ + 0.24, 0.08, 0.42)
    # runway threshold lights: green row at each end + red row 30 m inboard
    for sgn in (-1.0, 1.0):
        ex = sgn * (L + 1.5)
        for k in range(-5, 6):
            yy_ = k * 5.0
            box(lg, ex - 0.28, ex + 0.28, yy_ - 0.28, yy_ + 0.28, 0.08, 0.48)
        ex2 = sgn * (L - 1.2)
        for yy_ in (-28.0, -21.0, -14.0, -7.0, 0.0, 7.0, 14.0, 21.0, 28.0):
            box(lr, ex2 - 0.26, ex2 + 0.26, yy_ - 0.26, yy_ + 0.26, 0.08, 0.44)

    # taxiway location signs beside each connector (yellow board + black legend strips)
    yel = mb(mod, "ScMetalYellow")
    dark = mb(mod, "ScMetalDark")
    galv = mb(mod, "ScMetalGalv")
    for i, xc in enumerate(CONN):
        for sgn in (-1.0, 1.0):
            sx = xc + sgn * 16.5
            sy = 100.5
            cyl(galv, (sx, sy, 0.0), (sx, sy, 2.4), 0.08, 6)
            box(dark, sx - 1.25, sx + 1.25, sy - 0.1, sy + 0.1, 2.2, 3.4)
            box(yel, sx - 1.15, sx + 1.15, sy - 0.16, sy + 0.16, 2.3, 3.3)
            for k in range(3):
                box(dark, sx - 0.9 + k * 0.68, sx - 0.55 + k * 0.68, sy - 0.2, sy + 0.2, 2.5, 3.05)

    # apron floodlight masts (two per apron, on the north edge between the hangars)
    warm = mb(mod, "ScEmissiveWarm")
    for ax in APRON_C:
        for dx in (-300.0, 300.0):
            lx = ax + dx
            box(ga, lx - 0.7, lx + 0.7, 326.0 - 0.7, 326.0 + 0.7, 0.08, 0.55)
            cyl(galv, (lx, 326.0, 0.55), (lx, 326.0, 24.0), 0.30, 10, 0.18)
            box(dark, lx - 1.6, lx + 1.6, 326.0 - 0.45, 326.0 + 0.45, 23.3, 24.8)
            for k in (-1.0, 0.0, 1.0):
                box(warm, lx + k * 1.02 - 0.38, lx + k * 1.02 + 0.38, 325.55, 325.82, 23.45, 24.55)


def _catmull_rom(ctrl, step=18.0):
    P = [ctrl[0]] + list(ctrl) + [ctrl[-1]]
    out = []
    for i in range(1, len(P) - 2):
        p0, p1, p2, p3 = P[i - 1], P[i], P[i + 1], P[i + 2]
        seg = math.hypot(p2[0] - p1[0], p2[1] - p1[1])
        n = max(2, int(round(seg / step)))
        for k in range(n):
            t = k / n
            t2 = t * t
            t3 = t2 * t
            x = 0.5 * ((2.0 * p1[0]) + (-p0[0] + p2[0]) * t
                       + (2.0 * p0[0] - 5.0 * p1[0] + 4.0 * p2[0] - p3[0]) * t2
                       + (-p0[0] + 3.0 * p1[0] - 3.0 * p2[0] + p3[0]) * t3)
            y = 0.5 * ((2.0 * p1[1]) + (-p0[1] + p2[1]) * t
                       + (2.0 * p0[1] - 5.0 * p1[1] + 4.0 * p2[1] - p3[1]) * t2
                       + (-p0[1] + 3.0 * p1[1] - 3.0 * p2[1] + p3[1]) * t3)
            out.append((x, y))
    out.append(ctrl[-1])
    return out


def _bezier(p0, p1, p2, p3, n=24):
    out = []
    for i in range(n + 1):
        t = i / n
        mt = 1.0 - t
        out.append((mt ** 3 * p0[0] + 3 * mt * mt * t * p1[0] + 3 * mt * t * t * p2[0] + t ** 3 * p3[0],
                    mt ** 3 * p0[1] + 3 * mt * mt * t * p1[1] + 3 * mt * t * t * p2[1] + t ** 3 * p3[1]))
    return out


def _road_ribbon(g, pts, width, z=0.09, v_offset=0.0, v_tile=24.0):
    """Quad strip along a 2D polyline: u 0..1 across the road, v = arc length / v_tile (tiles `sc_road`)."""
    n = len(pts)
    left, right, vs = [], [], []
    acc = 0.0
    for i in range(n):
        if i == 0:
            tx, ty = pts[1][0] - pts[0][0], pts[1][1] - pts[0][1]
        elif i == n - 1:
            tx, ty = pts[-1][0] - pts[-2][0], pts[-1][1] - pts[-2][1]
        else:
            tx, ty = pts[i + 1][0] - pts[i - 1][0], pts[i + 1][1] - pts[i - 1][1]
        tl = math.hypot(tx, ty) or 1.0
        tx /= tl
        ty /= tl
        nx, ny = -ty, tx
        if i > 0:
            acc += math.hypot(pts[i][0] - pts[i - 1][0], pts[i][1] - pts[i - 1][1])
        hw = width * 0.5
        left.append((pts[i][0] + nx * hw, pts[i][1] + ny * hw))
        right.append((pts[i][0] - nx * hw, pts[i][1] - ny * hw))
        vs.append(v_offset + acc / v_tile)
    for i in range(n - 1):
        quad_uv(g, (left[i][0], left[i][1], z), (right[i][0], right[i][1], z),
                (right[i + 1][0], right[i + 1][1], z), (left[i + 1][0], left[i + 1][1], z),
                (0.0, vs[i]), (1.0, vs[i]), (1.0, vs[i + 1]), (0.0, vs[i + 1]))


def _tangent_at(pts, q):
    idx = min(range(len(pts)), key=lambda i: (pts[i][0] - q[0]) ** 2 + (pts[i][1] - q[1]) ** 2)
    a = pts[max(0, idx - 2)]
    b = pts[min(len(pts) - 1, idx + 2)]
    tx, ty = b[0] - a[0], b[1] - a[1]
    tl = math.hypot(tx, ty) or 1.0
    return (tx / tl, ty / tl)


def build_roads():
    """Orthogonal road grid (all straight, axis-aligned): east-west boulevard, west spine along the
    forecourt entrances with straight spurs into each forecourt, straight driveways to comm / command /
    training, straight hangar north-door spurs, a second service road north of the second hangar row,
    and a rectangular perimeter loop around both runways."""
    mod = "roads"
    g = mb(mod, "ScRoad")

    def seg(x0, y0, x1, y1, width, z):
        _road_ribbon(g, [(x0, y0), (x1, y1)], width, z=z, v_offset=0.0)

    bx = PERIMETER_X
    # ── east-west boulevard between the middle band and the first hangar row ──
    seg(-bx, BLVD_Y, bx, BLVD_Y, 16.4, 0.075)

    # ── west spine (north-south) + straight spurs east into the four forecourts ──
    seg(WEST_SPINE_X, BLVD_Y, WEST_SPINE_X, COMPLEXES[-1][1] + 60.0, 16.4, 0.082)
    for ci in range(len(COMPLEXES)):
        _, cy, _ = COMPLEXES[ci]
        seg(WEST_SPINE_X, cy, -1468.0, cy, 14.4, 0.090)

    # ── straight driveways to the three shared facilities ──
    seg(COMM_POS[0], BLVD_Y, COMM_POS[0], COMM_POS[1] - 55.4, 12.4, 0.090)
    seg(COMMAND_POS[0] - 60.0, BLVD_Y, COMMAND_POS[0] - 60.0, COMMAND_POS[1] + 2.0, 12.4, 0.090)
    seg(TRAINING_POS[0], BLVD_Y, TRAINING_POS[0], TRAINING_POS[1] - 36.0, 12.4, 0.090)

    # ── hangar north-door spurs for the first hangar row (off the boulevard) ──
    for sx_ in (-HANGAR_X, HANGAR_X):
        hy = RUNWAYS[0][1] + HANGAR_OFFSET_Y
        for dx_ in (-42.0, 42.0):
            seg(sx_ + dx_, BLVD_Y, sx_ + dx_, hy + 38.2, 9.0, 0.090)

    # ── second service road north of the second hangar row + spurs ──
    seg(-bx, ROW2_SERVICE_Y, bx, ROW2_SERVICE_Y, 10.5, 0.088)
    for sx_ in (-HANGAR_X, HANGAR_X):
        hy = RUNWAYS[1][1] + HANGAR_OFFSET_Y
        for dx_ in (-42.0, 42.0):
            seg(sx_ + dx_, ROW2_SERVICE_Y, sx_ + dx_, hy + 38.2, 9.0, 0.092)

    # ── rectangular perimeter loop around the two runways ──
    seg(-bx, BLVD_Y, -bx, PERIMETER_SOUTH_Y, 12.4, 0.080)       # west leg
    seg(bx, BLVD_Y, bx, PERIMETER_SOUTH_Y, 12.4, 0.080)         # east leg
    seg(-bx, PERIMETER_SOUTH_Y, bx, PERIMETER_SOUTH_Y, 12.4, 0.086)  # south leg


def box_yaw(g, cx, cy, z0, z1, sx, sy, yaw):
    ca, sa = math.cos(yaw), math.sin(yaw)

    def P(x, y, z):
        return (cx + x * ca - y * sa, cy + x * sa + y * ca, z)

    _box_local(g, P, -sx * 0.5, sx * 0.5, -sy * 0.5, sy * 0.5, z0, z1)


def add_dish(mod, base, radius, az_deg, el_deg, mount_h, seg=24, rings=6, ped=True):
    """Parabolic dish antenna: pedestal + column + yoke + reflector + feed tripod + subreflector."""
    gw = mb(mod, "ScMetalWhite")
    gc = mb(mod, "ScConcrete")
    gd = mb(mod, "ScDishWhite")
    gm = mb(mod, "ScMetalGalv")
    gdk = mb(mod, "ScMetalDark")
    bx, by, bz = base
    pr = max(1.4, radius * 0.30)
    if ped:
        box(gc, bx - pr * 1.5, bx + pr * 1.5, by - pr * 1.5, by + pr * 1.5, bz - 0.3, bz + 1.8)
    cyl(gw, (bx, by, bz + 1.8), (bx, by, bz + mount_h), pr, 16, pr * 0.78)
    cyl(gdk, (bx, by, bz + mount_h), (bx, by, bz + mount_h + 0.6), pr * 1.1, 16)

    az, el = math.radians(az_deg), math.radians(el_deg)
    d = Vector((math.cos(el) * math.cos(az), math.cos(el) * math.sin(az), math.sin(el)))
    right = Vector((0.0, 0.0, 1.0)).cross(d)
    if right.length < 1e-6:
        right = Vector((1.0, 0.0, 0.0))
    right.normalize()
    up = d.cross(right).normalized()
    origin = Vector((bx, by, bz + mount_h + 0.6 + radius * 0.55))
    # yoke arms
    for sgn in (-1.0, 1.0):
        bar(gw, tuple(Vector((bx, by, bz + mount_h)) + right * (sgn * pr * 1.05)),
            tuple(origin + right * (sgn * radius * 0.42)), 0.7, 0.9)
    bar(gdk, tuple(origin - right * (radius * 0.5)), tuple(origin + right * (radius * 0.5)), 1.0, 1.0)

    F = radius * 0.62

    def P(r, th, zb=0.0):
        return tuple(origin + right * (r * math.cos(th)) + up * (r * math.sin(th)) + d * ((r * r) / (4.0 * F) + zb))

    # reflector surface (triangles at the hub + quads per ring)
    b = _BUFS[gd.key]
    base_i = len(b["verts"])
    pts = [[P(radius * k / rings, 2.0 * math.pi * i / seg) for i in range(seg)] for k in range(1, rings + 1)]
    b["verts"].append(P(0.0, 0.0))
    for ring in pts:
        for p in ring:
            b["verts"].append(tuple(float(c) for c in p))
    for i in range(seg):
        j = (i + 1) % seg
        b["faces"].append((base_i, base_i + 1 + i, base_i + 1 + j))
        b["fuv"].append(None)
    for k in range(rings - 1):
        a0 = base_i + 1 + k * seg
        a1 = base_i + 1 + (k + 1) * seg
        for i in range(seg):
            j = (i + 1) % seg
            b["faces"].append((a0 + i, a1 + i, a1 + j, a0 + j))
            b["fuv"].append(None)
    # back ribs + hub
    cyl(gdk, tuple(origin - d * (radius * 0.16)), tuple(origin + d * 0.2), radius * 0.14, 12)
    for k in range(6):
        th = 2.0 * math.pi * k / 6.0 + 0.3
        bar(gm, tuple(origin - d * (radius * 0.10)),
            tuple(Vector(P(radius * 0.94, th)) - d * (radius * 0.06)), 0.16, 0.22, ref=tuple(d))
    # feed tripod + subreflector
    focus = origin + d * F
    for k in range(3):
        th = math.radians(90.0 + 120.0 * k)
        bar(gm, P(radius * 0.97, th), tuple(focus), 0.11, 0.11)
    cyl(gdk, tuple(focus - d * 0.3), tuple(focus + d * 0.5), radius * 0.10, 12, radius * 0.035)


def build_comm():
    mod = "comm"
    wall = mb(mod, "ScWall")
    wb = mb(mod, "ScWallBlue")
    gray = mb(mod, "ScMetalGray")
    dark = mb(mod, "ScMetalDark")
    white = mb(mod, "ScMetalWhite")
    galv = mb(mod, "ScMetalGalv")
    glass = mb(mod, "ScGlassDark")
    conc = mb(mod, "ScConcrete")
    cl = mb(mod, "ScConcreteLight")
    red_l = mb(mod, "ScEmissiveRed")
    yel = mb(mod, "ScMetalYellow")

    # ── poured concrete hardstand under the whole station (meets the driveway at local y = -58) ──
    quad(cl, (-72.0, -58.0, 0.06), (76.0, -58.0, 0.06), (76.0, 66.0, 0.06), (-72.0, 66.0, 0.06))

    # ── operations building (front faces north, toward the driveway) ──
    BX0, BX1, BY0, BY1, BH = -48.0, -6.0, 18.0, 44.0, 11.0
    box(wall, BX0, BX1, BY0, BY1, 0.0, BH)
    box(conc, BX0 - 0.3, BX1 + 0.3, BY0 - 0.3, BY1 + 0.3, -0.4, 1.0)
    box(gray, BX0 - 0.45, BX1 + 0.45, BY0 - 0.45, BY1 + 0.45, BH - 0.5, BH + 0.45)
    box(wb, BX0 - 0.06, BX1 + 0.06, BY1, BY1 + 0.06, 1.0, 3.2)
    box(wb, BX0 - 0.06, BX1 + 0.06, BY0 - 0.06, BY0, 1.0, 3.2)
    box(wb, BX1, BX1 + 0.06, BY0, BY1, 1.0, 3.2)
    box(wb, BX0 - 0.06, BX0, BY0, BY1, 1.0, 3.2)
    # north (entrance) windows + door + canopy
    for wx in (-40.0, -32.0, -16.0, -10.0):
        box(glass, wx - 2.2, wx + 2.2, BY1 - 0.02, BY1 + 0.12, 5.4, 7.8)
        box(white, wx - 2.35, wx + 2.35, BY1, BY1 + 0.16, 5.25, 5.45)
        box(white, wx - 2.35, wx + 2.35, BY1, BY1 + 0.16, 7.75, 7.95)
    box(dark, -27.2, -24.0, BY1 - 0.02, BY1 + 0.1, 0.9, 3.6)
    box(gray, -29.0, -22.2, BY1, BY1 + 2.6, 4.1, 4.3)
    # east face ribbon window
    box(glass, BX1 - 0.02, BX1 + 0.12, BY0 + 4.0, BY1 - 4.0, 5.4, 7.8)
    # roof plant
    for i, rx in enumerate((-38.0, -26.0, -12.0)):
        box(gray, rx - 3.0, rx + 3.0, BY0 + 6.0, BY0 + 13.0, BH + 0.45, BH + 2.6)
        box(dark, rx - 2.7, rx + 2.7, BY0 + 6.1, BY0 + 6.22, BH + 1.2, BH + 2.0)
    cyl(galv, (-44.0, 24.0, BH + 0.45), (-44.0, 24.0, BH + 9.5), 0.16, 6, 0.05)
    bar(galv, (-46.0, 24.0, BH + 8.0), (-42.0, 24.0, BH + 8.0), 0.12, 0.12)
    bar(galv, (-46.0, 24.0, BH + 6.6), (-42.0, 24.0, BH + 6.6), 0.12, 0.12)
    box(red_l, -44.3, -43.7, 23.7, 24.3, BH + 9.5, BH + 10.1)
    add_dish(mod, (-30.0, 32.0, BH + 0.45), 2.2, 60.0, 42.0, 2.6, seg=16, rings=4, ped=False)

    # ── two big parabolic dishes on the south half ──
    add_dish(mod, (-38.0, -24.0, 0.0), 15.0, 55.0, 48.0, 13.0, seg=28, rings=7)
    add_dish(mod, (28.0, -28.0, 0.0), 10.0, 115.0, 38.0, 9.0, seg=24, rings=6)

    # ── radar tower ──
    RX, RY = 54.0, 6.0
    box(conc, RX - 4.2, RX + 4.2, RY - 4.2, RY + 4.2, -0.3, 2.0)
    cyl(cl, (RX, RY, 2.0), (RX, RY, 34.0), 3.4, 14, 2.6)
    for z in (10.0, 18.0, 26.0):
        cyl(gray, (RX, RY, z), (RX, RY, z + 0.35), 3.5, 14)
    box(gray, RX - 4.4, RX + 4.4, RY - 4.4, RY + 4.4, 34.0, 34.7)
    box(white, RX - 4.0, RX + 4.0, RY - 4.0, RY + 4.0, 34.7, 35.3)
    box(dark, RX - 0.8, RX + 0.8, RY - 0.8, RY + 0.8, 35.3, 37.0)
    box_yaw(white, RX, RY, 37.0, 39.0, 9.5, 1.3, math.radians(28.0))
    box_yaw(dark, RX, RY, 37.2, 38.8, 9.6, 1.35, math.radians(28.0))
    cyl(galv, (RX, RY, 39.0), (RX, RY, 42.2), 0.12, 6, 0.04)
    box(red_l, RX - 0.3, RX + 0.3, RY - 0.3, RY + 0.3, 42.2, 42.8)

    # ── two tall whip masts with guy wires ──
    for (mx, my) in ((-62.0, 46.0), (64.0, -46.0)):
        box(conc, mx - 1.5, mx + 1.5, my - 1.5, my + 1.5, -0.3, 0.9)
        cyl(galv, (mx, my, 0.9), (mx, my, 46.0), 0.75, 8, 0.14)
        for z, hw in ((30.0, 1.5), (37.0, 1.2), (42.0, 0.8)):
            bar(galv, (mx - hw, my, z), (mx + hw, my, z), 0.1, 0.1)
            bar(galv, (mx, my - hw, z), (mx, my + hw, z), 0.1, 0.1)
        box(red_l, mx - 0.25, mx + 0.25, my - 0.25, my + 0.25, 46.0, 46.6)
        for k in range(3):
            a = math.radians(20.0 + 120.0 * k)
            ax, ay = mx + 9.0 * math.cos(a), my + 9.0 * math.sin(a)
            cyl(dark, (mx, my, 34.0), (ax, ay, 0.6), 0.035, 5)
            box(conc, ax - 0.5, ax + 0.5, ay - 0.5, ay + 0.5, -0.2, 0.7)

    # ── cable trays / conduits + entrance walkway + containers + flag ──
    tube(galv, [(-32.0, BY0, 1.3), (-34.0, 0.0, 1.3), (-36.0, -12.0, 1.6), (-38.0, -18.0, 2.2)], 0.28, 8)
    tube(galv, [(-14.0, BY0, 1.3), (-4.0, 2.0, 1.3), (10.0, -12.0, 1.3), (24.0, -20.0, 2.2)], 0.28, 8)
    box(conc, -34.8, -33.2, 0.0, BY0, -0.2, 0.35)
    box(conc, -4.8, -3.2, 2.0, BY0, -0.2, 0.35)
    quad(cl, (-36.0, BY1, 0.07), (-16.0, BY1, 0.07), (-16.0, 62.0, 0.07), (-36.0, 62.0, 0.07))
    for (cx_, cy_, mat_) in ((40.0, 46.0, white), (48.0, 46.0, wb)):
        box(mat_, cx_ - 3.0, cx_ + 3.0, cy_ - 1.3, cy_ + 1.3, 0.0, 2.6)
    add_flag(mb(mod, "ScFlag"), white, (-56.0, 52.0, 0.0), 13.0, 4.0, fly=(1.0, 0.0, 0.0),
             wave=0.3, nx=8, ny=4, pole_r=0.13)
    # a couple of equipment cabinets beside the ops building
    for i in range(3):
        bx_ = BX1 + 1.6 + i * 2.2
        box(white, bx_, bx_ + 1.8, BY0 + 2.0, BY0 + 3.2, 0.0, 2.1)
        box(dark, bx_ - 0.02, bx_ + 1.82, BY0 + 2.06, BY0 + 3.14, 2.1, 2.22)


def build_command():
    mod = "command"
    white = mb(mod, "ScMetalWhite")
    gray = mb(mod, "ScMetalGray")
    dark = mb(mod, "ScMetalDark")
    glass = mb(mod, "ScGlassBlue")       # vision glass of the curtain wall
    glass_d = mb(mod, "ScGlassDark")     # dark spandrel glass above each floor line
    conc = mb(mod, "ScConcrete")
    cdark = mb(mod, "ScConcreteDark")
    cl = mb(mod, "ScConcreteLight")
    galv = mb(mod, "ScMetalGalv")
    blue = mb(mod, "ScMetalBlue")
    yel = mb(mod, "ScMetalYellow")
    green = mb(mod, "ScMetalGreen")
    warm = mb(mod, "ScEmissiveWarm")
    red_l = mb(mod, "ScEmissiveRed")

    # ── poured concrete hardstand around the block, tower, parking and plaza (drive arrives at local (-60, +2)) ──
    quad(conc, (-72.0, -1.0, 0.05), (62.0, -1.0, 0.05), (62.0, 64.0, 0.05), (-72.0, 64.0, 0.05))

    # ── main block 84 x 38 x 17.2 m: full glass curtain wall wrapping an opaque core ──
    BX0, BX1, BY0, BY1, BH = -48.0, 36.0, 10.0, 48.0, 17.2
    box(conc, BX0 - 0.3, BX1 + 0.3, BY0 - 0.3, BY1 + 0.3, -0.4, 1.1)
    # opaque dark core so the glazed envelope never reads as an empty shell
    box(cdark, BX0 + 1.0, BX1 - 1.0, BY0 + 1.0, BY1 - 1.0, 1.1, BH - 0.4)

    def wall_strips(mat, z0, z1):
        quad(mat, (BX1, BY1, z0), (BX0, BY1, z0), (BX0, BY1, z1), (BX1, BY1, z1))            # north (+Y)
        quad(mat, (BX0, BY0, z0), (BX1, BY0, z0), (BX1, BY0, z1), (BX0, BY0, z1))            # south (-Y)
        quad(mat, (BX1, BY0, z0), (BX1, BY1, z0), (BX1, BY1, z1), (BX1, BY0, z1))            # east (+X)
        quad(mat, (BX0, BY1, z0), (BX0, BY0, z0), (BX0, BY0, z1), (BX0, BY1, z1))            # west (-X)

    # glazing: vision bands (blue-grey glass) + dark spandrel strips, between white floor slabs
    glazing = ((1.55, 5.0, glass), (5.0, 5.6, glass_d), (6.3, 10.1, glass), (10.1, 10.7, glass_d),
               (11.4, 16.1, glass), (16.1, 16.7, glass_d))
    for (z0, z1, mat) in glazing:
        wall_strips(mat, z0, z1)
    # white floor slabs / base trim / roof parapet wrapping the block (proud of the glazing)
    for (z0, z1) in ((0.95, 1.55), (5.6, 6.3), (10.7, 11.4), (16.7, BH + 0.5)):
        box(white, BX0 - 0.18, BX1 + 0.18, BY0 - 0.18, BY1 + 0.18, z0, z1)
    # vertical mullions + corner piers in front of the glass
    nmx = 16
    for k in range(nmx + 1):
        mx = BX0 + (BX1 - BX0) * k / nmx
        box(white, mx - 0.11, mx + 0.11, BY1, BY1 + 0.32, 1.55, 16.7)
        box(white, mx - 0.11, mx + 0.11, BY0 - 0.32, BY0, 1.55, 16.7)
    nmy = 8
    for k in range(nmy + 1):
        my = BY0 + (BY1 - BY0) * k / nmy
        box(white, BX1, BX1 + 0.32, my - 0.11, my + 0.11, 1.55, 16.7)
        box(white, BX0 - 0.32, BX0, my - 0.11, my + 0.11, 1.55, 16.7)
    for (cx_, cy_) in ((BX0 - 0.34, BY0 - 0.34), (BX1 - 0.26, BY0 - 0.34), (BX0 - 0.34, BY1 - 0.26), (BX1 - 0.26, BY1 - 0.26)):
        box(white, cx_, cx_ + 0.6, cy_, cy_ + 0.6, 1.55, 16.7)

    # roof + parapet cap
    box(gray, BX0 - 0.45, BX1 + 0.45, BY0 - 0.45, BY1 + 0.45, BH + 0.5, BH + 0.95)
    # roof lettering facing the plaza
    box(white, BX0 + 5.0, BX1 - 5.0, BY1 - 2.2, BY1 - 2.0, BH + 1.0, BH + 4.75)
    for px in (BX0 + 7.0, 0.0, BX1 - 7.0):
        box(gray, px - 0.14, px + 0.14, BY1 - 2.1, BY1 - 1.84, BH + 0.95, BH + 4.85)
    add_text(blue, "TSP MISSION CONTROL", 3.45, ((BX0 + BX1) * 0.5, BY1 - 1.42, BH + 1.48), font=FONT_COND,
             normal=(0.0, 1.0, 0.0), extrude=0.34, spacing=1.16)
    # roof plant
    for i, (rx, ry) in enumerate(((-34.0, 22.0), (-18.0, 30.0), (2.0, 22.0), (18.0, 30.0), (26.0, 18.0))):
        box(gray, rx - 4.0, rx + 4.0, ry - 3.0, ry + 3.0, BH + 0.95, BH + 3.5)
        box(dark, rx - 3.7, rx + 3.7, ry - 2.9, ry - 2.74, BH + 1.9, BH + 3.0)
    for (sx, sy) in ((-10.0, 34.0), (8.0, 36.0)):
        box(glass_d, sx - 2.6, sx + 2.6, sy - 1.6, sy + 1.6, BH + 0.95, BH + 1.4)
    add_dish(mod, (-36.0, 38.0, BH + 0.95), 3.0, 20.0, 40.0, 2.4, seg=16, rings=4, ped=False)
    for (mx, my, mh) in ((32.0, 12.0, 9.0), (-44.0, 14.0, 7.0)):
        cyl(galv, (mx, my, BH + 0.95), (mx, my, BH + 0.95 + mh), 0.14, 6, 0.04)
        box(red_l, mx - 0.28, mx + 0.28, my - 0.28, my + 0.28, BH + 0.95 + mh, BH + 1.5 + mh)

    # ── glazed entrance lobby protruding from the north facade with a white canopy roof ──
    LX0, LX1, LY1, LZH = -5.0, 15.0, BY1 + 7.2, 6.6
    quad(glass, (LX1, LY1, 0.08), (LX0, LY1, 0.08), (LX0, LY1, LZH), (LX1, LY1, LZH))          # north glass
    quad(glass, (LX1, BY1, 0.08), (LX1, LY1, 0.08), (LX1, LY1, LZH), (LX1, BY1, LZH))          # east glass
    quad(glass, (LX0, LY1, 0.08), (LX0, BY1, 0.08), (LX0, BY1, LZH), (LX0, LY1, LZH))          # west glass
    box(cdark, LX0 + 0.5, LX1 - 0.5, BY1 + 0.5, LY1 - 0.5, 0.08, LZH - 0.1)
    box(white, LX0 - 2.0, LX1 + 2.0, BY1, LY1 + 1.9, LZH, LZH + 0.45)                          # canopy / lobby roof
    box(gray, LX0 - 1.4, LX1 + 1.4, BY1 + 0.6, LY1 + 1.3, LZH + 0.45, LZH + 0.58)
    for ox in (LX0 - 0.15, LX1 - 0.15):
        box(white, ox, ox + 0.3, LY1 - 0.3, LY1, 0.08, LZH)
    for mx in (LX0 + 5.0, LX0 + 10.0):
        box(white, mx - 0.08, mx + 0.08, LY1 - 0.02, LY1 + 0.2, 0.08, LZH)
    for dx_ in (LX0 + 7.0, LX0 + 13.0):
        box(white, dx_ - 0.12, dx_ + 0.12, LY1, LY1 + 0.22, 0.08, 3.9)
    box(white, LX0 + 7.0, LX0 + 13.0, LY1, LY1 + 0.22, 3.7, 3.95)
    box(white, LX0 + 6.0, LX0 + 14.0, LY1 - 0.06, LY1 + 0.06, 4.6, 6.8)                        # sign fascia band
    add_text(blue, "TSP", 1.5, (LX0 + 10.0, LY1 + 0.08, 5.7), font=FONT_ACHIEVE, normal=(0.0, 1.0, 0.0),
             extrude=0.14, spacing=1.08)
    # entrance steps
    box(cl, -8.5, 18.5, LY1 + 1.9, LY1 + 3.3, -0.3, 0.4)
    box(cl, -10.0, 20.0, LY1 + 3.3, LY1 + 4.9, -0.3, 0.14)

    # ── control tower at the east end ──
    TX, TY = 54.0, 26.0
    box(conc, TX - 4.8, TX + 4.8, TY - 4.8, TY + 4.8, -0.3, 1.4)
    cyl(cl, (TX, TY, 1.4), (TX, TY, 30.0), 3.9, 16)
    for z in (8.0, 15.0, 22.0):
        cyl(gray, (TX, TY, z), (TX, TY, z + 0.35), 4.0, 16)
    # glazed strip up the shaft (curtain wall on the tower too)
    cyl(glass_d, (TX, TY, 4.0), (TX, TY, 27.0), 3.96, 16, 3.82)
    cyl(white, (TX, TY, 30.0), (TX, TY, 33.0), 3.9, 16, 6.9)
    cyl(glass, (TX, TY, 33.0), (TX, TY, 35.8), 6.95, 16)
    for k in range(12):
        a = 2.0 * math.pi * k / 12.0
        box(white, TX + 6.88 * math.cos(a) - 0.14, TX + 6.88 * math.cos(a) + 0.14,
            TY + 6.88 * math.sin(a) - 0.14, TY + 6.88 * math.sin(a) + 0.14, 33.0, 35.8)
    cyl(gray, (TX, TY, 35.8), (TX, TY, 36.6), 7.0, 16)
    cyl(yel, (TX, TY, 36.6), (TX, TY, 36.78), 6.9, 16, caps=False)
    box(dark, TX - 0.9, TX + 0.9, TY - 0.9, TY + 0.9, 36.6, 38.0)
    box_yaw(white, TX, TY, 38.0, 39.2, 5.2, 0.8, math.radians(-32.0))
    cyl(galv, (TX, TY, 39.2), (TX, TY, 42.6), 0.11, 6, 0.04)
    box(red_l, TX - 0.3, TX + 0.3, TY - 0.3, TY + 0.3, 42.6, 43.2)
    for (ox, oy) in ((3.2, 2.0), (-3.0, -2.6)):
        cyl(galv, (TX + ox, TY + oy, 36.6), (TX + ox, TY + oy, 42.0), 0.09, 6, 0.03)

    # ── plaza, flag poles, planters, parking canopy ──
    quad(cl, (-46.0, 48.0, 0.07), (46.0, 48.0, 0.07), (46.0, 63.5, 0.07), (-46.0, 63.5, 0.07))
    for (fx, fy, fw) in ((-42.0, 54.0, 4.4), (-36.0, 57.4, 4.4), (-30.0, 54.0, 4.4)):
        add_flag(mb(mod, "ScFlag"), white, (fx, fy, 0.07), 16.0, fw, fly=(1.0, 0.0, 0.0),
                 wave=0.32, nx=9, ny=4, pole_r=0.15)
    for (px, py) in ((22.0, 57.0), (32.0, 57.0)):
        box(conc, px - 4.2, px + 4.2, py - 2.2, py + 2.2, 0.0, 0.7)
        box(green, px - 3.8, px + 3.8, py - 1.8, py + 1.8, 0.7, 1.5)
    # parking canopy west of the block with two simple ground vehicles
    for px in (-68.0, -62.0, -56.0, -50.0):
        for py in (4.0, 16.0):
            cyl(white, (px, py, 0.0), (px, py, 3.5), 0.13, 8)
    box(galv, -70.0, -48.0, 2.0, 18.0, 3.5, 3.85)
    box(dark, -69.4, -48.6, 2.6, 17.4, 3.42, 3.5)
    for (vx, vy, mat_) in ((-62.5, 7.0, white), (-56.0, 11.5, blue)):
        box(mat_, vx - 2.3, vx + 2.3, vy - 1.0, vy + 1.0, 0.35, 1.15)
        box(glass_d, vx - 1.3, vx + 1.1, vy - 0.92, vy + 0.92, 1.15, 1.72)
    # low hedge rows along the plaza edges
    for (hx, hy, sx, sy) in ((-36.0, 51.0, 8.0, 1.6), (40.0, 51.0, 8.0, 1.6)):
        box(conc, hx - sx * 0.5 - 0.3, hx + sx * 0.5 + 0.3, hy - sy * 0.5 - 0.3, hy + sy * 0.5 + 0.3, 0.0, 0.55)
        box(green, hx - sx * 0.5, hx + sx * 0.5, hy - sy * 0.5, hy + sy * 0.5, 0.55, 1.35)


def build_training():
    """Astronaut Training Center: 3-storey glazed training block (curtain-wall bands + white mullions),
    south entrance plaza with flags, west cylindrical centrifuge hall, east low neutral-buoyancy pool
    hall with barrel roof, rooftop plant, dish and mast."""
    mod = "training"
    white = mb(mod, "ScMetalWhite")
    gray = mb(mod, "ScMetalGray")
    dark = mb(mod, "ScMetalDark")
    wall = mb(mod, "ScWall")
    wb = mb(mod, "ScWallBlue")
    blue = mb(mod, "ScMetalBlue")
    glass = mb(mod, "ScGlassBlue")
    glass_d = mb(mod, "ScGlassDark")
    conc = mb(mod, "ScConcrete")
    cl = mb(mod, "ScConcreteLight")
    cdark = mb(mod, "ScConcreteDark")
    galv = mb(mod, "ScMetalGalv")
    green = mb(mod, "ScMetalGreen")
    yellow = mb(mod, "ScMetalYellow")
    warm = mb(mod, "ScEmissiveWarm")
    red_l = mb(mod, "ScEmissiveRed")

    # ── poured concrete hardstand under the whole training campus (plaza overlays it at z=0.07) ──
    quad(conc, (-82.0, -37.0, 0.055), (112.0, -37.0, 0.055), (112.0, 24.0, 0.055), (-82.0, 24.0, 0.055))

    # ── main block 88 x 40 x 16.4 m ──
    BX0, BX1, BY0, BY1, BH = -44.0, 44.0, -18.0, 22.0, 16.4
    box(conc, BX0 - 0.4, BX1 + 0.4, BY0 - 0.4, BY1 + 0.4, -0.4, 1.0)
    box(cdark, BX0 + 0.4, BX1 - 0.4, BY0 + 0.4, BY1 - 0.4, 1.0, BH - 0.3)       # opaque core behind glass
    # white cladding piers at both ends of the glazed front
    box(wall, BX0, BX0 + 6.0, BY0 + 0.02, BY1 - 0.02, 1.0, BH)
    box(wall, BX1 - 6.0, BX1, BY0 + 0.02, BY1 - 0.02, 1.0, BH)

    GX0, GX1 = BX0 + 6.0, BX1 - 6.0
    bands = ((1.5, 5.0, glass), (5.0, 5.55, glass_d), (5.55, 6.25, white),
             (6.25, 9.9, glass), (9.9, 10.45, glass_d), (10.45, 11.15, white),
             (11.15, 14.5, glass), (14.5, 15.05, glass_d), (15.05, BH + 0.4, white))
    for (z0, z1, mat) in bands:
        if mat is white:
            box(white, BX0 - 0.12, BX1 + 0.12, BY0 - 0.12, BY1 + 0.12, z0, z1)
        else:
            quad(mat, (GX0, BY0 - 0.04, z0), (GX1, BY0 - 0.04, z0), (GX1, BY0 - 0.04, z1), (GX0, BY0 - 0.04, z1))
            quad(mat, (GX1, BY1 + 0.04, z0), (GX0, BY1 + 0.04, z0), (GX0, BY1 + 0.04, z1), (GX1, BY1 + 0.04, z1))
    # side elevations: white wall with ribbon windows per floor
    for (x, side) in ((BX0, "W"), (BX1, "E")):
        for (z0, z1) in ((1.5, 5.0), (6.25, 9.9), (11.15, 14.5)):
            if side == "W":
                quad(glass, (x - 0.04, BY1 - 3.0, z0), (x - 0.04, BY0 + 3.0, z0),
                     (x - 0.04, BY0 + 3.0, z1), (x - 0.04, BY1 - 3.0, z1))
                quad(glass_d, (x - 0.04, BY1 - 3.0, z1 - 0.45), (x - 0.04, BY0 + 3.0, z1 - 0.45),
                     (x - 0.04, BY0 + 3.0, z1), (x - 0.04, BY1 - 3.0, z1))
            else:
                quad(glass, (x + 0.04, BY0 + 3.0, z0), (x + 0.04, BY1 - 3.0, z0),
                     (x + 0.04, BY1 - 3.0, z1), (x + 0.04, BY0 + 3.0, z1))
                quad(glass_d, (x + 0.04, BY0 + 3.0, z1 - 0.45), (x + 0.04, BY1 - 3.0, z1 - 0.45),
                     (x + 0.04, BY1 - 3.0, z1), (x + 0.04, BY0 + 3.0, z1))
        for yy_ in (BY0 + 3.0, 0.5 * (BY0 + BY1), BY1 - 3.0):
            box(white, x - 0.16, x + 0.16, yy_ - 0.13, yy_ + 0.13, 1.5, 14.6)
    # vertical white mullions + blue accent piers on the glazed south / north fronts
    nm = 12
    for k in range(nm + 1):
        mx = GX0 + (GX1 - GX0) * k / nm
        box(white, mx - 0.12, mx + 0.12, BY0 - 0.28, BY0 - 0.02, 1.5, 15.05)
        box(white, mx - 0.12, mx + 0.12, BY1 + 0.02, BY1 + 0.28, 1.5, 15.05)
    for k in (0, 6, 12):
        mx = GX0 + (GX1 - GX0) * k / nm
        box(blue, mx - 0.42, mx + 0.42, BY0 - 0.5, BY0 - 0.02, 1.3, 15.3)
        box(blue, mx - 0.42, mx + 0.42, BY1 + 0.02, BY1 + 0.5, 1.3, 15.3)
    # roof slab + parapet
    box(gray, BX0 - 0.45, BX1 + 0.45, BY0 - 0.45, BY1 + 0.45, BH + 0.4, BH + 0.85)
    # rooftop lettering facing south + white backing sign band
    box(white, -31.0, 31.0, BY0 - 0.95, BY0 - 0.55, BH + 1.15, BH + 3.55)
    for sx in (-31.0, 0.0, 31.0):
        box(gray, sx - 0.14, sx + 0.14, BY0 - 0.92, BY0 - 0.58, BH + 1.0, BH + 1.4)
        box(gray, sx - 0.14, sx + 0.14, BY0 - 0.92, BY0 - 0.58, BH + 3.3, BH + 3.7)
    add_text(blue, "ASTRONAUT TRAINING CENTER", 1.85, (0.0, BY0 - 1.0, BH + 1.72), font=FONT_ACHIEVE,
             normal=(0.0, -1.0, 0.0), extrude=0.30, spacing=1.08)
    box(white, -28.0, 28.0, BY1 + 0.55, BY1 + 0.95, BH + 1.2, BH + 3.2)
    add_text(blue, "ASTRONAUT TRAINING", 1.55, (0.0, BY1 + 1.02, BH + 1.72), font=FONT_ACHIEVE,
             normal=(0.0, 1.0, 0.0), extrude=0.28, spacing=1.08)
    # roof plant + skylights + dish + mast
    for i, (rx, ry) in enumerate(((-30.0, 8.0), (-18.0, 12.0), (-2.0, 10.0), (14.0, 14.0), (28.0, 6.0))):
        box(gray, rx - 3.6, rx + 3.6, ry - 2.6, ry + 2.6, BH + 0.85, BH + 3.1)
        box(dark, rx - 3.3, rx + 3.3, ry - 2.56, ry - 2.4, BH + 1.8, BH + 2.7)
    for (sx_, sy_) in ((-26.0, -6.0), (-8.0, -4.0), (10.0, -5.0), (26.0, -7.0)):
        box(glass_d, sx_ - 4.0, sx_ + 4.0, sy_ - 1.5, sy_ + 1.5, BH + 0.85, BH + 1.15)
    add_dish(mod, (34.0, 15.0, BH + 0.85), 2.8, 160.0, 35.0, 2.2, seg=18, rings=4, ped=False)
    cyl(galv, (-38.0, 16.0, BH + 0.85), (-38.0, 16.0, BH + 11.0), 0.13, 6, 0.04)
    box(red_l, -38.3, -37.7, 15.7, 16.3, BH + 11.0, BH + 11.7)

    # ── south entrance: glazed lobby, canopy, steps, plaza, flags, hedges ──
    LX0, LX1, LY0, LY1, LZH = -6.0, 10.0, BY0 - 5.2, BY0, 4.6
    quad(glass, (LX0, LY0, 0.15), (LX1, LY0, 0.15), (LX1, LY0, LZH), (LX0, LY0, LZH))         # south lobby glass
    quad(glass, (LX1, LY0, 0.15), (LX1, BY0, 0.15), (LX1, BY0, LZH), (LX1, LY0, LZH))         # east glass
    quad(glass, (LX0, BY0, 0.15), (LX0, LY0, 0.15), (LX0, LY0, LZH), (LX0, BY0, LZH))         # west glass
    box(white, LX0 - 1.8, LX1 + 1.8, LY0 - 1.8, BY0 - 0.1, LZH, LZH + 0.45)                   # canopy roof
    box(gray, LX0 - 1.2, LX1 + 1.2, LY0 - 1.2, LY0 - 0.4, LZH + 0.45, LZH + 0.6)
    for ox in (LX0 - 0.15, LX1 - 0.15):
        box(white, ox, ox + 0.3, LY0 - 0.2, LY0 + 0.1, 0.15, LZH)
    box(white, LX0 + 3.5, LX1 - 3.5, LY0 - 0.12, LY0 + 0.06, 0.15, 3.3)                       # door frame
    box(glass_d, LX0 + 3.9, LX1 - 3.9, LY0 - 0.15, LY0 - 0.06, 0.15, 3.0)                     # glass doors
    box(white, LX0 + 7.85, LX0 + 8.15, LY0 - 0.17, LY0 - 0.04, 0.15, 3.3)
    box(cl, LX0 - 3.0, LX1 + 3.0, LY0 - 3.2, LY0, -0.3, 0.45)
    box(cl, LX0 - 4.5, LX1 + 4.5, LY0 - 5.0, LY0 - 3.2, -0.3, 0.16)
    # entrance sign above canopy
    box(white, -5.0, 9.0, LY0 - 1.95, LY0 - 1.75, LZH + 0.55, LZH + 1.9)
    add_text(blue, "TSP TRAINING", 0.95, (2.0, LY0 - 2.02, LZH + 0.82), font=FONT_COND,
             normal=(0.0, -1.0, 0.0), extrude=0.14, spacing=1.06)
    # plaza
    quad(cl, (-52.0, -36.0, 0.07), (52.0, -36.0, 0.07), (52.0, BY0 - 0.2, 0.07), (-52.0, BY0 - 0.2, 0.07))
    for (fx, fy) in ((-40.0, -30.5), (-34.0, -30.5)):
        add_flag(mb(mod, "ScFlag"), white, (fx, fy, 0.07), 16.0, 4.4, fly=(1.0, 0.0, 0.0),
                 wave=0.32, nx=9, ny=4, pole_r=0.15)
    for (px, py, sx_, sy_) in ((-24.0, -33.0, 12.0, 2.0), (22.0, -33.0, 12.0, 2.0)):
        box(conc, px - sx_ * 0.5 - 0.3, px + sx_ * 0.5 + 0.3, py - sy_ * 0.5 - 0.3, py + sy_ * 0.5 + 0.3, 0.0, 0.55)
        box(green, px - sx_ * 0.5, px + sx_ * 0.5, py - sy_ * 0.5, py + sy_ * 0.5, 0.55, 1.3)
    # plaza light bollards along the walk to the door
    for bx_ in (-9.0, 13.0):
        for by_ in (-24.0, -29.0, -34.0):
            cyl(galv, (bx_, by_, 0.07), (bx_, by_, 1.15), 0.12, 8)
            box(warm, bx_ - 0.13, bx_ + 0.13, by_ - 0.13, by_ + 0.13, 1.15, 1.42)

    # ── west centrifuge hall: drum r=15.5, 18 m tall with coned roof and glazed band ──
    CX, CY, CR = -64.0, 4.0, 15.5
    annulus(conc, CX, CY, CR - 0.2, CR + 1.3, -0.3, 0.9, seg=28, inner=False, outer=True, top=True)
    cyl(wall, (CX, CY, 0.9), (CX, CY, 17.8), CR, 32, caps=False)
    cyl(glass, (CX, CY, 8.6), (CX, CY, 10.9), CR + 0.08, 32, caps=False)
    for zz in (8.35, 10.9):
        annulus(white, CX, CY, CR - 0.05, CR + 0.24, zz, zz + 0.3, seg=32, inner=False, outer=True, top=True, bottom=True)
    annulus(blue, CX, CY, CR - 0.05, CR + 0.2, 13.6, 15.0, seg=32, inner=False, outer=True, top=True, bottom=True)
    for k in range(16):
        a = 2.0 * math.pi * k / 16.0
        ca, sa = math.cos(a), math.sin(a)
        bar(white, (CX + (CR + 0.1) * ca, CY + (CR + 0.1) * sa, 1.0),
            (CX + (CR + 0.1) * ca, CY + (CR + 0.1) * sa, 17.7), 0.42, 0.32, ref=(ca, sa, 0.0))
    cyl(gray, (CX, CY, 17.8), (CX, CY, 21.2), CR + 0.2, 32, 8.0, caps=True)
    cyl(white, (CX, CY, 21.2), (CX, CY, 21.8), 8.0, 32, 1.0)
    cyl(galv, (CX, CY, 21.8), (CX, CY, 27.0), 0.16, 8, 0.04)
    box(red_l, CX - 0.3, CX + 0.3, CY - 0.3, CY + 0.3, 27.0, 27.6)
    # glazed link between the drum and the main block
    box(glass, -50.0, BX0 + 0.4, -1.0, 7.0, 0.5, 4.4)
    box(white, -50.4, BX0 + 0.4, -1.4, 7.4, 4.4, 4.9)

    # ── east neutral-buoyancy pool hall: 60 x 40 m, 11 m eaves, shallow barrel roof ──
    PX0, PX1, PY0, PY1, PH, PR = BX1 + 2.0, 110.0, -18.0, 22.0, 11.0, 14.2
    # walls
    quad(wall, (PX0, PY0, 0.2), (PX1, PY0, 0.2), (PX1, PY0, PH), (PX0, PY0, PH))       # south
    quad(wall, (PX1, PY1, 0.2), (PX0, PY1, 0.2), (PX0, PY1, PH), (PX1, PY1, PH))       # north
    quad(wall, (PX0, PY1, 0.2), (PX0, PY0, 0.2), (PX0, PY0, PH), (PX0, PY1, PH))       # west
    quad(wall, (PX1, PY0, 0.2), (PX1, PY1, 0.2), (PX1, PY1, PH), (PX1, PY0, PH))       # east
    box(conc, PX0, PX1 + 0.2, PY0 - 0.2, PY1 + 0.2, -0.4, 1.0)
    # barrel roof (arc across Y, extruded along X) + white gables
    NY = 12
    cyy = 0.5 * (PY0 + PY1)
    hy = 0.5 * (PY1 - PY0)
    for k in range(NY):
        a0 = -0.5 * math.pi + math.pi * k / NY
        a1 = -0.5 * math.pi + math.pi * (k + 1) / NY
        y0_, z0_ = cyy + hy * math.sin(a0), PH + (PR - PH) * math.cos(a0)
        y1_, z1_ = cyy + hy * math.sin(a1), PH + (PR - PH) * math.cos(a1)
        quad(gray, (PX0 - 0.25, y0_, z0_), (PX1 + 0.25, y0_, z0_), (PX1 + 0.25, y1_, z1_), (PX0 - 0.25, y1_, z1_))
    for (x, sgn) in ((PX0, -1.0), (PX1, 1.0)):
        if sgn < 0:
            for k in range(NY):
                a0 = -0.5 * math.pi + math.pi * k / NY
                a1 = -0.5 * math.pi + math.pi * (k + 1) / NY
                y0_, z0_ = cyy + hy * math.sin(a0), PH + (PR - PH) * math.cos(a0)
                y1_, z1_ = cyy + hy * math.sin(a1), PH + (PR - PH) * math.cos(a1)
                quad(wall, (x, y0_, z0_), (x, y0_, PH), (x, y1_, PH), (x, y1_, z1_))
        else:
            for k in range(NY):
                a0 = -0.5 * math.pi + math.pi * k / NY
                a1 = -0.5 * math.pi + math.pi * (k + 1) / NY
                y0_, z0_ = cyy + hy * math.sin(a0), PH + (PR - PH) * math.cos(a0)
                y1_, z1_ = cyy + hy * math.sin(a1), PH + (PR - PH) * math.cos(a1)
                quad(wall, (x, y1_, z1_), (x, y1_, PH), (x, y0_, PH), (x, y0_, z0_))
    # roof skylight strips along the ridge + south clerestory glazing
    for sxl in (PX0 + 12.0, PX0 + 30.0, PX0 + 48.0):
        quad(glass_d, (sxl, cyy - 4.0, PR + 0.08), (sxl + 9.0, cyy - 4.0, PR + 0.08),
             (sxl + 9.0, cyy + 4.0, PR + 0.08), (sxl, cyy + 4.0, PR + 0.08))
    for k in range(8):
        x0_ = PX0 + 4.0 + k * 7.4
        quad(glass, (x0_, PY0 - 0.06, 3.0), (x0_ + 5.6, PY0 - 0.06, 3.0),
             (x0_ + 5.6, PY0 - 0.06, 7.8), (x0_, PY0 - 0.06, 7.8))
        box(white, x0_ - 0.25, x0_, PY0 - 0.18, PY0 - 0.02, 2.7, 8.1)
        box(white, x0_ + 5.6, x0_ + 5.85, PY0 - 0.18, PY0 - 0.02, 2.7, 8.1)
    box(white, PX0, PX1, PY0 - 0.16, PY0 - 0.02, 2.6, 2.95)
    box(white, PX0, PX1, PY0 - 0.16, PY0 - 0.02, 7.85, 8.2)
    # blue accent band + big hall doors on the south face
    box(wb, PX0 + 0.1, PX1 - 0.1, PY0 - 0.09, PY0 - 0.02, 0.2, 2.4)
    for dx_ in (14.0, 36.0):
        box(dark, PX0 + dx_, PX0 + dx_ + 8.0, PY0 - 0.16, PY0 - 0.04, 0.2, 6.5)
        for zz in (2.2, 4.4):
            box(gray, PX0 + dx_, PX0 + dx_ + 8.0, PY0 - 0.2, PY0 - 0.14, zz - 0.1, zz + 0.1)
    add_text(blue, "NEUTRAL BUOYANCY LAB", 1.35, (PX0 + 30.0, PY0 - 0.12, 9.6), font=FONT_COND,
             normal=(0.0, -1.0, 0.0), extrude=0.22, spacing=1.1)
    # east side narrow glazed strip
    for k in range(3):
        yy0 = PY0 + 6.0 + k * 11.0
        quad(glass, (PX1 + 0.05, yy0, 3.5), (PX1 + 0.05, yy0 + 7.0, 3.5),
             (PX1 + 0.05, yy0 + 7.0, 8.0), (PX1 + 0.05, yy0, 8.0))
    # glazed link between main block and pool hall
    box(glass, BX1 + 0.2, PX0 + 0.2, -2.0, 6.0, 0.4, 4.2)
    box(white, BX1 + 0.2, PX0 + 0.2, -2.4, 6.4, 4.2, 4.7)


# ── Blender materials, mesh creation ─────────────────────────────────────────────────────────────────

_BLENDER_MATS = {}
_OBJECTS = []


def _resolve(rel):
    return os.path.normpath(os.path.join(OUT_DIR, rel))


def ensure_materials():
    _BLENDER_MATS.clear()
    mats = {}
    for name, spec in MATERIALS.items():
        mat = bpy.data.materials.get(name) or bpy.data.materials.new(name)
        mat.use_nodes = True
        nt = mat.node_tree
        nt.nodes.clear()
        out = nt.nodes.new("ShaderNodeOutputMaterial")
        bsdf = nt.nodes.new("ShaderNodeBsdfPrincipled")
        nt.links.new(bsdf.outputs["BSDF"], out.inputs["Surface"])
        set_key = spec.get("set")
        if set_key is not None:
            alb_p, nrm_p, orm_p = SET_FILES[set_key]
            alb_tex = nt.nodes.new("ShaderNodeTexImage")
            alb_tex.name = "albedo"
            alb_tex.image = bpy.data.images.load(_resolve(alb_p), check_existing=False)
            tint = spec.get("tint", (1.0, 1.0, 1.0))
            if tuple(round(c, 3) for c in tint) != (1.0, 1.0, 1.0):
                mix = nt.nodes.new("ShaderNodeMix")
                mix.data_type = "RGBA"
                mix.blend_type = "MULTIPLY"
                mix.inputs[0].default_value = 1.0
                a_in = next(s for s in mix.inputs if s.name == "A" and s.type == "RGBA")
                b_in = next(s for s in mix.inputs if s.name == "B" and s.type == "RGBA")
                out_rgba = next(s for s in mix.outputs if s.name == "Result" and s.type == "RGBA")
                nt.links.new(alb_tex.outputs["Color"], a_in)
                b_in.default_value = (tint[0], tint[1], tint[2], 1.0)
                nt.links.new(out_rgba, bsdf.inputs["Base Color"])
            else:
                nt.links.new(alb_tex.outputs["Color"], bsdf.inputs["Base Color"])
            if nrm_p is not None:
                ntex = nt.nodes.new("ShaderNodeTexImage")
                ntex.name = "normal"
                ntex.image = bpy.data.images.load(_resolve(nrm_p), check_existing=False)
                ntex.image.colorspace_settings.name = "Non-Color"
                nmap = nt.nodes.new("ShaderNodeNormalMap")
                nmap.inputs["Strength"].default_value = 1.0
                nt.links.new(ntex.outputs["Color"], nmap.inputs["Color"])
                nt.links.new(nmap.outputs["Normal"], bsdf.inputs["Normal"])
            if orm_p is not None:
                otex = nt.nodes.new("ShaderNodeTexImage")
                otex.name = "orm"
                otex.image = bpy.data.images.load(_resolve(orm_p), check_existing=False)
                otex.image.colorspace_settings.name = "Non-Color"
                sep = nt.nodes.new("ShaderNodeSeparateColor")
                sep.mode = "RGB"
                nt.links.new(otex.outputs["Color"], sep.inputs["Color"])
                nt.links.new(sep.outputs["Green"], bsdf.inputs["Roughness"])
                nt.links.new(sep.outputs["Blue"], bsdf.inputs["Metallic"])
            else:
                bsdf.inputs["Roughness"].default_value = 0.88
                bsdf.inputs["Metallic"].default_value = 0.0
        else:
            c = spec.get("color", (0.5, 0.5, 0.5))
            bsdf.inputs["Base Color"].default_value = (c[0], c[1], c[2], 1.0)
            bsdf.inputs["Roughness"].default_value = spec.get("rough", 0.8)
            bsdf.inputs["Metallic"].default_value = spec.get("metal", 0.0)
            em = spec.get("emissive")
            if em is not None:
                bsdf.inputs["Emission Color"].default_value = (em[0], em[1], em[2], 1.0)
                bsdf.inputs["Emission Strength"].default_value = 1.0
        mat.use_backface_culling = not bool(spec.get("double_sided", False))
        mats[name] = mat
    _BLENDER_MATS.update(mats)
    return mats


def _uv_for_face(matname, poly, p):
    set_key = MATERIALS[matname].get("set")
    tile = TILE_BY_SET.get(set_key)
    if tile is None:
        return (p.x, p.y)
    nx, ny, nz = abs(poly.normal.x), abs(poly.normal.y), abs(poly.normal.z)
    if nz >= nx and nz >= ny:
        return (p.x / tile, p.y / tile)
    if nx >= ny:
        return (p.y / tile, p.z / tile)
    return (p.x / tile, p.z / tile)


def _smooth_by_angle(obj, angle_degrees=35.0):
    bpy.ops.object.select_all(action="DESELECT")
    obj.select_set(True)
    bpy.context.view_layer.objects.active = obj
    try:
        bpy.ops.object.shade_smooth_by_angle(angle=math.radians(angle_degrees))
    except Exception as exc:  # pragma: no cover
        print("[sc] shade_smooth_by_angle failed:", exc)


def clean_collection():
    col = bpy.data.collections.get(COLLECTION)
    if col is not None:
        for obj in list(col.objects):
            data = obj.data
            bpy.data.objects.remove(obj, do_unlink=True)
            if data is not None and data.users == 0 and isinstance(data, bpy.types.Mesh):
                bpy.data.meshes.remove(data)
        bpy.data.collections.remove(col)


def create_objects(collection):
    mats = ensure_materials()
    created = []
    for key, b in _BUFS.items():
        if not b["faces"]:
            continue
        mod, matname = key
        mesh = bpy.data.meshes.new(b["name"])
        mesh.from_pydata(b["verts"], [], b["faces"])
        mesh.update()
        bm = bmesh.new()
        bm.from_mesh(mesh)
        ngons = [f for f in bm.faces if len(f.verts) > 4]
        if ngons:
            bmesh.ops.triangulate(bm, faces=ngons)
            bm.to_mesh(mesh)
            mesh.update()
        bm.free()
        # explicit per-corner UVs first (glTF already triangulated n-gons, so map by polygon order only for quads/tris
        # that were not split).  For n-gon faces we fell back to positional UVs, which is fine for tiling sets.
        uv = mesh.uv_layers.new(name="UVMap")
        uv_data = uv.data
        loops = mesh.loops
        verts = mesh.vertices
        fuv = b["fuv"]
        explicit_ok = all((len(b["faces"][fi]) == len(fuv[fi])) for fi in range(len(fuv)) if fuv[fi] is not None) \
            and len(mesh.polygons) == len(b["faces"])
        for fi, poly in enumerate(mesh.polygons):
            corner_uvs = fuv[fi] if (explicit_ok and fuv[fi] is not None) else None
            for li_local, li in enumerate(poly.loop_indices):
                co = verts[loops[li].vertex_index].co
                if corner_uvs is not None and li_local < len(corner_uvs):
                    uv_data[li].uv = tuple(corner_uvs[li_local])
                else:
                    uv_data[li].uv = _uv_for_face(matname, poly, co)
        obj = bpy.data.objects.new(b["name"], mesh)
        mesh.materials.append(mats[matname])
        collection.objects.link(obj)
        obj["sc_mod"] = mod
        obj["sc_mat"] = matname
        created.append((obj, mod, matname))
    for obj, _mod, _mat in created:
        _smooth_by_angle(obj, 35.0)
    return created


def build_all(rebuild_textures=False):
    os.makedirs(OUT_DIR, exist_ok=True)
    if rebuild_textures or not os.path.exists(os.path.join(OUT_DIR, "sc_forecourt.png")):
        st.build_all(OUT_DIR)
    clean_collection()
    _BUFS.clear()
    _MODULE_MODS.clear()
    build_forecourt()
    build_vab()
    build_crawlerway()
    build_crawler()
    build_pad()
    build_hab()
    build_runway()
    build_roads()
    build_comm()
    build_command()
    build_training()
    col = bpy.data.collections.new(COLLECTION)
    bpy.context.scene.collection.children.link(col)
    created = create_objects(col)
    _OBJECTS.clear()
    _OBJECTS.extend(created)
    by_mod = {}
    for obj, mod, matname in created:
        me = obj.data
        st_ = by_mod.setdefault(mod, [0, 0, 0])
        st_[0] += 1
        st_[1] += len(me.vertices)
        st_[2] += sum(len(p.vertices) - 2 for p in me.polygons)
    tot_v = sum(v[1] for v in by_mod.values())
    tot_t = sum(v[2] for v in by_mod.values())
    print(f"[sc] built {len(created)} objects, {tot_v} verts, ~{tot_t} tris")
    for mod, (n, v, t) in by_mod.items():
        print(f"[sc]   {mod:10s} objs={n:2d} verts={v:7d} tris={t:7d}")
    return created


def set_preview_layout(on=True):
    for obj, mod, _mat in _OBJECTS:
        if on and mod in PREVIEW_PLACEMENT:
            ax, ay = PREVIEW_PLACEMENT[mod]
            obj.location = (ax, ay, 0.0)
        else:
            obj.location = (0.0, 0.0, 0.0)


def export_module(mod, gltf_path):
    objs = [o for o, m, _k in _OBJECTS if m == mod]
    if not objs:
        raise RuntimeError(f"no objects for module {mod}")
    for o in objs:
        o.location = (0.0, 0.0, 0.0)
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
    patch_gltf(gltf_path)


COLLIDER_FILE = "colliders.bin"
# collision export: every building module except the flat decal-like road ribbons; flags are cloth, not solid
COLLIDER_SKIP_MODULES = {"roads"}
COLLIDER_SKIP_MATERIALS = {"ScFlag"}


def export_colliders(path=None):
    """Write the simplified static collision triangle mesh for every building module.

    Binary format (little endian): b"TSPC", uint32 version=1, uint32 moduleCount, then per module:
    uint16 nameLen, name utf8, uint32 vertexCount, uint32 triangleCount, float32[3*vertexCount]
    (module-local Blender axes: +X east, +Y north, +Z up), uint32[3*triangleCount].
    Core `SpaceCenterColliderSet` loads this file and places each module per SpaceCenterSite.Modules.
    """
    import struct
    path = path or os.path.join(OUT_DIR, COLLIDER_FILE)
    mods = ["forecourt", "vab", "crawlerway", "crawler", "pad", "hab", "runway", "comm", "command", "training"]
    out = bytearray()
    out += b"TSPC"
    out += struct.pack("<II", 1, len(mods))
    total_tris = 0
    total_verts = 0
    for mod in mods:
        if mod in COLLIDER_SKIP_MODULES:
            continue
        verts = []
        tris = []
        for (m, matname), b in _BUFS.items():
            if m != mod or matname in COLLIDER_SKIP_MATERIALS:
                continue
            base = len(verts)
            bverts = b["verts"]
            verts.extend(bverts)
            for face in b["faces"]:
                n = len(face)
                if n < 3:
                    continue
                a = face[0]
                for k in range(1, n - 1):
                    tris.append((base + a, base + face[k], base + face[k + 1]))
        name = mod.encode("utf-8")
        out += struct.pack("<H", len(name)) + name
        out += struct.pack("<II", len(verts), len(tris))
        flat = [c for v in verts for c in v]
        out += struct.pack("<%df" % len(flat), *flat)
        flat_i = [i for t in tris for i in t]
        out += struct.pack("<%dI" % len(flat_i), *flat_i)
        total_tris += len(tris)
        total_verts += len(verts)
    with open(path, "wb") as fh:
        fh.write(out)
    print(f"[sc] colliders: {len(mods)} modules, {total_verts} verts, {total_tris} tris -> {os.path.getsize(path) / 1024.0:.0f} KiB")
    return path


def export_all(modules=None):
    """One glTF per module in the build order (shared textures are deduplicated on the Viewer side)."""
    mods = modules or ["forecourt", "vab", "crawlerway", "crawler", "pad", "hab", "runway", "roads", "comm", "command", "training"]
    out = []
    for mod in mods:
        path = os.path.join(OUT_DIR, f"{mod}.gltf")
        export_module(mod, path)
        out.append(path)
        print(f"[sc] exported {mod}.gltf ({os.path.getsize(path) / 1024.0:.0f} KiB)")
    export_colliders()
    set_preview_layout(True)
    return out


def patch_gltf(gltf_path):
    """Rewrite material factors + texture URIs (shared VAB sets keep the same image identity)."""
    with open(gltf_path, "r", encoding="utf-8") as fh:
        doc = json.load(fh)
    images = doc.get("images", [])
    textures = doc.get("textures", [])
    for mat in doc.get("materials", []):
        spec = MATERIALS.get(mat.get("name", ""))
        if spec is None:
            continue
        pbr = mat.setdefault("pbrMetallicRoughness", {})
        tint = spec.get("tint")
        if tint is not None:
            pbr["baseColorFactor"] = [round(float(c), 4) for c in (tint[0], tint[1], tint[2], 1.0)]
        pbr["metallicFactor"] = round(min(1.0, max(0.0, float(spec.get("metal", 0.0)))), 4)
        pbr["roughnessFactor"] = round(min(1.0, max(0.0, float(spec.get("rough", 0.88)))), 4)
        em = spec.get("emissive")
        if em is not None:
            mat["emissiveFactor"] = [round(float(c), 4) for c in em]
        mat["doubleSided"] = bool(spec.get("double_sided", False))
        set_key = spec.get("set")
        if set_key is None:
            continue
        alb_p, nrm_p, orm_p = SET_FILES[set_key]
        for key, rel in (("baseColorTexture", alb_p), ("metallicRoughnessTexture", orm_p), ("normalTexture", nrm_p)):
            tex = pbr.get(key) if key in ("baseColorTexture", "metallicRoughnessTexture") else mat.get(key)
            if not tex or rel is None:
                continue
            ti = tex.get("index")
            if ti is None or ti >= len(textures):
                continue
            src = textures[ti].get("source")
            if src is not None and src < len(images):
                images[src]["uri"] = rel
    # drop images that ended up unused
    used = set()
    for tex in textures:
        if tex.get("source") is not None:
            used.add(tex["source"])
    with open(gltf_path, "w", encoding="utf-8") as fh:
        json.dump(doc, fh, ensure_ascii=False, separators=(",", ":"))
    # remove exported copies of the shared VAB textures / unused images from the space-center folder
    shared = {"metal_albedo.png", "metal_normal.png", "metal_orm.png",
              "wall_albedo.png", "wall_normal.png", "wall_orm.png", "flag_albedo.png"}
    for fn in shared:
        p = os.path.join(OUT_DIR, fn)
        if os.path.exists(p):
            try:
                os.remove(p)
            except OSError:
                pass
