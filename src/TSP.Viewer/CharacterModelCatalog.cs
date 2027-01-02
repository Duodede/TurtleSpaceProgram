using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Brutal.Numerics;
using TSP.Render;
using TSP.Render.Animation;

namespace TSP.Viewer;

/// <summary>One character's runtime asset: the LOD chain (0 = finest, with skeleton + clips) and its bind bounds.</summary>
internal sealed class CharacterModelAsset
{
    public CharacterModelAsset(string id, GltfContent[] levels, float3 bindMin, float3 bindMax)
    {
        Id = id;
        Levels = levels;
        BindMin = bindMin;
        BindMax = bindMax;
    }

    public string Id { get; }

    public GltfContent[] Levels { get; }

    /// <summary>Rigged data of LOD0: shared skeleton hierarchy, clips, skins and skinned primitives.</summary>
    public RiggedAsset Rig => Levels[0].Rig
        ?? throw new InvalidOperationException($"Character '{Id}' LOD0 has no rig data");

    /// <summary>Bind-pose bounds of LOD0 in glTF asset units (Y-up).</summary>
    public float3 BindMin { get; }

    public float3 BindMax { get; }

    public float BindHeight => MathF.Max(BindMax.Y - BindMin.Y, 1e-3f);

    public float3 BindCenter => new(
        (BindMin.X + BindMax.X) * 0.5f,
        (BindMin.Y + BindMax.Y) * 0.5f,
        (BindMin.Z + BindMax.Z) * 0.5f
    );

    public string DefaultClipName
    {
        get
        {
            RiggedAsset rig = Rig;
            if (rig.FindClip("Walk") >= 0)
                return "Walk";
            return rig.Clips.Length > 0 ? rig.Clips[0].Name : string.Empty;
        }
    }
}

/// <summary>
///     Loads rigged character models listed in <c>data/characters/manifest.json</c>. Mirrors
///     <see cref="PartModelCatalog" />: the manifest is tracked in git, the glTF/PNG payload is fetched from a
///     GitHub Release into <c>data/characters/</c>; textures are appended to the renderer's shared texture table
///     (before <see cref="RenderHost" /> / <c>VulkanRenderer</c> is constructed) and all LOD files reference the
///     same external PNGs so <see cref="GltfImporter.LoadShared" /> reuses the LOD0 slots.
/// </summary>
internal static class CharacterModelCatalog
{
    public const string ManifestPath = "data/characters/manifest.json";

    public const string DefaultCharactersDirectory = "data/characters";

    public static IReadOnlyDictionary<string, CharacterModelAsset> Load(
        string manifestPath,
        string repositoryRoot,
        List<TextureSource> textureSources,
        Dictionary<string, int>? sharedTextureSlots = null
    )
    {
        if (!File.Exists(manifestPath))
            throw new FileNotFoundException(
                $"角色清单不存在: '{manifestPath}'（应以仓库根目录为工作目录运行；本地可用 tools/character/export_turman_gltf.py 生成角色资产）",
                manifestPath
            );

        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(manifestPath));
        JsonElement root = document.RootElement;

        string charactersDirectory = Path.Combine(repositoryRoot, DefaultCharactersDirectory);
        if (root.TryGetProperty("dest"u8, out JsonElement destElement) && destElement.ValueKind == JsonValueKind.String)
            charactersDirectory = Path.Combine(repositoryRoot, destElement.GetString()!);

