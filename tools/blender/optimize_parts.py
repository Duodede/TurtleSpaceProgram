"""TSP part models v7 - Blender-side rebuild of the nine placeholder rocket parts.

This is the pipeline that produced `data/models` for models-v7.  It supersedes the primitive-stitched
geometry builders in `build_parts.py` (which is kept for its texture generators / material helpers, all of
which are reused here).  Run inside Blender (the live session via MCP `execute_blender_code`, or headless):

    import optimize_parts as op
    op.run(out_dir="data/models")

What changed vs. models-v6:
  * geometry is no longer "a few primitives jammed together": main shells are single continuous lathe
    surfaces with rolled rims / beads / chamfers baked into the profile, hardware is chamfered + bevelled
    (bmesh bevel), pumps/bells/cells are closed revolved casings, struts have ball joints, bolt rings and
    pipes are real revolved or aligned geometry;
  * body UVs are still the coherent `project_body_uv` (u around each island, v = z / height) so the painted
    bands of the 512 px maps still line up; accent geometry is smart-projected;
  * NEW inner-cap texture sets (`<part>_inner_albedo/normal/orm.png`) for the two faces that used to fall
    back to the wrapping body map by accident: the battery tray floor and the hot-stage separator's inner
    deflector floor / frame undersides.  They get their own `<part>_inner` material;
  * every part is exported as three LODs: `<part>.gltf` (LOD0, full detail), `<part>_lod1.gltf`
    (~45 % tris), `<part>_lod2.gltf` (~18 % tris), produced with Blender's Decimate modifier on copies of
    the finished meshes.

All nine parts keep the v6 envelope (height, base radius, bottom at z = 0) - see `bp.UV_BOUNDS` and
tools/blender/README.md; `tests/TSP.Render.Smoke/GltfImporterChecks.cs` checks them.
"""

import math
import os
import sys

import bmesh
import bpy
import numpy as np

_HERE = os.path.dirname(os.path.abspath(__file__))
if _HERE not in sys.path:
    sys.path.insert(0, _HERE)
import build_parts as bp  # noqa: E402  (texture generators, materials, UV helpers)

WORK_SCENE = "TSP_Optimize"
JOIN_BEVEL_BODY = 0.0
JOIN_BEVEL_ACCENT = 0.0

SEEDS = {
    "tsp-engine-3m": 1101,
    "tsp-tank-3m": 2202,
    "tsp-control-3m": 3303,
    "tsp-nose-3m": 4404,
    "tsp-battery-3m": 5505,
    "tsp-reactionwheel-3m": 6606,
    "tsp-separator-3m": 7707,
    "tsp-hot-separator-3m": 8818,
    "tsp-side-separator-3m": 9909,
}
CAP_PARTS = ("tsp-tank-3m", "tsp-control-3m", "tsp-nose-3m", "tsp-battery-3m", "tsp-reactionwheel-3m",
             "tsp-separator-3m", "tsp-hot-separator-3m")
INNER_PARTS = ("tsp-battery-3m", "tsp-hot-separator-3m")

# LOD decimation ratios (body, accent) for LOD1 / LOD2.  The accent group holds the small hardware, so it is
# reduced less aggressively than the big smooth shells.
LOD_RATIOS = {
    "lod1": (0.46, 0.60),
    "lod2": (0.15, 0.24),
}


# ── work scene ──────────────────────────────────────────────────────────────────────────────────────────


def get_work_scene():
    if bpy.context.window is None:  # background mode: use the current scene as-is
        return bpy.context.scene
    sc = bpy.data.scenes.get(WORK_SCENE)
    if sc is None:
        sc = bpy.data.scenes.new(WORK_SCENE)
    if bpy.context.window.scene != sc:
        bpy.context.window.scene = sc
    return sc


def purge_orphans():
    try:
        bpy.data.orphans_purge(do_local_ids=True, do_linked_ids=True, do_recursive=True)
    except Exception as exc:  # pragma: no cover - best effort cleanup
        print("purge warning:", exc)


def clear_scene_objects(sc):
    for obj in list(sc.objects):
        bpy.data.objects.remove(obj, do_unlink=True)
    purge_orphans()


# ── geometry helpers ────────────────────────────────────────────────────────────────────────────────────


def _activate(obj):
    bpy.context.view_layer.objects.active = obj
    obj.select_set(True)


def revolve(name, profile, segments=96, mat=None, closed=False, loc=(0.0, 0.0, 0.0), rot=(0.0, 0.0, 0.0)):
    """Revolve an (r, z) profile polygon around +Z.  r <= 0 points become poles; closed=True joins the
    last profile point back to the first (annular loops / tubes)."""
    verts = []
    rings = []
    for r, z in profile:
        if r <= 1e-7:
            verts.append((0.0, 0.0, z))
            rings.append((len(verts) - 1,))
        else:
            ring = []
            for s in range(segments):
                a = math.tau * s / segments
                verts.append((r * math.cos(a), r * math.sin(a), z))
                ring.append(len(verts) - 1)
            rings.append(tuple(ring))
    faces = []
    n = len(rings)
    pairs = [(i, (i + 1) % n) for i in range(n if closed else n - 1)]
    for i, j in pairs:
        a, b = rings[i], rings[j]
        if len(a) == 1 and len(b) == 1:
            continue
        if len(a) == 1:
            for s in range(segments):
                faces.append((a[0], b[s], b[(s + 1) % segments]))
        elif len(b) == 1:
            for s in range(segments):
                faces.append((a[s], a[(s + 1) % segments], b[0]))
        else:
            for s in range(segments):
                t = (s + 1) % segments
                faces.append((a[s], a[t], b[t], b[s]))
    obj = bp.obj_from_pydata(name, verts, faces)
    bp.recalc_normals(obj)
    obj.location = loc
    obj.rotation_euler = rot
    if mat is not None:
        obj.data.materials.append(mat)
    return obj


def ring(name, r_in, r_out, z0, z1, ch, segments=96, mat=None, loc=(0.0, 0.0, 0.0), rot=(0.0, 0.0, 0.0)):
    """Closed annular band (hollow ring) with chamfered edges."""
    ch = max(0.0, min(ch, (z1 - z0) * 0.45, (r_out - r_in) * 0.45))
    if ch > 1e-6:
        prof = [(r_in, z0), (r_out - ch, z0), (r_out, z0 + ch), (r_out, z1 - ch), (r_out - ch, z1), (r_in, z1)]
    else:
        prof = [(r_in, z0), (r_out, z0), (r_out, z1), (r_in, z1)]
    return revolve(name, prof, segments, mat, closed=True, loc=loc, rot=rot)


def disc(name, r, z0, z1, ch, segments=64, mat=None, loc=(0.0, 0.0, 0.0), rot=(0.0, 0.0, 0.0)):
    """Solid cylinder / disc with chamfered edges."""
    ch = max(0.0, min(ch, (z1 - z0) * 0.45, r * 0.45))
    prof = [(0.0, z0), (r - ch, z0), (r, z0 + ch), (r, z1 - ch), (r - ch, z1), (0.0, z1)]
    return revolve(name, prof, segments, mat, closed=False, loc=loc, rot=rot)


def radial(loc_r, angle, z):
    """Location + rotation that turns a Z-axis revolve into a radial one pointing out at `angle`."""
    return (loc_r * math.cos(angle), loc_r * math.sin(angle), z), (0.0, math.radians(90), angle)


def rbox(name, size, loc=(0.0, 0.0, 0.0), rot=(0.0, 0.0, 0.0), mat=None, bevel=0.02, segments=3):
    """Box with real rounded edges (bmesh bevel)."""
    bm = bmesh.new()
    bmesh.ops.create_cube(bm, size=1.0)
    for v in bm.verts:
        v.co.x *= size[0]
        v.co.y *= size[1]
        v.co.z *= size[2]
    if bevel > 0.0:
        bmesh.ops.bevel(bm, geom=list(bm.edges), offset=bevel, offset_type="OFFSET", segments=segments,
                        profile=0.5, affect="EDGES", clamp_overlap=True)
    mesh = bpy.data.meshes.new(name)
    bm.to_mesh(mesh)
    bm.free()
    obj = bpy.data.objects.new(name, mesh)
    bpy.context.collection.objects.link(obj)
    obj.location = loc
    obj.rotation_euler = rot
    if mat is not None:
        obj.data.materials.append(mat)
    return obj


