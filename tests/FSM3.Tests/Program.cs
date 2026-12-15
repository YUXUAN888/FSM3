using FSM3.Core;
using System.Diagnostics;

if (args.Length == 1 && args[0] == "--import-demo")
{
    await ImportProbe.DemoAsync();
    return;
}
if (args.Length == 2 && args[0] == "--import-java")
{
    await ImportProbe.JavaAsync(int.Parse(args[1]));
    return;
}
if (args.Length >= 3 && args[0] == "--demo-check")
{
    await DemoProbe.RunAsync(args[1], args[2..]);
    return;
}
if (args.Length >= 2 && args[0] == "--live")
{
    string dir = Path.GetFullPath(args[1]);
    var folder = new GameFolder(dir);
    var log = new ConsoleProgress();
    using var network = new Network(args.Contains("--bmcl") ? DownloadSource.Bmcl : DownloadSource.Automatic, threads: 12);
    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(50));
    var ct = timeout.Token;
    var catalog = await new VersionCatalog(folder, network).LoadAsync(ct);
    Console.WriteLine($"Catalog {catalog.Versions.Count} releases, latest={catalog.Release}, snapshot={catalog.Snapshot}, cached={catalog.Cached}");
    foreach (var name in args.Skip(2))
    {
        if (name == "--bmcl") continue;
        if (name == "resources")
        {
            var search = new ResourceCatalog(network);
            var filter = new ResourceFilter(ResourceType.Mod, "1.21.1", ModLoader.Fabric);
            var hits = await search.SearchAsync("sodium", filter, 0, ct);
            var first = hits.First(h => h.Name == "Sodium");
            var selected = ResourceCatalog.Recommended(await search.FilesAsync(first.Id, filter, ct));
            var files = await search.WithDependenciesAsync(selected, filter, log, ct);
            await search.InstallAsync(Path.Combine(folder.Cache, "resources-test"), filter.Type, files, log, ct);
            Console.WriteLine($"Modrinth: {hits.Count} hits, {first.Name} {selected.Name}, {files.Count} files");
            continue;
        }
        if (name.StartsWith("loader-"))
        {
            var parts = name.Split(':');
            var loader = Enum.Parse<ModLoader>(parts[0][7..]);
            var releaseInfo = catalog.Find(parts[1]);
            var versions = await new LoaderCatalog(network).ListAsync(loader, releaseInfo.Id, ct);
            var build = parts.Length >= 3 && parts[2] != "latest" ? versions.First(v => v.Version == parts[2]) : versions.First();
            Console.WriteLine($"{loader}: {versions.Count} available, chosen {build.Version}");
            if (parts.Length == 4 && parts[3] == "list") continue;
            var version = await new Installer(folder, network, new()).InstallAsync(releaseInfo, build,
                build.DefaultId(parts[1]), true, log, ct);
            Console.WriteLine($"Verified {version.Id} {version.LoaderName} ({version.Libraries.Count})");
            continue;
        }
        if (name.StartsWith("java-"))
        {
            int major = int.Parse(name[5..]);
            Console.WriteLine(await new JavaRuntime(folder, network).InstallAsync(JavaRuntime.Component(major), major, log, ct));
            continue;
        }
        var release = catalog.Find(name == "latest" ? catalog.Release : name.TrimStart('@'));
        var data = await new VersionCatalog(folder, network).MetadataAsync(release, ct);
        var v = VersionInfo.Resolve(folder, release.Id, data);
        Console.WriteLine($"{v.Id}: Java {v.JavaMajor}, {v.Libraries.Count} libraries, {v.MainClass}");
        if (!name.StartsWith('@'))
        {
            await new GameFiles(folder, network).InstallVanillaAsync(release, true, log, ct);
            var installed = VersionInfo.Resolve(folder, v.Id);
            GameFiles.ExtractNatives(installed, Path.Combine(folder.Cache, "native-test", v.Id), ct);
            Console.WriteLine("Verified " + v.Id);
        }
    }
    return;
}
await Regression.RunAsync();

sealed class ConsoleProgress : IProgress<WorkStatus>
{
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private string previous = "";
    public void Report(WorkStatus value)
    {
        lock (clock)
        {
            if (value.Stage == previous && clock.Elapsed.TotalSeconds < 12 && value.Completed < value.Total) return;
            Console.WriteLine($"{DateTime.Now:T} {value.Stage}: {value.Completed}/{value.Total} {value.Bytes / 1048576:F1} MiB {value.Detail}");
            clock.Restart();
            previous = value.Stage;
        }
    }
}
