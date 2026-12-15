using System.Diagnostics;
using System.Text;
using System.Threading.Channels;

namespace FSM3.Core;

public sealed record GameExit(int Code, string LogFile, string Summary);

public sealed class RunningGame
{
    private readonly Process process;
    public int ProcessId { get; }
    public string LogFile { get; }
    public Task<GameExit> Completion { get; }

    internal RunningGame(Process process, PlayerSession session, string logFile, string natives,
        IProgress<string>? output)
    {
        this.process = process;
        ProcessId = process.Id;
        LogFile = logFile;
        Completion = ObserveAsync(session, natives, output);
    }

    public void Stop()
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { /* Already exited. */ }
    }

    private async Task<GameExit> ObserveAsync(PlayerSession session, string natives, IProgress<string>? output)
    {
        var tail = new Queue<string>();
        var lines = Channel.CreateBounded<string>(new BoundedChannelOptions(512) { SingleReader = true });
        async Task Pump(StreamReader reader)
        {
            while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
                await lines.Writer.WriteAsync(session.Redact(line)).ConfigureAwait(false);
        }
        async Task ReadBoth()
        {
            try { await Task.WhenAll(Pump(process.StandardOutput), Pump(process.StandardError)).ConfigureAwait(false); }
            finally { lines.Writer.TryComplete(); }
        }
        var reading = ReadBoth();
        StreamWriter? writer = null;
        void CloseLog()
        {
            try { writer?.Dispose(); }
            catch (Exception ex) when (UserFile.StorageError(ex)) { output?.Report("无法写入日志：" + ex.Message); }
            finally { writer = null; }
        }
        try
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogFile)!);
                writer = new StreamWriter(LogFile, false, new UTF8Encoding(false)) { AutoFlush = true };
            }
            catch (Exception ex) when (UserFile.StorageError(ex)) { output?.Report("无法保存日志：" + ex.Message); }
            await foreach (var line in lines.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                if (writer != null)
                {
                    try { await writer.WriteLineAsync(line).ConfigureAwait(false); }
                    catch (Exception ex) when (UserFile.StorageError(ex))
                    {
                        CloseLog();
                        output?.Report("日志写入中断：" + ex.Message);
                    }
                }
                tail.Enqueue(line);
                if (tail.Count > 200) tail.Dequeue();
                output?.Report(line);
            }
            await reading.ConfigureAwait(false);
            await process.WaitForExitAsync().ConfigureAwait(false);
            return new(process.ExitCode, writer == null ? "" : LogFile, Diagnose(process.ExitCode, string.Join('\n', tail)));
        }
        finally
        {
            CloseLog();
            process.Dispose();
            GameLauncher.CleanNatives(natives);
        }
    }

    public static string Diagnose(int exitCode, string text)
    {
        if (exitCode == 0) return "游戏已正常退出。";
        bool Has(string value) => text.Contains(value, StringComparison.OrdinalIgnoreCase);
        if (Has("UnsupportedClassVersionError") || Has("Unsupported major.minor")) return "Java 版本过低。请使用自动选择 Java。";
        if (Has("OutOfMemoryError") || Has("Could not reserve enough space")) return "内存不足。请检查内存分配和 Java 位数。";
        if (Has("GLFW error") || Has("Pixel format not accelerated") || Has("OpenGL error"))
            return "图形环境初始化失败。请检查显卡驱动和 OpenGL 支持。";
        if (Has("Incompatible mod") || Has("ModResolutionException") || Has("Missing or unsupported mandatory dependencies"))
            return "模组版本或前置依赖不兼容。请检查最近安装的模组。";
        if (Has("ClassNotFoundException") || Has("NoClassDefFoundError") || Has("UnsatisfiedLinkError"))
            return "依赖库或模组不完整。请先运行版本修复，再检查模组。";
        if (Has("Unrecognized VM option") || Has("Could not create the Java Virtual Machine"))
            return "Java 虚拟机参数无效。请检查额外 JVM 参数。";
        return $"游戏异常退出，退出码 {exitCode}。请查看启动日志。";
    }
}

public sealed class GameLauncher(GameFolder folder, Network network)
{
    public async Task<RunningGame> StartAsync(string id, LauncherSettings settings, InstanceSettings profile,
        PlayerSession session, IProgress<WorkStatus>? progress, IProgress<string>? output, CancellationToken ct,
        string? server = null, bool demo = false)
    {
        var info = VersionInfo.Resolve(folder, id);
        var java = await new JavaRuntime(folder, network).SelectAsync(info, settings, profile, progress, ct);
        var files = await new GameFiles(folder, network).PrepareLaunchAsync(info, profile.Isolated,
            settings.RepairBeforeLaunch, progress, ct);
        info = files.Version;
        if (!File.Exists(files.Client)) throw new FileNotFoundException("缺少游戏本体，请在版本设置中修复。");
        string natives = Paths.Under(folder.Cache, "natives/" + Guid.NewGuid().ToString("N"));
        string log = Paths.Under(folder.Cache, $"logs/{DateTime.Now:yyyyMMdd-HHmmss-fff}.log");
        try
        {
            progress?.Report(new("准备启动", $"{info.Id} · Java {java.Version}"));
            GameFiles.ExtractNatives(info, natives, ct);
            var start = LaunchArguments.Build(folder, info, java, settings, profile, session, natives, server, demo, files);
            ct.ThrowIfCancellationRequested();
            var process = Process.Start(start) ?? throw new InvalidOperationException("Java 进程未创建。");
            var run = new RunningGame(process, session, log, natives, output);
            try { InstanceSettings.RecordLaunch(folder, id, DateTimeOffset.Now); }
            catch (Exception ex) when (UserFile.StorageError(ex) || ex is InvalidDataException or System.Text.Json.JsonException)
            {
                output?.Report("无法保存上次启动时间：" + ex.Message);
            }
            return run;
        }
        catch { CleanNatives(natives); throw; }
    }

    internal static void CleanNatives(string path)
    {
        if (!Guid.TryParseExact(Path.GetFileName(path), "N", out _) ||
            Path.GetFileName(Path.GetDirectoryName(path)) != "natives") return;
        try { if (Directory.Exists(path)) Directory.Delete(path, true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* DLLs can remain locked on exit. */ }
    }
}