def sphere(name, radius, loc, mat=None, segments=16, ring_count=8):
    return bp.make_sphere(name, radius, loc, mat, segments=segments, ring_count=ring_count)


def rod(name, p1, p2, radius, mat, vertices=16):
    return bp.make_strut(name, p1, p2, radius, mat, vertices=vertices)


def bolt_circle(name, center, axis_u, axis_v, normal, radius, count, bolt_r, bolt_len, mat, phase=0.0, seg=12):
    """`count` small bolt heads on a circle around `center` in the plane spanned by axis_u / axis_v."""
    out = []
    cu, cv, nn = np.array(axis_u, dtype=float), np.array(axis_v, dtype=float), np.array(normal, dtype=float)
    c = np.array(center, dtype=float)
    for i in range(count):
        a = phase + math.tau * i / count
        p = c + radius * (math.cos(a) * cu + math.sin(a) * cv)
        out.append(rod(f"{name}_{i}", tuple(p), tuple(p + nn * bolt_len), bolt_r, mat, vertices=seg))
    return out


# ── textures ────────────────────────────────────────────────────────────────────────────────────────────


def make_inner_maps(part_id, seed):
    """Dedicated inner-floor maps for faces that used to sample the wrapping body map by accident.

    Battery: the graphite service deck the 8 cells sit on (cell seat rings, radial cable troughs, hub foot
    ring, hazard border).  Hot separator: the scorched deflector dish / inner frame faces (heat-tinted hot
    centre, 16 gore seams, concentric expansion ribs, bolted centre plug, sooted rim).  Planar unit-circle
    layout (radius 1 == part radius 1.5 m) so the existing planar cap UV projection maps them directly.
    """
    rng = np.random.default_rng(seed)
    size = bp.TEXTURE_SIZE
    x, y, radius, theta = bp._cap_coords(size)
    noise = bp.smooth_noise(rng, size, 8)
    fine = bp.smooth_noise(rng, size, 48)
    height = fine * 0.06

    if part_id == "tsp-battery-3m":
        base = np.array([0.115, 0.125, 0.145], dtype=np.float32)
        albedo = np.ones((size, size, 3), dtype=np.float32) * base * (0.86 + 0.20 * noise)[..., None]
        # anti-slip diamond hatch
        hatch = ((np.sin(x * 170.0) * np.sin(y * 170.0)) > 0.55).astype(np.float32)
        albedo *= (1.0 - 0.10 * hatch)[..., None]
        height = height + hatch * 0.035

        trough = np.zeros((size, size), dtype=np.float32)
        for k in range(8):
            a = k * np.pi / 4.0
            d = np.abs(-np.sin(a) * x + np.cos(a) * y)
            along = np.cos(a) * x + np.sin(a) * y
            trough = np.maximum(trough, ((d < 0.024) & (along > 0.40) & (along < 0.97)).astype(np.float32))

        seat = np.zeros((size, size), dtype=np.float32)
        gasket = np.zeros((size, size), dtype=np.float32)
        for k in range(8):
            a = (k + 0.5) * np.pi / 4.0
            d = np.hypot(x - 0.68 * np.cos(a), y - 0.68 * np.sin(a))
            seat = np.maximum(seat, ((d >= 0.215) & (d < 0.262)).astype(np.float32))
            gasket = np.maximum(gasket, ((d >= 0.180) & (d < 0.215)).astype(np.float32))

        hubring = ((radius >= 0.372) & (radius < 0.430)).astype(np.float32)
        hazard = (radius >= 0.875) & (radius < 0.925)
        sectors = (np.floor((theta + np.pi) / (np.pi / 16.0)).astype(np.int32) % 2) == 0
        yellow = hazard & sectors
        black = hazard & ~sectors
        rim = radius >= 0.94

        steel = np.array([0.50, 0.53, 0.57], dtype=np.float32)
        albedo[trough > 0.5] *= 0.32
        albedo[seat > 0.5] = steel * (0.86 + 0.16 * noise[seat > 0.5][..., None])
        albedo[gasket > 0.5] = np.array([0.045, 0.05, 0.06], dtype=np.float32)
        albedo[hubring > 0.5] = steel * 0.78
        albedo[yellow] = np.array([0.88, 0.72, 0.10], dtype=np.float32)
        albedo[black] = np.array([0.09, 0.09, 0.10], dtype=np.float32)
        albedo[rim] = np.array([0.40, 0.43, 0.47], dtype=np.float32) * (0.92 + 0.10 * noise[rim][..., None])

        height = height - trough * 0.9 + seat * 0.12 - gasket * 0.06 + hubring * 0.09 + (yellow | black).astype(np.float32) * 0.03
        roughness = 0.55 + 0.10 * noise + 0.16 * trough - 0.20 * seat
        metallic = 0.22 + 0.48 * seat + 0.30 * hubring + 0.10 * rim.astype(np.float32) - 0.20 * gasket
        roughness[gasket > 0.5] = 0.72
        roughness[yellow | black] = 0.50
        metallic[yellow | black] = 0.05
        roughness[rim] = 0.36
        metallic[rim] = 0.78
        ao = 1.0 - 0.32 * trough - 0.12 * gasket - 0.08 * hatch
        return bp._pack_maps(albedo, height, roughness, metallic, ao, 1.3)

    # tsp-hot-separator-3m inner heat-shield floor
    albedo = np.ones((size, size, 3), dtype=np.float32) * np.array([0.150, 0.130, 0.110], dtype=np.float32)
    albedo *= (0.72 + 0.42 * noise)[..., None] * (0.84 + 0.30 * fine)[..., None]
    # exhaust impingement: straw / blue-grey heat tint at the hot centre fading to soot at the rim
    core = np.exp(-((radius / 0.45) ** 2)).astype(np.float32)
    tint = np.array([0.46, 0.39, 0.29], dtype=np.float32)
    albedo = albedo * (1.0 - 0.55 * core[..., None]) + tint * (0.55 * core[..., None]) * (0.85 + 0.28 * noise)[..., None]
    blue = np.exp(-(((radius - 0.58) / 0.10) ** 2)).astype(np.float32)
    albedo = albedo * (1.0 - 0.22 * blue[..., None]) + np.array([0.20, 0.24, 0.30], dtype=np.float32) * (0.22 * blue[..., None])

    radial = np.abs(np.sin(bp._angle_to_seam(theta, np.pi / 8.0))) * radius
    seam = ((radial < 0.0085) & (radius > 0.115) & (radius < 0.95)).astype(np.float32)
    for r0 in (0.30, 0.50, 0.68, 0.84):
        seam = np.maximum(seam, (np.abs(radius - r0) < 0.0095).astype(np.float32))
    plug = (radius < 0.105).astype(np.float32)
    plug_ring = ((radius >= 0.105) & (radius < 0.158)).astype(np.float32)
    bolts = np.zeros((size, size), dtype=np.float32)
    for i in range(8):
        a = i * np.pi / 4.0
        bolts = np.maximum(bolts, (np.hypot(x - 0.132 * np.cos(a), y - 0.132 * np.sin(a)) < 0.016).astype(np.float32))
    rim = (radius > 0.94).astype(np.float32)

    steel_dark = np.array([0.20, 0.185, 0.165], dtype=np.float32)
    steel = np.array([0.42, 0.37, 0.31], dtype=np.float32)
    albedo[seam > 0.5] *= 0.28
    albedo[plug > 0.5] = steel_dark * (0.85 + 0.25 * noise[plug > 0.5][..., None])
    albedo[plug_ring > 0.5] = steel * (0.86 + 0.16 * fine[plug_ring > 0.5][..., None])
    albedo[bolts > 0.5] = np.array([0.58, 0.52, 0.44], dtype=np.float32)
    albedo[rim > 0.5] = np.array([0.13, 0.12, 0.11], dtype=np.float32) * (0.9 + 0.2 * noise[rim > 0.5][..., None])

    height = height - seam * 0.85 + plug * 0.12 + plug_ring * 0.07 + bolts * 0.18 - rim * 0.03
    roughness = 0.62 + 0.14 * noise + 0.16 * seam - 0.10 * core
    metallic = 0.30 - 0.14 * core + 0.18 * seam
    for mask, rough, metal in (
        (plug > 0.5, 0.42, 0.72),
        (plug_ring > 0.5, 0.40, 0.70),
        (bolts > 0.5, 0.42, 0.78),
        (rim > 0.5, 0.66, 0.18),
    ):
        roughness[mask] = rough
        metallic[mask] = metal
    ao = 1.0 - 0.30 * seam - 0.14 * plug - 0.10 * bolts
    return bp._pack_maps(albedo, height, roughness, metallic, ao, 1.3)


