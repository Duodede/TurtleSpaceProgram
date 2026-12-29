using System.Buffers.Binary;
using System.Text;
using Brutal.Numerics;
using TSP.Render;

/// <summary>
///     Headless checks for <see cref="GltfImporter" />. Writes a small glTF 2.0 file (separate .gltf / .bin / .png)
///     into a temp directory and inspects the imported meshes, materials, textures and transforms.
/// </summary>
internal static class GltfImporterChecks
{
    // 1×1 opaque PNG; enough for the STB decoder to produce a valid RGBA texel.
    private const string PngBase64 =
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==";

    public static void Run(Action<string, Func<string?>> check)
    {
        string directory = Path.Combine(Path.GetTempPath(), $"tsp-gltf-checks-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);

        try
        {
            string path = Path.Combine(directory, "triangle.gltf");
            File.WriteAllText(path, BuildFixtureJson(), Encoding.UTF8);
            File.WriteAllBytes(Path.Combine(directory, "tri.bin"), BuildFixtureBin());
            File.WriteAllBytes(Path.Combine(directory, "pixel.png"), Convert.FromBase64String(PngBase64));

            check("gltf importer reads geometry, material, textures and node transform", () => VerifyFixture(path));
            check("gltf shared loader reuses textures across sibling LOD files", () => VerifySharedTextureReuse(path));

            string badPath = Path.Combine(directory, "unsupported.gltf");
            File.WriteAllText(
                badPath,
                """{ "asset": { "version": "2.0" }, "extensionsRequired": [ "KHR_draco_mesh_compression" ] }""",
                Encoding.UTF8
            );

            check("gltf importer rejects unsupported required extensions", () =>
            {
                try
                {
                    GltfImporter.Load(badPath);
                    return "expected NotSupportedException for KHR_draco_mesh_compression";
                }
                catch (NotSupportedException)
                {
                    return null;
                }
            });

            check("gltf importer reports missing files", () =>
            {
                try
                {
                    GltfImporter.Load(Path.Combine(directory, "missing.gltf"));
                    return "expected FileNotFoundException";
                }
                catch (FileNotFoundException)
                {
                    return null;
                }
            });

            // Optional: when the Releases assets have been fetched locally (data/models), verify the real part
            // models load with the expected metre dimensions and PBR texture slots. Absent on fresh clones.
            check("gltf importer loads fetched part models (data/models)", () => VerifyLocalModels());
        }
        finally
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (IOException)
            {
                // Temp cleanup is best-effort; the checks already ran.
            }
        }
    }

