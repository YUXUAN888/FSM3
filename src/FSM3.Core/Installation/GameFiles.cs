using System.IO.Compression;
using System.Text.Json.Nodes;

namespace FSM3.Core;

public sealed partial class GameFiles(GameFolder folder, Network network)
{
    public static string LogConfig(GameFolder folder, JsonNode logging) =>
        Paths.Under(folder.Assets, "log_configs/" + Paths.Name(logging["file"].Need("id")));

    public IEnumerable<Transfer> Required(VersionInfo version)
    {
        if (version.Client != null) yield return Transfer.From(version.Client, folder.Jar(version.JarId));
        else yield return new("", folder.Jar(version.JarId));
        foreach (var lib in version.Libraries) yield return lib.File;
        if (version.Logging?["file"] is { } config)
            yield return Transfer.From(config, LogConfig(folder, version.Logging));
        if (version.AssetIndex is { } index) yield return Transfer.From(index, AssetIndexPath(version));
    }

    public async Task RepairAsync(string id, LauncherSettings settings, IProgress<WorkStatus>? progress, CancellationToken ct)
    {
        var info = VersionInfo.Resolve(folder, id);
        var profile = InstanceSettings.Read(folder, id);
        if (folder.IsImported(id))
        {
            await PrepareImportedAsync(LaunchFiles.Original(folder, info), profile.Isolated, true, true, progress, ct);
            return;
        }
        var child = info.Layers[^1];
        if (child.Str("fsm3InstallerUrl").Length > 0 && info.Loader is ModLoader.Forge or ModLoader.NeoForge)
        {
            var extra = child["fsm3ExtraLibraries"].Items().SelectMany(entry => Library.Resolve(entry, folder))
                .Select(l => l.File).Where(f => f.Url.Length > 0);
            await network.BatchAsync(extra, "核对加载器依赖", progress, ct);
            bool regenerate = false;
            foreach (var entry in child["fsm3Generated"].Items())
            {
                var generated = new Transfer("", Paths.Under(folder.Libraries, entry.Need("path")), entry.Need("sha1"));
                if (!await generated.ValidAsync(true, ct)) regenerate = true;
            }
            if (regenerate)
            {
                var parent = VersionInfo.Resolve(folder, info.BaseId);
                await PrepareAsync(parent, profile.Isolated, progress, ct);
                var java = await new JavaRuntime(folder, network).SelectAsync(parent, settings, profile, progress, ct);
                var build = LoaderCatalog.Create(info.Loader, info.BaseId, child.Need("fsm3Build"), child.Need("fsm3InstallerSha1"));
                if (build.Url != child.Need("fsm3InstallerUrl")) throw new InvalidDataException("安装器来源发生变化，请重新安装加载器。");
                var repaired = await new ForgeInstaller(folder, network).BuildAsync(parent, build, java, progress, ct);
                child["fsm3Generated"] = repaired["fsm3Generated"]?.DeepClone();
                Data.Save(folder.Json(id), child);
                info = VersionInfo.Resolve(folder, id);
            }
        }
        await PrepareAsync(info, profile.Isolated, progress, ct);
    }

    public string AssetIndexPath(VersionInfo version) =>
        Paths.Under(folder.Assets, $"indexes/{Paths.Name(version.AssetsId)}.json");

    public async Task PrepareAsync(VersionInfo version, bool isolated, IProgress<WorkStatus>? progress, CancellationToken ct,
        bool verify = true)
    {
        await network.BatchAsync(Required(version), "游戏本体与依赖库", progress, ct, verify);
        if (version.AssetIndex == null && !File.Exists(AssetIndexPath(version))) return;
        var assets = ReadAssets(Data.ReadObject(AssetIndexPath(version)), version, isolated, ct);
        await network.BatchAsync(assets.Jobs, "声音、语言与游戏资源", progress, ct, verify);
        await CopyAssetsAsync(assets.Copies, progress, ct, verify);
    }

