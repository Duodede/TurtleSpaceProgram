using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace TSP.Assets;

/// <summary>
///     Fetches and verifies the model assets listed in <c>data/models/manifest.json</c>. The manifest is tracked
///     in git; the archives live on GitHub Releases (see the "Models" release). Keeping binaries out of the
///     repository keeps the checkout small, while the per-file SHA-256 list makes a partial or tampered
///     download impossible to load silently.
///     <para>
///         Usage:
///         <c>TSP.Assets verify [--manifest data/models/manifest.json]</c>
///         <c>TSP.Assets fetch [--manifest ...] [--force]</c>
///     </para>
/// </summary>
internal static class Program
{
    private const string DefaultManifest = "data/models/manifest.json";

    private static readonly HttpClient Http = CreateClient();

    private static async Task<int> Main(string[] args)
    {
        string command = "fetch";
        string manifestPath = DefaultManifest;
        bool force = false;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "fetch":
                case "verify":
                    command = args[i];
                    break;
                case "--manifest":
                    if (++i >= args.Length)
                        return Fail("--manifest 需要一个路径参数");
                    manifestPath = args[i];
                    break;
                case "--force":
                    force = true;
                    break;
                case "-h":
                case "--help":
                    Console.WriteLine("用法: TSP.Assets [fetch|verify] [--manifest data/models/manifest.json] [--force]");
                    return 0;
                default:
                    return Fail($"未知参数: {args[i]}");
            }
        }

        try
        {
            Manifest manifest = Manifest.Load(manifestPath);
            return command == "verify"
                ? Verify(manifest, manifestPath)
                : await FetchAsync(manifest, manifestPath, force);
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"[assets] 失败: {exception.Message}");
            return 1;
        }
    }

    private static int Verify(Manifest manifest, string manifestPath)
    {
        int checkedFiles = 0;
        bool ok = true;

        foreach (ModelEntry model in manifest.Models)
        {
            foreach (AssetFile file in model.Files)
            {
                string path = Path.Combine(manifest.Root, file.Path);
                string? problem = CheckFile(path, file);
                if (problem is not null)
                {
                    Console.Error.WriteLine($"[assets] {model.PartId}: {problem}");
                    ok = false;
                    continue;
                }

                checkedFiles++;
            }
        }

        Console.WriteLine(
            ok
                ? $"[assets] 校验通过: {manifest.Models.Length} 个模型 / {checkedFiles} 个文件（{manifestPath}）"
                : $"[assets] 校验失败（{manifestPath}）"
        );
        return ok ? 0 : 1;
    }

    private static async Task<int> FetchAsync(Manifest manifest, string manifestPath, bool force)
    {
        int downloaded = 0;

        foreach (ModelEntry model in manifest.Models)
        {
            if (!force && AllFilesValid(model))
            {
                Console.WriteLine($"[assets] {model.PartId}: 已存在且校验通过，跳过");
                continue;
            }

            Console.WriteLine($"[assets] {model.PartId}: 下载 {model.Url}");
            string archivePath = Path.Combine(Path.GetTempPath(), $"tsp-asset-{Guid.NewGuid():N}.zip");

            try
            {
                await DownloadAsync(model.Url, archivePath);

                if (new FileInfo(archivePath).Length != model.Bytes)
                    throw new InvalidOperationException(
                        $"{model.Archive} 大小不符: 下载 {new FileInfo(archivePath).Length} 字节，清单 {model.Bytes}"
                    );

                string hash = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(archivePath)));
                if (!string.Equals(hash, model.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"{model.Archive} SHA-256 不符: {hash} != {model.Sha256}");

                ExtractArchive(archivePath, manifest.Root);

                foreach (AssetFile file in model.Files)
                {
                    string? problem = CheckFile(Path.Combine(manifest.Root, file.Path), file);
                    if (problem is not null)
                        throw new InvalidOperationException($"解压后校验失败: {problem}");
                }

                downloaded++;
                Console.WriteLine($"[assets] {model.PartId}: 解压并校验通过（{model.Files.Length} 个文件）");
            }
            finally
            {
                if (File.Exists(archivePath))
                    File.Delete(archivePath);
            }
        }

        Console.WriteLine(
            downloaded == 0
                ? $"[assets] 全部模型已就绪（{manifest.Models.Length} 个，无需下载）"
                : $"[assets] 完成: 下载 {downloaded} 个模型（{manifestPath}）"
        );
        return 0;
    }

    private static bool AllFilesValid(ModelEntry model)
    {
        foreach (AssetFile file in model.Files)
            if (CheckFile(Path.Combine(model.Root, file.Path), file) is not null)
                return false;
        return true;
    }

    private static string? CheckFile(string path, AssetFile file)
    {
        if (!File.Exists(path))
            return $"缺少文件 {file.Path}（运行 scripts\\fetch-models.cmd 拉取）";

        var info = new FileInfo(path);
        if (info.Length != file.Bytes)
            return $"文件大小不符 {file.Path}: {info.Length} != {file.Bytes}";

        string hash = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
        return string.Equals(hash, file.Sha256, StringComparison.OrdinalIgnoreCase)
            ? null
            : $"SHA-256 不符 {file.Path}: {hash} != {file.Sha256}";
    }

    /// <summary>Extracts only regular files inside the destination directory (no zip-slip, no zip bombs).</summary>
    private static void ExtractArchive(string archivePath, string destinationRoot)
    {
        string rootFull = Path.GetFullPath(destinationRoot);
        Directory.CreateDirectory(rootFull);

        using ZipArchive archive = ZipFile.OpenRead(archivePath);
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
                continue;

            string target = Path.GetFullPath(Path.Combine(rootFull, entry.FullName));
            if (!target.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"压缩包包含越界路径: {entry.FullName}");

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            entry.ExtractToFile(target, overwrite: true);
        }
    }

    private static async Task DownloadAsync(string url, string destination)
    {
        using HttpResponseMessage response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"下载失败 {(int)response.StatusCode} ({response.ReasonPhrase}): {url}");

        await using FileStream output = File.Create(destination);
        await response.Content.CopyToAsync(output);
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("TSP.Assets/1.0");
        return client;
    }

    private static int Fail(string message)
    {
        Console.Error.WriteLine($"[assets] {message}");
        return 2;
    }
}

