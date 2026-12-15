using System.IO.Compression;
using System.Text.Json.Nodes;

namespace FSM3.Core;

public sealed record InstalledContent(string FileName, string Title, string Version, bool Enabled, long Bytes)
{
    public string Info => $"{(Enabled ? "已启用" : "已禁用")}  ·  {Bytes / 1048576.0:0.##} MB  ·  {FileName}";
}

public static partial class LocalContent
{
    public static string DirectoryFor(string game, ResourceType type) => Paths.Under(game, type switch
    {
        ResourceType.Mod => "mods", ResourceType.Resourcepack => "resourcepacks", ResourceType.Shader => "shaderpacks",
        ResourceType.Datapack when File.Exists(Paths.Under(game, "level.dat")) => "datapacks",
        ResourceType.Datapack => throw new InvalidDataException("请选择已有的世界存档。"),
        _ => throw new InvalidOperationException("请从整合包安装入口导入。")
    });

    public static void Validate(string name, ResourceType type)
    {
        string ext = Path.GetExtension(Paths.Name(name)).ToLowerInvariant();
        if (type switch
        {
            ResourceType.Mod => ext != ".jar",
            ResourceType.Modpack => ext is not (".mrpack" or ".zip"),
            _ => ext != ".zip"
        }) throw new InvalidDataException($"该文件类型不适用于所选资源：{name}");
    }

