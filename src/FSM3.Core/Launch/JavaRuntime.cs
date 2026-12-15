using System.Diagnostics;
using System.Reflection.PortableExecutable;
using System.Text.RegularExpressions;

namespace FSM3.Core;

public sealed record JavaInstallation(string Executable, int Major, string Version, string Architecture)
{
    public override string ToString() => $"Java {Version} · {Architecture} · {Executable}";
}

public sealed class JavaRuntime(GameFolder folder, Network network)
{
    public const string Manifest = "https://piston-meta.mojang.com/v1/products/java-runtime/2ec0cc96c44e5a76b9c8b7c39df7210883d12871/all.json";
    public static string Component(int major) => major switch
    {
        8 => "jre-legacy", 16 => "java-runtime-alpha", 17 => "java-runtime-gamma", 21 => "java-runtime-delta",
        25 => "java-runtime-epsilon", _ => ""
    };

    public static int ParseMajor(string version)
    {
        var m = Regex.Match(version, @"^(?:1\.)?(\d+)");
        return m.Success && int.TryParse(m.Groups[1].Value, out var n) ? n : 0;
    }

    public static JavaInstallation? Inspect(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        path = Environment.ExpandEnvironmentVariables(path.Trim('"', ' '));
        if (Directory.Exists(path)) path = Path.Combine(path, "bin", "java.exe");
        if (!File.Exists(path) || !Path.IsPathFullyQualified(path)) return null;
        try
        {
            path = new FileInfo(path).ResolveLinkTarget(true)?.FullName ?? path;
            var bin = Path.GetDirectoryName(path)!;
            string console = Path.Combine(bin, "java.exe");
            if (File.Exists(console)) path = console;
            var home = Path.GetDirectoryName(bin);
            if (home == null || !Path.GetFileName(path).Equals("java.exe", StringComparison.OrdinalIgnoreCase)) return null;
            var release = Path.Combine(home, "release");
            if (!File.Exists(release) && Path.GetFileName(home).Equals("jre", StringComparison.OrdinalIgnoreCase))
                release = Path.Combine(Path.GetDirectoryName(home)!, "release");
            var text = File.Exists(release) ? Data.ReadText(release) : "";
            string Field(string name) => Regex.Match(text, "(?m)^" + name + "=\"([^\"]+)\"").Groups[1].Value;
            var version = Field("JAVA_VERSION");
            if (version.Length == 0) version = FileVersionInfo.GetVersionInfo(path).ProductVersion ?? "";
            var arch = Field("OS_ARCH") switch
            {
                "amd64" or "x86_64" or "x64" => "x64",
                "i386" or "i586" or "i686" or "x86" => "x86",
                "aarch64" or "arm64" => "arm64",
                _ => BinaryArchitecture(path)
            };
            return ParseMajor(version) > 0 ? new(path, ParseMajor(version), version, arch) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or BadImageFormatException or System.ComponentModel.Win32Exception) { return null; }
    }

    // Mojang's jlink images can omit OS_ARCH, unlike a full JDK release file.
    private static string BinaryArchitecture(string path)
    {
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var pe = new PEReader(stream);
        return pe.PEHeaders.CoffHeader.Machine switch
        {
            Machine.Amd64 => "x64", Machine.I386 => "x86", Machine.Arm64 => "arm64", _ => ""
        };
    }

    private static IEnumerable<string> Children(string dir)
    {
        try { return Directory.Exists(dir) ? Directory.GetDirectories(dir) : []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return []; }
    }