    private static string? VerifyLocalModels()
    {
        string modelsDirectory = Path.GetFullPath("data/models");
        if (!Directory.Exists(modelsDirectory))
            return null; // assets not fetched on this machine; the fixture check above covers the importer

        // models-v7: every part except engine/side-separator carries dedicated radial cap textures; the battery
        // (tray deck) and the hot-stage separator (deflector floor / inner frame faces) additionally carry a
        // dedicated `inner` texture set (9 textures, 3 sRGB). Slot budget: 27 terrain + 3 engine + 5 parts × 6
        // + battery 9 + hot-separator 9 + side-separator 3 = 81/96.
        // The tank tolerance is wider because the external feed downcomer protrudes past the 1.5 m barrel.
        (string PartId, float Height, float Radius, int Textures, int ColorTextures, float RadialTolerance)[] expected =
        [
            ("tsp-engine-3m", 2.4f, 1.2f, 3, 1, 0.06f),
            ("tsp-tank-3m", 6.0f, 1.5f, 6, 2, 0.16f),
            ("tsp-control-3m", 1.2f, 1.5f, 6, 2, 0.06f),
            ("tsp-nose-3m", 3.6f, 1.5f, 6, 2, 0.06f),
            ("tsp-battery-3m", 1.2f, 1.5f, 9, 3, 0.06f),
            ("tsp-reactionwheel-3m", 1.2f, 1.5f, 6, 2, 0.06f),
            ("tsp-separator-3m", 0.5f, 1.5f, 6, 2, 0.06f),
            ("tsp-hot-separator-3m", 0.8f, 1.5f, 9, 3, 0.06f),
            ("tsp-side-separator-3m", 0.9f, 0.3f, 3, 1, 0.06f),
        ];

        foreach ((string partId, float height, float radius, int textureCount, int expectedColors, float radialTolerance) in expected)
        {
            string path = Path.Combine(modelsDirectory, partId, $"{partId}.gltf");
            if (!File.Exists(path))
                return $"missing fetched model {path}; run scripts\\fetch-models.cmd";

            GltfContent content = GltfImporter.Load(path);
            if (content.Meshes.Length < 2 || content.Objects.Length < 2)
                return $"{partId}: expected at least 2 sub-meshes/objects, got {content.Meshes.Length}/{content.Objects.Length}";

            if (content.Textures.Length != textureCount)
                return $"{partId}: expected {textureCount} textures, got {content.Textures.Length}";

            int colorCount = 0;
            foreach (TextureSource texture in content.Textures)
                if (texture.Srgb)
                    colorCount++;
            if (colorCount != expectedColors)
                return $"{partId}: expected {expectedColors} sRGB texture(s), got {colorCount}";

            float minY = float.MaxValue, maxY = float.MinValue, maxRadial = 0f;
            int textureBindings = 0;

            foreach (SceneObject item in content.Objects)
            {
                MeshData mesh = content.Meshes[item.MeshIndex];
                if (mesh.Vertices.Length == 0)
                    return $"{partId}: empty sub-mesh {mesh.Name}";

                foreach (MeshVertex v in mesh.Vertices)
                {
                    float3 p = TransformPosition(item.Model, v.Position);
                    minY = MathF.Min(minY, p.Y);
                    maxY = MathF.Max(maxY, p.Y);
                    maxRadial = MathF.Max(maxRadial, MathF.Sqrt((p.X * p.X) + (p.Z * p.Z)));
                }

                foreach (int slot in new[] { item.Material.BaseColorTexture, item.Material.MetallicRoughnessTexture, item.Material.NormalTexture })
                {
                    if (slot < 0)
                        continue;
                    if (slot >= content.Textures.Length)
                        return $"{partId}: material references texture slot {slot} beyond {content.Textures.Length}";
                    textureBindings++;
                }
            }

            if (textureBindings == 0)
                return $"{partId}: no material texture bindings were imported";

            if (MathF.Abs((maxY - minY) - height) > 0.08f)
                return $"{partId}: height {maxY - minY:F3} m, expected {height:F2} m";

            if (MathF.Abs(minY) > 0.05f)
                return $"{partId}: model starts at Y={minY:F3}, expected bottom at 0";

            // Keep the nominal envelope: no vertex beyond the part radius + its tolerance for protruded hardware.
            if (MathF.Abs(maxRadial - radius) > radialTolerance)
                return $"{partId}: max radial extent {maxRadial:F3} m, expected about {radius:F1} m (±{radialTolerance:F2})";

            string? lodProblem = VerifyLodChain(partId, path, content, height, radius, radialTolerance);
            if (lodProblem is not null)
                return lodProblem;
        }

        return null;
    }

