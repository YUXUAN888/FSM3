using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FSM3.Core;

public enum DownloadSource { Automatic, Official, Bmcl }
public enum LoginKind { Microsoft, Offline, External }
public enum ThemeMode { Light, Dark, System }
public enum ModLoader { Vanilla, Fabric, Quilt, Forge, NeoForge }

public sealed class LauncherSettings
{
    public List<string> Folders { get; set; } = [];
    public string CurrentFolder { get; set; } = "";
    public Dictionary<string, string> Selections { get; set; } = [];
    public string Player { get; set; } = "Steve";
    public string Skin { get; set; } = "";
    public const string DefaultClientId = "4b0e59e2-35f9-4dfc-8c61-e17b95624fa8";
    private const string PreviousTenantId = "bba622ac-aa01-49e6-b56b-5b92c8efa081";
    public string ClientId { get; set; } = DefaultClientId;
    public string AccountId { get; set; } = "";
    public string ExternalServer { get; set; } = "";
    public LoginKind Login { get; set; } = LoginKind.Offline;
    public int Ram { get; set; } = 4096;
    public int Width { get; set; } = 960;
    public int Height { get; set; } = 540;
    public bool FullScreen { get; set; }
    public bool AutoJava { get; set; } = true;
    public bool DownloadJava { get; set; } = true;
    public string JavaPath { get; set; } = "";
    public bool IsolateNew { get; set; } = true;
    public string JvmArguments { get; set; } = "";
    public string GameArguments { get; set; } = "";
    public bool RepairBeforeLaunch { get; set; } = true;
    public bool MinimizeOnLaunch { get; set; } = true;
    public DownloadSource Source { get; set; }
    public int Parallelism { get; set; } = 8;
    public ThemeMode Theme { get; set; } = ThemeMode.Light;
    public string Accent { get; set; } = "#0067C0";
    public bool Animations { get; set; } = true;
    public bool FollowSystemAnimations { get; set; }
    public string Notes { get; set; } = "";

    [JsonIgnore]
    public string Selection
    {
        get => Selections.GetValueOrDefault(CurrentFolder, "");
        set => Selections[CurrentFolder] = value;
    }

    public void SwitchTo(string folder)
    {
        folder = Paths.GameRoot(folder);
        CurrentFolder = Folders.FirstOrDefault(f => string.Equals(f, folder, StringComparison.OrdinalIgnoreCase)) ?? folder;
        if (!Folders.Contains(CurrentFolder)) Folders.Add(CurrentFolder);
    }

    public void Normalize(string defaultFolder)
    {
        Folders ??= [];
        Selections ??= [];
        Folders = Folders.Where(f => !string.IsNullOrWhiteSpace(f) && Path.IsPathFullyQualified(f) &&
            !f.Contains(';') && !File.Exists(f)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        SwitchTo(Folders.Contains(CurrentFolder) ? CurrentFolder : Folders.FirstOrDefault() ?? defaultFolder);
        Ram = Math.Clamp(Ram, 512, 131072);
        Width = Math.Clamp(Width, 320, 16384);
        Height = Math.Clamp(Height, 240, 16384);
        Parallelism = Math.Clamp(Parallelism, 1, 32);
        if (!Enum.IsDefined(Login)) Login = LoginKind.Offline;
        if (!Enum.IsDefined(Theme)) Theme = ThemeMode.Light;
        if (!Enum.IsDefined(Source)) Source = DownloadSource.Automatic;
        Player ??= "Steve";
        ClientId = NormalizeClientId(ClientId);
        foreach (var key in Selections.Keys.ToArray())
        {
            try { Paths.Name(Selections[key]); }
            catch (InvalidDataException) { Selections[key] = ""; }
        }
        JavaPath ??= "";
        JvmArguments ??= "";
        GameArguments ??= "";
        ExternalServer ??= "";
        Skin ??= "";
        AccountId ??= "";
        Accent ??= "#0067C0";
        Notes ??= "";
    }

    internal static string NormalizeClientId(string? value)
    {
        if (!Guid.TryParse(value, out var id) || id == Guid.Empty || id == Guid.Parse(PreviousTenantId))
            return DefaultClientId;
        return id.ToString("D");
    }
}

public sealed class InstanceSettings
{
    public string Description { get; set; } = "";
    public string Icon { get; set; } = "";
    public bool Isolated { get; set; }
    public int? Ram { get; set; }
    public string JavaPath { get; set; } = "";
    public string JvmArguments { get; set; } = "";
    public string GameArguments { get; set; } = "";
    public string Server { get; set; } = "";
    public DateTimeOffset? LastPlayed { get; set; }

