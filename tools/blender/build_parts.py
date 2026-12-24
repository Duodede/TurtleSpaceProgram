"""Build the four placeholder rocket parts as glTF (.gltf + .bin + textures).

Run with Blender in background mode:

    blender --background --factory-startup --python tools/blender/build_parts.py -- <out_dir> [--blend-dir <dir>]

Parts (all metres, Blender +Z up, exported Y-up, origin at bottom centre, stack axis = Z):
  tsp-engine-3m   bell nozzle engine, exit radius 1.2 (throat 0.4, expansion ratio 9), top radius 0.6, height 2.4
  tsp-tank-3m     smooth propellant tank, radius 1.5, height 6.0 (intertank rib cage + external fuel downcomer)
  tsp-control-3m  command / control module, radius 1.5, height 1.2
  tsp-nose-3m     tangent-ogive nose cone / fairing, radius 1.5, height 3.6

Body UVs are projected coherently around the stack axis (no scrambled smart-project islands).
Body textures wrap the cylinder (512² albedo / normal / ORM); tank, control module and nose cone caps/base
use their own radial cap texture set (gore/weld seams + fill port on the tank; hatch/deck seams/ports/hazard
ring on the control module; bolted mounting bulkhead on the nose cone) assigned to the flat ±Z end faces as
a separate material. Wired to a Principled BSDF so the glTF exporter emits baseColorTexture,
metallicRoughnessTexture and normalTexture. A second untextured dark "Accent" material covers nozzles, windows,
the downcomer, rib hardware and other small hardware. The script is the source of truth for the placeholder
geometry; the exported assets live on GitHub Releases (see data/models/manifest.json).
"""

import math
import os
import struct
import sys
import zlib

import bmesh
import bpy
import numpy as np
from mathutils import Vector


# ── texture helpers ────────────────────────────────────────────────────────────────────────────────────

TEXTURE_SIZE = 512


