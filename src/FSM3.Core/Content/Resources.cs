using System.Text.Json;
using System.Text.Json.Nodes;

namespace FSM3.Core;

public enum ResourceType { Mod, Resourcepack, Shader, Modpack, Datapack }
public enum Provider { Modrinth, CurseForge }

public sealed record ProjectHit(string Id, string Name, string Author, string Summary, string Link,
    long Downloads, string Icon, Provider Provider, ResourceType Type)
{
    public string Info => $"{Author}   ·   {Downloads:N0} 次下载";
    public string DownloadText => Downloads switch
    {
        >= 100_000_000 => $"{Downloads / 100_000_000d:0.##} 亿次下载",
        >= 10_000 => $"{Downloads / 10_000d:0.#} 万次下载",
        _ => $"{Downloads:N0} 次下载"
    };
}

public sealed record Dependency(string ProjectId, string VersionId);
public sealed record ResourceFile(string Id, string ProjectId, string Name, string FileName, string Url,
    string Hash, int Size, string Channel, DateTimeOffset Date, IReadOnlyList<Dependency> Required, Provider Provider)
{
    public string Display => $"{Name}  ·  {Channel}  ·  {Date:yyyy-MM-dd}";
    public Transfer ToTransfer(string destination)
    {
        if (string.IsNullOrWhiteSpace(Url)) throw new InvalidDataException($"作者未开放第三方下载：{Name}。请通过项目主页获取。");
        if (Hash.Length is not (40 or 64 or 128)) throw new InvalidDataException($"资源缺少有效校验值：{Name}。");
        return new(Paths.Https(Url).AbsoluteUri, Paths.Under(destination, Paths.Name(FileName)), Hash, Size);
    }
}

public sealed record ResourceFilter(ResourceType Type, string Game = "", ModLoader Loader = ModLoader.Vanilla,
    Provider Provider = Provider.Modrinth)
{
    internal string LoaderFilter => Type == ResourceType.Datapack ? "datapack" : Loader != ModLoader.Vanilla && Type is ResourceType.Mod or ResourceType.Modpack
        ? Loader.ToString().ToLowerInvariant() : "";
    internal int ForgeLoader => LoaderFilter switch { "forge" => 1, "fabric" => 4, "quilt" => 5, "neoforge" => 6, _ => 0 };
    internal string GameParameter => Game.Length > 0 ? "&gameVersion=" + Uri.EscapeDataString(Game) : "";
    internal string ForgeParameters => GameParameter + (ForgeLoader == 0 ? "" : "&modLoaderType=" + ForgeLoader);
}

public sealed class ResourceCatalog(Network network, string? curseKey = null)
{
    private const string Mr = "https://api.modrinth.com/v2/";
    private const string Cf = "https://api.curseforge.com/v1/";
    public const int PageSize = 20;
    private static string Encode(object value) => Uri.EscapeDataString(JsonSerializer.Serialize(value));

