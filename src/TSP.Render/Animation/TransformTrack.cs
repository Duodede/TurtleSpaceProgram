using Brutal.Numerics;

namespace TSP.Render.Animation;

/// <summary>How a non-looping/looping track maps the playback time onto its key range.</summary>
public enum AnimationLoopMode
{
    Once = 0,

    Loop = 1,

    PingPong = 2,
}

public enum EasingKind
{
    Linear = 0,

    EaseInOutSine = 1,

    EaseInOutCubic = 2,

    SmoothStep = 3,

    BackOut = 4,
}

/// <summary>Whether a track replaces the node's local TRS or adds an offset on top of whatever the clip sampled.</summary>
public enum TrackBlendMode
{
    Override = 0,

    Additive = 1,
}

public readonly record struct TransformTrackKey(float Time, float3 Translation, floatQuat Rotation);

/// <summary>
///     Code-driven keyframe track for basic translation / rotation animation on any glTF node (props, doors,
///     panels, character root) without needing an authored animation clip. It shares the node pose format with
///     <see cref="AnimationClip" />, so it can be combined with skeletal clips in the same
///     <see cref="AnimationPlayer" />.
/// </summary>
public sealed class TransformTrack
{
    private TransformTrack(
        string name,
        float duration,
        TransformTrackKey[] keys,
        bool drivesTranslation,
        bool drivesRotation,
        AnimationLoopMode loop,
        EasingKind easing,
        TrackBlendMode blend
    )
    {
        if (duration <= 0f || !float.IsFinite(duration))
            throw new ArgumentOutOfRangeException(nameof(duration), duration, "Track duration must be positive");
        if (keys.Length == 0)
            throw new ArgumentException("TransformTrack needs at least one key", nameof(keys));

        Name = name;
        Duration = duration;
        Keys = keys;
        DrivesTranslation = drivesTranslation;
        DrivesRotation = drivesRotation;
        Loop = loop;
        Easing = easing;
        Blend = blend;
    }

    public string Name { get; }

    public float Duration { get; }

    public TransformTrackKey[] Keys { get; }

    public bool DrivesTranslation { get; }

    public bool DrivesRotation { get; }

    public AnimationLoopMode Loop { get; }

    public EasingKind Easing { get; }

    public TrackBlendMode Blend { get; }

    /// <summary>Two-key translation: move by <paramref name="offset" /> from the rest pose (additive) or to an absolute local position (override).</summary>
    public static TransformTrack Translate(
        string name,
        float duration,
        float3 delta,
        AnimationLoopMode loop = AnimationLoopMode.Loop,
        EasingKind easing = EasingKind.EaseInOutSine,
        TrackBlendMode blend = TrackBlendMode.Additive
    )
    {
        var keys = new[]
        {
            new TransformTrackKey(0f, default, IdentityRotation),
            new TransformTrackKey(duration, delta, IdentityRotation),
        };
        return new TransformTrack(name, duration, keys, drivesTranslation: true, drivesRotation: false, loop, easing, blend);
    }

    /// <summary>Constant-speed spin about <paramref name="axis" /> over one full duration (Loop continuously rotates).</summary>
    public static TransformTrack Spin(
        string name,
        float duration,
        float3 axis,
        float radians,
        AnimationLoopMode loop = AnimationLoopMode.Loop,
        EasingKind easing = EasingKind.Linear,
        TrackBlendMode blend = TrackBlendMode.Override
    )
    {
        float lengthSquared = (axis.X * axis.X) + (axis.Y * axis.Y) + (axis.Z * axis.Z);
        if (lengthSquared < 1e-12f)
            throw new ArgumentException("Spin axis must be non-zero", nameof(axis));
        float3 unit = axis / MathF.Sqrt(lengthSquared);
        floatQuat rotation = floatQuat.CreateFromAxisAngle(unit, radians);
        var keys = new[]
        {
            new TransformTrackKey(0f, default, IdentityRotation),
            new TransformTrackKey(duration, default, rotation),
        };
        return new TransformTrack(name, duration, keys, drivesTranslation: false, drivesRotation: true, loop, easing, blend);
    }

