using Inspection.Camera;

namespace Inspection.Wpf.Vision;

// One instance per analysis run. Only the capture worker advances the sequence.
internal sealed class FrameSequenceMonitor
{
    private readonly HashSet<(ulong, ulong)> recent = [];
    private readonly Queue<(ulong, ulong)> order = new();
    private FrameInfo? previous;
    private bool triggerCounterActive;

    public FrameSequenceMonitor(FrameInfo? lastPreview)
    {
        if (lastPreview is not null)
            Remember(lastPreview);
    }

    public bool IsDuplicateOrThrow(FrameInfo frame)
    {
        var key = (frame.Number, frame.DeviceTimestamp);
        if (recent.Contains(key))
            return true;

        // A damaged image still corresponds to one trigger. Check both counters
        // normally, then let InspectionRun archive it without inspecting pixels.
        if (previous is { } last)
        {
            // Legacy GigE block IDs wrap from 65535 to 1. Extended counters can include zero.
            bool wrap = last.Number == ushort.MaxValue && frame.Number == 1
                || last.Number == uint.MaxValue && frame.Number == 0;
            if (!wrap && frame.Number != unchecked(last.Number + 1))
                throw Fault(frame.Number > last.Number
                    ? $"Пропуск кадров. Ожидался кадр №{last.Number + 1}, получен №{frame.Number}."
                    : $"Нарушена последовательность кадров. После №{last.Number} получен №{frame.Number}.");

            // Some cameras leave TriggerIndex at zero (or a constant) when chunk data is disabled.
            if (frame.TriggerIndex != last.TriggerIndex)
                triggerCounterActive = true;
            if (triggerCounterActive && frame.TriggerIndex != unchecked(last.TriggerIndex + 1))
                throw Fault($"Нарушена последовательность триггеров. После №{last.TriggerIndex} получен №{frame.TriggerIndex} "
                    + $"в кадре №{frame.Number}.");
        }

        Remember(frame);
        return false;
    }

    public bool ObserveDistinct(FrameInfo frame)
    {
        if (recent.Contains((frame.Number, frame.DeviceTimestamp)))
            return false;
        Remember(frame);
        return true;
    }

    private void Remember(FrameInfo frame)
    {
        previous = frame;
        var key = (frame.Number, frame.DeviceTimestamp);
        if (key == (0UL, 0UL))
            return;
        recent.Add(key);
        order.Enqueue(key);
        if (order.Count > 64)
            recent.Remove(order.Dequeue());
    }

    private static InvalidOperationException Fault(string reason) => new(
        $"{reason} Анализ остановлен. Проверьте синхронизацию линии перед повторным запуском.");
}