def build_textures_v7(work_dir, part_id, seed):
    tex_dir = os.path.join(work_dir, "textures")
    os.makedirs(tex_dir, exist_ok=True)
    paths = {}
    sets = [("", bp.make_maps(part_id, seed))]
    if part_id in CAP_PARTS:
        sets.append(("cap_", bp.make_cap_maps(part_id, seed + 17)))
    if part_id in INNER_PARTS:
        sets.append(("inner_", make_inner_maps(part_id, seed + 29)))
    for prefix, maps in sets:
        albedo, normal, orm = maps
        for kind, data in (("albedo", albedo), ("normal", normal), ("orm", orm)):
            path = os.path.join(tex_dir, f"{part_id}_{prefix}{kind}.png")
            bp.save_png(path, data)
            paths[f"{prefix}{kind}"] = path
    return paths


# ── material assignment / export ────────────────────────────────────────────────────────────────────────


def _is_body_material(obj, poly):
    mats = obj.data.materials
    if not mats:
        return True
    return mats[poly.material_index].name.endswith("_body")


def project_body_uv_v7(obj, height, radius):
    """Coherent cylindrical body UVs (same convention as bp.project_body_uv: u around each connected island's
    own axis, v = z / height).  Difference from v6: the planar top-down projection is ONLY used for faces on a
    non-body material (the radial ``caps`` / ``inner`` maps).  Faces that stay on the wrapping body map always
    get the cylindrical mapping - even when they are horizontal (throat bands, ring/rib tops, top disc) - so a
    body face can never silently sample an arbitrary planar patch of the wrapping map."""
    mesh = obj.data
    if not mesh.uv_layers:
        mesh.uv_layers.new(name="UVMap")
    uv_data = mesh.uv_layers.active.data
    loops = mesh.loops
    vertices = mesh.vertices

    parent = list(range(len(vertices)))

    def find(a):
        while parent[a] != a:
            parent[a] = parent[parent[a]]
            a = parent[a]
        return a

    for edge in mesh.edges:
        a, b = find(edge.vertices[0]), find(edge.vertices[1])
        if a != b:
            parent[b] = a

    sums = {}
    for vertex in vertices:
        root = find(vertex.index)
        acc = sums.get(root)
        if acc is None:
            sums[root] = [vertex.co.x, vertex.co.y, 1]
        else:
            acc[0] += vertex.co.x
            acc[1] += vertex.co.y
            acc[2] += 1
    centers = {}
    for root, (sx, sy, count) in sums.items():
        cx, cy = sx / count, sy / count
        if abs(cx) < 1e-4 and abs(cy) < 1e-4:
            cx, cy = 0.0, 0.0
        centers[root] = (cx, cy)

    for poly in mesh.polygons:
        loop_indices = poly.loop_indices
        island_cx, island_cy = centers[find(mesh.loops[loop_indices[0]].vertex_index)]
        if abs(poly.normal.z) > 0.8 and not _is_body_material(obj, poly):
            for li in loop_indices:
                co = vertices[loops[li].vertex_index].co
                uv_data[li].uv = ((co.x - island_cx) / (2.0 * radius) + 0.5, (co.y - island_cy) / (2.0 * radius) + 0.5)
            continue

        corners = [(vertices[loops[li].vertex_index].co.x, vertices[loops[li].vertex_index].co.y) for li in loop_indices]

        def wrap_angles(pivot_x, pivot_y):
            """Corner angles around the pivot mapped to u = angle/tau + 0.5 in 0..1; a face crossing the +-pi
            seam has its low-u corners lifted by +1 so the face stays continuous (the map wraps there).
            Corners sitting on the pivot itself (lathe poles) take the mean direction of the other corners."""
            raw = []
            for px, py in corners:
                dx = px - pivot_x
                dy = py - pivot_y
                raw.append(None if math.hypot(dx, dy) < 1e-4 else math.atan2(dy, dx) / math.tau + 0.5)
            finite = [u for u in raw if u is not None]
            if not finite:
                return [0.5] * len(corners), 0.0
            if max(finite) - min(finite) > 0.5:
                raw = [None if u is None else (u + 1.0 if u < 0.5 else u) for u in raw]
                finite = [u for u in raw if u is not None]
            mean = sum(finite) / len(finite)
            return [mean if u is None else u for u in raw], max(finite) - min(finite)

        us, span = wrap_angles(island_cx, island_cy)
        if span > 0.5:
            # The face straddles its island centroid (hidden contact faces of small hardware boxes, cell
            # bottom / top discs): project about the part axis instead.
            us, span = wrap_angles(0.0, 0.0)
        if span > 0.5:
            # Still spanning half the circle (a disc surrounding the part axis): pin a constant u.
            ax = sum(p[0] for p in corners) / len(corners)
            ay = sum(p[1] for p in corners) / len(corners)
            us = [math.atan2(ay, ax) / math.tau + 0.5] * len(corners)
        for li, u in zip(loop_indices, us):
            co = vertices[loops[li].vertex_index].co
            uv_data[li].uv = (u, co.z / height)


def project_box_uv_v7(obj, height, radius, center_x=-0.20, center_y=0.0):
    """Box projection for the boxy side separator; the horizontal end faces are centred on the plate so the
    painted hazard strip runs down the middle of the top / bottom faces too (instead of an off-centre slice)."""
    mesh = obj.data
    if not mesh.uv_layers:
        mesh.uv_layers.new(name="UVMap")
    uv_data = mesh.uv_layers.active.data
    loops = mesh.loops
    vertices = mesh.vertices
    for poly in mesh.polygons:
        nx, ny, nz = poly.normal
        for li in poly.loop_indices:
            co = vertices[loops[li].vertex_index].co
            if abs(nz) > 0.8:
                uv_data[li].uv = ((co.x - center_x) / (2.0 * radius) + 0.5, (co.y - center_y) / (2.0 * radius) + 0.5)
            elif abs(nx) >= abs(ny):
                uv_data[li].uv = (co.y / (2.0 * radius) + 0.5, co.z / height)
            else:
                uv_data[li].uv = (co.x / (2.0 * radius) + 0.5, co.z / height)


def _island_centroids(mesh):
    parent = list(range(len(mesh.vertices)))

    def find(a):
        while parent[a] != a:
            parent[a] = parent[parent[a]]
            a = parent[a]
        return a

    for edge in mesh.edges:
        a, b = find(edge.vertices[0]), find(edge.vertices[1])
        if a != b:
            parent[b] = a
    sums = {}
    for vertex in mesh.vertices:
        root = find(vertex.index)
        acc = sums.get(root)
        if acc is None:
            sums[root] = [vertex.co.x, vertex.co.y, 1]
        else:
            acc[0] += vertex.co.x
            acc[1] += vertex.co.y
            acc[2] += 1
    return {root: (sx / n, sy / n) for root, (sx, sy, n) in sums.items()}, find


def assign_inner_material(obj, inner_mat, part_id, eps=0.03):
    """Gives the inner floors / deflector faces their own dedicated inner map material.  Only faces whose
    island is centred on the part axis qualify (the radial inner map is laid out around the part axis)."""
    mesh = obj.data
    mesh.materials.append(inner_mat)
    slot = len(mesh.materials) - 1
    count = 0
    verts = mesh.vertices
    centroids, find = _island_centroids(mesh)
    for poly in mesh.polygons:
        if abs(poly.normal.z) <= 0.8:
            continue
        cx, cy = centroids[find(mesh.loops[poly.loop_indices[0]].vertex_index)]
        if abs(cx) > 0.02 or abs(cy) > 0.02:
            continue
        zc = sum(verts[v].co.z for v in poly.vertices) / len(poly.vertices)
        take = False
        if part_id == "tsp-battery-3m":
            take = (0.06 < zc < 0.22) or (1.05 < zc < 1.16)
        elif part_id == "tsp-hot-separator-3m":
            take = (0.06 < zc < 0.36) or (abs(zc - 0.70) < eps)
        if take:
            poly.material_index = slot
            count += 1
    return count