    /// <summary>
    ///     Checks the sibling LOD files of one part (<c>&lt;stem&gt;_lod1.gltf</c> / <c>_lod2.gltf</c>) when they are
    ///     present: same draw objects, coarser triangle ratios and the same envelope. Missing files are tolerated so a
    ///     release predating LODs still passes; the runtime then keeps drawing the nearest available level.
    /// </summary>
    private static string? VerifyLodChain(
        string partId,
        string lod0Path,
        GltfContent lod0,
        float height,
        float radius,
        float radialTolerance)
    {
        string directory = Path.GetDirectoryName(lod0Path)!;
        string stem = Path.GetFileNameWithoutExtension(lod0Path);
        int lod0Triangles = CountTriangles(lod0);
        int previousTriangles = lod0Triangles;

        for (int level = 1; level <= 2; level++)
        {
            string lodPath = Path.Combine(directory, $"{stem}_lod{level}.gltf");
            if (!File.Exists(lodPath))
                continue;

            GltfContent content = GltfImporter.Load(lodPath);
            if (content.Objects.Length != lod0.Objects.Length)
                return $"{partId} LOD{level}: {content.Objects.Length} draw objects, expected {lod0.Objects.Length}";

            if (content.Textures.Length != lod0.Textures.Length)
                return $"{partId} LOD{level}: {content.Textures.Length} textures, expected {lod0.Textures.Length}";

            int triangles = CountTriangles(content);
            if (triangles >= previousTriangles)
                return $"{partId} LOD{level}: {triangles} triangles is not fewer than the previous level ({previousTriangles})";

            float ratio = triangles / (float)lod0Triangles;
            (float lo, float hi) = level == 1 ? (0.30f, 0.70f) : (0.10f, 0.32f);
            if (ratio < lo || ratio > hi)
                return $"{partId} LOD{level}: {ratio:P0} of LOD0 triangles, expected {lo:P0}..{hi:P0}";

            (float minY, float maxY, float maxRadial) = MeasureBounds(content);
            if (MathF.Abs((maxY - minY) - height) > 0.08f)
                return $"{partId} LOD{level}: height {maxY - minY:F3} m, expected {height:F2} m";
            if (MathF.Abs(minY) > 0.05f)
                return $"{partId} LOD{level}: model starts at Y={minY:F3}, expected bottom at 0";
            if (MathF.Abs(maxRadial - radius) > radialTolerance + 0.02f)
                return $"{partId} LOD{level}: max radial extent {maxRadial:F3} m, expected about {radius:F1} m";

            previousTriangles = triangles;
        }

        return null;
    }

    private static int CountTriangles(GltfContent content)
    {
        int triangles = 0;
        foreach (MeshData mesh in content.Meshes)
            triangles += mesh.Indices.Length / 3;
        return triangles;
    }

    private static (float MinY, float MaxY, float MaxRadial) MeasureBounds(GltfContent content)
    {
        float minY = float.MaxValue, maxY = float.MinValue, maxRadial = 0f;
        foreach (SceneObject item in content.Objects)
        {
            MeshData mesh = content.Meshes[item.MeshIndex];
            foreach (MeshVertex v in mesh.Vertices)
            {
                float3 p = TransformPosition(item.Model, v.Position);
                minY = MathF.Min(minY, p.Y);
                maxY = MathF.Max(maxY, p.Y);
                maxRadial = MathF.Max(maxRadial, MathF.Sqrt((p.X * p.X) + (p.Z * p.Z)));
            }
        }

        return (minY, maxY, maxRadial);
    }

    private static string? VerifySharedTextureReuse(string path)
    {
        var table = new List<TextureSource>();
        var slots = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        GltfContent first = GltfImporter.LoadShared(path, table, slots);
        if (table.Count != 2 || first.Textures.Length != 2)
            return $"first shared load put {table.Count} textures in the table ({first.Textures.Length} returned), expected 2 (colour + linear)";

        // Fixture textures 1 and 2 are the same linear PNG: the shared loader should have collapsed them.
        SceneObject firstObject = first.Objects[0];
        if (firstObject.Material.BaseColorTexture != 0
            || firstObject.Material.MetallicRoughnessTexture != 1
            || firstObject.Material.NormalTexture != 1)
            return $"first shared load mapped slots {firstObject.Material.BaseColorTexture}/" +
                   $"{firstObject.Material.MetallicRoughnessTexture}/{firstObject.Material.NormalTexture}, expected 0/1/1";

        GltfContent second = GltfImporter.LoadShared(path, table, slots);
        if (table.Count != 2 || second.Textures.Length != 0)
            return $"second shared load duplicated textures: table={table.Count}, added={second.Textures.Length}";

        SceneObject secondObject = second.Objects[0];
        if (secondObject.Material.BaseColorTexture != 0
            || secondObject.Material.MetallicRoughnessTexture != 1
            || secondObject.Material.NormalTexture != 1)
            return "second shared load did not reuse the global slots";

        return null;
    }

