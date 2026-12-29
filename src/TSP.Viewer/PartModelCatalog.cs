using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Brutal.Numerics;
using TSP.Render;

namespace TSP.Viewer;

/// <summary>
///     Loads the vessel part models listed in <c>data/models/manifest.json</c>. The manifest is tracked in the
///     repository; the glTF files themselves live on GitHub Releases and are fetched into <c>data/models/</c>
///     by <c>scripts\fetch-models.cmd</c> (tools/TSP.Assets). Model textures are appended to the renderer's
///     shared texture table here, before the renderer is constructed, and each material's local texture indices
///     are rebased onto that table.
///     <para>
///         Every manifest entry is a LOD chain: the entry file (LOD0) plus sibling files
///         <c>&lt;stem&gt;_lod1.gltf</c> / <c>&lt;stem&gt;_lod2.gltf</c>. Coarser LODs reference the same PNGs
///         as LOD0, so they load through <see cref="GltfImporter.LoadShared" /> and reuse the already-added
///         texture slots instead of spending new ones. Missing coarser files only shorten the chain; the nearest
///         available level stays in use.
///     </para>
/// </summary>
internal static class PartModelCatalog
{
    public const string ManifestPath = "data/models/manifest.json";

    /// <summary>Directory (relative to the working directory) the manifest's paths are resolved against.</summary>
    public const string DefaultModelsDirectory = "data/models";

    public static IReadOnlyDictionary<string, PartModel> Load(
        string manifestPath,
        string repositoryRoot,
        List<TextureSource> textureSources
    )
    {
        var models = new Dictionary<string, PartModel>(StringComparer.Ordinal);
        if (!File.Exists(manifestPath))
            throw new FileNotFoundException(
                $"模型清单不存在: '{manifestPath}'（应以仓库根目录为工作目录运行，并确认 manifest 已提交）",
                manifestPath
            );

        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(manifestPath));
        JsonElement root = document.RootElement;

        string modelsDirectory = Path.Combine(repositoryRoot, DefaultModelsDirectory);
        if (root.TryGetProperty("dest"u8, out JsonElement destElement) && destElement.ValueKind == JsonValueKind.String)
            modelsDirectory = Path.Combine(repositoryRoot, destElement.GetString()!);

        if (!root.TryGetProperty("models"u8, out JsonElement modelsElement) || modelsElement.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException($"模型清单 '{manifestPath}' 缺少 models 数组");

        // Image file path (+ sRGB role) → global texture slot, shared by all parts and LOD levels.
        var textureSlots = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (JsonElement entry in modelsElement.EnumerateArray())
        {
            string partId = RequireString(entry, "partId"u8, manifestPath);
            string entryFile = RequireString(entry, "entry"u8, manifestPath);
            string entryPath = Path.Combine(modelsDirectory, entryFile);

            if (!File.Exists(entryPath))
                throw new FileNotFoundException(
                    $"零件 '{partId}' 的模型文件缺失: '{entryPath}'。请先运行 scripts\\fetch-models.cmd 从 GitHub Releases 拉取模型资产",
                    entryPath
                );

            int textureBase = textureSources.Count;
            string directory = Path.GetDirectoryName(entryPath) ?? modelsDirectory;
            string stem = Path.GetFileNameWithoutExtension(entryPath);

            var levels = new List<GltfContent>();
            var triangleCounts = new List<int>();

            for (int level = 0; level < PartLodPolicy.MaxLevels; level++)
            {
                string levelPath = level == 0
                    ? entryPath
                    : Path.Combine(directory, $"{stem}_lod{level}.gltf");

                if (level > 0 && !File.Exists(levelPath))
                {
                    Console.WriteLine(
                        $"[models] {partId}: 缺少 {Path.GetFileName(levelPath)}，LOD{level} 及以上回退到 LOD{levels.Count - 1}"
                    );
                    break;
                }

                GltfContent content = GltfImporter.LoadShared(levelPath, textureSources, textureSlots);

                if (textureSources.Count > VulkanRenderer.MaxTextures)
                    throw new InvalidOperationException(
                        $"零件 '{partId}' 的贴图使纹理表超出上限: 需要到槽 {textureSources.Count - 1}，上限 {VulkanRenderer.MaxTextures}"
                    );

                levels.Add(content);
                triangleCounts.Add(CountTriangles(content));
            }

            (float3 center, float radius) = ComputeBounds(levels[0]);
            models[partId] = new PartModel(levels.ToArray(), center, radius);

            int newTextures = levels[0].Textures.Length;
            string textureInfo = newTextures > 0
                ? $"{newTextures} 张贴图（纹理槽 {textureBase}..{textureBase + newTextures - 1}）"
                : "贴图全部复用";
            string lodInfo = string.Join(" / ", triangleCounts);

            Console.WriteLine(
                $"[models] {partId}: {levels[0].Objects.Length} 个绘制对象 / 三角面 LOD0..{levels.Count - 1} = {lodInfo} / {textureInfo}"
            );
        }

        return models;
    }

