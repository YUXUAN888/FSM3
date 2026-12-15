using System.Buffers;
using System.Net;
using System.Net.Http.Headers;

namespace FSM3.Core;

public sealed partial class Network
{
    private const int ChunkSize = 4 * 1024 * 1024;
    private readonly SemaphoreSlim slots;
    private bool Segmentable(Transfer item) => Threads > 1 && item.Size is >= 8388608 and <= 4294967296 &&
        item.Hash.Length is 40 or 64 or 128;
    private static string Part(Transfer item, int index) => Path.Combine(Path.GetDirectoryName(item.FileName)!,
        $".fsm-{item.Hash}-{index}.chunk");
    private static int ChunkCount(Transfer item) => (int)((item.Size + ChunkSize - 1) / ChunkSize);

    private static void DiscardParts(Transfer item)
    {
        for (int i = 0; i < ChunkCount(item); i++)
        {
            try { File.Delete(Part(item, i)); }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException) { /* May be used by another instance. */ }
        }
    }

    // Only completed ranges survive interruption. Joining always requires a full-file hash check.
    private async Task<bool> TrySegmentedAsync(Transfer item, Uri uri, string temp, Action<int>? received, CancellationToken ct)
    {
        if (!Segmentable(item)) return false;
        int count = ChunkCount(item);
        async Task<bool> FetchPartAsync(int index, CancellationToken token)
        {
            var start = (long)index * ChunkSize;
            var length = Math.Min(item.Size - start, ChunkSize);
            var dest = Part(item, index);
            if (File.Exists(dest) && new FileInfo(dest).Length == length && !File.GetAttributes(dest).HasFlag(FileAttributes.ReparsePoint))
                return true;
            var scratch = temp + "-" + index;
            await slots.WaitAsync(token);
            try
            {
                using var timer = CancellationTokenSource.CreateLinkedTokenSource(token);
                timer.CancelAfter(TimeSpan.FromSeconds(25));
                using var request = Request(uri);
                request.Headers.Range = new RangeHeaderValue(start, start + length - 1);
                request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("identity"));
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timer.Token);
                var range = response.Content.Headers.ContentRange;
                if (response.StatusCode != HttpStatusCode.PartialContent || range == null || range.From != start ||
                    range.To != start + length - 1 || range.Length != item.Size) return false;

                await using (var input = await response.Content.ReadAsStreamAsync(timer.Token))
                await using (var output = new FileStream(scratch, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
                {
                    byte[] buffer = ArrayPool<byte>.Shared.Rent(65536);
                    try
                    {
                        while (output.Position < length)
                        {
                            timer.CancelAfter(TimeSpan.FromSeconds(25));
                            int n = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(length - output.Position, buffer.Length)), timer.Token);
                            if (n == 0) return false;
                            await output.WriteAsync(buffer.AsMemory(0, n), token);
                            received?.Invoke(n);
                        }
                    }
                    finally { ArrayPool<byte>.Shared.Return(buffer); }
                }
                await StorageFailure.PublishAsync(scratch, dest, true, token);
                return true;
            }
            finally { slots.Release(); StorageFailure.DeleteTemporary(scratch); }
        }
        try
        {
            if (!await FetchPartAsync(0, ct)) return false;
            await Parallel.ForEachAsync(Enumerable.Range(1, count - 1), new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Min(4, Threads), CancellationToken = ct
            }, async (i, token) =>
            {
                if (!await FetchPartAsync(i, token)) throw new IOException("服务器不支持分段下载。");
            });
            await using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 131072, true))
            {
                for (int i = 0; i < count; i++)
                {
                    await using var source = File.OpenRead(Part(item, i));
                    await source.CopyToAsync(output, ct);
                }
            }
            if (await (item with { FileName = temp }).ValidAsync(true, ct)) return true;
            DiscardParts(item);
        }
        catch (Exception ex) when (Recoverable(ex, ct)) { /* Retry as a normal, fully verified download. */ }
        return false;
    }
}
