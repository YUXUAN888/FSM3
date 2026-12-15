using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace FSM3.Core;

public static class Data
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip
    };

    public static string Str(this JsonNode? node, string key, string fallback = "") =>
        (node as JsonObject)?[key]?.ToString() ?? fallback;

    public static string Need(this JsonNode? node, string key) =>
        node.Str(key) is { Length: > 0 } value ? value : throw new InvalidDataException($"数据缺少 {key}。");

    public static int Num(this JsonNode? node, string key, int fallback = 0) =>
        int.TryParse(node.Str(key), out var value) ? value : fallback;

    public static IEnumerable<JsonNode> Items(this JsonNode? node) =>
        node is JsonArray a ? a.OfType<JsonNode>() : [];

    public static JsonNode Parse(string json) => JsonNode.Parse(json, documentOptions: new()
    {
        AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip
    }) ?? throw new InvalidDataException("收到空的 JSON 数据。");

    public static JsonObject ReadObject(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException($"找不到 {Path.GetFileName(path)}。", path);
        if (new FileInfo(path).Length > 32 * 1024 * 1024) throw new InvalidDataException("清单文件过大。");
        return Parse(File.ReadAllText(path)).AsObject();
    }

    public static void Save<T>(string path, T value) => Write(path, JsonSerializer.SerializeToUtf8Bytes(value, Options));

    public static void Write(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temp = path + ".partial-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, path, true);
        }
        catch
        {
            // Best effort only. A second access error must not obscure the failed write.
            try { File.Delete(temp); }
            catch (Exception cleanup) when (UserFile.StorageError(cleanup)) { }
            throw;
        }
    }

    public static async Task<string> DigestAsync(string path, int length, CancellationToken ct)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        byte[] bytes = length switch
        {
            40 => await SHA1.HashDataAsync(file, ct),
            64 => await SHA256.HashDataAsync(file, ct),
            128 => await SHA512.HashDataAsync(file, ct),
            _ => throw new InvalidDataException("无法识别文件校验值。")
        };
        return Convert.ToHexStringLower(bytes);
    }
}

/// <summary>All names supplied by manifests, loaders, packs or users go through the same Windows checks.</summary>
public static class Paths
{
    public static string Name(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 240 || value.Trim() != value ||
            value.EndsWith('.') || value.Any(c => char.IsControl(c) || "<>:\"/\\|?*;".Contains(c)) ||
            Regex.IsMatch(value, @"^(con|prn|aux|nul|com[1-9]|lpt[1-9])(?:\.|$)", RegexOptions.IgnoreCase))
            throw new InvalidDataException($"无效文件名“{value}”。请避免特殊字符、目录分隔符和保留名称。");
        return value;
    }

    public static string Under(string root, string relative)
    {
        var current = Path.GetFullPath(root);
        foreach (var part in relative.Replace('\\', '/').Split('/'))
        {
            current = Path.Combine(current, Name(part));
            if ((File.Exists(current) || Directory.Exists(current)) &&
                (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException($"路径包含目录链接或符号链接，无法安全写入 {part}。");
        }
        return current;
    }

    public static Uri Https(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps ||
            !string.IsNullOrEmpty(url.UserInfo) || string.IsNullOrEmpty(url.Host))
            throw new InvalidDataException("需要有效且不含账号信息的 HTTPS 地址。");
        return url;
    }

    public static string GameRoot(string value)
    {
        if (!Path.IsPathFullyQualified(value) || value.Contains(';') || File.Exists(value))
            throw new InvalidDataException("请选择完整的游戏文件夹路径，路径中不能有分号。");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
    }
}

public sealed class GameFolder(string root)
{
    public string Root { get; } = Paths.GameRoot(root);
    public string Versions => Paths.Under(Root, "versions");
    public string Assets => Paths.Under(Root, "assets");
    public string Libraries => Paths.Under(Root, "libraries");
    public string Cache => Paths.Under(Root, ".fsm3");
    public string Version(string id) => Paths.Under(Versions, Paths.Name(id));
    public string Json(string id) => Paths.Under(Version(id), id + ".json");
    public string Jar(string id) => Paths.Under(Version(id), id + ".jar");
    public string Game(string id, bool isolate) => isolate ? Version(id) : Root;
    public string Profile(string id) => Paths.Under(Version(id), "FSM/profile.json");

    public IEnumerable<string> Installed()
    {
        if (!Directory.Exists(Versions)) yield break;
        foreach (var child in new DirectoryInfo(Versions).EnumerateDirectories()
            .Where(d => (d.Attributes & FileAttributes.ReparsePoint) == 0 && !d.Name.StartsWith(".fsm-"))
            .OrderByDescending(d => d.LastWriteTimeUtc))
        {
            string file;
            try { file = Json(child.Name); }
            catch (InvalidDataException) { continue; }
            if (File.Exists(file)) yield return child.Name;
        }
    }
}
