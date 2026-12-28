using System.Globalization;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Inspection.Camera;
using Inspection.Wpf.Equipment;
using Inspection.Wpf.Logging;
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

internal sealed class ImageArchive : IAsyncDisposable
{
    private readonly string root;
    private readonly ImageSaveQueue queue;
    private volatile string? ensuredCycle;

    public ImageArchive(string root, Action<ImageSaveRequest>? writer = null)
    {
        this.root = root;
        queue = new ImageSaveQueue(writer ?? Save);
    }

    public ValueTask DisposeAsync() => queue.DisposeAsync();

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

    private static bool Enabled(ImageCategory category, LocalConfig settings, IReadOnlyList<DefectType> defects) =>
        category switch
        {
            ImageCategory.Incomplete => true,
            ImageCategory.OK => settings.SaveGood,
            ImageCategory.NG => settings.SaveBad || defects.Contains(DefectType.ContourNotFound),
            ImageCategory.Duplicate => settings.SaveDuplicate,
            _ => false
        };

    public void Enqueue(CameraFrame frame, string id, ImageCategory category, LocalConfig settings,
        IReadOnlyList<DefectType> defects)
    {
        if (!Enabled(category, settings, defects))
            return;
        // MVS copies each frame into fresh managed arrays before releasing the SDK buffer.
        // Retain only the original pixels, never the temporary Mat or the annotated preview.
        var info = frame.Info;
        if (info.Width > 0 && info.Height > 0 && frame.PreviewBgr24 is { } pixels
            && pixels.Length == (long)info.Width * info.Height * 3)
        {
            Enqueue(new(id, category, DateTimeOffset.Now, settings, info.Width, info.Height, pixels, defects.ToArray()));
        }
        else if (category == ImageCategory.Incomplete)
        {
            Enqueue(new(id, category, DateTimeOffset.Now, settings, info.Width, info.Height, frame.Pixels, [], info));
        }
    }

    public void EnqueueTest(Mat image, LocalConfig settings, IReadOnlyList<DefectType> defects)
    {
        var category = defects.Count == 0 ? ImageCategory.OK : ImageCategory.NG;
        if (!Enabled(category, settings, defects))
            return;
        // The test dialog disposes its Mat as soon as the test completes.
        if (image.Empty() || image.Type() != MatType.CV_8UC3 || !image.IsContinuous())
            throw new ArgumentException("Для архива тестирования нужен непрерывный кадр BGR24.", nameof(image));
        var pixels = new byte[checked(image.Width * image.Height * 3)];
        Marshal.Copy(image.Data, pixels, 0, pixels.Length);
        Enqueue(new("Тестирование", category, DateTimeOffset.Now, settings,
            image.Width, image.Height, pixels, defects.ToArray()));
    }

    private void Enqueue(ImageSaveRequest item)
    {
        if (!queue.TryEnqueue(item))
            SystemLog.Warning("Сохранение изображений", $"{item.Id}. Кадр ({item.Category}) не сохранён. Очередь архива заполнена или закрыта.");
    }

    private void Save(ImageSaveRequest item)
    {
        var category = item.Category;
        var local = item.Timestamp.LocalDateTime;
        string folder = Path.Combine(EnsureCurrentCycle(item.Settings, item.Timestamp), category.ToString());
        Directory.CreateDirectory(folder);
        string prefix = local.ToString("yyyy-MM-dd_HH-mm-ss-fff", CultureInfo.InvariantCulture);
        string defectTag = category switch
        {
            ImageCategory.Incomplete => "Неполный кадр",
            ImageCategory.Duplicate => "Duplicate",
            ImageCategory.OK => "OK",
            _ => string.Join("-", item.Defects.Select(EnumHelper.Description))
        };
        string name = item.Raw is { } info
            ? $"{prefix}_{defectTag}_{info.Number}_{info.Width}x{info.Height}_{info.PixelFormat}_{Guid.NewGuid():N}.raw"
            : $"{prefix}_{defectTag}_{Guid.NewGuid():N}.png";
        string filename = Path.Combine(folder, name);

        string temporary = filename + ".tmp";
        try
        {
            if (item.Raw is not null)
            {
                using var output = File.Create(temporary);
                output.Write(item.Pixels.Span);
            }
            else
                File.WriteAllBytes(temporary, EncodePng(item));
            File.Move(temporary, filename);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
        string label = category == ImageCategory.Incomplete ? "Неполный кадр" : "Кадр";
        SystemLog.Info("Сохранение изображений", $"{item.Id}. {label} сохранён: {filename}");
    }

    private static unsafe byte[] EncodePng(ImageSaveRequest item)
    {
        fixed (byte* pixels = item.Pixels.Span)
        {
            using var image = new Mat(item.Height, item.Width, MatType.CV_8UC3, (IntPtr)pixels);
            Cv2.ImEncode(".png", image, out var encoded, new ImageEncodingParam(ImwriteFlags.PngCompression, 1));
            if (encoded.Length == 0)
                throw new IOException("Не удалось закодировать кадр в PNG.");
            return encoded;
        }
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
