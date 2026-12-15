using System.ComponentModel;

namespace FSM3.Core;

public static class StorageFailure
{
    public static int Code(Exception error)
    {
        for (Exception? ex = error; ex != null; ex = ex.InnerException)
        {
            int code = ex switch
            {
                UnauthorizedAccessException or System.Security.SecurityException => 5,
                Win32Exception win32 => win32.NativeErrorCode,
                IOException io when ((uint)io.HResult >> 16) == 0x8007 => io.HResult & 0xffff,
                _ => 0
            };
            if (code is 5 or 19 or 32 or 33 or 39 or 112 or 206) return code;
        }
        return 0;
    }

    public static string? Summary(Exception ex) => Code(ex) switch
    {
        5 => "没有访问权限，请查看日志中的路径。",
        19 => "磁盘已写保护，请选择可写的位置。",
        32 or 33 => "文件正被占用，请关闭使用它的程序后重试。",
        39 or 112 => "磁盘空间不足，请腾出空间后重试。",
        206 => "文件路径过长，请改用较短的目录。",
        _ => null
    };

    internal static void DeleteTemporary(string file)
    {
        try { File.Delete(file); }
        catch (Exception e) when (UserFile.StorageError(e)) { /* preserve the original failure */ }
    }

    // MoveFileEx can return ERROR_ACCESS_DENIED for an open destination even on a writable drive.
    // Only reclassify that result when a read-only, exclusive open confirms an actual sharing violation.
    private static Exception DiagnoseMove(Exception failure, string source, string destination)
    {
        if (!OperatingSystem.IsWindows() || Code(failure) != 5) return failure;
        foreach (var path in new[] { destination, source })
        {
            try
            {
                if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReadOnly) != 0) continue;
                using var probe = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.None);
            }
            catch (IOException ex) when (Code(ex) is 32 or 33) { return ex; }
            catch (Exception ex) when (UserFile.StorageError(ex)) { }
        }
        return failure;
    }

    internal static async Task PublishAsync(string source, string destination, bool replace, CancellationToken ct)
    {
        for (int i = 0; ; i++)
        {
            ct.ThrowIfCancellationRequested();
            try { File.Move(source, destination, replace); return; }
            catch (Exception ex) when (UserFile.StorageError(ex))
            {
                var cause = DiagnoseMove(ex, source, destination);
                if (i >= 4 || Code(cause) is not (32 or 33))
                    throw new IOException($"无法保存到 {destination}。{cause.Message}", cause);
                // Retry only the rename. The verified download is already complete.
                await Task.Delay(45 << i, ct);
            }
        }
    }
}