def join_group(objects, name, bevel):
    """Join a list of part objects; a single object skips the join op (it would only warn)."""
    if len(objects) == 1:
        obj = objects[0]
        bpy.ops.object.select_all(action="DESELECT")
        obj.select_set(True)
        bpy.context.view_layer.objects.active = obj
        bpy.ops.object.transform_apply(location=True, rotation=True, scale=True)
        obj.name = name
        obj.data.name = name
        if bevel > 0.0:
            mod = obj.modifiers.new("Bevel", "BEVEL")
            mod.width = bevel
            mod.segments = 2
            mod.limit_method = "ANGLE"
            mod.angle_limit = math.radians(40)
            bpy.ops.object.modifier_apply(modifier=mod.name)
        return obj
    return bp.join_objects(objects, name, bevel=bevel)


def fix_ngons(obj):
    """Triangulate n-gons (>4 verts) so the glTF exporter can emit TANGENT accessors (normal maps)."""
    bm = bmesh.new()
    bm.from_mesh(obj.data)
    ngons = [f for f in bm.faces if len(f.verts) > 4]
    if ngons:
        bmesh.ops.triangulate(bm, faces=ngons)
        bm.to_mesh(obj.data)
        obj.data.update()
    bm.free()
    return len(ngons)


def export_gltf(objects, gltf_path):
    bpy.ops.object.select_all(action="DESELECT")
    for obj in objects:
        obj.select_set(True)
    bpy.context.view_layer.objects.active = objects[0]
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


def tri_count(objects):
    deps = bpy.context.evaluated_depsgraph_get()
    total = 0
    for obj in objects:
        ev = obj.evaluated_get(deps)
        mesh = bpy.data.meshes.new_from_object(ev)
        mesh.calc_loop_triangles()
        total += len(mesh.loop_triangles)
        bpy.data.meshes.remove(mesh)
    return total


def decimated_copy(obj, ratio, name):
    dup = obj.copy()
    dup.data = obj.data.copy()
    dup.name = name
    bpy.context.collection.objects.link(dup)
    mod = dup.modifiers.new("LODDecimate", "DECIMATE")
    mod.decimate_type = "COLLAPSE"
    mod.ratio = ratio
    bpy.ops.object.select_all(action="DESELECT")
    dup.select_set(True)
    bpy.context.view_layer.objects.active = dup
    bpy.ops.object.modifier_apply(modifier=mod.name)
    return dup


def export_lods(part_id, body, accent, part_dir):
    stats = {}
    for tag, (body_ratio, accent_ratio) in LOD_RATIOS.items():
        b_copy = decimated_copy(body, body_ratio, f"{part_id}_body_{tag}")
        a_copy = decimated_copy(accent, accent_ratio, f"{part_id}_accent_{tag}")
        gltf_path = os.path.join(part_dir, f"{part_id}_{tag}.gltf")
        export_gltf([b_copy, a_copy], gltf_path)
        stats[tag] = tri_count([b_copy, a_copy])
        bpy.data.objects.remove(b_copy, do_unlink=True)
        bpy.data.objects.remove(a_copy, do_unlink=True)
    return stats


# ── parts ───────────────────────────────────────────────────────────────────────────────────────────────

ENGINE_EXIT_RADIUS = bp.ENGINE_EXIT_RADIUS
ENGINE_THROAT_RADIUS = bp.ENGINE_THROAT_RADIUS


def build_engine(body_mat, accent_mat):
    body, accent = [], []

    # ── single continuous revolved shell: top disc / rolled rim / chamber / injector collar / convergent /
    #    bell (with three baked regenerative-cooling manifold beads) / rounded exit lip / inner bell / inner cap
    prof = [
        (0.0, 2.40),
        (0.555, 2.40),
        (0.585, 2.372),
        (0.600, 2.352),
        (0.600, 2.300),
        (0.586, 2.278),
        (0.585, 2.005),
        (0.602, 1.980),
        (0.602, 1.930),
        (0.585, 1.905),
        (0.576, 1.790),
    ]
    z_a, z_b, r_a, r_b, conv_steps = 1.760, 1.560, 0.576, ENGINE_THROAT_RADIUS, 12
    for i in range(1, conv_steps + 1):
        t = i / conv_steps
        s = 0.5 - 0.5 * math.cos(math.pi * t)
        prof.append((r_a + (r_b - r_a) * s, z_a + (z_b - z_a) * t))

    def bead(z):
        out = 0.0
        for hz, hr, hw in ((1.10, 0.013, 0.030), (0.55, 0.013, 0.032), (0.24, 0.010, 0.026)):
            d = (z - hz) / hw
            if abs(d) < 1.0:
                out = max(out, hr * (0.5 + 0.5 * math.cos(math.pi * d)))
        return out

    bell_steps = 46
    for i in range(1, bell_steps + 1):
        z = 1.560 + (0.060 - 1.560) * i / bell_steps
        prof.append((bp.engine_bell_radius(z) + bead(z), z))
    # exit manifold lip (rounded, slightly proud of the nominal 1.20 exit radius)
    prof += [(1.205, 0.050), (1.206, 0.028), (1.196, 0.008), (1.180, 0.0), (1.168, 0.012), (1.162, 0.032)]
    for i in range(bell_steps, 0, -1):
        z = 1.560 + (0.060 - 1.560) * i / bell_steps
        prof.append((bp.engine_bell_radius(z) - 0.036, z))
    prof += [(0.372, 1.560), (0.360, 1.500), (0.0, 1.500)]
    body.append(revolve("engine_shell", prof, 96, body_mat))

    # ── injector flange bolt ring + collar bolt ring (small hardware, dark metal)
    for i in range(20):
        a = math.tau * i / 20
        p0 = (0.598 * math.cos(a), 0.598 * math.sin(a), 1.955)
        p1 = (0.624 * math.cos(a), 0.624 * math.sin(a), 1.955)
        accent.append(rod(f"engine_flange_bolt_{i}", p0, p1, 0.021, accent_mat, vertices=10))

    # ── twin turbopump casings hugging the chamber (revolved casings with domed tops, flanges, clamp bands)
    pump_prof = [(0.0, 1.775), (0.165, 1.775), (0.205, 1.790), (0.205, 1.838), (0.186, 1.852), (0.186, 2.090),
                 (0.200, 2.104), (0.200, 2.148), (0.186, 2.162), (0.186, 2.300)]
    for i in range(1, 7):
        ang = (i / 6.0) * (math.pi / 2.0)
        pump_prof.append((0.186 * math.cos(ang), 2.300 + 0.080 * math.sin(ang)))
    pump_prof.append((0.0, 2.380))
    for side in (-1, 1):
        accent.append(revolve(f"engine_pump_{side}", pump_prof, 40, accent_mat, loc=(side * 0.800, 0.0, 0.0)))
        # inlet elbow stub on the pump outer shoulder
        accent.append(disc(f"engine_pump_boss_{side}", 0.095, 0.0, 0.060, 0.02, 20, accent_mat,
                           loc=(side * 0.945, 0.0, 2.19), rot=(0.0, math.radians(90), 0.0)))
        # discharge duct down to the injector dome, with end collars
        accent.append(rod(f"engine_duct_{side}", (side * 0.715, 0.0, 1.870), (side * 0.560, 0.0, 1.700), 0.070, accent_mat, vertices=24))
        accent.append(rod(f"engine_duct_collar_a_{side}", (side * 0.735, 0.0, 1.888), (side * 0.705, 0.0, 1.860), 0.086, accent_mat, vertices=20))
        accent.append(rod(f"engine_duct_collar_b_{side}", (side * 0.585, 0.0, 1.725), (side * 0.555, 0.0, 1.695), 0.082, accent_mat, vertices=20))
        # pump mounting saddle between casing and chamber wall
        accent.append(rbox(f"engine_pump_saddle_{side}", (0.10, 0.17, 0.07), (side * 0.685, 0.0, 2.27), mat=accent_mat, bevel=0.02, segments=2))

    return body, accent


