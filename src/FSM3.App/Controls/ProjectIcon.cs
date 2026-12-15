using System.Net.Http;
using System.Windows.Media.Imaging;

namespace FSM3;

/// <summary>Small, optional previews. Never send account or API headers to a thumbnail host.</summary>
public sealed class ProjectIcon : Border
{
    private static readonly HttpClient Images = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, MaxConnectionsPerServer = 4,
        PooledConnectionLifetime = TimeSpan.FromMinutes(4)
    }) { Timeout = TimeSpan.FromSeconds(8), MaxResponseContentBufferSize = 1024 * 1024 };

    // Accessed only by the UI thread. A recycled row must never show a previous project's image.
    private static readonly Dictionary<string, BitmapSource> Cache = new();
    private static readonly Queue<string> InsertionOrder = new();
    private CancellationTokenSource? request;

    public ProjectIcon()
    {
        Loaded += (_, _) => Refresh();
        DataContextChanged += (_, _) => Refresh();
        Unloaded += (_, _) => request?.Cancel();
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);
    }

    internal static bool Allowed(Uri url) => url is { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true } &&
        url.UserInfo.Length == 0 && url.IdnHost is "cdn.modrinth.com" or "media.forgecdn.net" or
            "mediafilez.forgecdn.net" or "mediaedge.forgecdn.net";

    private async void Refresh()
    {
        request?.Cancel();
        if (!IsLoaded) return;
        SetResourceReference(BackgroundProperty, "AccentSoft");
        if (Child != null) Child.Visibility = Visibility.Visible;
        if (DataContext is not ProjectHit hit || !Uri.TryCreate(hit.Icon, UriKind.Absolute, out var url) || !Allowed(url)) return;
        if (Cache.TryGetValue(hit.Icon, out var present)) { Display(present); return; }
        using var current = new CancellationTokenSource();
        request = current;
        try
        {
            await Task.Delay(90, current.Token);
            using var query = new HttpRequestMessage(HttpMethod.Get, url);
            query.Headers.UserAgent.ParseAdd(Network.UserAgent);
            using var response = await Images.SendAsync(query, HttpCompletionOption.ResponseContentRead, current.Token);
            if (!response.IsSuccessStatusCode) return;
            var bytes = await response.Content.ReadAsByteArrayAsync(current.Token);
            var bitmap = await Task.Run(() => Decode(bytes), current.Token);
            if (bitmap == null || current.IsCancellationRequested || !ReferenceEquals(hit, DataContext) || !IsLoaded) return;
            if (Cache.TryAdd(hit.Icon, bitmap))
            {
                InsertionOrder.Enqueue(hit.Icon);
                if (InsertionOrder.Count > 80) Cache.Remove(InsertionOrder.Dequeue());
            }
            Display(bitmap);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // An unavailable icon or a missing WebP codec must not affect search or installation.
        }
        finally { if (request == current) request = null; }
    }

    private void Display(BitmapSource image)
    {
        if (Child != null) Child.Visibility = Visibility.Collapsed;
        Background = new ImageBrush(image) { Stretch = Stretch.UniformToFill };
    }

    internal static BitmapSource? Decode(byte[] bytes)
    {
        if (bytes.Length is < 16 or > 1048576) return null;
        using var stream = new MemoryStream(bytes, writable: false);
        var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
        var frame = decoder.Frames[0];
        if (frame.PixelWidth is < 1 or > 2048 || frame.PixelHeight is < 1 or > 2048) return null;
        using var input = new MemoryStream(bytes, writable: false);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.StreamSource = input;
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        if (frame.PixelWidth > 96 || frame.PixelHeight > 96)
        {
            if (frame.PixelWidth >= frame.PixelHeight) bitmap.DecodePixelWidth = 96;
            else bitmap.DecodePixelHeight = 96;
        }
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }
}
