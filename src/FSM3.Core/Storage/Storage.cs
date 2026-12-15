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
        return Parse(ReadText(path)).AsObject();
    }

    // Other launchers may hold a shared write handle even while their metadata is idle.
    public static string ReadText(string path, System.Text.Encoding? encoding = null)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (input.Length > 32 * 1024 * 1024) throw new InvalidDataException("清单文件过大。");
        using var reader = new StreamReader(input, encoding ?? System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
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
            StorageFailure.DeleteTemporary(temp);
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

public sealed class GameFolder
{
    private readonly Lazy<string> cache;
    private readonly string cacheKey;
    internal LauncherStorage? Storage { get; }
    public string Root { get; }

    public GameFolder(string root, LauncherStorage? storage = null)
    {
        Root = Paths.GameRoot(root);
        Storage = storage;
        cacheKey = "Games/" + LauncherStorage.Key(Root);
        cache = new(() => Storage?.Writable(cacheKey) ?? LocalCache);
    }

    public string Versions => Paths.Under(Root, "versions");
    public string Assets => Paths.Under(Root, "assets");
    public string Libraries => Paths.Under(Root, "libraries");
    public string Cache => cache.Value;
    public string LocalCache => Paths.Under(Root, ".fsm3");
    public string JavaDirectory => Storage?.Writable("Java") ?? Paths.Under(LocalCache, "runtime");
    internal IEnumerable<string> JavaLocations()
    {
        if (Storage != null)
            foreach (var path in Storage.Candidates("Java")) yield return path;
        string? legacy = null;
        try { legacy = Paths.Under(LocalCache, "runtime"); }
        catch (Exception ex) when (UserFile.StorageError(ex) || ex is InvalidDataException) { }
        if (legacy != null) yield return legacy;
    }
    public string Version(string id) => Paths.Under(Versions, Paths.Name(id));
    public string Json(string id) => Paths.Under(Version(id), id + ".json");
    public string Jar(string id) => Paths.Under(Version(id), id + ".jar");
    public string Game(string id, bool isolate) => isolate ? Version(id) : Root;
    internal bool IsImported(string id) =>
        Storage != null && !File.Exists(Paths.Under(Version(id), "FSM/profile.json"));

    private string PrivateProfile(string id) => "profiles/" + LauncherStorage.Key(Paths.Name(id)) + ".json";
    public string Profile(string id)
    {
        string local = Paths.Under(Version(id), "FSM/profile.json");
        if (Storage == null || File.Exists(local)) return local;
        return Storage.Candidates(cacheKey + "/" + PrivateProfile(id)).Where(File.Exists)
            .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault() ?? local;
    }

    internal string ProfileForWrite(string id)
    {
        string local = Paths.Under(Version(id), "FSM/profile.json");
        // New FSM installations keep portable profiles. Imported versions get an external one.
        return Storage == null || File.Exists(local) || !File.Exists(Json(id))
            ? local : Paths.Under(Cache, PrivateProfile(id));
    }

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