    public static InstanceSettings Read(GameFolder folder, string id)
    {
        var path = folder.Profile(id);
        if (File.Exists(path))
            return JsonSerializer.Deserialize<InstanceSettings>(Data.ReadText(path), Data.Options)
                ?? throw new InvalidDataException("版本设置为空。");
        var old = LegacyIni.Load(Paths.Under(folder.Version(id), "FSM/Banner.inif"));
        return new()
        {
            Isolated = new[] { "saves", "mods", "resourcepacks" }.Any(d => Directory.Exists(Path.Combine(folder.Version(id), d))),
            Description = old.GetValueOrDefault("config/bio", ""),
            Icon = old.GetValueOrDefault("config/icon", "")
        };
    }

    private static readonly Lock WriteLock = new();

    public void Save(GameFolder folder, string id)
    {
        lock (WriteLock)
        {
            if (File.Exists(folder.Profile(id))) LastPlayed = Read(folder, id).LastPlayed;
            Data.Save(folder.ProfileForWrite(id), this);
        }
    }

    // Java setup and downloads can outlast an edit to the profile. Only update the timestamp.
    public static void RecordLaunch(GameFolder folder, string id, DateTimeOffset started)
    {
        lock (WriteLock)
        {
            var latest = Read(folder, id);
            latest.LastPlayed = started;
            Data.Save(folder.ProfileForWrite(id), latest);
        }
    }
}

public sealed class SettingsStore
{
    private readonly string baseDirectory;
    private readonly UserFile file;
    private byte[]? saved;
    public IReadOnlyList<string> Directories { get; }
    private readonly LauncherStorage launcherStorage;
    public GameFolder GameFolder(string path) => new(path, launcherStorage);
    public string DirectoryPath => Path.GetDirectoryName(FilePath)!;
    public string FilePath => file.Location;
    public string? Notice { get; private set; }
    public string DefaultFolder
    {
        get
        {
            var preferred = Path.Combine(baseDirectory, ".minecraft");
            if (!preferred.Contains(';') && !File.Exists(preferred)) return preferred;
            var global = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ".minecraft");
            if (launcherStorage.SearchDefaultRuntime && Path.IsPathFullyQualified(global) && !global.Contains(';') && !File.Exists(global)) return global;
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FSM3", "Minecraft");
        }
    }

    public SettingsStore(string directory, string baseDirectory, string? fallbackDirectory = null, string? localDirectory = null,
        bool detectSystemGame = false)
    {
        this.baseDirectory = Path.GetFullPath(baseDirectory);
        Directories = new[] { directory, fallbackDirectory, localDirectory }.OfType<string>()
            .Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        file = new(Directories, "settings.json");
        // Keep large downloads out of roaming profiles. Portable mode prefers the directory beside the EXE.
        launcherStorage = new LauncherStorage(detectSystemGame && Directories.Count > 1
            ? Directories.Skip(1).Append(Directories[0]) : Directories, detectSystemGame);
    }

