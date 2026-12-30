#!/usr/bin/env python3
"""Extracts Waterfall plume templates into src/TSP.Render/Plumes/WaterfallTemplateData.cs.

The plume refactor ports the Waterfall mod's own template data instead of re-authoring it:

  * Waterfall (https://github.com/KSPModStewards/Waterfall, commit c232b67) - the stock templates
    GameData/Waterfall/Templates/waterfall-*-lower-*/upper-*.cfg, plus their `fx-cylinder` model with the
    `Waterfall/Additive (Dynamic)` shader.
  * RealismOverhaul (https://github.com/KSP-RO/RealismOverhaul, commit 5297519) - the RO SRM template
    GameData/RealismOverhaul/Waterfall_Configs/_Templates/rowaterfall-srm-vac-1.cfg, because ROEngines pairs its
    solid motors with RO's templates (ROEngines/Waterfall/SRM/Castor30.cfg -> rowaterfall-srm-vac-1).

What is kept from each template's EFFECT blocks:
  * effects that use `Waterfall/FX/fx-cylinder` + `Waterfall/Additive (Dynamic)` (the shader workflow). Skinned
    mesh effects (fx-complex-plume-1, fx-simple-shock-1, ...), the distortion cones, point lights, particle
    systems and the `Additive Directional` shader are dropped: this renderer only carries the dynamic-cylinder
    shader path.
  * the MODEL scaleOffset / positionOffset and every material property the dynamic shader reads, plus all
    FLOATMODIFIER / COLORMODIFIER / SCALEMODIFIER / POSITIONMODIFIER curves in their authored order.
  * `random` controllers are kept as such and evaluated at 0.5 (the middle of their range) by the runtime; the
    per-instance Perlin jitter Waterfall adds for useRandomness is not reproduced so renders stay deterministic.

Usage:
  python tools/WaterfallTemplates/extract_templates.py \
      --waterfall _scratch/Waterfall-master --ro _scratch/ro-templates \
      --out src/TSP.Render/Plumes/WaterfallTemplateData.cs
"""
import argparse
import hashlib
import os
import sys

WATERFALL_COMMIT = "c232b6722496ec991fa0c6fbd87b0ad694b8eb49"
RO_COMMIT = "5297519fb47fda7acdb8a84a68107b5653ebcaed"

# (fuel, stage, source repo, path relative to repo root, reference radius)
# The reference radius is the radius (in template units) of the template's main plume cylinder, read from the
# template's own scaleOffset (e.g. 0.21 for kerolox-lower-1's `plume`, 0.75 for the hydrolox-lower-4 / UDMH-NTO
# MainPlumeDyn cylinders). The runtime scales the whole template so that this cylinder's exit radius equals the
# engine's nozzle exit radius - the same relation ROEngines' per-engine `scale` produces (RD-107 1.285 with 0.21,
# LE-7 1.33 / RS-68 1.55 with 0.75, RL10 0.795 with 0.49).
TEMPLATES = [
    ("Kerosene", "Lower", "waterfall", "GameData/Waterfall/Templates/waterfall-kerolox-lower-1.cfg", 0.21),
    ("Kerosene", "Upper", "waterfall", "GameData/Waterfall/Templates/waterfall-kerolox-upper-1.cfg", 0.22),
    ("Hydrolox", "Upper", "waterfall", "GameData/Waterfall/Templates/waterfall-hydrolox-upper-1.cfg", 0.49),
    # Hydrolox lower stage uses waterfall-hydrolox-lower-4: its complex shock cones (shockMain/shock01 + the
    # downstream MainPlumeDyn ladder at z0 = 2.5/4/5.5/6/8.5) and the long MainPlume are what give the sea-level
    # hydrolox plume its Mach disks and long tail. Its warm (red/orange) tints are authored for KSP; the game's
    # hydrolox plume is kept near colourless blue-white (see tint_for_fuel).
    ("Hydrolox", "Lower", "waterfall", "GameData/Waterfall/Templates/waterfall-hydrolox-lower-4.cfg", 0.75),
    ("Methalox", "Lower", "waterfall", "GameData/Waterfall/Templates/waterfall-methalox-lower-raptor-1.cfg", 0.75),
    ("Methalox", "Upper", "waterfall", "GameData/Waterfall/Templates/waterfall-methalox-upper-1.cfg", 0.46),
    ("Hypergolic", "Lower", "waterfall", "GameData/Waterfall/Templates/waterfall-hypergolic-UDMH-NTO-lower-1.cfg", 0.75),
    ("Hypergolic", "Upper", "waterfall", "GameData/Waterfall/Templates/waterfall-hypergolic-UDMH-NTO-upper-1.cfg", 0.65),
    ("Solid", "Lower", "ro", "rowaterfall-srm-vac-1.cfg", 1.0),
    ("Solid", "Upper", "ro", "rowaterfall-srm-vac-1.cfg", 1.0),
]