    private static string? VerifyFixture(string path)
    {
        GltfContent content = GltfImporter.Load(path);

        if (content.Meshes.Length != 1)
            return $"expected 1 sub-mesh, got {content.Meshes.Length}";

        MeshData mesh = content.Meshes[0];
        if (mesh.Vertices.Length != 3 || mesh.Indices.Length != 3)
            return $"unexpected mesh size: {mesh.Vertices.Length} vertices, {mesh.Indices.Length} indices";

        if (content.Objects.Length != 1)
            return $"expected 1 draw object, got {content.Objects.Length}";

        SceneObject node = content.Objects[0];
        if (node.MeshIndex != 0)
            return $"object references mesh {node.MeshIndex}, expected 0";

        // Node translation (0, 2, 0) must move every vertex by +2 in Y (row-vector convention: p * M).
        float3[] expectedPositions = [new(0, 2, 0), new(1, 2, 0), new(0, 3, 0)];
        float2[] expectedUvs = [new(0, 0), new(1, 0), new(0, 1)];
        for (int i = 0; i < 3; i++)
        {
            MeshVertex vertex = mesh.Vertices[i];
            float3 p = TransformPosition(node.Model, vertex.Position);
            if (!Near(p, expectedPositions[i], 1e-5f))
                return $"vertex {i} landed at ({p.X}, {p.Y}, {p.Z}), expected ({expectedPositions[i].X}, {expectedPositions[i].Y}, {expectedPositions[i].Z})";

            if (!Near(vertex.Uv, expectedUvs[i], 1e-5f))
                return $"vertex {i} uv ({vertex.Uv.X}, {vertex.Uv.Y}) differs from fixture";

            // COLOR_0 is normalized ubyte RGBA (64, 128, 191, 255) -> 0.251, 0.502, 0.749 (alpha dropped).
            if (!Near(vertex.Color, new float3(64 / 255f, 128 / 255f, 191 / 255f), 1e-4f))
                return $"vertex {i} color ({vertex.Color.X}, {vertex.Color.Y}, {vertex.Color.Z}) differs from fixture";

            // No NORMAL attribute in the fixture: generated normals must be unit +Z (CCW triangle in XY).
            if (!Near(vertex.Normal, new float3(0, 0, 1), 1e-5f))
                return $"vertex {i} generated normal ({vertex.Normal.X}, {vertex.Normal.Y}, {vertex.Normal.Z}), expected +Z";

            float3 tangent = new(vertex.Tangent.X, vertex.Tangent.Y, vertex.Tangent.Z);
            float tLength = MathF.Sqrt((tangent.X * tangent.X) + (tangent.Y * tangent.Y) + (tangent.Z * tangent.Z));
            if (MathF.Abs(tLength - 1f) > 1e-4f)
                return $"vertex {i} tangent length {tLength}, expected unit";

            if (MathF.Abs((tangent.X * vertex.Normal.X) + (tangent.Y * vertex.Normal.Y) + (tangent.Z * vertex.Normal.Z)) > 1e-4f)
                return $"vertex {i} tangent is not orthogonal to the normal";

            if (MathF.Abs(MathF.Abs(vertex.Tangent.W) - 1f) > 1e-5f)
                return $"vertex {i} tangent handedness {vertex.Tangent.W}, expected ±1";
        }

        if (mesh.Indices[0] != 0 || mesh.Indices[1] != 1 || mesh.Indices[2] != 2)
            return $"unexpected indices {mesh.Indices[0]},{mesh.Indices[1]},{mesh.Indices[2]}";

        Material material = node.Material;
        if (!Near(material.BaseColor, new float4(0.9f, 0.8f, 0.7f, 1f), 1e-5f))
            return $"base colour mismatch: ({material.BaseColor.X}, {material.BaseColor.Y}, {material.BaseColor.Z}, {material.BaseColor.W})";

        if (MathF.Abs(material.Metallic - 0.3f) > 1e-5f || MathF.Abs(material.Roughness - 0.6f) > 1e-5f)
            return $"metallic/roughness factors {material.Metallic}/{material.Roughness}, expected 0.3/0.6";

        if (material.BaseColorTexture != 0 || material.NormalTexture != 2 || material.MetallicRoughnessTexture != 1)
            return $"texture slots base={material.BaseColorTexture} normal={material.NormalTexture} mr={material.MetallicRoughnessTexture}, expected 0/2/1";

        if (MathF.Abs(material.NormalScale - 0.8f) > 1e-5f)
            return $"normal scale {material.NormalScale}, expected 0.8";

        if (!material.DoubleSided)
            return "doubleSided was not carried over from the glTF material";

        if (material.AlphaMode != AlphaMode.Opaque)
            return $"alpha mode {material.AlphaMode}, expected Opaque";

        if (content.Textures.Length != 3)
            return $"expected 3 texture slots, got {content.Textures.Length}";

        // Slot 0 is base colour (sRGB), slots 1/2 are metallic-roughness/normal data (linear).
        bool[] expectedSrgb = [true, false, false];
        for (int i = 0; i < 3; i++)
        {
            TextureSource texture = content.Textures[i];
            if (texture.Width != 1 || texture.Height != 1 || texture.Rgba is null || texture.Rgba.Length != 4)
                return $"texture {i} did not decode to a 1×1 RGBA image";

            if (texture.Srgb != expectedSrgb[i])
                return $"texture {i} srgb={texture.Srgb}, expected {expectedSrgb[i]}";

            if (texture.Sampler.WrapU != TextureWrap.ClampToEdge || texture.Sampler.WrapV != TextureWrap.Repeat)
                return $"texture {i} wrap {texture.Sampler.WrapU}/{texture.Sampler.WrapV}, expected ClampToEdge/Repeat";
        }

        return null;
    }

