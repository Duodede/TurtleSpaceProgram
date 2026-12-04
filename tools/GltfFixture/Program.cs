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
                    attributes = new { POSITION = 0, NORMAL = 1, TEXCOORD_0 = 2 },
                    indices = 3,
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
            emissiveFactor = new[] { 0.0f, 0.0f, 0.0f },
        },
    },
    textures = new[] { new { sampler = 0, source = 0 } },
    // ClampToEdge on purpose: the smoke check asserts this survives import.
    samplers = new[] { new { magFilter = 9729, minFilter = 9987, wrapS = 33071, wrapT = 33071 } },
    images = new[] { new { uri = "../textures/checker.png", mimeType = "image/png" } },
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
        new { bufferView = 3, componentType = 5123, count = indices.Count, type = "SCALAR" },
    },
    buffers = new[] { new { uri = "test_cube.bin", byteLength = (int)bin.Length } },
};

var json = JsonSerializer.Serialize(gltf, new JsonSerializerOptions { WriteIndented = true });
var gltfPath = Path.Combine(modelDir, "test_cube.gltf");
File.WriteAllText(gltfPath, json);

Console.WriteLine($"wrote {gltfPath}");
Console.WriteLine($"wrote {binPath} ({bin.Length} bytes, {indices.Count / 3} triangles)");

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

readonly record struct float3(float X, float Y, float Z);