# Effects dropped by name on top of the fx-cylinder + Additive (Dynamic) filter (see emit_template for why).
#   * throttleFX - spool-up flash, draws a huge hollow warm cone/ring around the nozzle while throttle < 0.45.
#   * plume1     - a short, hollow inverted-Fresnel cylinder sitting at the nozzle plane (the "exit collar"):
#                  with FresnelInvert it renders as a hard-edged floating ring/disc around the bell.
#   * plume1blue - hydrolox-lower-4's vacuum expansion haze: a fast circumferentially scrolling (SpeedX 116,
#                  TileX 4) blue layer whose ExpandBounded jumps to 15 in vacuum, so it draws a broad spinning
#                  blue band all around the plume.
DROPPED_EFFECT_NAMES = {"throttleFX", "plume1", "plume1blue"}

# Hydrolox vacuum layers (hydrolox-lower-4 / hydrolox-upper-1 `plume2`, `plume2-2`): in vacuum the brightness
# curves of the atmosphere layers go to zero and these two layers ARE the whole visible plume. Waterfall scrolls
# their tile noise along the plume axis at _SpeedY = 70 (Unity _Time.x = t / 20 -> 3.5 texture periods per second)
# with a strong contrast (Noise 3.0 / 4.97) that also drives the Fresnel exponent, so the plume flickers and
# wanders frame to frame. Tone it down to a gentle shimmer (it should still read as a running engine, just steady):
# Noise 0.9 keeps a visible texture modulation, SpeedY 10 is ~0.25 texture periods per second. Geometry, tints and
# the modifier curves are left untouched.
STEADY_VACUUM_EFFECTS = {"plume2", "plume2-2"}
STEADY_VACUUM_NOISE = 0.9
STEADY_VACUUM_SPEED_Y = 10.0

FLOAT_PROPERTIES = {
    "_ExpandOffset": "ExpandOffset",
    "_ExpandLinear": "ExpandLinear",
    "_ExpandSquare": "ExpandSquare",
    "_ExpandBounded": "ExpandBounded",
    "_Falloff": "Falloff",
    "_FalloffStart": "FalloffStart",
    "_TintFalloff": "TintFalloff",
    "_Brightness": "Brightness",
    "_Fresnel": "Fresnel",
    "_FresnelInvert": "FresnelInvert",
    "_Noise": "Noise",
    "_FadeIn": "FadeIn",
    "_FadeOut": "FadeOut",
    "_Symmetry": "Symmetry",
    "_SymmetryStrength": "SymmetryStrength",
    "_SpeedX": "SpeedX",
    "_SpeedY": "SpeedY",
    "_TileX": "TileX",
    "_TileY": "TileY",
    "_Seed": "Seed",
    "_ClipBrightness": "ClipBrightness",
}

COLOR_PROPERTIES = {"_StartTint": "StartTint", "_EndTint": "EndTint"}

# Defaults from the Properties block of Source/ShaderLab/Additive Dynamic.shader.
FLOAT_DEFAULTS = {
    "ExpandOffset": 0.0, "ExpandLinear": 0.0, "ExpandSquare": 0.0, "ExpandBounded": 0.0,
    "Falloff": 0.0, "FalloffStart": 0.0, "TintFalloff": 0.0, "Brightness": 1.0,
    "Fresnel": 0.0, "FresnelInvert": 0.0, "Noise": 0.0, "FadeIn": 0.0, "FadeOut": 0.0,
    "Symmetry": 0.0, "SymmetryStrength": 1.0, "SpeedX": 0.0, "SpeedY": 1.0,
    "TileX": 1.0, "TileY": 1.0, "Seed": 1.0, "ClipBrightness": 50.0,
}

CTRL = {"atmosphereDepth": "AtmosphereDepth", "throttle": "Throttle", "random": "Random"}
COMBINE = {"REPLACE": "Replace", "ADD": "Add", "MULTIPLY": "Multiply", "SUBTRACT": "Subtract"}


class Node:
    def __init__(self, name):
        self.name = name
        self.values = {}
        self.nodes = []

    def get(self, key, default=None):
        return self.values.get(key, default)

    def subs(self, name):
        return [n for n in self.nodes if n.name == name]

    def first(self, name):
        for n in self.nodes:
            if n.name == name:
                return n
        return None


