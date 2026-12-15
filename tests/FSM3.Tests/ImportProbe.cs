using System.Diagnostics;
using System.Text.Json.Nodes;
using FSM3.Core;

internal static class ImportProbe
{
    // Rebuild the merged manifests in new, isolated test instances. No player account or saves are used.
    public static async Task DemoAsync()
    {
        string check = Path.GetFullPath(".check");
        var storage = new LauncherStorage([Paths.Under(check, "import-demo-data")]);
        var folder = new GameFolder(Paths.Under(check, "游戏 测试"), storage);
        string suffix = Guid.NewGuid().ToString("N")[..8];
        var ids = new List<string>();
        foreach (string game in new[] { "1.12.2", "26.4" })
        {
            var json = Data.ReadObject(folder.Json(game));
            string id = game + (game == "26.4" ? "-Fabric 0.20.1 " : " imported ") + suffix;
            if (Directory.Exists(folder.Version(id))) throw new IOException("Test directory already exists.");
            json["id"] = id;
            json["clientVersion"] = game;
            json["jar"] = game + "-missing-" + suffix;
            if (game == "26.4")
            {
                var loader = Data.ReadObject(folder.Json("26.4-Fabric-0.20.1"));
                json["mainClass"] = loader.Need("mainClass");
                foreach (var lib in loader["libraries"].Items()) json["libraries"]!.AsArray().Add(lib.DeepClone());
                foreach (string section in new[] { "game", "jvm" })
                    foreach (var arg in loader["arguments"]![section].Items())
                        json["arguments"]![section]!.AsArray().Add(arg.DeepClone());
            }
            else
            {
                // Make a real library appear missing without removing any file from the test installation.
                var entry = json["libraries"].Items().Select(l => l["downloads"]?["artifact"])
                    .First(l => l.Str("url").Length > 0 && l.Str("path").Length > 0)!;
                entry["path"] = "import-check/" + entry.Need("path");
            }
            Data.Save(folder.Json(id), json);
            File.Copy(folder.Jar(game), folder.Jar(id));
            Directory.CreateDirectory(Paths.Under(folder.Version(id), "mods"));
            ids.Add(id);
        }
        await DemoProbe.RunAsync(folder.Root, [.. ids], storage);
        if (ids.Any(id => Directory.Exists(Paths.Under(folder.Version(id), "FSM")) ||
                          !InstanceSettings.Read(folder, id).LastPlayed.HasValue) ||
            Directory.Exists(Paths.Under(folder.Libraries, "import-check")))
            throw new Exception("Unexpected write to the imported versions or libraries.");
        Console.WriteLine("PASS imported game windows, external repair and launch history.");
    }

    // Opt-in online test. Everything, including the simulated game roots, belongs to a disposable fixture.
    public static async Task JavaAsync(int major)
    {
        string basePath = Path.GetFullPath(Path.Combine(".check", $"Java import {major}"));
        string config = Path.Combine(basePath, "config");
        string blocked = Path.Combine(basePath, "blocked");
        Directory.CreateDirectory(basePath);
        File.WriteAllText(blocked, "unavailable");
        var store = new SettingsStore(blocked, basePath, config);
        GameFolder NewFolder(string name)
        {
            var folder = store.GameFolder(Path.Combine(basePath, name, ".minecraft"));
            Directory.CreateDirectory(folder.Versions);
            File.WriteAllText(folder.LocalCache, "must not change");
            return folder;
        }
        var first = NewFolder("已有目录 A");
        var second = NewFolder("已有目录 B");
        using var network = new Network(DownloadSource.Automatic);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(12));
        var ct = timeout.Token;
        var progress = new ConsoleProgress();
        var java = await new JavaRuntime(first, network).InstallAsync(JavaRuntime.Component(major), major, progress, ct);
        if (!java.Executable.StartsWith(config + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new Exception("Java was not installed in the fallback directory.");
        var hash = await Data.DigestAsync(java.Executable, 64, ct);
        using (var held = File.Open(java.Executable, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var again = await new JavaRuntime(second, network).InstallAsync(JavaRuntime.Component(major), major, progress, ct);
            if (again.Executable != java.Executable) throw new Exception("A read lock caused a duplicate installation.");
        }
        var installed = new JavaRuntime(second, network).Discover();
        if (!installed.Any(i => i.Executable == java.Executable && i.Major == major))
            throw new Exception("The second game root cannot discover the downloaded runtime.");
        if (hash != await Data.DigestAsync(java.Executable, 64, ct) ||
            File.ReadAllText(first.LocalCache) != "must not change" || File.ReadAllText(second.LocalCache) != "must not change")
            throw new Exception("An existing file was modified.");
        using var process = Process.Start(new ProcessStartInfo(java.Executable)
        {
            WorkingDirectory = basePath, UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true,
            ArgumentList = { "-version" }
        }) ?? throw new InvalidOperationException("Cannot execute the downloaded JVM.");
        string result = await process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        if (process.ExitCode != 0 || !result.Contains(java.Version)) throw new Exception("Java version mismatch.");
        Console.WriteLine($"PASS Java {java.Version} {java.Architecture} installed, reused with a locked executable, found from a second root and executed.");
    }
}