    private Task<JsonNode> CurseAsync(string path, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(curseKey))
            throw new InvalidOperationException("此构建未启用 CurseForge，请选择 Modrinth 或使用支持 CurseForge 的发行版。");
        return network.JsonAsync(Cf + path, ct, curseKey.Trim());
    }

    public async Task<IReadOnlyList<ProjectHit>> SearchAsync(string query, ResourceFilter filter, int page, CancellationToken ct)
    {
        int offset = Math.Max(0, page) * PageSize;
        string search = Uri.EscapeDataString(query.Trim());
        string type = filter.Type.ToString().ToLowerInvariant();
        if (filter.Provider == Provider.CurseForge)
        {
            int classId = filter.Type switch { ResourceType.Resourcepack => 12, ResourceType.Shader => 6552, ResourceType.Modpack => 4471, ResourceType.Datapack => 6945, _ => 6 };
            var results = await CurseAsync($"mods/search?gameId=432&classId={classId}&searchFilter={search}&index={offset}" +
                $"&pageSize={PageSize}&sortField=6&sortOrder=desc" + filter.ForgeParameters, ct);
            return results["data"].Items().Select(row => new ProjectHit(row.Need("id"), row.Need("name"),
                row["authors"].Items().FirstOrDefault().Str("name"), row.Str("summary"), row["links"].Str("websiteUrl"),
                (long)(row["downloadCount"]?.GetValue<double>() ?? 0), row["logo"].Str("thumbnailUrl"), filter.Provider, filter.Type)).ToList();
        }
        var facets = new List<string[]> { new[] { "project_type:" + type } };
        if (filter.Type != ResourceType.Datapack) facets.Add(["client_side!=unsupported"]);
        if (filter.Game.Length > 0) facets.Add(["versions:" + filter.Game]);
        if (filter.LoaderFilter.Length > 0) facets.Add(["categories:" + filter.LoaderFilter]);
        string url = $"search?query={search}&limit={PageSize}&offset={offset}&facets={Encode(facets)}" +
            (search.Length == 0 ? "&index=downloads" : "&index=relevance");
        var hits = await network.JsonAsync(Mr + url, ct);
        return hits["hits"].Items().Select(row => new ProjectHit(row.Need("project_id"), row.Need("title"), row.Str("author"),
            row.Str("description"), $"https://modrinth.com/{type}/" + Uri.EscapeDataString(row.Need("slug")),
            row["downloads"]?.GetValue<long>() ?? 0, row.Str("icon_url"), filter.Provider, filter.Type)).ToList();
    }

    public async Task<IReadOnlyList<ResourceFile>> FilesAsync(string project, ResourceFilter filter, CancellationToken ct)
    {
        project = Uri.EscapeDataString(project);
        if (filter.Provider == Provider.CurseForge)
        {
            var results = await CurseAsync($"mods/{project}/files?pageSize=50" + filter.ForgeParameters, ct);
            return results["data"].Items().Select(CurseFile).ToArray();
        }
        string args = "?include_changelog=false";
        if (filter.Game.Length > 0) args += "&game_versions=" + Encode(new[] { filter.Game });
        if (filter.LoaderFilter.Length > 0) args += "&loaders=" + Encode(new[] { filter.LoaderFilter });
        var versions = await network.JsonAsync(Mr + "project/" + project + "/version" + args, ct);
        return versions.Items().Where(r => r["files"].Items().Any()).Select(ModrinthFile)
            .OrderByDescending(v => v.Date).ToArray();
    }

    public async Task<ResourceFile> FileAsync(Provider provider, string project, string version, CancellationToken ct)
    {
        if (provider == Provider.CurseForge)
        {
            var result = await CurseAsync($"mods/{Uri.EscapeDataString(project)}/files/{Uri.EscapeDataString(version)}", ct);
            return CurseFile(result["data"] ?? throw new InvalidDataException("未找到 CurseForge 文件。"));
        }
        return ModrinthFile(await network.JsonAsync(Mr + "version/" + Uri.EscapeDataString(version), ct));
    }

    public static ResourceFile ModrinthFile(JsonNode row)
    {
        var file = row["files"].Items().FirstOrDefault(f => f["primary"]?.GetValue<bool>() == true)
            ?? row["files"].Items().FirstOrDefault() ?? throw new InvalidDataException("项目未提供可用文件。");
        var required = row["dependencies"].Items().Where(d => d.Str("dependency_type") == "required")
            .Select(d => new Dependency(d.Str("project_id"), d.Str("version_id"))).ToList();
        string channel = row.Str("version_type") switch { "release" => "正式版", "beta" => "Beta", _ => "Alpha" };
        return new(row.Need("id"), row.Need("project_id"), row.Need("name"), Paths.Name(file.Need("filename")), file.Need("url"),
            file["hashes"].Str("sha512", file["hashes"].Str("sha1")), file.Num("size"), channel,
            DateTimeOffset.TryParse(row.Str("date_published"), out var when) ? when : default, required, Provider.Modrinth);
    }

    public static ResourceFile CurseFile(JsonNode row)
    {
        var required = row["dependencies"].Items().Where(d => d.Num("relationType") == 3)
            .Select(d => new Dependency(d.Need("modId"), "")).ToList();
        string channel = row.Num("releaseType") switch { 1 => "正式版", 2 => "Beta", _ => "Alpha" };
        string sha1 = row["hashes"].Items().FirstOrDefault(h => h.Num("algo") == 1).Str("value");
        return new(row.Need("id"), row.Need("modId"), row.Need("displayName"), Paths.Name(row.Need("fileName")),
            row.Str("downloadUrl"), sha1, row.Num("fileLength"), channel,
            DateTimeOffset.TryParse(row.Str("fileDate"), out var when) ? when : default, required, Provider.CurseForge);
    }

    public static ResourceFile Recommended(IReadOnlyList<ResourceFile> files) =>
        files.FirstOrDefault(f => f.Channel == "正式版") ?? files.FirstOrDefault()
        ?? throw new InvalidOperationException("找不到兼容文件。请检查游戏版本与加载器。");

    public async Task<IReadOnlyList<ResourceFile>> WithDependenciesAsync(ResourceFile file, ResourceFilter filter,
        IProgress<WorkStatus>? progress, CancellationToken ct)
    {
        var pending = new Queue<ResourceFile>();
        var known = new Dictionary<string, ResourceFile>();
        pending.Enqueue(file);
        while (pending.TryDequeue(out var current))
        {
            ct.ThrowIfCancellationRequested();
            if (known.TryGetValue(current.ProjectId, out var previous))
            {
                if (previous.Id != current.Id) throw new InvalidDataException($"前置版本冲突：{previous.Name} 与 {current.Name}");
                continue;
            }
            if (known.Count >= 128) throw new InvalidDataException("前置项目过多，请改用整合包安装。");
            known.Add(current.ProjectId, current);
            progress?.Report(new("解析必需前置", current.Name));
            foreach (var dep in current.Required)
            {
                if (known.TryGetValue(dep.ProjectId, out var installed) &&
                    (dep.VersionId.Length == 0 || dep.VersionId == installed.Id)) continue;
                if (dep.VersionId.Length > 0)
                    pending.Enqueue(await FileAsync(filter.Provider, dep.ProjectId, dep.VersionId, ct));
                else if (dep.ProjectId.Length > 0 && !pending.Any(f => f.ProjectId == dep.ProjectId))
                    pending.Enqueue(Recommended(await FilesAsync(dep.ProjectId, filter with { Type = ResourceType.Mod }, ct)));
            }
        }
        return known.Values.ToArray();
    }

    public Task InstallAsync(string game, ResourceType type, IReadOnlyList<ResourceFile> files,
        IProgress<WorkStatus>? progress, CancellationToken ct) =>
        LocalContent.InstallAsync(network, game, type, files, progress, ct);
}
