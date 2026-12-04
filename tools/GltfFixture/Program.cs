// Writes a small glTF 2.0 fixture (test_cube.gltf + test_cube.bin) used by the renderer's importer.
// Deterministic output: run it again and the files are byte-identical, so the committed assets stay reviewable.
using System.Text.Json;

var repositoryRoot = FindRepositoryRoot();
var modelDir = Path.Combine(repositoryRoot, "assets", "models");
Directory.CreateDirectory(modelDir);

// A 1x1x1 cube, one quad per face, positions/normals/uvs indexed together so seams stay sharp.
var positions = new List<float>();
var normals = new List<float>();
var uvs = new List<float>();
var tangents = new List<float>();
var indices = new List<ushort>();

(float3 Normal, float3 U, float3 V)[] faces =
[
    (new(0, 0, 1), new(1, 0, 0), new(0, 1, 0)),
    (new(0, 0, -1), new(-1, 0, 0), new(0, 1, 0)),
    (new(1, 0, 0), new(0, 0, -1), new(0, 1, 0)),
    (new(-1, 0, 0), new(0, 0, 1), new(0, 1, 0)),
    (new(0, 1, 0), new(1, 0, 0), new(0, 0, -1)),
    (new(0, -1, 0), new(1, 0, 0), new(0, 0, 1)),
];

foreach (var (normal, u, v) in faces)
{
    var baseIndex = (ushort)(positions.Count / 3);
    ReadOnlySpan<(float S, float T)> corners = [(-1, -1), (1, -1), (1, 1), (-1, 1)];

    foreach (var (s, t) in corners)
    {
        positions.Add((normal.X * 0.5f) + (u.X * s * 0.5f) + (v.X * t * 0.5f));
        positions.Add((normal.Y * 0.5f) + (u.Y * s * 0.5f) + (v.Y * t * 0.5f));
        positions.Add((normal.Z * 0.5f) + (u.Z * s * 0.5f) + (v.Z * t * 0.5f));
        normals.Add(normal.X);
        normals.Add(normal.Y);
        normals.Add(normal.Z);
        uvs.Add((s + 1) * 0.5f);
        uvs.Add((t + 1) * 0.5f);

        // Tangent points along increasing u; w is the bitangent sign.
        tangents.Add(u.X);
        tangents.Add(u.Y);
        tangents.Add(u.Z);
        tangents.Add(1.0f);
    }

    indices.Add(baseIndex);
    indices.Add((ushort)(baseIndex + 1));
    indices.Add((ushort)(baseIndex + 2));
    indices.Add(baseIndex);
    indices.Add((ushort)(baseIndex + 2));
    indices.Add((ushort)(baseIndex + 3));
}

var positionBytes = FloatsToBytes(positions);
var normalBytes = FloatsToBytes(normals);
var uvBytes = FloatsToBytes(uvs);
var tangentBytes = FloatsToBytes(tangents);
var indexBytes = UshortsToBytes(indices);

var bin = new MemoryStream();
var views = new List<object>();
void Append(byte[] data, int target)
{
    while (bin.Length % 4 != 0)
        bin.WriteByte(0);

    var offset = (int)bin.Length;
    bin.Write(data);
    views.Add(new { buffer = 0, byteOffset = offset, byteLength = data.Length, target });
}

Append(positionBytes, 34962);
Append(normalBytes, 34962);
Append(uvBytes, 34962);
Append(tangentBytes, 34962);
Append(indexBytes, 34963);

var binPath = Path.Combine(modelDir, "test_cube.bin");
File.WriteAllBytes(binPath, bin.ToArray());

var min = new[] { -0.5f, -0.5f, -0.5f };
var max = new[] { 0.5f, 0.5f, 0.5f };

