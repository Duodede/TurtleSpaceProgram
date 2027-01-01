"""Shared helpers for the TSP turtle-astronaut character build (run inside Blender via blender-mcp).

All geometry is authored procedurally with bpy/bmesh in metres (+Z up, character faces -Y).
The master entry point is build_character.py; this module only holds generic mesh / material helpers.
"""
import bpy
import bmesh
import math
from mathutils import Vector, Matrix, Euler, Quaternion
from math import pi, sin, cos, sqrt, radians, atan2, acos

ROOT = r"D:\GameDevelopment\ProjectTurtle"
COL_NAME = "TSP_TurtleAstronaut"
TAG = "ts_"


# ----------------------------------------------------------------------------- scene / collection
def get_collection():
    col = bpy.data.collections.get(COL_NAME)
    if col is None:
        col = bpy.data.collections.new(COL_NAME)
        bpy.context.scene.collection.children.link(col)
    return col


def reset_character():
    """Remove every object that belongs to the character collection (never touches the user's objects)."""
    col = get_collection()
    for ob in list(col.objects):
        data = ob.data
        bpy.data.objects.remove(ob, do_unlink=True)
        if data is not None and data.users == 0:
            if isinstance(data, bpy.types.Mesh):
                bpy.data.meshes.remove(data)
            elif isinstance(data, bpy.types.Armature):
                bpy.data.armatures.remove(data)
    return col


# ----------------------------------------------------------------------------- materials
def _srgb_to_linear(c):
    return c / 12.92 if c <= 0.04045 else ((c + 0.055) / 1.055) ** 2.4


def hexcol(h, a=1.0):
    h = h.lstrip('#')
    return tuple(_srgb_to_linear(int(h[i:i + 2], 16) / 255.0) for i in (0, 2, 4)) + (a,)


def get_mat(name, color, rough=0.5, metal=0.0, alpha=1.0, transmission=0.0, coat=0.0,
            emission=None, emission_strength=0.0, ior=1.45, coat_rough=0.1):
    """Create (or fetch) a clean Principled BSDF material. Name gets a TS_ prefix."""
    full = "TS_" + name
    m = bpy.data.materials.get(full)
    if m is not None:
        return m
    m = bpy.data.materials.new(full)
    m.use_nodes = True
    bsdf = m.node_tree.nodes.get("Principled BSDF")
    rgba = hexcol(color) if isinstance(color, str) else tuple(color)

    def setin(k, v):
        if k in bsdf.inputs:
            bsdf.inputs[k].default_value = v

    setin('Base Color', rgba)
    setin('Roughness', rough)
    setin('Metallic', metal)
    setin('IOR', ior)
    setin('Alpha', rgba[3] if len(rgba) > 3 else alpha)
    if alpha < 1.0:
        setin('Alpha', alpha)
    setin('Transmission Weight', transmission)
    setin('Coat Weight', coat)
    setin('Coat Roughness', coat_rough)
    if emission is not None:
        setin('Emission Color', hexcol(emission) if isinstance(emission, str) else tuple(emission))
        setin('Emission Strength', emission_strength)
    if alpha < 1.0 or transmission > 0.0:
        try:
            m.surface_render_method = 'BLENDED'
        except Exception:
            pass
        m.use_backface_culling = False
        m.show_transparent_back = True
    # solid-view / workbench display colours
    m.diffuse_color = rgba
    m.roughness = rough
    m.metallic = metal
    return m


# ----------------------------------------------------------------------------- mesh plumbing
def _new_obj(name, bm, mat=None, smooth=True):
    col = get_collection()
    me = bpy.data.meshes.new(name)
    bm.to_mesh(me)
    bm.free()
    if smooth and len(me.polygons):
        me.polygons.foreach_set('use_smooth', [True] * len(me.polygons))
    me.update()
    ob = bpy.data.objects.new(name, me)
    col.objects.link(ob)
    if mat is not None:
        me.materials.append(mat)
    return ob


