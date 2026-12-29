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
    private readonly PixelPool renderPool = new();
    private readonly object resultGate = new();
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
    public InspectionFrameResult? AcquireResult()
    {
        lock (resultGate)
        {
            latestResult?.Storage?.Retain();
            return latestResult;
        }
    }

    private void Publish(InspectionFrameResult result)
    {
        result.Storage?.Retain();
        InspectionFrameResult? previous;
        lock (resultGate)
        {
            previous = latestResult;
            latestResult = result;
        }
        previous?.Storage?.Dispose();
    }

    private async Task ProcessAsync(CapRecipe recipe, Func<DefectSettings> getSettings, Func<DefectType[]> getEnabled,
        ImageArchive archive, Func<LocalConfig> archiveOptions, Func<PhotoQuality, Task> reportQuality,
        Action<DateTimeOffset, IReadOnlyCollection<DefectType>> recordReport)
    {
        try
        {
            long lastArrival = 0, lastRecoveryReset = 0;
            await foreach (var item in input.Reader.ReadAllAsync())
            {
                var (frame, duplicate, photo) = item;
                using var owner = frame.Storage;
                if (item.VerifyBoundary is { } verify)
                    await verify().ConfigureAwait(false);
                // The gap and its following image share one FIFO entry. No later
                // frame can overtake any of these writes, even for damaged images.
                if (item.Gap is { } gap)
                {
                    long first = photo - gap.Count;
                    var current = Counts;
                    Volatile.Write(ref counts, current with { MissedFrames = current.MissedFrames + gap.Count });
                    SystemLog.Warning("Контроль качества", $"Пропущено кадров — {gap.Count}. После кадра №{gap.Before.Number} "
                        + $"получен №{gap.After.Number}. Счётчик К7 подтверждён. Фото ПР205 №{first}–{photo - 1} без проверки и сдува.");
                    for (long missing = first; missing < photo; missing++)
                    {
                        var skippedPhoto = new PhotoQuality(missing, QualityCode.Unchecked)
                        {
                            FirstAfterGap = missing == first, WaitForReset = true
                        };
                        await SendAsync(skippedPhoto, reportQuality, $"Фото №{missing}").ConfigureAwait(false);
                    }
                    SystemLog.Info("ПР205 · качество", $"Для фото №{first}–{photo - 1} передан код 3. "
                        + $"Анализ продолжается с фото №{photo}, кадр камеры №{gap.After.Number}.");
                }
                // Keep the handshake for frames already waiting while we wrote the
                // burst. Switch back to the normal path once capture catches up.
                bool waitForReset = item.Gap != null || frame.ReceivedAt <= lastRecoveryReset;
                var info = frame.Info;
                double interval = lastArrival == 0 ? 0 : Stopwatch.GetElapsedTime(lastArrival, frame.ReceivedAt).TotalMilliseconds;
                lastArrival = frame.ReceivedAt;
                double queued = Stopwatch.GetElapsedTime(frame.ReceivedAt).TotalMilliseconds;
                int waiting = input.Reader.Count;
                string id = $"Кадр №{info.Number}, триггер {info.TriggerIndex}, фото №{photo}";
                if (info.LostPackets != 0)
                {
                    if (!duplicate)
                    {
                        await SendAsync(new(photo, QualityCode.Unchecked) { WaitForReset = waitForReset }, reportQuality, id).ConfigureAwait(false);
                        if (waitForReset) lastRecoveryReset = Stopwatch.GetTimestamp();
                    }
                    SystemLog.Warning("Контроль качества", $"{id}. Неполный кадр. Потеряно пакетов: {info.LostPackets}. "
                        + (duplicate ? "Дубликат без повторной отправки." : "Без проверки и сдува."));
                    archive.Enqueue(frame, id, ImageCategory.Incomplete, archiveOptions(), []);
                    if (info.Width > 0 && info.Height > 0 && frame.PreviewBgr24 is { } pixels
                        && pixels.Length == (long)info.Width * info.Height * 3)
                        Publish(new InspectionFrameResult(Interlocked.Increment(ref resultSequence),
                            pixels, info.Width, info.Height, ImageCategory.Incomplete, [], owner));
                    continue;
                }

                using var image = CreateImage(frame);
                var enabled = getEnabled();
                if (enabled.Length == 0)
                    throw new InvalidOperationException("Включите хотя бы один детектор в таблице результатов.");
                var elapsed = new Dictionary<DefectType, double>();
                using var rendered = renderPool.Rent(checked(image.Width * image.Height * 3));
                bool annotated = false;
                var frameTimer = System.Diagnostics.Stopwatch.StartNew();
                var frameSettings = getSettings();
                string? skipped = null;
                var defects = InspectionProcessor.TryInspect(image, recipe, frameSettings, enabled,
                    output => { CopyBgr(output, rendered.Buffer); annotated = true; }, detectorTiming: (type, duration) => elapsed[type] = duration.TotalMilliseconds,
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
                    await SendAsync(new(photo, code) { WaitForReset = waitForReset }, reportQuality, id).ConfigureAwait(false);
                    if (waitForReset) lastRecoveryReset = Stopwatch.GetTimestamp();
                    write.Stop();
                    double total = Stopwatch.GetElapsedTime(frame.ReceivedAt).TotalMilliseconds;
                    if (queued >= 50 || total >= 100 || waiting >= 4)
                    {
                        string pauses = frame.PauseAtReceive is { } initial
                            ? $" Паузы GC с получения кадра {(GC.GetTotalPauseDuration() - initial).TotalMilliseconds:F1} мс." : "";
                        SystemLog.Sample("Диагностика · задержка", $"{id}. До обработки {queued:F1} мс, "
                            + $"кадров в очереди при чтении {waiting} из {MaxPendingFrames}, до конца отправки {total:F1} мс. "
                            + $"Метки MVS камеры {info.DeviceTimestamp}, ПК {info.HostTimestamp}.{pauses}", warning: true);
                    }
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
                archive.Enqueue(frame, id, category, archiveOptions(), defects);
                if (!annotated) CopyBgr(image, rendered.Buffer);
                Publish(new InspectionFrameResult(Interlocked.Increment(ref resultSequence),
                    rendered.Buffer, image.Width, image.Height,
                    category, defects.ToArray(), rendered));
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
            while (input.Reader.TryRead(out var pending)) pending.Frame.Storage?.Dispose();
        }
    }

    private static async Task SendAsync(PhotoQuality quality, Func<PhotoQuality, Task> send, string id)
    {
        try { await send(quality).ConfigureAwait(false); }
        catch (Exception ex) when (quality.WaitForReset && ex is not CaptureMismatchException)
        {
            throw new CaptureMismatchException($"{id}. Не удалось подтвердить передачу качества при компенсации пропуска. "
                + $"Повторной записи не будет. Анализ остановлен. {ex.Message}");
        }
        catch (Exception ex) when (ex is not CaptureMismatchException)
        {
            // A missing echo does not tell us whether the PLC consumed the word.
            SystemLog.Warning("ПР205 · качество", $"{id}. Не подтверждена запись качества ({quality.Code}). "
                + $"Повторной отправки не будет. {ex.Message}");
        }
    }

    private static void CopyBgr(Mat image, byte[] destination)
    {
        if (image.Type() != MatType.CV_8UC3 || !image.IsContinuous()
            || destination.Length != checked(image.Width * image.Height * 3))
            throw new InvalidOperationException("Некорректный формат результата анализа.");
        Marshal.Copy(image.Data, destination, 0, destination.Length);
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
        try { await Completion; }
        finally
        {
            lock (resultGate)
            {
                latestResult?.Storage?.Dispose();
                latestResult = null;
            }
        }
    }
}