        bool isPackages = root.TryGetProperty("packages"u8, out JsonElement entries);
        if (!isPackages)
        {
            if (!root.TryGetProperty("models"u8, out entries) || entries.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException($"角色清单 '{manifestPath}' 缺少 packages/models 数组");
        }

        var slotsByImageKey = sharedTextureSlots ?? new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var result = new Dictionary<string, CharacterModelAsset>(StringComparer.Ordinal);

        foreach (JsonElement entry in entries.EnumerateArray())
        {
            string id = entry.TryGetProperty("name"u8, out JsonElement nameElement) && nameElement.ValueKind == JsonValueKind.String
                ? nameElement.GetString()!
                : RequireString(entry, "partId"u8, manifestPath);
            string entryFile = RequireString(entry, "entry"u8, manifestPath);
            string entryPath = Path.Combine(charactersDirectory, entryFile);

            if (!File.Exists(entryPath))
                throw new FileNotFoundException(
                    $"角色 '{id}' 的模型文件缺失: '{entryPath}'。本地请先运行 tools\\character\\export_turman_gltf.py，或运行 scripts\\fetch-characters.cmd 拉取角色资产",
                    entryPath
                );

            int textureBase = textureSources.Count;
            string directory = Path.GetDirectoryName(entryPath) ?? charactersDirectory;
            string stem = Path.GetFileNameWithoutExtension(entryPath);

            var levels = new List<GltfContent>();
            for (int level = 0; level < PartLodPolicy.MaxLevels; level++)
            {
                string levelPath = level == 0
                    ? entryPath
                    : Path.Combine(directory, $"{stem}_lod{level}.gltf");

                if (level > 0 && !File.Exists(levelPath))
                {
                    Log.Info($"[characters] {id}: 缺少 {Path.GetFileName(levelPath)}，LOD{level} 及以上回退到 LOD{levels.Count - 1}");
                    break;
                }

                GltfContent content = GltfImporter.LoadShared(levelPath, textureSources, slotsByImageKey);
                if (content.Rig is null)
                    throw new InvalidOperationException(
                        $"角色 '{id}' 的 LOD{level} 文件没有 skin/节点数据: '{levelPath}'"
                    );

                if (textureSources.Count > VulkanRenderer.MaxTextures)
                    throw new InvalidOperationException(
                        $"角色 '{id}' 的贴图使纹理表超出上限: 需要到槽 {textureSources.Count - 1}，上限 {VulkanRenderer.MaxTextures}"
                    );

                levels.Add(content);
            }

            (float3 min, float3 max) = ComputeBindBounds(levels[0]);
            var asset = new CharacterModelAsset(id, levels.ToArray(), min, max);
            RiggedAsset rig = asset.Rig;
            int newTextures = levels[0].Textures.Length;
            Log.Info(
                $"[characters] {id}: {levels.Count} 级 LOD，绑定高度 {asset.BindHeight:F2}（资产单位），" +
                $"{rig.SkinnedPrimitives.Length} 个蒙皮子网格，{rig.Skins.Length} 个 skin，{rig.Clips.Length} 个动作" +
                $"{(rig.Clips.Length > 0 ? " (" + string.Join("/", System.Linq.Enumerable.Select(rig.Clips, c => c.Name)) + ")" : "")}，" +
                $"{(newTextures > 0 ? $"{newTextures} 张贴图（槽 {textureBase}..{textureSources.Count - 1}）" : "贴图全部复用")}"
            );
            result[id] = asset;
        }

        return result;
    }

    private static (float3 Min, float3 Max) ComputeBindBounds(GltfContent content)
    {
        var min = new float3(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
        var max = new float3(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);
        RiggedAsset? rig = content.Rig;

        void Include(int meshIndex)
        {
            if (meshIndex < 0 || meshIndex >= content.Meshes.Length)
                return;

            foreach (MeshVertex v in content.Meshes[meshIndex].Vertices)
            {
                min = new float3(MathF.Min(min.X, v.Position.X), MathF.Min(min.Y, v.Position.Y), MathF.Min(min.Z, v.Position.Z));
                max = new float3(MathF.Max(max.X, v.Position.X), MathF.Max(max.Y, v.Position.Y), MathF.Max(max.Z, v.Position.Z));
            }
        }

        if (rig is not null)
        {
            foreach (SkinnedPrimitive prim in rig.SkinnedPrimitives)
                Include(prim.MeshIndex);
            foreach (StaticPrimitiveBinding binding in rig.StaticPrimitives)
                Include(binding.MeshIndex);
        }
        else
        {
            foreach (SceneObject obj in content.Objects)
                Include(obj.MeshIndex);
        }

        if (!float.IsFinite(min.X))
            return (new float3(-0.5f, 0f, -0.5f), new float3(0.5f, 1f, 0.5f));

        return (min, max);
    }

    private static string RequireString(JsonElement element, ReadOnlySpan<byte> property, string manifestPath)
    {
        if (!element.TryGetProperty(property, out JsonElement value) || value.ValueKind != JsonValueKind.String)
            throw new InvalidOperationException(
                $"清单 '{manifestPath}' 缺字符串字段 '{System.Text.Encoding.UTF8.GetString(property)}'"
            );

        return value.GetString()!;
    }
}
