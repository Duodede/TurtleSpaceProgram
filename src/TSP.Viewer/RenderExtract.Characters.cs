using System.Collections.Generic;
using Brutal.Numerics;
using TSP.Core.Numerics;
using TSP.Render;

namespace TSP.Viewer;

/// <summary>Character (rigged/skinned) support for <see cref="RenderExtract" />: delegation to <see cref="CharacterVisualSystem" />.</summary>
internal sealed partial class RenderExtract
{
    private CharacterVisualSystem? _characters;
    private long _characterLogFrame = -1;

    public void RegisterCharacters(IReadOnlyDictionary<string, CharacterModelAsset> models)
    {
        _characters = new CharacterVisualSystem(_renderer, models);
    }

    /// <summary>
    ///     Places one character instance in the world for this frame: the caller gives the feet position in world
    ///     space (<paramref name="baseWorld" />) plus surface up and facing directions. The extract converts them
    ///     into camera-relative render space, advances the animation by <paramref name="dtSeconds" /> (or freezes
    ///     it at <paramref name="fixedTime" /> for deterministic screenshots), skins the active LOD and appends the
    ///     primitives to the scene object list.
    /// </summary>
    public void AddCharacter(
        string modelId,
        int index,
        Double3 baseWorld,
        Double3 up,
        Double3 forward,
        Double3 eye,
        float dtSeconds,
        float targetHeight,
        string? clipName = null,
        float? fixedTime = null,
        CharacterMotionState motion = default
    )
    {
        if (_characters is null)
            return;

        CharacterInstance? instance = _characters.GetOrCreate(modelId, index, targetHeight, clipName);
        if (instance is null)
        {
            if (Log.Frame == 1)
                Log.Warn($"[anim] 未找到角色模型 '{modelId}'，跳过绘制");
            return;
        }

        float4x4 placement = ModelMatrix(
            ToLocal(baseWorld, eye),
            instance.UniformScale,
            ToLocalDir(up),
            ToLocalDir(forward)
        );

        _characters.UpdateAndEmit(instance, placement, dtSeconds, fixedTime, this, in motion);

        if (Log.Frame == 1 || (Log.Frame % 30 == 0 && _characterLogFrame != Log.Frame))
        {
            _characterLogFrame = Log.Frame;
            Log.Info(
                $"[anim] {modelId}#{index}: clip={instance.Player.CurrentClipName} t={instance.Player.CurrentTime:F3}s " +
                $"LOD{instance.CurrentLevel} 距离={instance.LastDistance:F1}m 蒙皮={_characters.LastSkinMilliseconds:F2}ms " +
                $"上传={_characters.LastUploadedBytes / 1024.0:F1}KB"
            );
        }
    }

    /// <summary>Appends one draw object to the frame's object list, growing the buffer when needed.</summary>
    internal void AppendObject(in SceneObject obj)
    {
        if (_objectCount >= _objects.Length)
            EnsureObjectCapacity(_objectCount + 1);

        _objects[_objectCount++] = obj;
    }
}
