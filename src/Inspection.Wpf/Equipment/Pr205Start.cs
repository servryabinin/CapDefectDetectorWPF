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

internal sealed record Pr205Start(StartPhase Phase, TrackingFault Fault, uint Photos, uint Skipped)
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

    // The existing PR205 project maps the low word of an UDINT at its base address.
    public static async Task<Pr205Start> ReadAsync(Pr205Connection connection, Pr205RegisterMap map,
        string source, CancellationToken token)
    {
        int first = map.StartPhaseRegister;
        static uint Value(ushort[] words, int i = 0) => words[i] | ((uint)words[i + 1] << 16);
        if (map.FaultReasonRegister == first + 2 && map.CapturePhotosRegister == first + 4
            && map.StartSkippedRegister == first + 6)
        {
            var words = await connection.ReadAsync(checked((ushort)first), 8, source, token).ConfigureAwait(false);
            return new((StartPhase)Value(words), (TrackingFault)Value(words, 2), Value(words, 4), Value(words, 6));
        }

        // Custom maps can have gaps. Do not query unrelated registers.
        async Task<uint> Read(int address) =>
            Value(await connection.ReadAsync(checked((ushort)address), 2, source, token).ConfigureAwait(false));
        return new((StartPhase)await Read(first).ConfigureAwait(false),
            (TrackingFault)await Read(map.FaultReasonRegister).ConfigureAwait(false),
            await Read(map.CapturePhotosRegister).ConfigureAwait(false),
            await Read(map.StartSkippedRegister).ConfigureAwait(false));
    }
}
