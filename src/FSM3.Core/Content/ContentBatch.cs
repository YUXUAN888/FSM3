using System.IO.Compression;

namespace FSM3.Core;

public static partial class LocalContent
{
    private sealed record MovePlan(string Source, string Target);

    private static void RequireFree(string path)
    {
        if (Path.Exists(path)) throw new IOException($"已存在同名文件或目录：{Path.GetFileName(path)}。原文件已保留。");
    }

    // Stage on the same volume. Only perform fast, non-overwriting renames after the whole batch is ready.
    public static async Task ImportAsync(string game, ResourceType type, IReadOnlyList<string> files,
        IProgress<WorkStatus>? progress, CancellationToken ct)
    {
        if (files.Count == 0) return;
        string dir = DirectoryFor(game, type);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var plans = new List<MovePlan>(files.Count);
        string staging = Paths.Under(game, ".fsm3/import-" + Guid.NewGuid().ToString("N"));
        foreach (string file in files)
        {
            ct.ThrowIfCancellationRequested();
            string name = Path.GetFileName(file);
            Validate(name, type);
            if (!names.Add(name)) throw new IOException($"所选文件中有重复名称：{name}。");
            string target = Paths.Under(dir, name);
            RequireFree(target);
            RequireFree(target + ".disabled");
            plans.Add(new(Paths.Under(staging, name), target));
        }
        Directory.CreateDirectory(staging);
        try
        {
            for (int i = 0; i < files.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                string name = Path.GetFileName(files[i]);
                if (i % Math.Max(1, files.Count / 100) == 0)
                    progress?.Report(new("检查并导入资源", name, i, files.Count));
                await using var input = new FileStream(files[i], FileMode.Open, FileAccess.Read, FileShare.Read,
                    128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                try
                {
                    using var archive = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true);
                    if (!archive.Entries.Any(e => e.Name.Length > 0)) throw new InvalidDataException("压缩包内没有文件。");
                }
                catch (InvalidDataException ex) { throw new InvalidDataException($"无法导入 {name}，请检查压缩包是否完整。", ex); }
                input.Position = 0;
                await using var output = new FileStream(plans[i].Source, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                await input.CopyToAsync(output, ct);
            }
            FinishImport(dir, plans, ct);
            progress?.Report(new("检查并导入资源", "", files.Count, files.Count));
        }
        finally { ClearStaging(staging); }
    }

    internal static async Task InstallAsync(Network network, string game, ResourceType type,
        IReadOnlyList<ResourceFile> files, IProgress<WorkStatus>? progress, CancellationToken ct)
    {
        string dir = DirectoryFor(game, type);
        var transfers = new List<Transfer>();
        var plans = new List<MovePlan>();
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string staging = Paths.Under(game, ".fsm3/import-" + Guid.NewGuid().ToString("N"));
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            Validate(file.FileName, type);
            if (names.TryGetValue(file.FileName, out var hash))
            {
                if (string.Equals(file.Hash, hash, StringComparison.OrdinalIgnoreCase)) continue;
                throw new InvalidDataException($"不同资源使用了相同的文件名：{file.FileName}。");
            }
            names.Add(file.FileName, file.Hash);
            string target = Paths.Under(dir, file.FileName);
            RequireFree(target + ".disabled");
            var item = file.ToTransfer(dir);
            if (await item.ValidAsync(verify: true, ct)) continue;
            RequireFree(target);
            var staged = file.ToTransfer(staging);
            transfers.Add(staged);
            plans.Add(new(staged.FileName, target));
        }
        if (plans.Count == 0) return;
        try
        {
            await network.BatchAsync(transfers, "下载游戏资源", progress, ct, replace: false);
            FinishImport(dir, plans, ct);
        }
        finally { ClearStaging(staging); }
    }

    private static void FinishImport(string dir, List<MovePlan> plans, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Directory.CreateDirectory(dir);
        foreach (var plan in plans) RequireFree(plan.Target + ".disabled");
        ApplyMoves(plans, ct);
    }

    private static void ClearStaging(string staging)
    {
        try { if (Directory.Exists(staging)) Directory.Delete(staging, true); }
        catch (Exception ex) when (UserFile.StorageError(ex)) { /* The originals were never moved. */ }
    }

    public static int SetEnabled(string game, ResourceType type, IEnumerable<InstalledContent> items,
        bool enabled, CancellationToken ct = default)
    {
        string dir = DirectoryFor(game, type);
        var plans = new List<MovePlan>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();
            string file = Paths.Under(dir, Paths.Name(item.FileName));
            bool disabled = file.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase);
            string original = disabled ? file[..^9] : file;
            Validate(Path.GetFileName(original), type);
            if (enabled != disabled || !seen.Add(file)) continue;
            string target = disabled ? original : file + ".disabled";
            if (!File.Exists(file)) throw new FileNotFoundException($"找不到 {item.FileName}，请刷新后重试。");
            RequireFree(target);
            plans.Add(new(file, target));
        }
        ApplyMoves(plans, ct);
        return plans.Count;
    }

    private static void ApplyMoves(List<MovePlan> plans, CancellationToken ct)
    {
        int moved = 0;
        try
        {
            for (; moved < plans.Count; moved++)
            {
                ct.ThrowIfCancellationRequested();
                File.Move(plans[moved].Source, plans[moved].Target, overwrite: false);
            }
        }
        catch (Exception error)
        {
            List<string> pending = [];
            for (int i = moved - 1; i >= 0; i--)
            {
                try { File.Move(plans[i].Target, plans[i].Source, overwrite: false); }
                catch (Exception ex) when (UserFile.StorageError(ex)) { pending.Add(Path.GetFileName(plans[i].Target)); }
            }
            if (pending.Count > 0) throw new IOException("以下文件被占用，未能还原：" + string.Join("、", pending), error);
            throw;
        }
    }
}
