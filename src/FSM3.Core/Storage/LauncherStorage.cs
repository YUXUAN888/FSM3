using System.Security.Cryptography;
using System.Text;

namespace FSM3.Core;

/// <summary>Launcher-managed files live outside the game, with a shared Java pool and per-root caches.</summary>
public sealed class LauncherStorage
{
    private readonly string[] directories;
    internal bool SearchDefaultRuntime { get; }

    public LauncherStorage(IEnumerable<string> directories, bool searchDefaultRuntime = false)
    {
        this.directories = directories.Where(p => Path.IsPathFullyQualified(p) && !p.Contains(';'))
            .Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        SearchDefaultRuntime = searchDefaultRuntime;
    }

    internal static string Key(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value.ToUpperInvariant())))[..24];

    internal IEnumerable<string> Candidates(string relative)
    {
        foreach (var root in directories)
        {
            string path;
            try { path = Paths.Under(root, "LauncherData/" + relative); }
            catch (Exception e) when (UserFile.StorageError(e) || e is InvalidDataException) { continue; }
            yield return path;
        }
    }

    // Never test permissions by creating files in a game folder. A directory can be readable
    // yet reject creation, rename or deletion (for example an externally managed location).
    internal string Writable(string relative)
    {
        Exception? last = null;
        foreach (var path in Candidates(relative))
        {
            try
            {
                Directory.CreateDirectory(path);
                using var probe = new FileStream(Path.Combine(path, ".probe-" + Guid.NewGuid().ToString("N")),
                    FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
                probe.WriteByte(0);
                return path;
            }
            catch (Exception ex) when (UserFile.StorageError(ex)) { last = ex; }
        }
        throw new IOException("无法写入 FSM 的本机数据目录。请检查启动器配置位置的写入权限和剩余空间。" +
            (last == null ? "" : " " + last.Message), last);
    }
}
