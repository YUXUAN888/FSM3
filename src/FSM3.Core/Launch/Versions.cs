using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace FSM3.Core;

public sealed record RemoteVersion(string Id, string Type, string Url, string Sha1, DateTimeOffset Released)
{
    public string TypeName => Type switch
    {
        "release" => "正式版", "snapshot" => "快照版", "old_beta" => "早期测试版", "old_alpha" => "远古版", _ => Type
    };
    public bool AprilFools => Released is { Month: 4, Day: 1 } && Type == "snapshot" ||
        Id is "3D Shareware v1.34" or "15w14a" or "1.RV-Pre1" or "20w14infinite" or "22w13oneblockatatime";
    public string Date => Released.ToString("yyyy-MM-dd");
}

public sealed record Catalog(IReadOnlyList<RemoteVersion> Versions, string Release, string Snapshot, bool Cached)
{
    public static Catalog Parse(JsonNode json, bool cached = false)
    {
        var versions = json["versions"].Items().Select(entry =>
        {
            var id = Paths.Name(entry.Need("id"));
            var hash = entry.Need("sha1");
            if (hash.Length != 40 || !hash.All(Uri.IsHexDigit)) throw new InvalidDataException($"无效的版本校验值 {id}");
            return new RemoteVersion(id, entry.Need("type"), Paths.Https(entry.Need("url")).AbsoluteUri,
                hash, DateTimeOffset.TryParse(entry.Str("releaseTime"), out var date) ? date : default);
        }).ToList();
        if (versions.Count == 0) throw new InvalidDataException("当前版本列表为空。");
        return new(versions, json["latest"].Str("release"), json["latest"].Str("snapshot"), cached);
    }

    public RemoteVersion Find(string id) => Versions.FirstOrDefault(v => v.Id == id)
        ?? throw new InvalidDataException($"清单中没有原版 {id}。请确认父版本已安装。");
}

public sealed class VersionCatalog(GameFolder folder, Network network)
{
    public const string Manifest = "https://piston-meta.mojang.com/mc/game/version_manifest_v2.json";
    private string CachePath => Paths.Under(folder.Cache, "version_manifest_v2.json");

    public async Task<Catalog> LoadAsync(CancellationToken ct)
    {
        try
        {
            var json = await network.ReadAsync(Manifest, s =>
            {
                var value = Data.Parse(s);
                return (value, parsed: Catalog.Parse(value));
            }, ct);
            // The cache is optional, including for users browsing a read-only game folder.
            try { Data.Save(CachePath, json.value); }
            catch (Exception ex) when (UserFile.StorageError(ex)) { }
            return json.parsed;
        }
        catch (IOException) when (File.Exists(CachePath) && !ct.IsCancellationRequested)
        {
            return Catalog.Parse(Data.ReadObject(CachePath), true);
        }
    }

    public async Task<JsonObject> MetadataAsync(RemoteVersion version, CancellationToken ct)
    {
        string cache = Paths.Under(folder.Cache, "manifests/" + Paths.Name(version.Sha1) + ".json");
        await network.FetchAsync(new(version.Url, cache, version.Sha1), ct);
        var data = Data.ReadObject(cache);
        if (data.Need("id") != version.Id || data["downloads"]?["client"] == null)
            throw new InvalidDataException($"版本清单与 {version.Id} 不匹配。");
        return data;
    }
}

public static class VersionRules
{
    public static string ArchitectureName => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X86 => "x86", Architecture.Arm64 => "arm64", _ => "x64"
    };

    // A rule list defaults to denied. The last matching rule decides.
    public static bool Allow(JsonNode? rules, IReadOnlySet<string>? features = null, string? architecture = null)
    {
        if (rules is not JsonArray) return true;
        string arch = architecture ?? ArchitectureName;
        bool allowed = false;
        foreach (var rule in rules.Items())
        {
            if (rule["os"] is { } os)
            {
                if (os.Str("name") is not ("" or "windows")) continue;
                var requested = os.Str("arch") switch { "amd64" or "x86_64" => "x64", "aarch64" => "arm64", var s => s };
                if (requested.Length > 0 && requested != arch) continue;
                Version windows = Environment.OSVersion.Version;
                if (os.Str("version") is { Length: > 0 } pattern &&
                    !Regex.IsMatch(windows.ToString(), pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200))) continue;
                if (os["versionRange"] is { } range &&
                    ((Version.TryParse(range.Str("min"), out var min) && windows < min) ||
                     (Version.TryParse(range.Str("max"), out var max) && windows >= max))) continue;
            }
            if (rule["features"] is JsonObject tests && tests.Any(pair =>
                pair.Value?.GetValue<bool>() != (features?.Contains(pair.Key) ?? false))) continue;
            allowed = rule.Str("action") == "allow";
        }
        return allowed;
    }

    public static IEnumerable<string> Arguments(JsonNode? items, IReadOnlySet<string> features)
    {
        foreach (var arg in items.Items())
        {
            if (arg is JsonValue) { yield return arg.ToString(); continue; }
            if (!Allow(arg["rules"], features)) continue;
            if (arg["value"] is JsonArray values)
                foreach (var value in values.Items()) yield return value.ToString();
            else if (arg["value"] != null) yield return arg["value"]!.ToString();
        }
    }
}

