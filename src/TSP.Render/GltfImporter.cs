using Brutal.GltfApi;
using Brutal.Numerics;
using GltfMaterial = Brutal.GltfApi.Material;

namespace TSP.Render;

/// <summary>
///     Turns a glTF 2.0 file into renderer data. Supports the static subset the project needs: indexed triangle
///     meshes with position/normal/uv/tangent/vertex colour, metallic-roughness materials, and textures that are
///     either embedded in a buffer view, referenced by URI, or a data URI. Skins, animations, morph targets and
///     Draco/meshopt compression are not supported and rejected instead of silently skipped.
///     <para>
///         Accessors are read through their buffer view with both the view's byteStride and the accessor's
///         byteOffset honoured, so interleaved exporter layouts (Blender, glTF-Transform, ...) load correctly.
///         Missing normals or tangents are generated from positions/uvs so flat-shaded OBJ-like exports still
///         produce a complete PBR tangent frame.
///     </para>
/// </summary>
public static class GltfImporter
{
    private static readonly string[] UnsupportedExtensions =
    [
        "KHR_draco_mesh_compression",
        "EXT_meshopt_compression",
        "KHR_mesh_quantization",
        "KHR_texture_basisu",
    ];

    public static GltfContent Load(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("glTF path is empty.", nameof(path));

        if (!File.Exists(path))
            throw new FileNotFoundException($"glTF file not found: '{path}'", path);

        using var loader = new GltfLoader(path);
        Gltf document = loader.GltfJson;
        ValidateDocument(document, path);

        (bool[] colorUse, bool[] dataUse) = ClassifyTextureUse(document);
        TextureSource[] textures = LoadTextures(loader, document, colorUse, dataUse, path);
        int[] slots = new int[textures.Length];
        for (int i = 0; i < slots.Length; i++)
            slots[i] = i;

        Material[] materials = LoadMaterials(document, slots, path);
        (MeshData[] meshes, SceneObject[] objects) = LoadGeometry(loader, document, materials, path);

        return new GltfContent(meshes, objects, textures);
    }

    /// <summary>
    ///     Loads a glTF whose textures may already be in a shared renderer texture table — the LOD1/LOD2 files
    ///     of a part reference the same PNGs as LOD0, and uploading them again would exhaust the fixed texture
    ///     slots. Images are matched by resolved file path and sRGB role through <paramref name="slotsByImageKey" />.
    ///     Material texture indices in the returned content are already global slots into
    ///     <paramref name="textureTable" />; <see cref="GltfContent.Textures" /> holds only the sources this call
    ///     appended (none when every map was reused).
    /// </summary>
    public static GltfContent LoadShared(
        string path,
        List<TextureSource> textureTable,
        Dictionary<string, int> slotsByImageKey
    )
    {
        ArgumentNullException.ThrowIfNull(textureTable);
        ArgumentNullException.ThrowIfNull(slotsByImageKey);

        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("glTF path is empty.", nameof(path));

        if (!File.Exists(path))
            throw new FileNotFoundException($"glTF file not found: '{path}'", path);

        using var loader = new GltfLoader(path);
        Gltf document = loader.GltfJson;
        ValidateDocument(document, path);

        (bool[] colorUse, bool[] dataUse) = ClassifyTextureUse(document);
        (TextureSource[] added, int[] slots) = LoadTexturesShared(
            loader,
            document,
            colorUse,
            dataUse,
            path,
            textureTable,
            slotsByImageKey
        );
        Material[] materials = LoadMaterials(document, slots, path);
        (MeshData[] meshes, SceneObject[] objects) = LoadGeometry(loader, document, materials, path);

        return new GltfContent(meshes, objects, added);
    }

    private static void ValidateDocument(Gltf document, string path)
    {
        if (document.ExtensionsRequired is { Length: > 0 })
        {
            foreach (string required in document.ExtensionsRequired)
                if (Array.IndexOf(UnsupportedExtensions, required) >= 0)
                    throw new NotSupportedException(
                        $"'{path}' requires {required}, which this importer does not support"
                    );
        }
    }