    public static IReadOnlyList<InstalledContent> Scan(string game, ResourceType type, CancellationToken ct = default)
    {
        string dir = DirectoryFor(game, type);
        if (!Directory.Exists(dir)) return [];
        var results = new List<InstalledContent>();
        foreach (var file in new DirectoryInfo(dir).EnumerateFiles().OrderBy(f => f.Name))
        {
            ct.ThrowIfCancellationRequested();
            if ((file.Attributes & FileAttributes.ReparsePoint) != 0) continue;
            bool enabled = !file.Name.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase);
            string name = enabled ? file.Name : file.Name[..^9];
            try { Validate(name, type); }
            catch (InvalidDataException) { continue; }
            string title = Path.GetFileNameWithoutExtension(name), version = "";
            if (type == ResourceType.Mod)
            {
                try
                {
                    using var archive = ZipFile.OpenRead(file.FullName);
                    var json = archive.GetEntry("fabric.mod.json") ?? archive.GetEntry("quilt.mod.json");
                    if (json is { Length: < 1048576 })
                    {
                        using var stream = json.Open();
                        var metadata = JsonNode.Parse(stream);
                        var quilt = metadata?["quilt_loader"];
                        title = metadata.Str("name", quilt?["metadata"].Str("name") ?? title);
                        version = metadata.Str("version", quilt.Str("version"));
                    }
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException
                    or InvalidOperationException or UnauthorizedAccessException) { /* A damaged mod can still be disabled. */ }
            }
            results.Add(new(file.Name, title, version, enabled, file.Length));
        }
        return results;
    }

    public static string ArchiveVersion(GameFolder folder, string id)
    {
        if (!File.Exists(folder.Json(id))) throw new IOException("未找到该版本。");
        foreach (var other in folder.Installed().Where(other => other != id))
        {
            JsonObject data;
            try { data = Data.ReadObject(folder.Json(other)); }
            catch (Exception ex) when (ex is InvalidDataException or System.Text.Json.JsonException or InvalidOperationException)
            { continue; }
            if (string.Equals(data.Str("inheritsFrom"), id, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(data.Str("jar"), id, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"{other} 依赖此版本，请先移走子版本。");
        }
        string backup = Paths.Under(folder.LocalCache, "removed/" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff"));
        Directory.CreateDirectory(backup);
        var destination = Paths.Under(backup, Paths.Name(id));
        Directory.Move(folder.Version(id), destination);
        return destination;
    }

    public static void RestoreVersion(GameFolder folder, string backup)
    {
        var dir = new DirectoryInfo(backup);
        string source = Paths.Under(folder.LocalCache, $"removed/{Paths.Name(dir.Parent!.Name)}/{Paths.Name(dir.Name)}");
        if (!string.Equals(source, dir.FullName, StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(Paths.Under(source, dir.Name + ".json"))) throw new InvalidDataException("无效的版本备份。");
        Directory.CreateDirectory(folder.Versions);
        Directory.Move(source, folder.Version(dir.Name));
    }

    public static IEnumerable<string> Worlds(string game)
    {
        string saves = Paths.Under(game, "saves");
        if (!Directory.Exists(saves)) return [];
        return new DirectoryInfo(saves).EnumerateDirectories().Where(d =>
            (d.Attributes & FileAttributes.ReparsePoint) == 0 && File.Exists(Path.Combine(d.FullName, "level.dat")))
            .OrderByDescending(d => d.LastWriteTimeUtc).Select(d => d.Name);
    }

    public static async Task<string> BackupWorldAsync(string game, string name, IProgress<WorkStatus>? progress, CancellationToken ct)
    {
        string source = Paths.Under(game, "saves/" + Paths.Name(name));
        if (!File.Exists(Paths.Under(source, "level.dat"))) throw new InvalidDataException("找不到存档 level.dat。");
        string dir = Paths.Under(game, "backups");
        Directory.CreateDirectory(dir);
        string file = Paths.Under(dir, $"{DateTime.Now:yyyy-MM-dd_HH-mm-ss}-{name}.zip");
        string temp = file + ".partial-" + Guid.NewGuid().ToString("N");
        try
        {
            var entries = Directory.EnumerateFiles(source, "*", new EnumerationOptions
            {
                RecurseSubdirectories = true, IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint
            }).Where(path => Path.GetFileName(path) != "session.lock").ToList();
            using (var archive = ZipFile.Open(temp, ZipArchiveMode.Create))
            {
                for (int i = 0; i < entries.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var entry = archive.CreateEntry(Path.GetRelativePath(source, entries[i]).Replace('\\', '/'), CompressionLevel.Fastest);
                    await using var output = entry.Open();
                    await using var input = File.OpenRead(entries[i]);
                    await input.CopyToAsync(output, ct);
                    if (i % 20 == 0 || i + 1 == entries.Count)
                        progress?.Report(new("备份存档", name, i + 1, entries.Count));
                }
            }
            File.Move(temp, file, false);
            return file;
        }
        finally { File.Delete(temp); }
    }

    public static async Task RestoreWorldAsync(string game, string archivePath, string name, CancellationToken ct)
    {
        string target = Paths.Under(game, "saves/" + Paths.Name(name));
        if (Directory.Exists(target)) throw new IOException("该存档已存在，请另取名称。");
        string staging = Paths.Under(game, "saves/.fsm-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            using var archive = ZipFile.OpenRead(archivePath);
            var top = archive.Entries.FirstOrDefault(e => e.FullName == "level.dat") ??
                archive.Entries.FirstOrDefault(e => e.FullName.EndsWith("/level.dat", StringComparison.Ordinal)
                    && e.FullName.Count(c => c == '/') == 1) ?? throw new InvalidDataException("压缩包缺少存档 level.dat。");
            string prefix = top.FullName[..^"level.dat".Length];
            await ExtractAsync(archive, staging, prefix, false, ct);
            Directory.Move(staging, target);
        }
        finally { if (Directory.Exists(staging)) Directory.Delete(staging, true); }
    }

    internal static async Task ExtractAsync(ZipArchive zip, string root, string prefix, bool pack, CancellationToken ct)
    {
        long total = 0;
        if (zip.Entries.Count > 200000) throw new InvalidDataException("包内文件过多。");
        foreach (var entry in zip.Entries)
        {
            if (!entry.FullName.StartsWith(prefix, StringComparison.Ordinal) || entry.Name.Length == 0) continue;
            ct.ThrowIfCancellationRequested();
            string relative = entry.FullName[prefix.Length..].Replace('\\', '/');
            string path = Paths.Under(root, relative);
            if (pack) Packs.ValidatePath(relative);
            if (entry.Length > 4L * 1024 * 1024 * 1024 || (total += entry.Length) > 32L * 1024 * 1024 * 1024)
                throw new InvalidDataException("压缩包展开后体积过大。");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await using var input = entry.Open();
            await using var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
            await input.CopyToAsync(output, ct);
        }
    }
}