def apply_mods(ob):
    bpy.context.view_layer.objects.active = ob
    for m in list(ob.modifiers):
        bpy.ops.object.modifier_apply(modifier=m.name)
    return ob


def set_smooth(ob, smooth=True):
    me = ob.data
    if len(me.polygons):
        me.polygons.foreach_set('use_smooth', [smooth] * len(me.polygons))
    me.update()


def shade_auto_smooth(ob, angle_deg=35.0):
    """Smooth shading with sharp edges kept above an angle (uses mesh sharp-edge API, no modifier)."""
    me = ob.data
    me.polygons.foreach_set('use_smooth', [True] * len(me.polygons))
    try:
        me.set_sharp_from_angle(angle=radians(angle_deg))
    except Exception as exc:  # pragma: no cover - version fallback
        print("set_sharp_from_angle unavailable:", exc)
    me.update()


def join_objects(objs, name):
    """Join a list of mesh objects into the first one and rename it."""
    objs = [o for o in objs if o is not None]
    target = objs[0]
    if len(objs) > 1:
        with bpy.context.temp_override(active_object=target, selected_editable_objects=objs,
                                       selected_objects=objs, object=target):
            bpy.ops.object.join()
    target.name = name
    target.data.name = name
    return target


def assign_group(ob, bone_name, weight=1.0):
    """Bind every vertex of ob rigidly to one bone (vertex group)."""
    vg = ob.vertex_groups.get(bone_name) or ob.vertex_groups.new(name=bone_name)
    vg.add(list(range(len(ob.data.vertices))), weight, 'REPLACE')
    return ob


def mirror_x_copy(ob, name=None):
    """Duplicate ob mirrored across X (for left/right pairs)."""
    me = ob.data.copy()
    new = bpy.data.objects.new(name or (ob.name + "_mirror"), me)
    get_collection().objects.link(new)
    for v in me.vertices:
        v.co.x = -v.co.x
    # flip face winding after mirroring
    bm = bmesh.new()
    bm.from_mesh(me)
    for f in bm.faces:
        f.normal_flip()
    bm.to_mesh(me)
    bm.free()
    me.update()
    return new


# ----------------------------------------------------------------------------- primitive builders
def _transform_matrix(center=(0, 0, 0), rot=None, scale=(1, 1, 1)):
    M = Matrix.Translation(Vector(center))
    if rot is not None:
        if isinstance(rot, (tuple, list)):
            rot = Euler(rot, 'XYZ')
        M = M @ rot.to_matrix().to_4x4()
    M = M @ Matrix.Diagonal(Vector((scale[0], scale[1], scale[2], 1.0)))
    return M


def ellipsoid_obj(name, center, radii, mat, rot=None, u=32, v=20, smooth=True):
    bm = bmesh.new()
    M = _transform_matrix(center, rot, radii)
    bmesh.ops.create_uvsphere(bm, u_segments=u, v_segments=v, radius=1.0, matrix=M)
    return _new_obj(name, bm, mat, smooth)


def bm_add_ellipsoid(bm, center, radii, rot=None, u=20, v=12):
    M = _transform_matrix(center, rot, radii)
    bmesh.ops.create_uvsphere(bm, u_segments=u, v_segments=v, radius=1.0, matrix=M)


