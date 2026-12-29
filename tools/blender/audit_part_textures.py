"""Face -> texture audit for the exported part models (models-v7 规范检查).

Rule (see tools/blender/README.md「建模流程规范」): every face of a part model must be covered by a texture that was
designed for it.  Concretely, per part glTF (`data/models/<partId>/<partId>.gltf`, LOD0):

  * `<part>_body`  faces must use the wrapping body map with the coherent cylindrical projection
                   (v == z / height, u in 0..1 around the island axis) - even when the face is horizontal.
                   A face that silently falls back to the planar top-down patch fails this check.
  * `<part>_caps`  faces must use the dedicated radial cap map (planar disc UV: u = x/(2R)+0.5, v = y/(2R)+0.5).
  * `<part>_inner` faces must use the dedicated inner-floor map (same planar disc UV).
  * untextured hardware materials (Accent / Copper / Steel / Pipe) are allowed on the accent object only.
  * any other material / unmapped face is a violation.

Run:

    blender --background --factory-startup --python tools/blender/audit_part_textures.py

Exit code 0 = every part passes, 1 = at least one violation.
"""

import os
import sys

import bpy

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import build_parts as bp  # noqa: E402

MODEL_DIR = os.path.abspath("data/models")
PARTS = [
    "tsp-engine-3m",
    "tsp-tank-3m",
    "tsp-control-3m",
    "tsp-nose-3m",
    "tsp-battery-3m",
    "tsp-reactionwheel-3m",
    "tsp-separator-3m",
    "tsp-hot-separator-3m",
    "tsp-side-separator-3m",
]
UNTEXTURED = ("Accent", "Copper", "Steel", "Pipe")
TOL = 2.0e-3


def audit_part(part_id):
    path = os.path.join(MODEL_DIR, part_id, f"{part_id}.gltf")
    if not os.path.isfile(path):
        return [f"missing model {path}"], {}
    height, radius = bp.UV_BOUNDS[part_id]
    bpy.ops.wm.read_factory_settings(use_empty=True)
    bpy.ops.import_scene.gltf(filepath=path)

    counts = {}
    bad = []
    for obj in bpy.context.scene.objects:
        if obj.type != "MESH":
            continue
        me = obj.data
        mw = obj.matrix_world
        uv_layer = me.uv_layers.active
        if uv_layer is None:
            bad.append((obj.name, "<no uv layer>", 0))
            continue
        for poly in me.polygons:
            mat = me.materials[poly.material_index].name if me.materials else "<none>"
            key = mat
            counts[key] = counts.get(key, 0) + 1
            planar_ok = True
            cyl_ok = True
            box_ok = True
            for li in poly.loop_indices:
                v = mw @ me.vertices[me.loops[li].vertex_index].co
                u, w = uv_layer.data[li].uv
                # cylindrical u is angle/tau + 0.5; faces crossing the u=1 seam are lifted by +1 (map repeats), so u may reach ~2
                if abs(w - v.z / height) > TOL or u < -TOL or u > 2.0 + TOL:
                    cyl_ok = False
                if abs(u - (v.x / (2.0 * radius) + 0.5)) > TOL or abs(w - (v.y / (2.0 * radius) + 0.5)) > TOL:
                    planar_ok = False
                # side-separator box projection: one of the three planar charts must match (x face / y face / horizontal)
                face_x = abs(u - (v.y / (2.0 * radius) + 0.5)) <= TOL and abs(w - v.z / height) <= TOL
                face_y = abs(u - (v.x / (2.0 * radius) + 0.5)) <= TOL and abs(w - v.z / height) <= TOL
                face_z = abs(u - ((v.x + 0.20) / (2.0 * radius) + 0.5)) <= TOL and abs(w - v.y / (2.0 * radius) + 0.5 - 1.0) <= TOL
                if not (face_x or face_y or face_z):
                    box_ok = False
            if mat == f"{part_id}_body":
                ok = box_ok if part_id == "tsp-side-separator-3m" else cyl_ok
            elif mat in (f"{part_id}_caps", f"{part_id}_inner"):
                ok = planar_ok
            elif mat in UNTEXTURED:
                ok = obj.name.endswith("_accent")
            else:
                ok = False
            if not ok:
                bad.append((obj.name, mat, poly.index))
    # collapse violations into (object, material) -> count
    summary = {}
    for obj_name, mat, _ in bad:
        summary[(obj_name, mat)] = summary.get((obj_name, mat), 0) + 1
    return [f"{o}: {m} x{n}" for (o, m), n in sorted(summary.items())], counts


def main():
    failures = 0
    for part_id in PARTS:
        problems, counts = audit_part(part_id)
        detail = ", ".join(f"{k}={v}" for k, v in sorted(counts.items()))
        if problems:
            failures += 1
            print(f"AUDIT FAIL {part_id}: {detail}")
            for p in problems:
                print(f"    {p}")
        else:
            print(f"AUDIT PASS {part_id}: {detail}")
    print(f"AUDIT {'PASS' if failures == 0 else 'FAIL'} ({failures} part(s) with violations)")
    if failures:
        sys.exit(1)


if __name__ == "__main__":
    main()