    /// <summary>Arbitrary multi-key translation/rotation track.</summary>
    public static TransformTrack FromKeys(
        string name,
        float duration,
        IReadOnlyList<TransformTrackKey> keys,
        bool drivesTranslation,
        bool drivesRotation,
        AnimationLoopMode loop = AnimationLoopMode.Once,
        EasingKind easing = EasingKind.Linear,
        TrackBlendMode blend = TrackBlendMode.Override
    )
    {
        var copy = new TransformTrackKey[keys.Count];
        for (int i = 0; i < copy.Length; i++)
            copy[i] = keys[i];
        Array.Sort(copy, static (a, b) => a.Time.CompareTo(b.Time));
        return new TransformTrack(name, duration, copy, drivesTranslation, drivesRotation, loop, easing, blend);
    }

    private static floatQuat IdentityRotation => new(0f, 0f, 0f, 1f);

    /// <summary>Evaluates the track at <paramref name="time" /> (already loop-mapped in the same call).</summary>
    public void Sample(float time, out float3 translation, out floatQuat rotation)
    {
        float t = MapTime(time);
        float u = 0f;
        int i = 0;
        int count = Keys.Length;

        if (count == 1)
        {
            i = 0;
            u = 0f;
        }
        else
        {
            t = Math.Clamp(t, 0f, Duration);
            while (i < count - 2 && t >= Keys[i + 1].Time)
                i++;

            float t0 = Keys[i].Time;
            float t1 = Keys[i + 1].Time;
            float span = t1 - t0;
            float raw = span > 1e-6f ? (t - t0) / span : 1f;
            u = Ease(Easing, Math.Clamp(raw, 0f, 1f));
        }

        TransformTrackKey a = Keys[i];
        TransformTrackKey b = Keys[Math.Min(i + 1, count - 1)];

        translation = a.Translation + ((b.Translation - a.Translation) * u);
        rotation = count == 1 || i + 1 >= count ? a.Rotation : floatQuat.Slerp(a.Rotation, b.Rotation, u);
    }

    /// <summary>Applies the sampled value to <paramref name="pose" /> according to <see cref="Blend" />.</summary>
    public void Apply(float time, ref NodePose pose)
    {
        Sample(time, out float3 translation, out floatQuat rotation);

        if (Blend == TrackBlendMode.Override)
        {
            if (DrivesTranslation)
                pose.Translation = translation;
            if (DrivesRotation)
                pose.Rotation = rotation;
            return;
        }

        if (DrivesTranslation)
            pose.Translation = pose.Translation + translation;
        if (DrivesRotation)
            pose.Rotation = floatQuat.Normalize(rotation * pose.Rotation);
    }

    private float MapTime(float time)
    {
        if (Duration <= 1e-6f || !float.IsFinite(time))
            return 0f;

        switch (Loop)
        {
            case AnimationLoopMode.Loop:
            {
                float wrapped = time - MathF.Floor(time / Duration) * Duration;
                return wrapped;
            }
            case AnimationLoopMode.PingPong:
            {
                float period = Duration * 2f;
                float wrapped = time - MathF.Floor(time / period) * period;
                return wrapped <= Duration ? wrapped : period - wrapped;
            }
            default:
                return Math.Clamp(time, 0f, Duration);
        }
    }

    private static float Ease(EasingKind easing, float u)
    {
        switch (easing)
        {
            case EasingKind.SmoothStep:
                return u * u * (3f - (2f * u));
            case EasingKind.EaseInOutSine:
                return 0.5f - (0.5f * MathF.Cos(MathF.PI * u));
            case EasingKind.EaseInOutCubic:
                return u < 0.5f ? 4f * u * u * u : 1f - (MathF.Pow((-2f * u) + 2f, 3f) * 0.5f);
            case EasingKind.BackOut:
            {
                const float C1 = 1.70158f;
                const float C3 = C1 + 1f;
                float p = u - 1f;
                return 1f + (C3 * p * p * p) + (C1 * p * p);
            }
            default:
                return u;
        }
    }
}
