using System.Text.Json.Nodes;

namespace FSM3.Core;

/// <summary>Resolved paths for this run only. Game files and saves keep their original locations.</summary>
public sealed record LaunchFiles(VersionInfo Version, string Client, string Libraries, string Assets, string? LogConfig)
{
    public static LaunchFiles Original(GameFolder folder, VersionInfo version) =>
        new(version, folder.Jar(version.JarId), folder.Libraries, folder.Assets, null);
}

public sealed partial class GameFiles
{
    public async Task<LaunchFiles> PrepareLaunchAsync(VersionInfo info, bool isolated, bool repair,
        IProgress<WorkStatus>? progress, CancellationToken ct)
    {
        var result = LaunchFiles.Original(folder, info);
        if (folder.IsImported(info.Id))
            return await PrepareImportedAsync(result, isolated, repair, false, progress, ct);
        if (repair) await PrepareAsync(info, isolated, progress, ct, verify: false);
        return result;
    }

    // A full, explicit repair may find a file with the expected length but incorrect contents.
    // Remember just those failures until the source changes, avoiding rehashing every asset at launch.
    private sealed class ImportCheck
    {
        private readonly string root, file;
        private readonly JsonObject rejected = new();
        public bool Verify { get; }

        public ImportCheck(string root, string directory, bool verify)
        {
            this.root = root;
            file = Paths.Under(directory, "failed-checks.json");
            Verify = verify;
            if (verify || !File.Exists(file)) return;
            try { rejected = Data.ReadObject(file); }
            catch (Exception ex) when (UserFile.StorageError(ex) ||
                ex is System.Text.Json.JsonException or InvalidOperationException or InvalidDataException) { }
        }

        public async Task<bool> ReadyAsync(Transfer item, CancellationToken ct, bool preserveCustom = false)
        {
            ct.ThrowIfCancellationRequested();
            if (!Verify && rejected.Count != 0 &&
                rejected.Str(Path.GetRelativePath(root, item.FileName)) == Stamp(item)) return false;
            if (preserveCustom && (!Verify || item.Hash.Length == 0 || item.Url.Length == 0))
                return new FileInfo(item.FileName) is { Exists: true, Length: > 0 };
            if (await item.ValidAsync(Verify, ct)) return true;
            if (Verify && File.Exists(item.FileName))
                rejected[Path.GetRelativePath(root, item.FileName)] = Stamp(item);
            return false;
        }

        private static string Stamp(Transfer job) =>
            $"{File.GetLastWriteTimeUtc(job.FileName).Ticks}/{job.Hash}/{job.Size}";

        public void Save()
        {
            if (Verify && (rejected.Count != 0 || File.Exists(file))) Data.Save(file, rejected);
        }
    }

    private static Transfer OptionalTransfer(JsonNode? node, string path) => new(node.Str("url"), path,
        node.Str("sha512", node.Str("sha256", node.Str("sha1"))), node.Num("size"));

    private async Task<LaunchFiles> PrepareImportedAsync(LaunchFiles result, bool isolated, bool download,
        bool verify, IProgress<WorkStatus>? progress, CancellationToken ct)
    {
        var info = result.Version;
        string cache = Paths.Under(folder.Cache, "launch");
        if (!download && !Directory.Exists(cache)) return result;
        string instance = Paths.Under(cache, LauncherStorage.Key(info.Id));
        var check = new ImportCheck(folder.Root, instance, verify);
        progress?.Report(new("检查已有版本", info.Id));

        // A locally renamed or customized client takes precedence over the vanilla download metadata.
        async Task<string?> AlternativeAsync(Transfer job, string relative)
        {
            if (await check.ReadyAsync(job, ct, preserveCustom: true)) return null;
            var local = job with { FileName = Paths.Under(instance, relative) };
            if (download) await network.FetchAsync(local, ct);
            else if (!await local.ValidAsync(false, ct)) return null;
            return local.FileName;
        }

        var client = OptionalTransfer(info.Client, result.Client);
        var alternate = await AlternativeAsync(client, Paths.Name(info.JarId) + ".jar");
        if (alternate != null) result = result with { Client = alternate };
        if (info.Logging?["file"] is { } log)
        {
            var logJob = OptionalTransfer(log, LogConfig(folder, info.Logging));
            result = result with { LogConfig = await AlternativeAsync(logJob, "log_configs/" + Paths.Name(log.Need("id"))) };
        }

        // Both the classpath and Forge's library_directory must refer to the same complete tree.
        var libraries = info.Libraries.Select(l => l.File).ToList();
        if (!await CompleteAsync(libraries, check, ct))
        {
            string root = Paths.Under(instance, "libraries"), source = folder.Libraries;
            var mapped = info.Libraries.Select(lib => lib with { File = Relocate(lib.File, source, root) }).ToArray();
            if (download) await MirrorAsync(libraries, source, root, "补齐启动依赖", check, progress, ct);
            if (download || await CompleteAsync(mapped.Select(lib => lib.File), null, ct))
                result = result with { Libraries = root, Version = info with { Libraries = mapped } };
        }

        string assets = await ImportedAssetsAsync(info, isolated, download, cache, check, progress, ct);
        check.Save();
        return result with { Assets = assets };
    }