    public LauncherSettings Load()
    {
        saved = null;
        Notice = null;
        var cfg = file.Read<LauncherSettings>(path =>
        {
            using var input = File.OpenRead(path);
            try
            {
                using var reader = new StreamReader(input, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
                var content = reader.ReadToEnd();
                var value = JsonSerializer.Deserialize<LauncherSettings>(content, Data.Options) ?? throw new JsonException();
                value.Normalize(DefaultFolder);
                saved = Encoding.UTF8.GetBytes(content);
                return value;
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException or ArgumentException)
            {
                // A corrupt copy can remain newer than the last good settings in another location.
                // Keep only one backup per distinct byte sequence, even across repeated restarts.
                input.Position = 0;
                var digest = SHA256.HashData(input);
                string backup = path + "." + Convert.ToHexString(digest)[..16] + ".bak";
                if (File.Exists(backup))
                {
                    using var previous = File.OpenRead(backup);
                    if (SHA256.HashData(previous).AsSpan().SequenceEqual(digest)) return null;
                    // Never overwrite a backup that someone edited or that was only partially written.
                    backup = path + "." + Guid.NewGuid().ToString("N") + ".bak";
                }
                File.Copy(path, backup);
                Notice = $"配置损坏，已备份为 {Path.GetFileName(backup)}。";
                return null;
            }
        }, _ => Notice = "原配置暂时不可读，已保留原文件并尝试其他位置。");
        if (cfg != null) return cfg;

        cfg = new();
        cfg.SwitchTo(DefaultFolder);
        var global = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ".minecraft");
        if (launcherStorage.SearchDefaultRuntime && !Directory.Exists(Path.Combine(DefaultFolder, "versions")) &&
            Directory.Exists(Path.Combine(global, "versions")))
            cfg.SwitchTo(global);
        else if (!Directory.Exists(Path.Combine(DefaultFolder, "versions")) && !CanCreateGameFolder())
        {
            if (launcherStorage.SearchDefaultRuntime && Path.IsPathFullyQualified(global) && !File.Exists(global) && !global.Contains(';'))
                cfg.SwitchTo(global);
        }
        var old = LegacyIni.Load(Path.Combine(baseDirectory, "FSM", "FSM.slx"));
        if (old.Count > 0)
        {
            if (old.GetValueOrDefault("Color/ZT") == "Dark") cfg.Theme = ThemeMode.Dark;
            if (int.TryParse(old.GetValueOrDefault("RAM/RAMW"), out int ram)) cfg.Ram = ram;
            if (old.GetValueOrDefault("DownloadSC/type") == "BMCLAPI") cfg.Source = DownloadSource.Bmcl;
            if (old.GetValueOrDefault("DownloadSC/type") == "Minecraft") cfg.Source = DownloadSource.Official;
            foreach (var (key, value) in old)
                if (key.StartsWith("VPath/", StringComparison.OrdinalIgnoreCase) && Path.IsPathFullyQualified(value) &&
                    !value.Contains(';') && Directory.Exists(value) && !cfg.Folders.Contains(value)) cfg.Folders.Add(value);
            var path = old.GetValueOrDefault("VPath/" + old.GetValueOrDefault("Vlist/Path"), DefaultFolder);
            if (cfg.Folders.Contains(path)) cfg.SwitchTo(path);
            var selected = old.GetValueOrDefault("Vlist/V", "");
            if (!string.IsNullOrWhiteSpace(selected) && !int.TryParse(selected, out _) &&
                new GameFolder(cfg.CurrentFolder).Installed().Contains(selected)) cfg.Selection = selected;
            Notice ??= "已导入旧版游戏目录和通用设置。请检查当前版本，旧版数字序号不能可靠对应版本名。";
        }
        cfg.Normalize(DefaultFolder);
        return cfg;
    }

    private bool CanCreateGameFolder()
    {
        // Never disturb existing installations. Probe only a fresh default location.
        if (Directory.Exists(DefaultFolder) || !Directory.Exists(baseDirectory)) return true;
        try
        {
            using var probe = new FileStream(Path.Combine(baseDirectory, ".fsm-write-" + Guid.NewGuid().ToString("N")),
                FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            return true;
        }
        catch (Exception ex) when (UserFile.StorageError(ex)) { return false; }
    }

    public void Save(LauncherSettings settings)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(settings, Data.Options);
        if (saved != null && bytes.AsSpan().SequenceEqual(saved) && File.Exists(FilePath)) return;
        file.Write(bytes);
        saved = bytes;
    }
}

internal static class LegacyIni
{
    internal static Dictionary<string, string> Load(string path)
    {
        try { return Parse(path); }
        catch (Exception ex) when (UserFile.StorageError(ex)) { return new(StringComparer.OrdinalIgnoreCase); }
    }

    private static Dictionary<string, string> Parse(string path)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(path) || new FileInfo(path).Length > 1024 * 1024) return values;
        string text;
        try { text = Data.ReadText(path, new UTF8Encoding(false, true)); }
        catch (DecoderFallbackException)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            text = Data.ReadText(path, Encoding.GetEncoding(936));
        }
        var section = "";
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith('[') && line.EndsWith(']')) section = line[1..^1];
            else if (line.IndexOf('=') is int pos and > 0 && line[0] is not ';' and not '#')
                values[section + "/" + line[..pos].Trim()] = line[(pos + 1)..].Trim();
        }
        return values;
    }
}
