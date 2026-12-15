using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace FSM3.Core;

public sealed record LoaderBuild(ModLoader Loader, string Version, bool Stable, string Url, string Hash = "")
{
    public static LoaderBuild Vanilla => new(ModLoader.Vanilla, "", true, "");
    public string Display => Loader == ModLoader.Vanilla ? "原版" : Version + (Stable ? "" : "  ·  测试版");
    public string DefaultId(string game) => Loader == ModLoader.Vanilla ? game : $"{game}-{Loader}-{Version}";
}

public sealed class LoaderCatalog(Network network)
{
    public static string Meta(ModLoader loader) => loader switch
    {
        ModLoader.Fabric => "https://meta.fabricmc.net/v2",
        ModLoader.Quilt => "https://meta.quiltmc.org/v3",
        _ => throw new ArgumentOutOfRangeException(nameof(loader))
    };

    private static bool Stable(string version) =>
        !Regex.IsMatch(version, "(?:alpha|beta|rc|pre|snapshot|experimental)", RegexOptions.IgnoreCase);

    public static LoaderBuild Create(ModLoader loader, string mc, string version, string hash = "", string branch = "")
    {
        if (loader == ModLoader.Vanilla) return LoaderBuild.Vanilla;
        var game = Uri.EscapeDataString(Paths.Name(mc));
        var build = Uri.EscapeDataString(Paths.Name(version));
        var coordinate = $"{game}-{build}" + (branch.Length == 0 ? "" : "-" + Uri.EscapeDataString(Paths.Name(branch)));
        string url = loader switch
        {
            ModLoader.Fabric or ModLoader.Quilt => $"{Meta(loader)}/versions/loader/{game}/{build}/profile/json",
            ModLoader.Forge => $"https://maven.minecraftforge.net/net/minecraftforge/forge/{coordinate}/forge-{coordinate}-installer.jar",
            ModLoader.NeoForge => $"https://maven.neoforged.net/releases/net/neoforged/neoforge/{build}/neoforge-{build}-installer.jar",
            _ => throw new ArgumentOutOfRangeException(nameof(loader))
        };
        return new(loader, version, Stable(version), url, hash);
    }

    public async Task<IReadOnlyList<LoaderBuild>> ListAsync(ModLoader loader, string game, CancellationToken ct)
    {
        var mc = Uri.EscapeDataString(Paths.Name(game));
        if (loader == ModLoader.Vanilla) return [LoaderBuild.Vanilla];
        if (loader is ModLoader.Fabric or ModLoader.Quilt)
        {
            var results = await network.JsonAsync($"{Meta(loader)}/versions/loader/{mc}", ct);
            return Sort(results.Items().Select(row =>
            {
                var item = row["loader"];
                var build = Create(loader, game, item.Need("version"));
                return build with { Stable = item?["stable"]?.GetValue<bool>() ?? build.Stable };
            }));
        }
        bool preferMirror = network.Source == DownloadSource.Bmcl;
        if (preferMirror)
        {
            try { return await BmclAsync(loader, game, ct); }
            catch (IOException) { /* Try the upstream Maven repository. */ }
        }
        try
        {
            string server = loader == ModLoader.Forge
                ? "https://maven.minecraftforge.net/net/minecraftforge/forge/maven-metadata.xml"
                : "https://maven.neoforged.net/releases/net/neoforged/neoforge/maven-metadata.xml";
            string prefix = loader == ModLoader.Forge ? game + "-" : NeoPrefix(game);
            if (prefix.Length == 0) return [];
            return await network.ReadAsync(server, text =>
            {
                var builds = XDocument.Parse(text).Descendants("version").Select(n => n.Value)
                    .Where(s => s.StartsWith(prefix, StringComparison.Ordinal))
                    .Select(s => Create(loader, game, loader == ModLoader.Forge ? s[prefix.Length..] : s));
                return Sort(builds);
            }, ct, allowMirror: false);
        }
        catch (Exception ex) when (ex is IOException or System.Xml.XmlException &&
                                    network.Source == DownloadSource.Automatic)
        {
            return await BmclAsync(loader, game, ct);
        }
    }

    internal static string NeoPrefix(string game)
    {
        var parts = game.Split('.');
        if (parts.Length < 2 || parts.Any(s => !int.TryParse(s, out _))) return "";
        if (parts[0] == "1")
        {
            if (Version.TryParse(game, out var mc) && mc < new Version(1, 20, 2)) return "";
            return $"{parts[1]}.{(parts.Length >= 3 ? parts[2] : "0")}.";
        }
        return game + (parts.Length == 2 ? ".0." : ".");
    }

