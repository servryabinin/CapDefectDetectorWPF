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
    private readonly CameraSession camera;
    private readonly Channel<CameraFrame> input =
        Channel.CreateUnbounded<CameraFrame>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = true,
            AllowSynchronousContinuations = false
        });
    private InspectionCounts counts = new();
    private InspectionFrameResult? latestResult;
    private long resultSequence;

    public InspectionRun(CameraSession camera, CapRecipe recipe, Func<DefectSettings> getSettings, Func<DefectType[]> getEnabled,
        ImageArchive archive, Func<LocalConfig> archiveOptions, Func<bool, Task> reportQuality,
        InspectionCounts initialCounts, Action<DateTimeOffset, IReadOnlyCollection<DefectType>> recordReport)
    {
        this.camera = camera;
        counts = initialCounts;
        Completion = Task.Run(() => ProcessAsync(recipe, getSettings, getEnabled, archive, archiveOptions, reportQuality, recordReport));
        camera.FrameReceived += Enqueue;
    }

    public Task Completion { get; }
    public InspectionCounts Counts => Volatile.Read(ref counts);
    public InspectionFrameResult? LatestResult => Volatile.Read(ref latestResult);

    private void Enqueue(CameraFrame frame)
    {
        if (!input.Writer.TryWrite(frame))
            input.Writer.TryComplete(new InvalidOperationException("Очередь кадров заполнена. Анализ остановлен."));
    }

    private async Task ProcessAsync(CapRecipe recipe, Func<DefectSettings> getSettings, Func<DefectType[]> getEnabled,
        ImageArchive archive, Func<LocalConfig> archiveOptions, Func<bool, Task> reportQuality,
        Action<DateTimeOffset, IReadOnlyCollection<DefectType>> recordReport)
    {
        var recent = new HashSet<(ulong, ulong)>();
        var order = new Queue<(ulong, ulong)>();
        try
        {
            await foreach (var frame in input.Reader.ReadAllAsync())
            {
                var info = frame.Info;
                var key = (info.Number, info.DeviceTimestamp);
                bool hasIdentity = key != (0UL, 0UL);
                bool duplicate = hasIdentity && !recent.Add(key);
                if (hasIdentity && !duplicate)
                {
                    order.Enqueue(key);
                    if (order.Count > 64)
                        recent.Remove(order.Dequeue());
                }

                using var image = CreateImage(frame);
                var enabled = getEnabled();
                if (enabled.Length == 0)
                    throw new InvalidOperationException("Включите хотя бы один детектор в таблице результатов.");
                var elapsed = new Dictionary<DefectType, double>();
                byte[]? rendered = null;
                var frameTimer = System.Diagnostics.Stopwatch.StartNew();
                var frameSettings = getSettings();
                var defects = InspectionProcessor.Inspect(image, recipe, frameSettings, enabled,
                    annotated => rendered = CopyBgr(annotated), detectorTiming: (type, duration) => elapsed[type] = duration.TotalMilliseconds);
                frameTimer.Stop();
                if (!duplicate)
                {
                    recordReport(DateTimeOffset.Now, defects);
                    SystemLog.Info("Контроль качества", defects.Count == 0
                        ? $"Крышка классифицирована как OK. Время обработки: {frameTimer.Elapsed.TotalMilliseconds:F2} мс"
                        : $"Крышка классифицирована как NG. Дефекты: {string.Join(", ", defects.Select(EnumHelper.Description))}. Время обработки: {frameTimer.Elapsed.TotalMilliseconds:F2} мс");
                    try { await reportQuality(defects.Count == 0).ConfigureAwait(false); }
                    catch (Exception ex) { SystemLog.Error("Модуль", "Не удалось отправить статус качества в ПР205", ex); }
                }
                var category = duplicate ? ImageCategory.Duplicate : defects.Count == 0 ? ImageCategory.OK : ImageCategory.NG;
                if (duplicate)
                    SystemLog.Warning("Контроль качества", $"Обнаружен повторный кадр №{info.Number}");
                var savedPath = archive.Save(image, category, archiveOptions(), defects);
                if (savedPath is not null)
                    SystemLog.Info("Сохранение изображений", $"Кадр сохранён: {savedPath}");
                var good = defects.Count == 0;
                Volatile.Write(ref latestResult, new InspectionFrameResult(Interlocked.Increment(ref resultSequence),
                    rendered ?? CopyBgr(image), image.Width, image.Height,
                    category, defects.ToArray()));
                var previous = Counts;
                Volatile.Write(ref counts, previous with
                {
                    Total = previous.Total + (duplicate ? 0 : 1), Good = previous.Good + (!duplicate && good ? 1 : 0),
                    Bad = previous.Bad + (!duplicate && !good ? 1 : 0),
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
            camera.FrameReceived -= Enqueue;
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
        camera.FrameReceived -= Enqueue;
        input.Writer.TryComplete();
        await Completion;
    }
}
