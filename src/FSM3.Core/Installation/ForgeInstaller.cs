using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace FSM3.Core;

/// <summary>Interprets the client side of Forge/NeoForge install_profile.json. No launcher_profiles.json edits.</summary>
internal sealed class ForgeInstaller(GameFolder folder, Network network)
{
    private string LibraryFile(string coordinate) => Paths.Under(folder.Libraries, Maven.Parse(coordinate).Relative);

    private static string ReadText(ZipArchive zip, string name)
    {
        var entry = zip.GetEntry(name.TrimStart('/')) ?? throw new InvalidDataException($"安装包缺少 {name}。");
        if (entry.Length > 8 * 1024 * 1024) throw new InvalidDataException("安装器配置过大。");
        using var reader = new StreamReader(entry.Open());
        return reader.ReadToEnd();
    }

    private static void Extract(ZipArchive zip, string name, string dest)
    {
        var entry = zip.GetEntry(name.TrimStart('/')) ?? throw new InvalidDataException($"安装包中找不到 {name}。");
        if (entry.Length > 512L * 1024 * 1024) throw new InvalidDataException("安装文件尺寸异常。");
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        string temp = dest + ".partial-" + Guid.NewGuid().ToString("N");
        try
        {
            entry.ExtractToFile(temp);
            File.Move(temp, dest, true);
        }
        finally { File.Delete(temp); }
    }

    public async Task<JsonObject> BuildAsync(VersionInfo parent, LoaderBuild build, JavaInstallation java,
        IProgress<WorkStatus>? progress, CancellationToken ct)
    {
        var source = Paths.Https(build.Url);
        if (source.Host is not ("maven.minecraftforge.net" or "maven.neoforged.net"))
            throw new InvalidDataException("未知的加载器安装源。");
        string installer = Paths.Under(folder.Cache, "installers/" + Paths.Name(Path.GetFileName(source.LocalPath)));
        string hash = build.Hash;
        progress?.Report(new($"获取 {build.Loader} 安装包", build.Version));
        if (hash.Length == 0)
        {
            try
            {
                hash = await network.ReadAsync(build.Url + ".sha1", text =>
                {
                    var match = Regex.Match(text, @"\b[0-9a-fA-F]{40}\b");
                    return match.Success ? match.Value : throw new InvalidDataException("加载器校验信息错误。");
                }, ct, allowMirror: false);
            }
            catch (IOException) when (network.Source != DownloadSource.Official)
            {
                // The BMCL Maven mirror can serve a jar without serving its .sha1 sidecar.
                // Resolve the checksum independently, matching the entire canonical Maven URL.
                string component = build.Loader == ModLoader.NeoForge ? "net.neoforged" : "net.minecraftforge";
                string metadataId = build.Loader == ModLoader.NeoForge ? build.Version : parent.BaseId + "-" + build.Version;
                var meta = await network.JsonAsync($"https://meta.prismlauncher.org/v1/{component}/{Uri.EscapeDataString(metadataId)}.json", ct);
                var artifact = meta["mavenFiles"].Items().Concat(meta["libraries"].Items())
                    .Select(entry => entry["downloads"]?["artifact"]).FirstOrDefault(a => a.Str("url") == build.Url);
                hash = artifact.Need("sha1");
            }
        }
        await network.BatchAsync([new(build.Url, installer, hash)], $"下载 {build.Loader}", progress, ct);
        using var zip = ZipFile.OpenRead(installer);
        var profile = Data.Parse(ReadText(zip, "install_profile.json")).AsObject();
        if (profile["versionInfo"] is JsonObject legacy)
        {
            var install = profile["install"] ?? throw new InvalidDataException("旧版 Forge 安装信息不完整。");
            if (install.Str("minecraft", parent.BaseId) != parent.BaseId) throw new InvalidDataException("Forge 游戏版本不匹配。");
            string coordinate = install.Need("path");
            Extract(zip, install.Need("filePath"), LibraryFile(coordinate));
            foreach (var lib in legacy["libraries"].Items().Where(l => l.Str("name") == coordinate))
                lib["url"] = "";
            return legacy;
        }
        if (profile.Str("minecraft") != parent.BaseId) throw new InvalidDataException("安装包与所选原版不匹配。");
        var version = Data.Parse(ReadText(zip, profile.Str("json", "/version.json"))).AsObject();
        string temp = Paths.Under(folder.Cache, "processors/" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var dependencies = new List<Transfer>();
            foreach (var lib in profile["libraries"].Items().Concat(version["libraries"].Items()))
            {
                foreach (var entry in Library.Resolve(lib, folder))
                {
                    string name = "maven/" + Path.GetRelativePath(folder.Libraries, entry.File.FileName).Replace('\\', '/');
                    if (zip.GetEntry(name) != null) Extract(zip, name, entry.File.FileName);
                    if (entry.File.Url.Length > 0 || File.Exists(entry.File.FileName)) dependencies.Add(entry.File);
                }
            }
            await network.BatchAsync(dependencies, "补全安装器与加载器依赖", progress, ct);

            var values = new Dictionary<string, string>
            {
                ["SIDE"] = "client", ["ROOT"] = folder.Root, ["MINECRAFT_JAR"] = folder.Jar(parent.JarId),
                ["MINECRAFT_VERSION"] = parent.BaseId, ["INSTALLER"] = installer, ["LIBRARY_DIR"] = folder.Libraries
            };
            if (profile["data"] is JsonObject data)
            {
                foreach (var (name, value) in data)
                {
                    string client = value.Str("client");
                    if (client.StartsWith('[') && client.EndsWith(']')) values[name] = LibraryFile(client[1..^1]);
                    else if (client.StartsWith('/'))
                    {
                        values[name] = Paths.Under(temp, client[1..]);
                        Extract(zip, client, values[name]);
                    }
                    else values[name] = client.Trim('\'');
                }
            }
            string Resolve(string value)
            {
                if (value.StartsWith('[') && value.EndsWith(']')) return LibraryFile(value[1..^1]);
                return Regex.Replace(value.Trim('\''), @"\{([A-Z_0-9]+)\}", match =>
                    values.TryGetValue(match.Groups[1].Value, out var result) ? result :
                        throw new InvalidDataException($"未知加载器变量 {match.Value}。"));
            }
            var processors = profile["processors"].Items()
                .Where(p => p["sides"] == null || p["sides"].Items().Any(s => s.ToString() == "client")).ToList();
            for (int i = 0; i < processors.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var processor = processors[i];
                var coordinate = processor.Need("jar");
                var args = processor["args"].Items().Select(a => Resolve(a.ToString())).ToArray();
                progress?.Report(new("生成客户端补丁", Maven.Parse(coordinate).Artifact, i, processors.Count));
                if (args.Contains("DOWNLOAD_MOJMAPS") && !args.Contains("--sanitize") && parent.Mappings != null && values.TryGetValue("MOJMAPS", out var mapping))
                    await network.FetchAsync(Transfer.From(parent.Mappings, mapping), ct);
                else
                {
                    var classPath = processor["classpath"].Items().Select(v => LibraryFile(v.ToString())).ToList();
                    classPath.Insert(0, LibraryFile(coordinate));
                    await RunAsync(java.Executable, classPath, args, temp, ct);
                }
                if (processor["outputs"] is JsonObject outputs)
                {
                    foreach (var (path, checksum) in outputs)
                    {
                        string target = Resolve(path);
                        string expected = Resolve(checksum?.ToString() ?? "");
                        if (!await new Transfer("", target, expected).ValidAsync(true, ct))
                            throw new InvalidDataException($"加载器生成文件校验失败：{Path.GetFileName(target)}");
                    }
                }
            }
            // Forge also loads generated files directly from libraries, outside the classpath.
            var generated = new JsonArray();
            foreach (var key in new[] { "PATCHED", "MC_EXTRA" })
            {
                if (!values.TryGetValue(key, out var file)) continue;
                if (!File.Exists(file)) throw new InvalidDataException($"加载器未能生成 {Path.GetFileName(file)}。");
                generated.Add(new JsonObject
                {
                    ["path"] = Path.GetRelativePath(folder.Libraries, file).Replace('\\', '/'),
                    ["sha1"] = await Data.DigestAsync(file, 40, ct)
                });
            }
            version["fsm3Generated"] = generated;
            version["fsm3InstallerSha1"] = hash;
            version["fsm3InstallerUrl"] = build.Url;
            version["fsm3ExtraLibraries"] = profile["libraries"]?.DeepClone();
            progress?.Report(new("加载器配置完成", build.Version, processors.Count, processors.Count));
            return version;
        }
        finally { Directory.Delete(temp, true); }
    }