    private IEnumerable<string> Candidates()
    {
        foreach (var root in folder.JavaLocations())
            foreach (var directory in Children(root).Where(d => !Path.GetFileName(d).StartsWith(".install-", StringComparison.Ordinal))
                .OrderByDescending(d => Path.GetFileName(d), StringComparer.OrdinalIgnoreCase))
                if (File.Exists(Path.Combine(directory, ".complete"))) yield return directory;
        if (Environment.GetEnvironmentVariable("JAVA_HOME") is { } home) yield return home;
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            if (!string.IsNullOrWhiteSpace(dir)) yield return Path.Combine(dir.Trim('"'), "java.exe");

        var programDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".jdks"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs")
        };
        foreach (var drive in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed))
            programDirs.Add(Path.Combine(drive.Name, "Program Files"));
        foreach (var baseDir in programDirs)
        {
            foreach (var vendor in new[] { "Java", "BellSoft", "Eclipse Adoptium", "Zulu", "Microsoft", "Amazon Corretto", "Semeru", "OpenJDK" })
                foreach (var dir in Children(Path.Combine(baseDir, vendor))) yield return dir;
            foreach (var dir in Children(baseDir).Where(d => Regex.IsMatch(Path.GetFileName(d), "(jdk|jre|temurin|liberica)", RegexOptions.IgnoreCase)))
                yield return dir;
        }
        var gameRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { folder.Root, Path.GetDirectoryName(folder.Root) ?? folder.Root };
        if (folder.Storage?.SearchDefaultRuntime == true)
            gameRoots.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ".minecraft"));
        foreach (var root in gameRoots)
        {
            foreach (var dir in Children(Path.Combine(root, "runtime")))
            {
                yield return dir;
                yield return Path.Combine(dir, "windows-" + VersionRules.ArchitectureName, Path.GetFileName(dir));
            }
        }
    }

    public IReadOnlyList<JavaInstallation> Discover() => Candidates().Distinct(StringComparer.OrdinalIgnoreCase)
        .Select(Inspect).OfType<JavaInstallation>().DistinctBy(j => j.Executable, StringComparer.OrdinalIgnoreCase)
        .OrderByDescending(j => j.Major).ThenByDescending(j => Version.TryParse(j.Version, out var v) ? v : null).ToArray();

    public async Task<JavaInstallation> SelectAsync(VersionInfo info, LauncherSettings settings, InstanceSettings profile,
        IProgress<WorkStatus>? progress, CancellationToken ct)
    {
        progress?.Report(new("查找 Java", $"当前版本要求 Java {info.JavaMajor}"));
        string manual = !string.IsNullOrWhiteSpace(profile.JavaPath) ? profile.JavaPath :
            !settings.AutoJava ? settings.JavaPath : "";
        if (manual.Length != 0 || !settings.AutoJava)
        {
            var java = Inspect(manual) ?? throw new InvalidDataException("未识别所选 Java，请选择完整 JRE 或 JDK 目录中的 java.exe。");
            if (java.Major < info.JavaMajor || java.Architecture != VersionRules.ArchitectureName)
                throw new InvalidDataException($"当前版本需要 Java {info.JavaMajor} ({VersionRules.ArchitectureName})，所选为 Java {java.Version} ({java.Architecture})。");
            return java;
        }
        var found = await Task.Run(Discover, ct);
        var current = found.FirstOrDefault(j => j.Major == info.JavaMajor && j.Architecture == VersionRules.ArchitectureName);
        if (current != null) return current;
        if (!settings.DownloadJava)
            throw new InvalidOperationException($"没有找到 Java {info.JavaMajor}。请在设置中开启自动补装或手动选择 Java。");
        return await InstallAsync(info.JavaComponent, info.JavaMajor, progress, ct);
    }

    public async Task<JavaInstallation> InstallAsync(string component, int major,
        IProgress<WorkStatus>? progress, CancellationToken ct)
    {
        string platform = "windows-" + VersionRules.ArchitectureName;
        progress?.Report(new($"获取 Java {major}", "Mojang 运行时清单"));
        var catalog = await network.JsonAsync(Manifest, ct);
        var selected = catalog[platform]?[component].Items().FirstOrDefault()
            ?? throw new InvalidOperationException($"Mojang 未提供 {platform} 的 Java {major}，请在设置中手动选择。");
        var manifest = selected["manifest"] ?? throw new InvalidDataException("Java 下载清单不完整。");
        string hash = manifest.Need("sha1");
        if (hash.Length != 40 || !hash.All(Uri.IsHexDigit)) throw new InvalidDataException("Java 清单校验值无效。");
        string key = Paths.Name(component) + "-" + platform + "-" + hash.ToLowerInvariant();
        string root = folder.JavaDirectory;
        string runtime = Paths.Under(root, key);
        string staging = Paths.Under(root, ".install-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            string file = Paths.Under(staging, "runtime-manifest.json");
            await network.FetchAsync(Transfer.From(manifest, file), ct);
            var entries = Data.ReadObject(file)["files"]?.AsObject() ?? throw new InvalidDataException("Java 文件列表为空。");
            var files = new List<Transfer>();
            foreach (var (relative, node) in entries)
            {
                ct.ThrowIfCancellationRequested();
                var dest = Paths.Under(staging, relative);
                if (node.Str("type") == "directory") Directory.CreateDirectory(dest);
                else if (node?["downloads"]?["raw"] is { } download) files.Add(Transfer.From(download, dest));
                else throw new InvalidDataException($"无法处理 Java 运行时文件 {relative}。");
            }
            if (files.Count == 0) throw new InvalidDataException("Java 清单中没有可安装的文件。");

            // Running JVMs lock DLLs. A complete matching runtime is reusable, never patched in place.
            foreach (var path in Children(root).Where(path => Path.GetFileName(path).StartsWith(key, StringComparison.OrdinalIgnoreCase)))
            {
                try
                {
                    if (!File.Exists(Paths.Under(path, ".complete")) || Inspect(path) is not { } known ||
                        known.Major != major || known.Architecture != VersionRules.ArchitectureName) continue;
                    bool valid = true;
                    foreach (var item in files)
                    {
                        ct.ThrowIfCancellationRequested();
                        var copy = item with { FileName = Paths.Under(path, Path.GetRelativePath(staging, item.FileName)) };
                        if (!await copy.ValidAsync(true, ct)) { valid = false; break; }
                    }
                    if (valid) return known;
                }
                catch (Exception e) when (UserFile.StorageError(e)) { /* retain the unavailable installation */ }
            }

            await network.BatchAsync(files, $"安装 Java {major}", progress, ct, replace: false);
            var result = Inspect(staging);
            if (result?.Major != major || result.Architecture != VersionRules.ArchitectureName)
                throw new InvalidDataException("Java 运行时安装不完整。请重新下载或手动指定 Java。");
            Data.Save(Paths.Under(staging, ".complete"), selected["version"]);
            ct.ThrowIfCancellationRequested();
            try { Directory.Move(staging, runtime); }
            catch (IOException) when (Path.Exists(runtime))
            {
                // A different instance finished first or an older copy needs repair.
                runtime = Paths.Under(root, key + "-" + Guid.NewGuid().ToString("N"));
                Directory.Move(staging, runtime);
            }
            return result with { Executable = Paths.Under(runtime, "bin/java.exe") };
        }
        finally
        {
            try { if (Directory.Exists(staging)) Directory.Delete(staging, true); }
            catch (Exception e) when (UserFile.StorageError(e)) { /* an incomplete stage remains undiscoverable */ }
        }
    }
}