def torus_obj(name, major, minor, mat, center=(0, 0, 0), rot=None, seg_major=48, seg_minor=12,
              arc=2 * pi, scale_minor=None, smooth=True):
    """Torus lying in local XY plane (axis = local Z)."""
    bm = bmesh.new()
    sc = scale_minor or (1.0, 1.0)
    closed = abs(arc - 2 * pi) < 1e-6
    rings = seg_major if closed else seg_major + 1
    grid = []
    for i in range(rings):
        a = arc * i / seg_major
        ca, sa = cos(a), sin(a)
        ring = []
        for j in range(seg_minor):
            b = 2 * pi * j / seg_minor
            rr = major + minor * sc[0] * cos(b)
            ring.append(bm.verts.new((rr * ca, rr * sa, minor * sc[1] * sin(b))))
        grid.append(ring)
    for i in range(rings - 1 if not closed else rings):
        ni = (i + 1) % rings
        for j in range(seg_minor):
            nj = (j + 1) % seg_minor
            bm.faces.new((grid[i][j], grid[ni][j], grid[ni][nj], grid[i][nj]))
    if not closed:
        bm.faces.new(list(reversed(grid[0])))
        bm.faces.new(grid[-1])
    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    bmesh.ops.transform(bm, matrix=_transform_matrix(center, rot, (1, 1, 1)), verts=bm.verts)
    return _new_obj(name, bm, mat, smooth)


def lathe_obj(name, profile, mat, segs=48, center=(0, 0, 0), rot=None, smooth=True, close_ends=True):
    """Revolve a (r, z) profile around local Z. Profile ordered bottom→top; r=0 entries become poles."""
    bm = bmesh.new()
    rings = []
    for (r, z) in profile:
        if r <= 1e-9:
            rings.append([bm.verts.new((0, 0, z))])
        else:
            ring = [bm.verts.new((r * cos(2 * pi * i / segs), r * sin(2 * pi * i / segs), z)) for i in range(segs)]
            rings.append(ring)
    for k in range(len(rings) - 1):
        a, b = rings[k], rings[k + 1]
        if len(a) == 1 and len(b) == 1:
            continue
        if len(a) == 1:
            for i in range(segs):
                bm.faces.new((a[0], b[(i + 1) % segs], b[i]))
        elif len(b) == 1:
            for i in range(segs):
                bm.faces.new((a[i], a[(i + 1) % segs], b[0]))
        else:
            for i in range(segs):
                ni = (i + 1) % segs
                bm.faces.new((a[i], a[ni], b[ni], b[i]))
    if close_ends:
        if len(rings[0]) > 1:
            bm.faces.new(list(reversed(rings[0])))
        if len(rings[-1]) > 1:
            bm.faces.new(rings[-1])
    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    if rot is not None or tuple(center) != (0, 0, 0):
        bmesh.ops.transform(bm, matrix=_transform_matrix(center, rot, (1, 1, 1)), verts=bm.verts)
    return _new_obj(name, bm, mat, smooth)


def cylinder_obj(name, radius, depth, mat, center=(0, 0, 0), rot=None, segs=32, bevel=0.0, bevel_segs=3,
                 radius2=None, smooth=True):
    """Z-aligned cylinder (centred at center) with optional rounded bevel on both rims."""
    r1 = radius
    r2 = radius if radius2 is None else radius2
    h = depth / 2.0
    b = min(bevel, r1 * 0.9, r2 * 0.9, h * 0.9)
    prof = []
    if b > 1e-6:
        # bottom cap bevel then top cap bevel
        prof.append((0.0, -h))
        for i in range(1, bevel_segs + 1):
            a = (pi / 2) * i / bevel_segs
            prof.append((r1 - b + b * sin(a), -h + b - b * cos(a)))
        for i in range(0, bevel_segs + 1):
            a = (pi / 2) * i / bevel_segs
            prof.append((r2 - b + b * cos(a), h - b + b * sin(a)))
        prof.append((0.0, h))
    else:
        prof = [(0.0, -h), (r1, -h), (r2, h), (0.0, h)]
    # fix bevel profile order: ensure monotonic; rebuild cleanly
    if b > 1e-6:
        prof = [(0.0, -h)]
        # bottom rim: from centre of bottom face outward with rounded edge
        prof.append((r1 - b, -h))
        for i in range(1, bevel_segs + 1):
            a = (pi / 2) * i / bevel_segs
            prof.append((r1 - b + b * sin(a), -h + b - b * cos(a)))
        # top rim
        for i in range(0, bevel_segs + 1):
            a = (pi / 2) * i / bevel_segs
            prof.append((r2 - b + b * cos(a), h - b + b * sin(a)))
        prof.append((0.0, h))
    return lathe_obj(name, prof, mat, segs=segs, center=center, rot=rot, smooth=smooth)


