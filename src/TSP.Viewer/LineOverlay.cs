using System;
using Brutal.Numerics;
using TSP.Render;
using TSP.Core.Numerics;

namespace TSP.Viewer;

/// <summary>
///     CPU-side line emission for the renderer's screen-space overlay.
///     <para>
///         Orbits, star layers and HUD markers are all flat lines on screen, so they leave the viewer as
///         <see cref="SceneLine" />: normalised device coordinates, the depth value the line has to be tested
///         against, and a linear colour. The renderer never learns what an orbit is.
///     </para>
///     <para>
///         The projected value is computed here and nowhere else. The depth formula is deliberately the same
///         reversed-Z perspective mapping the renderer's camera matrix produces (near maps to 1, far to 0)
///         instead of a linear distance ramp: the line shader relies on it to decide whether a segment is
///         hidden behind a planet, and a linear ramp puts distant orbit lines in front of nearby terrain.
///     </para>
/// </summary>
internal sealed class LineOverlay
{
    /// <summary>Per-frame line capacity; matches the renderer's own vertex budget for the overlay.</summary>
    public const int MaxLines = 1 << 16;

    private readonly SceneLine[] _lines = new SceneLine[MaxLines];

    private int _count;

    /// <summary>Backing array, handed to the renderer through <see cref="Scene.Lines" /> once.</summary>
    public SceneLine[] Lines => _lines;

    /// <summary>How many entries of <see cref="Lines" /> are live this frame.</summary>
    public int Count => _count;

    /// <summary>Drops this frame's lines. Called once at the start of extraction.</summary>
    public void Reset() => _count = 0;

    /// <summary>
    ///     Display-referred colour to linear. Every line colour in the viewer was authored against the old
    ///     UNORM swapchain; the renderer now shades into a linear HDR target, and squaring is the sRGB decode
    ///     that puts the constants back where they were authored.
    /// </summary>
    public static float3 ToLinear(float3 display) =>
        new(display.X * display.X, display.Y * display.Y, display.Z * display.Z);

    /// <summary>
    ///     Emits one world-space segment, clipped to the near plane and projected. Colour is display-referred.
    /// </summary>
    public void Segment(
        Double3 a,
        Double3 b,
        in ViewerCamera camera,
        float aspect,
        double near,
        double far,
        float3 color)
    {
        if (_count + 2 > MaxLines)
            return;

        if (!ClipSegment(a, b, camera, aspect, near, far, out float2 pa, out float2 pb, out float da, out float db))
            return;

        // NaN reaches the vertex buffer and the depth compare; a missing line is always better than a broken
        // frame, and the values can go non-finite when a dive into a planet degenerates the orbit.
        if (!float.IsFinite(pa.X) || !float.IsFinite(pa.Y) || !float.IsFinite(da) ||
            !float.IsFinite(pb.X) || !float.IsFinite(pb.Y) || !float.IsFinite(db))
            return;

        float3 linear = ToLinear(color);

        _lines[_count++] = new SceneLine { Position = pa, Depth = da, Color = linear };
        _lines[_count++] = new SceneLine { Position = pb, Depth = db, Color = linear };
    }

    /// <summary>
    ///     Emits a world-space polyline (orbit, transfer arc, ballistic prediction) with a world-space offset.
    /// </summary>
    public void Polyline(
        Double3[] points,
        Double3 offset,
        in ViewerCamera camera,
        float aspect,
        double near,
        double far,
        float3 color)
    {
        for (int i = 0; i < points.Length - 1; i++)
            Segment(offset + points[i], offset + points[i + 1], camera, aspect, near, far, color);
    }

    /// <summary>Stores an already-projected vertex. The default depth 1 (reversed-Z near plane) pins screen-space
    ///     markers on top: body markers that are only a few pixels across must never be hidden behind whatever
    ///     sits in front. Markers that represent a real world position (vessel / maneuver node) pass the world
    ///     depth from <see cref="DepthAt" /> instead, so a planet hides them when they are on its far side.</summary>
    public void Ndc(float x, float y, float3 color, float depth = 1.0f)
    {
        if (_count >= MaxLines)
            return;

        if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(depth))
            return;

