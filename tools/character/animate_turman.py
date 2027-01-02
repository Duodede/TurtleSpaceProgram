"""Authors the procedural "Idle" and "Jump" actions for the turman rig (runs inside Blender).

Called by export_turman_gltf.py on the in-memory scene loaded from turman.blend; the .blend on disk is
never saved. The existing "Walk" action is left untouched.

Conventions (verified against the rig's rest pose, character faces -Y in Blender, +Z up):
  * thigh.L/R  local +X swings the leg backwards, -X lifts it forwards (hip flexion)
  * shin.L/R   local +X bends the knee (heel back)
  * foot.L/R   local +X points the toes down, -X lifts them (dorsiflexion)
  * spine/chest local +X leans the torso forwards
  * upper_arm  local -X swings the arm forwards/up, +X backwards; L -Z / R +Z raise the arm sideways
  * forearm    local -X bends the elbow
  * hips.location[1] is bone-local Y = world +Z (vertical)
Grounded keyframes are ground-snapped: the hips vertical offset is solved so the skinned mesh's lowest
vertex sits back on the rest-pose floor (feet stay planted). Airborne keyframes use explicit hip lifts.
"""

import math

import bpy
from mathutils import Euler, Vector

ALL_BONES = (
    "root",
    "hips",
    "spine",
    "chest",
    "head",
    "upper_arm.L",
    "forearm.L",
    "hand.L",
    "upper_arm.R",
    "forearm.R",
    "hand.R",
    "thigh.L",
    "shin.L",
    "foot.L",
    "thigh.R",
    "shin.R",
    "foot.R",
)


def _quat(rx, ry, rz):
    return Euler((math.radians(rx), math.radians(ry), math.radians(rz)), "XYZ").to_quaternion()


def _reset_pose(arm):
    for pb in arm.pose.bones:
        pb.rotation_mode = "QUATERNION"
        pb.rotation_quaternion = (1.0, 0.0, 0.0, 0.0)
        pb.location = (0.0, 0.0, 0.0)
        pb.scale = (1.0, 1.0, 1.0)


def _mesh_min_z(mesh_obj):
    depsgraph = bpy.context.evaluated_depsgraph_get()
    evaluated = mesh_obj.evaluated_get(depsgraph)
    mesh = evaluated.to_mesh()
    matrix = mesh_obj.matrix_world
    min_z = min((matrix @ v.co).z for v in mesh.vertices)
    evaluated.to_mesh_clear()
    return min_z


def _apply_pose(arm, pose, hips_lift=0.0, ground_snap=False, rest_min_z=0.0, mesh_obj=None):
    """pose: bone -> (rx, ry, rz) degrees in bone-local XYZ."""
    _reset_pose(arm)
    for bone, (rx, ry, rz) in pose.items():
        arm.pose.bones[bone].rotation_quaternion = _quat(rx, ry, rz)
    arm.pose.bones["hips"].location = (0.0, hips_lift, 0.0)
    bpy.context.view_layer.update()

    if ground_snap and mesh_obj is not None:
        min_z = _mesh_min_z(mesh_obj)
        arm.pose.bones["hips"].location[1] += rest_min_z - min_z
        bpy.context.view_layer.update()


def _build_action(arm, mesh_obj, name, keys, rest_min_z):
    """keys: list of (frame, pose_dict, options_dict)."""
    old = bpy.data.actions.get(name)
    if old is not None:
        bpy.data.actions.remove(old)

    action = bpy.data.actions.new(name)
    action.use_fake_user = True
    arm.animation_data_create()
    slot = action.slots.new(id_type="OBJECT", name=arm.name)
    arm.animation_data.action = action
    arm.animation_data.action_slot = slot

    resting = False
    for frame, pose, options in keys:
        ground_snap = options.get("ground_snap", False)
        hips_lift = options.get("hips_lift", 0.0)
        _apply_pose(arm, pose, hips_lift=hips_lift, ground_snap=ground_snap, rest_min_z=rest_min_z, mesh_obj=mesh_obj)
        for pb in arm.pose.bones:
            pb.keyframe_insert(data_path="rotation_quaternion", frame=frame)
        arm.pose.bones["hips"].keyframe_insert(data_path="location", frame=frame)
        if frame == 1:
            resting = True

    # Smooth, non-overshooting interpolation between keys.
    for layer in action.layers:
        for strip in layer.strips:
            for bag in strip.channelbags:
                for fcurve in bag.fcurves:
                    for point in fcurve.keyframe_points:
                        point.interpolation = "BEZIER"
                        point.handle_left_type = "AUTO_CLAMPED"
                        point.handle_right_type = "AUTO_CLAMPED"

    arm.animation_data.action = None
    print(f"[anim-author] action '{name}': frames {keys[0][0]}..{keys[-1][0]} "
          f"({(keys[-1][0] - keys[0][0]) / bpy.context.scene.render.fps:.3f}s), {len(keys)} keys")
    return action