internal sealed class Manifest
{
    public required string Root { get; init; }

    public required ModelEntry[] Models { get; init; }

    public static Manifest Load(string manifestPath)
    {
        if (!File.Exists(manifestPath))
            throw new FileNotFoundException($"模型清单不存在: '{manifestPath}'", manifestPath);

        string root = Path.GetFullPath(Path.GetDirectoryName(manifestPath) ?? ".");
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(manifestPath));
        JsonElement element = document.RootElement;

        if (!element.TryGetProperty("models"u8, out JsonElement modelsElement) || modelsElement.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException($"清单 '{manifestPath}' 缺少 models 数组");

        var models = new List<ModelEntry>();
        foreach (JsonElement model in modelsElement.EnumerateArray())
        {
            string partId = RequireString(model, "partId"u8, manifestPath);
            string entry = RequireString(model, "entry"u8, manifestPath);
            string archive = RequireString(model, "archive"u8, manifestPath);
            string url = RequireString(model, "url"u8, manifestPath);
            string sha256 = RequireString(model, "sha256"u8, manifestPath);
            long bytes = RequireInt64(model, "bytes"u8, manifestPath);

            if (!model.TryGetProperty("files"u8, out JsonElement filesElement) || filesElement.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException($"清单 '{manifestPath}' 中 {partId} 缺少 files 数组");

            var files = new List<AssetFile>();
            foreach (JsonElement file in filesElement.EnumerateArray())
            {
                files.Add(
                    new AssetFile(
                        RequireString(file, "path"u8, manifestPath),
                        RequireString(file, "sha256"u8, manifestPath),
                        RequireInt64(file, "bytes"u8, manifestPath)
                    )
                );
            }

            if (files.Count == 0)
                throw new InvalidOperationException($"清单 '{manifestPath}' 中 {partId} 没有文件条目");

            models.Add(new ModelEntry(partId, entry, archive, url, sha256, bytes, files.ToArray(), root));
        }

        return new Manifest { Root = root, Models = models.ToArray() };
    }

    private static string RequireString(JsonElement element, ReadOnlySpan<byte> property, string manifestPath)
    {
        if (!element.TryGetProperty(property, out JsonElement value) || value.ValueKind != JsonValueKind.String)
            throw new InvalidOperationException(
                $"清单 '{manifestPath}' 缺少字符串字段 '{System.Text.Encoding.UTF8.GetString(property)}'"
            );

        return value.GetString()!;
    }

    private static long RequireInt64(JsonElement element, ReadOnlySpan<byte> property, string manifestPath)
    {
        if (!element.TryGetProperty(property, out JsonElement value) || !value.TryGetInt64(out long number))
            throw new InvalidOperationException(
                $"清单 '{manifestPath}' 缺少数值字段 '{System.Text.Encoding.UTF8.GetString(property)}'"
            );

        return number;
    }
}

internal sealed record AssetFile(string Path, string Sha256, long Bytes);

internal sealed record ModelEntry(
    string PartId,
    string Entry,
    string Archive,
    string Url,
    string Sha256,
    long Bytes,
    AssetFile[] Files,
    string Root
);