def box_obj(name, center, size, mat, rot=None, bevel=0.0, bevel_segs=3, smooth=None):
    """Axis-aligned (then rotated) beveled box. size = full extents (x, y, z)."""
    bm = bmesh.new()
    bmesh.ops.create_cube(bm, size=1.0)
    bmesh.ops.scale(bm, vec=Vector(size), verts=bm.verts)
    if bevel > 1e-6:
        bmesh.ops.bevel(bm, geom=list(bm.edges), offset=bevel, segments=bevel_segs, profile=0.5,
                        affect='EDGES', clamp_overlap=True)
    bmesh.ops.transform(bm, matrix=_transform_matrix(center, rot, (1, 1, 1)), verts=bm.verts)
    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    obj = _new_obj(name, bm, mat, smooth=True if smooth is None and bevel > 0 else (smooth or False))
    if smooth is None and bevel > 1e-6:
        shade_auto_smooth(obj, 40.0)
    return obj


def _frames_along(centers):
    """Parallel-transport frames along a polyline. Returns list of (T, N, B)."""
    n = len(centers)
    T = []
    for i in range(n):
        if i == 0:
            t = centers[1] - centers[0]
        elif i == n - 1:
            t = centers[-1] - centers[-2]
        else:
            t = (centers[i + 1] - centers[i - 1])
        T.append(t.normalized())
    ref = Vector((0, 0, 1))
    if abs(T[0].dot(ref)) > 0.9:
        ref = Vector((0, 1, 0))
    N = [(ref - T[0] * ref.dot(T[0])).normalized()]
    for i in range(1, n):
        q = T[i - 1].rotation_difference(T[i])
        nvec = (q @ N[i - 1])
        nvec = (nvec - T[i] * nvec.dot(T[i])).normalized()
        N.append(nvec)
    B = [T[i].cross(N[i]).normalized() for i in range(n)]
    return list(zip(T, N, B))


def sweep_obj(name, centers, radii, mat, segs=20, round_start=True, round_end=True, round_steps=5,
              smooth=True, radii_y=None, cap_flat=True):
    """Generalised tube along a polyline with per-point circular (or elliptical) radius.
    round_start/round_end add hemispherical caps. radii_y optional per-point second axis radius."""
    centers = [Vector(c) for c in centers]
    if radii_y is None:
        radii_y = radii
    frames = _frames_along(centers)
    bm = bmesh.new()
    rings = []

    def add_ring(c, T, N, B, rx, ry):
        return [bm.verts.new(c + N * (rx * cos(2 * pi * i / segs)) + B * (ry * sin(2 * pi * i / segs)))
                for i in range(segs)]

    # rounded start cap
    poles = []
    T0, N0, B0 = frames[0]
    if round_start:
        for k in range(round_steps, 0, -1):
            a = (pi / 2) * k / round_steps
            off = -radii[0] * sin(a) * 0.9
            rings.append(add_ring(centers[0] + T0 * off, T0, N0, B0, cos(a) * radii[0], cos(a) * radii_y[0]))
        poles.append(('start', bm.verts.new(centers[0] - T0 * radii[0] * 0.9)))
    for i, c in enumerate(centers):
        T, N, B = frames[i]
        rings.append(add_ring(c, T, N, B, radii[i], radii_y[i]))
    T1, N1, B1 = frames[-1]
    if round_end:
        for k in range(1, round_steps + 1):
            a = (pi / 2) * k / round_steps
            off = radii[-1] * sin(a) * 0.9
            rings.append(add_ring(centers[-1] + T1 * off, T1, N1, B1, cos(a) * radii[-1], cos(a) * radii_y[-1]))
        poles.append(('end', bm.verts.new(centers[-1] + T1 * radii[-1] * 0.9)))

    for k in range(len(rings) - 1):
        a, b = rings[k], rings[k + 1]
        for i in range(segs):
            ni = (i + 1) % segs
            bm.faces.new((a[i], a[ni], b[ni], b[i]))
    # caps
    if round_start:
        pv = poles[0][1]
        first = rings[0]
        for i in range(segs):
            bm.faces.new((pv, first[(i + 1) % segs], first[i]))
    elif cap_flat:
        bm.faces.new(list(reversed(rings[0])))
    if round_end:
        pv = poles[-1][1]
        last = rings[-1]
        for i in range(segs):
            bm.faces.new((pv, last[i], last[(i + 1) % segs]))
    elif cap_flat:
        bm.faces.new(rings[-1])
    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    return _new_obj(name, bm, mat, smooth)


