using System.Threading.Channels;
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
        ImageArchive archive, Func<LocalConfig> archiveOptions, Func<bool, Task> reportQuality,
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
        ImageArchive archive, Func<LocalConfig> archiveOptions, Func<bool, Task> reportQuality,
        Action<DateTimeOffset, IReadOnlyCollection<DefectType>> recordReport)
    {
        try
        {
            await foreach (var (frame, duplicate) in input.Reader.ReadAllAsync())
            {
                var info = frame.Info;
                using var image = CreateImage(frame);
                var enabled = getEnabled();
                if (enabled.Length == 0)
                    throw new InvalidOperationException("Включите хотя бы один детектор в таблице результатов.");
                var elapsed = new Dictionary<DefectType, double>();
                byte[]? rendered = null;
                var frameTimer = System.Diagnostics.Stopwatch.StartNew();
                var frameSettings = getSettings();
                var defects = InspectionProcessor.TryInspect(image, recipe, frameSettings, enabled,
                    annotated => rendered = CopyBgr(annotated), detectorTiming: (type, duration) => elapsed[type] = duration.TotalMilliseconds)
                    ?? [DefectType.ContourNotFound];
                frameTimer.Stop();
                bool good = defects.Count == 0;
                bool missingContour = !duplicate && defects.Contains(DefectType.ContourNotFound);
                if (!duplicate)
                {
                    recordReport(DateTimeOffset.Now, defects);
                    SystemLog.Info("Контроль качества", good
                        ? $"Крышка классифицирована как OK. Время обработки: {frameTimer.Elapsed.TotalMilliseconds:F2} мс"
                        : $"Крышка классифицирована как NG. Дефекты: {string.Join(", ", defects.Select(EnumHelper.Description))}. Время обработки: {frameTimer.Elapsed.TotalMilliseconds:F2} мс");
                    try { await reportQuality(good).ConfigureAwait(false); }
                    catch (Exception ex)
                    {
                        throw new InvalidOperationException(
                            $"Не подтверждена запись качества для кадра №{info.Number} в ПР205. Анализ остановлен. {ex.Message}", ex);
                    }
                }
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
