"""Builds Turtle_Body (skin, suit, shell, boots, suit details) for the TSP turtle astronaut.

Run inside Blender via blender-mcp. Everything is parented/skinned later by build_rig.py.
Coordinate system: metres, +Z up, character faces -Y, character's left = +X.
"""
import sys
import importlib
import math
from math import pi, sin, cos, sqrt, radians

sys.path.insert(0, r"D:\GameDevelopment\ProjectTurtle\tools\character")
import bpy
from mathutils import Vector, Euler, Quaternion
import char_common as C
importlib.reload(C)

TAG = "Body_"
_parts = []


def add(ob, bone):
    C.assign_group(ob, bone, 1.0)
    _parts.append(ob)
    return ob


def smoothstep(a, b, x):
    t = max(0.0, min(1.0, (x - a) / (b - a)))
    return t * t * (3.0 - 2.0 * t)


def clear_old():
    col = C.get_collection()
    for ob in list(col.objects):
        if ob.name == "Turtle_Body" or ob.name.startswith(TAG):
            data = ob.data
            bpy.data.objects.remove(ob, do_unlink=True)
            if data is not None and data.users == 0 and isinstance(data, bpy.types.Mesh):
                bpy.data.meshes.remove(data)


# ----------------------------------------------------------------------------- palette
def M():
    return {
        'skin': C.get_mat("Skin_Green", "#7c9d48", rough=0.5),
        'skin_plate': C.get_mat("Skin_Plate", "#688a3a", rough=0.46),
        'skin_dark': C.get_mat("Skin_Dark", "#2c3a1c", rough=0.6),
        'eye_white': C.get_mat("Eye_White", "#f3f0e7", rough=0.1),
        'iris': C.get_mat("Eye_Iris", "#a36e1e", rough=0.16),
        'iris_rim': C.get_mat("Eye_IrisRim", "#4f3210", rough=0.2),
        'pupil': C.get_mat("Eye_Pupil", "#050505", rough=0.05),
        'glint': C.get_mat("Eye_Glint", "#ffffff", rough=0.1, emission="#ffffff", emission_strength=1.2),
        'suit': C.get_mat("Suit_White", "#eceae3", rough=0.55),
        'suit_shade': C.get_mat("Suit_Cream", "#dbd7cb", rough=0.55),
        'collar': C.get_mat("Collar_White", "#e6e4dc", rough=0.4),
        'rubber': C.get_mat("Rubber_Black", "#161618", rough=0.42),
        'strap': C.get_mat("Strap_Black", "#1d1d20", rough=0.6),
        'orange': C.get_mat("Accent_Orange", "#e45a1b", rough=0.42),
        'metal': C.get_mat("Metal_Grey", "#a8abae", rough=0.3, metal=0.9),
        'metal_dark': C.get_mat("Metal_Dark", "#3b3e43", rough=0.4, metal=0.7),
        'panel': C.get_mat("Panel_Blue", "#7e9bb6", rough=0.3),
        'panel_dark': C.get_mat("Panel_Dark", "#47596b", rough=0.3),
        'label': C.get_mat("Label_White", "#f2f2ee", rough=0.5),
        'shell_base': C.get_mat("Shell_Base", "#4d4722", rough=0.5, metal=0.05),
        'shell': C.get_mat("Shell_Scute", "#8f8837", rough=0.42, metal=0.18),
        'shell_edge': C.get_mat("Shell_Marginal", "#a79b45", rough=0.4, metal=0.2),
    }


# ----------------------------------------------------------------------------- head
SKULL_C = Vector((0.0, 0.012, 0.850))
SKULL_R = Vector((0.185, 0.172, 0.152))