def voxel_union_obj(name, shapes, mat, voxel=0.006, smooth_iters=6, smooth_factor=0.5, decimate_ratio=None,
                    u=20, v=12, target_tris=None):
    """Union overlapping ellipsoids into one organic skin (voxel remesh + light Laplacian smoothing)."""
    bm = bmesh.new()
    for sh in shapes:
        center, radii = sh[0], sh[1]
        rot = sh[2] if len(sh) > 2 else None
        bm_add_ellipsoid(bm, center, radii, rot=rot, u=u, v=v)
    ob = _new_obj(name, bm, mat, True)
    rm = ob.modifiers.new("Remesh", 'REMESH')
    rm.mode = 'VOXEL'
    rm.voxel_size = voxel
    rm.adaptivity = 0.0
    try:
        rm.use_smooth_shade = True
    except Exception:
        pass
    apply_mods(ob)
    if smooth_iters > 0:
        sm = ob.modifiers.new("Smooth", 'SMOOTH')
        sm.factor = smooth_factor
        sm.iterations = smooth_iters
        apply_mods(ob)
    if decimate_ratio or target_tris:
        mod = ob.modifiers.new("Decimate", 'DECIMATE')
        if target_tris:
            mod.decimate_type = 'COLLAPSE'
            # ratio relative to current triangles
            cur_tris = sum(len(p.vertices) - 2 for p in ob.data.polygons)
            mod.ratio = max(0.02, min(1.0, target_tris / max(1, cur_tris)))
        else:
            mod.ratio = decimate_ratio
        apply_mods(ob)
    set_smooth(ob, True)
    return ob


# ----------------------------------------------------------------------------- spherical voronoi scutes
def _cap_poly(d0, theta_max, n=48):
    d0 = Vector(d0).normalized()
    ref = Vector((0, 0, 1))
    if abs(d0.dot(ref)) > 0.92:
        ref = Vector((1, 0, 0))
    u = d0.cross(ref).normalized()
    v = d0.cross(u).normalized()
    pts = []
    for i in range(n):
        t = 2 * pi * i / n
        pts.append((d0 * cos(theta_max) + (u * cos(t) + v * sin(t)) * sin(theta_max)).normalized())
    return pts


def _slerp(a, b, t):
    """Spherical linear interpolation between unit vectors a,b (t in 0..1)."""
    d = max(-1.0, min(1.0, a.dot(b)))
    if d > 0.9995:
        return a.lerp(b, t).normalized()
    if d < -0.9995:
        axis = a.cross(Vector((0, 0, 1)))
        if axis.length < 1e-6:
            axis = a.cross(Vector((1, 0, 0)))
        axis.normalize()
        return (a * cos(pi * t) + axis * sin(pi * t)).normalized()
    om = acos(d)
    return (a * sin((1.0 - t) * om) + b * sin(t * om)) / sin(om)


