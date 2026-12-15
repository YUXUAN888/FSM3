using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using FSM3.Core;

internal static partial class Regression
{
    private static int passed;
    private static void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException(name);
        Console.WriteLine("PASS " + name);
        passed++;
    }

    private static async Task Reject<T>(Func<Task> action, string name) where T : Exception
    {
        try { await action(); }
        catch (T) { Check(true, name); return; }
        throw new InvalidOperationException("Expected " + typeof(T).Name + ": " + name);
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(respond(request));
        }
    }

    private static HttpResponseMessage Body(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text) };
    private static void Archive(string file, params (string name, string value)[] entries)
    {
        using var zip = ZipFile.Open(file, ZipArchiveMode.Create);
        foreach (var (name, value) in entries)
        {
            using var writer = new StreamWriter(zip.CreateEntry(name).Open());
            writer.Write(value);
        }
    }

    public static async Task RunAsync()
    {
        var temporary = Directory.CreateDirectory(Path.GetFullPath(Path.Combine(".check", "回归 测试-" + Guid.NewGuid().ToString("N"))));
        try
        {
            var folder = new GameFolder(temporary.FullName);
            var ct = CancellationToken.None;
            var settings = new LauncherSettings { ClientId = "bba622ac-aa01-49e6-b56b-5b92c8efa081" };
            settings.Normalize(folder.Root);
            Check(settings.ClientId == "4b0e59e2-35f9-4dfc-8c61-e17b95624fa8", "tenant ID migration");
            var other = Guid.NewGuid().ToString();
            settings.ClientId = other;
            settings.Normalize(folder.Root);
            Check(settings.ClientId == other, "custom application ID preserved");
            settings.ClientId = "invalid-old-value";
            settings.Normalize(folder.Root);
            Check(settings.ClientId == LauncherSettings.DefaultClientId, "invalid legacy application ID uses the bundled default");
            var store = new SettingsStore(folder.Cache, folder.Root);
            Data.Write(store.FilePath, "{"u8.ToArray());
            _ = store.Load();
            Check(store.Notice != null && Directory.GetFiles(folder.Cache, "*.bak").Length == 1, "corrupt settings backed up");
            string first = Path.Combine(folder.Root, "first"), second = Path.Combine(folder.Root, "second"),
                third = Path.Combine(folder.Root, "third");
            var resilient = new SettingsStore(first, folder.Root, second, third);
            Directory.CreateDirectory(resilient.FilePath);
            Directory.CreateDirectory(Path.Combine(second, "settings.json"));
            settings.Player = "BackupPlayer";
            resilient.Save(settings);
            Check(resilient.DirectoryPath == third, "two inaccessible directories fail over");
            var restored = new SettingsStore(first, folder.Root, second, third);
            var loaded = restored.Load();
            Check(loaded.Player == settings.Player && loaded.CurrentFolder == settings.CurrentFolder, "backup survives restart");
            using (var locked = File.OpenRead(restored.FilePath))
            {
                restored.Save(loaded);
                Check(locked.Length > 0, "unchanged settings do not rewrite a locked file");
            }
            Directory.Delete(Path.Combine(second, "settings.json"));
            Data.Write(Path.Combine(second, "settings.json"), "{"u8.ToArray());
            File.SetLastWriteTimeUtc(Path.Combine(second, "settings.json"), DateTime.UtcNow.AddMinutes(2));
            var recovery = new SettingsStore(first, folder.Root, second, third);
            Check(recovery.Load().Player == settings.Player && Directory.GetFiles(second, "*.bak").Length == 1,
                "corrupt newest settings fall back to an older valid file");
            Check(recovery.Load().Player == settings.Player && Directory.GetFiles(second, "*.bak").Length == 1 && recovery.Notice == null,
                "same corrupt settings do not cause a fresh backup and warning on every restart");
            Data.Write(Path.Combine(second, "settings.json"), "{\"broken\""u8.ToArray());
            File.SetLastWriteTimeUtc(Path.Combine(second, "settings.json"), DateTime.UtcNow.AddMinutes(2));
            Check(recovery.Load().Player == settings.Player && Directory.GetFiles(second, "*.bak").Length == 2,
                "distinct corrupt contents keep separate backups");
            using (var locked = File.Open(recovery.FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var lockedStore = new SettingsStore(first, folder.Root, second, third);
                var reset = lockedStore.Load();
                reset.Player = "AnotherUser";
                lockedStore.Save(reset);
                Check(lockedStore.DirectoryPath == second, "locked copy never overwritten");
            }
            Check(!Directory.EnumerateFiles(folder.Root, "*.partial-*", SearchOption.AllDirectories).Any(), "no orphaned temporary settings");
            var bom = new SettingsStore(Path.Combine(folder.Root, "bom"), folder.Root);
            Directory.CreateDirectory(bom.DirectoryPath);
            File.WriteAllText(bom.FilePath, """{"player":"BomPlayer"}""", new UTF8Encoding(true));
            Check(bom.Load().Player == "BomPlayer" && bom.Notice == null, "UTF-8 BOM settings");
            var damaged = new SettingsStore(Path.Combine(folder.Root, "damaged"), folder.Root);
            Data.Write(damaged.FilePath, "{"u8.ToArray());
            using (var locked = File.Open(damaged.FilePath, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                var replacement = damaged.Load();
                await Reject<IOException>(() => { damaged.Save(replacement); return Task.CompletedTask; },
                    "unreadable config cannot be overwritten");
            }
            Check(File.ReadAllText(damaged.FilePath) == "{", "preserved unreadable file");
            string unusualBase = Path.Combine(folder.Root, "folder;with;semicolon");
            Directory.CreateDirectory(unusualBase);
            var unusual = new SettingsStore(first, unusualBase).Load();
            Check(!unusual.CurrentFolder.Contains(';') && Path.IsPathFullyQualified(unusual.CurrentFolder), "invalid install path cannot break startup");
            Check(PlayerSession.IsValidOfflineName("ABC_012") && !PlayerSession.IsValidOfflineName("AB") &&
                !PlayerSession.IsValidOfflineName("name.") && !PlayerSession.IsValidOfflineName("12345678901234567"), "offline name validation");
            Check(PlayerSession.Offline("Steve").Uuid == "5627dd98e6be3c21b8a8e92344183641", "Java offline UUID");
            Check(LaunchArguments.Split("-Dtext=\"a b\" \"\"").SequenceEqual(["-Dtext=a b", ""]), "quoted arguments");
            Check(ServerAddress.Parse("[::1]:25566").ToString() == "[::1]:25566", "IPv6 server");
            Check(JavaRuntime.ParseMajor("1.8.0_51") == 8 && JavaRuntime.ParseMajor("25.0.5") == 25, "Java detection");
            Check(VersionInfo.InferJava("1.20.4") == 17 && VersionInfo.InferJava("1.20.5") == 21 && VersionInfo.InferJava("26.4") == 25, "Java version boundaries");
            Check(!VersionRules.Allow(Data.Parse("""[{"action":"allow"},{"action":"disallow","os":{"name":"windows"}}]""")), "last applicable rule wins");
            Check(!VersionRules.Allow(Data.Parse("""[{"action":"allow","features":{"is_demo_user":true}}]""")), "demo flag must be explicit");
            foreach (string name in new[] { "../escape", "a/../../b", "CON.txt", "archive:stream", "foo.", "x//test" })
                await Reject<InvalidDataException>(() => Task.FromResult(Paths.Under(folder.Root, name)), "reject path " + name);
            Data.Save(folder.Json("a"), new { inheritsFrom = "b" });
            Data.Save(folder.Json("b"), new { inheritsFrom = "a" });
            await Reject<InvalidDataException>(() => Task.FromResult(VersionInfo.Resolve(folder, "a")), "circular inheritance");

            const string parent = "1.21.1", id = "测试版本";
            Data.Save(folder.Json(parent), new { id = parent, mainClass = "Test", minecraftArguments = "--username " + "$" + "{auth_player_name}" });
            Data.Write(folder.Jar(parent), [1, 2, 3]);
            Data.Save(folder.Json(id), new { id, inheritsFrom = parent });
            new InstanceSettings { Isolated = true }.Save(folder, id);
            var oldEdit = InstanceSettings.Read(folder, id);
            var edited = InstanceSettings.Read(folder, id);
            edited.Description = "Edited during download";
            edited.Ram = 6144;
            edited.Save(folder, id);
            var launched = DateTimeOffset.Now;
            InstanceSettings.RecordLaunch(folder, id, launched);
            var afterLaunch = InstanceSettings.Read(folder, id);
            Check(afterLaunch.Description == edited.Description && afterLaunch.Ram == 6144 &&
                afterLaunch.LastPlayed == launched, "launch preserves edits made during download");
            oldEdit.Save(folder, id);
            Check(InstanceSettings.Read(folder, id).LastPlayed == launched, "older editor preserves newer launch time");
            string game = folder.Version(id);
            var info = VersionInfo.Resolve(folder, id);
            Check(info.BaseId == parent && info.JarId == parent && info.JavaMajor == 21, "inherited instance metadata");
            var start = LaunchArguments.Build(folder, info, new("java.exe", 21, "21", "x64"), settings, new() { Isolated = true },
                PlayerSession.Offline("Steve"), folder.Cache, demo: true);
            Check(start.ArgumentList.Contains("--demo") && start.ArgumentList.Contains("Steve") && start.WorkingDirectory == game, "demo launch arguments and isolation");
            await Reject<InvalidOperationException>(() => Task.FromResult(LocalContent.ArchiveVersion(folder, parent)), "parent deletion blocked");
            string mod = Path.Combine(folder.Root, "example.jar");
            Archive(mod, ("fabric.mod.json", """{"name":"Example","version":"1.2.3"}"""));
            await LocalContent.ImportAsync(game, ResourceType.Mod, [mod], null, ct);
            var local = LocalContent.Scan(game, ResourceType.Mod).Single();
            Check(local.Title == "Example" && local.Version == "1.2.3", "read mod metadata");
            LocalContent.SetEnabled(game, ResourceType.Mod, [local], false);
            var disabled = LocalContent.Scan(game, ResourceType.Mod).Single();
            Check(!disabled.Enabled, "disable mod");
            LocalContent.SetEnabled(game, ResourceType.Mod, [disabled], true);
            await CheckContentBatchAsync(folder.Root, mod, ct);
            string world = Paths.Under(game, "saves/测试世界");
            Data.Write(Paths.Under(world, "level.dat"), [44]);
            Data.Write(Paths.Under(world, "region/r.0.0.mca"), [12, 13]);
            string backup = await LocalContent.BackupWorldAsync(game, "测试世界", null, ct);
            await LocalContent.RestoreWorldAsync(game, backup, "恢复世界", ct);
            Check(File.ReadAllBytes(Paths.Under(game, "saves/恢复世界/region/r.0.0.mca")).SequenceEqual(new byte[] { 12, 13 }), "world backup round trip");
            await Reject<IOException>(() => LocalContent.RestoreWorldAsync(game, backup, "测试世界", ct), "restore cannot overwrite world");
            string bad = Paths.Under(game, "bad.zip");
            Archive(bad, ("level.dat","ok"), ("../escape","invalid"));
            await Reject<InvalidDataException>(() => LocalContent.RestoreWorldAsync(game, bad, "bad", ct), "unsafe archive rejected");
            Check(!Directory.Exists(Paths.Under(game, "saves/bad")) && !Directory.GetDirectories(Paths.Under(game, "saves"), ".fsm-*").Any(), "restore cleans staging");
            Check(LocalContent.DirectoryFor(world, ResourceType.Datapack) == Path.Combine(world, "datapacks"), "data packs target a world");
            await Reject<InvalidDataException>(() => Task.FromResult(LocalContent.DirectoryFor(game, ResourceType.Datapack)), "data pack cannot target game root");

            using var offline = new HttpClient(new Handler(_ => throw new HttpRequestException("offline")));
            using var net = new Network(DownloadSource.Official, client: offline);
            Data.Save(Paths.Under(folder.Cache, "version_manifest_v2.json"), new { versions = new[] { new { id = parent, type = "release", sha1 = new string('a', 40), url = "https://example.invalid/test" } } });
            var catalog = await new VersionCatalog(folder, net).LoadAsync(ct);
            Check(catalog.Cached && catalog.Find(parent).Id == parent, "offline version cache");
            var restricted = new GameFolder(Path.Combine(folder.Root, "no-cache"));
            Directory.CreateDirectory(Path.Combine(restricted.Cache, "version_manifest_v2.json"));
            using (var manifestClient = new HttpClient(new Handler(_ => Body(File.ReadAllText(
                Paths.Under(folder.Cache, "version_manifest_v2.json"))))))
            using (var online = new Network(DownloadSource.Official, client: manifestClient))
            {
                var fresh = await new VersionCatalog(restricted, online).LoadAsync(ct);
                Check(!fresh.Cached && fresh.Find(parent).Id == parent, "version list without cache write access");
            }
            Data.Write(Paths.Under(game, "config/accounts.json"), [1]);
            Data.Write(Paths.Under(game, "config/other.toml"), [2]);
            Data.Write(Paths.Under(game, "logs/latest.log"), [3]);
            Data.Write(Paths.Under(game, "mods/other.jar.disabled"), [4]);
            string pack = Paths.Under(folder.Root,"example.mrpack");
            int count = await InstanceExport.WriteAsync(folder, id, pack, new(), null, ct);
            using (var zip = ZipFile.OpenRead(pack))
                Check(count == 1 && zip.Entries.Count == 2 && zip.GetEntry("overrides/mods/example.jar") != null, "export skips saves, logs, disabled mods and config");
            string copy = "重新导入";
            await new Packs(folder, net, settings, new(net)).InstallAsync(pack, copy, catalog, null, ct);
            Check(InstanceSettings.Read(folder, copy).Isolated && LocalContent.Scan(folder.Version(copy), ResourceType.Mod).Single().Title == "Example", "mrpack export and import round trip");
            var archived = LocalContent.ArchiveVersion(folder, copy);
            LocalContent.RestoreVersion(folder, archived);
            Check(folder.Installed().Contains(copy), "version archive and restore");
            using var cancel = new CancellationTokenSource();
            cancel.Cancel();
            await Reject<OperationCanceledException>(() => InstanceExport.WriteAsync(folder, id, pack + ".mrpack", new(), null, cancel.Token), "cancelled export");
            var payload = Encoding.UTF8.GetBytes("verified");
            string digest = Convert.ToHexString(SHA256.HashData(payload));
            using var ok = new HttpClient(new Handler(_ => Body("verified")));
            using var transport = new Network(DownloadSource.Official, client: ok);
            var transfer = new Transfer("https://example.invalid/test", Paths.Under(folder.Cache, "test"), digest, payload.Length);
            Check(await transport.FetchAsync(transfer, ct) && !await transport.FetchAsync(transfer, ct), "download hash and cache hit");
            await Reject<IOException>(() => transport.FetchAsync(transfer with { Hash = new string('0', 64) }, ct, replace:false), "no overwrite on resource collision");
            await Reject<OperationCanceledException>(() => transport.FetchAsync(transfer, cancel.Token), "download cancellation");
            var project = new ResourceFile("1", "example", "Example", "sample.jar", "https://example.invalid/mod",
                digest, payload.Length, "stable", DateTimeOffset.UtcNow, [], Provider.Modrinth);
            var dep = project with { Id = "2", ProjectId = "dependency", FileName = "library.jar", Url = "https://example.invalid/dependency" };
            string onlineGame = Path.Combine(folder.Root, "dependency test");
            using var broken = new HttpClient(new Handler(req => req.RequestUri!.AbsolutePath == "/dependency"
                ? new HttpResponseMessage(HttpStatusCode.NotFound) : Body("verified")));
            using var partial = new Network(DownloadSource.Official, threads: 1, client: broken);
            await Reject<IOException>(() => new ResourceCatalog(partial).InstallAsync(onlineGame, ResourceType.Mod,
                [project, dep], null, ct), "missing dependency fails installation");
            Check(LocalContent.Scan(onlineGame, ResourceType.Mod).Count == 0, "failed dependency leaves no partially installed mod");
            var resourceService = new ResourceCatalog(transport);
            await Reject<InvalidDataException>(() => resourceService.InstallAsync(onlineGame, ResourceType.Mod,
                [project, dep with { FileName = "SAMPLE.jar", Hash = new string('f', 64) }], null, ct), "inconsistent resource hashes rejected before copying");
            await resourceService.InstallAsync(onlineGame, ResourceType.Mod, [project, dep, dep], null, ct);
            await new ResourceCatalog(net).InstallAsync(onlineGame, ResourceType.Mod, [project, dep], null, ct);
            Check(LocalContent.Scan(onlineGame, ResourceType.Mod).Count == 2, "matching cached dependencies work without network");
            Check(!Directory.EnumerateFiles(folder.Root, "*.partial-*", SearchOption.AllDirectories).Any(), "no orphan partial files");
            Check(!PlayerSession.Offline("Alex").Redact("Bearer private-value").Contains("private-value"), "log token redaction");
            await Reject<InvalidOperationException>(() => transport.JsonAsync("https://example.invalid", ct, "dummy"), "API key host restriction");
            await CheckImportedAsync(folder.Root, ct);
            await CheckLoginAsync(ct);
            Console.WriteLine($"{passed} regression checks passed.");
        }
        finally { temporary.Delete(true); }
    }

    private sealed class Callback(Action<WorkStatus> report) : IProgress<WorkStatus>
    {
        public void Report(WorkStatus value) => report(value);
    }

    private static async Task CheckContentBatchAsync(string root, string mod, CancellationToken ct)
    {
        var game = Path.Combine(root, "批量管理 测试");
        var dir = LocalContent.DirectoryFor(game, ResourceType.Mod);
        var second = Path.Combine(root, "Other.JAR");
        var invalid = Path.Combine(root, "Broken.jar");
        Archive(second, ("META-INF/test.txt", "ok"));
        File.WriteAllText(invalid, "bad zip");
        Task Import(params string[] files) => LocalContent.ImportAsync(game, ResourceType.Mod, files, null, ct);
        IReadOnlyList<InstalledContent> Items() => LocalContent.Scan(game, ResourceType.Mod);
        await Reject<InvalidDataException>(() => Import(mod, invalid), "damaged second file prevents whole import");
        await Reject<IOException>(() => Import(mod, Path.Combine(root, "EXAMPLE.JAR")), "case-insensitive duplicate import names");
        Check(Items().Count == 0 && File.Exists(mod), "no partial import and original file retained");
        using var stop = new CancellationTokenSource();
        await Reject<OperationCanceledException>(() => LocalContent.ImportAsync(game, ResourceType.Mod, [mod, second],
            new Callback(value => { if (value.Completed == 1) stop.Cancel(); }), stop.Token), "cancel during batch copy");
        Check(Items().Count == 0 && !Directory.EnumerateDirectories(Path.Combine(game, ".fsm3"), "import-*").Any(), "cancelled import removes staging");

        Directory.CreateDirectory(dir);
        var collision = Path.Combine(dir, Path.GetFileName(second));
        await Reject<IOException>(() => LocalContent.ImportAsync(game, ResourceType.Mod, [mod, second],
            new Callback(value => { if (value.Completed == 1) File.WriteAllText(collision, "external"); }), ct), "file created by another program during copy");
        Check(Items().Count == 1 && !File.Exists(Path.Combine(dir, Path.GetFileName(mod)))
            && File.ReadAllText(collision) == "external", "failed second rename rolls back first and preserves external file");
        File.Delete(collision);
        await Import(mod, second);
        var both = Items();
        Check(both.Count == 2 && both.All(x => x.Enabled), "multi-file import");
        File.WriteAllText(collision + ".disabled", "existing");
        await Reject<IOException>(() => Task.FromResult(LocalContent.SetEnabled(game, ResourceType.Mod, both, false)),
            "disabled-name conflict prevents batch rename");
        Check(Items().Count(x => x.Enabled) == 2 && File.ReadAllText(collision + ".disabled") == "existing", "disable conflict preserves both states");
        File.Delete(collision + ".disabled");
        using (var locked = File.Open(collision, FileMode.Open, FileAccess.Read, FileShare.Read))
            await Reject<IOException>(() => Task.FromResult(LocalContent.SetEnabled(game, ResourceType.Mod,
                both.OrderBy(x => x.FileName == Path.GetFileName(second)), false)), "locked second item reverses earlier disable");
        Check(Items().Count(x => x.Enabled) == 2, "batch disable rollback");
        Check(LocalContent.SetEnabled(game, ResourceType.Mod, Items(), false) == 2 && Items().All(x => !x.Enabled), "disable all selected");
        await Reject<IOException>(() => Import(second), "cannot import disabled duplicate");
        LocalContent.SetEnabled(game, ResourceType.Mod, Items().Take(1), true);
        Check(LocalContent.SetEnabled(game, ResourceType.Mod, Items(), true) == 1 && Items().All(x => x.Enabled), "mixed selection enables only disabled files");
        await Reject<OperationCanceledException>(() => Task.FromResult(LocalContent.Scan(game, ResourceType.Mod, stop.Token)), "cancel obsolete content scan");
    }

    private sealed class Prompt(Action<DevicePrompt> receive) : IProgress<DevicePrompt>
    {
        public void Report(DevicePrompt value) => receive(value);
    }

    private static async Task CheckLoginAsync(CancellationToken ct)
    {
        const string verification = "https://www.microsoft.com/link";
        int prompts = 0, requests = 0;
        string target = verification;
        using var deviceHttp = new HttpClient(new Handler(req =>
        {
            requests++;
            if (!req.RequestUri!.AbsolutePath.EndsWith("/devicecode")) throw new Exception("Unexpected polling after cancellation");
            return Body(System.Text.Json.JsonSerializer.Serialize(new
            {
                verification_uri = target, user_code = "TEST-ONLY", device_code = "not-a-real-device", expires_in = 900
            }));
        }));
        using var deviceAuth = new Accounts(deviceHttp);
        using var cancel = new CancellationTokenSource();
        var prompt = new Prompt(value =>
        {
            if (value.Url != verification || value.UserCode != "TEST-ONLY") throw new Exception("Device prompt mismatch");
            prompts++;
            cancel.Cancel();
        });
        await Reject<OperationCanceledException>(() => deviceAuth.SignInAsync(LauncherSettings.DefaultClientId, prompt, cancel.Token),
            "device authorization can be cancelled at the first prompt");
        Check(prompts == 1 && requests == 1, "one public verification link, no polling after dismissal");
        foreach (string bad in new[] { "https://www.microsoft.com.invalid/link", "https://www.microsoft.com:444/link", "http://www.microsoft.com/link" })
        {
            target = bad;
            await Reject<InvalidDataException>(() => deviceAuth.SignInAsync(LauncherSettings.DefaultClientId, prompt, ct),
                "reject unexpected device verification address " + bad);
        }
        Check(prompts == 1, "untrusted verification links never reach the launcher");
        using var http = new HttpClient(new Handler(req => Body(req.RequestUri!.AbsolutePath switch
        {
            "/consumers/oauth2/v2.0/token" => """{"access_token":"access","refresh_token":"rotated"}""",
            "/user/authenticate" => """{"Token":"xbl"}""",
            "/xsts/authorize" => """{"Token":"xsts","DisplayClaims":{"xui":[{"uhs":"user","xid":"123"}]}}""",
            "/authentication/login_with_xbox" => """{"access_token":"session"}""",
            "/entitlements/mcstore" => """{"items":[{"name":"game_minecraft"}]}""",
            "/minecraft/profile" => """{"name":"Player","id":"5627dd98e6be3c21b8a8e92344183641"}""",
            _ => throw new InvalidOperationException("Unexpected request")
        })));
        using var auth = new Accounts(http);
        var result = await auth.RefreshAsync(LauncherSettings.DefaultClientId, "original", ct);
        Check(result.Session.Name == "Player" && result.Refresh == "rotated" && result.Session.Xuid == "123", "simulated Microsoft refresh, Xbox, XSTS, ownership and profile");
    }
}
