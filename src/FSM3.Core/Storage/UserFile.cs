namespace FSM3.Core;

/// <summary>Each user file can fail over independently, including on a read-only installation.</summary>
public sealed class UserFile
{
    private readonly string[] paths;
    private readonly HashSet<string> unreadable = new(StringComparer.OrdinalIgnoreCase);
    public string Location { get; private set; }

    public UserFile(IEnumerable<string> directories, string name)
    {
        paths = directories.Select(dir => Path.Combine(Path.GetFullPath(dir), Paths.Name(name)))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        Location = paths[0];
    }

    public static bool StorageError(Exception ex) => ex is IOException or UnauthorizedAccessException
        or System.Security.SecurityException;

    private static DateTime Modified(string path)
    {
        try { return File.GetLastWriteTimeUtc(path); }
        catch (Exception ex) when (StorageError(ex)) { return DateTime.MinValue; }
    }

    public T? Read<T>(Func<string, T?> decode, Action<Exception> onFailure) where T : class
    {
        unreadable.Clear();
        foreach (var candidate in paths.OrderByDescending(Modified))
        {
            try
            {
                if ((File.GetAttributes(candidate) & FileAttributes.Directory) != 0) continue;
                var value = decode(candidate);
                if (value == null) continue;
                Location = candidate;
                return value;
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            catch (Exception ex) when (StorageError(ex) || ex is System.Text.Json.JsonException or
                System.Security.Cryptography.CryptographicException or InvalidDataException)
            {
                unreadable.Add(candidate);
                onFailure(ex);
            }
        }
        Location = paths.FirstOrDefault(p => !unreadable.Contains(p)) ?? paths[0];
        return null;
    }

    public void Write(byte[] bytes)
    {
        Exception? last = null;
        foreach (var candidate in paths.Prepend(Location).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (unreadable.Contains(candidate)) continue;
            try
            {
                Data.Write(candidate, bytes);
                Location = candidate;
                return;
            }
            catch (Exception ex) when (StorageError(ex)) { last = ex; }
        }
        throw last ?? new IOException("无法读取原文件，已保留原内容。");
    }
}