def parse_cfg(text):
    root = Node("ROOT")
    stack = [root]
    i, n = 0, len(text)
    while i < n:
        while i < n and text[i] in " \t\r\n":
            i += 1
        if i >= n:
            break
        if text[i:i + 2] == "//":
            j = text.find("\n", i)
            i = n if j < 0 else j + 1
            continue
        if text[i] == "}":
            if len(stack) > 1:
                stack.pop()
            i += 1
            continue
        j = i
        while j < n and text[j] not in " \t\r\n={}":
            j += 1
        tok = text[i:j]
        i = j
        while i < n and text[i] in " \t\r\n":
            i += 1
        if i < n and text[i] == "=":
            i += 1
            j = i
            while j < n and text[j] not in "\r\n}":
                if text[j:j + 2] == "//":
                    break
                j += 1
            val = text[i:j].strip()
            if tok in stack[-1].values:
                stack[-1].values[tok] += "\n" + val
            else:
                stack[-1].values[tok] = val
            i = j
        elif i < n and text[i] == "{":
            node = Node(tok)
            stack[-1].nodes.append(node)
            stack.append(node)
            i += 1
    return root


def float_list(s):
    return [float(x) for x in s.replace(",", " ").split()]


def curve_string(curve_node):
    """Returns the canonical 't,v,inT,outT;...' text of a floatCurve/xCurve node."""
    if curve_node is None:
        return ""
    raw = curve_node.get("key", "")
    keys = []
    for line in raw.split("\n"):
        line = line.strip()
        if not line:
            continue
        if line.startswith("key"):
            line = line.split("=", 1)[1].strip()
        parts = line.split()
        t = float(parts[0]) if len(parts) > 0 else 0.0
        v = float(parts[1]) if len(parts) > 1 else 0.0
        it = float(parts[2]) if len(parts) > 2 else 0.0
        ot = float(parts[3]) if len(parts) > 3 else 0.0
        keys.append((t, v, it, ot))
    keys.sort(key=lambda k: k[0])
    return ";".join(f"{t:g},{v:g},{it:g},{ot:g}" for t, v, it, ot in keys)


def fmt(x):
    s = f"{float(x):.9g}"
    if "e" in s or "E" in s or "." not in s:
        s = f"{float(x):.9f}".rstrip("0")
        if s.endswith("."):
            s += "0"
    return s + "f"


# Blue-white hydrolox palette: a hydrolox exhaust is nearly colourless with a faint blue tint. Waterfall's own
# hydrolox lower templates tint part of the plume red/orange at sea level by design (lower-4: "colour change from
# red at sl to blue in vac"), which reads as a multi-coloured flame. For Hydrolox every warm (R > B) tint is
# remapped onto this cool ramp at the same relative luminance, so bright layers stay bright but come out blue-white.
HYDROLOX_BLUE = (0.50, 0.68, 1.0)
HYDROLOX_BLUE_LUM = 0.2126 * HYDROLOX_BLUE[0] + 0.7152 * HYDROLOX_BLUE[1] + 0.0722 * HYDROLOX_BLUE[2]


def tint_for_fuel(rgb_linear, fuel):
    if fuel != "Hydrolox":
        return rgb_linear
    r, g, b = rgb_linear
    if r <= b:
        return rgb_linear
    lum = 0.2126 * r + 0.7152 * g + 0.0722 * b
    scale = lum / HYDROLOX_BLUE_LUM
    return [max(0.0, min(1.0, c * scale)) for c in HYDROLOX_BLUE]


def srgb_to_linear(rgb):
    # The cfg stores _StartTint / _EndTint as sRGB colours (Unity Color properties). KSP runs in linear colour space,
    # where Unity converts Color properties from sRGB to linear before they reach the shader, so the template's
    # tints must be linearised the same way here: the renderer works in linear radiance end to end.
    out = []
    for c in rgb:
        c = max(0.0, min(1.0, float(c)))
        out.append(c / 12.92 if c <= 0.04045 else ((c + 0.055) / 1.055) ** 2.4)
    return out


def seed_for(template_name, effect_name):
    digest = hashlib.sha256(f"{template_name}/{effect_name}".encode()).digest()
    value = int.from_bytes(digest[:4], "little") / 0xFFFFFFFF
    return (value * 2.0) - 1.0


