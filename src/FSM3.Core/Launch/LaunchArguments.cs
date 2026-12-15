using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace FSM3.Core;

public sealed class PlayerSession
{
    public required string Name { get; init; }
    public required string Uuid { get; init; }
    public required LoginKind Kind { get; init; }
    public string AccessToken { get; init; } = "0";
    public string ClientId { get; init; } = "";
    public string Xuid { get; init; } = "0";
    public string SkinUrl { get; init; } = "";
    public string Agent { get; init; } = "";
    public string Authority { get; init; } = "";

    public static bool IsValidOfflineName(string name) => Regex.IsMatch(name.Trim(), @"^[a-zA-Z0-9_]{3,16}$");

    public static PlayerSession Offline(string name)
    {
        name = name.Trim();
        if (!IsValidOfflineName(name))
            throw new InvalidDataException("离线 ID 需要 3 至 16 个字母、数字或下划线。");
        // Java UUID.nameUUIDFromBytes("OfflinePlayer:" + name), not a .NET mixed-endian Guid.
        var bytes = MD5.HashData(Encoding.UTF8.GetBytes("OfflinePlayer:" + name));
        bytes[6] = (byte)((bytes[6] & 0x0f) | 0x30);
        bytes[8] = (byte)((bytes[8] & 0x3f) | 0x80);
        return new() { Name = name, Uuid = Convert.ToHexStringLower(bytes), Kind = LoginKind.Offline };
    }

    public string Redact(string text)
    {
        if (AccessToken.Length > 1) text = text.Replace(AccessToken, "[已隐藏]", StringComparison.Ordinal);
        return Regex.Replace(text, @"(?i)(--accessToken[=,\s]+|Bearer\s+|access_token[=:\s]+)[^,\s\]]+", "$1[已隐藏]");
    }
}

public sealed record ServerAddress(string Host, int Port)
{
    public static ServerAddress Parse(string value)
    {
        value = value.Trim();
        if (value.Length == 0 || value.Length > 300 || value.Any(c => char.IsWhiteSpace(c) || "/\\?#@;".Contains(c)))
            throw new InvalidDataException("请填写服务器域名或 IP，可在末尾添加端口。");
        if (IPAddress.TryParse(value.Trim('[', ']'), out var ip) && value.Count(c => c == ':') > 1)
            return new(ip.ToString(), 25565);
        if (!Uri.TryCreate("tcp://" + value, UriKind.Absolute, out var uri) ||
            string.IsNullOrEmpty(uri.Host) || uri.HostNameType == UriHostNameType.Unknown || uri.Port == 0 ||
            value.EndsWith(':')) throw new InvalidDataException("服务器地址或端口无效。");
        return new(uri.IdnHost, uri.Port < 0 ? 25565 : uri.Port);
    }

    public override string ToString() => (Host.Contains(':') ? "[" + Host + "]" : Host) + (Port == 25565 ? "" : ":" + Port);
}

public static class LaunchArguments
{
    // Quoted values stay one argument even when a Windows path contains spaces.
    public static IReadOnlyList<string> Split(string? input)
    {
        var tokens = new List<string>();
        if (string.IsNullOrWhiteSpace(input)) return tokens;
        var current = new StringBuilder();
        bool quoted = false, started = false;
        for (int i = 0; i < input.Length; i++)
        {
            char c = input[i];
            if (c == '\\' && i + 1 < input.Length && input[i + 1] == '"')
            {
                current.Append('"');
                i++;
            }
            else if (c == '"') quoted = !quoted;
            else if (!quoted && char.IsWhiteSpace(c))
            {
                if (started) tokens.Add(current.ToString());
                current.Clear();
                started = false;
                continue;
            }
            else current.Append(c);
            started = true;
        }
        if (quoted) throw new InvalidDataException("附加启动参数的双引号未闭合。");
        if (started) tokens.Add(current.ToString());
        return tokens;
    }

