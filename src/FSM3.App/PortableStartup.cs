#if FSM_PORTABLE_RUNTIME
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace FSM3;

/// <summary>Resolve the five WPF native dependencies before loading any WPF types.</summary>
internal static class PortableStartup
{
    private static readonly string[] Libraries =
    [
        "vcruntime140_cor3.dll", "D3DCompiler_47_cor3.dll", "PresentationNative_cor3.dll",
        "wpfgfx_cor3.dll", "PenImc_cor3.dll"
    ];

    [STAThread]
    public static int Main()
    {
        try { PrepareRuntime(); }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException or
                                      DllNotFoundException or BadImageFormatException or InvalidDataException)
        {
            MessageBoxW(IntPtr.Zero, "无法准备界面运行库。请将 FSM3.10.exe 放在当前用户可写的目录中再打开。\n\n" +
                error.Message, "FSM3.10", 0x10);
            return 1;
        }
        return RunApplication();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunApplication()
    {
        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }

    private static void PrepareRuntime()
    {
        var assembly = typeof(PortableStartup).Assembly;
        var files = Libraries.Select(name =>
        {
            using var input = assembly.GetManifestResourceStream("FSM3.Desktop." + name)
                ?? throw new InvalidDataException($"缺少 {name}。请使用完整的单文件发行版。");
            var bytes = new byte[checked((int)input.Length)];
            input.ReadExactly(bytes);
            return (name, bytes, hash: SHA256.HashData(bytes));
        }).ToArray();
        string version = Convert.ToHexString(SHA256.HashData(files.SelectMany(f => f.hash).ToArray()))[..24];
        // Use a system installation only when every file matches the bundled runtime byte for byte.
        // No installation is required. The package carries its own known-good copies.
        string system = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "dotnet", "shared", "Microsoft.WindowsDesktop.App", Environment.Version.ToString(3));
        var candidates = new[]
        {
            (root: system, cache: false),
            (root: Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FSM3"), cache: true),
            (root: Path.Combine(AppContext.BaseDirectory, "FSM"), cache: true)
        };
        if (File.Exists(Path.Combine(AppContext.BaseDirectory, "FSM3.portable")))
            (candidates[0], candidates[2]) = (candidates[2], candidates[0]);
        Exception? failure = null;
        foreach (var (root, cache) in candidates)
        {
            if (!Path.IsPathFullyQualified(root) || (!cache && !Directory.Exists(root))) continue;
            var handles = new List<FileStream>();
            try
            {
                string runtime = cache ? Paths.Under(root, "Runtime/" + version) : root;
                if (cache) Directory.CreateDirectory(runtime);
                foreach (var (name, bytes, hash) in files)
                {
                    var path = Paths.Under(runtime, name);
                    var file = TryOpen(path, hash);
                    if (file == null && cache)
                    {
                        try { Data.Write(path, bytes); }
                        catch (IOException) when (File.Exists(path)) { /* another instance may have populated it */ }
                        file = TryOpen(path, hash);
                    }
                    if (file == null) throw new InvalidDataException($"运行库校验失败，{name}。");
                    handles.Add(file);
                }
                foreach (var file in handles)
                    NativeLibrary.Load(file.Name, assembly, DllImportSearchPath.System32 | DllImportSearchPath.UseDllDirectoryForDependencies);
                return;
            }
            catch (Exception ex) when (UserFile.StorageError(ex) || ex is InvalidDataException)
            {
                failure = ex;
            }
            finally { foreach (var handle in handles) handle.Dispose(); }
        }
        throw failure ?? new IOException("没有可用的运行库目录。");
    }

    private static FileStream? TryOpen(string path, byte[] expected)
    {
        if (!File.Exists(path)) return null;
        var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (SHA256.HashData(file).SequenceEqual(expected)) return file;
        }
        catch { file.Dispose(); throw; }
        file.Dispose();
        return null;
    }

    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr parent, string text, string title, uint type);
}
#endif