    private async Task<IReadOnlyList<LoaderBuild>> BmclAsync(ModLoader loader, string game, CancellationToken ct)
    {
        string path = loader == ModLoader.Forge ? "forge/minecraft/" : "neoforge/list/";
        var data = await network.JsonAsync($"{Mirrors.Bmcl}/{path}{Uri.EscapeDataString(game)}", ct);
        var builds = new List<LoaderBuild>();
        foreach (var row in data.Items())
        {
            if (row.Str("mcversion") != game) continue;
            var installer = row["files"].Items().FirstOrDefault(f => f.Str("category") == "installer");
            if (loader == ModLoader.Forge && installer == null) continue;
            builds.Add(Create(loader, game, row.Need("version"), installer.Str("hash"), row.Str("branch")));
        }
        return Sort(builds);
    }

    private static IReadOnlyList<LoaderBuild> Sort(IEnumerable<LoaderBuild> results) =>
        results.DistinctBy(b => b.Version).OrderByDescending(b => b.Stable)
            .ThenByDescending(b => Version.TryParse(b.Version.Split('-', '+')[0], out var v) ? v : null)
            .ThenByDescending(b => b.Version, StringComparer.Ordinal).ToList();
}

public sealed class Installer(GameFolder folder, Network network, LauncherSettings settings)
{
    public async Task<VersionInfo> InstallAsync(RemoteVersion release, LoaderBuild build, string id, bool isolated,
        IProgress<WorkStatus>? progress, CancellationToken ct,
        Func<string, CancellationToken, Task>? addContent = null)
    {
        id = Paths.Name(id.Trim());
        if (id.StartsWith(".fsm-", StringComparison.OrdinalIgnoreCase) || id.Length > 100)
            throw new InvalidDataException("请使用不超过 100 个字符的普通版本名。");
        bool isBase = string.Equals(id, release.Id, StringComparison.OrdinalIgnoreCase);
        if (isBase && (build.Loader != ModLoader.Vanilla || addContent != null || id != release.Id))
            throw new InvalidDataException("该实例需要一个与原版不同的名称。");
        if (!isBase && Directory.Exists(folder.Version(id)))
            throw new IOException($"版本目录 {id} 已存在，请换一个名称。");
        Directory.CreateDirectory(folder.Cache);
        await using var installLock = new FileStream(Paths.Under(folder.Cache, "install.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        var files = new GameFiles(folder, network);
        var parent = await files.InstallVanillaAsync(release, isBase ? isolated : settings.IsolateNew, progress, ct);
        if (isBase) return parent;

        var profile = new InstanceSettings { Isolated = addContent != null || isolated };
        progress?.Report(new("配置加载器", build.Display));
        JsonObject child;
        if (build.Loader == ModLoader.Vanilla) child = new();
        else if (build.Loader is ModLoader.Fabric or ModLoader.Quilt)
        {
            child = (await network.JsonAsync(build.Url, ct)).AsObject();
            if (child.Str("inheritsFrom") != release.Id || string.IsNullOrWhiteSpace(child.Str("mainClass")))
                throw new InvalidDataException("加载器返回的版本配置不匹配。");
        }
        else
        {
            var java = await new JavaRuntime(folder, network).SelectAsync(parent, settings, profile, progress, ct);
            child = await new ForgeInstaller(folder, network).BuildAsync(parent, build, java, progress, ct);
        }
        child["id"] = id;
        child["inheritsFrom"] = release.Id;
        child["fsm3Loader"] = build.Loader.ToString();
        child["fsm3Build"] = build.Version;
        var info = VersionInfo.Resolve(folder, id, child);
        await network.BatchAsync(info.Libraries.Select(l => l.File), "安装加载器依赖", progress, ct);
        var staging = Paths.Under(folder.Versions, ".fsm-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            if (addContent != null) await addContent(staging, ct);
            ct.ThrowIfCancellationRequested();
            Data.Save(Paths.Under(staging, "FSM/profile.json"), profile);
            Data.Save(Paths.Under(staging, id + ".json"), child);
            Directory.Move(staging, folder.Version(id));
        }
        finally { if (Directory.Exists(staging)) Directory.Delete(staging, true); }
        return info;
    }
}
