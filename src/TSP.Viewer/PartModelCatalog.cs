using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using TSP.Render;

namespace TSP.Viewer;

/// <summary>
///     Loads the vessel part models listed in <c>data/models/manifest.json</c>. The manifest is tracked in the
///     repository; the glTF files themselves live on GitHub Releases and are fetched into <c>data/models/</c>
///     by <c>scripts\fetch-models.cmd</c> (tools/TSP.Assets). Model textures are appended to the renderer's
///     shared texture table here, before the renderer is constructed, and each material's local texture indices
///     are rebased onto that table.
/// </summary>
internal static class PartModelCatalog
{
    public const string ManifestPath = "data/models/manifest.json";

    /// <summary>Directory (relative to the working directory) the manifest's paths are resolved against.</summary>
    public const string DefaultModelsDirectory = "data/models";

    public static IReadOnlyDictionary<string, GltfContent> Load(
        string manifestPath,
        string repositoryRoot,
        List<TextureSource> textureSources
    )
    {
        var models = new Dictionary<string, GltfContent>(StringComparer.Ordinal);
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

            GltfContent content = GltfImporter.Load(entryPath);

            int textureBase = textureSources.Count;
            foreach (TextureSource texture in content.Textures)
                textureSources.Add(texture);

            if (textureBase + content.Textures.Length > VulkanRenderer.MaxTextures)
                throw new InvalidOperationException(
                    $"零件 '{partId}' 的贴图使纹理表超出上限: 需要到槽 {textureBase + content.Textures.Length - 1}，上限 {VulkanRenderer.MaxTextures}"
                );

            for (int i = 0; i < content.Objects.Length; i++)
            {
                SceneObject item = content.Objects[i];
                item.Material = RebaseTextures(item.Material, textureBase);
                content.Objects[i] = item;
            }

            models[partId] = content;

            int triangles = 0;
            foreach (MeshData mesh in content.Meshes)
                triangles += mesh.Indices.Length / 3;

            Console.WriteLine(
                $"[models] {partId}: {content.Objects.Length} 个绘制对象 / {triangles} 三角面 / " +
                $"{content.Textures.Length} 张贴图（纹理槽 {textureBase}..{textureBase + content.Textures.Length - 1}）"
            );
        }

        return models;
    }

    private static Material RebaseTextures(Material material, int textureBase)
    {
        if (textureBase == 0)
            return material;

        material.BaseColorTexture = Rebase(material.BaseColorTexture, textureBase);
        material.MetallicRoughnessTexture = Rebase(material.MetallicRoughnessTexture, textureBase);
        material.NormalTexture = Rebase(material.NormalTexture, textureBase);
        material.DetailTexture = Rebase(material.DetailTexture, textureBase);
        material.DetailNormalTexture = Rebase(material.DetailNormalTexture, textureBase);
        material.DetailTextureLevel1 = Rebase(material.DetailTextureLevel1, textureBase);
        material.DetailNormalTextureLevel1 = Rebase(material.DetailNormalTextureLevel1, textureBase);
        material.DetailTextureLevel2 = Rebase(material.DetailTextureLevel2, textureBase);
        material.DetailNormalTextureLevel2 = Rebase(material.DetailNormalTextureLevel2, textureBase);
        return material;

        static int Rebase(int index, int offset) => index < 0 ? index : index + offset;
    }

    private static string RequireString(JsonElement element, ReadOnlySpan<byte> property, string manifestPath)
    {
        if (!element.TryGetProperty(property, out JsonElement value) || value.ValueKind != JsonValueKind.String)
            throw new InvalidOperationException($"模型清单 '{manifestPath}' 的条目缺少字符串字段 '{System.Text.Encoding.UTF8.GetString(property)}'");

        return value.GetString()!;
    }
}
