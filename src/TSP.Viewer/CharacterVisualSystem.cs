using System;
using System.Collections.Generic;
using System.Diagnostics;
using Brutal.Numerics;
using TSP.Render;
using TSP.Render.Animation;

namespace TSP.Viewer;

/// <summary>
///     Horizontal locomotion snapshot handed to a character each frame. When <see cref="Driven" /> is true,
///     <see cref="CharacterInstance.ApplyMotion" /> runs the Idle / Walk / Jump clip state machine; the default
///     (all false) keeps the legacy demo behaviour of looping whatever clip the instance was created with.
/// </summary>
internal readonly record struct CharacterMotionState(bool Driven, bool Moving, float PlanarSpeed, bool JumpTriggered);

/// <summary>
///     One live character: its pose player, per-LOD dynamic mesh handles and reused skinning output buffers.
///     The template (rest pose) vertices live in the asset; the deformed vertices are written into our own
///     per-primitive buffers and handed to <see cref="VulkanRenderer.UpdateDynamicMesh" /> every frame.
/// </summary>
internal sealed class CharacterInstance
{
    private readonly CharacterModelAsset _asset;
    private readonly LevelRuntime[] _levels;
    private readonly float4x4[][] _sharedPalettes;
    private readonly StaticRuntime[] _staticPrimitives;
    private float3 _bindCenter;

    public CharacterInstance(VulkanRenderer renderer, CharacterModelAsset asset, float targetHeight, string? clipName)
    {
        _asset = asset;
        UniformScale = targetHeight / asset.BindHeight;
        BindCenter = asset.BindCenter;

        RiggedAsset sharedRig = asset.Rig;
        Player = new AnimationPlayer(sharedRig.Hierarchy, sharedRig.Clips);
        Player.RootMotion = RootMotionPolicy.InPlace;

        _sharedPalettes = new float4x4[sharedRig.Skins.Length][];
        var sharedNameLookup = new Dictionary<string, int>[sharedRig.Skins.Length];
        for (int s = 0; s < sharedRig.Skins.Length; s++)
        {
            SkinData skin = sharedRig.Skins[s];
            _sharedPalettes[s] = new float4x4[skin.JointCount];
            var lookup = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int j = 0; j < skin.JointNames.Length; j++)
                lookup.TryAdd(skin.JointNames[j], j);
            sharedNameLookup[s] = lookup;
        }

        _levels = new LevelRuntime[asset.Levels.Length];
        for (int level = 0; level < asset.Levels.Length; level++)
        {
            GltfContent content = asset.Levels[level];
            RiggedAsset rig = content.Rig!;
            var primitives = new PrimitiveRuntime[rig.SkinnedPrimitives.Length];
            for (int p = 0; p < primitives.Length; p++)
            {
                SkinnedPrimitive prim = rig.SkinnedPrimitives[p];
                MeshData mesh = content.Meshes[prim.MeshIndex];
                if (mesh.Vertices.Length != prim.Weights.VertexCount)
                    throw new InvalidOperationException(
                        $"Character '{asset.Id}' LOD{level} primitive '{prim.Name}' has {mesh.Vertices.Length} vertices but {prim.Weights.VertexCount} weight entries"
                    );

                SkinData skin = rig.Skins[prim.SkinIndex];
                int sharedSkin = FindSharedSkin(skin, sharedNameLookup);
                int[] slotMap = BuildSlotMap(skin, sharedNameLookup[sharedSkin]);

                int handle = renderer.AddDynamicMesh(mesh);
                primitives[p] = new PrimitiveRuntime
                {
                    Primitive = prim,
                    Handle = handle,
                    SharedSkinIndex = sharedSkin,
                    SlotToShared = slotMap,
                    Palette = new float4x4[skin.JointCount],
                    Template = mesh.Vertices,
                    Output = new MeshVertex[mesh.Vertices.Length],
                };
            }

            _levels[level] = new LevelRuntime(rig, primitives);
        }

        // Non-skinned primitives attached to animated nodes: static mesh handles, posed by node transforms.
        var statics = new List<StaticRuntime>();
        if (asset.Levels.Length > 0 && asset.Levels[0].Rig is { } lod0Rig)
        {
            GltfContent lod0 = asset.Levels[0];
            foreach (StaticPrimitiveBinding binding in lod0Rig.StaticPrimitives)
            {
                int handle = renderer.AddMesh(lod0.Meshes[binding.MeshIndex]);
                statics.Add(new StaticRuntime(handle, binding.NodeIndex, binding.Material));
            }
        }

        _staticPrimitives = statics.ToArray();

