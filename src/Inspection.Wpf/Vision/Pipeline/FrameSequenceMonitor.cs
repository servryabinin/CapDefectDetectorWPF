using Inspection.Camera;

namespace Inspection.Wpf.Vision;

// Endpoints are real camera frames. A late arrival is ignored only if it
// belongs strictly between both endpoints in number AND device time.
internal sealed record FrameGap(FrameInfo Before, FrameInfo After, int Count)
{
    public static long Missing(ulong previous, ulong current)
    {
        if (FrameInfo.IsNext(previous, current)) return 0;
        if (current > previous) return (long)Math.Min(current - previous - 1, uint.MaxValue);
        if (previous <= ushort.MaxValue && current is > 0 and <= ushort.MaxValue)
            return (long)(ushort.MaxValue - previous + current - 1);
        if (previous <= uint.MaxValue) return (long)(uint.MaxValue - previous + current);
        return (long)Math.Min(unchecked(current - previous - 1), uint.MaxValue);
    }


    public bool Contains(FrameInfo info)
    {
        if (info.DeviceTimestamp <= Before.DeviceTimestamp || info.DeviceTimestamp >= After.DeviceTimestamp)
            return false;
        long index = Missing(Before.Number, info.Number) + 1;
        if (index > Count || Missing(info.Number, After.Number) != Count - index) return false;
        uint triggerDelta = unchecked(info.TriggerIndex - Before.TriggerIndex);
        return Before.TriggerIndex == After.TriggerIndex ? triggerDelta == 0 : triggerDelta == index;
    }
}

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

    public bool IsDuplicateOrThrow(FrameInfo frame) => IsDuplicateOrThrow(frame, false, out _);

    public bool IsDuplicateOrThrow(FrameInfo frame, bool allowGap, out FrameGap? gap)
    {
        gap = null;
        var key = (frame.Number, frame.DeviceTimestamp);
        if (recent.Contains(key))
            return true;

        // A damaged image still corresponds to one trigger. Check both counters
        // normally, then let InspectionRun archive it without inspecting pixels.
        if (previous is { } last)
        {
            long missing = FrameGap.Missing(last.Number, frame.Number);
            if (missing > 0)
            {
                // Both the missing shots and the resumed frame must fit in the PLC's 16 slots.
                if (!allowGap || missing >= InspectionRun.MaxPendingFrames
                    || last.DeviceTimestamp == 0 || frame.DeviceTimestamp <= last.DeviceTimestamp)
                    throw Fault(frame.Number > last.Number
                        ? $"Пропуск кадров. Ожидался кадр №{last.Number + 1}, получен №{frame.Number}."
                        : $"Нарушена последовательность кадров. После №{last.Number} получен №{frame.Number}.");
                gap = new(last, frame, (int)missing);
            }

            // Some cameras leave TriggerIndex at zero (or a constant) when chunk data is disabled.
            if (frame.TriggerIndex != last.TriggerIndex)
                triggerCounterActive = true;
            if (triggerCounterActive && unchecked(frame.TriggerIndex - last.TriggerIndex) != missing + 1)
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