var gltf = new
{
    asset = new { version = "2.0", generator = "ProjectTurtle GltfFixture" },
    scene = 0,
    scenes = new[] { new { name = "fixture", nodes = new[] { 0, 1 } } },
    nodes = new object[]
    {
        new { name = "cube", mesh = 0, translation = new[] { 0.0f, 0.5f, 0.0f } },
        new
        {
            name = "small-cube",
            mesh = 0,
            translation = new[] { 1.6f, 0.35f, 0.4f },
            rotation = QuaternionY(35.0f),
            scale = new[] { 0.7f, 0.7f, 0.7f },
        },
    },
    meshes = new[]
    {
        new
        {
            name = "cube",
            primitives = new[]
            {
                new
                {
                    attributes = new { POSITION = 0, NORMAL = 1, TEXCOORD_0 = 2, TANGENT = 3 },
                    indices = 4,
                    material = 0,
                },
            },
        },
    },
    materials = new[]
    {
        new
        {
            name = "checker",
            pbrMetallicRoughness = new
            {
                baseColorFactor = new[] { 1.0f, 1.0f, 1.0f, 1.0f },
                baseColorTexture = new { index = 0 },
                metallicFactor = 0.15f,
                roughnessFactor = 0.55f,
            },
            normalTexture = new { index = 1, scale = 1.0f },
            emissiveFactor = new[] { 0.0f, 0.0f, 0.0f },
        },
    },
    textures = new[] { new { sampler = 0, source = 0 }, new { sampler = 1, source = 1 } },
    // Two samplers: the checker tiles, the normal map clamps. The smoke check asserts the second one.
    samplers = new[]
    {
        new { magFilter = 9729, minFilter = 9987, wrapS = 10497, wrapT = 10497 },
        new { magFilter = 9729, minFilter = 9987, wrapS = 33071, wrapT = 33071 },
    },
    images = new[]
    {
        new { uri = "../textures/checker.bmp", mimeType = "image/bmp" },
        new { uri = "../textures/normal_bumps.bmp", mimeType = "image/bmp" },
    },
    bufferViews = views.ToArray(),
    accessors = new object[]
    {
        new
        {
            bufferView = 0,
            componentType = 5126,
            count = positions.Count / 3,
            type = "VEC3",
            min,
            max,
        },
        new { bufferView = 1, componentType = 5126, count = normals.Count / 3, type = "VEC3" },
        new { bufferView = 2, componentType = 5126, count = uvs.Count / 2, type = "VEC2" },
        new { bufferView = 3, componentType = 5126, count = tangents.Count / 4, type = "VEC4" },
        new { bufferView = 4, componentType = 5123, count = indices.Count, type = "SCALAR" },
    },
    buffers = new[] { new { uri = "test_cube.bin", byteLength = (int)bin.Length } },
};

var json = JsonSerializer.Serialize(gltf, new JsonSerializerOptions { WriteIndented = true });
var gltfPath = Path.Combine(modelDir, "test_cube.gltf");
File.WriteAllText(gltfPath, json);

// Textures as uncompressed BMPs so the fixture stays dependency-free and reproducible.
var normalMapPath = Path.Combine(repositoryRoot, "assets", "textures", "normal_bumps.bmp");
WriteNormalMap(normalMapPath, 256);

var checkerPath = Path.Combine(repositoryRoot, "assets", "textures", "checker.bmp");
WriteChecker(checkerPath, 256);

Console.WriteLine($"wrote {gltfPath}");
Console.WriteLine($"wrote {binPath} ({bin.Length} bytes, {indices.Count / 3} triangles)");
Console.WriteLine($"wrote {normalMapPath}");
Console.WriteLine($"wrote {checkerPath}");

static float[] QuaternionY(float degrees)
{
    var half = degrees * Math.PI / 360.0;
    return [0.0f, (float)Math.Sin(half), 0.0f, (float)Math.Cos(half)];
}

static byte[] FloatsToBytes(List<float> values)
{
    var bytes = new byte[values.Count * sizeof(float)];
    Buffer.BlockCopy(values.ToArray(), 0, bytes, 0, bytes.Length);
    return bytes;
}

static byte[] UshortsToBytes(List<ushort> values)
{
    var bytes = new byte[values.Count * sizeof(ushort)];
    Buffer.BlockCopy(values.ToArray(), 0, bytes, 0, bytes.Length);
    return bytes;
}

static string FindRepositoryRoot()
{
    var directory = new DirectoryInfo(AppContext.BaseDirectory);
    while (directory is not null && !Directory.Exists(Path.Combine(directory.FullName, "assets")))
        directory = directory.Parent;

    return directory?.FullName ?? throw new DirectoryNotFoundException("assets directory not found");
}



// Height field used by the normal map: a grid of rounded bumps, 0..1.
static float BumpHeight(float u, float v, int bumps)
{
    var cellU = (u * bumps) - MathF.Floor(u * bumps);
    var cellV = (v * bumps) - MathF.Floor(v * bumps);
    var dx = (cellU - 0.5f) * 2.0f;
    var dy = (cellV - 0.5f) * 2.0f;
    var radiusSquared = (dx * dx) + (dy * dy);

    if (radiusSquared >= 1.0f)
        return 0;

    // Spherical cap, so the shading has a rounded top rather than a cone.
    return MathF.Sqrt(1.0f - radiusSquared) * 0.5f;
}

