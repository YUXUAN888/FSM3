using System.IO.Compression;
using System.Text.Json.Nodes;

namespace FSM3.Core;

public sealed record PackInfo(string Name, string Game, ModLoader Loader, string LoaderVersion, Provider Provider,
    int Count, string Overrides)
{
    public string Summary => $"{Name} · Minecraft {Game} · {(Loader == ModLoader.Vanilla ? "原版" : Loader + " " + LoaderVersion)} · 需下载 {Count} 个清单文件";
}

public sealed class Packs(GameFolder folder, Network network, LauncherSettings settings, ResourceCatalog resources)
{
    private static readonly HashSet<string> Blocked = new(StringComparer.OrdinalIgnoreCase)
    {
        "FSM", ".fsm3", "versions", "libraries", "assets", "runtime", "launcher_profiles.json",
        "launcher_accounts.json", "launcher_msa_credentials.bin", "usercache.json"
    };

    public static void ValidatePath(string relative)
    {
        string[] segments = relative.Replace('\\', '/').Split('/');
        foreach (string part in segments) Paths.Name(part);
        if (Blocked.Contains(segments[0]) || Path.GetExtension(relative).ToLowerInvariant()
            is ".exe" or ".cmd" or ".bat" or ".ps1" or ".vbs" or ".com" or ".lnk" or ".url" or ".scr" or ".msi")
            throw new InvalidDataException($"整合包路径不允许：{relative}");
    }

    private static (PackInfo info, JsonObject manifest) Read(ZipArchive zip)
    {
        var entry = zip.GetEntry("modrinth.index.json") ?? zip.GetEntry("manifest.json")
            ?? throw new InvalidDataException("请选择包含 modrinth.index.json 的 .mrpack 或 CurseForge 整合包。");
        if (entry.Length > 16 * 1024 * 1024) throw new InvalidDataException("整合包清单过大。");
        using var reader = new StreamReader(entry.Open());
        var manifest = Data.Parse(reader.ReadToEnd()).AsObject();
        int count = manifest["files"]?.AsArray().Count ?? throw new InvalidDataException("整合包缺少文件列表。");
        if (count > 20000) throw new InvalidDataException("整合包文件数量异常。");
        if (entry.Name == "modrinth.index.json")
        {
            if (manifest.Str("game") != "minecraft" || manifest.Num("formatVersion") != 1)
                throw new InvalidDataException("仅支持 Minecraft Modrinth 版本 1 格式的整合包。");
            var deps = manifest["dependencies"]?.AsObject() ?? throw new InvalidDataException("整合包缺少游戏版本。");
            ModLoader loader = ModLoader.Vanilla;
            string build = "";
            foreach (var pair in deps)
            {
                if (pair.Key == "minecraft") continue;
                if (loader != ModLoader.Vanilla) throw new InvalidDataException("整合包声明多个加载器。");
                loader = pair.Key switch
                {
                    "fabric-loader" => ModLoader.Fabric, "quilt-loader" => ModLoader.Quilt,
                    "forge" => ModLoader.Forge, "neoforge" => ModLoader.NeoForge,
                    _ => throw new InvalidDataException($"不支持的加载器 {pair.Key}。")
                };
                build = Paths.Name(pair.Value!.ToString());
            }
            return (new(manifest.Need("name"), Paths.Name(deps.Need("minecraft")), loader, build,
                Provider.Modrinth, count, "overrides/"), manifest);
        }
        if (manifest.Str("manifestType") != "minecraftModpack" || manifest.Num("manifestVersion") != 1)
            throw new InvalidDataException("无法识别 CurseForge 整合包。");
        var mc = manifest["minecraft"];
        var primary = mc?["modLoaders"].Items().OrderByDescending(v => v["primary"]?.GetValue<bool>() == true).FirstOrDefault();
        var parts = primary.Str("id", "vanilla-").Split('-', 2);
        if (parts.Length != 2 || !Enum.TryParse<ModLoader>(parts[0], true, out var kind) || !Enum.IsDefined(kind))
            throw new InvalidDataException("未识别 CurseForge 模组加载器。");
        return (new(manifest.Need("name"), Paths.Name(mc.Need("version")), kind, parts[1], Provider.CurseForge,
            count, Paths.Name(manifest.Str("overrides", "overrides")) + "/"), manifest);
    }

    public static PackInfo Inspect(string file)
    {
        using var zip = ZipFile.OpenRead(file);
        return Read(zip).info;
    }

    public static Transfer? ModrinthTransfer(JsonNode file, string staging)
    {
        if (file["env"].Str("client") is "unsupported" or "optional") return null;
        string path = file.Need("path");
        ValidatePath(path);
        var urls = file["downloads"].Items().Select(n => Paths.Https(n.ToString()).AbsoluteUri).ToList();
        if (urls.Count == 0) throw new InvalidDataException($"整合包未提供 {path} 的下载地址。");
        var hash = file["hashes"].Str("sha512", file["hashes"].Str("sha1"));
        if (hash.Length is not (128 or 40)) throw new InvalidDataException($"缺少校验值 {path}。");
        return new(urls[0], Paths.Under(staging, path), hash, file.Num("fileSize"), urls.Skip(1).ToList());
    }

    public async Task<VersionInfo> InstallAsync(string file, string instanceName, Catalog catalog,
        IProgress<WorkStatus>? progress, CancellationToken ct)
    {
        using var zip = ZipFile.OpenRead(file);
        var (pack, json) = Read(zip);
        LoaderBuild build = LoaderCatalog.Create(pack.Loader, pack.Game, pack.LoaderVersion);
        var release = catalog.Find(pack.Game);
        var cfFiles = new List<ResourceFile>();
        if (pack.Provider == Provider.CurseForge)
        {
            foreach (var row in json["files"].Items().Where(f => f["required"]?.GetValue<bool>() != false))
            {
                progress?.Report(new("分析 CurseForge 文件", row.Str("projectID"), cfFiles.Count, pack.Count));
                var resource = await resources.FileAsync(Provider.CurseForge, row.Need("projectID"), row.Need("fileID"), ct);
                if (resource.Url.Length == 0) throw new InvalidDataException($"作者未开放 {resource.Name} 的第三方下载。");
                cfFiles.Add(resource);
            }
        }
        async Task Fill(string staging, CancellationToken token)
        {
            var jobs = new List<Transfer>();
            if (pack.Provider == Provider.Modrinth)
            {
                foreach (var row in json["files"].Items())
                    if (ModrinthTransfer(row, staging) is { } job) jobs.Add(job);
            }
            else
            {
                foreach (var resource in cfFiles)
                {
                    var type = resource.FileName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)
                        ? ResourceType.Mod : ResourceType.Resourcepack;
                    LocalContent.Validate(resource.FileName, type);
                    jobs.Add(resource.ToTransfer(LocalContent.DirectoryFor(staging, type)));
                }
            }
            await network.BatchAsync(jobs, "安装整合包资源", progress, token);
            progress?.Report(new("解压整合包配置", pack.Name));
            await LocalContent.ExtractAsync(zip, staging, pack.Overrides, true, token);
            if (pack.Provider == Provider.Modrinth) await LocalContent.ExtractAsync(zip, staging, "client-overrides/", true, token);
        }
        return await new Installer(folder, network, settings).InstallAsync(release, build, instanceName,
            true, progress, ct, Fill);
    }
}
