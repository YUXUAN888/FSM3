using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FSM3.Core;

public sealed record ExportOptions(bool Mods = true, bool ResourcePacks = true, bool Shaders = true, bool Configuration = false);

public static class InstanceExport
{
    private static Dictionary<string, string> Dependencies(VersionInfo version)
    {
        var result = new Dictionary<string, string> { ["minecraft"] = version.BaseId };
        if (version.Loader == ModLoader.Vanilla) return result;
        var (key, coordinate) = version.Loader switch
        {
            ModLoader.Fabric => ("fabric-loader", "net.fabricmc:fabric-loader:"),
            ModLoader.Quilt => ("quilt-loader", "org.quiltmc:quilt-loader:"),
            ModLoader.Forge => ("forge", "net.minecraftforge:forge:"),
            ModLoader.NeoForge => ("neoforge", "net.neoforged:neoforge:"),
            _ => throw new InvalidDataException("无法识别该版本的加载器。")
        };
        string? build = version.Layers.Select(v => v.Str("fsm3Build")).LastOrDefault(s => s.Length > 0);
        build ??= version.Layers.SelectMany(v => v["libraries"].Items()).Select(v => v.Str("name"))
            .LastOrDefault(name => name.StartsWith(coordinate, StringComparison.Ordinal))?.Split(':')[2];
        if (string.IsNullOrWhiteSpace(build)) throw new InvalidDataException("未找到加载器版本号，无法生成整合包。");
        if (version.Loader == ModLoader.Forge && build.StartsWith(version.BaseId + "-", StringComparison.Ordinal))
            build = build[(version.BaseId.Length + 1)..];
        result[key] = Paths.Name(build);
        return result;
    }

    private static IEnumerable<string> Files(string game, ExportOptions options)
    {
        foreach (var (included, folder, extension) in new[] { (options.Mods, "mods", ".jar"),
            (options.ResourcePacks, "resourcepacks", ".zip"), (options.Shaders, "shaderpacks", ".zip"),
            (options.Configuration, "config", "") })
        {
            if (!included) continue;
            string source = Paths.Under(game, folder);
            if (!Directory.Exists(source)) continue;
            foreach (var path in Directory.EnumerateFiles(source, "*", new EnumerationOptions
            {
                RecurseSubdirectories = folder == "config", AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System |
                    FileAttributes.Hidden, IgnoreInaccessible = false, MaxRecursionDepth = 20
            }))
            {
                var ext = Path.GetExtension(path).ToLowerInvariant();
                if (folder == "config")
                {
                    if (ext is not (".json" or ".json5" or ".toml" or ".properties" or ".cfg" or ".yaml" or ".yml")) continue;
                    if (new[] { "token", "secret", "account", "password", "apikey", "credential", "auth" }
                        .Any(word => Path.GetRelativePath(source, path).Contains(word, StringComparison.OrdinalIgnoreCase))) continue;
                }
                else if (ext != extension) continue;
                string relative = Path.GetRelativePath(game, path).Replace('\\', '/');
                Packs.ValidatePath(relative);
                yield return relative;
            }
        }
    }

    public static async Task<int> WriteAsync(GameFolder folder, string id, string output, ExportOptions options,
        IProgress<WorkStatus>? progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var version = VersionInfo.Resolve(folder, id);
        var dependencies = Dependencies(version);
        string game = folder.Game(id, InstanceSettings.Read(folder, id).Isolated);
        if (!output.EndsWith(".mrpack", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("请选择 .mrpack 文件。");
        if (File.Exists(output)) throw new IOException("所选文件已存在，请使用新文件名。");
        var files = Files(game, options).Order(StringComparer.Ordinal).ToList();
        if (files.Count > 199999) throw new InvalidDataException("文件数量超出整合包限制。");
        string temp = output + ".partial-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var zip = ZipFile.Open(temp, ZipArchiveMode.Create))
            {
                var index = new
                {
                    formatVersion = 1, game = "minecraft", versionId = DateTime.UtcNow.ToString("yyyyMMddHHmmss"),
                    name = id, dependencies, files = Array.Empty<object>()
                };
                await using (var stream = zip.CreateEntry("modrinth.index.json").Open())
                    await JsonSerializer.SerializeAsync(stream, index, Data.Options, ct);
                long size = 0;
                for (int i = 0; i < files.Count; ++i)
                {
                    ct.ThrowIfCancellationRequested();
                    string relative = files[i];
                    await using var input = File.OpenRead(Paths.Under(game, relative));
                    if (input.Length > 4L << 30 || (size += input.Length) > 32L << 30)
                        throw new InvalidDataException("整合包超过导入体积上限。");
                    var level = relative.StartsWith("config/", StringComparison.Ordinal) ? CompressionLevel.Fastest : CompressionLevel.NoCompression;
                    await using var stream = zip.CreateEntry("overrides/" + relative, level).Open();
                    await input.CopyToAsync(stream, ct);
                    progress?.Report(new("导出整合包", relative, i + 1, files.Count));
                }
            }
            var pack = Packs.Inspect(temp);
            if (pack.Game != version.BaseId || pack.Loader != version.Loader) throw new InvalidDataException("生成的清单与当前版本不匹配。");
            ct.ThrowIfCancellationRequested();
            File.Move(temp, output);
            return files.Count;
        }
        finally { File.Delete(temp); }
    }
}
