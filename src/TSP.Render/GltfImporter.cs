using Brutal.GltfApi;
using Brutal.Numerics;

namespace TSP.Render;

/// <summary>
///     Turns a glTF 2.0 file into renderer data. Supports the static subset the project needs: indexed triangle
///     meshes with position/normal/uv, metallic-roughness materials, and textures that are either embedded in a
///     buffer view or referenced by URI. Skins, animations, morph targets and Draco are ignored on purpose.
/// </summary>
public static class GltfImporter
{
    public static GltfContent Load(string path)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException($"glTF file not found: '{path}'", path);

        using var loader = new GltfLoader(path);
        var document = loader.GltfJson;

        var textures = LoadTextures(loader, document, path);
        var materials = LoadMaterials(document);
        var (meshes, objects) = LoadGeometry(loader, document, materials);

        return new GltfContent(meshes, objects, textures);
    }

    private static TextureSource[] LoadTextures(GltfLoader loader, Gltf document, string path)
    {
        if (document.Textures is null || document.Textures.Length == 0)
            return [];

        var baseDirectory = Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".";
        var textures = new TextureSource[document.Textures.Length];

        for (var i = 0; i < document.Textures.Length; i++)
        {
            var source = document.Textures[i].Source;
            if (source is null)
                throw new InvalidOperationException($"Texture {i} in '{path}' has no image source");

            var image = document.Images![source.Value];
            var name = string.IsNullOrEmpty(image.Name) ? $"texture{i}" : image.Name;
            var sampler = MapSampler(document, document.Textures[i].Sampler);

            if (image.BufferView is { } view)
            {
                textures[i] = TextureSource.FromEncoded(name, loader.GetBufferView(view), sampler);
                continue;
            }

            if (string.IsNullOrEmpty(image.Uri))
                throw new InvalidOperationException($"Image {source.Value} in '{path}' has neither bufferView nor uri");

            textures[i] = image.Uri.StartsWith("data:", StringComparison.Ordinal)
                ? TextureSource.FromEncoded(name, DecodeDataUri(image.Uri), sampler)
                : TextureSource.FromFile(Path.Combine(baseDirectory, image.Uri), sampler);
        }

        return textures;
    }

    /// <summary>Maps glTF's numeric sampler constants onto our sampler state; defaults match the spec.</summary>
    private static TextureSampler MapSampler(Gltf document, int? samplerIndex)
    {
        if (samplerIndex is null || document.Samplers is null || samplerIndex.Value >= document.Samplers.Length)
            return TextureSampler.Default;

        var sampler = document.Samplers[samplerIndex.Value];

        return new TextureSampler(
            MapWrapS(sampler.WrapS),
            MapWrapT(sampler.WrapT),
            MapMinFilter(sampler.MinFilter),
            MapMagFilter(sampler.MagFilter),
            MapMipFilter(sampler.MinFilter)
        );

        static TextureWrap MapWrapS(Sampler.WrapSEnum value) => value switch
        {
            Sampler.WrapSEnum.ClampToEdge => TextureWrap.ClampToEdge,
            Sampler.WrapSEnum.MirroredRepeat => TextureWrap.MirroredRepeat,
            _ => TextureWrap.Repeat,
        };

        static TextureWrap MapWrapT(Sampler.WrapTEnum value) => value switch
        {
            Sampler.WrapTEnum.ClampToEdge => TextureWrap.ClampToEdge,
            Sampler.WrapTEnum.MirroredRepeat => TextureWrap.MirroredRepeat,
            _ => TextureWrap.Repeat,
        };

        static TextureFilter MapMinFilter(Sampler.MinFilterEnum? value) =>
            value is null or Sampler.MinFilterEnum.Nearest or Sampler.MinFilterEnum.NearestMipmapNearest
                or Sampler.MinFilterEnum.NearestMipmapLinear
                ? TextureFilter.Nearest
                : TextureFilter.Linear;

        static TextureFilter MapMagFilter(Sampler.MagFilterEnum? value) =>
            value == Sampler.MagFilterEnum.Nearest ? TextureFilter.Nearest : TextureFilter.Linear;

        static TextureFilter MapMipFilter(Sampler.MinFilterEnum? value) =>
            value is Sampler.MinFilterEnum.NearestMipmapNearest or Sampler.MinFilterEnum.NearestMipmapLinear
                ? TextureFilter.Nearest
                : TextureFilter.Linear;
    }

    private static Material[] LoadMaterials(Gltf document)
    {
        if (document.Materials is null || document.Materials.Length == 0)
            return [Material.Dielectric(new float3(0.8f, 0.8f, 0.8f), 0.8f)];

        var materials = new Material[document.Materials.Length];
        for (var i = 0; i < document.Materials.Length; i++)
        {
            var source = document.Materials[i];
            var pbr = source.PbrMetallicRoughness;

            materials[i] = new Material
            {
                BaseColor = pbr?.BaseColorFactor ?? new float4(1, 1, 1, 1),
                Emissive = source.EmissiveFactor,
                Metallic = pbr?.MetallicFactor ?? 1.0f,
                Roughness = pbr?.RoughnessFactor ?? 1.0f,
                BaseColorTexture = pbr?.BaseColorTexture?.Index ?? -1,
                MetallicRoughnessTexture = pbr?.MetallicRoughnessTexture?.Index ?? -1,
                NormalTexture = source.NormalTexture?.Index ?? -1,
                NormalScale = source.NormalTexture?.Scale ?? 1.0f,
                DetailTexture = -1,
                DetailNormalTexture = -1,
                DetailTextureLevel1 = -1,
                DetailNormalTextureLevel1 = -1,
                DetailTextureLevel2 = -1,
                DetailNormalTextureLevel2 = -1,
                AlphaMode = source.AlphaMode switch
                {
                    Brutal.GltfApi.Material.AlphaModeEnum.Blend => AlphaMode.Blend,
                    Brutal.GltfApi.Material.AlphaModeEnum.Mask => AlphaMode.Mask,
                    _ => AlphaMode.Opaque,
                },
                AlphaCutoff = source.AlphaCutoff,
            };
        }

        return materials;
    }

    private static (MeshData[] Meshes, SceneObject[] Objects) LoadGeometry(
        GltfLoader loader,
        Gltf document,
        Material[] materials
    )
    {
        // One MeshData per glTF primitive: a primitive is the unit that carries a single material.
        var meshes = new List<MeshData>();
        var primitiveMaterial = new List<int>();
        var primitiveMeshOf = new Dictionary<(int Mesh, int Primitive), int>();

        for (var meshIndex = 0; meshIndex < document.Meshes.Length; meshIndex++)
        {
            var mesh = document.Meshes[meshIndex];
            for (var primitiveIndex = 0; primitiveIndex < mesh.Primitives.Length; primitiveIndex++)
            {
                var primitive = mesh.Primitives[primitiveIndex];
                if (primitive.Mode != MeshPrimitive.ModeEnum.Triangles)
                    continue;

                var meshData = ReadPrimitive(loader, document, primitive, $"{mesh.Name ?? $"mesh{meshIndex}"}#{primitiveIndex}");
                if (meshData is null)
                    continue;

                primitiveMeshOf[(meshIndex, primitiveIndex)] = meshes.Count;
                primitiveMaterial.Add(primitive.Material ?? 0);
                meshes.Add(meshData);
            }
        }

        var objects = new List<SceneObject>();
        var sceneIndex = document.Scene ?? 0;
        if (document.Scenes is { Length: > 0 } && sceneIndex < document.Scenes.Length)
        {
            foreach (var nodeIndex in document.Scenes[sceneIndex].Nodes)
                Walk(nodeIndex, float4x4.Identity);

            void Walk(int nodeIndex, float4x4 parent)
            {
                var node = document.Nodes[nodeIndex];
                var world = NodeTransform(node) * parent;

                if (node.Mesh is { } meshIndex)
                {
                    var mesh = document.Meshes[meshIndex];
                    for (var primitiveIndex = 0; primitiveIndex < mesh.Primitives.Length; primitiveIndex++)
                    {
                        if (!primitiveMeshOf.TryGetValue((meshIndex, primitiveIndex), out var resolved))
                            continue;

                        objects.Add(
                            new SceneObject
                            {
                                MeshIndex = resolved,
                                Model = world,
                                Material = materials[Math.Clamp(primitiveMaterial[resolved], 0, materials.Length - 1)],
                            }
                        );
                    }
                }

                if (node.Children is null)
                    return;

                foreach (var child in node.Children)
                    Walk(child, world);
            }
        }

        return (meshes.ToArray(), objects.ToArray());
    }

    private static float4x4 NodeTransform(Node node)
    {
        // A node has either an explicit matrix or a translation/rotation/scale triple, never both.
        if (!IsIdentity(node.Matrix))
            return node.Matrix;

        var rotation = float4x4.CreateFromQuaternion(node.Rotation);
        var scale = float4x4.CreateScale(node.Scale);
        var translation = float4x4.CreateTranslation(node.Translation);

        // Row-vector convention: scale, then rotate, then translate.
        return scale * rotation * translation;
    }

    private static bool IsIdentity(float4x4 matrix)
    {
        const float Tolerance = 1e-6f;
        return Near(matrix.X, new float4(1, 0, 0, 0), Tolerance)
            && Near(matrix.Y, new float4(0, 1, 0, 0), Tolerance)
            && Near(matrix.Z, new float4(0, 0, 1, 0), Tolerance)
            && Near(matrix.W, new float4(0, 0, 0, 1), Tolerance);

        static bool Near(float4 a, float4 b, float tolerance) =>
            MathF.Abs(a.X - b.X) <= tolerance
            && MathF.Abs(a.Y - b.Y) <= tolerance
            && MathF.Abs(a.Z - b.Z) <= tolerance
            && MathF.Abs(a.W - b.W) <= tolerance;
    }

    private static MeshData? ReadPrimitive(
        GltfLoader loader,
        Gltf document,
        MeshPrimitive primitive,
        string name
    )
    {
        if (!primitive.Attributes.TryGetValue("POSITION", out var positionAccessor))
            return null;

        var positions = ReadVector3(loader, document, positionAccessor);
        var normals = primitive.Attributes.TryGetValue("NORMAL", out var normalAccessor)
            ? ReadVector3(loader, document, normalAccessor)
            : null;
        var uvs = primitive.Attributes.TryGetValue("TEXCOORD_0", out var uvAccessor)
            ? ReadVector2(loader, document, uvAccessor)
            : null;
        var tangents = primitive.Attributes.TryGetValue("TANGENT", out var tangentAccessor)
            ? ReadVector4(loader, document, tangentAccessor)
            : null;

        var vertices = new MeshVertex[positions.Length];
        for (var i = 0; i < vertices.Length; i++)
            vertices[i] = new MeshVertex(
                positions[i],
                normals is null ? new float3(0, 1, 0) : normals[i],
                uvs is null ? default : uvs[i],
                tangents is null ? MeshVertex.DefaultTangent : tangents[i]
            );

        var indices = primitive.Indices is { } indexAccessor
            ? ReadIndices(loader, document, indexAccessor)
            : Enumerable.Range(0, vertices.Length).Select(i => (uint)i).ToArray();

        return new MeshData(name, vertices, indices);
    }

    private static float3[] ReadVector3(GltfLoader loader, Gltf document, int accessorIndex)
    {
        var accessor = document.Accessors[accessorIndex];
        var stride = document.BufferViews[accessor.BufferView!.Value].ByteStride ?? 12;
        var span = loader.GetAccessorBufferSpan(accessorIndex);

        var values = new float3[accessor.Count];
        for (var i = 0; i < values.Length; i++)
        {
            var element = span.Slice(i * stride, 12);
            values[i] = new float3(
                BitConverter.ToSingle(element[..4]),
                BitConverter.ToSingle(element.Slice(4, 4)),
                BitConverter.ToSingle(element.Slice(8, 4))
            );
        }

        return values;
    }

    private static float4[] ReadVector4(GltfLoader loader, Gltf document, int accessorIndex)
    {
        var accessor = document.Accessors[accessorIndex];
        var stride = document.BufferViews[accessor.BufferView!.Value].ByteStride ?? 16;
        var span = loader.GetAccessorBufferSpan(accessorIndex);

        var values = new float4[accessor.Count];
        for (var i = 0; i < values.Length; i++)
        {
            var element = span.Slice(i * stride, 16);
            values[i] = new float4(
                BitConverter.ToSingle(element[..4]),
                BitConverter.ToSingle(element.Slice(4, 4)),
                BitConverter.ToSingle(element.Slice(8, 4)),
                BitConverter.ToSingle(element.Slice(12, 4))
            );
        }

        return values;
    }

    private static float2[] ReadVector2(GltfLoader loader, Gltf document, int accessorIndex)
    {
        var accessor = document.Accessors[accessorIndex];
        var stride = document.BufferViews[accessor.BufferView!.Value].ByteStride ?? 8;
        var span = loader.GetAccessorBufferSpan(accessorIndex);

        var values = new float2[accessor.Count];
        for (var i = 0; i < values.Length; i++)
        {
            var element = span.Slice(i * stride, 8);
            values[i] = new float2(BitConverter.ToSingle(element[..4]), BitConverter.ToSingle(element.Slice(4, 4)));
        }

        return values;
    }

    private static uint[] ReadIndices(GltfLoader loader, Gltf document, int accessorIndex)
    {
        var accessor = document.Accessors[accessorIndex];
        var span = loader.GetAccessorBufferSpan(accessorIndex);
        var values = new uint[accessor.Count];

        for (var i = 0; i < values.Length; i++)
        {
            values[i] = accessor.ComponentType switch
            {
                Accessor.ComponentTypeEnum.UnsignedShort => BitConverter.ToUInt16(span.Slice(i * 2, 2)),
                Accessor.ComponentTypeEnum.UnsignedInt => BitConverter.ToUInt32(span.Slice(i * 4, 4)),
                Accessor.ComponentTypeEnum.UnsignedByte => span[i],
                _ => throw new NotSupportedException(
                    $"Index accessor {accessorIndex} uses {accessor.ComponentType}, which is not supported"
                ),
            };
        }

        return values;
    }

    private static byte[] DecodeDataUri(string uri)
    {
        var comma = uri.IndexOf(',');
        if (comma < 0)
            throw new FormatException("Malformed data URI in glTF image");

        return Convert.FromBase64String(uri[(comma + 1)..]);
    }
}