def build_tank(body_mat, accent_mat):
    body, accent = [], []
    pipe_mat = bp.make_pipe_material()

    # smooth constant-radius barrel (1.50) with chamfered ends and two subtle rolled rim beads
    prof = [
        (0.0, 0.0), (1.462, 0.0), (1.50, 0.02),
        (1.50, 0.085), (1.505, 0.100), (1.505, 0.128), (1.50, 0.143),
        (1.50, 5.857), (1.505, 5.872), (1.505, 5.900), (1.50, 5.915),
        (1.50, 5.980), (1.462, 6.0), (0.0, 6.0),
    ]
    body.append(revolve("tank_barrel", prof, 96, body_mat))

    # intertank: two machined frame bands + 64 closely spaced stringers (z = 2.72 .. 3.28)
    for zc in (2.69, 3.31):
        body.append(ring(f"tank_intertank_frame_{zc}", 1.488, 1.517, zc - 0.032, zc + 0.032, 0.014, 96, body_mat))
    for i in range(64):
        a = math.tau * (i + 0.5) / 64.0
        body.append(rbox(f"tank_intertank_rib_{i}", (0.042, 0.052, 0.556),
                         (1.504 * math.cos(a), 1.504 * math.sin(a), 3.0), (0.0, 0.0, a), body_mat, bevel=0.010, segments=2))

    # external downcomer: one revolved pipe with integrated flange bumps and ellipsoidal end domes
    r_tube = 0.165
    bump_list = [(1.05, 0.090, 0.215), (2.05, 0.090, 0.215), (2.80, 0.050, 0.190), (3.20, 0.050, 0.190),
                 (3.95, 0.090, 0.215), (4.95, 0.090, 0.215)]
    down = []
    for i in range(0, 7):
        ang = (i / 6.0) * (math.pi / 2.0)
        down.append((r_tube * math.sin(ang), 0.640 - 0.140 * math.cos(ang)))
    z_cur = 0.640
    for zc, bw, br in bump_list:
        down.append((r_tube, zc - bw * 0.5 - 0.008))
        down.append((br, zc - bw * 0.5))
        down.append((br, zc + bw * 0.5))
        down.append((r_tube, zc + bw * 0.5 + 0.008))
    down.append((r_tube, 5.360))
    for i in range(1, 7):
        ang = (i / 6.0) * (math.pi / 2.0)
        down.append((r_tube * math.cos(ang), 5.360 + 0.140 * math.sin(ang)))
    accent.append(revolve("tank_downcomer", down, 48, pipe_mat, loc=(1.425, 0.0, 0.0)))

    # downcomer clamps: ring band around the pipe + rounded stand-off block into the barrel
    for zc in (1.45, 2.35, 3.65, 4.55, 5.15):
        accent.append(ring(f"tank_clamp_band_{zc}", 0.168, 0.203, zc - 0.040, zc + 0.040, 0.012, 40, accent_mat, loc=(1.425, 0.0, 0.0)))
        accent.append(rbox(f"tank_clamp_block_{zc}", (0.24, 0.30, 0.085), (1.392, 0.0, zc), mat=accent_mat, bevel=0.025, segments=3))

    # two round service hatches on the top bulkhead (bolted lids)
    for i, y in enumerate((-0.58, 0.58)):
        accent += [
            ring(f"tank_hatch_rim_{i}", 0.095, 0.140, 5.985, 6.012, 0.008, 40, accent_mat, loc=(0.0, y, 0.0)),
            disc(f"tank_hatch_lid_{i}", 0.098, 5.985, 6.020, 0.010, 40, accent_mat, loc=(0.0, y, 0.0)),
        ]
        accent += bolt_circle(f"tank_hatch_bolt_{i}", (0.0, y, 6.012), (1, 0, 0), (0, 1, 0), (0, 0, 1), 0.118, 8, 0.011, 0.014, accent_mat, seg=8)

    return body, accent


def build_nose(body_mat, accent_mat):
    body, accent = [], []

    prof = [(0.0, 0.0), (1.462, 0.0), (1.50, 0.018), (1.50, 0.180)]
    steps = 46
    for i in range(1, steps + 1):
        z = bp.NOSE_SKIRT_TOP + (bp.NOSE_HEIGHT - bp.NOSE_SKIRT_TOP) * i / steps
        r = bp.nose_radius_at(z)
        prof.append((0.0 if i == steps else max(r, 0.0), z))
    body.append(revolve("nose_cone", prof, 96, body_mat))

    # separation band at the skirt (rolled ring proud of the ogive)
    accent.append(ring("nose_separation_band", 1.470, 1.511, 0.190, 0.238, 0.012, 96, accent_mat))

    # four recessed access hatches with raised rims on the lower fairing
    hatch_z = 0.460
    hatch_r = bp.nose_radius_at(hatch_z) - 0.006
    for i in range(4):
        a = math.tau * i / 4.0
        loc, rot = radial(hatch_r, a, hatch_z)
        accent.append(ring(f"nose_access_rim_{i}", 0.088, 0.124, 0.0, 0.030, 0.008, 32, accent_mat, loc=loc, rot=rot))
        accent.append(disc(f"nose_access_lid_{i}", 0.090, -0.010, 0.018, 0.008, 32, accent_mat, loc=loc, rot=rot))

    # metallic thermal tip cap hugging the last 0.32 m of the ogive
    tip_z = 3.280
    tip = [(0.0, tip_z), (bp.nose_radius_at(tip_z) - 0.004, tip_z), (bp.nose_radius_at(tip_z) + 0.008, tip_z + 0.022)]
    tip_steps = 14
    for i in range(1, tip_steps + 1):
        z = tip_z + ((bp.NOSE_HEIGHT - tip_z) * i / tip_steps)
        r = 0.0 if i == tip_steps else bp.nose_radius_at(z) + 0.008
        tip.append((r, z))
    accent.append(revolve("nose_tip_cap", tip, 64, accent_mat))

    return body, accent


def build_control(body_mat, accent_mat):
    body, accent = [], []

    prof = [
        (0.0, 0.0), (1.440, 0.0), (1.480, 0.015), (1.480, 0.085),
        (1.486, 0.100), (1.486, 0.132), (1.480, 0.146),
        (1.480, 1.054), (1.486, 1.068), (1.486, 1.100), (1.480, 1.114),
        (1.480, 1.185), (1.440, 1.20), (0.0, 1.20),
    ]
    body.append(revolve("control_body", prof, 96, body_mat))

    # ── four RCS thruster pods with rounded covers and twin bell nozzles
    for i in range(4):
        a = math.tau * (i + 0.5) / 4.0
        ca, sa = math.cos(a), math.sin(a)
        accent.append(rbox(f"control_rcs_pod_{i}", (0.24, 0.34, 0.44), (1.360 * ca, 1.360 * sa, 0.60), (0.0, 0.0, a), accent_mat, bevel=0.050, segments=4))
        # pod face plate + bolts
        accent.append(rbox(f"control_rcs_plate_{i}", (0.030, 0.25, 0.34), (1.483 * ca, 1.483 * sa, 0.60), (0.0, 0.0, a), accent_mat, bevel=0.012, segments=2))
        nozzle_prof = [(0.030, 0.0), (0.052, 0.0), (0.072, 0.030), (0.086, 0.054), (0.074, 0.056), (0.058, 0.032), (0.040, 0.010), (0.030, 0.0)]
        for k, dz in enumerate((-0.105, 0.105)):
            loc, rot = radial(1.490, a, 0.60 + dz)
            accent.append(revolve(f"control_rcs_nozzle_{i}_{k}", nozzle_prof, 24, accent_mat, closed=True, loc=loc, rot=rot))

    # ── forward hatch on the -Y face: coaming ring, domed door, bolt circle, hinge block
    a_h = -math.pi / 2.0
    c_h = (0.0, -1.462, 0.60)
    accent.append(ring("control_hatch_ring", 0.300, 0.358, 0.0, 0.045, 0.014, 64, accent_mat, loc=c_h, rot=(0.0, math.radians(90), a_h)))
    door = [(0.0, 0.045), (0.16, 0.042), (0.28, 0.030), (0.305, 0.012), (0.305, 0.0), (0.0, 0.0)]
    accent.append(revolve("control_hatch_door", door, 64, accent_mat, loc=c_h, rot=(0.0, math.radians(90), a_h)))
    accent += bolt_circle("control_hatch_bolt", (0.0, -1.500, 0.60), (1, 0, 0), (0, 0, 1), (0, -1, 0), 0.330, 10, 0.014, 0.018, accent_mat, seg=10)
    accent.append(rbox("control_hatch_hinge", (0.080, 0.050, 0.17), (0.345, -1.484, 0.60), mat=accent_mat, bevel=0.02, segments=3))
    accent.append(rod("control_hatch_pin", (0.345, -1.484, 0.49), (0.345, -1.484, 0.71), 0.020, accent_mat, vertices=12))

    # ── two viewports above the hatch (rim ring + inset glass)
    for side in (-1, 1):
        a = -math.pi / 2.0 + side * math.radians(38.0)
        loc, rot = radial(1.474, a, 0.905)
        accent.append(ring(f"control_viewport_rim_{side}", 0.070, 0.118, 0.0, 0.036, 0.010, 32, accent_mat, loc=loc, rot=rot))
        accent.append(disc(f"control_viewport_glass_{side}", 0.073, -0.006, 0.022, 0.008, 32, accent_mat, loc=loc, rot=rot))

    # ── top docking collar ring
    accent.append(ring("control_collar", 0.505, 0.575, 1.130, 1.192, 0.020, 64, accent_mat))
    accent += bolt_circle("control_collar_bolt", (0.0, 0.0, 1.192), (1, 0, 0), (0, 1, 0), (0, 0, 1), 0.540, 12, 0.014, 0.016, accent_mat, seg=10)

    return body, accent


