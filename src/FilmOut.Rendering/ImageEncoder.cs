using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.IO;

namespace FilmOut.Rendering;

public static class ImageEncoder
{
    /// <summary>Writes 16-bit-per-channel RGB pixels (3 values per pixel, rows tightly packed) as a PNG.</summary>
    public static void SavePng48(string path, int width, int height, ushort[] rgb)
    {
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Rgb48, null, rgb, width * 6);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        string temp = path + ".tmp";
        using (var stream = File.Create(temp)) encoder.Save(stream);
        File.Move(temp, path, overwrite: true);
    }
}