def build_head(m):
    shapes = [
        (SKULL_C, SKULL_R),                                  # cranium
        ((0.0, 0.078, 0.858), (0.162, 0.122, 0.134)),        # back-of-head bulge
        ((0.0, -0.146, 0.805), (0.103, 0.070, 0.070)),       # snout
        ((0.100, -0.108, 0.784), (0.080, 0.076, 0.062)),     # cheek L
        ((-0.100, -0.108, 0.784), (0.080, 0.076, 0.062)),    # cheek R
        ((0.094, -0.104, 0.926), (0.078, 0.062, 0.034)),     # brow L
        ((-0.094, -0.104, 0.926), (0.078, 0.062, 0.034)),    # brow R
        ((0.0, -0.112, 0.744), (0.082, 0.070, 0.040)),       # chin / lower lip
    ]
    head = C.voxel_union_obj(TAG + "Head", shapes, m['skin'], voxel=0.0055, smooth_iters=4,
                             smooth_factor=0.55, target_tris=12000, u=24, v=14)
    add(head, 'head')

    # --- crown / back-of-head scutes (spherical voronoi on a skin envelope that encloses skull + back bulge)
    sc_c = (0.0, 0.028, 0.850)
    sc_r = (0.191, 0.181, 0.157)
    d0 = Vector((0.0, 0.58, 0.81)).normalized()
    ref = Vector((0, 0, 1))
    u = d0.cross(ref).normalized()
    v = d0.cross(u).normalized()

    def ring(angle, count, phase=0.0):
        return [(d0 * cos(angle) + (u * cos(phase + 2 * pi * i / count) + v * sin(phase + 2 * pi * i / count)) * sin(angle))
                for i in range(count)]

    seeds = [d0 * 1.0]
    seeds += ring(radians(22), 6, radians(15))
    seeds += ring(radians(44), 12, 0)
    seeds += ring(radians(62), 12, radians(15))
    sc = C.scute_plates_obj(TAG + "HeadScutes", sc_c, sc_r, d0, radians(77), seeds, m['skin_plate'],
                            shrink_top=0.80, shrink_mid=0.91, shrink_base=0.975, raise_h=0.011, embed=-0.010)
    add(sc, 'head')

    # --- eyes
    for s, side in ((1, 'L'), (-1, 'R')):
        ec = Vector((s * 0.099, -0.120, 0.862))
        R = 0.063
        eye = C.ellipsoid_obj(TAG + "Eye%s" % side, ec, (R, R, R), m['eye_white'], u=28, v=18)
        add(eye, 'head')
        gaze = Vector((s * 0.52, -0.85, 0.02)).normalized()
        # limbal rim (dark ring), amber iris, pupil, glint
        rim = C.spherical_cap_obj(TAG + "IrisRim%s" % side, ec, R * 1.006, gaze, radians(39.5), m['iris_rim'], rings=3)
        add(rim, 'head')
        iris = C.spherical_cap_obj(TAG + "Iris%s" % side, ec, R * 1.012, gaze, radians(35.5), m['iris'], rings=4)
        add(iris, 'head')
        pupil = C.spherical_cap_obj(TAG + "Pupil%s" % side, ec, R * 1.018, gaze, radians(24.5), m['pupil'], rings=3)
        add(pupil, 'head')
        # glint: tiny sphere on the upper-outer quadrant of the pupil
        gdir = (gaze + Vector((s * 0.10, 0.0, 0.30))).normalized()
        glint = C.ellipsoid_obj(TAG + "Glint%s" % side, ec + gdir * (R * 1.02), (0.0085, 0.0085, 0.0085), m['glint'], u=12, v=8)
        add(glint, 'head')
        # upper eyelid hood: top cap of a slightly larger sphere
        lid = C.ellipsoid_obj(TAG + "Lid%s" % side, ec, (R + 0.0045, R + 0.0045, R + 0.0045), m['skin'], u=28, v=18)
        # delete verts below the lid plane (keeps a hood over the top of the eyeball)
        import bmesh
        bm = bmesh.new()
        bm.from_mesh(lid.data)
        lid_plane = ec.z + 0.021
        doomed = [vv for vv in bm.verts if vv.co.z < lid_plane]
        bmesh.ops.delete(bm, geom=doomed, context='VERTS')
        bm.to_mesh(lid.data)
        bm.free()
        sol = lid.modifiers.new("Solidify", 'SOLIDIFY')
        sol.thickness = 0.0055
        sol.offset = -1.0
        C.apply_mods(lid)
        C.set_smooth(lid, True)
        add(lid, 'head')

    # --- nostrils (small dark ovals on top-front of snout)
    for s in (1, -1):
        n = C.ellipsoid_obj(TAG + "Nostril%s" % ('L' if s > 0 else 'R'), (s * 0.0165, -0.2085, 0.833),
                            (0.0062, 0.010, 0.0085), m['skin_dark'], rot=Euler((radians(-28), 0, radians(-s * 10))), u=14, v=10)
        add(n, 'head')

    # --- mouth line: thin dark tube projected on the face surface
    face_shapes = [
        ((0.0, -0.146, 0.805), (0.103, 0.070, 0.070)),
        ((0.100, -0.108, 0.784), (0.080, 0.076, 0.062)),
        ((-0.100, -0.108, 0.784), (0.080, 0.076, 0.062)),
        ((0.0, -0.112, 0.744), (0.082, 0.070, 0.040)),
        (SKULL_C, SKULL_R),
    ]

    def face_front_y(x, z):
        best = 0.0
        for c, r in face_shapes:
            t = ((x - c[0]) / r[0]) ** 2 + ((z - c[1] * 0 - c[2]) / r[2]) ** 2
            if t < 0.995:
                y = c[1] - r[1] * sqrt(1.0 - t)
                best = min(best, y)
        return best

    pts = []
    N = 41
    w = 0.100
    for i in range(N):
        x = -w + 2 * w * i / (N - 1)
        t = abs(x) / w
        # soft pout / gentle determined smile: centre high, corners drop, very tips tuck up a touch
        z = 0.7535 - 0.0115 * t ** 1.7 + 0.0035 * smoothstep(0.90, 1.0, t)
        y = face_front_y(x, z)
        pts.append((x, y - 0.0015, z))
    mouth = C.sweep_obj(TAG + "Mouth", pts, [0.0058] * len(pts), m['skin_dark'], segs=10,
                        round_start=True, round_end=True, round_steps=3)
    add(mouth, 'head')

    # --- neck (green, slightly wrinkled at the base)
    neck_pts = [(0, 0.012, 0.560), (0, 0.012, 0.590), (0, 0.012, 0.620), (0, 0.013, 0.660),
                (0, 0.013, 0.700), (0, 0.012, 0.745)]
    neck_r = [0.072, 0.067, 0.062, 0.060, 0.063, 0.070]
    neck = C.sweep_obj(TAG + "Neck", neck_pts, neck_r, m['skin'], segs=28, round_start=False, round_end=False)
    add(neck, 'neck')