def _clip_poly(poly, nrm):
    """Clip spherical convex polygon by half-space p·nrm <= 0 (great-circle clipping)."""
    out = []
    m = len(poly)
    for i in range(m):
        a = poly[i]
        b = poly[(i + 1) % m]
        da = a.dot(nrm)
        db = b.dot(nrm)
        if da <= 0.0:
            out.append(a)
        if (da < 0.0) != (db < 0.0):
            t = da / (da - db)
            out.append(_slerp(a, b, t))
    return out


def _clip2d(poly, a, b, c):
    """Clip a planar convex polygon by the half-plane a*x + b*y + c <= 0."""
    out = []
    m = len(poly)
    for i in range(m):
        p = poly[i]
        q = poly[(i + 1) % m]
        dp = a * p[0] + b * p[1] + c
        dq = a * q[0] + b * q[1] + c
        if dp <= 0.0:
            out.append(p)
        if (dp < 0.0) != (dq < 0.0):
            t = dp / (dp - dq)
            out.append((p[0] + (q[0] - p[0]) * t, p[1] + (q[1] - p[1]) * t))
    return out


def spherical_voronoi(d0, theta_max, seeds, return_indices=False):
    """Voronoi cells on the unit sphere inside a spherical cap (theta_max must be < 90 deg).

    Uses the gnomonic projection around d0: great circles map to straight lines, so each
    spherical Voronoi half-space p·(o-s) <= 0 becomes a planar half-plane and the cells are
    computed with exact 2D convex polygon clipping. Returns cell vertices as unit Vectors.
    """
    d0 = Vector(d0).normalized()
    ref = Vector((0, 0, 1)) if abs(d0.z) < 0.92 else Vector((1, 0, 0))
    e1 = d0.cross(ref).normalized()
    e2 = d0.cross(e1).normalized()
    seeds = [Vector(s).normalized() for s in seeds]
    local = [(s.dot(d0), s.dot(e1), s.dot(e2)) for s in seeds]
    R = math.tan(min(theta_max, radians(89.0)))
    base = [(R * cos(2 * pi * i / 64), R * sin(2 * pi * i / 64)) for i in range(64)]
    cells = []
    order = []
    for i, (sc, sx, sy) in enumerate(local):
        poly = list(base)
        for j, (oc, ox, oy) in enumerate(local):
            if i == j:
                continue
            a = ox - sx
            b = oy - sy
            c = oc - sc
            if abs(a) + abs(b) < 1e-12:
                continue
            poly = _clip2d(poly, a, b, c)
            if len(poly) < 3:
                break
        if len(poly) >= 3:
            cell = [(d0 + e1 * x + e2 * y).normalized() for (x, y) in poly]
            cells.append(cell)
            order.append(i)
    if return_indices:
        return cells, order
    return cells


def scute_plates_obj(name, center, radii, d0, theta_max, seeds, mat, shrink_top=0.80, shrink_mid=0.90,
                     shrink_base=0.96, raise_h=0.006, embed=-0.004, smooth=True):
    """Raised pillowed plates following an ellipsoid surface from spherical Voronoi cells."""
    return scute_plates_multi_obj(name, center, radii, d0, theta_max, seeds, [mat], None,
                                  shrink_top=shrink_top, shrink_mid=shrink_mid, shrink_base=shrink_base,
                                  raise_h=raise_h, embed=embed, smooth=smooth)