    /// <summary>
    ///     Marks which glTF texture slots are sampled as colour (sRGB) and which as data (linear). A texture used
    ///     in both roles is uploaded with sRGB decode (the colour role wins; none of our assets share images).
    /// </summary>
    private static (bool[] Color, bool[] Data) ClassifyTextureUse(Gltf document)
    {
        int count = document.Textures?.Length ?? 0;
        var color = new bool[count];
        var data = new bool[count];

        if (document.Materials is not null)
        {
            foreach (GltfMaterial source in document.Materials)
            {
                var pbr = source.PbrMetallicRoughness;
                Mark(color, pbr?.BaseColorTexture?.Index);
                Mark(color, source.EmissiveTexture?.Index);
                Mark(data, pbr?.MetallicRoughnessTexture?.Index);
                Mark(data, source.NormalTexture?.Index);
                Mark(data, source.OcclusionTexture?.Index);
            }
        }

        return (color, data);

        static void Mark(bool[] usage, int? index)
        {
            if (index is { } value && value >= 0 && value < usage.Length)
                usage[value] = true;
        }
    }

    private static TextureSource[] LoadTextures(
        GltfLoader loader,
        Gltf document,
        bool[] colorUse,
        bool[] dataUse,
        string path
    )
    {
        if (document.Textures is null || document.Textures.Length == 0)
            return [];

        string baseDirectory = Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".";
        var textures = new TextureSource[document.Textures.Length];

        for (int i = 0; i < document.Textures.Length; i++)
        {
            int? sourceIndex = document.Textures[i].Source;
            if (sourceIndex is null)
                throw new InvalidOperationException($"Texture {i} in '{path}' has no image source");

            if (document.Images is null || sourceIndex.Value < 0 || sourceIndex.Value >= document.Images.Length)
                throw new InvalidOperationException(
                    $"Texture {i} in '{path}' references missing image {sourceIndex.Value}"
                );

            Image image = document.Images[sourceIndex.Value];
            string name = string.IsNullOrEmpty(image.Name) ? $"texture{i}" : image.Name;
            TextureSampler sampler = MapSampler(document, document.Textures[i].Sampler);
            bool srgb = colorUse[i] || !dataUse[i];

            if (image.BufferView is { } viewIndex)
            {
                textures[i] = TextureSource.FromEncoded(name, loader.GetBufferView(viewIndex), sampler, srgb);
                continue;
            }

            if (string.IsNullOrEmpty(image.Uri))
                throw new InvalidOperationException(
                    $"Image {sourceIndex.Value} in '{path}' has neither bufferView nor uri"
                );

            textures[i] = image.Uri.StartsWith("data:", StringComparison.Ordinal)
                ? TextureSource.FromEncoded(name, DecodeDataUri(image.Uri), sampler, srgb)
                : TextureSource.FromFile(
                    Path.GetFullPath(Path.Combine(baseDirectory, Uri.UnescapeDataString(image.Uri))),
                    sampler,
                    srgb
                );
        }

        return textures;
    }