# ----------------------------------------------------------------------------- torso + suit
TORSO_SHAPES = [
    ((0.0, -0.008, 0.378), (0.188, 0.158, 0.150)),
    ((0.0, 0.004, 0.475), (0.170, 0.140, 0.105)),
    ((0.0, 0.002, 0.300), (0.150, 0.140, 0.095)),
]


def torso_front_y(x, z):
    best = 0.0
    for c, r in TORSO_SHAPES:
        t = ((x - c[0]) / r[0]) ** 2 + ((z - c[2]) / r[2]) ** 2
        if t < 0.995:
            y = c[1] - r[1] * sqrt(1.0 - t)
            best = min(best, y)
    return best


def build_torso(m):
    torso = C.voxel_union_obj(TAG + "Torso", TORSO_SHAPES, m['suit'], voxel=0.008, smooth_iters=5,
                              smooth_factor=0.5, target_tris=6500, u=24, v=14)
    # smooth weights between hips / spine / chest along Z
    g_h = torso.vertex_groups.new(name='hips')
    g_s = torso.vertex_groups.new(name='spine')
    g_c = torso.vertex_groups.new(name='chest')
    for v in torso.data.vertices:
        z = v.co.z
        wc = smoothstep(0.395, 0.485, z)
        wh = 1.0 - smoothstep(0.255, 0.335, z)
        ws = max(0.0, 1.0 - wc - wh)
        if wh > 1e-4:
            g_h.add([v.index], wh, 'REPLACE')
        if ws > 1e-4:
            g_s.add([v.index], ws, 'REPLACE')
        if wc > 1e-4:
            g_c.add([v.index], wc, 'REPLACE')
    _parts.append(torso)

    # collar ring (suit neck ring, stays on the suit when the helmet comes off)
    add(C.torus_obj(TAG + "CollarMain", 0.122, 0.036, m['collar'], center=(0, 0.006, 0.592), seg_major=56, seg_minor=16, scale_minor=(1.0, 0.92)), 'chest')
    add(C.torus_obj(TAG + "CollarTop", 0.112, 0.021, m['collar'], center=(0, 0.006, 0.618), seg_major=56, seg_minor=12), 'chest')
    add(C.torus_obj(TAG + "CollarSeam", 0.132, 0.007, m['suit_shade'], center=(0, 0.006, 0.582), seg_major=56, seg_minor=8), 'chest')

    # --- chest control box + display + ports
    fy = torso_front_y(0, 0.425)
    box_c = (0.0, fy - 0.020, 0.425)
    add(C.box_obj(TAG + "ChestBox", box_c, (0.108, 0.050, 0.120), m['suit'], bevel=0.017, bevel_segs=4), 'chest')
    add(C.box_obj(TAG + "ChestBoxTrim", (0.0, fy - 0.0455, 0.425), (0.090, 0.012, 0.100), m['suit_shade'], bevel=0.010, bevel_segs=3), 'chest')
    add(C.box_obj(TAG + "DisplayFrame", (0.0, fy - 0.0535, 0.449), (0.056, 0.010, 0.042), m['suit'], bevel=0.006, bevel_segs=2), 'chest')
    add(C.box_obj(TAG + "Display", (0.0, fy - 0.0565, 0.449), (0.042, 0.008, 0.027), m['panel'], bevel=0.003, bevel_segs=2), 'chest')
    add(C.box_obj(TAG + "DisplayLine", (-0.004, fy - 0.0605, 0.451), (0.023, 0.003, 0.006), m['panel_dark'], bevel=0.001, bevel_segs=1), 'chest')
    add(C.box_obj(TAG + "Label1", (0.0, fy - 0.0530, 0.415), (0.042, 0.007, 0.018), m['label'], bevel=0.0025, bevel_segs=1), 'chest')
    add(C.box_obj(TAG + "Label1a", (-0.012, fy - 0.0565, 0.415), (0.012, 0.002, 0.004), m['panel_dark'], bevel=0.0006, bevel_segs=1), 'chest')
    # small top connector block above the box
    add(C.box_obj(TAG + "ChestNeck", (0.0, fy - 0.014, 0.497), (0.052, 0.030, 0.024), m['suit_shade'], bevel=0.008, bevel_segs=2), 'chest')

    # round metal ports (upper pair near collar, lower pair on the belly sides)
    def port(name, x, z, rad, minor=0.006):
        y = torso_front_y(x, z)
        add(C.torus_obj(TAG + name + "_ring", rad, minor, m['metal'], center=(x, y - 0.004, z), rot=Euler((radians(90), 0, 0)), seg_major=28, seg_minor=10), 'chest')
        add(C.cylinder_obj(TAG + name + "_core", rad * 0.62, 0.012, m['metal_dark'], center=(x, y - 0.002, z), rot=Euler((radians(90), 0, 0)), segs=20, bevel=0.003, bevel_segs=2), 'chest')
    port("PortUL", 0.068, 0.474, 0.021)
    port("PortUR", -0.068, 0.474, 0.021)
    port("PortLL", 0.076, 0.371, 0.024, 0.007)
    port("PortLR", -0.076, 0.371, 0.024, 0.007)
    # small grey latch boxes on upper chest
    add(C.box_obj(TAG + "ChestLatchR", (0.052, torso_front_y(0.052, 0.494) - 0.006, 0.494), (0.024, 0.018, 0.020), m['metal_dark'], bevel=0.005, bevel_segs=2), 'chest')
    add(C.box_obj(TAG + "ChestLatchL", (-0.052, torso_front_y(-0.052, 0.494) - 0.006, 0.494), (0.024, 0.018, 0.020), m['metal'], bevel=0.005, bevel_segs=2), 'chest')

    # --- black shoulder harness straps (round webbing tubes following the chest)
    for s in (1, -1):
        path = [(0.070, 0.548), (0.082, 0.520), (0.100, 0.490), (0.118, 0.460), (0.130, 0.425),
                (0.132, 0.390), (0.122, 0.355), (0.105, 0.322), (0.092, 0.298)]
        pts = [(s * x, torso_front_y(s * x, z) - 0.008, z) for (x, z) in path]
        add(C.sweep_obj(TAG + "Strap%s" % ('L' if s > 0 else 'R'), pts, [0.0125] * len(pts), m['strap'], segs=12,
                        round_start=True, round_end=True, round_steps=3), 'chest')

    # --- waist belt (hips) + buckle + hip harness loops
    belt_pts = []
    for i in range(36):
        t = 2 * pi * i / 36
        belt_pts.append((0.156 * cos(t), 0.146 * sin(t) - 0.002, 0.290 + 0.004 * cos(2 * t)))
    belt = C.sweep_obj(TAG + "Belt", belt_pts + [belt_pts[0]], [0.0115] * 37, m['strap'], segs=10,
                       round_start=False, round_end=False, cap_flat=False)
    # close the loop nicely: sweep with duplicated point leaves a seam only, fine
    add(belt, 'hips')
    by = torso_front_y(0, 0.297)
    add(C.box_obj(TAG + "Buckle", (0.0, by - 0.010, 0.300), (0.060, 0.024, 0.036), m['metal'], bevel=0.008, bevel_segs=3), 'hips')
    add(C.box_obj(TAG + "BuckleSlot", (0.0, by - 0.024, 0.300), (0.030, 0.008, 0.016), m['metal_dark'], bevel=0.003, bevel_segs=2), 'hips')
    for s in (1, -1):
        add(C.box_obj(TAG + "BuckleWing%s" % ('L' if s > 0 else 'R'), (s * 0.040, by - 0.004, 0.300), (0.018, 0.022, 0.030), m['metal'], bevel=0.006, bevel_segs=2), 'hips')
        loop = [(s * 0.038, torso_front_y(s * 0.04, 0.286) - 0.008, 0.286), (s * 0.072, torso_front_y(s * 0.075, 0.270) - 0.008, 0.270),
                (s * 0.104, -0.115, 0.252), (s * 0.132, -0.060, 0.240), (s * 0.146, 0.005, 0.238), (s * 0.140, 0.060, 0.245)]
        add(C.sweep_obj(TAG + "HipLoop%s" % ('L' if s > 0 else 'R'), loop, [0.0105] * len(loop), m['strap'], segs=10,
                        round_start=True, round_end=True, round_steps=3), 'hips')

    # --- belly pouch
    py = torso_front_y(0, 0.335)
    add(C.box_obj(TAG + "Pouch", (0.0, py - 0.010, 0.335), (0.104, 0.036, 0.060), m['suit'], bevel=0.018, bevel_segs=4), 'spine')