    private (List<Transfer> Jobs, List<(Transfer source, string destination)> Copies) ReadAssets(
        JsonObject index, VersionInfo version, bool isolated, CancellationToken ct)
    {
        var objects = index["objects"]?.AsObject() ?? throw new InvalidDataException("资源索引缺少 objects。");
        bool virtualAssets = index["virtual"]?.GetValue<bool>() == true;
        bool map = index["map_to_resources"]?.GetValue<bool>() == true;
        string game = folder.Game(version.Id, isolated);
        var jobs = new List<Transfer>(objects.Count);
        var copies = new List<(Transfer source, string destination)>();
        foreach (var (relative, value) in objects)
        {
            ct.ThrowIfCancellationRequested();
            string hash = value.Need("hash");
            if (hash.Length != 40 || !hash.All(Uri.IsHexDigit)) throw new InvalidDataException("资源哈希值无效。");
            var key = hash[..2] + "/" + hash;
            var item = new Transfer("https://resources.download.minecraft.net/" + key,
                Paths.Under(folder.Assets, "objects/" + key), hash, value.Num("size"));
            jobs.Add(item);
            if (virtualAssets) copies.Add((item, Paths.Under(folder.Assets, $"virtual/{Paths.Name(version.AssetsId)}/{relative}")));
            if (map) copies.Add((item, Paths.Under(game, "resources/" + relative)));
        }
        return (jobs, copies);
    }

    private static async Task CopyAssetsAsync(List<(Transfer source, string destination)> copies,
        IProgress<WorkStatus>? progress, CancellationToken ct, bool verify)
    {
        if (copies.Count == 0) return;
        int completed = 0;
        progress?.Report(new("整理旧版资源", "", 0, copies.Count));
        foreach (var (source, destination) in copies)
        {
            ct.ThrowIfCancellationRequested();
            var copy = source with { FileName = destination };
            if (!await copy.ValidAsync(verify, ct))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(source.FileName, destination, true);
            }
            if (++completed % 50 == 0 || completed == copies.Count)
                progress?.Report(new("整理旧版资源", Path.GetFileName(destination), completed, copies.Count));
        }
    }

    public static void ExtractNatives(VersionInfo version, string destination, CancellationToken ct)
    {
        Directory.CreateDirectory(destination);
        Directory.CreateDirectory(Paths.Under(destination, "java"));
        foreach (var lib in version.Libraries.Where(l => l.Native))
        {
            using var jar = ZipFile.OpenRead(lib.File.FileName);
            foreach (var entry in jar.Entries)
            {
                ct.ThrowIfCancellationRequested();
                if (entry.Name.Length == 0 || entry.FullName.StartsWith("META-INF/", StringComparison.OrdinalIgnoreCase) ||
                    (lib.Exclude?.Any(prefix => entry.FullName.StartsWith(prefix, StringComparison.Ordinal)) ?? false)) continue;
                string path = Paths.Under(destination, entry.FullName);
                if (entry.Length > 128 * 1024 * 1024) throw new InvalidDataException("原生库文件尺寸异常。");
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                entry.ExtractToFile(path, true);
            }
        }
    }

    public async Task<VersionInfo> InstallVanillaAsync(RemoteVersion release, bool isolated,
        IProgress<WorkStatus>? progress, CancellationToken ct)
    {
        string id = Paths.Name(release.Id);
        string versionFile = folder.Json(id);
        if (File.Exists(versionFile))
        {
            var existing = VersionInfo.Resolve(folder, id);
            if (existing.Loader != ModLoader.Vanilla || existing.BaseId != id || existing.Layers.Count != 1)
                throw new InvalidDataException($"版本目录 {id} 已被其他实例占用。请切换游戏目录。");
            await PrepareAsync(existing, InstanceSettings.Read(folder, id).Isolated, progress, ct);
            return existing;
        }
        progress?.Report(new("读取版本清单", id));
        var metadata = await new VersionCatalog(folder, network).MetadataAsync(release, ct);
        var info = VersionInfo.Resolve(folder, id, metadata);
        await PrepareAsync(info, isolated, progress, ct);
        ct.ThrowIfCancellationRequested();
        if (!File.Exists(folder.Profile(id)))
            new InstanceSettings { Isolated = isolated }.Save(folder, id);
        // The version only appears in the UI after every file is ready.
        var verified = Paths.Under(folder.Cache, "manifests/" + Paths.Name(release.Sha1) + ".json");
        File.Copy(verified, versionFile, false);
        return info;
    }
}