def save_png(path, rgb):
    """Write an HxWx3 uint8 array as an 8-bit RGB PNG."""
    height, width, _ = rgb.shape
    raw = b"".join(b"\x00" + rgb[y].tobytes() for y in range(height))

    def chunk(tag, data):
        return struct.pack(">I", len(data)) + tag + data + struct.pack(">I", zlib.crc32(tag + data) & 0xFFFFFFFF)

    header = struct.pack(">IIBBBBB", width, height, 8, 2, 0, 0, 0)
    with open(path, "wb") as handle:
        handle.write(b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", header) + chunk(b"IDAT", zlib.compress(raw, 9)) + chunk(b"IEND", b""))


def smooth_noise(rng, size, cells, passes=2):
    """Value noise in 0..1: random grid at `cells` resolution, bilinearly upsampled, lightly blurred."""
    grid = rng.random((cells + 1, cells + 1)).astype(np.float32)
    ys = np.linspace(0, cells, size, endpoint=False)
    xs = np.linspace(0, cells, size, endpoint=False)
    y0 = np.floor(ys).astype(int)
    x0 = np.floor(xs).astype(int)
    fy = (ys - y0).astype(np.float32)[:, None]
    fx = (xs - x0).astype(np.float32)[None, :]
    fy = fy * fy * (3 - 2 * fy)
    fx = fx * fx * (3 - 2 * fx)
    a = grid[y0][:, x0]
    b = grid[y0][:, x0 + 1]
    c = grid[y0 + 1][:, x0]
    d = grid[y0 + 1][:, x0 + 1]
    out = (a * (1 - fx) + b * fx) * (1 - fy) + (c * (1 - fx) + d * fx) * fy
    for _ in range(passes):
        out = (out + np.roll(out, 1, 0) + np.roll(out, -1, 0) + np.roll(out, 1, 1) + np.roll(out, -1, 1)) / 5.0
    out = (out - out.min()) / max(1e-6, out.max() - out.min())
    return out.astype(np.float32)


def normal_from_height(height, strength=2.0):
    """Tangent-space normal map (RGB) from a height field in 0..1."""
    dy, dx = np.gradient(height.astype(np.float32))
    nx = -dx * strength * TEXTURE_SIZE / 64.0
    ny = -dy * strength * TEXTURE_SIZE / 64.0
    nz = np.ones_like(nx)
    length = np.sqrt(nx * nx + ny * ny + nz * nz)
    n = np.stack([nx / length, ny / length, nz / length], axis=-1)
    return np.clip((n * 0.5 + 0.5) * 255.0, 0, 255).astype(np.uint8)


def make_maps(part_id, seed):
    """Returns albedo/normal/ORM arrays for a part, driven by simple panel/seam/streak patterns."""
    rng = np.random.default_rng(seed)
    size = TEXTURE_SIZE
    yy, xx = np.mgrid[0:size, 0:size].astype(np.float32)
    noise = smooth_noise(rng, size, 8)
    fine = smooth_noise(rng, size, 48)
    height = fine * 0.08

    if part_id == "tsp-tank-3m":
        base = np.array([0.84, 0.85, 0.86], dtype=np.float32)
        albedo = np.ones((size, size, 3), dtype=np.float32) * base
        # Smooth off-white paint with soft tonal noise (no horizontal rib / seam rows).
        albedo *= (0.94 + 0.08 * noise)[..., None]
        # Horizontal band + dark trim, wrap-friendly.
        band = (yy > 176) & (yy < 214)
        albedo[band] = np.array([0.88, 0.36, 0.10], dtype=np.float32) * (0.92 + 0.12 * fine[band][..., None])
        trim = ((yy >= 214) & (yy < 220)) | ((yy >= 170) & (yy < 176))
        albedo[trim] = np.array([0.16, 0.17, 0.19], dtype=np.float32)
        # Intertank section band between the two tank bays (z = 2.70..3.30 m, matches the rib cage geometry).
        intertank = (yy >= 232) & (yy < 280)
        albedo[intertank] = np.array([0.70, 0.73, 0.76], dtype=np.float32) * (0.93 + 0.10 * noise[intertank][..., None])
        intertank_trim = ((yy >= 228) & (yy < 232)) | ((yy >= 280) & (yy < 284))
        albedo[intertank_trim] = np.array([0.22, 0.24, 0.27], dtype=np.float32)
        # Long vertical panel seams only (constant u) so the barrel reads as a smooth surface.
        seam = np.zeros((size, size), dtype=np.float32)
        for pos in (64, 192, 320, 448):
            seam[:, pos - 1:pos + 2] = 1.0
        albedo *= (1.0 - 0.42 * seam)[..., None]
        height -= seam * 0.8
        roughness = 0.38 + 0.08 * noise + 0.24 * seam
        metallic = 0.06 + 0.38 * seam + 0.18 * intertank_trim
        ao = 1.0 - 0.24 * seam - 0.06 * intertank_trim
    elif part_id == "tsp-engine-3m":
        # Dark heat-stained bronze/graphite with vertical (V-direction) streaks.
        albedo = np.ones((size, size, 3), dtype=np.float32) * np.array([0.31, 0.27, 0.24], dtype=np.float32)
        streaks = np.tile(smooth_noise(rng, size, 64)[:, :1], (1, size))
        streaks = (streaks + 0.5 * np.tile(smooth_noise(rng, size, 32)[:, :1], (1, size))) * 0.5
        albedo *= (0.72 + 0.52 * streaks)[..., None]
        # Machined bright bands and a dark throat band.
        bright = ((yy > 60) & (yy < 78)) | ((yy > 108) & (yy < 118))
        albedo[bright] = np.array([0.62, 0.58, 0.52], dtype=np.float32) * (0.85 + 0.25 * streaks[bright][..., None])
        hot = (yy > 380) & (yy < 460)
        albedo[hot] = np.array([0.44, 0.29, 0.20], dtype=np.float32) * (0.8 + 0.35 * streaks[hot][..., None])
        albedo *= (0.92 + 0.12 * noise)[..., None]
        height += streaks * 0.25
        roughness = 0.34 + 0.20 * (1.0 - streaks) + 0.08 * noise
        roughness[bright] = 0.26
        metallic = 0.88 - 0.15 * hot.astype(np.float32) - 0.25 * bright.astype(np.float32) * 0.0
        ao = np.ones((size, size), dtype=np.float32)
    elif part_id == "tsp-nose-3m":
        # Off-white ceramic fairing: smooth heat paint, quarter panel seams along the axis (constant u),
        # an orange livery band near the base and a dark joint band at the skirt (matches nose_separation_ring).
        base = np.array([0.87, 0.88, 0.88], dtype=np.float32)
        albedo = np.ones((size, size, 3), dtype=np.float32) * base
        albedo *= (0.93 + 0.09 * noise)[..., None]
        band = (yy > 388) & (yy < 418)
        albedo[band] = np.array([0.88, 0.36, 0.10], dtype=np.float32) * (0.92 + 0.10 * fine[band][..., None])
        trim = ((yy >= 382) & (yy < 388)) | ((yy >= 418) & (yy < 424)) | ((yy >= 478) & (yy < 486))
        albedo[trim] = np.array([0.16, 0.17, 0.19], dtype=np.float32)
        seam = np.zeros((size, size), dtype=np.float32)
        for pos in (64, 192, 320, 448):
            seam[:, pos - 1:pos + 2] = 1.0
        albedo *= (1.0 - 0.40 * seam)[..., None]
        height = fine * 0.05 - seam * 0.8 + noise * 0.04
        roughness = 0.34 + 0.08 * noise + 0.22 * seam + 0.10 * trim
        metallic = 0.06 + 0.32 * seam + 0.25 * trim
        ao = 1.0 - 0.22 * seam - 0.08 * trim
    else:  # tsp-control-3m
        albedo = np.ones((size, size, 3), dtype=np.float32) * np.array([0.68, 0.72, 0.77], dtype=np.float32)
        albedo *= (0.92 + 0.12 * noise)[..., None]
        # Alternating panel tone and seams.
        panel = (((xx // 128) + (yy // 128)) % 2).astype(np.float32)
        albedo *= (0.95 + 0.07 * panel)[..., None]
        seam = np.zeros((size, size), dtype=np.float32)
        for pos in range(0, size, 128):
            seam[max(0, pos - 1):pos + 2, :] = 1.0
            seam[:, max(0, pos - 1):pos + 2] = 1.0
        albedo *= (1.0 - 0.55 * seam)[..., None]
        # Yellow/black hazard stripe near the bottom row.
        hazard = (yy > 430) & (yy < 462)
        diagonal = (((xx + yy) // 16) % 2) == 0
        albedo[hazard & diagonal] = np.array([0.86, 0.70, 0.10], dtype=np.float32)
        albedo[hazard & ~diagonal] = np.array([0.10, 0.10, 0.11], dtype=np.float32)
        height -= seam * 0.8
        height += hazard * 0.15 * (diagonal.astype(np.float32) - 0.5)
        roughness = 0.45 + 0.10 * noise + 0.20 * seam
        metallic = 0.20 + 0.40 * seam + 0.20 * hazard
        ao = 1.0 - 0.30 * seam

    albedo8 = np.clip(albedo * 255.0, 0, 255).astype(np.uint8)
    normal8 = normal_from_height(height, 1.5)
    orm = np.zeros((size, size, 3), dtype=np.float32)
    orm[..., 0] = np.clip(ao, 0.0, 1.0)
    orm[..., 1] = np.clip(roughness, 0.04, 1.0)
    orm[..., 2] = np.clip(metallic, 0.0, 1.0)
    orm8 = np.clip(orm * 255.0, 0, 255).astype(np.uint8)
    return albedo8, normal8, orm8


def _cap_coords(size):
    yy, xx = np.mgrid[0:size, 0:size].astype(np.float32)
    x = ((xx + 0.5) / size * 2.0) - 1.0
    y = ((yy + 0.5) / size * 2.0) - 1.0
    return x, y, np.sqrt((x * x) + (y * y)), np.arctan2(y, x)


def _angle_to_seam(theta, step):
    return np.abs(((theta + (step * 0.5)) % step) - (step * 0.5))


def _pack_maps(albedo, height, roughness, metallic, ao, strength=1.3):
    albedo8 = np.clip(albedo * 255.0, 0, 255).astype(np.uint8)
    normal8 = normal_from_height(height, strength)
    orm = np.zeros((albedo.shape[0], albedo.shape[1], 3), dtype=np.float32)
    orm[..., 0] = np.clip(ao, 0.0, 1.0)
    orm[..., 1] = np.clip(roughness, 0.04, 1.0)
    orm[..., 2] = np.clip(metallic, 0.0, 1.0)
    orm8 = np.clip(orm * 255.0, 0, 255).astype(np.uint8)
    return albedo8, normal8, orm8


def make_cap_maps(part_id, seed):
    """Dedicated end-cap texture set mapped onto the circular top/bottom faces (planar UV, circle in 0..1).

    The body map is a wrapping cylinder strip: projecting it onto the flat ends reads as copied side paint.
    These caps are laid out radially instead: tank bulkheads get gore seams, weld rings and a central fill port
    with bolt collars; the control module gets an equipment deck (central hatch, radial deck seams, four service
    ports, hazard ring, steel rim). Same 512² albedo / normal / ORM convention as the body set.
    """
    rng = np.random.default_rng(seed)
    size = TEXTURE_SIZE
    x, y, radius, theta = _cap_coords(size)
    noise = smooth_noise(rng, size, 8)
    fine = smooth_noise(rng, size, 56)
    height = fine * 0.06

    if part_id == "tsp-tank-3m":
        base = np.array([0.84, 0.85, 0.86], dtype=np.float32)
        albedo = np.ones((size, size, 3), dtype=np.float32) * base * (0.94 + 0.08 * noise)[..., None]

        seam = np.zeros((size, size), dtype=np.float32)
        radial = np.abs(np.sin(_angle_to_seam(theta, np.pi / 4.0))) * radius
        seam = np.maximum(seam, ((radial < 0.011) & (radius > 0.17) & (radius < 0.925)).astype(np.float32))
        weld = np.zeros((size, size), dtype=np.float32)
        for r0 in (0.52, 0.78):
            weld = np.maximum(weld, np.exp(-(((radius - r0) / 0.009) ** 2)).astype(np.float32))
            seam = np.maximum(seam, (np.abs(radius - r0) < 0.010).astype(np.float32))
        seam = np.maximum(seam, (np.abs(radius - 0.17) < 0.012).astype(np.float32))

        port = radius < 0.095
        collar = (radius >= 0.095) & (radius < 0.145)
        bolts = np.zeros((size, size), dtype=np.float32)
        for i in range(8):
            a = i * np.pi / 4.0
            bolts = np.maximum(bolts, (np.hypot(x - (0.12 * np.cos(a)), y - (0.12 * np.sin(a))) < 0.019).astype(np.float32))
        rim_bolts = np.zeros((size, size), dtype=np.float32)
        for i in range(24):
            a = i * np.pi / 12.0
            rim_bolts = np.maximum(
                rim_bolts,
                (np.hypot(x - (0.875 * np.cos(a)), y - (0.875 * np.sin(a))) < 0.013).astype(np.float32),
            )
        rim = radius > 0.925

        steel_dark = np.array([0.24, 0.26, 0.29], dtype=np.float32)
        steel = np.array([0.56, 0.58, 0.61], dtype=np.float32)
        albedo[port] = steel_dark * (0.9 + 0.2 * noise[port][..., None])
        albedo[collar] = steel * (0.92 + 0.12 * fine[collar][..., None])
        albedo[seam > 0.5] *= 0.34
        albedo[bolts > 0.5] = np.array([0.78, 0.79, 0.80], dtype=np.float32)
        albedo[rim_bolts > 0.5] = np.array([0.26, 0.28, 0.31], dtype=np.float32)
        albedo[rim] = np.array([0.42, 0.45, 0.49], dtype=np.float32) * (0.92 + 0.10 * noise[rim][..., None])
        albedo[rim & (seam > 0.5)] *= 0.4

        height = height - (seam * 0.85) + (weld * 0.22) + (bolts * 0.22) + (rim_bolts * 0.18)
        height += (collar * 0.10) - (port * 0.12) - (rim * 0.04)

        roughness = 0.42 + (0.08 * noise) + (0.28 * seam)
        metallic = 0.08 + (0.25 * seam)
        for mask, rough, metal in (
            (port, 0.30, 0.88),
            (collar, 0.32, 0.82),
            (bolts > 0.5, 0.35, 0.90),
            (rim, 0.36, 0.78),
            (rim_bolts > 0.5, 0.40, 0.80),
        ):
            roughness[mask] = rough
            metallic[mask] = metal
        ao = 1.0 - (0.30 * seam) - (0.25 * port.astype(np.float32)) - (0.10 * bolts)
    elif part_id == "tsp-control-3m":  # equipment deck with hatch, ports, hazard ring and steel rim
        base = np.array([0.68, 0.72, 0.77], dtype=np.float32)
        albedo = np.ones((size, size, 3), dtype=np.float32) * base * (0.92 + 0.10 * noise)[..., None]

        seam = np.zeros((size, size), dtype=np.float32)
        radial = np.abs(np.sin(_angle_to_seam(theta, np.pi / 4.0))) * radius
        seam = np.maximum(seam, ((radial < 0.010) & (radius > 0.35) & (radius < 0.86)).astype(np.float32))
        for r0, w in ((0.35, 0.010), (0.50, 0.009), (0.80, 0.010)):
            seam = np.maximum(seam, (np.abs(radius - r0) < w).astype(np.float32))

        hatch = radius < 0.29
        hatch_ring = (radius >= 0.29) & (radius < 0.35)
        hatch_bolts = np.zeros((size, size), dtype=np.float32)
        for i in range(12):
            a = i * np.pi / 6.0
            hatch_bolts = np.maximum(
                hatch_bolts,
                (np.hypot(x - (0.32 * np.cos(a)), y - (0.32 * np.sin(a))) < 0.016).astype(np.float32),
            )
        hatch_groove = hatch & ((np.abs(x) < 0.010) | (np.abs(y) < 0.010) | (np.abs(radius - 0.14) < 0.010))
        seam = np.maximum(seam, hatch_groove.astype(np.float32))

        port_dark = np.zeros((size, size), dtype=np.float32)
        port_ring = np.zeros((size, size), dtype=np.float32)
        for i in range(4):
            a = i * np.pi / 2.0
            d = np.hypot(x - (0.65 * np.cos(a)), y - (0.65 * np.sin(a)))
            port_dark = np.maximum(port_dark, (d < 0.045).astype(np.float32))
            port_ring = np.maximum(port_ring, ((d >= 0.045) & (d < 0.078)).astype(np.float32))
        seam = np.maximum(seam, np.abs(radius - 0.728) * 0 + ((port_ring > 0.5) & False).astype(np.float32))

        hazard = (radius >= 0.865) & (radius < 0.935)
        sectors = (np.floor((theta + np.pi) / (np.pi / 12.0)).astype(np.int32) % 2) == 0
        yellow = hazard & sectors
        black = hazard & ~sectors
        rim = radius >= 0.94

        albedo[hatch] = np.array([0.30, 0.33, 0.37], dtype=np.float32) * (0.9 + 0.2 * noise[hatch][..., None])
        albedo[hatch_ring] = np.array([0.52, 0.55, 0.59], dtype=np.float32) * (0.92 + 0.12 * fine[hatch_ring][..., None])
        albedo[seam > 0.5] *= 0.36
        albedo[port_dark > 0.5] = np.array([0.07, 0.08, 0.09], dtype=np.float32)
        albedo[port_ring > 0.5] = np.array([0.50, 0.53, 0.57], dtype=np.float32)
        albedo[yellow] = np.array([0.86, 0.70, 0.10], dtype=np.float32)
        albedo[black] = np.array([0.10, 0.10, 0.11], dtype=np.float32)
        albedo[rim] = np.array([0.42, 0.45, 0.49], dtype=np.float32) * (0.92 + 0.10 * noise[rim][..., None])
        albedo[hatch_bolts > 0.5] = np.array([0.82, 0.83, 0.84], dtype=np.float32)

        height = height - (seam * 0.85) + (hatch_bolts * 0.22) + (port_ring * 0.12) - (hatch * 0.06)
        height += ((yellow | black).astype(np.float32) * 0.04) - (rim * 0.02)

        roughness = 0.45 + (0.08 * noise) + (0.25 * seam)
        metallic = 0.14 + (0.30 * seam)
        for mask, rough, metal in (
            (hatch, 0.34, 0.82),
            (hatch_ring, 0.33, 0.85),
            (port_dark > 0.5, 0.22, 0.92),
            (port_ring > 0.5, 0.32, 0.86),
            (yellow | black, 0.50, 0.04),
            (rim, 0.36, 0.80),
            (hatch_bolts > 0.5, 0.35, 0.90),
        ):
            roughness[mask] = rough
            metallic[mask] = metal
        ao = 1.0 - (0.28 * seam) - (0.25 * port_dark) - (0.12 * port_ring) - (0.10 * (hatch_bolts > 0.5))
    else:  # tsp-nose-3m: base mounting bulkhead (steel rim, ceramic plate, bolt circles, centre plug)
        base = np.array([0.80, 0.81, 0.82], dtype=np.float32)
        albedo = np.ones((size, size, 3), dtype=np.float32) * base * (0.92 + 0.10 * noise)[..., None]

        seam = np.zeros((size, size), dtype=np.float32)
        radial = np.abs(np.sin(_angle_to_seam(theta, np.pi / 4.0))) * radius
        seam = np.maximum(seam, ((radial < 0.010) & (radius > 0.19) & (radius < 0.88)).astype(np.float32))
        seam = np.maximum(seam, (np.abs(radius - 0.50) < 0.009).astype(np.float32))
        seam = np.maximum(seam, (np.abs(radius - 0.88) < 0.011).astype(np.float32))

        plug = radius < 0.14
        plug_ring = (radius >= 0.14) & (radius < 0.19)
        bolts = np.zeros((size, size), dtype=np.float32)
        for i in range(16):
            a = i * np.pi / 8.0
            bolts = np.maximum(
                bolts,
                (np.hypot(x - (0.82 * np.cos(a)), y - (0.82 * np.sin(a))) < 0.016).astype(np.float32),
            )
        plug_bolts = np.zeros((size, size), dtype=np.float32)
        for i in range(8):
            a = i * np.pi / 4.0
            plug_bolts = np.maximum(
                plug_bolts,
                (np.hypot(x - (0.165 * np.cos(a)), y - (0.165 * np.sin(a))) < 0.013).astype(np.float32),
            )
        rim = radius > 0.91

        steel_dark = np.array([0.24, 0.26, 0.29], dtype=np.float32)
        steel = np.array([0.56, 0.58, 0.61], dtype=np.float32)
        albedo[plug] = steel_dark * (0.9 + 0.2 * noise[plug][..., None])
        albedo[plug_ring] = steel * (0.92 + 0.12 * fine[plug_ring][..., None])
        albedo[seam > 0.5] *= 0.36
        albedo[bolts > 0.5] = np.array([0.78, 0.79, 0.80], dtype=np.float32)
        albedo[plug_bolts > 0.5] = np.array([0.78, 0.79, 0.80], dtype=np.float32)
        albedo[rim] = np.array([0.40, 0.43, 0.47], dtype=np.float32) * (0.92 + 0.10 * noise[rim][..., None])

        height = (
            height
            - (seam * 0.85)
            + (bolts * 0.22)
            + (plug_bolts * 0.18)
            - (plug * 0.10)
            + (plug_ring * 0.08)
            - (rim * 0.03)
        )
        roughness = 0.40 + (0.08 * noise) + (0.28 * seam)
        metallic = 0.10 + (0.25 * seam)
        for mask, rough, metal in (
            (plug, 0.30, 0.88),
            (plug_ring, 0.32, 0.82),
            (bolts > 0.5, 0.35, 0.90),
            (plug_bolts > 0.5, 0.35, 0.90),
            (rim, 0.36, 0.80),
        ):
            roughness[mask] = rough
            metallic[mask] = metal
        ao = 1.0 - (0.30 * seam) - (0.22 * plug.astype(np.float32)) - (0.10 * bolts)

    return _pack_maps(albedo, height, roughness, metallic, ao, 1.3)


def build_textures(work_dir, part_id, seed):
    tex_dir = os.path.join(work_dir, "textures")
    os.makedirs(tex_dir, exist_ok=True)
    albedo, normal, orm = make_maps(part_id, seed)
    paths = {}
    for kind, data in (("albedo", albedo), ("normal", normal), ("orm", orm)):
        path = os.path.join(tex_dir, f"{part_id}_{kind}.png")
        save_png(path, data)
        paths[kind] = path

    if part_id != "tsp-engine-3m":
        cap_albedo, cap_normal, cap_orm = make_cap_maps(part_id, seed + 17)
        for kind, data in (("cap_albedo", cap_albedo), ("cap_normal", cap_normal), ("cap_orm", cap_orm)):
            path = os.path.join(tex_dir, f"{part_id}_{kind}.png")
            save_png(path, data)
            paths[kind] = path

    return paths


def build_pbr_material(name, albedo_path, normal_path, orm_path):
    mat = bpy.data.materials.new(name)
    mat.use_nodes = True
    mat.use_backface_culling = True
    nodes = mat.node_tree.nodes
    links = mat.node_tree.links
    bsdf = nodes["Principled BSDF"]

    albedo = nodes.new("ShaderNodeTexImage")
    albedo.name = "albedo"
    albedo.image = bpy.data.images.load(albedo_path)
    albedo.image.name = f"{name}_albedo"
    links.new(albedo.outputs["Color"], bsdf.inputs["Base Color"])

    normal_tex = nodes.new("ShaderNodeTexImage")
    normal_tex.name = "normal"
    normal_tex.image = bpy.data.images.load(normal_path)
    normal_tex.image.name = f"{name}_normal"
    normal_tex.image.colorspace_settings.name = "Non-Color"
    normal_map = nodes.new("ShaderNodeNormalMap")
    normal_map.inputs["Strength"].default_value = 1.0
    links.new(normal_tex.outputs["Color"], normal_map.inputs["Color"])
    links.new(normal_map.outputs["Normal"], bsdf.inputs["Normal"])

    orm_tex = nodes.new("ShaderNodeTexImage")
    orm_tex.name = "orm"
    orm_tex.image = bpy.data.images.load(orm_path)
    orm_tex.image.name = f"{name}_orm"
    orm_tex.image.colorspace_settings.name = "Non-Color"
    separate = nodes.new("ShaderNodeSeparateColor")
    separate.mode = "RGB"
    links.new(orm_tex.outputs["Color"], separate.inputs["Color"])
    links.new(separate.outputs["Green"], bsdf.inputs["Roughness"])
    links.new(separate.outputs["Blue"], bsdf.inputs["Metallic"])

    return mat


def make_body_material(part_id, texture_paths):
    return build_pbr_material(
        f"{part_id}_body",
        texture_paths["albedo"],
        texture_paths["normal"],
        texture_paths["orm"],
    )


def make_cap_material(part_id, texture_paths):
    return build_pbr_material(
        f"{part_id}_caps",
        texture_paths["cap_albedo"],
        texture_paths["cap_normal"],
        texture_paths["cap_orm"],
    )


def make_accent_material():
    mat = bpy.data.materials.new("Accent")
    mat.use_nodes = True
    mat.use_backface_culling = True
    bsdf = mat.node_tree.nodes["Principled BSDF"]
    bsdf.inputs["Base Color"].default_value = (0.045, 0.048, 0.052, 1.0)
    bsdf.inputs["Metallic"].default_value = 0.85
    bsdf.inputs["Roughness"].default_value = 0.32
    return mat


# ── geometry helpers ───────────────────────────────────────────────────────────────────────────────────


def obj_from_pydata(name, verts, faces):
    mesh = bpy.data.meshes.new(name)
    mesh.from_pydata(verts, [], faces)
    mesh.update()
    obj = bpy.data.objects.new(name, mesh)
    bpy.context.collection.objects.link(obj)
    return obj


def recalc_normals(obj):
    bm = bmesh.new()
    bm.from_mesh(obj.data)
    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    bm.to_mesh(obj.data)
    bm.free()
    obj.data.update()


def lathe(name, profile, segments=48, material=None):
    """Revolve a closed profile of (radius, z) points around Z. Radius 0 points become poles."""
    verts = []
    faces = []
    rings = []

    for radius, z in profile:
        if radius <= 1e-6:
            verts.append((0.0, 0.0, z))
            rings.append([len(verts) - 1])
        else:
            ring = []
            for s in range(segments):
                angle = math.tau * s / segments
                verts.append((radius * math.cos(angle), radius * math.sin(angle), z))
                ring.append(len(verts) - 1)
            rings.append(ring)

    for i in range(len(rings) - 1):
        a = rings[i]
        b = rings[i + 1]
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
                n = (s + 1) % segments
                faces.append((a[s], a[n], b[n], b[s]))

    obj = obj_from_pydata(name, verts, faces)
    recalc_normals(obj)
    if material is not None:
        obj.data.materials.append(material)
    return obj


def make_cylinder(name, radius, depth, location, rotation=(0, 0, 0), vertices=32, material=None):
    bpy.ops.mesh.primitive_cylinder_add(vertices=vertices, radius=radius, depth=depth, location=location, rotation=rotation)
    obj = bpy.context.active_object
    obj.name = name
    if material is not None:
        obj.data.materials.append(material)
    return obj


def make_cone(name, radius1, radius2, depth, location, rotation=(0, 0, 0), vertices=24, material=None):
    bpy.ops.mesh.primitive_cone_add(
        vertices=vertices, radius1=radius1, radius2=radius2, depth=depth, location=location, rotation=rotation
    )
    obj = bpy.context.active_object
    obj.name = name
    if material is not None:
        obj.data.materials.append(material)
    return obj


def make_torus(name, major_radius, minor_radius, z, material=None, major_segments=64, minor_segments=12):
    bpy.ops.mesh.primitive_torus_add(
        major_radius=major_radius,
        minor_radius=minor_radius,
        major_segments=major_segments,
        minor_segments=minor_segments,
        location=(0, 0, z),
    )
    obj = bpy.context.active_object
    obj.name = name
    if material is not None:
        obj.data.materials.append(material)
    return obj


def make_box(name, size, location, rotation=(0, 0, 0), material=None):
    bpy.ops.mesh.primitive_cube_add(size=1.0, location=location, rotation=rotation)
    obj = bpy.context.active_object
    obj.name = name
    obj.scale = size
    if material is not None:
        obj.data.materials.append(material)
    return obj


def join_objects(objects, name, bevel=0.0):
    """Join objects into one, apply transforms, optionally bevel edges, then return the joined object."""
    bpy.ops.object.select_all(action="DESELECT")
    for obj in objects:
        obj.select_set(True)
    bpy.context.view_layer.objects.active = objects[0]
    bpy.ops.object.transform_apply(location=True, rotation=True, scale=True)
    bpy.ops.object.join()
    joined = bpy.context.active_object
    joined.name = name
    if bevel > 0.0:
        modifier = joined.modifiers.new("Bevel", "BEVEL")
        modifier.width = bevel
        modifier.segments = 2
        modifier.limit_method = "ANGLE"
        modifier.angle_limit = math.radians(40)
        bpy.ops.object.modifier_apply(modifier=modifier.name)
    return joined


def smart_uv(obj, margin=0.02):
    bpy.ops.object.select_all(action="DESELECT")
    obj.select_set(True)
    bpy.context.view_layer.objects.active = obj
    if not obj.data.uv_layers:
        obj.data.uv_layers.new(name="UVMap")
    bpy.ops.object.mode_set(mode="EDIT")
    bpy.ops.mesh.select_all(action="SELECT")
    bpy.ops.uv.smart_project(angle_limit=math.radians(66), island_margin=margin)
    bpy.ops.object.mode_set(mode="OBJECT")


def project_body_uv(obj, height, radius):
    """Deterministic UVs for a textured lathe part: cylindrical around Z on the sides, planar on caps.

    Smart-project islands sample arbitrary patches of the generated panel/band maps, which reads as
    scrambled / misaligned textures in game. Keeping u continuous around the axis (per-face relative
    angle so seam-crossing faces stay intact) and v = z / height makes horizontal bands and vertical
    seams line up coherently with the geometry. Blender's v=0 is the bottom row, matching PNG row 0 at
    the top after the glTF V flip (exporter writes 1 - v).
    """
    mesh = obj.data
    if not mesh.uv_layers:
        mesh.uv_layers.new(name="UVMap")
    uv_data = mesh.uv_layers.active.data
    loops = mesh.loops
    vertices = mesh.vertices

    for poly in mesh.polygons:
        loop_indices = poly.loop_indices
        if abs(poly.normal.z) > 0.8:
            # Caps / horizontal faces: top-down planar mapping inside the part radius.
            for li in loop_indices:
                co = vertices[loops[li].vertex_index].co
                uv_data[li].uv = (co.x / (2.0 * radius) + 0.5, co.y / (2.0 * radius) + 0.5)
            continue

        cx = 0.0
        cy = 0.0
        for li in loop_indices:
            co = vertices[loops[li].vertex_index].co
            cx += co.x
            cy += co.y
        center_angle = math.atan2(cy, cx)

        for li in loop_indices:
            co = vertices[loops[li].vertex_index].co
            delta = math.atan2(co.y, co.x) - center_angle
            while delta > math.pi:
                delta -= math.tau
            while delta < -math.pi:
                delta += math.tau
            u = center_angle / math.tau + delta / math.tau + 0.5
            v = co.z / height
            uv_data[li].uv = (u, v)


def smooth_by_angle(obj, angle_degrees=35.0):
    """Smooth normals across faces shallower than the angle, keeping bevels/flanges crisp as sharp edges."""
    bpy.ops.object.select_all(action="DESELECT")
    obj.select_set(True)
    bpy.context.view_layer.objects.active = obj
    bpy.ops.object.shade_smooth_by_angle(angle=math.radians(angle_degrees))


# ── parts ──────────────────────────────────────────────────────────────────────────────────────────────


# Engine nozzle geometry: exit radius 1.2 m over a 0.4 m throat -> area ratio (1.2 / 0.4)^2 = 9.0.
# The plume side (RenderExtract.VesselPlumeExitRadius / VesselNozzleAreaRatio) must match these numbers.
ENGINE_EXIT_RADIUS = 1.20
ENGINE_THROAT_RADIUS = 0.40
ENGINE_EXPANSION_RATIO = (ENGINE_EXIT_RADIUS / ENGINE_THROAT_RADIUS) ** 2

# Height and envelope radius per part, used for the coherent body UV projection (z / height, planar caps).
UV_BOUNDS = {
    "tsp-engine-3m": (2.40, 0.80),
    "tsp-tank-3m": (6.00, 1.50),
    "tsp-control-3m": (1.20, 1.36),
    "tsp-nose-3m": (3.60, 1.50),
}

# Nose cone: short base skirt + tangent-ogive fairing closing to a point at NOSE_HEIGHT.
NOSE_RADIUS = 1.50
NOSE_HEIGHT = 3.60
NOSE_SKIRT_TOP = 0.18
NOSE_OGIVE_LENGTH = NOSE_HEIGHT - NOSE_SKIRT_TOP
NOSE_OGIVE_RADIUS = ((NOSE_RADIUS * NOSE_RADIUS) + (NOSE_OGIVE_LENGTH * NOSE_OGIVE_LENGTH)) / (2.0 * NOSE_RADIUS)


def nose_radius_at(z):
    """Radius of the tangent-ogive fairing at height z (z between the skirt top and the tip)."""
    dz = max(0.0, min(z - NOSE_SKIRT_TOP, NOSE_OGIVE_LENGTH))
    value = math.sqrt(max(0.0, (NOSE_OGIVE_RADIUS * NOSE_OGIVE_RADIUS) - (dz * dz))) + NOSE_RADIUS - NOSE_OGIVE_RADIUS
    return max(0.0, value)


def engine_bell_radius(z):
    t = (1.56 - z) / (1.56 - 0.06)
    return ENGINE_THROAT_RADIUS + (ENGINE_EXIT_RADIUS - ENGINE_THROAT_RADIUS) * (t**0.65)


def build_engine(body_mat, accent_mat):
    body = []
    accent = []

    # Closed revolved shell: top cap → chamber → throat → bell (downwards) → exit lip → inner bell → inner cap.
    profile = [(0.0, 2.40), (0.58, 2.40), (0.58, 1.64), (ENGINE_THROAT_RADIUS, 1.56)]
    steps = 24
    for i in range(1, steps + 1):
        t = i / steps
        z = 1.56 + t * (0.06 - 1.56)
        profile.append((engine_bell_radius(z), z))
    profile.extend([
        (ENGINE_EXIT_RADIUS, 0.02),
        (ENGINE_EXIT_RADIUS - 0.04, 0.0),
        (ENGINE_EXIT_RADIUS - 0.08, 0.025),
    ])
    for i in range(steps, 0, -1):
        t = i / steps
        z = 1.56 + t * (0.06 - 1.56)
        profile.append((engine_bell_radius(z) - 0.035, z))
    profile.extend([(0.36, 1.50), (0.0, 1.50)])

    body.append(lathe("engine_bell", profile, 72, body_mat))

    # Cooling / stiffening hoops on the bell.
    for z in (1.10, 0.55, 0.24):
        body.append(make_torus(f"engine_hoop_{z}", engine_bell_radius(z) + 0.012, 0.024, z, body_mat))

    # Chamber collar and gimbal ring.
    body.append(make_torus("engine_gimbal_ring", 0.60, 0.032, 1.74, body_mat))
    body.append(make_torus("engine_top_rim", 0.585, 0.026, 2.37, body_mat))

    # Two turbopump housings hugging the chamber, plus feed ducts toward the throat.
    for side in (-1, 1):
        accent.append(
            make_cylinder(
                f"engine_pump_{side}",
                radius=0.19,
                depth=0.60,
                location=(side * 0.76, 0.0, 2.08),
                vertices=32,
                material=accent_mat,
            )
        )
        accent.append(
            make_cylinder(
                f"engine_pump_cap_{side}",
                radius=0.12,
                depth=0.08,
                location=(side * 0.76, 0.0, 2.42 - 0.04),
                vertices=24,
                material=body_mat,
            )
        )
        # Duct from pump down to the chamber throat.
        accent.append(
            make_cylinder(
                f"engine_duct_{side}",
                radius=0.055,
                depth=0.52,
                location=(side * 0.66, 0.0, 1.62),
                rotation=(0.0, side * math.radians(28), 0.0),
                vertices=24,
                material=body_mat,
            )
        )

    # Gimbal actuators (four small blocks around the chamber).
    for i in range(4):
        angle = math.tau * (i + 0.5) / 4
        x, y = 0.64 * math.cos(angle), 0.64 * math.sin(angle)
        accent.append(make_box(f"engine_actuator_{i}", (0.13, 0.16, 0.42), (x, y, 1.92), (0, 0, angle), accent_mat))

    return body, accent


def build_tank(body_mat, accent_mat):
    body = []
    accent = []

    profile = [
        (0.0, 0.0),
        (1.44, 0.0),
        (1.50, 0.07),
        (1.50, 0.32),
        (1.44, 0.40),
        (1.44, 5.60),
        (1.50, 5.68),
        (1.50, 5.93),
        (1.44, 6.0),
        (0.0, 6.0),
    ]
    body.append(lathe("tank_barrel", profile, 72, body_mat))

    # No distributed hoop stiffeners: the barrel stays smooth between the end skirts. The intertank section
    # (z = 2.70..3.30 m) carries two low frame rings framing a cage of 16 vertical stringers.
    for z in (2.70, 3.30):
        body.append(make_torus(f"tank_intertank_frame_{z}", 1.445, 0.022, z, body_mat, major_segments=72))
    for i in range(16):
        angle = math.tau * (i + 0.5) / 16.0
        x, y = 1.432 * math.cos(angle), 1.432 * math.sin(angle)
        body.append(
            make_box(
                f"tank_intertank_rib_{i}",
                (0.072, 0.070, 0.56),
                (x, y, 3.0),
                (0.0, 0.0, angle),
                material=body_mat,
            )
        )

    # External fuel downcomer on the +X side: riser, flanged joints, inlet/outlet couplings and saddle clamps.
    accent.append(make_cylinder("tank_downcomer", 0.070, 4.86, (1.404, 0.0, 3.00), vertices=32, material=accent_mat))
    for z in (1.05, 2.05, 3.95, 4.95):
        accent.append(
            make_cylinder(f"tank_downcomer_flange_{z}", 0.098, 0.055, (1.398, 0.0, z), vertices=32, material=accent_mat)
        )
    for z, tag in ((5.46, "inlet"), (0.54, "outlet")):
        accent.append(
            make_cylinder(
                f"tank_downcomer_{tag}",
                0.070,
                0.19,
                (1.405, 0.0, z),
                rotation=(0.0, math.radians(90), 0.0),
                vertices=32,
                material=accent_mat,
            )
        )
        accent.append(
            make_cylinder(
                f"tank_downcomer_{tag}_flange",
                0.102,
                0.045,
                (1.455, 0.0, z),
                rotation=(0.0, math.radians(90), 0.0),
                vertices=32,
                material=accent_mat,
            )
        )
    for z in (1.45, 2.35, 3.65, 4.55, 5.15):
        accent.append(make_box(f"tank_downcomer_clamp_{z}", (0.14, 0.25, 0.065), (1.41, 0.0, z), material=accent_mat))

    # Top/bottom service ports (small accent cylinders slightly recessed near the ends).
    for z, flip in ((0.02, -1), (5.98, 1)):
        accent.append(make_cylinder(f"tank_port_{flip}", 0.10, 0.05, (0.0, 0.55 * flip, z), vertices=24, material=accent_mat))

    return body, accent


def build_nose(body_mat, accent_mat):
    body = []
    accent = []

    # Taller tangent-ogive fairing: short base skirt (r = 1.50) blends into the ogive and closes to the tip.
    profile = [(0.0, 0.0), (1.43, 0.0), (1.50, 0.05), (1.50, NOSE_SKIRT_TOP)]
    steps = 30
    for i in range(1, steps + 1):
        z = NOSE_SKIRT_TOP + (NOSE_HEIGHT - NOSE_SKIRT_TOP) * i / steps
        profile.append((nose_radius_at(z), z))
    body.append(lathe("nose_cone", profile, 72, body_mat))

    # Dark separation ring where the fairing meets the control module, plus four low access hatches.
    accent.append(make_torus("nose_separation_ring", 1.488, 0.020, 0.205, accent_mat, major_segments=72))
    hatch_z = 0.46
    hatch_radius = nose_radius_at(hatch_z) - 0.006
    for i in range(4):
        angle = math.tau * i / 4.0
        cos_a, sin_a = math.cos(angle), math.sin(angle)
        accent.append(
            make_cylinder(
                f"nose_access_{i}",
                0.105,
                0.05,
                (hatch_radius * cos_a, hatch_radius * sin_a, hatch_z),
                (0.0, math.radians(90), angle),
                vertices=28,
                material=accent_mat,
            )
        )

    # Metallic thermal tip cap hugging the ogive over the last 0.32 m.
    tip_z = 3.28
    tip_profile = [(0.0, tip_z), (nose_radius_at(tip_z) + 0.006, tip_z)]
    tip_steps = 8
    for i in range(1, tip_steps + 1):
        z = tip_z + ((NOSE_HEIGHT - tip_z) * i / tip_steps)
        radius = 0.0 if i == tip_steps else nose_radius_at(z) + 0.006
        tip_profile.append((radius, z))
    accent.append(lathe("nose_tip_cap", tip_profile, 72, accent_mat))

    return body, accent


def build_control(body_mat, accent_mat):
    body = []
    accent = []

    profile = [
        (0.0, 0.0),
        (1.34, 0.0),
        (1.41, 0.05),
        (1.42, 0.10),
        (1.42, 1.10),
        (1.41, 1.15),
        (1.34, 1.20),
        (0.0, 1.20),
    ]
    body.append(lathe("control_body", profile, 72, body_mat))

    # Four RCS thruster pods around the equator, each with two small dark nozzles.
    for i in range(4):
        angle = math.tau * (i + 0.5) / 4
        cos_a, sin_a = math.cos(angle), math.sin(angle)
        body.append(make_box(f"control_rcs_pod_{i}", (0.26, 0.30, 0.40), (1.31 * cos_a, 1.31 * sin_a, 0.60), (0, 0, angle), body_mat))
        for dz in (-0.11, 0.11):
            nozzle = make_cone(
                f"control_rcs_nozzle_{i}_{dz}",
                0.040,
                0.070,
                0.08,
                (1.465 * cos_a, 1.465 * sin_a, 0.60 + dz),
                (0.0, math.radians(90), angle),
                vertices=24,
                material=accent_mat,
            )
            accent.append(nozzle)

    # Forward hatch on the -Y face.
    accent.append(make_cylinder("control_hatch", 0.32, 0.045, (0.0, -1.415, 0.60), (math.radians(90), 0, 0), vertices=36, material=accent_mat))
    # Hatch rim as a flat ring: small torus facing -Y.
    bpy.ops.mesh.primitive_torus_add(
        major_radius=0.34,
        minor_radius=0.025,
        major_segments=48,
        minor_segments=12,
        location=(0.0, -1.415, 0.60),
        rotation=(math.radians(90), 0, 0),
    )
    rim = bpy.context.active_object
    rim.name = "control_hatch_rim"
    rim.data.materials.append(body_mat)
    body.append(rim)

    # Two small dark viewports above the hatch, angled left and right.
    for side in (-1, 1):
        angle = -math.pi / 2 + side * math.radians(38)
        cos_a, sin_a = math.cos(angle), math.sin(angle)
        accent.append(
            make_cylinder(
                f"control_viewport_{side}",
                0.095,
                0.045,
                (1.405 * cos_a, 1.405 * sin_a, 0.90),
                (0.0, math.radians(90), angle),
                vertices=28,
                material=accent_mat,
            )
        )

    # Top docking collar ring.
    accent.append(make_torus("control_collar", 0.56, 0.035, 1.16, accent_mat))

    return body, accent


# ── export ─────────────────────────────────────────────────────────────────────────────────────────────


def reset_scene():
    bpy.ops.wm.read_factory_settings(use_empty=True)


def assign_cap_material(obj, cap_mat, height, eps=0.03):
    """Gives the flat end-cap discs (normal ±Z near z=0 / z=height) their own radial cap texture material."""
    mesh = obj.data
    mesh.materials.append(cap_mat)
    slot = len(mesh.materials) - 1
    count = 0
    for poly in mesh.polygons:
        if abs(poly.normal.z) <= 0.8:
            continue
        zc = sum(mesh.vertices[v].co.z for v in poly.vertices) / len(poly.vertices)
        if abs(zc) <= eps or abs(zc - height) <= eps:
            poly.material_index = slot
            count += 1
    return count


def export_part(part_id, body_list, accent_list, cap_mat, out_dir):
    body = join_objects(body_list, f"{part_id}_body", bevel=0.012)
    accent = join_objects(accent_list, f"{part_id}_accent", bevel=0.008)
    height, radius = UV_BOUNDS[part_id]
    if cap_mat is not None:
        cap_faces = assign_cap_material(body, cap_mat, height)
        print(f"CAPS {part_id}: {cap_faces} faces use dedicated cap texture")
    project_body_uv(body, height, radius)
    smart_uv(accent)
    smooth_by_angle(body)
    smooth_by_angle(accent)

    part_dir = os.path.join(out_dir, part_id)
    os.makedirs(part_dir, exist_ok=True)
    gltf_path = os.path.join(part_dir, f"{part_id}.gltf")

    bpy.ops.object.select_all(action="DESELECT")
    body.select_set(True)
    accent.select_set(True)
    bpy.context.view_layer.objects.active = body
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
    print(f"EXPORTED {part_id}: {gltf_path}")


def main():
    argv = sys.argv[sys.argv.index("--") + 1:] if "--" in sys.argv else []
    if not argv:
        raise SystemExit("usage: blender ... --python build_parts.py -- <out_dir> [--blend-dir <dir>]")
    out_dir = os.path.abspath(argv[0])
    blend_dir = None
    if "--blend-dir" in argv:
        blend_dir = os.path.abspath(argv[argv.index("--blend-dir") + 1])

    os.makedirs(out_dir, exist_ok=True)
    accent_mat = make_accent_material()

    specs = [
        ("tsp-engine-3m", build_engine, 1101),
        ("tsp-tank-3m", build_tank, 2202),
        ("tsp-control-3m", build_control, 3303),
        ("tsp-nose-3m", build_nose, 4404),
    ]

    for part_id, builder, seed in specs:
        reset_scene()
        accent = make_accent_material()
        work = os.path.join(out_dir, "_work", part_id)
        textures = build_textures(work, part_id, seed)
        body_mat = make_body_material(part_id, textures)
        cap_mat = make_cap_material(part_id, textures) if part_id != "tsp-engine-3m" else None
        body_list, accent_list = builder(body_mat, accent)
        export_part(part_id, body_list, accent_list, cap_mat, out_dir)
        if blend_dir:
            os.makedirs(blend_dir, exist_ok=True)
            bpy.ops.wm.save_as_mainfile(filepath=os.path.join(blend_dir, f"{part_id}.blend"))


if __name__ == "__main__":
    main()