public sealed record Maven(string Group, string Artifact, string Version, string Classifier, string Extension)
{
    public string Key => $"{Group}:{Artifact}:{Classifier}@{Extension}";
    public string Relative => $"{Group.Replace('.', '/')}/{Artifact}/{Version}/{Artifact}-{Version}" +
        (Classifier.Length > 0 ? "-" + Classifier : "") + "." + Extension;

    public static Maven Parse(string coordinate)
    {
        var parts = coordinate.Split('@', 2);
        var values = parts[0].Split(':');
        if (values.Length is < 3 or > 4 || values[0].Split('.').Any(string.IsNullOrEmpty))
            throw new InvalidDataException($"无法识别依赖 {coordinate}。");
        return new(Paths.Name(values[0]), Paths.Name(values[1]), Paths.Name(values[2]),
            values.Length == 4 ? Paths.Name(values[3]) : "", parts.Length == 2 ? Paths.Name(parts[1]) : "jar");
    }
}

public sealed record Library(string Key, Transfer File, bool Native = false, string[]? Exclude = null)
{
    public static IEnumerable<Library> Resolve(JsonNode entry, GameFolder folder, string? architecture = null)
    {
        string arch = architecture ?? VersionRules.ArchitectureName;
        if (!VersionRules.Allow(entry["rules"], architecture: arch)) yield break;
        var name = Maven.Parse(entry.Need("name"));
        if (name.Classifier.StartsWith("natives-windows", StringComparison.Ordinal))
        {
            string target = name.Classifier switch
            {
                "natives-windows-x86" => "x86", "natives-windows-arm64" => "arm64", _ => "x64"
            };
            if (target != arch) yield break;
        }
        var downloads = entry["downloads"];
        if (downloads?["artifact"] is { } artifact)
        {
            var rel = artifact.Str("path", name.Relative);
            var path = Paths.Under(folder.Libraries, rel);
            string url = artifact.Str("url");
            yield return new(name.Key, new(Normalize(url), path, artifact.Str("sha1"), artifact.Num("size")));
        }
        else if (downloads is null)
        {
            string server = entry.Str("url", "https://libraries.minecraft.net/").TrimEnd('/');
            string url = server.Length > 0 ? Normalize(server + "/" + name.Relative) : "";
            string hash = entry.Str("sha512", entry.Str("sha256", entry.Str("sha1")));
            if (hash.Length == 0) hash = entry["checksums"].Items().FirstOrDefault()?.ToString() ?? "";
            yield return new(name.Key, new(url, Paths.Under(folder.Libraries, name.Relative), hash, entry.Num("size")));
        }
        if (entry["natives"].Str("windows") is { Length: > 0 } classifier)
        {
            classifier = classifier.Replace("${arch}", arch == "x86" ? "32" : "64");
            var named = name with { Classifier = classifier };
            var native = downloads?["classifiers"]?[classifier];
            var path = Paths.Under(folder.Libraries, native.Str("path", named.Relative));
            string url = native.Str("url", entry.Str("url", "https://libraries.minecraft.net/").TrimEnd('/') + "/" + named.Relative);
            yield return new(named.Key, new(Normalize(url), path, native.Str("sha1"), native.Num("size")), true,
                entry["extract"]?["exclude"].Items().Select(p => p.ToString()).ToArray());
        }
    }

    internal static string Normalize(string url)
    {
        if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) url = "https://" + url[7..];
        return url.Replace("https://files.minecraftforge.net/maven/", "https://maven.minecraftforge.net/");
    }
}