def scute_plates_multi_obj(name, center, radii, d0, theta_max, seeds, mats, mat_of_seed=None,
                           shrink_top=0.80, shrink_mid=0.90, shrink_base=0.96, raise_h=0.006, embed=-0.004,
                           smooth=True, raise_h_of_seed=None):
    """Spherical Voronoi plates with one material per seed (mats[mat_of_seed[seed_index]]).
    raise_h/embed may be overridden per seed via raise_h_of_seed list (or dict)."""
    if not isinstance(mats, (list, tuple)):
        mats = [mats]
    center = Vector(center)
    radii = Vector(radii)
    cells, order = spherical_voronoi(d0, theta_max, seeds, return_indices=True)
    avg_r = (radii.x + radii.y + radii.z) / 3.0

    def to_surface(p, scale):
        return center + Vector((radii.x * p.x, radii.y * p.y, radii.z * p.z)) * scale

    bm = bmesh.new()

    def per_seed(table, idx, default):
        if table is None:
            return default
        if isinstance(table, dict):
            return table.get(idx, default)
        return table[idx] if idx < len(table) else default

    for cell, seed_idx in zip(cells, order):
        c = Vector((0, 0, 0))
        for p in cell:
            c += p
        c.normalize()
        n = len(cell)
        rh = per_seed(raise_h_of_seed, seed_idx, raise_h)

        def pull(p, s):
            return (p * s + c * (1 - s)).normalized()

        outer, mid, top = [], [], []
        for p in cell:
            outer.append(bm.verts.new(to_surface(pull(p, shrink_base), 1.0 + embed / avg_r)))
        for p in cell:
            mid.append(bm.verts.new(to_surface(pull(p, shrink_mid), 1.0 + (rh * 0.55) / avg_r)))
        for p in cell:
            top.append(bm.verts.new(to_surface(pull(p, shrink_top), 1.0 + rh / avg_r)))
        ctop = bm.verts.new(to_surface(c, 1.0 + (rh * 1.05) / avg_r))
        mi = 0 if mat_of_seed is None else mat_of_seed[seed_idx]
        for i in range(n):
            j = (i + 1) % n
            for verts in ((outer[i], outer[j], mid[j], mid[i]),
                          (mid[i], mid[j], top[j], top[i]),
                          (top[i], top[j], ctop)):
                f = bm.faces.new(verts)
                f.material_index = mi
    bm.normal_update()
    for f in bm.faces:
        if f.normal.dot(f.calc_center_median() - center) < 0.0:
            f.normal_flip()
    ob = _new_obj(name, bm, mats[0], smooth)
    for extra in mats[1:]:
        ob.data.materials.append(extra)
    return ob


def spherical_cap_obj(name, center, R, direction, ang, mat, rings=4, segs=28, smooth=True, thickness=0.0):
    """Spherical cap patch (curved disc) of sphere radius R around `direction` (angular radius `ang`)."""
    center = Vector(center)
    d = Vector(direction).normalized()
    ref = Vector((0, 0, 1)) if abs(d.z) < 0.9 else Vector((1, 0, 0))
    u = d.cross(ref).normalized()
    v = d.cross(u).normalized()
    bm = bmesh.new()
    c = bm.verts.new(center + d * R)
    ringverts = []
    for k in range(1, rings + 1):
        th = ang * k / rings
        ring = []
        for i in range(segs):
            ph = 2 * pi * i / segs
            dirv = d * cos(th) + (u * cos(ph) + v * sin(ph)) * sin(th)
            ring.append(bm.verts.new(center + dirv * R))
        ringverts.append(ring)
    r1 = ringverts[0]
    for i in range(segs):
        bm.faces.new((c, r1[i], r1[(i + 1) % segs]))
    for k in range(len(ringverts) - 1):
        a, b = ringverts[k], ringverts[k + 1]
        for i in range(segs):
            ni = (i + 1) % segs
            bm.faces.new((a[i], b[i], b[ni], a[ni]))
    bm.normal_update()
    for f in bm.faces:
        if f.normal.dot(f.calc_center_median() - center) < 0.0:
            f.normal_flip()
    ob = _new_obj(name, bm, mat, smooth)
    if thickness > 0.0:
        mod = ob.modifiers.new("Solidify", 'SOLIDIFY')
        mod.thickness = thickness
        mod.offset = -1.0
        apply_mods(ob)
    return ob


def capsule_profile(r_end, steps=5):
    """Profile points (r, z-offset) for a hemispherical cap from pole to equator; returns list."""
    pts = []
    for k in range(steps, 0, -1):
        a = (pi / 2) * k / steps
        pts.append((cos(a) * r_end, sin(a) * r_end))
    return pts
