using System.Diagnostics;
using System.Windows.Media.Imaging;

namespace FSM3;

internal static class Desktop
{
    public static void OpenFolder(string path)
    {
        Directory.CreateDirectory(path);
        Process.Start(new ProcessStartInfo("explorer.exe") { UseShellExecute = false, ArgumentList = { Path.GetFullPath(path) } });
    }

    public static string Size(long bytes) => bytes switch
    {
        < 1024 => bytes + " B", < 1048576 => $"{bytes / 1024.0:0.#} KB", < 1073741824 => $"{bytes / 1048576.0:0.#} MB",
        _ => $"{bytes / 1073741824.0:0.##} GB"
    };

    public static string Icon(string key, ModLoader loader = ModLoader.Vanilla)
    {
        string image = key switch
        {
            "YB" => "ClassicGrass.png", "0E867560" => "Glass.png", "0E830D70" => "Cobblestone.png",
            "Forge" => "Forge.png", "Fabric" => "Fabric.png", "Of" => "OptifineLogo.png",
            _ => loader switch
            {
                ModLoader.Forge or ModLoader.NeoForge => "Forge.png",
                ModLoader.Fabric or ModLoader.Quilt => "Fabric.png",
                _ => "GrassBlock.png"
            }
        };
        return "pack://application:,,,/FSM3.10;component/Assets/" + image;
    }

    public static BitmapSource SkinFace(byte[] bytes)
    {
        if (bytes.Length is < 16 or > 4194304) throw new InvalidDataException("请使用小于 4 MB 的 PNG 皮肤。");
        using var stream = new MemoryStream(bytes);
        var decoder = new PngBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var skin = decoder.Frames[0];
        if (skin.PixelWidth != 64 || skin.PixelHeight is not (32 or 64))
            throw new InvalidDataException("需要 64 × 64 或 64 × 32 的 PNG 皮肤。");
        var face = new CroppedBitmap(skin, new(8, 8, 8, 8));
        var hat = new CroppedBitmap(skin, new(40, 8, 8, 8));
        var visual = new DrawingVisual();
        using (var drawing = visual.RenderOpen())
        {
            drawing.DrawImage(face, new Rect(0, 0, 8, 8));
            drawing.DrawImage(hat, new Rect(0, 0, 8, 8));
        }
        var result = new RenderTargetBitmap(8, 8, 96, 96, PixelFormats.Pbgra32);
        result.Render(visual);
        result.Freeze();
        return result;
    }
}