    /// <summary>
    ///     Like <see cref="LoadTextures" />, but every external image is looked up in the shared table by its
    ///     resolved full path (plus sRGB role) before decoding, so sibling LOD files reuse the LOD0 uploads.
    /// </summary>
    private static (TextureSource[] Added, int[] Slots) LoadTexturesShared(
        GltfLoader loader,
        Gltf document,
        bool[] colorUse,
        bool[] dataUse,
        string path,
        List<TextureSource> textureTable,
        Dictionary<string, int> slotsByImageKey
    )
    {
        if (document.Textures is null || document.Textures.Length == 0)
            return ([], []);

        int count = document.Textures.Length;
        var slots = new int[count];

        string baseDirectory = Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".";
        string fullDocumentPath = Path.GetFullPath(path);
        var added = new List<TextureSource>();

        for (int i = 0; i < count; i++)
        {
            int? sourceIndex = document.Textures[i].Source;
            if (sourceIndex is null)
                throw new InvalidOperationException($"Texture {i} in '{path}' has no image source");

            if (document.Images is null || sourceIndex.Value < 0 || sourceIndex.Value >= document.Images.Length)
                throw new InvalidOperationException(
                    $"Texture {i} in '{path}' references missing image {sourceIndex.Value}"
                );

            Image image = document.Images[sourceIndex.Value];
            string name = string.IsNullOrEmpty(image.Name) ? $"texture{i}" : image.Name;
            TextureSampler sampler = MapSampler(document, document.Textures[i].Sampler);
            bool srgb = colorUse[i] || !dataUse[i];
            string suffix = $"{(srgb ? "srgb" : "linear")}:{(int)sampler.WrapU},{(int)sampler.WrapV}," +
                            $"{(int)sampler.MinFilter},{(int)sampler.MagFilter},{(int)sampler.MipFilter}";

            string key;
            Func<TextureSource> decode;

            if (image.BufferView is { } viewIndex)
            {
                // Embedded images have no file identity shared across documents; key them per document.
                key = $"embedded:{fullDocumentPath}#{name}|{suffix}";
                decode = () => TextureSource.FromEncoded(name, loader.GetBufferView(viewIndex), sampler, srgb);
            }
            else if (string.IsNullOrEmpty(image.Uri))
            {
                throw new InvalidOperationException(
                    $"Image {sourceIndex.Value} in '{path}' has neither bufferView nor uri"
                );
            }
            else if (image.Uri.StartsWith("data:", StringComparison.Ordinal))
            {
                key = $"data:{fullDocumentPath}#{name}|{suffix}";
                decode = () => TextureSource.FromEncoded(name, DecodeDataUri(image.Uri), sampler, srgb);
            }
            else
            {
                string fullImagePath = Path.GetFullPath(
                    Path.Combine(baseDirectory, Uri.UnescapeDataString(image.Uri))
                );
                key = $"file:{fullImagePath}|{suffix}";
                decode = () => TextureSource.FromFile(fullImagePath, sampler, srgb);
            }

            if (!slotsByImageKey.TryGetValue(key, out int slot))
            {
                slot = textureTable.Count;
                TextureSource source = decode();
                textureTable.Add(source);
                slotsByImageKey[key] = slot;
                added.Add(source);
            }

            slots[i] = slot;
        }

        return (added.ToArray(), slots);
    }

    /// <summary>Maps glTF's numeric sampler constants onto our sampler state; defaults match the spec.</summary>
    private static TextureSampler MapSampler(Gltf document, int? samplerIndex)
    {
        if (samplerIndex is null || document.Samplers is null || samplerIndex.Value >= document.Samplers.Length)
            return TextureSampler.Default;

        Sampler sampler = document.Samplers[samplerIndex.Value];

        return new TextureSampler(
            sampler.WrapS switch
            {
                Sampler.WrapSEnum.ClampToEdge => TextureWrap.ClampToEdge,
                Sampler.WrapSEnum.MirroredRepeat => TextureWrap.MirroredRepeat,
                _ => TextureWrap.Repeat,
            },
            sampler.WrapT switch
            {
                Sampler.WrapTEnum.ClampToEdge => TextureWrap.ClampToEdge,
                Sampler.WrapTEnum.MirroredRepeat => TextureWrap.MirroredRepeat,
                _ => TextureWrap.Repeat,
            },
            sampler.MinFilter is Sampler.MinFilterEnum.Nearest or Sampler.MinFilterEnum.NearestMipmapNearest
                or Sampler.MinFilterEnum.NearestMipmapLinear
                ? TextureFilter.Nearest
                : TextureFilter.Linear,
            sampler.MagFilter == Sampler.MagFilterEnum.Nearest ? TextureFilter.Nearest : TextureFilter.Linear,
            sampler.MinFilter is Sampler.MinFilterEnum.NearestMipmapNearest or Sampler.MinFilterEnum.NearestMipmapLinear
                ? TextureFilter.Nearest
                : TextureFilter.Linear
        );
    }