def build_battery(body_mat, accent_mat):
    body, accent = [], []
    copper = bp.make_copper_material()

    # base tray: outer skirt -> rolled rim -> inner lip -> recessed service deck floor (z = 0.14)
    tray = [(0.0, 0.0), (1.462, 0.0), (1.50, 0.018), (1.50, 0.122), (1.494, 0.143), (1.472, 0.155),
            (1.448, 0.155), (1.432, 0.142), (0.0, 0.140)]
    body.append(revolve("battery_tray", tray, 96, body_mat))

    # top outer shroud ring with rounded rim
    body.append(ring("battery_top_shroud", 1.432, 1.50, 1.130, 1.20, 0.022, 96, body_mat))

    # ── 8 individual cells: revolved sleeve with crimped top/bottom edges, dark cap, terminal, bus bar
    cell_prof = [
        (0.0, 0.130), (0.318, 0.130), (0.336, 0.148), (0.336, 0.205), (0.340, 0.216), (0.340, 0.262), (0.336, 0.272),
        (0.333, 0.310), (0.333, 0.890),
        (0.340, 0.902), (0.340, 0.952), (0.336, 0.962),
        (0.336, 0.992), (0.320, 1.008), (0.306, 1.020), (0.320, 1.036), (0.326, 1.058), (0.312, 1.080), (0.0, 1.080),
    ]
    cap_prof = [(0.0, 1.074), (0.304, 1.074), (0.306, 1.086), (0.292, 1.100), (0.205, 1.106), (0.0, 1.106)]
    base_prof = [(0.0, 1.098), (0.165, 1.098), (0.165, 1.113), (0.142, 1.126), (0.0, 1.126)]
    term_prof = [(0.0, 1.120), (0.088, 1.120), (0.088, 1.148), (0.076, 1.168), (0.050, 1.184), (0.0, 1.184)]
    clamp_prof = [(0.0, 1.176), (0.070, 1.176), (0.074, 1.186), (0.074, 1.204), (0.062, 1.212), (0.0, 1.212)]

    for i in range(8):
        a = math.tau * (i + 0.5) / 8.0
        cx, cy = 1.02 * math.cos(a), 1.02 * math.sin(a)
        body.append(revolve(f"battery_cell_{i}", cell_prof, 48, body_mat, loc=(cx, cy, 0.0)))
        accent.append(revolve(f"battery_cell_cap_{i}", cap_prof, 40, accent_mat, loc=(cx, cy, 0.0)))
        accent.append(revolve(f"battery_terminal_base_{i}", base_prof, 24, accent_mat, loc=(cx, cy, 0.0)))
        accent.append(revolve(f"battery_terminal_{i}", term_prof, 20, copper, loc=(cx, cy, 0.0)))
        # copper bus bar from the hub shoulder to the cell terminal, with a clamp cap on the post
        accent.append(rbox(f"battery_bus_{i}", (0.560, 0.060, 0.028), (0.760 * math.cos(a), 0.760 * math.sin(a), 1.190), (0.0, 0.0, a), copper, bevel=0.007, segments=2))
        accent.append(revolve(f"battery_bus_clamp_{i}", clamp_prof, 16, copper, loc=(cx, cy, 0.0)))

    # central electrical hub: barrel with rounded shoulder; flat top (r = 0.50) carries the battery emblem cap
    hub = [(0.0, 0.140), (0.510, 0.140), (0.560, 0.172), (0.560, 1.100), (0.548, 1.140), (0.520, 1.176), (0.500, 1.196), (0.480, 1.200), (0.0, 1.200)]
    body.append(revolve("battery_hub", hub, 96, body_mat))
    accent.append(ring("battery_hub_band", 0.556, 0.572, 0.300, 0.360, 0.008, 64, accent_mat))

    # outer tie cage: 8 capsule posts + upper / lower clamp hoops
    post_prof = [(0.0, 0.150), (0.028, 0.156), (0.042, 0.176), (0.042, 1.104), (0.028, 1.124), (0.0, 1.130)]
    for i in range(8):
        a = math.tau * i / 8.0
        accent.append(revolve(f"battery_post_{i}", post_prof, 14, accent_mat, loc=(1.440 * math.cos(a), 1.440 * math.sin(a), 0.0)))
    accent.append(ring("battery_cage_top", 1.418, 1.470, 1.058, 1.100, 0.012, 64, accent_mat))
    accent.append(ring("battery_cage_bottom", 1.418, 1.470, 0.160, 0.202, 0.012, 64, accent_mat))

    return body, accent


def _stepped_disc_profile(r, zc, t, web_t, rim_w=0.06):
    """Solid flywheel disc cross-section: thick outer rim, recessed thin web on both faces (both poles)."""
    tw = web_t * 0.5
    th = t * 0.5
    r_web = r * 0.70
    return [
        (0.0, zc - tw), (r_web, zc - tw), (r_web + 0.035, zc - th), (r - rim_w, zc - th),
        (r, zc - th + 0.02), (r, zc + th - 0.02), (r - rim_w, zc + th), (r_web + 0.035, zc + th),
        (r_web, zc + tw), (0.0, zc + tw),
    ]


