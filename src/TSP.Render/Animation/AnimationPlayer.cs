using Brutal.Numerics;

namespace TSP.Render.Animation;

/// <summary>How the root joint's horizontal translation is treated.</summary>
public enum RootMotionPolicy
{
    /// <summary>Keep only vertical bob on the root joint; horizontal root motion is removed (in-place animation).</summary>
    InPlace = 0,

    /// <summary>Use the authored root translation as-is; the caller moves the character with it.</summary>
    RootMotion = 1,
}

/// <summary>
///     Plays one character/rig's animation: evaluates a <see cref="AnimationClip" /> into local node poses,
///     crossfades between clips, applies optional code-driven <see cref="TransformTrack" />s, resolves the root
///     motion policy and composes local/global node matrices. Pure CPU, no GPU or Vulkan types, so it is
///     exercisable from headless tests. Arrays are allocated once in the constructor; the per-frame path
///     performs no managed allocations.
/// </summary>
public sealed class AnimationPlayer
{
    private const float MaxFrameDelta = 0.1f;

    private readonly NodeHierarchy _hierarchy;
    private readonly Dictionary<string, AnimationClip> _clipsByName = new(StringComparer.Ordinal);
    private readonly List<TrackState> _tracks = [];
    private readonly NodePose[] _currentPose;
    private readonly NodePose[] _previousPose;
    private readonly float4x4[] _localMatrices;
    private readonly float4x4[] _globalMatrices;
    private readonly int _rootMotionNode;

    private AnimationClip? _current;
    private AnimationClip? _previous;
    private float _currentTime;
    private float _previousTime;
    private float _speed = 1f;
    private float _fadeElapsed;
    private float _fadeDuration;
    private bool _loop = true;
    private bool _playing;

    public AnimationPlayer(
        NodeHierarchy hierarchy,
        IReadOnlyList<AnimationClip> clips,
        string rootMotionNodeName = "root"
    )
    {
        ArgumentNullException.ThrowIfNull(hierarchy);
        ArgumentNullException.ThrowIfNull(clips);

        _hierarchy = hierarchy;
        for (int i = 0; i < clips.Count; i++)
            _clipsByName.TryAdd(clips[i].Name, clips[i]);

        int count = hierarchy.Count;
        _currentPose = new NodePose[count];
        _previousPose = new NodePose[count];
        _localMatrices = new float4x4[count];
        _globalMatrices = new float4x4[count];

        int root = hierarchy.Find(rootMotionNodeName);
        if (root < 0)
            root = hierarchy.Find("hips");
        if (root < 0)
        {
            for (int i = 0; i < count; i++)
            {
                if (hierarchy.Parents[i] < 0)
                {
                    root = i;
                    break;
                }
            }
        }

        _rootMotionNode = root;
    }

    public NodeHierarchy Hierarchy => _hierarchy;

    /// <summary>Current local pose (valid after <see cref="Evaluate" />).</summary>
    public ReadOnlySpan<NodePose> Pose => _currentPose;

    /// <summary>Current global matrices (valid after <see cref="Evaluate" />).</summary>
    public ReadOnlySpan<float4x4> GlobalMatrices => _globalMatrices;

    public RootMotionPolicy RootMotion { get; set; } = RootMotionPolicy.InPlace;

    /// <summary>Default loop flag used when <see cref="Play(string, float, float, bool?)" /> is called with <c>loop: null</c>.</summary>
    public bool Loop
    {
        get => _loop;
        set => _loop = value;
    }

    public bool IsPlaying => _playing;

    public string? CurrentClipName => _current?.Name;

    public float CurrentTime => _currentTime;

    public float Duration => _current?.Duration ?? 0f;

    public float Speed
    {
        get => _speed;
        set => _speed = value;
    }

    public IEnumerable<string> ClipNames => _clipsByName.Keys;

    public bool HasClip(string name) => _clipsByName.ContainsKey(name);

    public void Play(string clipName, float crossfadeSeconds = 0.2f, float speed = 1f, bool? loop = null)
    {
        if (!_clipsByName.TryGetValue(clipName, out AnimationClip? clip))
            throw new ArgumentException(
                $"Animation clip '{clipName}' not found; available: {string.Join(", ", _clipsByName.Keys)}",
                nameof(clipName)
            );

        Play(clip, crossfadeSeconds, speed, loop);
    }