    private static async Task RunAsync(string java, List<string> classPath, string[] args, string temp, CancellationToken ct)
    {
        string main;
        using (var jar = ZipFile.OpenRead(classPath[0]))
        {
            var manifest = ReadText(jar, "META-INF/MANIFEST.MF").Replace("\r\n ", "").Replace("\n ", "");
            main = Regex.Match(manifest, @"(?im)^Main-Class:\s*([\w.$]+)").Groups[1].Value;
            if (main.Length == 0) throw new InvalidDataException($"处理器缺少主类 {Path.GetFileName(classPath[0])}。");
        }
        var info = new ProcessStartInfo(java)
        {
            CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true,
            RedirectStandardError = true, WorkingDirectory = temp
        };
        foreach (string param in new[] { "-Xmx2048M", "-Djava.net.preferIPv4Stack=true", "-Dsun.net.client.defaultConnectTimeout=12000", "-Dsun.net.client.defaultReadTimeout=45000", "-cp", string.Join(Path.PathSeparator, classPath), main }.Concat(args))
            info.ArgumentList.Add(param);
        using var proc = Process.Start(info) ?? throw new InvalidOperationException($"无法运行 {main}。");
        var stdout = proc.StandardOutput.ReadToEndAsync(ct);
        var stderr = proc.StandardError.ReadToEndAsync(ct);
        try { await proc.WaitForExitAsync(ct); }
        catch (OperationCanceledException)
        {
            if (!proc.HasExited) proc.Kill(true);
            await proc.WaitForExitAsync(CancellationToken.None);
            throw;
        }
        string log = (await stdout + Environment.NewLine + await stderr).Trim();
        if (proc.ExitCode != 0)
        {
            if (log.Length > 1600) log = log[^1600..];
            throw new InvalidOperationException($"安装处理器 {main} 退出码 {proc.ExitCode}。\n{log}");
        }
    }
}