        string chosen = string.IsNullOrEmpty(clipName) ? asset.DefaultClipName : clipName!;
        if (!string.IsNullOrEmpty(chosen))
            Player.Play(chosen, crossfadeSeconds: 0f, speed: 1f, loop: true);
    }

    public AnimationPlayer Player { get; }

    public float UniformScale { get; }

    public float3 BindCenter
    {
        get => _bindCenter;
        private set => _bindCenter = value;
    }

    public int CurrentLevel { get; set; } = -1;

    public int LevelCount => _levels.Length;

    public float LastDistance { get; private set; }

    public Exception? LastError { get; private set; }

    public int SelectedLevel(float distance)
    {
        return PartLodPolicy.Select(CurrentLevel, distance, _levels.Length, 15f, 45f, 0.12f);
    }

    /// <summary>Nominal planar speed (m/s) at which the walk cycle plays at its authored 1x rate.</summary>
    public const float WalkReferenceSpeed = 1.0f;

    /// <summary>
    ///     Drives the clip state machine for a player-controlled character: jump (one-shot, held until the clip
    ///     ends), walk (looped, speed-matched to planar speed) and idle (looped breathing). Missing clips fall
    ///     back gracefully so older asset exports keep working.
    /// </summary>
    public void ApplyMotion(in CharacterMotionState motion)
    {
        if (!motion.Driven)
            return;

        bool hasJump = Player.HasClip("Jump");
        bool hasIdle = Player.HasClip("Idle");
        bool isJumping = hasJump && Player.CurrentClipName == "Jump" && Player.IsPlaying;

        if (motion.JumpTriggered && hasJump)
        {
            Player.Play("Jump", crossfadeSeconds: 0.06f, speed: 1f, loop: false);
            return;
        }

        if (isJumping)
            return;

        string desired = motion.Moving || !hasIdle ? "Walk" : "Idle";
        float speed = motion.Moving ? Math.Clamp(motion.PlanarSpeed / WalkReferenceSpeed, 0.55f, 1.6f) : 1f;
        if (desired != Player.CurrentClipName)
            Player.Play(desired, crossfadeSeconds: 0.12f, speed: speed, loop: true);
        else
            Player.Speed = speed;
    }

    /// <summary>
    ///     Advances (or seeks) the animation, evaluates the pose and skins the active LOD into the renderer's
    ///     dynamic vertex buffers. Returns the number of bytes staged for upload this frame.
    /// </summary>
    public long Update(VulkanRenderer renderer, float dtSeconds, float? fixedTime, float distanceToCamera)
    {
        if (fixedTime is { } seekTime)
            Player.Seek(seekTime);
        else
            Player.Advance(dtSeconds);

        Player.Evaluate();

        RiggedAsset sharedRig = _asset.Rig;
        for (int s = 0; s < sharedRig.Skins.Length; s++)
            sharedRig.Skins[s].ComputeJointPalette(Player.GlobalMatrices, _sharedPalettes[s]);

        LastDistance = distanceToCamera;
        int level = SelectedLevel(distanceToCamera);
        CurrentLevel = level;

        LevelRuntime runtime = _levels[level];
        long uploadedBytes = 0;
        foreach (PrimitiveRuntime prim in runtime.Primitives)
        {
            float4x4[] shared = _sharedPalettes[prim.SharedSkinIndex];
            int[] map = prim.SlotToShared;
            float4x4[] palette = prim.Palette;
            for (int j = 0; j < map.Length; j++)
            {
                int sharedSlot = map[j];
                palette[j] = sharedSlot >= 0 && sharedSlot < shared.Length ? shared[sharedSlot] : float4x4.Identity;
            }

            LinearBlendSkinning.Deform(prim.Template, prim.Output, prim.Primitive.Weights, palette);
            renderer.UpdateDynamicMesh(prim.Handle, prim.Output);
            uploadedBytes += (long)prim.Output.Length * 72L;
        }

        return uploadedBytes;
    }

    public void Emit(RenderExtract target, float4x4 placement)
    {
        LevelRuntime runtime = _levels[Math.Max(0, CurrentLevel)];
        foreach (PrimitiveRuntime prim in runtime.Primitives)
        {
            target.AppendObject(new SceneObject
            {
                Model = placement,
                Material = prim.Primitive.Material,
                MeshIndex = prim.Handle,
                Layer = VerificationLayer.Vessel,
            });
        }

        if (CurrentLevel <= 0)
        {
            foreach (StaticRuntime item in _staticPrimitives)
            {
                if (item.NodeIndex < 0 || item.NodeIndex >= Player.GlobalMatrices.Length)
                    continue;

                float4x4 model = Player.GlobalMatrices[item.NodeIndex] * placement;
                target.AppendObject(new SceneObject
                {
                    Model = model,
                    Material = item.Material,
                    MeshIndex = item.Handle,
                    Layer = VerificationLayer.Vessel,
                });
            }
        }
    }

    private static int FindSharedSkin(SkinData skin, Dictionary<string, int>[] sharedNameLookup)
    {
        for (int s = 0; s < sharedNameLookup.Length; s++)
        {
            bool allFound = true;
            foreach (string name in skin.JointNames)
            {
                if (!sharedNameLookup[s].ContainsKey(name))
                {
                    allFound = false;
                    break;
                }
            }

            if (allFound)
                return s;
        }

        return 0;
    }

    private static int[] BuildSlotMap(SkinData skin, Dictionary<string, int> sharedLookup)
    {
        var map = new int[skin.JointCount];
        for (int j = 0; j < map.Length; j++)
            map[j] = sharedLookup.TryGetValue(skin.JointNames[j], out int shared) ? shared : -1;
        return map;
    }

    private sealed class LevelRuntime(RiggedAsset rig, PrimitiveRuntime[] primitives)
    {
        public RiggedAsset Rig { get; } = rig;

        public PrimitiveRuntime[] Primitives { get; } = primitives;
    }

    private sealed class PrimitiveRuntime
    {
        public required SkinnedPrimitive Primitive { get; init; }

        public required int Handle { get; init; }

        public required int SharedSkinIndex { get; init; }

        public required int[] SlotToShared { get; init; }

        public required float4x4[] Palette { get; init; }

        public required MeshVertex[] Template { get; init; }

        public required MeshVertex[] Output { get; init; }
    }

    private sealed record StaticRuntime(int Handle, int NodeIndex, Material Material);
}

