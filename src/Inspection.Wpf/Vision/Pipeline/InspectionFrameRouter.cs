using System.Diagnostics;
using System.Threading.Channels;
using Inspection.Camera;

namespace Inspection.Wpf.Vision;

internal readonly record struct InspectionFrame(CameraFrame Frame, bool Duplicate, long Photo);

// The capture thread never waits for the PLC, image processing or the UI.
internal sealed class InspectionFrameRouter
{
    private readonly object gate = new();
    private ChannelWriter<InspectionFrame>? destination;
    private FrameSequenceMonitor? sequence;
    private FrameInfo? lastPreview;
    private long activeSince;
    private FrameSequenceMonitor stream = new(null);
    private long received;
    private FrameInfo? lastReceived;
    private bool freeRunning;
    private bool synchronized;
    private List<InspectionFrame>? starting;
    private Exception? startError;

    public long Received
    {
        get { lock (gate) return received; }
    }

    public void FailSynchronization(ChannelWriter<InspectionFrame> writer, Exception error)
    {
        lock (gate)
        {
            // A late monitor reply from a previous analysis must not close a new FIFO.
            if (synchronized && destination == writer)
                Fail(error);
        }
    }

    public void ResetStream()
    {
        lock (gate)
        {
            lastPreview = null;
            stream = new(null);
            received = 0;
            lastReceived = null;
            freeRunning = false;
        }
    }

    public void StartLocal(ChannelWriter<InspectionFrame> writer)
    {
        lock (gate)
        {
            // There is no PLC request window during a local test.
            activeSince = Stopwatch.GetTimestamp();
            destination = writer;
        }
    }

    // The PLC holds K7 low. A preview frame may still be in the camera, on
    // the network or being converted. Silence alone is not an acknowledgement.
    public async Task DrainPreviewAsync(long photos, TimeSpan timeout)
    {
        long start = Stopwatch.GetTimestamp();
        while (true)
        {
            lock (gate)
            {
                if (received == photos && !freeRunning)
                    return;
                if (freeRunning || received > photos || Stopwatch.GetElapsedTime(start) >= timeout)
                    throw CounterMismatch(photos);
            }
            await Task.Delay(5).ConfigureAwait(false);
        }
    }

    private InvalidOperationException CounterMismatch(long photos) => new(
        $"Не удалось синхронизировать захват. Импульсов ПР205 за сеанс — {photos}, уникальных кадров — {received}. "
        + "Проверьте внешний триггер камеры и передачу кадров. Остановите и заново запустите получение изображений.");

    public async Task StartSynchronizedAsync(ChannelWriter<InspectionFrame> writer, long photos, Func<Task> releaseAndConfirm)
    {
        lock (gate)
        {
            if (received != photos || freeRunning)
                throw CounterMismatch(photos);
            sequence = new FrameSequenceMonitor(lastReceived);
            activeSince = Stopwatch.GetTimestamp();
            startError = null;
            starting = [];
            synchronized = true;
            destination = writer;
        }
        try
        {
            // The first production frame can beat the network reply. Only release
            // staged frames to the single consumer after the PLC confirms phase 4.
            await releaseAndConfirm().ConfigureAwait(false);
            lock (gate)
            {
                if (startError is not null)
                    throw startError;
                if (destination != writer || starting is null)
                    throw new InvalidOperationException("Запуск анализа отменён.");
                while (starting.Count != 0)
                {
                    if (!writer.TryWrite(starting[0]))
                        throw new InvalidOperationException("Не удалось передать начальные кадры в очередь анализа.");
                    starting.RemoveAt(0); // ownership moved to the channel
                }
                starting = null;
            }
        }
        catch
        {
            Stop();
            throw;
        }
    }

    public bool TryRouteToInspection(CameraFrame frame)
    {
        lock (gate)
        {
            bool distinct = stream.ObserveDistinct(frame.Info);
            if (distinct)
            {
                received++;
                lastReceived = frame.Info;
            }
            freeRunning |= !frame.Triggered;
            if (destination is not null && synchronized && (frame.ReceivedAt < activeSince || !frame.Triggered))
            {
                Fail(new InvalidOperationException("Кадр вне согласованного запуска ПР205. Проверьте внешний триггер камеры."));
                return false;
            }
            if (destination is null || frame.ReceivedAt < activeSince)
            {
                lastPreview = frame.Info;
                return false;
            }

            try
            {
                sequence ??= new FrameSequenceMonitor(lastPreview);
                // Preview was drained at received == capture_photos. Do not use
                // FrameNum as the PLC ID: MVS may start at any number or wrap.
                bool duplicate = !distinct || sequence.IsDuplicateOrThrow(frame.Info);
                var item = new InspectionFrame(frame, duplicate, received);
                if (starting is not null)
                {
                    if (starting.Count >= InspectionRun.MaxPendingFrames)
                        throw new InvalidOperationException("Очередь кадров заполнена до подтверждения запуска ПР205.");
                    frame.Storage?.Retain();
                    starting.Add(item);
                }
                else
                {
                    frame.Storage?.Retain();
                    if (!destination.TryWrite(item))
                    {
                        frame.Storage?.Dispose();
                        Fail(new InvalidOperationException("Очередь кадров заполнена. Анализ остановлен."));
                    }
                }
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
        if (starting is not null)
            startError = error;
        else
            destination!.TryComplete(error);
        destination = null;
    }

    public void Stop()
    {
        lock (gate)
        {
            destination = null;
            sequence = null;
            if (starting is not null)
                foreach (var item in starting) item.Frame.Storage?.Dispose();
            starting = null;
            synchronized = false;
            lastPreview = null;
        }
    }
}
