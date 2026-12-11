using System.Globalization;
using System.IO;
using Inspection.Wpf.Equipment;
using OpenCvSharp;

namespace Inspection.Wpf.Archive;

internal enum ImageCategory { OK, NG, Duplicate }

internal sealed class ImageArchive(string root)
{
    private string? ensuredCycle;
    public string EnsureCurrentCycle(LocalConfig settings, DateTimeOffset now)
    {
        var cycleStart = GetCycleStart(settings, now);
        var folder = Path.Combine(root, cycleStart.ToString("dd-MM-yyyy HH-mm", CultureInfo.InvariantCulture));
        if (string.Equals(folder, ensuredCycle, StringComparison.OrdinalIgnoreCase))
            return folder;
        foreach (var category in Enum.GetNames<ImageCategory>())
            Directory.CreateDirectory(Path.Combine(folder, category));
        ensuredCycle = folder;
        return folder;
    }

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
        string folder = Path.Combine(EnsureCurrentCycle(settings, capturedAt), category.ToString());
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

    private static DateTime GetCycleStart(LocalConfig settings, DateTimeOffset capturedAt)
    {
        int hours = Math.Clamp(settings.CaptureCycleHours, 1, 24);
        var anchor = (settings.CycleStartedAt ?? capturedAt).LocalDateTime;
        var current = capturedAt.LocalDateTime;
        var elapsed = current - anchor;
        if (elapsed < TimeSpan.Zero)
        {
            var cyclesBefore = (int)Math.Ceiling(-elapsed.TotalHours / hours);
            return anchor.AddHours(-cyclesBefore * hours);
        }
        var cyclesPassed = (int)Math.Floor(elapsed.TotalHours / hours);
        return anchor.AddHours(cyclesPassed * hours);
    }
}