def build_reactionwheel(body_mat, accent_mat):
    body, accent = [], []
    steel = bp.make_steel_material()

    # closed-side drum shell (thick annular tube, open top/bottom): rolled rim beads at both ends
    shell = [
        (1.340, 0.0), (1.468, 0.0), (1.50, 0.015), (1.50, 0.062), (1.505, 0.074), (1.505, 0.098), (1.50, 0.110),
        (1.50, 1.090), (1.505, 1.102), (1.505, 1.126), (1.50, 1.138), (1.50, 1.185), (1.468, 1.20), (1.340, 1.20),
    ]
    body.append(revolve("reactionwheel_shell", shell, 96, body_mat, closed=True))

    # exterior hardware: three clamp hoops, six structural ribs, four drive boxes
    for zc in (0.20, 0.60, 1.00):
        body.append(ring(f"reactionwheel_hoop_{zc}", 1.480, 1.514, zc - 0.032, zc + 0.032, 0.012, 96, body_mat))
    for i in range(6):
        a = math.tau * i / 6.0
        body.append(rbox(f"reactionwheel_rib_{i}", (0.090, 0.115, 0.840), (1.455 * math.cos(a), 1.455 * math.sin(a), 0.60), (0.0, 0.0, a), body_mat, bevel=0.018, segments=3))
    for i in range(4):
        a = math.tau * (i + 0.5) / 4.0
        accent.append(rbox(f"reactionwheel_drive_{i}", (0.105, 0.300, 0.200), (1.468 * math.cos(a), 1.468 * math.sin(a), 0.60), (0.0, 0.0, a), accent_mat, bevel=0.035, segments=4))
        loc, rot = radial(1.505, a, 0.60)
        accent.append(disc(f"reactionwheel_drive_conn_{i}", 0.040, 0.0, 0.030, 0.010, 16, accent_mat, loc=loc, rot=rot))

    # ── 3-axis gyroscope assembly ──
    # bottom spider bracket that carries the Z-disc bearing hub (4 spokes to the inner bore wall)
    accent.append(revolve("reactionwheel_bottom_hub", [(0.0, 0.0), (0.250, 0.0), (0.280, 0.024), (0.280, 0.090), (0.245, 0.128), (0.120, 0.158), (0.0, 0.164)], 48, accent_mat))
    for i in range(4):
        a = math.tau * (i + 0.5) / 4.0
        accent.append(rbox(f"reactionwheel_spider_{i}", (1.130, 0.070, 0.046), (0.720 * math.cos(a), 0.720 * math.sin(a), 0.052), (0.0, 0.0, a), accent_mat, bevel=0.012, segments=2))

    # Disc Z (horizontal, axis Z)
    accent.append(revolve("reactionwheel_disc_z", _stepped_disc_profile(0.950, 0.210, 0.120, 0.064), 72, steel))
    accent.append(revolve("reactionwheel_disc_z_hub", [(0.0, 0.150), (0.220, 0.150), (0.236, 0.166), (0.236, 0.240), (0.210, 0.262), (0.140, 0.276), (0.0, 0.276)], 40, accent_mat))
    accent.append(ring("reactionwheel_disc_z_ring", 0.405, 0.460, 0.242, 0.270, 0.008, 64, accent_mat))

    # Disc X (vertical, axis X at x = -0.25, z = 0.74)
    accent.append(revolve("reactionwheel_disc_x", _stepped_disc_profile(0.460, 0.0, 0.130, 0.070), 64, steel, loc=(-0.250, 0.0, 0.740), rot=(0.0, math.radians(90), 0.0)))
    accent.append(disc("reactionwheel_disc_x_hub", 0.135, -0.100, 0.100, 0.020, 32, accent_mat, loc=(-0.250, 0.0, 0.740), rot=(0.0, math.radians(90), 0.0)))
    accent.append(ring("reactionwheel_disc_x_ring", 0.285, 0.320, 0.070, 0.092, 0.006, 48, accent_mat, loc=(-0.250, 0.0, 0.740), rot=(0.0, math.radians(90), 0.0)))
    accent.append(rod("reactionwheel_disc_x_axle", (-1.340, 0.0, 0.740), (-0.330, 0.0, 0.740), 0.050, accent_mat, vertices=20))
    accent.append(ring("reactionwheel_disc_x_bearing", 0.050, 0.120, 0.0, 0.045, 0.012, 32, accent_mat, loc=(-1.300, 0.0, 0.740), rot=(0.0, math.radians(90), 0.0)))

    # Disc Y (vertical, axis Y at x = +0.30, z = 0.72); axle spans wall to wall
    accent.append(revolve("reactionwheel_disc_y", _stepped_disc_profile(0.420, 0.0, 0.120, 0.066), 64, steel, loc=(0.300, 0.0, 0.720), rot=(math.radians(90), 0.0, 0.0)))
    accent.append(disc("reactionwheel_disc_y_hub", 0.125, -0.090, 0.090, 0.020, 32, accent_mat, loc=(0.300, 0.0, 0.720), rot=(math.radians(90), 0.0, 0.0)))
    accent.append(ring("reactionwheel_disc_y_ring", 0.255, 0.288, 0.064, 0.086, 0.006, 48, accent_mat, loc=(0.300, 0.0, 0.720), rot=(math.radians(90), 0.0, 0.0)))
    accent.append(rod("reactionwheel_disc_y_axle", (0.300, -1.340, 0.720), (0.300, 1.340, 0.720), 0.046, accent_mat, vertices=20))
    for sgn in (-1, 1):
        accent.append(ring(f"reactionwheel_disc_y_bearing_{sgn}", 0.046, 0.110, 0.0, 0.045, 0.012, 32, accent_mat, loc=(0.300, sgn * 1.300, 0.720), rot=(math.radians(90) * (1 if sgn > 0 else -1), 0.0, 0.0)))

    # top bearing hub on the open end
    accent.append(revolve("reactionwheel_cap_hub_top", [(0.0, 1.128), (0.160, 1.128), (0.220, 1.150), (0.220, 1.180), (0.190, 1.200), (0.120, 1.205), (0.0, 1.205)], 48, accent_mat))

    return body, accent


def build_separator(body_mat, accent_mat):
    body, accent = [], []

    prof = [
        (1.240, 0.015), (1.256, 0.0), (1.462, 0.0), (1.492, 0.012), (1.50, 0.032), (1.50, 0.095), (1.488, 0.116),
        (1.436, 0.136), (1.388, 0.170), (1.366, 0.202), (1.360, 0.224), (1.360, 0.276), (1.366, 0.298),
        (1.388, 0.330), (1.436, 0.364), (1.488, 0.384), (1.50, 0.405), (1.50, 0.468), (1.492, 0.488),
        (1.462, 0.50), (1.256, 0.50), (1.240, 0.485),
    ]
    body.append(revolve("separator_ring", prof, 96, body_mat, closed=True))

    # dark clamp band seated in the waist recess + two split-line rings
    accent.append(ring("separator_clamp_band", 1.350, 1.403, 0.210, 0.290, 0.012, 96, accent_mat))
    accent.append(ring("separator_split_bottom", 1.352, 1.398, 0.186, 0.204, 0.006, 96, accent_mat))
    accent.append(ring("separator_split_top", 1.352, 1.398, 0.296, 0.314, 0.006, 96, accent_mat))

    # 8 explosive-bolt canisters straddling the waist, each with a detonator cap on the outer face
    for i in range(8):
        a = math.tau * (i + 0.5) / 8.0
        accent.append(rbox(f"separator_bolt_canister_{i}", (0.115, 0.155, 0.150), (1.404 * math.cos(a), 1.404 * math.sin(a), 0.250), (0.0, 0.0, a), accent_mat, bevel=0.024, segments=3))
        loc, rot = radial(1.452, a, 0.250)
        accent.append(disc(f"separator_bolt_cap_{i}", 0.036, 0.0, 0.046, 0.010, 12, accent_mat, loc=loc, rot=rot))

    # 4 push-off spring housings with piston rods
    for i in range(4):
        a = math.tau * i / 4.0
        loc, rot = radial(1.378, a, 0.350)
        accent.append(disc(f"separator_push_spring_{i}", 0.052, 0.0, 0.086, 0.012, 18, accent_mat, loc=loc, rot=rot))
        accent.append(rod(f"separator_push_piston_{i}", ((1.378 + 0.080) * math.cos(a), (1.378 + 0.080) * math.sin(a), 0.350), ((1.378 + 0.118) * math.cos(a), (1.378 + 0.118) * math.sin(a), 0.350), 0.026, accent_mat, vertices=14))

    # 8 inner guide lugs on the bore face
    for i in range(8):
        a = math.tau * i / 8.0
        accent.append(rbox(f"separator_guide_lug_{i}", (0.062, 0.110, 0.200), (1.232 * math.cos(a), 1.232 * math.sin(a), 0.250), (0.0, 0.0, a), accent_mat, bevel=0.016, segments=2))

    return body, accent


def build_hot_separator(body_mat, accent_mat):
    body, accent = [], []

    bottom = [(1.285, 0.0), (1.462, 0.0), (1.50, 0.022), (1.50, 0.074), (1.486, 0.097), (1.452, 0.10),
              (1.312, 0.10), (1.285, 0.084)]
    body.append(revolve("hot_separator_frame_bottom", bottom, 96, body_mat, closed=True))
    top = [(1.285, 0.70), (1.312, 0.70), (1.452, 0.70), (1.486, 0.703), (1.50, 0.726), (1.50, 0.778),
           (1.462, 0.80), (1.285, 0.80)]
    body.append(revolve("hot_separator_frame_top", top, 96, body_mat, closed=True))

    # 8 vertical lattice posts (rounded rectangular bars) between the frames
    for i in range(8):
        a = math.tau * i / 8.0
        body.append(rbox(f"hot_separator_post_{i}", (0.105, 0.082, 0.580), (1.412 * math.cos(a), 1.412 * math.sin(a), 0.400), (0.0, 0.0, a), body_mat, bevel=0.016, segments=2))

    # 16 bays x 2 diagonals with ball-joint nodes (Soyuz open-lattice interstage)
    brace_r = 1.405
    for i in range(16):
        a = math.tau * i / 16.0
        for z in (0.108, 0.692):
            accent.append(sphere(f"hot_separator_joint_{i}_{z}", 0.028, (brace_r * math.cos(a), brace_r * math.sin(a), z), accent_mat, segments=10, ring_count=5))
        a2 = math.tau * (i + 1) / 16.0
        p1l = (brace_r * math.cos(a), brace_r * math.sin(a), 0.108)
        p1h = (brace_r * math.cos(a), brace_r * math.sin(a), 0.692)
        p2l = (brace_r * math.cos(a2), brace_r * math.sin(a2), 0.108)
        p2h = (brace_r * math.cos(a2), brace_r * math.sin(a2), 0.692)
        accent.append(rod(f"hot_separator_brace_a_{i}", p1l, p2h, 0.0155, accent_mat, vertices=10))
        accent.append(rod(f"hot_separator_brace_b_{i}", p2l, p1h, 0.0155, accent_mat, vertices=10))

    # dished ablative deflector shield: flat back at z = 0.10, dish rising to z = 0.30 at the centre
    defl = [(0.0, 0.10), (1.272, 0.10), (1.30, 0.108)]
    dish_steps = 12
    for i in range(1, dish_steps + 1):
        t = i / dish_steps
        r = 1.30 * (1.0 - t)
        z = 0.112 + 0.190 * (t ** 1.55)
        defl.append((0.0 if i == dish_steps else r, z))
    body.append(revolve("hot_separator_deflector", defl, 96, body_mat))

    return body, accent


