using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FSM3.Core;

public sealed record Transfer(string Url, string FileName, string Hash = "", long Size = 0,
    IReadOnlyList<string>? Alternatives = null)
{
    public static Transfer From(JsonNode info, string fileName) =>
        new(info.Need("url"), fileName, info.Str("sha512", info.Str("sha256", info.Str("sha1"))), info.Num("size"));

    public async Task<bool> ValidAsync(bool verify, CancellationToken ct)
    {
        var file = new FileInfo(FileName);
        if (!file.Exists || (Size > 0 && Size != file.Length) || (file.Length == 0 && Hash.Length == 0)) return false;
        if (Hash.Length > 0 && (verify || file.Length == 0))
            return string.Equals(await Data.DigestAsync(FileName, Hash.Length, ct), Hash, StringComparison.OrdinalIgnoreCase);
        return true;
    }
}

public sealed record WorkStatus(string Stage, string Detail = "", int Completed = 0, int Total = 0,
    long Bytes = 0, double BytesPerSecond = 0)
{
    public double Percent => Total <= 0 ? 0 : Math.Clamp(100.0 * Completed / Total, 0, 100);
}

public static class Mirrors
{
    public const string Bmcl = "https://bmclapi2.bangbang93.com";
    public static string? Mirror(Uri url)
    {
        string path = url.AbsolutePath;
        return url.Host.ToLowerInvariant() switch
        {
            "launchermeta.mojang.com" or "launcher.mojang.com" or
            "piston-meta.mojang.com" or "piston-data.mojang.com" => Bmcl + path,
            "resources.download.minecraft.net" => Bmcl + "/assets" + path,
            "libraries.minecraft.net" or "maven.minecraftforge.net" or "maven.fabricmc.net" => Bmcl + "/maven" + path,
            "maven.neoforged.net" when path.StartsWith("/releases/") => Bmcl + "/maven" + path[9..],
            "meta.fabricmc.net" => Bmcl + "/fabric-meta" + path,
            _ => null
        };
    }

    public static IEnumerable<Uri> Candidates(string url, DownloadSource mode)
    {
        var original = Paths.Https(url);
        string? mirror = mode == DownloadSource.Official ? null : Mirror(original);
        if (mode == DownloadSource.Bmcl && mirror != null) yield return new(mirror);
        yield return original;
        if (mode == DownloadSource.Automatic && mirror != null) yield return new(mirror);
    }
}

/// <summary>One pooled transport for public metadata and files. Account requests use a separate client.</summary>
public sealed partial class Network : IDisposable
{
    public const string UserAgent = "FSM3/3.10 (https://github.com/YUXUAN888/FSM3)";
    private readonly HttpClient http;
    private readonly bool ownsClient;
    public DownloadSource Source { get; }
    public int Threads { get; }

