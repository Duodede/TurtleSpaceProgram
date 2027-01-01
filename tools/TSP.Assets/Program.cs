using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace TSP.Assets;

/// <summary>
///     Fetches and verifies the binary asset packages listed in a manifest. Two manifest shapes are supported:
///     <c>data/models/manifest.json</c> (top-level <c>models</c> array, entries keyed by <c>partId</c>/<c>entry</c>)
///     and <c>data/ui/manifest.json</c> (top-level <c>packages</c> array, entries keyed by <c>name</c>). Both live in
///     GitHub Releases (tags <c>models-vN</c> / <c>ui-vN</c>); keeping binaries out of the repository keeps the
///     checkout small, while the per-file SHA-256 list makes a partial or tampered download impossible to load silently.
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
                ? $"[assets] 校验通过: {manifest.Models.Length} {manifest.Subject} / {checkedFiles} 个文件（{manifestPath}）"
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

            // 整包读进内存再校验/解压（不落临时文件：既避开 %TEMP% 权限限制，也不留残留）。
            byte[] archive = await DownloadAsync(model.Url);

            if (archive.LongLength != model.Bytes)
                throw new InvalidOperationException(
                    $"{model.Archive} 大小不符: 下载 {archive.LongLength} 字节，清单 {model.Bytes}"
                );

            string hash = Convert.ToHexStringLower(SHA256.HashData(archive));
            if (!string.Equals(hash, model.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"{model.Archive} SHA-256 不符: {hash} != {model.Sha256}");

            ExtractArchive(archive, manifest.Root);

            foreach (AssetFile file in model.Files)
            {
                string? problem = CheckFile(Path.Combine(manifest.Root, file.Path), file);
                if (problem is not null)
                    throw new InvalidOperationException($"解压后校验失败: {problem}");
            }

            downloaded++;
            Console.WriteLine($"[assets] {model.PartId}: 解压并校验通过（{model.Files.Length} 个文件）");
        }

        Console.WriteLine(
            downloaded == 0
                ? $"[assets] 全部已就绪（{manifest.Models.Length} {manifest.Subject}，无需下载）"
                : $"[assets] 完成: 下载 {downloaded} 个资源包（{manifestPath}）"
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
    private static void ExtractArchive(byte[] archiveBytes, string destinationRoot)
    {
        string rootFull = Path.GetFullPath(destinationRoot);
        Directory.CreateDirectory(rootFull);

        using var stream = new MemoryStream(archiveBytes, writable: false);
        using ZipArchive archive = new(stream, ZipArchiveMode.Read);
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

    private static async Task<byte[]> DownloadAsync(string url)
    {
        using HttpResponseMessage response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"下载失败 {(int)response.StatusCode} ({response.ReasonPhrase}): {url}");

        return await response.Content.ReadAsByteArrayAsync();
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

    /// <summary>Top-level array was <c>packages</c> (UI assets) rather than <c>models</c> (part models).</summary>
    public required bool IsPackages { get; init; }

    public string Subject => IsPackages ? "个资源包" : "个模型";

    public required ModelEntry[] Models { get; init; }

    public static Manifest Load(string manifestPath)
    {
        if (!File.Exists(manifestPath))
            throw new FileNotFoundException($"清单不存在: '{manifestPath}'", manifestPath);

        string root = Path.GetFullPath(Path.GetDirectoryName(manifestPath) ?? ".");
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(manifestPath));
        JsonElement element = document.RootElement;

        JsonElement modelsElement;
        bool isPackages = false;
        if (element.TryGetProperty("models"u8, out modelsElement) && modelsElement.ValueKind == JsonValueKind.Array)
        {
            // 零件模型清单（data/models/manifest.json）
        }
        else if (element.TryGetProperty("packages"u8, out modelsElement) && modelsElement.ValueKind == JsonValueKind.Array)
        {
            // UI 资源清单（data/ui/manifest.json）
            isPackages = true;
        }
        else
        {
            throw new InvalidOperationException($"清单 '{manifestPath}' 缺少 models 或 packages 数组");
        }

        var models = new List<ModelEntry>();
        foreach (JsonElement model in modelsElement.EnumerateArray())
        {
            // 模型条目用 partId（+ entry）；资源包条目用 name（entry 可省略）。
            string partId = model.TryGetProperty("partId"u8, out JsonElement partIdElement) && partIdElement.ValueKind == JsonValueKind.String
                ? partIdElement.GetString()!
                : RequireString(model, "name"u8, manifestPath);
            string entry = model.TryGetProperty("entry"u8, out JsonElement entryElement) && entryElement.ValueKind == JsonValueKind.String
                ? entryElement.GetString()!
                : "";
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

        return new Manifest { Root = root, IsPackages = isPackages, Models = models.ToArray() };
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
