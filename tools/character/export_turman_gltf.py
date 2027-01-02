"""Exports turman.blend as a 3-level LOD glTF_SEPARATE character set for the TSP runtime.

Non-destructive: the .blend is never saved. LOD1/LOD2 are produced by temporarily adding a Decimate
(COLLAPSE, triangulate) modifier after the Armature, exporting, then removing the modifier again.
LOD0 carries the skin + all actions; LOD1/LOD2 carry the skin only (no duplicated animations) and
reference the same external PNG files so GltfImporter.LoadShared reuses one texture slot set.

Usage (from the repository root):
    D:\\Blender\\blender.exe -b data\\characters\\turman.blend --python tools\\character\\export_turman_gltf.py -- data\\characters\\turman
"""

import json
import os
import struct
import sys

import bpy

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from animate_turman import author_animations  # noqa: E402

REQUIRED_CLIPS = ("Walk", "Idle", "Jump")

LODS = [
    ("turman", None),
    ("turman_lod1", 0.45),
    ("turman_lod2", 0.20),
]


def parse_args():
    argv = sys.argv
    if "--" in argv:
        argv = argv[argv.index("--") + 1 :]
    else:
        argv = []
    out_dir = argv[0] if argv else os.path.join("data", "characters", "turman")
    return out_dir


def find_objects():
    mesh_obj = bpy.data.objects.get("mesh_0")
    if mesh_obj is None:
        mesh_obj = next(o for o in bpy.data.objects if o.type == "MESH")
    arm_obj = bpy.data.objects.get("Turman_Rig")
    if arm_obj is None:
        arm_obj = next(o for o in bpy.data.objects if o.type == "ARMATURE")
    return mesh_obj, arm_obj


def export_lod(mesh_obj, arm_obj, out_dir, name, ratio, has_animation):
    filepath = os.path.join(out_dir, name + ".gltf")
    modifier = None
    if ratio is not None:
        modifier = mesh_obj.modifiers.new(name="LOD_Decimate", type="DECIMATE")
        modifier.decimate_type = "COLLAPSE"
        modifier.ratio = ratio
        modifier.use_collapse_triangulate = True

    bpy.ops.object.select_all(action="DESELECT")
    mesh_obj.select_set(True)
    arm_obj.select_set(True)
    bpy.context.view_layer.objects.active = arm_obj

    kwargs = dict(
        filepath=filepath,
        export_format="GLTF_SEPARATE",
        use_selection=True,
        export_yup=True,
        export_apply=True,
        export_skins=True,
        export_materials="EXPORT",
        export_animations=has_animation,
    )
    if has_animation:
        kwargs.update(
            export_animation_mode="ACTIONS",
            export_frame_range=False,
            export_force_sampling=True,
            export_anim_slide_to_zero=True,
        )

    try:
        bpy.ops.export_scene.gltf(**kwargs)
    finally:
        if modifier is not None:
            mesh_obj.modifiers.remove(modifier)


def read_gltf(path):
    with open(path, "r", encoding="utf-8") as handle:
        return json.load(handle)


def main():
    out_dir = parse_args()
    os.makedirs(out_dir, exist_ok=True)

    mesh_obj, arm_obj = find_objects()

    # The helmet shell is an open shell seen through the clear visor: from the front the rear shell's inner
    # surface is a back face. With Blender's Backface Culling flag on (the .blend has it on Helmet_Material)
    # the glTF material is exported single-sided and the rear shell vanishes when viewed through the glass —
    # the background shows through the helmet. Turn culling off in memory for the export only; the .blend on
    # disk is never saved.
    for material in bpy.data.materials:
        if material.name.startswith("Helmet_"):
            material.use_backface_culling = False

    # Author the procedural Idle (breathing loop) and Jump actions in memory; Walk stays as authored in
    # the .blend. Nothing is saved back to the .blend.
    authored = author_animations(arm_obj, mesh_obj)
    print(f"[export] mesh={mesh_obj.name} armature={arm_obj.name} actions={authored}")

    for name, ratio in LODS:
        export_lod(mesh_obj, arm_obj, out_dir, name, ratio, has_animation=(ratio is None))

    # ── Validation ──────────────────────────────────────────────────────────
    documents = {}
    image_uris = {}
    joints0 = None
    for name, ratio in LODS:
        path = os.path.join(out_dir, name + ".gltf")
        if not os.path.isfile(path):
            raise RuntimeError(f"missing export: {path}")
        doc = read_gltf(path)
        documents[name] = doc

        skins = doc.get("skins", [])
        if not skins:
            raise RuntimeError(f"{name}: exported gltf has no skins")
        joints = [doc["nodes"][i].get("name") for i in skins[0]["joints"]]
        if "inverseBindMatrices" not in skins[0]:
            raise RuntimeError(f"{name}: skin has no inverseBindMatrices")
        if joints0 is None:
            joints0 = set(joints)
        elif not set(joints).issubset(joints0):
            raise RuntimeError(f"{name}: joint names are not a subset of LOD0 joints")

        animations = doc.get("animations", [])
        if ratio is None:
            if not animations:
                raise RuntimeError("LOD0: exported gltf has no animations")
            clip_names = sorted(a.get("name") for a in animations)
            missing = [clip for clip in REQUIRED_CLIPS if clip not in clip_names]
            if missing:
                raise RuntimeError(f"LOD0: missing clips {missing} (got {clip_names})")
        elif animations:
            raise RuntimeError(f"{name}: LOD file unexpectedly carries animations")

        uris = []
        for image in doc.get("images", []):
            if "uri" not in image:
                raise RuntimeError(f"{name}: image is embedded (expected external URI)")
            if image["uri"].startswith("data:"):
                raise RuntimeError(f"{name}: image is a data URI")
            uris.append(image["uri"])
        image_uris[name] = uris

        # Helmet shell must be double-sided: its inner surface is visible through the transparent visor.
        helmet = next((m for m in doc.get("materials", []) if m.get("name") == "Helmet_Material"), None)
        if helmet is None:
            raise RuntimeError(f"{name}: Helmet_Material missing from exported materials")
        if not helmet.get("doubleSided", False):
            raise RuntimeError(f"{name}: Helmet_Material must be doubleSided (inner shell visible through visor)")

        tris = 0
        verts = 0
        accessors = doc.get("accessors", [])
        for mesh in doc.get("meshes", []):
            for primitive in mesh.get("primitives", []):
                verts += accessors[primitive["attributes"]["POSITION"]]["count"]
                tris += accessors[primitive["indices"]]["count"] // 3

        print(
            f"[export] {name}: tris={tris} verts={verts} skins={len(skins)} joints={len(joints)} "
            f"animations={[a.get('name') for a in animations]} images={uris}"
        )

    if not (image_uris["turman"] == image_uris["turman_lod1"] == image_uris["turman_lod2"]):
        raise RuntimeError(f"LOD files reference different images: {image_uris}")

    # Final integrity: every referenced bin and image file exists on disk.
    for name, doc in documents.items():
        for buffer in doc.get("buffers", []):
            buffer_path = os.path.join(out_dir, buffer["uri"])
            if not os.path.isfile(buffer_path):
                raise RuntimeError(f"{name}: missing buffer file {buffer_path}")
        for image in doc.get("images", []):
            image_path = os.path.join(out_dir, image["uri"])
            if not os.path.isfile(image_path):
                raise RuntimeError(f"{name}: missing image file {image_path}")

    print("[export] OK: 3 LOD levels, shared external textures, skin on every level")


if __name__ == "__main__":
    main()
