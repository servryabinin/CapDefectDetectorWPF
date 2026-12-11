using System.Globalization;
using System.IO;
using Inspection.Wpf.Equipment;
using OpenCvSharp;

namespace Inspection.Wpf.Archive;

internal enum ImageCategory { OK, NG, Duplicate }

internal sealed class ImageArchive(string root)
{
    public string? Save(Mat image, ImageCategory category, LocalConfig settings, DateTimeOffset capturedAt)
    {
        bool enabled = category switch
        {
            ImageCategory.OK => settings.SaveGood,
            ImageCategory.NG => settings.SaveBad,
            ImageCategory.Duplicate => settings.SaveDuplicate,
            _ => false
        };
        if (!enabled)
            return null;

        var local = capturedAt.LocalDateTime;
        int hours = Math.Clamp(settings.CaptureCycleHours, 1, 24);
        var cycleStart = local.Date.AddHours(local.Hour / hours * hours);
        string cycle = cycleStart.ToString("yyyy-MM-dd_HH-mm", CultureInfo.InvariantCulture);
        string folder = Path.Combine(root, category.ToString(), cycle);
        Directory.CreateDirectory(folder);
        string prefix = local.ToString("yyyy-MM-dd_HH-mm-ss-fff", CultureInfo.InvariantCulture);
        string filename = Path.Combine(folder, $"{prefix}_{Guid.NewGuid():N}.png");

        Cv2.ImEncode(".png", image, out var encoded, new ImageEncodingParam(ImwriteFlags.PngCompression, 1));
        string temporary = filename + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, encoded);
            File.Move(temporary, filename);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
        return filename;
    }
}
