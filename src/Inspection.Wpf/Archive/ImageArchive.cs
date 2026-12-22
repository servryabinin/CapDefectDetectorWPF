using System.Globalization;
using System.ComponentModel;
using System.IO;
using Inspection.Wpf.Equipment;
using Inspection.Wpf.Settings;
using Inspection.Wpf.Vision;
using OpenCvSharp;

namespace Inspection.Wpf.Archive;

internal enum ImageCategory
{
    [Description("OK")] OK,
    [Description("NG")] NG,
    [Description("Неполный кадр")] Incomplete,
    [Description("Дубликат")] Duplicate
}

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

    public string? Save(Mat image, ImageCategory category, LocalConfig settings, IReadOnlyList<DefectType>? defects = null)
    {
        bool enabled = category switch
        {
            ImageCategory.Incomplete => true,
            ImageCategory.OK => settings.SaveGood,
            ImageCategory.NG => settings.SaveBad || defects?.Contains(DefectType.ContourNotFound) == true,
            ImageCategory.Duplicate => settings.SaveDuplicate,
            _ => false
        };
        if (!enabled)
            return null;

        var savedAt = DateTimeOffset.Now;
        var local = savedAt.LocalDateTime;
        string folder = Path.Combine(EnsureCurrentCycle(settings, savedAt), category.ToString());
        Directory.CreateDirectory(folder);
        string prefix = local.ToString("yyyy-MM-dd_HH-mm-ss-fff", CultureInfo.InvariantCulture);
        string defectTag = category switch
        {
            ImageCategory.Incomplete => "Неполный кадр",
            ImageCategory.Duplicate => "Duplicate",
            ImageCategory.OK => "OK",
            _ => string.Join("-", defects?.Select(EnumHelper.Description) ?? [])
        };
        string filename = Path.Combine(folder, $"{prefix}_{defectTag}_{Guid.NewGuid():N}.png");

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

    // If MVS did not return valid BGR pixels, preserve the actual received
    // bytes without inventing image data or passing a short buffer to OpenCV.
    public string SaveIncompleteRaw(Inspection.Camera.CameraFrame frame, LocalConfig settings)
    {
        var stamp = DateTimeOffset.Now;
        var info = frame.Info;
        string folder = Path.Combine(EnsureCurrentCycle(settings, stamp), nameof(ImageCategory.Incomplete));
        Directory.CreateDirectory(folder);
        string file = Path.Combine(folder, $"{stamp:yyyy-MM-dd_HH-mm-ss-fff}_Неполный кадр_{info.Number}_{info.Width}x{info.Height}_{info.PixelFormat}_{Guid.NewGuid():N}.raw");
        File.WriteAllBytes(file, frame.Pixels.ToArray());
        return file;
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