# ----------------------------------------------------------------------------- arms + gloves
def build_arms(m):
    for s, side in ((1, 'L'), (-1, 'R')):
        # upper sleeve
        up_pts = [(s * 0.150, 0.004, 0.500), (s * 0.176, 0.002, 0.462), (s * 0.200, 0.000, 0.420),
                  (s * 0.216, -0.003, 0.385), (s * 0.225, -0.005, 0.358)]
        up_r = [0.074, 0.070, 0.064, 0.059, 0.057]
        add(C.sweep_obj(TAG + "UpperArm" + side, up_pts, up_r, m['suit'], segs=24, round_start=True, round_end=True, round_steps=5), 'upper_arm.' + side)
        # shoulder cap puff
        add(C.ellipsoid_obj(TAG + "ShoulderPad" + side, (s * 0.150, 0.002, 0.497), (0.081, 0.080, 0.075), m['suit'], u=24, v=16), 'upper_arm.' + side)

        # forearm sleeve
        fo_pts = [(s * 0.223, -0.005, 0.365), (s * 0.230, -0.011, 0.330), (s * 0.238, -0.016, 0.295),
                  (s * 0.243, -0.021, 0.262)]
        fo_r = [0.057, 0.060, 0.058, 0.050]
        add(C.sweep_obj(TAG + "Forearm" + side, fo_pts, fo_r, m['suit'], segs=24, round_start=True, round_end=True, round_steps=5), 'forearm.' + side)

        # black cuff band(s) around the forearm
        tangent = Vector((s * 0.14, -0.10, -0.98)).normalized()
        q = Vector((0, 0, 1)).rotation_difference(tangent)
        cpos = Vector((s * 0.236, -0.015, 0.300))
        add(C.torus_obj(TAG + "Cuff1" + side, 0.0575, 0.0105, m['strap'], center=cpos, rot=q, seg_major=36, seg_minor=10, scale_minor=(1.0, 1.25)), 'forearm.' + side)
        add(C.torus_obj(TAG + "Cuff2" + side, 0.0565, 0.0060, m['strap'], center=cpos + tangent * 0.017, rot=q, seg_major=36, seg_minor=8), 'forearm.' + side)

        # glove: voxel union of palm + fingers + thumb
        shapes = [
            ((s * 0.250, -0.034, 0.220), (0.047, 0.058, 0.056)),   # palm
            ((s * 0.244, -0.024, 0.254), (0.042, 0.046, 0.040)),   # wrist top
        ]
        # three fingers curling inward/down
        for fy, tipz, fr in ((-0.074, 0.156, 0.0190), (-0.037, 0.148, 0.0195), (0.000, 0.158, 0.0185)):
            shapes.append(((s * 0.253, fy - 0.003, 0.188), (fr, fr, 0.038)))
            shapes.append(((s * 0.247, fy - 0.012, tipz + 0.010), (fr, fr, fr + 0.004)))
        # thumb on the inner-front side
        shapes.append(((s * 0.216, -0.068, 0.224), (0.024, 0.033, 0.026), Euler((radians(28), 0, radians(s * 18)))))
        shapes.append(((s * 0.203, -0.074, 0.205), (0.020, 0.024, 0.021)))
        glove = C.voxel_union_obj(TAG + "Glove" + side, shapes, m['suit'], voxel=0.0040, smooth_iters=3,
                                  smooth_factor=0.5, target_tris=2400, u=16, v=10)
        add(glove, 'hand.' + side)