    public void Play(AnimationClip clip, float crossfadeSeconds = 0.2f, float speed = 1f, bool? loop = null)
    {
        ArgumentNullException.ThrowIfNull(clip);

        if (ReferenceEquals(clip, _current))
        {
            _speed = speed;
            _playing = true;
            if (loop is { } sameLoop)
                _loop = sameLoop;
            return;
        }

        if (_current is not null && _playing && crossfadeSeconds > 0f)
        {
            _previous = _current;
            _previousTime = _currentTime;
            _fadeElapsed = 0f;
            _fadeDuration = crossfadeSeconds;
        }
        else
        {
            _previous = null;
            _fadeDuration = 0f;
            _fadeElapsed = 0f;
        }

        _current = clip;
        _currentTime = 0f;
        _speed = speed;
        _loop = loop ?? _loop;
        _playing = true;
    }

    public void Stop()
    {
        _playing = false;
        _previous = null;
        _fadeDuration = 0f;
        _fadeElapsed = 0f;
        _currentTime = 0f;
    }

    /// <summary>Jumps the current clip to <paramref name="timeSeconds" /> (clamped/wrapped by the loop mode).</summary>
    public void Seek(float timeSeconds)
    {
        _previous = null;
        _fadeDuration = 0f;
        _fadeElapsed = 0f;

        if (_current is null)
            return;

        _currentTime = NormalizeTime(timeSeconds, _current, _loop, out _);
    }

    public void Advance(float dtSeconds)
    {
        if (!_playing && _current is null)
            return;

        if (dtSeconds <= 0f || !float.IsFinite(dtSeconds))
            dtSeconds = 0f;

        float dt = MathF.Min(dtSeconds, MaxFrameDelta) * _speed;

        if (_current is not null)
        {
            float wrapped = _currentTime + dt;
            if (_loop)
            {
                _currentTime = NormalizeTime(wrapped, _current, loop: true, out _);
            }
            else
            {
                float duration = _current.Duration;
                if (wrapped >= duration)
                {
                    _currentTime = duration;
                    if (_speed >= 0f)
                        _playing = false;
                }
                else if (wrapped <= 0f)
                {
                    _currentTime = 0f;
                    if (_speed < 0f)
                        _playing = false;
                }
                else
                {
                    _currentTime = wrapped;
                }
            }
        }

        if (_previous is not null && _fadeDuration > 0f)
        {
            _fadeElapsed += MathF.Abs(dt);
            _previousTime = NormalizeTime(_previousTime + dt, _previous, loop: true, out _);
            if (_fadeElapsed >= _fadeDuration)
            {
                _previous = null;
                _fadeDuration = 0f;
            }
        }

        for (int i = 0; i < _tracks.Count; i++)
            _tracks[i].Time += dt;
    }

    /// <summary>
    ///     Registers (or replaces) a code-driven translation/rotation track on the named node. The track starts
    ///     at time 0 and advances with <see cref="Advance" /> alongside the active clip.
    /// </summary>
    public void SetTrack(string nodeName, TransformTrack track)
    {
        ArgumentNullException.ThrowIfNull(track);

        int node = _hierarchy.Find(nodeName);
        if (node < 0)
            throw new ArgumentException($"Node '{nodeName}' not found in hierarchy", nameof(nodeName));

        for (int i = 0; i < _tracks.Count; i++)
        {
            if (_tracks[i].Node == node)
            {
                _tracks[i] = new TrackState(node, track);
                return;
            }
        }

        _tracks.Add(new TrackState(node, track));
    }

    public void RemoveTrack(string nodeName)
    {
        int node = _hierarchy.Find(nodeName);
        if (node < 0)
            return;

        for (int i = _tracks.Count - 1; i >= 0; i--)
        {
            if (_tracks[i].Node == node)
                _tracks.RemoveAt(i);
        }
    }

    public void ClearTracks() => _tracks.Clear();

