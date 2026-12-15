using System.Security.Cryptography;
using System.Text;
using FSM3.Core;

internal static partial class Regression
{
    private static async Task CheckImportedAsync(string root, CancellationToken ct)
    {
        string imports = Paths.Under(root, "imports");
        var blocked = Paths.Under(imports, "unwritable");
        Data.Write(blocked, [7]);
        var fallback = Paths.Under(imports, "config");
        var store = new SettingsStore(blocked, imports, fallback);
        var game = store.GameFolder(Paths.Under(imports, "A/.minecraft"));
        var other = store.GameFolder(Paths.Under(imports, "B/.minecraft"));
        Data.Write(game.LocalCache, [42]);
        const string id = "1.20.1-Fabric 0.14.21";
        byte[] payload = Encoding.UTF8.GetBytes("verified");
        string hash = Convert.ToHexStringLower(SHA1.HashData(payload));
        Data.Save(game.Json(id), new
        {
            id, clientVersion = "1.20.1", jar = "1.20.1",
            mainClass = "net.fabricmc.loader.impl.launch.knot.KnotClient",
            minecraftArguments = "--gameDir ${game_directory} --assetsDir ${assets_root}",
            arguments = new { jvm = new[] { "-Dlibs=${library_directory}" } },
            libraries = new object[]
            {
                new { name = "local:test:1", url = "https://example.invalid/" },
                new { name = "local:absent:1", url = "https://example.invalid/" },
                new { name = "local:damaged:1", url = "https://example.invalid/", size = payload.Length, sha1 = hash }
            },
            downloads = new { client = new { url = "https://example.invalid/client", size = 8 } },
            logging = new { client = new { argument = "-Dconfig=${path}", file = new { id = "client.xml", url = "https://example.invalid/log" } } },
            assetIndex = new { id = "5" }
        });
        Data.Write(game.Jar(id), [1, 2, 3]);
        Data.Write(Paths.Under(game.Root, "PCL.ini"), [6]);
        Data.Write(Paths.Under(game.Version(id), "saves/测试/level.dat"), [4, 5]);
        Data.Write(Paths.Under(game.Libraries, "local/test/1/test-1.jar"), [123]);
        const string damaged = "local/damaged/1/damaged-1.jar";
        Data.Write(Paths.Under(game.Libraries, damaged), Encoding.UTF8.GetBytes("bad data"));
        string asset = "objects/" + hash[..2] + "/" + hash;
        Data.Save(Paths.Under(game.Assets, "indexes/5.json"), new
        {
            @virtual = true, objects = new { fixture = new { hash, size = payload.Length } }
        });
        string[] Snapshot() => Directory.EnumerateFileSystemEntries(game.Root, "*", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal).Select(p => File.Exists(p)
                ? p + ":" + File.GetLastWriteTimeUtc(p).Ticks + ":" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p)))
                : p).ToArray();
        var before = Snapshot();
        Check(game.Cache.StartsWith(fallback) && other.Cache != game.Cache && game.JavaDirectory == other.JavaDirectory &&
            game.JavaDirectory.StartsWith(fallback), "external Java storage and per-game fallback caches");
        VersionInfo info;
        using (var writer = File.Open(game.Json(id), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
            info = VersionInfo.Resolve(game, id);
        Check(game.Installed().Single() == id && info.Loader == ModLoader.Fabric && info.BaseId == "1.20.1" &&
            info.JavaMajor == 17 && info.JarId == id, "merged manifest open by another launcher and renamed client jar");
        var profile = InstanceSettings.Read(game, id);
        profile.Description = "外部配置";
        profile.Save(game, id);
        InstanceSettings.RecordLaunch(game, id, DateTimeOffset.Now);
        Check(profile.Isolated && InstanceSettings.Read(game, id) is { Description: "外部配置", LastPlayed: not null } &&
            game.Profile(id).StartsWith(game.Cache), "imported instance settings and history saved outside the game");
        int requests = 0;
        using var client = new HttpClient(new Handler(_ =>
        {
            Interlocked.Increment(ref requests);
            return Body("verified");
        }));
        using var network = new Network(DownloadSource.Official, client: client);
        var files = new GameFiles(game, network);
        var prepared = await files.PrepareLaunchAsync(info, true, true, null, ct);
        Check(requests == 3 && prepared.Client == game.Jar(id) && prepared.LogConfig!.StartsWith(game.Cache) &&
            File.ReadAllBytes(Paths.Under(prepared.Libraries, "local/test/1/test-1.jar")).Single() == 123 &&
            File.ReadAllBytes(Paths.Under(prepared.Libraries, "local/absent/1/absent-1.jar")).SequenceEqual(payload) &&
            File.ReadAllBytes(Paths.Under(prepared.Assets, asset)).SequenceEqual(payload) &&
            File.ReadAllBytes(Paths.Under(prepared.Assets, "virtual/5/fixture")).SequenceEqual(payload),
            "repair only missing libraries, assets and logging configuration in a private cache");
        var start = LaunchArguments.Build(game, prepared.Version, new("java.exe", 17, "17", "x64"),
            new(), profile, PlayerSession.Offline("Steve"), game.Cache, files: prepared);
        Check(start.WorkingDirectory == game.Version(id) && start.ArgumentList.Contains("-Dlibs=" + prepared.Libraries) &&
            start.ArgumentList.Contains("-Dconfig=" + prepared.LogConfig) && start.ArgumentList.Contains(prepared.Assets) &&
            start.ArgumentList.Any(a => a.Contains(prepared.Libraries) && a.Contains(prepared.Client)),
            "consistent classpath and resources without moving the original game directory");
        await files.PrepareLaunchAsync(info, true, true, null, ct);
        Check(requests == 3 && Snapshot().SequenceEqual(before), "offline relaunch preserves all imported files, timestamps and directories");
        await files.RepairAsync(id, new(), null, ct);
        var repaired = await files.PrepareLaunchAsync(info, true, false, null, ct);
        Check(requests == 4 && repaired.Libraries == prepared.Libraries && repaired.Assets == prepared.Assets &&
            repaired.LogConfig == prepared.LogConfig &&
            File.ReadAllBytes(Paths.Under(repaired.Libraries, damaged)).SequenceEqual(payload) &&
            Snapshot().SequenceEqual(before), "explicit hash repair keeps originals intact and works with automatic downloads disabled");
        Check(StorageFailure.Code(new IOException("wrapped", new UnauthorizedAccessException())) == 5 &&
            StorageFailure.Summary(new IOException("disk", unchecked((int)0x80070070)))!.Contains("空间") &&
            StorageFailure.Summary(new IOException("lock", unchecked((int)0x80070021)))!.Contains("占用") &&
            StorageFailure.Summary(new HttpRequestException("connection")) == null, "separate permission, disk, lock and network errors");

        if (!OperatingSystem.IsWindows()) return;
        requests = 0;
        var destination = Paths.Under(fallback, "test.jar");
        var job = new Transfer("https://example.invalid/test", destination, hash, payload.Length);
        Data.Write(destination, [0]);
        using (var held = File.Open(destination, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var fetch = network.FetchAsync(job, ct);
            await Task.Delay(140, ct);
            held.Dispose();
            await fetch;
        }
        Check(requests == 1 && File.ReadAllBytes(destination).SequenceEqual(payload),
            "transient Windows sharing violation only retries publishing the verified file");
        Data.Write(destination, [11]);
        using (var held = File.Open(destination, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            try
            {
                await network.FetchAsync(job, ct);
                throw new InvalidOperationException("An exclusive lock was ignored.");
            }
            catch (IOException ex)
            {
                Check(StorageFailure.Code(ex) is 32 or 33 && ex.Message.Contains(destination) && !ex.Message.Contains("网络"),
                    "persistent sharing violation reports the actual path and preserves its Windows code");
            }
        }
        Check(requests == 2 && File.ReadAllBytes(destination).Single() == 11 &&
            !Directory.EnumerateFiles(fallback, "*.partial-*", SearchOption.AllDirectories).Any(),
            "persistent lock preserves the original and leaves no partial download");
    }
}