# ----------------------------------------------------------------------------- legs + boots
def build_legs(m):
    for s, side in ((1, 'L'), (-1, 'R')):
        # thigh
        th_pts = [(s * 0.098, 0.004, 0.292), (s * 0.099, 0.001, 0.240), (s * 0.100, 0.000, 0.190),
                  (s * 0.100, 0.000, 0.160)]
        add(C.sweep_obj(TAG + "Thigh" + side, th_pts, [0.069, 0.067, 0.063, 0.060], m['suit'], segs=24,
                        round_start=True, round_end=True, round_steps=5), 'thigh.' + side)
        # orange stripe band around upper thigh
        add(C.torus_obj(TAG + "Stripe" + side, 0.0675, 0.0072, m['orange'], center=(s * 0.099, 0.0005, 0.236),
                        seg_major=40, seg_minor=10, scale_minor=(1.0, 1.75)), 'thigh.' + side)
        # shin (pant leg puffs over the boot)
        sh_pts = [(s * 0.100, 0.000, 0.170), (s * 0.100, 0.002, 0.140), (s * 0.100, 0.004, 0.110),
                  (s * 0.100, 0.004, 0.086)]
        add(C.sweep_obj(TAG + "Shin" + side, sh_pts, [0.060, 0.058, 0.060, 0.062], m['suit'], segs=24,
                        round_start=True, round_end=True, round_steps=5), 'shin.' + side)
        # black rubber boot
        boot_shapes = [
            ((s * 0.100, -0.035, 0.045), (0.058, 0.104, 0.050)),    # main foot
            ((s * 0.100, -0.108, 0.044), (0.064, 0.066, 0.050)),    # toe cap
            ((s * 0.100, 0.036, 0.050), (0.055, 0.050, 0.054)),     # heel
            ((s * 0.100, 0.022, 0.086), (0.063, 0.070, 0.050)),     # boot collar / shaft
            ((s * 0.100, -0.045, 0.075), (0.056, 0.075, 0.035)),    # instep
        ]
        boot = C.voxel_union_obj(TAG + "Boot" + side, boot_shapes, m['rubber'], voxel=0.006, smooth_iters=3,
                                 smooth_factor=0.5, target_tris=2600, u=18, v=12)
        # flatten the sole
        for v in boot.data.vertices:
            if v.co.z < 0.014:
                v.co.z = 0.0
        boot.data.update()
        add(boot, 'foot.' + side)


