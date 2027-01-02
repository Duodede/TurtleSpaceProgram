using Brutal.GltfApi;
using Brutal.Numerics;
using TSP.Render.Animation;
using GltfMaterial = Brutal.GltfApi.Material;
using GltfAnimation = Brutal.GltfApi.Animation;
using GltfAnimationChannel = Brutal.GltfApi.AnimationChannel;
using TrackChannel = TSP.Render.Animation.AnimationChannel;

namespace TSP.Render;

/// <summary>
///     Turns a glTF 2.0 file into renderer data. Supports indexed triangle meshes with
///     position/normal/uv/tangent/vertex colour, metallic-roughness materials, textures that are either embedded
///     in a buffer view, referenced by URI, or a data URI, plus glTF skins and node/skeletal animations (parsed
///     into <see cref="GltfContent.Rig" />). Morph targets and Draco/meshopt compression are still rejected
///     instead of silently skipped.
///     <para>
///         Accessors are read through their buffer view with both the view's byteStride and the accessor's
///         byteOffset honoured, so interleaved exporter layouts (Blender, glTF-Transform, ...) load correctly.
///         Missing normals or tangents are generated from positions/uvs so flat-shaded OBJ-like exports still
///         produce a complete PBR tangent frame.
///     </para>
///     <para>
///         Documents without skins/animations keep the old behaviour exactly: every mesh node becomes a baked
///         <see cref="SceneObject" /> and <see cref="GltfContent.Rig" /> is null. When a document has skins or
///         animations, <see cref="RiggedAsset" /> is populated: skinned primitives are removed from
///         <see cref="GltfContent.Objects" /> and non-skinned mesh nodes move into
///         <see cref="RiggedAsset.StaticPrimitives" /> so they can follow their animated node transforms.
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
        (MeshData[] meshes, SceneObject[] objects, RiggedAsset? rig) = LoadGeometry(loader, document, materials, path);

        return new GltfContent(meshes, objects, textures, rig);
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
        (MeshData[] meshes, SceneObject[] objects, RiggedAsset? rig) = LoadGeometry(loader, document, materials, path);

        return new GltfContent(meshes, objects, added, rig);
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

    private static (MeshData[] Meshes, SceneObject[] Objects, RiggedAsset? Rig) LoadGeometry(
        GltfLoader loader,
        Gltf document,
        Material[] materials,
        string path
    )
    {
        // One MeshData per glTF primitive: a primitive is the unit that carries a single material.
        var meshes = new List<MeshData>();
        var primitiveMaterial = new List<int>();
        var primitiveWeights = new List<SkinnedWeights?>();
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
                        path,
                        out SkinnedWeights? weights
                    );

                    if (meshData is null)
                        continue;

                    primitiveMeshOf[(meshIndex, primitiveIndex)] = meshes.Count;
                    primitiveMaterial.Add(primitive.Material ?? 0);
                    primitiveWeights.Add(weights);
                    meshes.Add(meshData);
                }
            }
        }

        // Documents with skins or animations need the full node hierarchy: skins store joint node indices, the
        // animation channels target node indices, and Blender exports the nodes array in arbitrary order.
        bool hasRigData = (document.Skins is { Length: > 0 }) || (document.Animations is { Length: > 0 });
        NodeHierarchy? hierarchy = hasRigData && document.Nodes is { Length: > 0 }
            ? BuildHierarchy(document, path)
            : null;
        SkinData[] skins = hierarchy is not null ? LoadSkins(document, hierarchy, loader, path) : [];

        var skinned = new List<SkinnedPrimitive>();
        var statics = new List<StaticPrimitiveBinding>();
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

                        if (node.Skin is { } skinIndex)
                        {
                            // glTF spec: a skinned primitive ignores the global transform of the mesh node; its
                            // vertices are posed by joints only (palette = jointGlobal * inverseBind).
                            if (skins.Length == 0 || skinIndex < 0 || skinIndex >= skins.Length)
                                throw new InvalidOperationException(
                                    $"'{path}' node {nodeIndex} references skin {skinIndex}, file has {skins.Length}"
                                );

                            SkinnedWeights? weights = primitiveWeights[resolved];
                            if (weights is null)
                                throw new InvalidOperationException(
                                    $"'{path}' skinned primitive {resolved} is missing JOINTS_0/WEIGHTS_0"
                                );

                            if (weights.MaxJointIndex() >= skins[skinIndex].JointCount)
                                throw new InvalidOperationException(
                                    $"'{path}' primitive {resolved} references joint {weights.MaxJointIndex()}, skin has {skins[skinIndex].JointCount} joints"
                                );

                            skinned.Add(
                                new SkinnedPrimitive
                                {
                                    Name = $"{mesh.Name ?? $"mesh{meshIndex}"}#{primitiveIndex}",
                                    MeshIndex = resolved,
                                    SkinIndex = skinIndex,
                                    Material = materials[materialIndex],
                                    Weights = weights,
                                }
                            );
                        }
                        else if (hierarchy is not null)
                        {
                            statics.Add(new StaticPrimitiveBinding(resolved, nodeIndex, materials[materialIndex]));
                        }
                        else
                        {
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
                }

                if (node.Children is null)
                    return;

                foreach (int child in node.Children)
                    Walk(child, world);
            }
        }

        RiggedAsset? rig = null;
        if (hierarchy is not null)
        {
            AnimationClip[] clips = LoadAnimations(document, hierarchy, loader, path);
            rig = new RiggedAsset(hierarchy, clips, skins, skinned.ToArray(), statics.ToArray());
        }

        return (meshes.ToArray(), objects.ToArray(), rig);
    }

    /// <summary>
    ///     Builds the document node hierarchy: names (missing names get "node{i}"), parent indices from the
    ///     children lists, rest TRS and a parent-before-child topological order.
    /// </summary>
    private static NodeHierarchy BuildHierarchy(Gltf document, string path)
    {
        int count = document.Nodes!.Length;
        var names = new string[count];
        var parents = new int[count];
        Array.Fill(parents, -1);

        for (int i = 0; i < count; i++)
        {
            Node node = document.Nodes[i];
            names[i] = string.IsNullOrEmpty(node.Name) ? $"node{i}" : node.Name!;
            if (node.Children is null)
                continue;

            foreach (int child in node.Children)
            {
                if (child < 0 || child >= count)
                    throw new InvalidOperationException($"'{path}' node {i} references missing child {child}");
                parents[child] = i;
            }
        }

        var rest = new NodePose[count];
        for (int i = 0; i < count; i++)
            rest[i] = ExtractRestPose(document.Nodes[i]);

        return new NodeHierarchy(names, parents, rest);
    }

    private static NodePose ExtractRestPose(Node node)
    {
        if (!IsIdentity(node.Matrix) && !IsZero(node.Matrix))
        {
            if (float4x4.Decompose(node.Matrix, out float3 matrixScale, out floatQuat matrixRotation, out float3 matrixTranslation))
            {
                return new NodePose
                {
                    Translation = matrixTranslation,
                    Rotation = NormalizeQuaternion(matrixRotation),
                    Scale = matrixScale,
                };
            }

            return new NodePose
            {
                Translation = new float3(node.Matrix.W.X, node.Matrix.W.Y, node.Matrix.W.Z),
                Rotation = IdentityRotation,
                Scale = new float3(1f, 1f, 1f),
            };
        }

        floatQuat rotation = node.Rotation;
        if (rotation.X == 0f && rotation.Y == 0f && rotation.Z == 0f && rotation.W == 0f)
            rotation = IdentityRotation;
        else
            rotation = NormalizeQuaternion(rotation);

        float3 scale = node.Scale;
        if (scale.X == 0f && scale.Y == 0f && scale.Z == 0f)
            scale = new float3(1f, 1f, 1f);

        return new NodePose
        {
            Translation = node.Translation,
            Rotation = rotation,
            Scale = scale,
        };
    }

    private static floatQuat IdentityRotation => new(0f, 0f, 0f, 1f);

    private static floatQuat NormalizeQuaternion(floatQuat value)
    {
        float lengthSquared = (value.X * value.X) + (value.Y * value.Y) + (value.Z * value.Z) + (value.W * value.W);
        if (lengthSquared < 1e-12f)
            return IdentityRotation;
        float inv = 1f / MathF.Sqrt(lengthSquared);
        return new floatQuat(value.X * inv, value.Y * inv, value.Z * inv, value.W * inv);
    }

    private static SkinData[] LoadSkins(Gltf document, NodeHierarchy hierarchy, GltfLoader loader, string path)
    {
        if (document.Skins is null || document.Skins.Length == 0)
            return [];

        var result = new SkinData[document.Skins.Length];
        for (int s = 0; s < document.Skins.Length; s++)
        {
            Skin skin = document.Skins[s];
            int[] joints = skin.Joints ?? throw new InvalidOperationException($"Skin {s} in '{path}' has no joints");

            var names = new string[joints.Length];
            for (int j = 0; j < joints.Length; j++)
            {
                if (joints[j] < 0 || joints[j] >= hierarchy.Count)
                    throw new InvalidOperationException(
                        $"Skin {s} in '{path}' references joint node {joints[j]}, document has {hierarchy.Count} nodes"
                    );
                names[j] = hierarchy.Names[joints[j]];
            }

            var inverseBind = new float4x4[joints.Length];
            if (skin.InverseBindMatrices is { } accessor)
            {
                float[] values = ReadFloats(loader, document, accessor, 16, "inverseBindMatrices", path);
                if (values.Length / 16 < joints.Length)
                    throw new InvalidOperationException(
                        $"Skin {s} in '{path}' has {joints.Length} joints but {values.Length / 16} inverse bind matrices"
                    );

                for (int j = 0; j < joints.Length; j++)
                {
                    // glTF stores matrices column-major; float4x4's span constructor fills rows, which is exactly
                    // the transpose needed for the project's row-vector convention. Never transpose again.
                    inverseBind[j] = new float4x4(values.AsSpan(j * 16, 16));
                }
            }
            else
            {
                Array.Fill(inverseBind, float4x4.Identity);
            }

            result[s] = new SkinData(string.IsNullOrEmpty(skin.Name) ? $"skin{s}" : skin.Name!, joints, names, inverseBind);
        }

        return result;
    }

    private static AnimationClip[] LoadAnimations(Gltf document, NodeHierarchy hierarchy, GltfLoader loader, string path)
    {
        if (document.Animations is null || document.Animations.Length == 0)
            return [];

        var clips = new AnimationClip[document.Animations.Length];
        for (int a = 0; a < document.Animations.Length; a++)
        {
            GltfAnimation animation = document.Animations[a];
            string animationName = string.IsNullOrEmpty(animation.Name) ? $"animation{a}" : animation.Name!;
            var channels = new List<TrackChannel>();

            foreach (GltfAnimationChannel channel in animation.Channels ?? [])
            {
                if (channel.Target is null || channel.Target.Node is not int nodeIndex)
                    continue;

                if (nodeIndex < 0 || nodeIndex >= hierarchy.Count)
                    throw new InvalidOperationException(
                        $"Animation '{animationName}' in '{path}' targets node {nodeIndex}, document has {hierarchy.Count} nodes"
                    );

                AnimationTargetPath targetPath = channel.Target.Path switch
                {
                    AnimationChannelTarget.PathEnum.Translation => AnimationTargetPath.Translation,
                    AnimationChannelTarget.PathEnum.Rotation => AnimationTargetPath.Rotation,
                    AnimationChannelTarget.PathEnum.Scale => AnimationTargetPath.Scale,
                    var other => throw new NotSupportedException(
                        $"Animation '{animationName}' in '{path}' targets unsupported path '{other}' (morph weights are not supported)"
                    ),
                };

                if (channel.Sampler < 0 || channel.Sampler >= animation.Samplers.Length)
                    throw new InvalidOperationException(
                        $"Animation '{animationName}' in '{path}' references missing sampler {channel.Sampler}"
                    );

                AnimationSampler sampler = animation.Samplers[channel.Sampler];
                if (sampler.Interpolation == AnimationSampler.InterpolationEnum.Cubicspline)
                    throw new NotSupportedException(
                        $"Animation '{animationName}' in '{path}' uses CUBICSPLINE interpolation; export it as LINEAR/STEP (Blender default)"
                    );

                int components = targetPath == AnimationTargetPath.Rotation ? 4 : 3;
                float[] times = ReadFloats(loader, document, sampler.Input, 1, $"animation '{animationName}' input", path);
                float[] values = ReadFloats(loader, document, sampler.Output, components, $"animation '{animationName}' output", path);
                if (times.Length == 0)
                    continue;

                if (values.Length != times.Length * components)
                    throw new InvalidOperationException(
                        $"Animation '{animationName}' in '{path}' has {values.Length} output values for {times.Length} keys, expected {times.Length * components}"
                    );

                for (int i = 1; i < times.Length; i++)
                {
                    if (times[i] <= times[i - 1])
                        throw new InvalidOperationException(
                            $"Animation '{animationName}' in '{path}' has non-increasing key times ({times[i - 1]} then {times[i]})"
                        );
                }

                if (targetPath == AnimationTargetPath.Rotation)
                {
                    // Normalize and keep neighboring quaternions in the same hemisphere so linear blending and
                    // spline-free interpolation never take the long way around.
                    floatQuat previous = IdentityRotation;
                    for (int i = 0; i < times.Length; i++)
                    {
                        int offset = i * 4;
                        floatQuat q = NormalizeQuaternion(new floatQuat(values[offset], values[offset + 1], values[offset + 2], values[offset + 3]));
                        if (i > 0 && ((q.X * previous.X) + (q.Y * previous.Y) + (q.Z * previous.Z) + (q.W * previous.W)) < 0f)
                            q = new floatQuat(-q.X, -q.Y, -q.Z, -q.W);
                        values[offset] = q.X;
                        values[offset + 1] = q.Y;
                        values[offset + 2] = q.Z;
                        values[offset + 3] = q.W;
                        previous = q;
                    }
                }

                channels.Add(
                    new TrackChannel(
                        nodeIndex,
                        targetPath,
                        sampler.Interpolation == AnimationSampler.InterpolationEnum.Step
                            ? AnimationInterpolation.Step
                            : AnimationInterpolation.Linear,
                        times,
                        values
                    )
                );
            }

            clips[a] = new AnimationClip(animationName, channels.ToArray());
        }

        return clips;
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
        string path,
        out SkinnedWeights? weights
    )
    {
        weights = null;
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

        bool hasJoints = primitive.Attributes.TryGetValue("JOINTS_0", out int jointsAccessor);
        bool hasWeights = primitive.Attributes.TryGetValue("WEIGHTS_0", out int weightsAccessor);
        if (hasJoints != hasWeights)
            throw new InvalidOperationException(
                $"Primitive '{name}' in '{path}' must carry both JOINTS_0 and WEIGHTS_0"
            );

        if (hasJoints)
        {
            ushort[] joints = ReadJointIndices(loader, document, jointsAccessor, vertexCount, name, path);
            float[] rawWeights = ReadFloats(loader, document, weightsAccessor, 4, "WEIGHTS_0", path);
            if (rawWeights.Length != vertexCount * 4)
                throw new InvalidOperationException(
                    $"Primitive '{name}' in '{path}' has {rawWeights.Length / 4} weight entries for {vertexCount} vertices"
                );

            for (int i = 0; i < vertexCount; i++)
            {
                int b = i * 4;
                float sum = rawWeights[b] + rawWeights[b + 1] + rawWeights[b + 2] + rawWeights[b + 3];
                if (sum < 1e-6f)
                    throw new InvalidOperationException(
                        $"Primitive '{name}' in '{path}' vertex {i} has zero skin weight sum"
                    );
                float inv = 1f / sum;
                rawWeights[b] *= inv;
                rawWeights[b + 1] *= inv;
                rawWeights[b + 2] *= inv;
                rawWeights[b + 3] *= inv;
            }

            weights = new SkinnedWeights(vertexCount, joints, rawWeights);
        }

        return new MeshData(name, vertices, indices);
    }

    /// <summary>
    ///     Reads JOINTS_0: VEC4 of unsigned byte or unsigned short joint slots (no normalization flag). Kept
    ///     separate from <see cref="ReadIndices" /> because joint slots index the skin's joints array, not the
    ///     primitive's vertex array.
    /// </summary>
    private static ushort[] ReadJointIndices(
        GltfLoader loader,
        Gltf document,
        int accessorIndex,
        int vertexCount,
        string name,
        string path
    )
    {
        if (document.Accessors is null || accessorIndex < 0 || accessorIndex >= document.Accessors.Length)
            throw new InvalidOperationException($"'{path}' references missing accessor {accessorIndex}");

        Accessor accessor = document.Accessors[accessorIndex];
        if (accessor.Type != Accessor.TypeEnum.Vec4)
            throw new InvalidOperationException(
                $"Primitive '{name}' in '{path}' JOINTS_0 has {accessor.Type}, expected VEC4"
            );

        if (accessor.Count != vertexCount)
            throw new InvalidOperationException(
                $"Primitive '{name}' in '{path}' JOINTS_0 has {accessor.Count} entries for {vertexCount} vertices"
            );

        int componentBytes = accessor.ComponentType switch
        {
            Accessor.ComponentTypeEnum.UnsignedByte => 1,
            Accessor.ComponentTypeEnum.UnsignedShort => 2,
            var type => throw new NotSupportedException(
                $"Primitive '{name}' in '{path}' JOINTS_0 uses unsupported component type {type}"
            ),
        };

        var values = new ushort[vertexCount * 4];
        if (accessor.BufferView is not { } viewIndex)
            return values;

        if (document.BufferViews is null || viewIndex < 0 || viewIndex >= document.BufferViews.Length)
            throw new InvalidOperationException($"'{path}' references missing buffer view {viewIndex}");

        BufferView view = document.BufferViews[viewIndex];
        ReadOnlySpan<byte> data = loader.GetBufferView(viewIndex);
        int elementSize = 4 * componentBytes;
        int stride = view.ByteStride ?? elementSize;
        int start = accessor.ByteOffset;
        if (stride < elementSize)
            throw new InvalidOperationException(
                $"Buffer view {viewIndex} in '{path}' has stride {stride} smaller than JOINTS_0 element size {elementSize}"
            );

        ulong required = (ulong)start + ((ulong)Math.Max(0, vertexCount - 1) * (ulong)stride) + (ulong)elementSize;
        if (vertexCount > 0 && required > (ulong)data.Length)
            throw new InvalidOperationException(
                $"Accessor {accessorIndex} (JOINTS_0) in '{path}' overruns buffer view {viewIndex} ({required} bytes needed, {data.Length} available)"
            );

        for (int i = 0; i < vertexCount; i++)
        {
            int elementStart = start + (i * stride);
            for (int c = 0; c < 4; c++)
            {
                int offset = elementStart + (c * componentBytes);
                values[(i * 4) + c] = accessor.ComponentType == Accessor.ComponentTypeEnum.UnsignedByte
                    ? data[offset]
                    : BitConverter.ToUInt16(data.Slice(offset, 2));
            }
        }

        return values;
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
            Accessor.TypeEnum.Mat4 => 16,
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