/// <summary>Writes a 24-bit BMP normal map; rows are bottom-up as BMP requires.</summary>
static void WriteNormalMap(string path, int size)
{
    const int Bumps = 4;
    const float Strength = 2.0f;
    const float Epsilon = 1.0f / 512.0f;

    var rowStride = ((size * 3) + 3) & ~3;
    var pixelBytes = rowStride * size;
    var fileSize = 54 + pixelBytes;

    using var stream = new FileStream(path, FileMode.Create, FileAccess.Write);
    using var writer = new BinaryWriter(stream);

    // BITMAPFILEHEADER
    writer.Write((byte)'B');
    writer.Write((byte)'M');
    writer.Write(fileSize);
    writer.Write(0);
    writer.Write(54);

    // BITMAPINFOHEADER
    writer.Write(40);
    writer.Write(size);
    writer.Write(size);
    writer.Write((short)1);
    writer.Write((short)24);
    writer.Write(0);
    writer.Write(pixelBytes);
    writer.Write(2835);
    writer.Write(2835);
    writer.Write(0);
    writer.Write(0);

    var row = new byte[rowStride];
    for (var y = size - 1; y >= 0; y--)
    {
        Array.Clear(row);
        var v = (y + 0.5f) / size;

        for (var x = 0; x < size; x++)
        {
            var u = (x + 0.5f) / size;

            var dx = BumpHeight(u + Epsilon, v, Bumps) - BumpHeight(u - Epsilon, v, Bumps);
            var dy = BumpHeight(u, v + Epsilon, Bumps) - BumpHeight(u, v - Epsilon, Bumps);

            var nx = -dx * Strength * size * 0.5f;
            var ny = -dy * Strength * size * 0.5f;
            var length = MathF.Sqrt((nx * nx) + (ny * ny) + 1.0f);

            // BMP stores BGR: blue is z, green is y, red is x.
            row[x * 3] = (byte)Math.Clamp((int)((((1.0f / length) * 0.5f) + 0.5f) * 255), 0, 255);
            row[(x * 3) + 1] = (byte)Math.Clamp((int)((((ny / length) * 0.5f) + 0.5f) * 255), 0, 255);
            row[(x * 3) + 2] = (byte)Math.Clamp((int)((((nx / length) * 0.5f) + 0.5f) * 255), 0, 255);
        }

        writer.Write(row);
    }
}



/// <summary>Eight by eight checker with a coloured corner marker, no border pixels.</summary>
static void WriteChecker(string path, int size)
{
    const int Cells = 8;
    var cell = size / Cells;
    var pixels = new byte[size * size * 3];

    for (var y = 0; y < size; y++)
    for (var x = 0; x < size; x++)
    {
        var odd = (((x / cell) + (y / cell)) & 1) == 0;
        var inMarker = x < cell * 2 && y < cell * 2;

        // A colour marker in one corner makes the texture orientation readable at a glance.
        var (r, g, b) = inMarker ? (60, 130, 230) : odd ? (110, 110, 118) : (210, 210, 210);

        // BMP rows are bottom-up and stored BGR.
        var row = size - 1 - y;
        var offset = ((row * size) + x) * 3;
        pixels[offset] = (byte)b;
        pixels[offset + 1] = (byte)g;
        pixels[offset + 2] = (byte)r;
    }

    WriteBmp(path, size, size, pixels);
}

/// <summary>Writes a 24-bit bottom-up BMP with the given RGB pixels already in file order.</summary>
static void WriteBmp(string path, int width, int height, byte[] bgrPixels)
{
    var rowStride = ((width * 3) + 3) & ~3;
    var pixelBytes = rowStride * height;

    using var stream = new FileStream(path, FileMode.Create, FileAccess.Write);
    using var writer = new BinaryWriter(stream);

    writer.Write((byte)'B');
    writer.Write((byte)'M');
    writer.Write(54 + pixelBytes);
    writer.Write(0);
    writer.Write(54);

    writer.Write(40);
    writer.Write(width);
    writer.Write(height);
    writer.Write((short)1);
    writer.Write((short)24);
    writer.Write(0);
    writer.Write(pixelBytes);
    writer.Write(2835);
    writer.Write(2835);
    writer.Write(0);
    writer.Write(0);

    var row = new byte[rowStride];
    for (var y = 0; y < height; y++)
    {
        Array.Clear(row);
        Buffer.BlockCopy(bgrPixels, y * width * 3, row, 0, width * 3);
        writer.Write(row);
    }
}

readonly record struct float3(float X, float Y, float Z);