    private static Material[] LoadMaterials(Gltf document, int[] textureSlots, string path)
    {
        if (document.Materials is null || document.Materials.Length == 0)
            return [Material.Dielectric(new float3(0.8f, 0.8f, 0.8f), 0.8f)];

        var materials = new Material[document.Materials.Length];
        for (int i = 0; i < document.Materials.Length; i++)
        {
            GltfMaterial source = document.Materials[i];
            var pbr = source.PbrMetallicRoughness;

            materials[i] = new Material
            {
                BaseColor = pbr?.BaseColorFactor ?? new float4(1, 1, 1, 1),
                Emissive = source.EmissiveFactor,
                Metallic = pbr?.MetallicFactor ?? 1.0f,
                Roughness = pbr?.RoughnessFactor ?? 1.0f,
                BaseColorTexture = TextureSlot(pbr?.BaseColorTexture?.Index, textureSlots, i, "baseColor", path),
                MetallicRoughnessTexture = TextureSlot(
                    pbr?.MetallicRoughnessTexture?.Index,
                    textureSlots,
                    i,
                    "metallicRoughness",
                    path
                ),
                NormalTexture = TextureSlot(source.NormalTexture?.Index, textureSlots, i, "normal", path),
                NormalScale = source.NormalTexture?.Scale ?? 1.0f,
                DetailTexture = -1,
                DetailNormalTexture = -1,
                DetailTextureLevel1 = -1,
                DetailNormalTextureLevel1 = -1,
                DetailTextureLevel2 = -1,
                DetailNormalTextureLevel2 = -1,
                AlphaMode = source.AlphaMode switch
                {
                    GltfMaterial.AlphaModeEnum.Blend => TSP.Render.AlphaMode.Blend,
                    GltfMaterial.AlphaModeEnum.Mask => TSP.Render.AlphaMode.Mask,
                    _ => TSP.Render.AlphaMode.Opaque,
                },
                AlphaCutoff = source.AlphaCutoff,
                DoubleSided = source.DoubleSided,
            };
        }

        return materials;
    }

    private static int TextureSlot(int? index, int[] textureSlots, int materialIndex, string slot, string path)
    {
        if (index is null)
            return -1;

        if (index.Value < 0 || index.Value >= textureSlots.Length)
            throw new InvalidOperationException(
                $"Material {materialIndex} ({slot}) in '{path}' references texture {index.Value}, table has {textureSlots.Length}"
            );

        return textureSlots[index.Value];
    }

    private static (MeshData[] Meshes, SceneObject[] Objects) LoadGeometry(
        GltfLoader loader,
        Gltf document,
        Material[] materials,
        string path
    )
    {
        // One MeshData per glTF primitive: a primitive is the unit that carries a single material.
        var meshes = new List<MeshData>();
        var primitiveMaterial = new List<int>();
        var primitiveMeshOf = new Dictionary<(int Mesh, int Primitive), int>();

        if (document.Meshes is not null)
        {
            for (int meshIndex = 0; meshIndex < document.Meshes.Length; meshIndex++)
            {
                Mesh mesh = document.Meshes[meshIndex];
                if (mesh.Primitives is null)
                    continue;

                for (int primitiveIndex = 0; primitiveIndex < mesh.Primitives.Length; primitiveIndex++)
                {
                    MeshPrimitive primitive = mesh.Primitives[primitiveIndex];
                    if (primitive.Mode != MeshPrimitive.ModeEnum.Triangles)
                        continue;

                    MeshData? meshData = ReadPrimitive(
                        loader,
                        document,
                        primitive,
                        $"{mesh.Name ?? $"mesh{meshIndex}"}#{primitiveIndex}",
                        path
                    );

                    if (meshData is null)
                        continue;

                    primitiveMeshOf[(meshIndex, primitiveIndex)] = meshes.Count;
                    primitiveMaterial.Add(primitive.Material ?? 0);
                    meshes.Add(meshData);
                }
            }
        }

        var objects = new List<SceneObject>();
        int sceneIndex = document.Scene ?? 0;
        if (document.Scenes is { Length: > 0 } && document.Nodes is not null)
        {
            if (sceneIndex < 0 || sceneIndex >= document.Scenes.Length)
                throw new InvalidOperationException($"'{path}' selects missing scene {sceneIndex}");

            foreach (int nodeIndex in document.Scenes[sceneIndex].Nodes ?? [])
                Walk(nodeIndex, float4x4.Identity);

            void Walk(int nodeIndex, float4x4 parent)
            {
                if (nodeIndex < 0 || nodeIndex >= document.Nodes!.Length)
                    throw new InvalidOperationException($"'{path}' references missing node {nodeIndex}");

                Node node = document.Nodes[nodeIndex];
                float4x4 world = NodeTransform(node) * parent;

                if (node.Mesh is { } meshIndex)
                {
                    if (document.Meshes is null || meshIndex < 0 || meshIndex >= document.Meshes.Length)
                        throw new InvalidOperationException(
                            $"'{path}' node {nodeIndex} references missing mesh {meshIndex}"
                        );

                    Mesh mesh = document.Meshes[meshIndex];
                    for (int primitiveIndex = 0; primitiveIndex < (mesh.Primitives?.Length ?? 0); primitiveIndex++)
                    {
                        if (!primitiveMeshOf.TryGetValue((meshIndex, primitiveIndex), out int resolved))
                            continue;

                        int materialIndex = primitiveMaterial[resolved];
                        if (materialIndex < 0 || materialIndex >= materials.Length)
                            throw new InvalidOperationException(
                                $"'{path}' primitive references material {materialIndex}, file has {materials.Length}"
                            );

                        objects.Add(
                            new SceneObject
                            {
                                MeshIndex = resolved,
                                Model = world,
                                Material = materials[materialIndex],
                            }
                        );
                    }
                }

                if (node.Children is null)
                    return;

                foreach (int child in node.Children)
                    Walk(child, world);
            }
        }

        return (meshes.ToArray(), objects.ToArray());
    }