    public Network(DownloadSource source = DownloadSource.Automatic, int threads = 8, HttpClient? client = null)
    {
        Source = source;
        Threads = Math.Clamp(threads, 1, 32);
        slots = new SemaphoreSlim(Threads);
        ownsClient = client == null;
        http = client ?? new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(8),
            PooledConnectionLifetime = TimeSpan.FromMinutes(8),
            MaxConnectionsPerServer = Threads,
            UseCookies = false
        }) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public void Dispose() { slots.Dispose(); if (ownsClient) http.Dispose(); }

    internal static HttpRequestMessage Request(Uri uri)
    {
        var message = new HttpRequestMessage(HttpMethod.Get, uri);
        message.Headers.UserAgent.ParseAdd(UserAgent);
        return message;
    }

    private static bool Recoverable(Exception ex, CancellationToken ct) =>
        !ct.IsCancellationRequested && StorageFailure.Code(ex) == 0 && ex is HttpRequestException or IOException or InvalidDataException
            or OperationCanceledException or JsonException;

    public async Task<T> ReadAsync<T>(string url, Func<string, T> parse, CancellationToken ct,
        string? apiKey = null, bool allowMirror = true)
    {
        if (apiKey != null && Paths.Https(url).Host != "api.curseforge.com")
            throw new InvalidOperationException("CurseForge API 地址不正确。");
        Exception? last = null;
        var candidates = Mirrors.Candidates(url, allowMirror ? Source : DownloadSource.Official).ToArray();
        for (int attempt = 0; attempt < Math.Max(2, candidates.Length); attempt++)
        {
            var uri = candidates[attempt % candidates.Length];
            using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timer.CancelAfter(TimeSpan.FromSeconds(30));
            try
            {
                using var request = Request(uri);
                if (apiKey != null) request.Headers.Add("x-api-key", apiKey);
                using var keyClient = apiKey != null && ownsClient
                    ? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) : null;
                using var response = await (keyClient ?? http).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timer.Token);
                response.EnsureSuccessStatusCode();
                await response.Content.LoadIntoBufferAsync(32 * 1024 * 1024, timer.Token);
                return parse(await response.Content.ReadAsStringAsync(timer.Token));
            }
            catch (Exception ex) when (Recoverable(ex, ct))
            {
                last = ex;
                if (candidates.Length == 1 && ex is HttpRequestException { StatusCode: HttpStatusCode.Forbidden
                    or HttpStatusCode.Unauthorized or HttpStatusCode.NotFound }) break;
            }
        }
        ct.ThrowIfCancellationRequested();
        throw Error(Paths.Https(url).Host, last!);
    }

    private static IOException Error(string name, Exception ex)
    {
        string reason = ex switch
        {
            OperationCanceledException => "请求超时",
            HttpRequestException { StatusCode: { } code } => $"HTTP {(int)code} {code}",
            HttpRequestException e => e.HttpRequestError switch
            {
                HttpRequestError.NameResolutionError => "无法解析域名",
                HttpRequestError.SecureConnectionError => "无法建立安全连接",
                _ => "连接失败"
            },
            JsonException => "返回的数据格式异常",
            _ => ex.Message
        };
        return new IOException($"{name} · {reason.TrimEnd('。')}。请检查网络或在设置中切换下载源。", ex);
    }

    public Task<JsonNode> JsonAsync(string url, CancellationToken ct, string? apiKey = null) =>
        ReadAsync(url, Data.Parse, ct, apiKey);

    public async Task<bool> FetchAsync(Transfer item, CancellationToken ct, bool verify = true,
        Action<int>? received = null, bool replace = true)
    {
        ct.ThrowIfCancellationRequested();
        if (await item.ValidAsync(verify, ct)) return false;
        if (!replace && File.Exists(item.FileName))
            throw new IOException($"已存在同名文件 {Path.GetFileName(item.FileName)}，请先备份或移走该文件。");
        if (item.Hash.Length != 0 && (item.Hash.Length is not (40 or 64 or 128) || !item.Hash.All(Uri.IsHexDigit)))
            throw new InvalidDataException($"文件校验值错误：{Path.GetFileName(item.FileName)}");
        if (string.IsNullOrEmpty(item.Url))
            throw new FileNotFoundException($"缺少本地文件 {Path.GetFileName(item.FileName)}，请重新安装对应加载器。");
        var candidates = new[] { item.Url }.Concat(item.Alternatives ?? [])
            .SelectMany(url => Mirrors.Candidates(url, Source)).Distinct().ToArray();
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(item.FileName))!);
        string temp = item.FileName + ".partial-" + Guid.NewGuid().ToString("N");
        Exception? last = null;
        try
        {
            for (var attempt = 0; attempt < Math.Max(3, candidates.Length); attempt++)
            {
                ct.ThrowIfCancellationRequested();
                var uri = candidates[attempt % candidates.Length];
                try
                {
                    if (attempt > 0 || !await TrySegmentedAsync(item, uri, temp, received, ct))
                    {
                        await slots.WaitAsync(ct);
                        try { await DownloadAsync(item, uri, temp, received, ct); }
                        finally { slots.Release(); }
                    }
                    ct.ThrowIfCancellationRequested();
                    await StorageFailure.PublishAsync(temp, item.FileName, replace, ct);
                    if (Segmentable(item)) DiscardParts(item);
                    return true;
                }
                catch (Exception ex) when (Recoverable(ex, ct))
                {
                    last = ex;
                    if (attempt + 1 >= candidates.Length && ex is HttpRequestException
                        { StatusCode: HttpStatusCode.NotFound or HttpStatusCode.Forbidden }) break;
                    if (attempt + 1 >= candidates.Length) await Task.Delay(250 * (attempt + 1), ct);
                }
            }
            throw Error($"{Path.GetFileName(item.FileName)} ({candidates[0].Host})", last!);
        }
        finally { StorageFailure.DeleteTemporary(temp); }
    }

    private async Task DownloadAsync(Transfer item, Uri uri, string temp, Action<int>? received, CancellationToken ct)
    {
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timer.CancelAfter(TimeSpan.FromSeconds(35));
        using var request = Request(uri);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timer.Token);
        response.EnsureSuccessStatusCode();
        long expected = item.Size > 0 ? item.Size : response.Content.Headers.ContentLength ?? 0;
        if (expected > 4L * 1024 * 1024 * 1024) throw new InvalidDataException("单个下载文件过大。");
        using var hash = IncrementalHash.CreateHash(item.Hash.Length switch
        {
            40 => HashAlgorithmName.SHA1, 128 => HashAlgorithmName.SHA512, _ => HashAlgorithmName.SHA256
        });
        await using var input = await response.Content.ReadAsStreamAsync(timer.Token);
        await using var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None,
            65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            long total = 0;
            while (true)
            {
                timer.CancelAfter(TimeSpan.FromSeconds(35));
                var count = await input.ReadAsync(buffer, timer.Token);
                if (count == 0) break;
                total += count;
                if (total > (expected > 0 ? expected : 4L * 1024 * 1024 * 1024))
                    throw new InvalidDataException("下载超出清单大小。");
                hash.AppendData(buffer, 0, count);
                await output.WriteAsync(buffer.AsMemory(0, count), ct);
                received?.Invoke(count);
            }
            if ((total == 0 && item.Hash.Length == 0) || (expected > 0 && total != expected))
                throw new InvalidDataException("下载长度与清单不一致。");
            if (item.Hash.Length > 0 && !string.Equals(Convert.ToHexString(hash.GetHashAndReset()), item.Hash,
                StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("文件校验未通过。");
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    public async Task BatchAsync(IEnumerable<Transfer> jobs, string stage, IProgress<WorkStatus>? progress,
        CancellationToken ct, bool verify = true, bool replace = true)
    {
        var list = new Dictionary<string, Transfer>(StringComparer.OrdinalIgnoreCase);
        foreach (var job in jobs)
        {
            if (list.TryGetValue(job.FileName, out var prev) && prev.Hash.Length != 0 &&
                job.Hash.Length != 0 && !string.Equals(prev.Hash, job.Hash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"清单文件冲突：{Path.GetFileName(job.FileName)}");
            if (prev == null || job.Hash.Length != 0) list[job.FileName] = job;
        }
        var clock = Stopwatch.StartNew();
        int completed = 0;
        long bytes = 0, lastTick = 0;
        void Report(string name, bool force = false)
        {
            if (progress == null) return;
            long now = clock.ElapsedMilliseconds, last = Volatile.Read(ref lastTick);
            if (!force && (now - last < 125 || Interlocked.CompareExchange(ref lastTick, now, last) != last)) return;
            long size = Interlocked.Read(ref bytes);
            progress.Report(new(stage, name, Volatile.Read(ref completed), list.Count, size, size / Math.Max(0.1, clock.Elapsed.TotalSeconds)));
        }
        Report("", true);
        await Parallel.ForEachAsync(list.Values,
            new ParallelOptions { MaxDegreeOfParallelism = Threads, CancellationToken = ct }, async (job, token) =>
        {
            string name = Path.GetFileName(job.FileName);
            await FetchAsync(job, token, verify, n => { Interlocked.Add(ref bytes, n); Report(name); }, replace);
            Interlocked.Increment(ref completed);
            Report(name);
        });
        Report("", true);
    }
}
