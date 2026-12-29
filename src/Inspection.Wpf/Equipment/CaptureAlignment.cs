using Inspection.Wpf.Logging;

namespace Inspection.Wpf.Equipment;

internal sealed class CaptureMismatchException(string message) : Exception(message);

// One instance per preview or synchronized run. Only the monitor connection
// advances the comparison. The quality worker reads the fault and current frame position.
internal sealed class CaptureAlignment(Func<long> readFrames, Action<CaptureMismatchException>? stopAnalysis = null,
    Func<long>? readActual = null)
{
    private const int DeliveryGraceMs = 300;
    private const int RequiredSamples = 5;
    private const int MaxSampleGapMs = 500;
    public const int PollIntervalMs = 150;
    public const int InTransitMs = 20;
    private int direction;
    private int samples;
    private long firstMismatch;
    private long lastSample;
    private bool warnedPreview;
    private volatile string? fault;

    public long Frames => readFrames();
    public StartPhase Phase => stopAnalysis is null ? StartPhase.Preview : StartPhase.Running;
    public CaptureAlignment Preview() => new(readFrames, readActual: readActual);
    public string? Fault => fault;

    // Vary the confirmation intervals so we don't always sample just after K7.
    public int IntervalMs => fault is not null || warnedPreview ? 1000 : samples switch
    {
        0 => Phase == StartPhase.Running ? PollIntervalMs : 1000,
        1 => 65, 2 => 90, 3 => 105, _ => 75
    };

    public void Observe(long photos, long before, long after, long nowMs)
    {
        if (fault is not null) return;
        if (nowMs - lastSample > MaxSampleGapMs) samples = 0;
        // The PLC sampled its register somewhere inside the FC03 round trip.
        // Frames arriving during that interval can be on either side of the sample.
        int sign = photos > after ? 1 : photos < before ? -1 : 0;
        if (sign == 0)
        {
            // Catching the PREVIOUS target in transit may be the following
            // cap. Do not count this ambiguous read as a failure or a recovery.
            if (samples > 0 && direction > 0 && before < photos && after == photos)
                return;
            samples = 0;
            warnedPreview = false;
            return;
        }
        if (warnedPreview) return;

        // Compare fresh totals on every confirmation. Just waiting for the
        // old target would let the next cap disguise a missed trigger.
        if (samples == 0 || direction != sign)
        {
            direction = sign;
            firstMismatch = nowMs;
            samples = 0;
        }
        lastSample = nowMs;
        samples++;
        if (samples < RequiredSamples || nowMs - firstMismatch < DeliveryGraceMs) return;

        string reason = sign > 0 ? "Кадров меньше, чем импульсов К7." : "Кадров больше, чем импульсов К7.";
        long actual = readActual?.Invoke() ?? after;
        string correction = actual < after ? $" Учтено пропусков за сеанс — {after - actual}." : "";
        string details = $"{reason} ПР205 выдал {photos} импульсов, получено {actual} уникальных кадров "
            + $"(расчётный номер фото до чтения — {before}, после — {after}).{correction} Расхождение в {samples} проверках за {nowMs - firstMismatch} мс.";
        if (stopAnalysis is null)
        {
            // Preview has no quality output. Startup will independently drain and verify it.
            warnedPreview = true;
            SystemLog.Warning("ПР205 · синхронизация", $"Предпросмотр. {details}");
            return;
        }

        string message = $"Анализ остановлен. {details} Новые результаты не отправляются. "
            + "Проверьте внешний триггер и передачу кадров. Перед повторным запуском проверьте крышки "
            + "в зоне контроля и перезапустите получение изображений.";
        fault = message;
        stopAnalysis(new CaptureMismatchException(message));
        SystemLog.Error("ПР205 · синхронизация", message);
    }
}
