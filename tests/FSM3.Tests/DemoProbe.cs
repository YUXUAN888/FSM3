using FSM3.Core;
using System.Diagnostics;

internal static class DemoProbe
{
    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "PostMessageW")]
    private static extern bool PostMessage(IntPtr window, uint message, IntPtr command, IntPtr data);

    // Explicit opt-in graphical integration test. Never use real credentials or existing user saves.
    internal static async Task RunAsync(string directory, string[] ids, LauncherStorage? storage = null)
    {
        var folder = new GameFolder(Path.GetFullPath(directory), storage);
        var guard = Path.GetFullPath(".check") + Path.DirectorySeparatorChar;
        if (!folder.Root.StartsWith(guard, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Demo smoke tests require a disposable folder under .check.");
        using var network = new Network();
        foreach (string id in ids)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
            var log = new DemoOutput();
            var settings = new LauncherSettings { Width = 720, Height = 416, Ram = 2048, DownloadJava = false };
            var run = await new GameLauncher(folder, network).StartAsync(id, settings, new() { Isolated = true },
                PlayerSession.Offline("FSM3Demo"), new ConsoleProgress(), log, timeout.Token, demo: true);
            Console.WriteLine($"Demo {id} started. Log: {run.LogFile}");
            try
            {
                using var process = Process.GetProcessById(run.ProcessId);
                await Task.WhenAny(run.Completion, log.Initialized.Task, Task.Delay(120000, timeout.Token));
                // Legacy LWJGL can discard WM_CLOSE while switching out of the loading screen.
                if (log.Initialized.Task.IsCompleted) await Task.Delay(6500, timeout.Token);
                if (run.Completion.IsCompleted)
                {
                    var exit = await run.Completion;
                    throw new InvalidOperationException($"Premature exit {id}: {exit.Summary}");
                }
                process.Refresh();
                if (process.MainWindowHandle == IntPtr.Zero || !process.Responding || !log.Initialized.Task.IsCompleted)
                    throw new InvalidOperationException($"No responsive initialized game window: {id}.");
                Console.WriteLine($"Verified demo window: {id} · {process.MainWindowTitle}");
                for (var attempt = 0; attempt < 3 && !run.Completion.IsCompleted; attempt++)
                {
                    process.Refresh();
                    if (!process.HasExited && process.MainWindowHandle is var window && window != IntPtr.Zero)
                    {
                        // LWJGL 2 handles the system menu's SC_CLOSE rather than WM_CLOSE.
                        if (attempt == 0 && OperatingSystem.IsWindows()) PostMessage(window, 0x112, 0xF060, 0);
                        else process.CloseMainWindow();
                    }
                    await Task.WhenAny(run.Completion, Task.Delay(12000, timeout.Token));
                }
                if (!run.Completion.IsCompleted) throw new TimeoutException($"Test window did not close for {id}.");
                if ((await run.Completion).Code != 0) throw new InvalidOperationException($"Game exited abnormally: {id}.");
            }
            finally
            {
                if (!run.Completion.IsCompleted) run.Stop();
                Console.WriteLine((await run.Completion).Summary);
            }
        }
    }

    private sealed class DemoOutput : IProgress<string>
    {
        public readonly TaskCompletionSource Initialized = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Report(string text)
        {
            if (text.Contains("Created:", StringComparison.OrdinalIgnoreCase) && text.Contains("atlas", StringComparison.OrdinalIgnoreCase))
                Initialized.TrySetResult();
        }
    }
}