def emit_template(root, fuel, stage, repo, rel_path, reference_scale):
    cfg = parse_cfg(open(root, encoding="utf-8-sig", errors="replace").read())
    template = None
    for node in cfg.nodes:
        if node.name.upper() == "EFFECTTEMPLATE":
            template = node
            break
    if template is None:
        raise SystemExit(f"no EFFECTTEMPLATE in {root}")
    template_name = template.get("templateName")
    if repo == "waterfall":
        url = f"https://github.com/KSPModStewards/Waterfall/blob/{WATERFALL_COMMIT}/{rel_path}"
    else:
        url = f"https://github.com/KSP-RO/RealismOverhaul/blob/{RO_COMMIT}/{rel_path}"

    lines = []
    lines.append("        new WaterfallTemplateDef(")
    lines.append(f'            "{template_name}",')
    lines.append(f"            FuelType.{fuel},")
    lines.append(f"            WaterfallStage.{stage},")
    lines.append(f"            {fmt(reference_scale)},")
    lines.append(f'            "{url}",')
    lines.append("            new WaterfallEffectDef[]")
    lines.append("            {")

    kept = 0
    dropped = 0
    for eff in template.subs("EFFECT"):
        model = eff.first("MODEL")
        if model is None:
            continue
        materials = model.subs("MATERIAL")
        mat = materials[0] if materials else None
        shader = mat.get("shader") if mat is not None else None
        path = model.get("path", "")
        if "fx-cylinder" not in path or shader != "Waterfall/Additive (Dynamic)":
            dropped += 1
            continue
        name = eff.get("name")
        # `throttleFX` is Waterfall's spool-up flash: a huge, warm-coloured hollow cone (scale up to 20x long)
        # whose brightness peaks around throttle 0.2 and is zero above 0.45. In our ignition transient the throttle
        # sweeps straight through that window, so it draws one big ring hovering around the nozzle, which reads as
        # an artifact rather than a flash. Not carried over.
        if name in DROPPED_EFFECT_NAMES:
            dropped += 1
            continue
        scale = float_list(model.get("scaleOffset", "1,1,1"))
        pos = float_list(model.get("positionOffset", "0,0,0"))

        floats = {}
        for c in mat.subs("FLOAT"):
            prop = FLOAT_PROPERTIES.get(c.get("floatName"))
            if prop is None:
                continue  # e.g. the template typos _Fallof / _TintFallof, or properties the dynamic shader never reads
            floats[prop] = float(c.get("value"))
        for prop, default in FLOAT_DEFAULTS.items():
            floats.setdefault(prop, default)

        if fuel == "Hydrolox" and name in STEADY_VACUUM_EFFECTS:
            floats["Noise"] = STEADY_VACUUM_NOISE
            floats["SpeedY"] = STEADY_VACUUM_SPEED_Y

        colors = {"StartTint": [1.0, 1.0, 1.0], "EndTint": [1.0, 1.0, 1.0]}
        for c in mat.subs("COLOR"):
            prop = COLOR_PROPERTIES.get(c.get("colorName"))
            if prop is None:
                continue
            rgba = float_list(c.get("colorValue", "1,1,1,1"))
            colors[prop] = rgba[:3]

        modifiers = []
        for kind in ("FLOATMODIFIER", "COLORMODIFIER", "SCALEMODIFIER", "POSITIONMODIFIER"):
            for mod in eff.subs(kind):
                transform = mod.get("transformName", "")
                if transform not in ("Cylinder", "Waterfall/FX/fx-cylinder(Clone)", ""):
                    continue
                ctrl = CTRL.get(mod.get("controllerName"))
                if ctrl is None:
                    continue
                mode = COMBINE.get(mod.get("combinationType", "REPLACE"))
                if mode is None:
                    continue
                if kind == "FLOATMODIFIER":
                    prop_name = mod.get("floatName")
                    prop = FLOAT_PROPERTIES.get(prop_name)
                    if prop is None:
                        continue
                    curve = curve_string(mod.first("floatCurve"))
                    modifiers.append(
                        f'                WaterfallModifier.Float(WaterfallController.{ctrl}, '
                        f'WaterfallCombine.{mode}, WaterfallFloatProperty.{prop}, "{curve}"),'
                    )
                elif kind == "COLORMODIFIER":
                    prop = COLOR_PROPERTIES.get(mod.get("colorName"))
                    if prop is None:
                        continue
                    r = curve_string(mod.first("rCurve"))
                    g = curve_string(mod.first("gCurve"))
                    b = curve_string(mod.first("bCurve"))
                    modifiers.append(
                        f'                WaterfallModifier.Color(WaterfallController.{ctrl}, '
                        f'WaterfallCombine.{mode}, WaterfallColorProperty.{prop}, "{r}", "{g}", "{b}"),'
                    )
                elif kind == "SCALEMODIFIER":
                    x = curve_string(mod.first("xCurve"))
                    y = curve_string(mod.first("yCurve"))
                    z = curve_string(mod.first("zCurve"))
                    modifiers.append(
                        f'                WaterfallModifier.Scale(WaterfallController.{ctrl}, '
                        f'WaterfallCombine.{mode}, "{x}", "{y}", "{z}"),'
                    )
                else:
                    x = curve_string(mod.first("xCurve"))
                    y = curve_string(mod.first("yCurve"))
                    z = curve_string(mod.first("zCurve"))
                    modifiers.append(
                        f'                WaterfallModifier.Position(WaterfallController.{ctrl}, '
                        f'WaterfallCombine.{mode}, "{x}", "{y}", "{z}"),'
                    )

        lines.append("                new WaterfallEffectDef")
        lines.append("                {")
        lines.append(f'                    Name = "{name}",')
        lines.append(f"                    Scale = new float3({fmt(scale[0])}, {fmt(scale[1])}, {fmt(scale[2])}),")
        lines.append(f"                    Position = new float3({fmt(pos[0])}, {fmt(pos[1])}, {fmt(pos[2])}),")
        c0 = tint_for_fuel(srgb_to_linear(colors["StartTint"]), fuel)
        c1 = tint_for_fuel(srgb_to_linear(colors["EndTint"]), fuel)
        lines.append(f"                    StartTint = new float3({fmt(c0[0])}, {fmt(c0[1])}, {fmt(c0[2])}),")
        lines.append(f"                    EndTint = new float3({fmt(c1[0])}, {fmt(c1[1])}, {fmt(c1[2])}),")
        ordered = [
            "ExpandOffset", "ExpandLinear", "ExpandSquare", "ExpandBounded",
            "Falloff", "FalloffStart", "TintFalloff", "Brightness",
            "Fresnel", "FresnelInvert", "Noise",
            "FadeIn", "FadeOut", "Symmetry", "SymmetryStrength",
            "SpeedX", "SpeedY", "TileX", "TileY", "ClipBrightness",
        ]
        for i in range(0, len(ordered), 4):
            chunk = ordered[i:i + 4]
            lines.append("                    " + " ".join(f"{p} = {fmt(floats[p])}," for p in chunk))
        lines.append(f"                    Seed = {fmt(seed_for(template_name, name))},")
        if modifiers:
            lines.append("                    Modifiers = new WaterfallModifier[]")
            lines.append("                    {")
            lines.extend(modifiers)
            lines.append("                    },")
        lines.append("                },")
        kept += 1
    lines.append("            }")
    lines.append("        ),")
    print(f"{template_name}: kept {kept} fx-cylinder effects, dropped {dropped} other effects", file=sys.stderr)
    return "\n".join(lines)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--waterfall", default="_scratch/Waterfall-master")
    ap.add_argument("--ro", default="_scratch/ro-templates")
    ap.add_argument("--out", default="src/TSP.Render/Plumes/WaterfallTemplateData.cs")
    args = ap.parse_args()

    body = []
    for fuel, stage, repo, rel, reference_scale in TEMPLATES:
        if repo == "waterfall":
            path = os.path.join(args.waterfall, rel)
        else:
            path = os.path.join(args.ro, os.path.basename(rel))
        body.append(emit_template(path, fuel, stage, repo, rel, reference_scale))

    header = f'''// <auto-generated>
//     Generated by tools/WaterfallTemplates/extract_templates.py from the Waterfall and RealismOverhaul templates.
//     Do not edit by hand: re-run the generator instead.
//
//     Sources (see docs/adr/0013-waterfall-template-plume.md):
//       Waterfall        https://github.com/KSPModStewards/Waterfall        @ {WATERFALL_COMMIT}
//       RealismOverhaul  https://github.com/KSP-RO/RealismOverhaul          @ {RO_COMMIT}
//       ROEngines        https://github.com/KSP-RO/ROEngines                (template/stage pairing reference)
//
//     Only the `Waterfall/FX/fx-cylinder` + `Waterfall/Additive (Dynamic)` effects are carried over: the
//     skinned-mesh effects, distortion cones, lights and particles of the original templates are not part of
//     this renderer's shader path. Curves are the original cfg keys as "t,v,inTangent,outTangent;..." strings.
// </auto-generated>

using Brutal.Numerics;

namespace TSP.Render;

internal static class WaterfallTemplateData
{{
    public static readonly WaterfallTemplateDef[] Templates =
    [
{chr(10).join(body)}
    ];
}}
'''
    with open(args.out, "w", encoding="utf-8", newline="\n") as f:
        f.write(header)
    print(f"wrote {args.out}")


if __name__ == "__main__":
    main()