# --------------------------------------------------------------------------- Idle (2.0 s loop @ 24 fps)
def _idle_pose(chest_pitch, spine_pitch, head_pitch, arm_x, arm_z_in, elbow, shoulder_out=0.0):
    return {
        "spine": (spine_pitch, 0.0, 0.0),
        "chest": (chest_pitch, 0.0, 0.0),
        "head": (head_pitch, 0.0, 0.0),
        "upper_arm.L": (arm_x, 0.0, arm_z_in - shoulder_out),
        "upper_arm.R": (arm_x, 0.0, -arm_z_in + shoulder_out),
        "forearm.L": (elbow, 0.0, 0.0),
        "forearm.R": (elbow, 0.0, 0.0),
    }


def _idle_keys():
    # Gentle breathing: chest lifts on the inhale, settles on the exhale, with a faint sway and arm drift.
    return [
        (1, _idle_pose(1.0, 1.5, -1.0, 1.0, 3.0, -7.0), {"ground_snap": True}),
        (13, _idle_pose(-1.6, 1.0, 0.2, 0.2, 3.5, -6.0, shoulder_out=0.8), {"ground_snap": True, "hips_lift": 0.0}),
        (25, _idle_pose(1.0, 1.5, -1.0, 1.0, 3.0, -7.0), {"ground_snap": True}),
        (37, _idle_pose(2.3, 2.1, -1.7, 2.4, 2.6, -8.5, shoulder_out=-0.5), {"ground_snap": True}),
        (49, _idle_pose(1.0, 1.5, -1.0, 1.0, 3.0, -7.0), {"ground_snap": True}),
    ]


# --------------------------------------------------------------------------- Jump (1.125 s @ 24 fps)
def _legs(thigh, shin, foot, **extra):
    pose = {
        "thigh.L": (thigh, 0.0, 0.0),
        "thigh.R": (thigh, 0.0, 0.0),
        "shin.L": (shin, 0.0, 0.0),
        "shin.R": (shin, 0.0, 0.0),
        "foot.L": (foot, 0.0, 0.0),
        "foot.R": (foot, 0.0, 0.0),
    }
    pose.update(extra)
    return pose


def _upper(spine, chest, head, arm_x, arm_out, elbow):
    """arm_out > 0 raises both arms sideways (L -Z / R +Z); arm_x < 0 swings them forwards/up."""
    return {
        "spine": (spine, 0.0, 0.0),
        "chest": (chest, 0.0, 0.0),
        "head": (head, 0.0, 0.0),
        "upper_arm.L": (arm_x, 0.0, -arm_out),
        "upper_arm.R": (arm_x, 0.0, arm_out),
        "forearm.L": (elbow, 0.0, 0.0),
        "forearm.R": (elbow, 0.0, 0.0),
    }


def _jump_keys():
    # 0.00 stand -> 0.125 crouch -> 0.25 push-off -> 0.46 rising -> 0.58 apex tuck -> 0.75 falling
    # -> 0.875 landing absorb -> 1.00 recover -> 1.125 stand.
    # Grounded keys ground-snap the hips (feet planted); airborne keys lift the hips explicitly.
    keys = []

    keys.append((1, {}, {"ground_snap": True}))

    pose = _legs(-62.0, 112.0, -50.0)
    pose.update(_upper(15.0, 11.0, -9.0, 40.0, 6.0, -18.0))
    keys.append((4, pose, {"ground_snap": True}))

    pose = _legs(-8.0, 8.0, 35.0)
    pose.update(_upper(-6.0, -4.0, 3.0, -125.0, 24.0, -10.0))
    keys.append((7, pose, {"hips_lift": 2.0}))

    pose = _legs(-55.0, 88.0, 18.0)
    pose.update(_upper(6.0, 4.0, -4.0, -70.0, 40.0, -25.0))
    keys.append((12, pose, {"hips_lift": 0.6}))

    pose = _legs(-78.0, 105.0, 18.0)
    pose.update(_upper(10.0, 6.0, -6.0, -30.0, 72.0, -30.0))
    keys.append((15, pose, {"hips_lift": 0.3}))

    pose = _legs(-20.0, 30.0, 22.0)
    pose.update(_upper(2.0, 2.0, 0.0, -15.0, 68.0, -15.0))
    keys.append((19, pose, {"hips_lift": 0.8}))

    pose = _legs(-66.0, 118.0, -52.0)
    pose.update(_upper(18.0, 12.0, -10.0, -55.0, 16.0, -35.0))
    keys.append((22, pose, {"ground_snap": True}))

    pose = _legs(-24.0, 42.0, -18.0)
    pose.update(_upper(6.0, 4.0, -3.0, -15.0, 4.0, -14.0))
    keys.append((25, pose, {"ground_snap": True}))

    keys.append((28, {}, {"ground_snap": True}))
    return keys


def author_animations(arm_obj, mesh_obj):
    """Creates/refreshes the Idle and Jump actions on the armature (in memory). Returns their names."""
    _reset_pose(arm_obj)
    bpy.context.view_layer.update()
    rest_min_z = _mesh_min_z(mesh_obj)
    print(f"[anim-author] rest mesh min z = {rest_min_z:.3f}")

    _build_action(arm_obj, mesh_obj, "Idle", _idle_keys(), rest_min_z)
    _build_action(arm_obj, mesh_obj, "Jump", _jump_keys(), rest_min_z)

    _reset_pose(arm_obj)
    bpy.context.view_layer.update()
    return ["Walk", "Idle", "Jump"]
