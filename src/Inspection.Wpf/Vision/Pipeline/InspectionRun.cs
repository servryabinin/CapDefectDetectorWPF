using System.Threading.Channels;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Inspection.Camera;
using Inspection.Wpf.Archive;
using Inspection.Wpf.Equipment;
using Inspection.Wpf.Logging;
using Inspection.Wpf.Settings;
using OpenCvSharp;

namespace Inspection.Wpf.Vision;

internal sealed class InspectionRun : IAsyncDisposable
{
    // At most one PR205 queue's worth of frames may wait for processing.
    internal const int MaxPendingFrames = 16;
    private readonly Channel<InspectionFrame> input =
        Channel.CreateBounded<InspectionFrame>(new BoundedChannelOptions(MaxPendingFrames)
        {
            // TryWrite reports overflow to the capture worker without waiting or dropping frames silently.
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = true,
            AllowSynchronousContinuations = false
        });
    private InspectionCounts counts = new();
    private InspectionFrameResult? latestResult;
    private long resultSequence;

    public InspectionRun(CapRecipe recipe, Func<DefectSettings> getSettings, Func<DefectType[]> getEnabled,
        ImageArchive archive, Func<LocalConfig> archiveOptions, Func<PhotoQuality, Task> reportQuality,
        InspectionCounts initialCounts, Action<DateTimeOffset, IReadOnlyCollection<DefectType>> recordReport)
    {
        counts = initialCounts;
        Completion = Task.Run(() => ProcessAsync(recipe, getSettings, getEnabled, archive, archiveOptions, reportQuality, recordReport));
    }

    public Task Completion { get; }
    public ChannelWriter<InspectionFrame> Input => input.Writer;
    public InspectionCounts Counts => Volatile.Read(ref counts);
    public InspectionFrameResult? LatestResult => Volatile.Read(ref latestResult);

    private async Task ProcessAsync(CapRecipe recipe, Func<DefectSettings> getSettings, Func<DefectType[]> getEnabled,
        ImageArchive archive, Func<LocalConfig> archiveOptions, Func<PhotoQuality, Task> reportQuality,
        Action<DateTimeOffset, IReadOnlyCollection<DefectType>> recordReport)
    {
        try
        {
            long lastArrival = 0;
            await foreach (var (frame, duplicate, photo) in input.Reader.ReadAllAsync())
            {
                var info = frame.Info;
                double interval = lastArrival == 0 ? 0 : Stopwatch.GetElapsedTime(lastArrival, frame.ReceivedAt).TotalMilliseconds;
                lastArrival = frame.ReceivedAt;
                double queued = Stopwatch.GetElapsedTime(frame.ReceivedAt).TotalMilliseconds;
                string id = $"Кадр №{info.Number}, триггер {info.TriggerIndex}, фото №{photo}";
                if (info.LostPackets != 0)
                {
                    if (!duplicate)
                        await SendAsync(new(photo, QualityCode.Unchecked), reportQuality, id).ConfigureAwait(false);
                    SystemLog.Warning("Контроль качества", $"{id}. Неполный кадр. Потеряно пакетов: {info.LostPackets}. "
                        + (duplicate ? "Дубликат без повторной отправки." : "Без проверки и сдува."));
                    SaveIncomplete(frame, archive, archiveOptions, id);
                    continue;
                }

                using var image = CreateImage(frame);
                var enabled = getEnabled();
                if (enabled.Length == 0)
                    throw new InvalidOperationException("Включите хотя бы один детектор в таблице результатов.");
                var elapsed = new Dictionary<DefectType, double>();
                byte[]? rendered = null;
                var frameTimer = System.Diagnostics.Stopwatch.StartNew();
                var frameSettings = getSettings();
                string? skipped = null;
                var defects = InspectionProcessor.TryInspect(image, recipe, frameSettings, enabled,
                    annotated => rendered = CopyBgr(annotated), detectorTiming: (type, duration) => elapsed[type] = duration.TotalMilliseconds,
                    underfillSkipped: reason => skipped = reason)
                    ?? [DefectType.ContourNotFound];
                frameTimer.Stop();
                bool good = defects.Count == 0;
                bool missingContour = !duplicate && defects.Contains(DefectType.ContourNotFound);
                // Do not label a wholly unchecked lid as OK when underfill is the only test.
                bool uncheckedOnly = skipped is not null && enabled.Length == 1;
                if (!duplicate)
                {
                    var code = uncheckedOnly ? QualityCode.Unchecked : good ? QualityCode.Good : QualityCode.Bad;
                    var write = Stopwatch.StartNew();
                    await SendAsync(new(photo, code), reportQuality, id).ConfigureAwait(false);
                    write.Stop();
                    double total = Stopwatch.GetElapsedTime(frame.ReceivedAt).TotalMilliseconds;
                    // Disk logging must not precede the time-critical write for this photo.
                    if (!uncheckedOnly)
                    {
                        recordReport(DateTimeOffset.Now, defects);
                        string result = good ? "OK" : "NG. Дефекты: " + string.Join(", ", defects.Select(EnumHelper.Description));
                        SystemLog.Info("Контроль качества", $"Крышка классифицирована как {result}. Время обработки: {frameTimer.Elapsed.TotalMilliseconds:F2} мс. "
                            + $"{id}. Интервал кадров {interval:F1} мс, до обработки {queued:F1} мс, отправка {write.Elapsed.TotalMilliseconds:F1} мс, от получения до конца отправки {total:F1} мс.");
                    }
                }
                if (skipped is not null)
                    SystemLog.Warning("Контроль качества", $"{id}. Не удалось построить сигнал для анализа недолива. Проверка пропущена. {skipped}");
                if (uncheckedOnly && !duplicate)
                    continue;
                var category = duplicate ? ImageCategory.Duplicate : good ? ImageCategory.OK : ImageCategory.NG;
                if (duplicate)
                    SystemLog.Warning("Контроль качества", $"Обнаружен повторный кадр №{info.Number}");
                try
                {
                    var savedPath = archive.Save(image, category, archiveOptions(), defects);
                    if (savedPath is not null)
                        SystemLog.Info("Сохранение изображений", $"Кадр сохранён: {savedPath}");
                }
                catch (Exception ex) when (missingContour && ex is System.IO.IOException or UnauthorizedAccessException)
                {
                    SystemLog.Error("Сохранение изображений", $"Не удалось сохранить кадр №{info.Number} без контура", ex);
                }
                Volatile.Write(ref latestResult, new InspectionFrameResult(Interlocked.Increment(ref resultSequence),
                    rendered ?? CopyBgr(image), image.Width, image.Height,
                    category, defects.ToArray()));
                var previous = Counts;
                Volatile.Write(ref counts, previous with
                {
                    Total = previous.Total + (duplicate ? 0 : 1), Good = previous.Good + (!duplicate && good ? 1 : 0),
                    Bad = previous.Bad + (!duplicate && !good ? 1 : 0),
                    ContourNotFound = previous.ContourNotFound + (missingContour ? 1 : 0),
                    Duplicates = previous.Duplicates + (duplicate ? 1 : 0),
                    Ovality = previous.Ovality + (!duplicate && defects.Contains(DefectType.Ovality) ? 1 : 0),
                    Inclusion = previous.Inclusion + (!duplicate && defects.Contains(DefectType.Inclusion) ? 1 : 0),
                    Paint = previous.Paint + (!duplicate && defects.Contains(DefectType.Paint) ? 1 : 0),
                    Obloy = previous.Obloy + (!duplicate && defects.Contains(DefectType.Obloy) ? 1 : 0),
                    Underfill = previous.Underfill + (!duplicate && defects.Contains(DefectType.Underfill) ? 1 : 0),
                    FrameMilliseconds = frameTimer.Elapsed.TotalMilliseconds,
                    OvalityMilliseconds = elapsed.GetValueOrDefault(DefectType.Ovality),
                    InclusionMilliseconds = elapsed.GetValueOrDefault(DefectType.Inclusion),
                    PaintMilliseconds = elapsed.GetValueOrDefault(DefectType.Paint),
                    ObloyMilliseconds = elapsed.GetValueOrDefault(DefectType.Obloy),
                    UnderfillMilliseconds = elapsed.GetValueOrDefault(DefectType.Underfill)
                });
            }
        }
        catch (Exception ex)
        {
            SystemLog.Error("Анализ", "Ошибка в цикле обработки изображения", ex);
            throw;
        }
        finally
        {
            input.Writer.TryComplete();
        }
    }