    private static int CountTriangles(GltfContent content)
    {
        int triangles = 0;
        foreach (MeshData mesh in content.Meshes)
            triangles += mesh.Indices.Length / 3;
        return triangles;
    }

    /// <summary>Bounds of the LOD0 objects in part-local space (base at the origin): centre and bounding radius.</summary>
    private static (float3 Center, float Radius) ComputeBounds(GltfContent content)
    {
        float minX = float.PositiveInfinity, minY = float.PositiveInfinity, minZ = float.PositiveInfinity;
        float maxX = float.NegativeInfinity, maxY = float.NegativeInfinity, maxZ = float.NegativeInfinity;

        foreach (SceneObject item in content.Objects)
        {
            MeshData mesh = content.Meshes[item.MeshIndex];
            foreach (MeshVertex vertex in mesh.Vertices)
            {
                float3 p = TransformPoint(item.Model, vertex.Position);
                if (p.X < minX) minX = p.X;
                if (p.Y < minY) minY = p.Y;
                if (p.Z < minZ) minZ = p.Z;
                if (p.X > maxX) maxX = p.X;
                if (p.Y > maxY) maxY = p.Y;
                if (p.Z > maxZ) maxZ = p.Z;
            }
        }

        if (!float.IsFinite(minX))
            return (default, 0f);

        var center = new float3((minX + maxX) * 0.5f, (minY + maxY) * 0.5f, (minZ + maxZ) * 0.5f);
        float maxDistanceSq = 0f;

        foreach (SceneObject item in content.Objects)
        {
            MeshData mesh = content.Meshes[item.MeshIndex];
            foreach (MeshVertex vertex in mesh.Vertices)
            {
                float3 p = TransformPoint(item.Model, vertex.Position) - center;
                float distanceSq = (p.X * p.X) + (p.Y * p.Y) + (p.Z * p.Z);
                if (distanceSq > maxDistanceSq)
                    maxDistanceSq = distanceSq;
            }
        }

        return (center, MathF.Sqrt(maxDistanceSq));
    }

    /// <summary>Row-vector transform: <c>p * m</c> (matches the shader's vertex transform convention).</summary>
    private static float3 TransformPoint(float4x4 m, float3 p) =>
        new(
            (p.X * m.X.X) + (p.Y * m.Y.X) + (p.Z * m.Z.X) + m.W.X,
            (p.X * m.X.Y) + (p.Y * m.Y.Y) + (p.Z * m.Z.Y) + m.W.Y,
            (p.X * m.X.Z) + (p.Y * m.Y.Z) + (p.Z * m.Z.Z) + m.W.Z
        );

    private static string RequireString(JsonElement element, ReadOnlySpan<byte> property, string manifestPath)
    {
        if (!element.TryGetProperty(property, out JsonElement value) || value.ValueKind != JsonValueKind.String)
            throw new InvalidOperationException($"模型清单 '{manifestPath}' 的条目缺少字符串字段 '{System.Text.Encoding.UTF8.GetString(property)}'");

        return value.GetString()!;
    }
}