    private async Task<string> ImportedAssetsAsync(VersionInfo info, bool isolated, bool download,
        string cache, ImportCheck check, IProgress<WorkStatus>? progress, CancellationToken ct)
    {
        string original = AssetIndexPath(info);
        if (info.AssetIndex == null && !File.Exists(original)) return folder.Assets;
        var indexJob = OptionalTransfer(info.AssetIndex, original);
        string local = Paths.Under(cache, "assets");
        var localIndex = Relocate(indexJob, folder.Assets, local);
        bool indexReady = await check.ReadyAsync(indexJob, ct, preserveCustom: indexJob.Url.Length == 0);
        if (!indexReady)
        {
            if (download) await network.FetchAsync(localIndex, ct);
            else if (!await localIndex.ValidAsync(false, ct)) return folder.Assets;
        }

        JsonObject index;
        try { index = Data.ReadObject(indexReady ? original : localIndex.FileName); }
        catch (Exception ex) when (indexReady && indexJob.Url.Length > 0 &&
            ex is System.Text.Json.JsonException or InvalidOperationException or InvalidDataException)
        {
            if (download) await network.FetchAsync(localIndex, ct);
            else if (!await localIndex.ValidAsync(false, ct)) return folder.Assets;
            index = Data.ReadObject(localIndex.FileName);
            indexReady = false;
        }

        var assets = ReadAssets(index, info, isolated, ct);
        // Legacy map_to_resources destinations are inside the game directory, outside assets_root.
        var copies = assets.Copies.Where(pair => IsUnder(pair.destination, folder.Assets)).ToList();
        if (indexReady && await CompleteAsync(assets.Jobs, check, ct) &&
            await CompleteAsync(copies.Select(x => x.source with { FileName = x.destination }), check, ct))
            return folder.Assets;
        if (!download)
            return File.Exists(localIndex.FileName) &&
                await CompleteAsync(assets.Jobs.Select(j => Relocate(j, folder.Assets, local)), null, ct)
                ? local : folder.Assets;

        // Minecraft accepts only one assets_root. Reuse valid objects, downloading only missing ones.
        if (indexReady) await MirrorAsync([indexJob], folder.Assets, local, "准备资源索引", check, progress, ct);
        await MirrorAsync(assets.Jobs, folder.Assets, local, "补齐游戏资源", check, progress, ct);
        var virtualFiles = copies.Select(pair => (Relocate(pair.source, folder.Assets, local),
            Paths.Under(local, Path.GetRelativePath(folder.Assets, pair.destination)))).ToList();
        await CopyAssetsAsync(virtualFiles, progress, ct, check.Verify);
        return local;
    }

    private static bool IsUnder(string path, string root) =>
        path.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static Transfer Relocate(Transfer job, string source, string target) =>
        job with { FileName = Paths.Under(target, Path.GetRelativePath(source, job.FileName)) };

    private static async Task<bool> CompleteAsync(IEnumerable<Transfer> files, ImportCheck? check, CancellationToken ct)
    {
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            bool ready = check == null ? await file.ValidAsync(false, ct) : await check.ReadyAsync(file, ct);
            if (!ready) return false;
        }
        return true;
    }

    private async Task MirrorAsync(IEnumerable<Transfer> files, string source, string target, string stage,
        ImportCheck check, IProgress<WorkStatus>? progress, CancellationToken ct)
    {
        var unique = files.DistinctBy(file => file.FileName, StringComparer.OrdinalIgnoreCase).ToList();
        var missing = new List<Transfer>();
        for (int i = 0; i < unique.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var original = unique[i];
            var copy = Relocate(original, source, target);
            if (i % 100 == 0) progress?.Report(new(stage, Path.GetFileName(original.FileName), i, unique.Count));
            bool available = await check.ReadyAsync(original, ct);
            if (await copy.ValidAsync(check.Verify, ct) &&
                (!available || original.Hash.Length != 0 ||
                 (new FileInfo(original.FileName).Length == new FileInfo(copy.FileName).Length &&
                  File.GetLastWriteTimeUtc(original.FileName) <= File.GetLastWriteTimeUtc(copy.FileName)))) continue;
            if (!available) { missing.Add(copy); continue; }
            Directory.CreateDirectory(Path.GetDirectoryName(copy.FileName)!);
            string temp = copy.FileName + ".partial-" + Guid.NewGuid().ToString("N");
            try
            {
                await using (var input = new FileStream(original.FileName, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
                await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
                    await input.CopyToAsync(output, ct);
                if (!await (copy with { FileName = temp }).ValidAsync(check.Verify, ct))
                    throw new IOException($"复制时文件内容发生变化，请重试。{original.FileName}");
                await StorageFailure.PublishAsync(temp, copy.FileName, true, ct);
            }
            finally { StorageFailure.DeleteTemporary(temp); }
        }
        if (missing.Count != 0) await network.BatchAsync(missing, stage, progress, ct);
    }
}