    private static async Task SendAsync(PhotoQuality quality, Func<PhotoQuality, Task> send, string id)
    {
        try { await send(quality).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not CaptureMismatchException)
        {
            // A missing echo does not tell us whether the PLC consumed the word.
            SystemLog.Warning("ПР205 · качество", $"{id}. Не подтверждена запись качества ({quality.Code}). "
                + $"Повторной отправки не будет. {ex.Message}");
        }
    }

    private void SaveIncomplete(CameraFrame frame, ImageArchive archive, Func<LocalConfig> options, string id)
    {
        try
        {
            string? path;
            var info = frame.Info;
            if (info.Width > 0 && info.Height > 0 && frame.PreviewBgr24 is { } pixels
                && pixels.Length == (long)info.Width * info.Height * 3)
            {
                using var image = CreateImage(frame);
                path = archive.Save(image, ImageCategory.Incomplete, options());
                Volatile.Write(ref latestResult, new InspectionFrameResult(Interlocked.Increment(ref resultSequence),
                    pixels, info.Width, info.Height, ImageCategory.Incomplete, []));
            }
            else
                path = archive.SaveIncompleteRaw(frame, options());
            SystemLog.Info("Сохранение изображений", $"{id}. Неполный кадр сохранён: {path}");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            SystemLog.Error("Сохранение изображений", $"{id}. Не удалось сохранить неполный кадр", ex);
        }
    }

    private static byte[] CopyBgr(Mat image)
    {
        using var bgr = image.Type() == MatType.CV_8UC3 ? image.Clone() : image.CvtColor(ColorConversionCodes.GRAY2BGR);
        int length = checked(bgr.Width * bgr.Height * 3);
        var pixels = new byte[length];
        Marshal.Copy(bgr.Data, pixels, 0, length);
        return pixels;
    }

    private static Mat CreateImage(CameraFrame frame)
    {
        var pixels = frame.PreviewBgr24 ?? throw new InvalidOperationException("Для анализа нужен кадр BGR.");
        var info = frame.Info;
        if (pixels.Length != checked(info.Width * info.Height * 3))
            throw new InvalidOperationException("Некорректный размер кадра камеры.");
        var image = new Mat(info.Height, info.Width, MatType.CV_8UC3);
        System.Runtime.InteropServices.Marshal.Copy(pixels, 0, image.Data, pixels.Length);
        return image;
    }

    public async ValueTask DisposeAsync()
    {
        input.Writer.TryComplete();
        await Completion;
    }
}
