using System.ComponentModel;

namespace Inspection.Wpf.Equipment;

internal enum StartPhase : uint
{
    [Description("Ожидание")] Idle = 0,
    [Description("Просмотр")] Preview = 1,
    [Description("Пауза")] Paused = 2,
    [Description("Готов")] Armed = 3,
    [Description("Анализ")] Running = 4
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

    public async Task<long> ReadAsync(Pr205Connection connection, int register, string source, CancellationToken token)
    {
        // A monitor read can complete after a newer command-channel read.
        // Take the baseline before issuing FC03, never after receiving a delayed reply.
        long baseline = Interlocked.Read(ref total);
        ushort sample = await connection.ReadWordAsync(register, source, token).ConfigureAwait(false);
        // At least one sample per 65536 pulses is necessary to observe every wrap.
        long next = baseline + unchecked((ushort)(sample - baseline));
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

internal sealed record Pr205Start(StartPhase Phase, TrackingFault Fault, long Photos, ushort Skipped)
{
    public static string DescribeFault(TrackingFault fault)
    {
        string reason = fault switch
        {
            TrackingFault.UnexpectedQuality => "Получено качество, но нет ни одной сфотографированной крышки, ожидающей результата.",
            TrackingFault.QualityTimeout => "Крышка дошла до отбраковщика без результата. Проверьте задержки камеры, анализа и передачи качества.",
            TrackingFault.Overflow => "Переполнена очередь из 16 крышек. Проверьте интервал подачи и расстояние до отбраковщика.",
            TrackingFault.InvalidQuality => "В регистр качества записано значение, отличное от 0, 1 или 2.",
            TrackingFault.Geometry => "Проверьте расстояния до камеры и отбраковщика и допуски.",
            TrackingFault.StartOrder => "Анализ включён без подтверждения готовности ПР205. Проверьте версии ПО и схемы.",
            _ => "Причина не определена. Проверьте версию схемы и регистр причины сбоя."
        };
        return $"ПР205, код {(uint)fault}. {reason}";
    }

    // Each configured OWEN integer is one network register. The odd addresses
    // between the defaults are unassigned and cannot be part of an FC03 block.
    public static async Task<Pr205Start> ReadAsync(Pr205Connection connection, Pr205RegisterMap map,
        CapturePhotoCounter counter, string source, CancellationToken token)
    {
        var phase = (StartPhase)await connection.ReadWordAsync(map.StartPhaseRegister, source, token).ConfigureAwait(false);
        var fault = (TrackingFault)await connection.ReadWordAsync(map.FaultReasonRegister, source, token).ConfigureAwait(false);
        long photos = await counter.ReadAsync(connection, map.CapturePhotosRegister, source, token).ConfigureAwait(false);
        ushort skipped = await connection.ReadWordAsync(map.StartSkippedRegister, source, token).ConfigureAwait(false);
        return new(phase, fault, photos, skipped);
    }
}
