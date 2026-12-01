using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace StarCitizen.Crewmate.Agent;

internal static class PngScreenshot
{
    public static void Save(string path, int width, int[] pixels)
    {
        var bitmap = BitmapSource.Create(width, pixels.Length / width, 96, 96, PixelFormats.Bgr32,
            null, pixels, width * sizeof(int));
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        var temporary = path + ".tmp";
        try
        {
            using (var file = File.Create(temporary)) encoder.Save(file);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
}