public sealed record VersionInfo(string Id, string BaseId, string JarId, ModLoader Loader, string MainClass,
    string Type, int JavaMajor, string JavaComponent, IReadOnlyList<Library> Libraries,
    JsonNode? Client, JsonNode? AssetIndex, string AssetsId, JsonNode? Logging, JsonNode? Mappings,
    IReadOnlyList<JsonObject> Layers)
{
    public string LoaderName => Loader == ModLoader.Vanilla ? "原版" : Loader.ToString();

    public static VersionInfo Resolve(GameFolder folder, string id, JsonObject? candidate = null)
    {
        var stack = new List<JsonObject>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string current = Paths.Name(id), jarId = "", baseId;
        var layer = candidate;
        while (true)
        {
            if (!visited.Add(current) || visited.Count > 32)
                throw new InvalidDataException($"版本继承循环或层数过多：{current}");
            layer ??= Data.ReadObject(folder.Json(current));
            stack.Insert(0, layer);
            if (jarId.Length == 0) jarId = layer.Str("jar");
            if (jarId.Length == 0 && layer["downloads"]?["client"] != null) jarId = current;
            if (layer.Str("inheritsFrom") is not { Length: > 0 } parent)
            {
                baseId = layer.Str("id", current);
                if (jarId.Length == 0) jarId = current;
                break;
            }
            current = Paths.Name(parent);
            layer = null;
        }

        JsonNode? Last(string key) => stack.Select(n => n[key]).LastOrDefault(n => n != null);
        string main = Last("mainClass")?.ToString() ?? throw new InvalidDataException($"版本 {id} 缺少启动类。");
        var libraries = new Dictionary<string, Library>(StringComparer.Ordinal);
        foreach (var item in stack.SelectMany(s => s["libraries"].Items()))
            foreach (var lib in Library.Resolve(item, folder)) libraries[lib.Key] = lib;
        var loader = DetectLoader(stack);
        if (stack.Count == 1)
        {
            string? mc = stack[0]["libraries"].Items().Select(n => n.Str("name"))
                .FirstOrDefault(n => n.StartsWith("net.fabricmc:intermediary:", StringComparison.Ordinal))?.Split(':')[2];
            if (!string.IsNullOrWhiteSpace(mc)) baseId = mc;
            else if (stack[0].Str("clientVersion") is { Length: > 0 } clientVersion) baseId = clientVersion;
            // Some merged manifests retain the original jar name after a version was renamed.
            if (!jarId.Equals(id, StringComparison.OrdinalIgnoreCase) && !File.Exists(folder.Jar(Paths.Name(jarId))) &&
                File.Exists(folder.Jar(id))) jarId = id;
        }
        var java = Last("javaVersion");
        int major = java.Num("majorVersion", InferJava(baseId));
        var assets = Last("assetIndex");
        return new(id, Paths.Name(baseId), Paths.Name(jarId), loader, main, Last("type")?.ToString() ?? "release",
            major, java.Str("component", JavaRuntime.Component(major)), libraries.Values.ToList(),
            stack.Select(n => n["downloads"]?["client"]).LastOrDefault(n => n != null),
            assets, assets.Str("id", Last("assets")?.ToString() ?? "legacy"), Last("logging")?["client"],
            stack.Select(n => n["downloads"]?["client_mappings"]).LastOrDefault(n => n != null), stack);
    }

    private static ModLoader DetectLoader(IEnumerable<JsonObject> layers)
    {
        string names = string.Join('\n', layers.SelectMany(n => n["libraries"].Items().Select(l => l.Str("name")).Append(n.Str("mainClass"))));
        if (names.Contains("net.neoforged", StringComparison.OrdinalIgnoreCase)) return ModLoader.NeoForge;
        if (names.Contains("org.quiltmc", StringComparison.OrdinalIgnoreCase)) return ModLoader.Quilt;
        if (names.Contains("net.fabricmc", StringComparison.OrdinalIgnoreCase)) return ModLoader.Fabric;
        if (names.Contains("net.minecraftforge", StringComparison.OrdinalIgnoreCase) || names.Contains("cpw.mods."))
            return ModLoader.Forge;
        return ModLoader.Vanilla;
    }

    public static int InferJava(string id)
    {
        if (!Version.TryParse(id, out var version)) return 8;
        if (version.Major >= 26) return 25;
        if (version >= new Version(1, 20, 5)) return 21;
        if (version >= new Version(1, 18)) return 17;
        return version >= new Version(1, 17) ? 16 : 8;
    }
}