    public static ProcessStartInfo Build(GameFolder folder, VersionInfo info, JavaInstallation java,
        LauncherSettings settings, InstanceSettings profile, PlayerSession session, string natives,
        string? server = null, bool demo = false, LaunchFiles? files = null)
    {
        files ??= LaunchFiles.Original(folder, info);
        int ram = profile.Ram ?? settings.Ram;
        if (ram is < 512 or > 131072) throw new InvalidDataException("内存须在 512 至 131072 MB 之间。");
        if (java.Architecture == "x86" && ram > 1408) throw new InvalidDataException("32 位 Java 无法使用这么多内存。");
        string game = folder.Game(info.Id, profile.Isolated);
        if (!Directory.Exists(game)) Directory.CreateDirectory(game);
        var features = new HashSet<string>();
        if (settings.Width > 0 && settings.Height > 0 && !settings.FullScreen) features.Add("has_custom_resolution");
        if (demo) features.Add("is_demo_user");
        server = server ?? profile.Server;
        var address = string.IsNullOrWhiteSpace(server) ? null : ServerAddress.Parse(server);
        if (address != null) features.Add("is_quick_play_multiplayer");
        var jars = info.Libraries.Where(l => !l.Native).Select(l => l.File.FileName)
            .Append(files.Client).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        string classPath = string.Join(Path.PathSeparator, jars);
        if (classPath.Length > 24000) classPath = CreateClassPathJar(natives, jars);
        var variables = new Dictionary<string, string>
        {
            ["auth_player_name"] = session.Name,
            ["auth_uuid"] = session.Uuid,
            ["auth_access_token"] = session.AccessToken,
            ["auth_session"] = session.Kind == LoginKind.Offline ? "-" : $"token:{session.AccessToken}:{session.Uuid}",
            ["auth_xuid"] = session.Xuid,
            ["clientid"] = session.ClientId,
            ["client_id"] = session.ClientId,
            ["user_properties"] = "{}",
            ["profile_properties"] = "{}",
            ["user_type"] = session.Kind == LoginKind.Microsoft ? "msa" : "legacy",
            ["version_name"] = info.Id,
            ["version_type"] = info.Type,
            ["launcher_name"] = "FSM3",
            ["launcher_version"] = "3.10",
            ["game_directory"] = game,
            ["assets_root"] = files.Assets,
            ["assets_index_name"] = info.AssetsId,
            ["game_assets"] = Paths.Under(files.Assets, "virtual/" + Paths.Name(info.AssetsId)),
            ["natives_directory"] = natives,
            ["library_directory"] = files.Libraries,
            ["classpath"] = classPath,
            ["classpath_separator"] = Path.PathSeparator.ToString(),
            ["resolution_width"] = settings.Width.ToString(),
            ["resolution_height"] = settings.Height.ToString(),
            ["quickPlayMultiplayer"] = address?.ToString() ?? "",
            ["quickPlayPath"] = Path.Combine(game, "quickPlay", "last.json")
        };
        string Expand(string argument) => Regex.Replace(argument, @"\$\{([^{}]+)\}", match =>
            variables.TryGetValue(match.Groups[1].Value, out var replacement) ? replacement :
                throw new InvalidDataException($"不支持的启动参数 {match.Value}。"));

        var jvm = new List<string>();
        var gameArgs = new List<string>();
        foreach (var layer in info.Layers)
        {
            if (layer.Str("minecraftArguments") is { Length: > 0 } legacy) gameArgs = Split(legacy).ToList();
            jvm.AddRange(VersionRules.Arguments(layer["arguments"]?["jvm"], features));
            gameArgs.AddRange(VersionRules.Arguments(layer["arguments"]?["game"], features));
        }
        if (!jvm.Any(a => a.StartsWith("-Djava.library.path="))) jvm.Add("-Djava.library.path=${natives_directory}");
        if (!jvm.Any(a => a is "-cp" or "-classpath" or "--class-path")) jvm.AddRange(["-cp", "${classpath}"]);
        if (info.Logging is { } logging)
            jvm.Add(logging.Need("argument").Replace("${path}", files.LogConfig ?? GameFiles.LogConfig(folder, logging)));
        jvm.Add("-Dlog4j2.formatMsgNoLookups=true");
        jvm.Add("-Xmx" + ram + "M");
        jvm.AddRange(Split(settings.JvmArguments));
        jvm.AddRange(Split(profile.JvmArguments));
        if (session.Kind == LoginKind.External)
        {
            if (!File.Exists(session.Agent)) throw new InvalidDataException("缺少外置登录组件。");
            jvm.Add("-javaagent:" + session.Agent + "=" + Paths.Https(session.Authority).AbsoluteUri);
        }
        if (features.Contains("has_custom_resolution") && !gameArgs.Contains("--width") && gameArgs.Contains("--username"))
            gameArgs.AddRange(["--width", "${resolution_width}", "--height", "${resolution_height}"]);
        if (settings.FullScreen && !gameArgs.Contains("--fullscreen")) gameArgs.Add("--fullscreen");
        if (address != null && !gameArgs.Contains("--quickPlayMultiplayer"))
            gameArgs.AddRange(["--server", address.Host, "--port", address.Port.ToString()]);
        if (demo && !gameArgs.Contains("--demo")) gameArgs.Add("--demo");
        gameArgs.AddRange(Split(settings.GameArguments));
        gameArgs.AddRange(Split(profile.GameArguments));

        var start = new ProcessStartInfo(java.Executable)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = game,
            RedirectStandardError = true, RedirectStandardOutput = true
        };
        foreach (var arg in jvm)
        {
            string value = arg.StartsWith("-DignoreList=") ? arg.Replace("${version_name}.jar", info.JarId + ".jar") : arg;
            start.ArgumentList.Add(Expand(value));
        }
        start.ArgumentList.Add(info.MainClass);
        foreach (var arg in gameArgs) start.ArgumentList.Add(Expand(arg));
        return start;
    }

    private static string CreateClassPathJar(string directory, string[] files)
    {
        Directory.CreateDirectory(directory);
        string path = Paths.Under(directory, "fsm3-classpath.jar");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        using var writer = new StreamWriter(zip.CreateEntry("META-INF/MANIFEST.MF").Open(), new UTF8Encoding(false));
        writer.Write("Manifest-Version: 1.0\r\n");
        var line = "Class-Path: " + string.Join(" ", files.Select(p => new Uri(p).AbsoluteUri));
        for (var i = 0; i < line.Length; i += 68)
            writer.Write((i == 0 ? "" : " ") + line.Substring(i, Math.Min(68, line.Length - i)) + "\r\n");
        writer.Write("\r\n");
        return path;
    }
}