/// <summary>
///     Owns all character instances and drives their per-frame animation/skinning work. Kept independent of the
///     scene extraction: <see cref="RenderExtract" /> decides where each character stands in render space and
///     calls <see cref="UpdateAndEmit" />.
/// </summary>
internal sealed class CharacterVisualSystem
{
    private readonly VulkanRenderer _renderer;
    private readonly IReadOnlyDictionary<string, CharacterModelAsset> _models;
    private readonly Dictionary<(string Model, int Index), CharacterInstance> _instances = [];

    public CharacterVisualSystem(VulkanRenderer renderer, IReadOnlyDictionary<string, CharacterModelAsset> models)
    {
        _renderer = renderer;
        _models = models;
    }

    public float LastSkinMilliseconds { get; private set; }

    public long LastUploadedBytes { get; private set; }

    public int InstanceCount => _instances.Count;

    public CharacterInstance? GetOrCreate(string modelId, int index, float targetHeight, string? clipName)
    {
        if (_instances.TryGetValue((modelId, index), out CharacterInstance? existing))
            return existing;

        if (!_models.TryGetValue(modelId, out CharacterModelAsset? asset))
            return null;

        try
        {
            var instance = new CharacterInstance(_renderer, asset, targetHeight, clipName);
            _instances[(modelId, index)] = instance;
            Log.Info(
                $"[anim] 创建角色实例 {modelId}#{index}: 缩放 {instance.UniformScale:F5}（目标身高 {targetHeight:F2} m），" +
                $"默认动作 '{instance.Player.CurrentClipName}'，{instance.LevelCount} 级 LOD"
            );
            return instance;
        }
        catch (Exception exception)
        {
            Log.Error($"[anim] 创建角色实例 {modelId}#{index} 失败: {exception.Message}");
            throw;
        }
    }

    public void UpdateAndEmit(CharacterInstance instance, float4x4 placement, float dtSeconds, float? fixedTime, RenderExtract target, in CharacterMotionState motion = default)
    {
        if (fixedTime is null)
            instance.ApplyMotion(in motion);

        float3 bindCenter = instance.BindCenter;
        float3 center = LinearBlendSkinning.TransformPoint(in placement, in bindCenter);
        float distance = MathF.Sqrt((center.X * center.X) + (center.Y * center.Y) + (center.Z * center.Z));

        int previousLevel = instance.CurrentLevel;
        var watch = Stopwatch.StartNew();
        long bytes = instance.Update(_renderer, dtSeconds, fixedTime, distance);
        watch.Stop();

        LastSkinMilliseconds = (float)watch.Elapsed.TotalMilliseconds;
        LastUploadedBytes = bytes;

        if (previousLevel != instance.CurrentLevel)
        {
            Log.Info(
                $"[lod] character {instance.Player.CurrentClipName}: 距离 {distance:F1} m → LOD{instance.CurrentLevel}" +
                (previousLevel < 0 ? "（初始）" : $"（原 LOD{previousLevel}）")
            );
        }

        instance.Emit(target, placement);
    }
}