    /// <summary>
    ///     BIN layout: interleaved positions at byteOffset 4 with stride 16 (tests both accessor offset and view
    ///     stride), then uv, then normalized ubyte colors, then uint16 indices.
    /// </summary>
    private static byte[] BuildFixtureBin()
    {
        const int PositionOffset = 4;
        const int PositionStride = 16;
        const int UvOffset = 64;
        const int ColorOffset = 88;
        const int IndexOffset = 104;
        var bin = new byte[112];

        float[][] positions = [[0, 0, 0], [1, 0, 0], [0, 1, 0]];
        float[][] uvs = [[0, 0], [1, 0], [0, 1]];
        byte[][] colors = [[64, 128, 191, 255], [64, 128, 191, 255], [64, 128, 191, 255]];

        for (int i = 0; i < 3; i++)
        {
            int pos = PositionOffset + (i * PositionStride);
            for (int c = 0; c < 3; c++)
                BinaryPrimitives.WriteSingleLittleEndian(bin.AsSpan(pos + (c * 4)), positions[i][c]);

            for (int c = 0; c < 2; c++)
                BinaryPrimitives.WriteSingleLittleEndian(bin.AsSpan(UvOffset + (i * 8) + (c * 4)), uvs[i][c]);

            colors[i].CopyTo(bin, ColorOffset + (i * 4));
        }

        ushort[] indices = [0, 1, 2];
        for (int i = 0; i < 3; i++)
            BinaryPrimitives.WriteUInt16LittleEndian(bin.AsSpan(IndexOffset + (i * 2)), indices[i]);

        return bin;
    }

