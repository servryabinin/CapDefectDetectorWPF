using System.ComponentModel;
using Inspection.Wpf.Logging;

namespace Inspection.Wpf.Equipment;

internal enum StartPhase : uint
{
    [Description("Ожидание")] Idle = 0,
    [Description("Просмотр")] Preview = 201,
    [Description("Пауза")] Paused = 202,
    [Description("Готов")] Armed = 203,
    [Description("Анализ")] Running = 204
}

internal enum TrackingFault : uint
{
    [Description("Нет")] None = 0,
    [Description("Лишний ответ")] UnexpectedQuality = 1,
    [Description("Нет ответа к сдуву")] QualityTimeout = 2,
    [Description("Переполнение")] Overflow = 3,
    [Description("Код качества")] InvalidQuality = 4,
    [Description("Геометрия")] Geometry = 5,
    [Description("Порядок запуска")] StartOrder = 6
}

// One instance per capture, retained across preview, pause and analysis.
// The PLC exposes only the low 16 bits of its cumulative photo count.
internal sealed class CapturePhotoCounter
{
    private long total;
    public long Total => Interlocked.Read(ref total);
    private int lastNoQuality = -1;
    public volatile CaptureAlignment? Alignment;

    public void ObserveTimeouts(ushort sample, long photos)
    {
        // Preview reads and the slower monitor can finish in reverse order.
        int previous;
        int delta;
        do
        {
            previous = Volatile.Read(ref lastNoQuality);
            delta = unchecked((ushort)(sample - previous));
            if (previous >= 0 && (delta == 0 || delta > ushort.MaxValue / 2)) return;
        } while (Interlocked.CompareExchange(ref lastNoQuality, sample, previous) != previous);
        if (previous < 0) return;
        SystemLog.Warning("ПР205", $"Без качества у отбраковщика: +{delta}. Счётчик {sample}, импульсов за сеанс {photos}. "
            + "Эти крышки прошли без сдува.");
    }

    // Monitor socket only. One sample per full poll, independent of the quality channel.
    private (int Address, ushort Sample)? lastMissed;

    internal int ObserveMissed(int address, ushort sample, long photos)
    {
        var previous = lastMissed;
        lastMissed = (address, sample);
        if (previous is null || previous.Value.Address != address)
        {
            SystemLog.Info("ПР205 · съёмка", $"Регистр {address}. Начальное число пропусков фотографирования — {sample}.");
            return 0;
        }
        int delta = unchecked((ushort)(sample - previous.Value.Sample));
        if (delta > ushort.MaxValue / 2)
        {
            SystemLog.Warning("ПР205 · съёмка", $"Регистр {address}. Счётчик пропусков изменился с {previous.Value.Sample} на {sample}. Новая точка отсчёта.");
            return 0;
        }
        if (delta > 0)
            SystemLog.Warning("ПР205 · съёмка", $"Пропуски фотографирования +{delta}. Регистр {address}, значение {sample}, импульсов за сеанс {photos}.");
        return delta;
    }

    public async Task<long> ReadAsync(Pr205Connection connection, int register, string source, CancellationToken token,
        CaptureAlignment? watch = null)
    {
        // A monitor read can complete after a newer command-channel read.
        // Take the baseline before issuing FC03, never after receiving a delayed reply.
        long baseline = Interlocked.Read(ref total);
        long before = watch?.Frames ?? 0;
        ushort sample = await connection.ReadWordAsync(register, source, token).ConfigureAwait(false);
        // At least one sample per 65536 pulses is necessary to observe every wrap.
        long next = baseline + unchecked((ushort)(sample - baseline));
        if (watch is not null)
        {
            // Give an already exposed frame time to reach the router. This
            // delay is on the independent read socket only, never on a write.
            if (next > watch.Frames)
                await Task.Delay(CaptureAlignment.InTransitMs, token).ConfigureAwait(false);
            if (ReferenceEquals(watch, Alignment))
                watch.Observe(next, before, watch.Frames, Environment.TickCount64);
        }
        long observed = baseline;
        while (next > observed)
        {
            long previous = Interlocked.CompareExchange(ref total, next, observed);
            if (previous == observed) return next;
            observed = previous;
        }
        return Interlocked.Read(ref total);
    }
}

internal sealed record Pr205Start(StartPhase Phase, TrackingFault Fault, long Photos, ushort Skipped, ushort? NoQuality = null, ushort? MissedPhotos = null)
{
    public static string DescribeFault(TrackingFault fault)
    {
        string reason = fault switch
        {
            TrackingFault.UnexpectedQuality => "Получено качество, но нет ни одной сфотографированной крышки, ожидающей результата.",
            TrackingFault.QualityTimeout => "Крышка дошла до отбраковщика без результата. Проверьте задержки камеры, анализа и передачи качества.",
            TrackingFault.Overflow => "Переполнена очередь из 16 крышек. Проверьте интервал подачи и расстояние до отбраковщика.",
            TrackingFault.InvalidQuality => "Нет номера снимка или неверный код результата. Проверьте совместимость схемы и ПО.",
            TrackingFault.Geometry => "Допуск фото превышает расстояние до камеры или окно сдува начинается до камеры либо в её позиции.",
            TrackingFault.StartOrder => "Анализ включён без подтверждения готовности ПР205. Проверьте версии ПО и схемы.",
            _ => "Причина не определена. Проверьте версию схемы и регистр причины сбоя."
        };
        return $"ПР205, код {(uint)fault}. {reason}";
    }

    // Each configured OWEN integer is one network register. The odd addresses
    // between the defaults are unassigned and cannot be part of an FC03 block.
    public static async Task<Pr205Start> ReadAsync(Pr205Connection connection, Pr205RegisterMap map,
        CapturePhotoCounter counter, string source, CancellationToken token, CaptureAlignment? watch = null)
    {
        var phase = (StartPhase)await connection.ReadWordAsync(map.StartPhaseRegister, source, token).ConfigureAwait(false);
        var fault = (TrackingFault)await connection.ReadWordAsync(map.FaultReasonRegister, source, token).ConfigureAwait(false);
        long photos = await counter.ReadAsync(connection, map.CapturePhotosRegister, source, token,
            phase == watch?.Phase ? watch : null).ConfigureAwait(false);
        ushort skipped = await connection.ReadWordAsync(map.StartSkippedRegister, source, token).ConfigureAwait(false);
        // Old drawings have no tagged-quality protocol. Keep preview diagnostics readable.
        ushort? missing = phase is StartPhase.Preview or StartPhase.Running
            ? await connection.ReadWordAsync(map.NoQualityRegister, source, token).ConfigureAwait(false) : null;
        if (missing.HasValue)
            counter.ObserveTimeouts(missing.Value, photos);
        return new(phase, fault, photos, skipped, missing);
    }
}
