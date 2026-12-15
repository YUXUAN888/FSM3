namespace FSM3.Core;

public sealed record ResourceMatch(InstalledContent Local, string Hash, ResourceFile Current, IReadOnlyList<ResourceFile> Versions);

public sealed class ResourceUpdates(Network network)
{
    public async Task<ResourceMatch> LookupAsync(string game, InstalledContent local, ResourceFilter filter, CancellationToken ct)
    {
        if (filter.Provider != Provider.Modrinth || filter.Type is ResourceType.Modpack or ResourceType.Datapack)
            throw new InvalidDataException("此文件不能在线切换版本。");
        string path = Paths.Under(LocalContent.DirectoryFor(game, filter.Type), Paths.Name(local.FileName));
        string hash = await Data.DigestAsync(path, 40, ct);
        var json = await network.JsonAsync($"https://api.modrinth.com/v2/version_file/{hash}?algorithm=sha1", ct);
        var current = ResourceCatalog.ModrinthFile(json);
        if (!json["files"].Items().Any(f => string.Equals(f["hashes"].Str("sha1"), hash, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("在线项目与本地文件不匹配。");
        var versions = await new ResourceCatalog(network).FilesAsync(current.ProjectId, filter, ct);
        return new(local, hash, current, versions.Where(v => v.Id != current.Id && v.ProjectId == current.ProjectId).ToArray());
    }

    public async Task<string> ReplaceAsync(string game, ResourceType type, ResourceMatch match, ResourceFile selected,
        IProgress<WorkStatus>? progress, CancellationToken ct)
    {
        if (!match.Versions.Contains(selected) || match.Current.ProjectId != selected.ProjectId)
            throw new InvalidDataException("请选择同一项目的兼容版本。");
        string directory = LocalContent.DirectoryFor(game, type);
        string source = Paths.Under(directory, Paths.Name(match.Local.FileName));
        LocalContent.Validate(selected.FileName, type);
        string target = Paths.Under(directory, selected.FileName + (match.Local.Enabled ? "" : ".disabled"));
        string opposite = Paths.Under(directory, selected.FileName + (match.Local.Enabled ? ".disabled" : ""));
        bool same = string.Equals(source, target, StringComparison.OrdinalIgnoreCase);
        if (!same && File.Exists(target) || File.Exists(opposite)) throw new IOException("目标版本已存在，请检查启用和禁用的文件。");
        string folder = Paths.Under(game, ".fsm3/content-backups/" + Guid.NewGuid().ToString("N"));
        string backup = Paths.Under(folder, match.Local.FileName);
        string staging = Paths.Under(folder, "download");
        try
        {
            var transfer = selected.ToTransfer(staging);
            await network.BatchAsync([transfer], "下载并校验新版本", progress, ct, replace: false);
            if (!string.Equals(await Data.DigestAsync(source, 40, ct), match.Hash, StringComparison.OrdinalIgnoreCase))
                throw new IOException("本地文件在检查后发生了变化，已取消替换。");
            ct.ThrowIfCancellationRequested();
            if (same) File.Replace(transfer.FileName, source, backup);
            else
            {
                File.Move(source, backup);
                try { File.Move(transfer.FileName, target); }
                catch { File.Move(backup, source); throw; }
            }
            return backup;
        }
        finally
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, true);
            if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
        }
    }
}