def build_side_separator(body_mat, accent_mat):
    body, accent = [], []
    steel = bp.make_steel_material()
    copper = bp.make_copper_material()

    plate_x = -0.20
    # rounded pill plate (0.16 x 0.34 x 0.90): inner face touches the tank barrel
    body.append(rbox("side_separator_plate", (0.16, 0.34, 0.90), (plate_x, 0.0, 0.45), mat=body_mat, bevel=0.045, segments=4))

    # two circular separation ports on the outward (+X) face: coaming ring, recessed cover, copper core
    for z in (0.30, 0.60):
        accent.append(ring(f"side_separator_port_ring_{z}", 0.058, 0.100, 0.0, 0.040, 0.010, 40, accent_mat, loc=(-0.120, 0.0, z), rot=(0.0, math.radians(90), 0.0)))
        accent.append(disc(f"side_separator_port_cover_{z}", 0.060, -0.010, 0.014, 0.006, 40, accent_mat, loc=(-0.120, 0.0, z), rot=(0.0, math.radians(90), 0.0)))
        core = [(0.0, 0.0), (0.044, 0.0), (0.044, 0.026), (0.034, 0.046), (0.022, 0.054), (0.0, 0.054)]
        accent.append(revolve(f"side_separator_port_core_{z}", core, 28, copper, loc=(-0.128, 0.0, z), rot=(0.0, math.radians(90), 0.0)))
        accent += bolt_circle(f"side_separator_port_bolt_{z}", (-0.118, 0.0, z), (0, 1, 0), (0, 0, 1), (1, 0, 0), 0.082, 4, 0.010, 0.016, accent_mat, phase=math.pi / 4, seg=8)

    # four diagonal struts (steel rods with ball joints) ending in rounded attachment pads
    for sy in (-1, 1):
        for sz, z_plate, z_pad in ((1, 0.64, 0.74), (-1, 0.26, 0.16)):
            start = (-0.135, 0.10 * sy, z_plate)
            end = (0.200, 0.105 * sy, z_pad)
            accent.append(rod(f"side_separator_strut_{sy}_{sz}", start, end, 0.018, steel, vertices=16))
            accent.append(sphere(f"side_separator_ball_a_{sy}_{sz}", 0.030, start, steel, segments=14, ring_count=8))
            accent.append(sphere(f"side_separator_ball_b_{sy}_{sz}", 0.030, end, steel, segments=14, ring_count=8))
            accent.append(rbox(f"side_separator_pad_{sy}_{sz}", (0.075, 0.145, 0.115), (0.232, 0.105 * sy, z_pad), mat=accent_mat, bevel=0.022, segments=3))
            for dz in (-0.038, 0.038):
                accent.append(rod(f"side_separator_pad_bolt_{sy}_{sz}_{dz}", (0.266, 0.105 * sy, z_pad + dz), (0.290, 0.105 * sy, z_pad + dz), 0.017, accent_mat, vertices=10))

    return body, accent


BUILDERS = {
    "tsp-engine-3m": build_engine,
    "tsp-tank-3m": build_tank,
    "tsp-control-3m": build_control,
    "tsp-nose-3m": build_nose,
    "tsp-battery-3m": build_battery,
    "tsp-reactionwheel-3m": build_reactionwheel,
    "tsp-separator-3m": build_separator,
    "tsp-hot-separator-3m": build_hot_separator,
    "tsp-side-separator-3m": build_side_separator,
}


# ── build / export one part ─────────────────────────────────────────────────────────────────────────────


def build_one(part_id, out_dir, lods=True):
    sc = get_work_scene()
    clear_scene_objects(sc)
    height, radius = bp.UV_BOUNDS[part_id]
    work = os.path.join(out_dir, "_work", part_id)
    paths = build_textures_v7(work, part_id, SEEDS[part_id])

    accent_mat = bp.make_accent_material()
    body_mat = bp.make_body_material(part_id, paths)
    cap_mat = bp.make_cap_material(part_id, paths) if part_id in CAP_PARTS else None
    inner_mat = bp.build_pbr_material(f"{part_id}_inner", paths["inner_albedo"], paths["inner_normal"], paths["inner_orm"]) if part_id in INNER_PARTS else None

    body_list, accent_list = BUILDERS[part_id](body_mat, accent_mat)

    body = join_group(body_list, f"{part_id}_body", bevel=JOIN_BEVEL_BODY)
    accent = join_group(accent_list, f"{part_id}_accent", bevel=JOIN_BEVEL_ACCENT)
    ng1, ng2 = fix_ngons(body), fix_ngons(accent)
    msg = [f"JOINED {part_id}: body {len(body.data.polygons)} polys, accent {len(accent.data.polygons)} polys (ngons fixed {ng1}/{ng2})"]

    if cap_mat is not None:
        n_cap = bp.assign_cap_material(body, cap_mat, height)
        msg.append(f"CAPS {part_id}: {n_cap} faces -> cap texture")
    if inner_mat is not None:
        n_inner = assign_inner_material(body, inner_mat, part_id)
        msg.append(f"INNER {part_id}: {n_inner} faces -> inner texture")

    if part_id == "tsp-side-separator-3m":
        project_box_uv_v7(body, height, radius)
    else:
        project_body_uv_v7(body, height, radius)
    bp.smart_uv(accent)
    bp.smooth_by_angle(body)
    bp.smooth_by_angle(accent)

    part_dir = os.path.join(out_dir, part_id)
    os.makedirs(part_dir, exist_ok=True)
    gltf_path = os.path.join(part_dir, f"{part_id}.gltf")
    export_gltf([body, accent], gltf_path)
    msg.append(f"EXPORTED {part_id}: {gltf_path} tris={tri_count([body, accent])}")

    if lods:
        stats = export_lods(part_id, body, accent, part_dir)
        msg.append("LOD " + part_id + ": " + ", ".join(f"{k}={v}" for k, v in stats.items()))

    print(" | ".join(msg))
    return body, accent, part_dir


def run(out_dir, parts=None, lods=True):
    out_dir = os.path.abspath(out_dir)
    os.makedirs(out_dir, exist_ok=True)
    results = []
    for part_id in (parts or list(BUILDERS.keys())):
        results.append(build_one(part_id, out_dir, lods=lods))
    return results


def main():
    """Headless entry:  blender --background --factory-startup --python tools/blender/optimize_parts.py -- <out_dir>"""
    argv = sys.argv[sys.argv.index("--") + 1:] if "--" in sys.argv else []
    if not argv:
        raise SystemExit("usage: blender --background --factory-startup --python optimize_parts.py -- <out_dir>")
    out_dir = os.path.abspath(argv[0])
    os.makedirs(out_dir, exist_ok=True)
    for part_id in BUILDERS:
        bp.reset_scene()  # fresh empty data per part (also keeps material / image names clean)
        build_one(part_id, out_dir, lods=True)
    work = os.path.join(out_dir, "_work")
    if os.path.isdir(work):
        import shutil

        shutil.rmtree(work, ignore_errors=True)


if __name__ == "__main__":
    main()