    private static string BuildFixtureJson() =>
        """
        {
          "asset": { "version": "2.0" },
          "scene": 0,
          "scenes": [ { "nodes": [ 0 ] } ],
          "nodes": [ { "mesh": 0, "translation": [ 0, 2, 0 ] } ],
          "meshes": [
            {
              "name": "painted-triangle",
              "primitives": [
                {
                  "attributes": { "POSITION": 0, "TEXCOORD_0": 1, "COLOR_0": 2 },
                  "indices": 3,
                  "material": 0
                }
              ]
            }
          ],
          "materials": [
            {
              "name": "painted",
              "doubleSided": true,
              "pbrMetallicRoughness": {
                "baseColorFactor": [ 0.9, 0.8, 0.7, 1.0 ],
                "metallicFactor": 0.3,
                "roughnessFactor": 0.6,
                "baseColorTexture": { "index": 0 },
                "metallicRoughnessTexture": { "index": 1 }
              },
              "normalTexture": { "index": 2, "scale": 0.8 }
            }
          ],
          "textures": [
            { "source": 0, "sampler": 0 },
            { "source": 0, "sampler": 0 },
            { "source": 0, "sampler": 0 }
          ],
          "images": [ { "name": "white-pixel", "uri": "pixel.png" } ],
          "samplers": [ { "magFilter": 9729, "minFilter": 9987, "wrapS": 33071, "wrapT": 10497 } ],
          "accessors": [
            { "bufferView": 0, "byteOffset": 4, "componentType": 5126, "count": 3, "type": "VEC3", "min": [ 0, 0, 0 ], "max": [ 1, 1, 0 ] },
            { "bufferView": 1, "componentType": 5126, "count": 3, "type": "VEC2" },
            { "bufferView": 2, "componentType": 5121, "normalized": true, "count": 3, "type": "VEC4" },
            { "bufferView": 3, "componentType": 5123, "count": 3, "type": "SCALAR" }
          ],
          "bufferViews": [
            { "buffer": 0, "byteOffset": 0, "byteLength": 56, "byteStride": 16 },
            { "buffer": 0, "byteOffset": 64, "byteLength": 24 },
            { "buffer": 0, "byteOffset": 88, "byteLength": 12 },
            { "buffer": 0, "byteOffset": 104, "byteLength": 6 }
          ],
          "buffers": [ { "uri": "tri.bin", "byteLength": 112 } ]
        }
        """;

    private static float3 TransformPosition(float4x4 m, float3 p) =>
        new(
            (p.X * m.X.X) + (p.Y * m.Y.X) + (p.Z * m.Z.X) + m.W.X,
            (p.X * m.X.Y) + (p.Y * m.Y.Y) + (p.Z * m.Z.Y) + m.W.Y,
            (p.X * m.X.Z) + (p.Y * m.Y.Z) + (p.Z * m.Z.Z) + m.W.Z
        );

    private static bool Near(float3 a, float3 b, float tolerance) =>
        MathF.Abs(a.X - b.X) <= tolerance && MathF.Abs(a.Y - b.Y) <= tolerance && MathF.Abs(a.Z - b.Z) <= tolerance;

    private static bool Near(float2 a, float2 b, float tolerance) =>
        MathF.Abs(a.X - b.X) <= tolerance && MathF.Abs(a.Y - b.Y) <= tolerance;

    private static bool Near(float4 a, float4 b, float tolerance) =>
        MathF.Abs(a.X - b.X) <= tolerance
        && MathF.Abs(a.Y - b.Y) <= tolerance
        && MathF.Abs(a.Z - b.Z) <= tolerance
        && MathF.Abs(a.W - b.W) <= tolerance;
}