        _lines[_count++] = new SceneLine { Position = new float2(x, y), Depth = depth, Color = ToLinear(color) };
    }

    /// <summary>Circle marker, optionally with a cross through it, sized in pixels.</summary>
    public void Marker(float2 center, float radiusPixels, int width, int height, float3 color, bool withCross, float depth = 1.0f)
    {
        float rx = 2.0f * radiusPixels / width;
        float ry = 2.0f * radiusPixels / height;

        const int segments = 14;

        for (int i = 0; i < segments; i++)
        {
            float a1 = MathF.Tau * i / segments;
            float a2 = MathF.Tau * (i + 1) / segments;

            Ndc(center.X + MathF.Cos(a1) * rx, center.Y + MathF.Sin(a1) * ry, color, depth);
            Ndc(center.X + MathF.Cos(a2) * rx, center.Y + MathF.Sin(a2) * ry, color, depth);
        }

        if (!withCross)
            return;

        float cx = rx * 1.8f;
        float cy = ry * 1.8f;

        Ndc(center.X - cx, center.Y, color, depth);
        Ndc(center.X + cx, center.Y, color, depth);
        Ndc(center.X, center.Y - cy, color, depth);
        Ndc(center.X, center.Y + cy, color, depth);
    }

    /// <summary>
    ///     Depth-buffer value of one world point, using the same reversed-Z perspective mapping the scene pass
    ///     writes and <see cref="ClipSegment" /> uses for lines (larger is nearer; 0 is the far plane). Used by
    ///     markers that must be occluded by planets (vessel / node) without changing tiny body markers that stay
    ///     pinned on top.
    /// </summary>
    public static float DepthAt(Double3 world, in ViewerCamera camera, double near, double far)
    {
        double z = Math.Max(Double3.Dot(world - camera.Eye, camera.Forward), near);
        double span = Math.Max(far - near, 1.0);
        // z_ndc = near/(far-near) * (far/z - 1): near -> 1, far -> 0. No tiny-sub-1 clamp is needed any more:
        // the near/far span lives in the reversed mapping itself, so the old standard-depth problem where all
        // real depths squeezed into [0.999, 1] (and clamping to 0.999 put every marker in front of the planet)
        // cannot happen. The sky/far plane is 0, which is exactly where a point at/after `far` belongs.
        return (float)Math.Clamp((near / span) * ((far / z) - 1.0), 0.0, 1.0);
    }

    /// <summary>
    ///     Emits the star layer as short segments on a sphere of <paramref name="skyDistance" /> around the eye.
    ///     They project just short of the far plane, so empty sky keeps them and a planet in the way hides them.
    /// </summary>
    public void Stars(
        (Double3 A, Double3 B)[] stars,
        Double3 eye,
        double skyDistance,
        float3 color,
        in ViewerCamera camera,
        float aspect,
        double near,
        double far)
    {
        for (int i = 0; i < stars.Length; i++)
            Segment(eye + stars[i].A * skyDistance, eye + stars[i].B * skyDistance, camera, aspect, near, far, color);
    }

    /// <summary>
    ///     Clips a segment to the near plane and projects both ends, returning the depth buffer values to test
    ///     against.
    ///     <para>
    ///         Segments that straddle the near plane are cut, not dropped: discarding them whole makes orbits
    ///         flicker in and out as the camera turns, which is the classic symptom of a missing near clip.
    ///     </para>
    /// </summary>
    public static bool ClipSegment(
        Double3 a,
        Double3 b,
        in ViewerCamera camera,
        float aspect,
        double near,
        double far,
        out float2 pa,
        out float2 pb,
        out float da,
        out float db)
    {
        double za = Double3.Dot(a - camera.Eye, camera.Forward);
        double zb = Double3.Dot(b - camera.Eye, camera.Forward);

        if (za <= near && zb <= near)
        {
            pa = default;
            pb = default;
            da = db = 0f;
            return false;
        }

        if (za <= near)
        {
            double t = (near - za) / (zb - za);
            a += (b - a) * t;
            za = near;
        }
        else if (zb <= near)
        {
            double t = (near - zb) / (za - zb);
            b += (a - b) * t;
            zb = near;
        }

        // Reversed-Z: the same perspective mapping the geometry pass writes, with near -> 1 and far -> 0
        // (z_ndc = near/(far-near) * (far/z - 1)). Larger values are nearer, so a line hidden by a planet
        // holds a smaller value than the surface depth; a linear distance ramp would make nearby terrain
        // read as farther than a distant orbit and every orbit line would float on top of the planet.
        double span = Math.Max(far - near, 1.0);
        double range = near / span;
        double depthA = range * ((far / Math.Max(za, near)) - 1.0);
        double depthB = range * ((far / Math.Max(zb, near)) - 1.0);

        da = (float)Math.Clamp(depthA, 0.0, 1.0);
        db = (float)Math.Clamp(depthB, 0.0, 1.0);

        bool okA = Project(a, camera, aspect, out pa);
        bool okB = Project(b, camera, aspect, out pb);

        return okA && okB;
    }

    /// <summary>World position to NDC. False means the point is behind the camera.</summary>
    public static bool Project(Double3 world, in ViewerCamera camera, float aspect, out float2 ndc)
    {
        Double3 v = world - camera.Eye;
        double x = Double3.Dot(v, camera.Right);
        double y = Double3.Dot(v, camera.Up);
        double z = Double3.Dot(v, camera.Forward);

        if (z <= camera.Near)
        {
            ndc = default;
            return false;
        }

        double inv = camera.Focal / z;

        // NDC +Y points down in Vulkan clip space, matching the projection matrix's flipped Y.
        ndc = new float2((float)(x * inv / aspect), (float)(-y * inv));
        return true;
    }
}