    /// <summary>
    ///     Samples the current clip (blended with the outgoing clip while a crossfade is active), applies the
    ///     registered code tracks, locks root motion if requested and composes global matrices.
    /// </summary>
    public void Evaluate()
    {
        int count = _hierarchy.Count;
        Array.Copy(_hierarchy.RestPose, _currentPose, count);

        if (_current is not null)
            _current.Apply(_currentTime, _currentPose);

        if (_previous is not null && _current is not null && _fadeDuration > 0f)
        {
            Array.Copy(_hierarchy.RestPose, _previousPose, count);
            _previous.Apply(_previousTime, _previousPose);

            float weight = Math.Clamp(_fadeElapsed / _fadeDuration, 0f, 1f);
            for (int i = 0; i < count; i++)
            {
                ref NodePose prev = ref _previousPose[i];
                ref NodePose cur = ref _currentPose[i];
                cur.Translation = prev.Translation + ((cur.Translation - prev.Translation) * weight);
                cur.Rotation = floatQuat.Slerp(prev.Rotation, cur.Rotation, weight);
                cur.Scale = prev.Scale + ((cur.Scale - prev.Scale) * weight);
            }
        }

        for (int i = 0; i < _tracks.Count; i++)
        {
            TrackState state = _tracks[i];
            state.Track.Apply(state.Time, ref _currentPose[state.Node]);
        }

        if (RootMotion == RootMotionPolicy.InPlace)
            LockHorizontalRootMotion();

        _hierarchy.ComputeLocalMatrices(_currentPose, _localMatrices);
        _hierarchy.ComputeGlobalMatrices(_localMatrices, _globalMatrices);
    }

    /// <summary>
    ///     Removes the horizontal component of the root joint's offset from its rest translation, keeping only the
    ///     vertical bob. The offset is rotated into model space through the parent's rest rotation so the result
    ///     does not depend on how the root bone's local axes happen to be oriented.
    /// </summary>
    private void LockHorizontalRootMotion()
    {
        int root = _rootMotionNode;
        if (root < 0 || root >= _currentPose.Length)
            return;

        ref NodePose rest = ref _hierarchy.RestPose[root];
        ref NodePose pose = ref _currentPose[root];
        float3 delta = pose.Translation - rest.Translation;
        if ((delta.X * delta.X) + (delta.Y * delta.Y) + (delta.Z * delta.Z) < 1e-12f)
            return;

        int parent = _hierarchy.Parents[root];
        float4x4 parentGlobal = parent >= 0 ? _hierarchy.RestGlobalMatrices[parent] : float4x4.Identity;

        // Row-vector direction transform: d * R.
        float3 modelDelta = new(
            (delta.X * parentGlobal.X.X) + (delta.Y * parentGlobal.Y.X) + (delta.Z * parentGlobal.Z.X),
            (delta.X * parentGlobal.X.Y) + (delta.Y * parentGlobal.Y.Y) + (delta.Z * parentGlobal.Z.Y),
            (delta.X * parentGlobal.X.Z) + (delta.Y * parentGlobal.Y.Z) + (delta.Z * parentGlobal.Z.Z)
        );

        // Keep only the model-space vertical (Y-up) component, then rotate back into the parent's local frame.
        var vertical = new float3(0f, modelDelta.Y, 0f);
        float3 localVertical = new(
            (vertical.X * parentGlobal.X.X) + (vertical.Y * parentGlobal.X.Y) + (vertical.Z * parentGlobal.X.Z),
            (vertical.X * parentGlobal.Y.X) + (vertical.Y * parentGlobal.Y.Y) + (vertical.Z * parentGlobal.Y.Z),
            (vertical.X * parentGlobal.Z.X) + (vertical.Y * parentGlobal.Z.Y) + (vertical.Z * parentGlobal.Z.Z)
        );

        pose.Translation = rest.Translation + localVertical;
    }

    private static float NormalizeTime(float time, AnimationClip clip, bool loop, out bool wrapped)
    {
        float duration = clip.Duration;
        wrapped = false;
        if (duration <= 1e-6f || !float.IsFinite(time))
            return 0f;

        if (!loop)
            return Math.Clamp(time, 0f, duration);

        float t = time - MathF.Floor(time / duration) * duration;
        wrapped = true;
        return t >= duration ? duration - 1e-6f : t;
    }

    private sealed class TrackState(int node, TransformTrack track)
    {
        public readonly int Node = node;

        public readonly TransformTrack Track = track;

        public float Time;
    }
}
