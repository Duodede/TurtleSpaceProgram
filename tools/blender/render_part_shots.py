"""Render one artifact preview per part model into artifacts/screenshots/parts/<partId>.png.

Rule (see tools/blender/README.md): whenever a part model is added or changed, re-run this script so every
part has one fixed, auto-framed 3/4 preview in artifacts/screenshots/parts/ for visual review.

    blender --background --factory-startup --python tools/blender/render_part_shots.py
"""

import math
import os

import bpy
from mathutils import Vector

MODEL_DIR = os.path.abspath("data/models")
OUT_DIR = os.path.abspath("artifacts/screenshots/parts")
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


def setup_scene():
    bpy.ops.wm.read_factory_settings(use_empty=True)
    scene = bpy.context.scene
    scene.render.engine = "CYCLES"
    scene.cycles.device = "CPU"
    scene.cycles.samples = 24
    scene.render.image_settings.file_format = "PNG"
    world = bpy.data.worlds.new("W")
    scene.world = world
    world.use_nodes = True
    bg = world.node_tree.nodes["Background"]
    bg.inputs[0].default_value = (0.035, 0.047, 0.075, 1.0)
    bg.inputs[1].default_value = 1.0
    for kind, loc, energy, rot, size in (
        ("SUN", (0, 0, 10), 3.0, (math.radians(55), 0, math.radians(-35)), 0),
        ("AREA", (9, -10, 8), 2600, (math.radians(68), 0, math.radians(40)), 12),
        ("AREA", (-8, -9, 9), 1200, (math.radians(65), 0, math.radians(-45)), 10),
    ):
        bpy.ops.object.light_add(type=kind, location=loc, rotation=rot)
        light = bpy.context.active_object
        light.data.energy = energy
        if kind == "AREA":
            light.data.size = size
    bpy.ops.object.camera_add()
    cam = bpy.context.active_object
    scene.camera = cam
    return scene, cam


def import_part(part_id):
    path = os.path.join(MODEL_DIR, part_id, f"{part_id}.gltf")
    before = set(bpy.data.objects)
    bpy.ops.import_scene.gltf(filepath=path)
    return list(set(bpy.data.objects) - before)


def bounds(objects):
    bpy.context.view_layer.update()
    lo = Vector((1e9, 1e9, 1e9))
    hi = Vector((-1e9, -1e9, -1e9))
    for obj in objects:
        if obj.type != "MESH":
            continue
        for corner in obj.bound_box:
            p = obj.matrix_world @ Vector(corner)
            lo.x, lo.y, lo.z = min(lo.x, p.x), min(lo.y, p.y), min(lo.z, p.z)
            hi.x, hi.y, hi.z = max(hi.x, p.x), max(hi.y, p.y), max(hi.z, p.z)
    return (lo + hi) * 0.5, (hi - lo)


def main():
    os.makedirs(OUT_DIR, exist_ok=True)
    for part_id in PARTS:
        scene, cam = setup_scene()
        objects = import_part(part_id)
        center, size = bounds(objects)
        radius = max(size.x, size.y, size.z) * 0.5
        # Slightly flatten the camera for flat ring/separator parts, higher for tall cylinders.
        flat = size.z < max(size.x, size.y) * 0.35
        elevation = 0.50 if flat else 0.62
        dist = radius / math.tan(math.radians(19.8)) * 1.18
        direction = Vector((0.86, -1.55, elevation * 1.7)).normalized()
        cam.location = center + direction * dist
        cam.rotation_euler = (center - cam.location).to_track_quat("-Z", "Y").to_euler()
        cam.data.lens = 50
        scene.render.resolution_x = 768
        scene.render.resolution_y = 768
        scene.render.filepath = os.path.join(OUT_DIR, f"{part_id}.png")
        bpy.ops.render.render(write_still=True)
        print(f"PART_SHOT {part_id} -> {scene.render.filepath}")


if __name__ == "__main__":
    main()