    private static float4x4 NodeTransform(Node node)
    {
        // A node has either an explicit matrix or a translation/rotation/scale triple, never both.
        if (!IsIdentity(node.Matrix) && !IsZero(node.Matrix))
            return node.Matrix;

        // Defaults per glTF: identity rotation and unit scale. Some loaders leave missing TRS as zeros.
        floatQuat rotation = node.Rotation;
        if (rotation.X == 0f && rotation.Y == 0f && rotation.Z == 0f && rotation.W == 0f)
            rotation = new floatQuat(0f, 0f, 0f, 1f);

        float3 scale = node.Scale;
        if (scale.X == 0f && scale.Y == 0f && scale.Z == 0f)
            scale = new float3(1, 1, 1);

        // Row-vector convention: scale, then rotate, then translate.
        return float4x4.CreateScale(scale) * float4x4.CreateFromQuaternion(rotation) * float4x4.CreateTranslation(node.Translation);
    }

    private static bool IsZero(float4x4 matrix) =>
        IsZeroRow(matrix.X) && IsZeroRow(matrix.Y) && IsZeroRow(matrix.Z) && IsZeroRow(matrix.W);

    private static bool IsZeroRow(float4 row) => row.X == 0f && row.Y == 0f && row.Z == 0f && row.W == 0f;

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
        string name,
        string path
    )
    {
        if (primitive.Attributes is null || !primitive.Attributes.TryGetValue("POSITION", out int positionAccessor))
            return null;

        float[] positions = ReadFloats(loader, document, positionAccessor, 3, "POSITION", path);
        int vertexCount = positions.Length / 3;
        if (vertexCount == 0)
            return null;

        float[]? normals = primitive.Attributes.TryGetValue("NORMAL", out int normalAccessor)
            ? ReadFloats(loader, document, normalAccessor, 3, "NORMAL", path)
            : null;
        float[]? uvs = primitive.Attributes.TryGetValue("TEXCOORD_0", out int uvAccessor)
            ? ReadFloats(loader, document, uvAccessor, 2, "TEXCOORD_0", path)
            : null;
        float[]? tangents = primitive.Attributes.TryGetValue("TANGENT", out int tangentAccessor)
            ? ReadFloats(loader, document, tangentAccessor, 4, "TANGENT", path)
            : null;
        float[]? colors = primitive.Attributes.TryGetValue("COLOR_0", out int colorAccessor)
            ? ReadFloats(loader, document, colorAccessor, ColorComponents(document, colorAccessor, path), "COLOR_0", path)
            : null;

        uint[] indices = primitive.Indices is { } indexAccessor
            ? ReadIndices(loader, document, indexAccessor, vertexCount, path)
            : Enumerable.Range(0, vertexCount).Select(i => (uint)i).ToArray();

        if (indices.Length == 0 || indices.Length % 3 != 0)
            throw new InvalidOperationException(
                $"Primitive '{name}' in '{path}' has {indices.Length} indices, expected a non-zero multiple of 3"
            );

        var positionVectors = new float3[vertexCount];
        for (int i = 0; i < vertexCount; i++)
            positionVectors[i] = new float3(positions[i * 3], positions[(i * 3) + 1], positions[(i * 3) + 2]);

        float3[] normalVectors = normals is null
            ? ComputeNormals(positionVectors, indices)
            : ToVector3(normals, vertexCount, normalize: true);

        float4[]? tangentVectors = tangents is null
            ? uvs is null
                ? null
                : ComputeTangents(positionVectors, normalVectors, ToVector2(uvs, vertexCount), indices)
            : ToTangent(tangents, vertexCount);

        int colorStride = colors is null ? 0 : colors.Length / vertexCount;
        var vertices = new MeshVertex[vertexCount];
        for (int i = 0; i < vertexCount; i++)
        {
            vertices[i] = new MeshVertex(
                positionVectors[i],
                normalVectors[i],
                uvs is null ? default : new float2(uvs[i * 2], uvs[(i * 2) + 1]),
                tangentVectors is null ? MeshVertex.DefaultTangent : tangentVectors[i],
                colors is null
                    ? new float3(1, 1, 1)
                    : new float3(colors[i * colorStride], colors[(i * colorStride) + 1], colors[(i * colorStride) + 2])
            );
        }

        return new MeshData(name, vertices, indices);
    }

    private static int ColorComponents(Gltf document, int accessorIndex, string path)
    {
        if (document.Accessors is null || accessorIndex < 0 || accessorIndex >= document.Accessors.Length)
            throw new InvalidOperationException($"'{path}' references missing accessor {accessorIndex}");

        return document.Accessors[accessorIndex].Type switch
        {
            Accessor.TypeEnum.Vec3 => 3,
            Accessor.TypeEnum.Vec4 => 4,
            var type => throw new InvalidOperationException(
                $"COLOR_0 accessor {accessorIndex} in '{path}' has {type}, expected VEC3 or VEC4"
            ),
        };
    }

    private static float3[] ToVector3(float[] source, int count, bool normalize)
    {
        var values = new float3[count];
        for (int i = 0; i < count; i++)
        {
            var v = new float3(source[i * 3], source[(i * 3) + 1], source[(i * 3) + 2]);
            values[i] = normalize ? Normalize(v, new float3(0, 1, 0)) : v;
        }

        return values;
    }

    private static float2[] ToVector2(float[] source, int count)
    {
        var values = new float2[count];
        for (int i = 0; i < count; i++)
            values[i] = new float2(source[i * 2], source[(i * 2) + 1]);
        return values;
    }

    private static float4[] ToTangent(float[] source, int count)
    {
        var values = new float4[count];
        for (int i = 0; i < count; i++)
        {
            float3 t = Normalize(new float3(source[i * 4], source[(i * 4) + 1], source[(i * 4) + 2]), new float3(1, 0, 0));
            float w = source[(i * 4) + 3] < 0f ? -1f : 1f;
            values[i] = new float4(t.X, t.Y, t.Z, w);
        }

        return values;
    }

    // ── accessor readers ────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    ///     Reads an accessor as interleaved float components (normalized integer types are scaled to 0..1).
    ///     Honours both the buffer view's byteStride and the accessor's byteOffset, and validates bounds.
    /// </summary>
    private static float[] ReadFloats(
        GltfLoader loader,
        Gltf document,
        int accessorIndex,
        int expectedComponents,
        string label,
        string path
    )
    {
        if (document.Accessors is null || accessorIndex < 0 || accessorIndex >= document.Accessors.Length)
            throw new InvalidOperationException($"'{path}' references missing accessor {accessorIndex}");

        Accessor accessor = document.Accessors[accessorIndex];
        int components = accessor.Type switch
        {
            Accessor.TypeEnum.Scalar => 1,
            Accessor.TypeEnum.Vec2 => 2,
            Accessor.TypeEnum.Vec3 => 3,
            Accessor.TypeEnum.Vec4 => 4,
            var type => throw new NotSupportedException($"Accessor {accessorIndex} ({label}) in '{path}' has unsupported type {type}"),
        };

        if (components != expectedComponents)
            throw new InvalidOperationException(
                $"Accessor {accessorIndex} ({label}) in '{path}' has {accessor.Type}, expected {expectedComponents} components"
            );

        if (accessor.Sparse is not null)
            throw new NotSupportedException($"Accessor {accessorIndex} ({label}) in '{path}' is sparse; not supported");

        int componentBytes = accessor.ComponentType switch
        {
            Accessor.ComponentTypeEnum.Float => 4,
            Accessor.ComponentTypeEnum.UnsignedByte => 1,
            Accessor.ComponentTypeEnum.UnsignedShort => 2,
            var type => throw new NotSupportedException(
                $"Accessor {accessorIndex} ({label}) in '{path}' uses unsupported component type {type}"
            ),
        };

        var values = new float[accessor.Count * components];
        if (accessor.BufferView is not { } viewIndex)
            return values; // Spec: no buffer view means zero-filled data.

        if (document.BufferViews is null || viewIndex < 0 || viewIndex >= document.BufferViews.Length)
            throw new InvalidOperationException($"'{path}' references missing buffer view {viewIndex}");

        BufferView view = document.BufferViews[viewIndex];
        ReadOnlySpan<byte> data = loader.GetBufferView(viewIndex);
        int elementSize = components * componentBytes;
        int stride = view.ByteStride ?? elementSize;
        int start = accessor.ByteOffset;

        if (stride < elementSize)
            throw new InvalidOperationException(
                $"Buffer view {viewIndex} in '{path}' has stride {stride} smaller than element size {elementSize}"
            );

        ulong required = (ulong)start + ((ulong)Math.Max(0, accessor.Count - 1) * (ulong)stride) + (ulong)elementSize;
        if (accessor.Count > 0 && required > (ulong)data.Length)
            throw new InvalidOperationException(
                $"Accessor {accessorIndex} ({label}) in '{path}' overruns buffer view {viewIndex} " +
                $"({required} bytes needed, {data.Length} available)"
            );

        for (int i = 0; i < accessor.Count; i++)
        {
            int elementStart = start + (i * stride);
            for (int c = 0; c < components; c++)
            {
                int offset = elementStart + (c * componentBytes);
                values[(i * components) + c] = accessor.ComponentType switch
                {
                    Accessor.ComponentTypeEnum.Float => BitConverter.ToSingle(data.Slice(offset, 4)),
                    Accessor.ComponentTypeEnum.UnsignedByte => accessor.Normalized
                        ? data[offset] / 255f
                        : data[offset],
                    Accessor.ComponentTypeEnum.UnsignedShort => accessor.Normalized
                        ? BitConverter.ToUInt16(data.Slice(offset, 2)) / 65535f
                        : BitConverter.ToUInt16(data.Slice(offset, 2)),
                    _ => throw new NotSupportedException($"Unsupported component type {accessor.ComponentType}"),
                };
            }
        }

        return values;
    }

    private static uint[] ReadIndices(GltfLoader loader, Gltf document, int accessorIndex, int vertexCount, string path)
    {
        if (document.Accessors is null || accessorIndex < 0 || accessorIndex >= document.Accessors.Length)
            throw new InvalidOperationException($"'{path}' references missing index accessor {accessorIndex}");

        Accessor accessor = document.Accessors[accessorIndex];
        int componentBytes = accessor.ComponentType switch
        {
            Accessor.ComponentTypeEnum.UnsignedByte => 1,
            Accessor.ComponentTypeEnum.UnsignedShort => 2,
            Accessor.ComponentTypeEnum.UnsignedInt => 4,
            var type => throw new NotSupportedException(
                $"Index accessor {accessorIndex} in '{path}' uses unsupported component type {type}"
            ),
        };

        var values = new uint[accessor.Count];
        if (accessor.BufferView is not { } viewIndex)
            return values;

        BufferView view = document.BufferViews![viewIndex];
        ReadOnlySpan<byte> data = loader.GetBufferView(viewIndex);
        int stride = view.ByteStride ?? componentBytes;
        int start = accessor.ByteOffset;
        ulong required = (ulong)start + ((ulong)Math.Max(0, accessor.Count - 1) * (ulong)stride) + (ulong)componentBytes;
        if (accessor.Count > 0 && required > (ulong)data.Length)
            throw new InvalidOperationException($"Index accessor {accessorIndex} in '{path}' overruns its buffer view");

        for (int i = 0; i < values.Length; i++)
        {
            int offset = start + (i * stride);
            uint value = accessor.ComponentType switch
            {
                Accessor.ComponentTypeEnum.UnsignedByte => data[offset],
                Accessor.ComponentTypeEnum.UnsignedShort => BitConverter.ToUInt16(data.Slice(offset, 2)),
                _ => BitConverter.ToUInt32(data.Slice(offset, 4)),
            };

            if (value >= (uint)vertexCount)
                throw new InvalidOperationException(
                    $"Index {value} in '{path}' is out of range for {vertexCount} vertices"
                );

            values[i] = value;
        }

        return values;
    }

    // ── derived vertex attributes ───────────────────────────────────────────────────────────────────────

    private static float3[] ComputeNormals(float3[] positions, uint[] indices)
    {
        var normals = new float3[positions.Length];
        for (int i = 0; i < indices.Length; i += 3)
        {
            int a = (int)indices[i];
            int b = (int)indices[i + 1];
            int c = (int)indices[i + 2];
            float3 face = Cross(positions[b] - positions[a], positions[c] - positions[a]);
            normals[a] += face;
            normals[b] += face;
            normals[c] += face;
        }

        for (int i = 0; i < normals.Length; i++)
            normals[i] = Normalize(normals[i], new float3(0, 1, 0));

        return normals;
    }

    /// <summary>
    ///     Generates glTF-style tangents: xyz lies in the surface and points along increasing u (Gram-Schmidt
    ///     orthogonalised against the normal), w is the bitangent sign so that bitangent = cross(n, t) * w.
    /// </summary>
    private static float4[] ComputeTangents(float3[] positions, float3[] normals, float2[] uvs, uint[] indices)
    {
        var tangentSum = new float3[positions.Length];
        var bitangentSum = new float3[positions.Length];

        for (int i = 0; i < indices.Length; i += 3)
        {
            int a = (int)indices[i];
            int b = (int)indices[i + 1];
            int c = (int)indices[i + 2];

            float3 e1 = positions[b] - positions[a];
            float3 e2 = positions[c] - positions[a];
            float du1 = uvs[b].X - uvs[a].X;
            float dv1 = uvs[b].Y - uvs[a].Y;
            float du2 = uvs[c].X - uvs[a].X;
            float dv2 = uvs[c].Y - uvs[a].Y;
            float det = (du1 * dv2) - (du2 * dv1);
            if (MathF.Abs(det) < 1e-12f)
                continue;

            float r = 1f / det;
            float3 t = (e1 * dv2 - e2 * dv1) * r;
            float3 bitangent = (e2 * du1 - e1 * du2) * r;

            tangentSum[a] += t;
            tangentSum[b] += t;
            tangentSum[c] += t;
            bitangentSum[a] += bitangent;
            bitangentSum[b] += bitangent;
            bitangentSum[c] += bitangent;
        }

        var tangents = new float4[positions.Length];
        for (int i = 0; i < tangents.Length; i++)
        {
            float3 n = normals[i];
            float3 t = tangentSum[i] - (n * Dot(n, tangentSum[i]));
            if (LengthSquared(t) < 1e-12f)
            {
                // Degenerate UVs: pick any perpendicular so the tangent frame stays orthonormal.
                float3 axis = MathF.Abs(n.Y) < 0.9f ? new float3(0, 1, 0) : new float3(1, 0, 0);
                t = Cross(axis, n);
            }

            t = Normalize(t, new float3(1, 0, 0));
            float sign = Dot(Cross(n, t), bitangentSum[i]) < 0f ? -1f : 1f;
            tangents[i] = new float4(t.X, t.Y, t.Z, sign);
        }

        return tangents;
    }

    private static float3 Normalize(float3 value, float3 fallback)
    {
        float lengthSquared = LengthSquared(value);
        return lengthSquared > 1e-20f ? value / MathF.Sqrt(lengthSquared) : fallback;
    }

    private static float3 Cross(float3 a, float3 b) =>
        new((a.Y * b.Z) - (a.Z * b.Y), (a.Z * b.X) - (a.X * b.Z), (a.X * b.Y) - (a.Y * b.X));

    private static float Dot(float3 a, float3 b) => (a.X * b.X) + (a.Y * b.Y) + (a.Z * b.Z);

    private static float LengthSquared(float3 v) => Dot(v, v);

    private static byte[] DecodeDataUri(string uri)
    {
        int comma = uri.IndexOf(',');
        if (comma < 0)
            throw new FormatException("Malformed data URI in glTF image");

        return Convert.FromBase64String(uri[(comma + 1)..]);
    }
}
