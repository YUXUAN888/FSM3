using System.Diagnostics;

namespace FSM3;

internal enum BrowserResult { Opened, NotAvailable, Delayed, Cancelled }

/// <summary>One launch per click. Never put a login code or clipboard contents in the address.</summary>
internal sealed class Browser(Func<Uri, Task<bool>> launch, Func<Uri, Task> shell, TimeSpan timeout)
{
    internal static Browser Default { get; } = new(LaunchDefaultAsync, LaunchShellAsync, TimeSpan.FromSeconds(8));

    private static async Task<bool> LaunchDefaultAsync(Uri uri) =>
        await Windows.System.Launcher.LaunchUriAsync(uri);

    private static Task LaunchShellAsync(Uri uri) => Task.Run(() =>
    {
        // Use the registered HTTPS handler. Existing browser processes may not return a process handle.
        using var process = Process.Start(new ProcessStartInfo(uri.AbsoluteUri)
        {
            UseShellExecute = true, Verb = "open", ErrorDialog = false
        });
    });

    internal async Task<BrowserResult> OpenAsync(string address, CancellationToken cancellation = default)
    {
        var uri = Paths.Https(address);
        if (cancellation.IsCancellationRequested) return BrowserResult.Cancelled;
        try
        {
            if (await launch(uri).WaitAsync(timeout, cancellation)) return BrowserResult.Opened;
        }
        catch (TimeoutException) { return BrowserResult.Delayed; }
        catch (OperationCanceledException) { return BrowserResult.Cancelled; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Some unpackaged desktop environments have no WinRT activation broker.
            Debug.WriteLine($"System browser activation failed ({ex.HResult:X8}).");
        }

        // Never dispatch a second request on timeout. The first launch can still complete.
        if (cancellation.IsCancellationRequested) return BrowserResult.Cancelled;
        try
        {
            await shell(uri).WaitAsync(timeout, cancellation);
            return BrowserResult.Opened;
        }
        catch (TimeoutException) { return BrowserResult.Delayed; }
        catch (OperationCanceledException) { return BrowserResult.Cancelled; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Debug.WriteLine($"HTTPS shell handler failed ({ex.HResult:X8}).");
            return BrowserResult.NotAvailable;
        }
    }

    private static readonly HashSet<Button> Pending = [];

    internal static async Task FollowAsync(MainWindow owner, Button button, string address)
    {
        if (!Pending.Add(button)) return;
        try
        {
            var status = await Default.OpenAsync(address);
            if (!owner.IsLoaded || !button.IsLoaded || status is BrowserResult.Opened or BrowserResult.Cancelled) return;
            owner.Log(status == BrowserResult.Delayed ? "等待浏览器响应超时。" : "无法调用默认浏览器。");
            Dialogs.Website(owner, address, status);
        }
        finally { Pending.Remove(button); }
    }
}
