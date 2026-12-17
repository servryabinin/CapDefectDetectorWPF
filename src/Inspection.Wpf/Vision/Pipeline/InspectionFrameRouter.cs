using System.Diagnostics;
using System.Threading.Channels;
using Inspection.Camera;

namespace Inspection.Wpf.Vision;

internal readonly record struct InspectionFrame(CameraFrame Frame, bool Duplicate);

// The capture thread never waits for the PLC, image processing or the UI.
internal sealed class InspectionFrameRouter
{
    private readonly object gate = new();
    private ChannelWriter<InspectionFrame>? destination;
    private FrameSequenceMonitor? sequence;
    private FrameInfo? lastPreview;
    private long lastTriggeredAt;
    private long requestedAt;
    private long activeSince;

    public void ResetStream()
    {
        lock (gate)
        {
            lastPreview = null;
            lastTriggeredAt = 0;
        }
    }

    public void StartLocal(ChannelWriter<InspectionFrame> writer)
    {
        lock (gate)
        {
            // There is no PLC request window during a local test.
            requestedAt = activeSince = Stopwatch.GetTimestamp();
            destination = writer;
        }
    }

    public async Task StartAsync(ChannelWriter<InspectionFrame> writer, Func<Task> enableAnalysis)
    {
        long start = Stopwatch.GetTimestamp();
        await enableAnalysis().ConfigureAwait(false);
        lock (gate)
        {
            // We cannot assign a triggered frame received during the Modbus exchange to
            // either side of the start command without a shared trigger ID.
            if (lastTriggeredAt >= start)
                throw AmbiguousStart();
            requestedAt = start;
            activeSince = Stopwatch.GetTimestamp();
            destination = writer;
        }
    }

    public bool TryRouteToInspection(CameraFrame frame)
    {
        lock (gate)
        {
            if (destination is null || frame.ReceivedAt < activeSince)
            {
                lastPreview = frame.Info;
                if (frame.Triggered)
                {
                    lastTriggeredAt = frame.ReceivedAt;
                    // Conversion to BGR can finish after the start acknowledgement.
                    if (destination is not null && frame.ReceivedAt >= requestedAt)
                        Fail(AmbiguousStart());
                }
                return false;
            }

            try
            {
                sequence ??= new FrameSequenceMonitor(lastPreview);
                bool duplicate = sequence.IsDuplicateOrThrow(frame.Info);
                if (!destination.TryWrite(new(frame, duplicate)))
                    Fail(new InvalidOperationException("Очередь кадров заполнена. Анализ остановлен."));
            }
            catch (InvalidOperationException ex)
            {
                Fail(ex);
            }
            return true;
        }
    }

    private void Fail(Exception error)
    {
        // Only frames queued before the discontinuity can still produce quality signals.
        destination!.TryComplete(error);
        destination = null;
    }

    public void Stop()
    {
        lock (gate)
        {
            destination = null;
            sequence = null;
            lastPreview = null;
        }
    }

    private static InvalidOperationException AmbiguousStart() => new(
        "Во время запуска анализа получен кадр по триггеру. Синхронизация с ПР205 не подтверждена. "
        + "Повторите запуск без подачи крышек.");
}
