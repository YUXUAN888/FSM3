using System.Windows.Threading;

namespace FSM3;

// Keep only the on-screen tail here. RunningGame writes the complete redacted stream to disk separately.
internal sealed class GameOutput : IProgress<string>, IDisposable
{
    internal const int Capacity = 800;
    private readonly Queue<string> pending = new(Capacity);
    private readonly Action<string> append;
    private readonly DispatcherTimer timer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(70) };
    private bool closed;

    internal GameOutput(Action<string> append)
    {
        this.append = append;
        timer.Tick += OnTick;
        timer.Start();
    }

    public void Report(string line)
    {
        lock (pending)
        {
            if (closed) return;
            if (pending.Count == Capacity) pending.Dequeue();
            pending.Enqueue($"[{DateTime.Now:HH:mm:ss}] {line}");
        }
    }

    private void OnTick(object? sender, EventArgs e) => Flush();

    internal void Flush()
    {
        string[] batch;
        lock (pending)
        {
            if (pending.Count == 0) return;
            batch = pending.ToArray();
            pending.Clear();
        }
        foreach (string line in batch) append(line);
    }

    public void Dispose()
    {
        timer.Stop();
        timer.Tick -= OnTick;
        lock (pending) closed = true;
        Flush();
    }
}