# ----------------------------------------------------------------------------- shell (turtle shell worn on the back)
def build_shell(m):
    sc = Vector((0.0, 0.092, 0.440))
    sr = Vector((0.207, 0.142, 0.222))
    base = C.ellipsoid_obj(TAG + "ShellBase", sc, sr, m['shell_base'], u=48, v=28)
    add(base, 'chest')

    d0 = Vector((0.0, 1.0, 0.0))
    main_seeds = []
    # vertebral column (center): 5 plates
    for z in (0.86, 0.46, 0.06, -0.36, -0.78):
        main_seeds.append(Vector((0.0, 1.0, z)))
    # costal columns: 4 pairs
    for sx in (1, -1):
        for z in (0.70, 0.30, -0.12, -0.54):
            main_seeds.append(Vector((sx * 0.60, 1.0, z)))
    # marginal ring: 16 small plates around the rim
    nmarg = 16
    marg_seeds = []
    for i in range(nmarg):
        a = 2 * pi * (i + 0.5) / nmarg
        marg_seeds.append(Vector((sin(radians(80)) * cos(a), cos(radians(80)), sin(radians(80)) * sin(a))))

    seeds = main_seeds + marg_seeds
    mat_of_seed = [0] * len(main_seeds) + [1] * len(marg_seeds)
    raise_of_seed = [0.017] * len(main_seeds) + [0.009] * len(marg_seeds)
    plates = C.scute_plates_multi_obj(TAG + "ShellScutes", sc, sr, d0, radians(97), seeds, [m['shell'], m['shell_edge']],
                                      mat_of_seed=mat_of_seed, raise_h_of_seed=raise_of_seed,
                                      shrink_top=0.82, shrink_mid=0.92, shrink_base=0.975, embed=-0.006)
    add(plates, 'chest')


def build():
    clear_old()
    _parts.clear()
    m = M()
    build_head(m)
    build_torso(m)
    build_arms(m)
    build_legs(m)
    build_shell(m)
    body = C.join_objects(_parts, "Turtle_Body")
    print("Turtle_Body parts:", len(_parts), "verts:", len(body.data.vertices), "polys:", len(body.data.polygons))
    return body


if __name__ == "__main__":
    build()
