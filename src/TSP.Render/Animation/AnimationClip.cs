using Brutal.Numerics;

namespace TSP.Render.Animation;

/// <summary>Which node property an animation channel drives.</summary>
public enum AnimationTargetPath
{
    Translation = 0,

    Rotation = 1,

    Scale = 2,
}

public enum AnimationInterpolation
{
    Step = 0,

    Linear = 1,
}

/// <summary>
///     One glTF animation channel: keyframe times plus flat output values (3 floats for translation/scale, 4 for
///     rotation). Sampling keeps a cursor of the last hit segment so sequential playback is O(1) and random seeks
///     fall back to a binary search. Key times are not assumed to be uniform: Blender's
///     export_optimize_animation_size removes redundant keys and leaves irregular spacing.
/// </summary>
public sealed class AnimationChannel
{
    private int _cursor;

    public AnimationChannel(
        int targetNode,
        AnimationTargetPath path,
        AnimationInterpolation interpolation,
        float[] times,
        float[] values
    )
    {
        int components = path == AnimationTargetPath.Rotation ? 4 : 3;
        if (times.Length == 0 || values.Length != times.Length * components)
            throw new ArgumentException(
                $"Channel for node {targetNode} ({path}) has {values.Length} values for {times.Length} keys, expected {times.Length * components}"
            );

        TargetNode = targetNode;
        Path = path;
        Interpolation = interpolation;
        Times = times;
        Values = values;
    }

    public int TargetNode { get; }

    public AnimationTargetPath Path { get; }

    public AnimationInterpolation Interpolation { get; }

    public float[] Times { get; }

    public float[] Values { get; }

    public int Components => Path == AnimationTargetPath.Rotation ? 4 : 3;

    public float Duration => Times[^1];

    /// <summary>Applies this channel to <paramref name="pose" /> at clip-local <paramref name="time" /> (clamped to the key range).</summary>
    public void Apply(float time, NodePose[] pose)
    {
        if (TargetNode < 0 || TargetNode >= pose.Length)
            return;

        int count = Times.Length;
        if (count == 1 || time <= Times[0])
        {
            Write(pose, 0);
            return;
        }

        if (time >= Times[count - 1])
        {
            Write(pose, count - 1);
            return;
        }

        int i = FindSegment(time);
        if (i >= count - 1)
        {
            Write(pose, count - 1);
            return;
        }

        if (Interpolation == AnimationInterpolation.Step)
        {
            Write(pose, i);
            return;
        }

        float t0 = Times[i];
        float t1 = Times[i + 1];
        float u = t1 > t0 ? (time - t0) / (t1 - t0) : 0f;
        if (u <= 0f)
        {
            Write(pose, i);
            return;
        }

        if (u >= 1f)
        {
            Write(pose, i + 1);
            return;
        }

        int a = i * Components;
        int b = a + Components;

        if (Path == AnimationTargetPath.Rotation)
        {
            var qa = new floatQuat(Values[a], Values[a + 1], Values[a + 2], Values[a + 3]);
            var qb = new floatQuat(Values[b], Values[b + 1], Values[b + 2], Values[b + 3]);
            pose[TargetNode].Rotation = floatQuat.Slerp(qa, qb, u);
            return;
        }

        float3 va = new(Values[a], Values[a + 1], Values[a + 2]);
        float3 vb = new(Values[b], Values[b + 1], Values[b + 2]);
        float3 v = va + ((vb - va) * u);
        if (Path == AnimationTargetPath.Translation)
            pose[TargetNode].Translation = v;
        else
            pose[TargetNode].Scale = v;
    }

    /// <summary>Returns the key index i such that Times[i] &lt;= time &lt; Times[i + 1].</summary>
    private int FindSegment(float time)
    {
        int count = Times.Length;
        int cursor = _cursor;
        if (cursor >= 0 && cursor < count - 1 && Times[cursor] <= time && time < Times[cursor + 1])
            return cursor;

        if (cursor - 1 >= 0 && cursor - 1 < count - 1 && Times[cursor - 1] <= time && time < Times[cursor])
        {
            _cursor = cursor - 1;
            return _cursor;
        }

        int index = Array.BinarySearch(Times, time);
        if (index < 0)
            index = ~index - 1;
        _cursor = Math.Clamp(index, 0, count - 1);
        return _cursor;
    }

    private void Write(NodePose[] pose, int keyIndex)
    {
        ref NodePose node = ref pose[TargetNode];
        int offset = keyIndex * Components;
        if (Path == AnimationTargetPath.Rotation)
        {
            node.Rotation = new floatQuat(
                Values[offset],
                Values[offset + 1],
                Values[offset + 2],
                Values[offset + 3]
            );
        }
        else
        {
            var value = new float3(Values[offset], Values[offset + 1], Values[offset + 2]);
            if (Path == AnimationTargetPath.Translation)
                node.Translation = value;
            else
                node.Scale = value;
        }
    }
}

/// <summary>
///     One named animation clip: a set of channels sharing a timeline. Channels only overwrite the node
///     components they target; every other node keeps whatever the pose buffer already holds (rest pose for a
///     standalone clip, the previous clip during a crossfade).
/// </summary>
public sealed class AnimationClip
{
    public AnimationClip(string name, AnimationChannel[] channels)
    {
        Name = name;
        Channels = channels;

        float duration = 0f;
        foreach (AnimationChannel channel in channels)
            duration = MathF.Max(duration, channel.Duration);
        Duration = duration;
    }

    public string Name { get; }

    public float Duration { get; }

    public AnimationChannel[] Channels { get; }

    public void Apply(float time, NodePose[] pose)
    {
        for (int i = 0; i < Channels.Length; i++)
            Channels[i].Apply(time, pose);
    }
}
