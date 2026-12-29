using System.Diagnostics;
using System.Threading.Channels;
using Inspection.Camera;

namespace Inspection.Wpf.Vision;

internal readonly record struct InspectionFrame(CameraFrame Frame, bool Duplicate, long Photo)
{
    public Func<Task>? VerifyBoundary { get; init; }
}

internal readonly record struct PreviewBoundary(long Photos, long Received, long Missing, ulong Clock, long Unobserved)
{
    public bool HasUnobservedTail => Unobserved > 0;
}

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
    private long photoOffset;
    private long numberedGaps;
    private PreviewBoundary? pendingBoundary;
    private long EffectiveOffset => photoOffset + (pendingBoundary?.Missing ?? 0);
    private Func<Task>? verifyFirst;
    private FrameInfo? lastReceived;
    private bool freeRunning;
    private bool synchronized;
    private List<InspectionFrame>? starting;
    private Exception? startError;

    public long Received
    {
        get { lock (gate) return received; }
    }

    // Received is always the real count. Only the PLC-facing position includes
    // missed preview shots, and it can be rebased only at a confirmed pause.
    public long PhotoPosition
    {
        get { lock (gate) return received + (starting is null ? EffectiveOffset : photoOffset); }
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
            received = photoOffset = numberedGaps = 0;
            pendingBoundary = null;
            verifyFirst = null;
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

    // K7 is held low. Normal in-flight frames finish without changing the mapping.
    // A deficit alone or a timeout is never proof that the SDK has drained.
    public async Task<PreviewBoundary?> DrainPreviewAsync(long photos, TimeSpan timeout,
        Func<CancellationToken, Task<ulong>>? waitForIdle = null)
    {
        long start = Stopwatch.GetTimestamp();
        while (true)
        {
            lock (gate)
            {
                if (freeRunning || received + photoOffset > photos || destination != null)
                    throw CounterMismatch(photos);
                if (received + photoOffset == photos) return null;
                if (Stopwatch.GetElapsedTime(start) >= timeout) throw CounterMismatch(photos);
            }
            if (waitForIdle == null || Stopwatch.GetElapsedTime(start).TotalMilliseconds < 30)
            {
                await Task.Delay(5).ConfigureAwait(false);
                continue;
            }

            var remaining = timeout - Stopwatch.GetElapsedTime(start);
            if (remaining <= TimeSpan.Zero) continue;
            using var deadline = new CancellationTokenSource(remaining);
            ulong clock;
            try { clock = await waitForIdle(deadline.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                throw new InvalidOperationException("Не подтверждено завершение приёма кадров предпросмотра.");
            }

            lock (gate)
            {
                long missing = photos - received - photoOffset;
                if (freeRunning || missing < 0 || destination != null) throw CounterMismatch(photos);
                if (missing == 0) return null;
                if (numberedGaps > missing)
                    throw CounterMismatch(photos);

                // A hole followed by a newer preview image is already behind us.
                // A missing tail has no such witness. Require the device timestamp
                // AND a fresh PLC comparison before accepting its first result.
                long unobserved = missing - numberedGaps;
                if (clock != 0 && lastReceived is { } last && (last.DeviceTimestamp == 0 || clock <= last.DeviceTimestamp))
                    throw new InvalidOperationException("Метка времени камеры не подтверждает границу предпросмотра.");
                if (unobserved > 0 && clock == 0)
                    throw new InvalidOperationException("Не удалось отделить последние кадры предпросмотра. "
                        + "Камера не подтвердила метку времени. Перезапустите получение изображений.");
                return new PreviewBoundary(photos, received, missing, clock, unobserved);
            }
        }
    }

    private InvalidOperationException CounterMismatch(long photos) => new(
        $"Не удалось синхронизировать захват. Импульсов ПР205 за сеанс — {photos}, уникальных кадров — {received}. "
        + "Проверьте внешний триггер камеры и передачу кадров. Остановите и заново запустите получение изображений.");

    public async Task StartSynchronizedAsync(ChannelWriter<InspectionFrame> writer, long photos, Func<Task> releaseAndConfirm,
        PreviewBoundary? boundary = null, Func<Task>? verifyBoundary = null)
    {
        lock (gate)
        {
            if (freeRunning || destination != null) throw CounterMismatch(photos);
            if (boundary is { } paused)
            {
                if (paused.Photos != photos || paused.Received != received || paused.Missing <= 0
                    || received + photoOffset + paused.Missing != photos
                    || (paused.HasUnobservedTail && (verifyBoundary is null || paused.Clock == 0)))
                    throw CounterMismatch(photos);
                pendingBoundary = paused;
                verifyFirst = verifyBoundary;
            }
            else if (received + photoOffset != photos)
                throw CounterMismatch(photos);
            sequence = new FrameSequenceMonitor(boundary is { HasUnobservedTail: true } ? null : lastReceived);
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
                if (pendingBoundary != null && starting.Exists(item => !item.Duplicate)) CommitBoundary();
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

    // Never carry a provisional rebase into a retry after a failed handshake
    // or after stopping while still waiting for the first production shot.
    private void CommitBoundary()
    {
        if (pendingBoundary is null) return;
        photoOffset = EffectiveOffset;
        numberedGaps = 0;
        pendingBoundary = null;
    }

    private static long Gap(ulong previous, ulong current)
    {
        if (FrameInfo.IsNext(previous, current)) return 0;
        // An implausible jump must not be used as evidence of lost preview frames.
        if (current > previous) return (long)Math.Min(current - previous - 1, uint.MaxValue);
        if (previous <= ushort.MaxValue && current is > 0 and <= ushort.MaxValue)
            return (long)(ushort.MaxValue - previous + current - 1);
        if (previous <= uint.MaxValue) return (long)(uint.MaxValue - previous + current);
        return uint.MaxValue;
    }

    private bool MatchesBoundary(FrameInfo? previous, FrameInfo current)
    {
        if (pendingBoundary is not { } paused) return true;
        if (paused.Clock != 0 && current.DeviceTimestamp <= paused.Clock) return false;
        // Only the very first image after an unobserved preview tail can have
        // a bounded gap. All later images use the normal strict sequence check.
        if (!paused.HasUnobservedTail || verifyFirst == null || previous == null) return true;
        if (numberedGaps > paused.Missing) return false;
        uint triggers = unchecked(current.TriggerIndex - previous.TriggerIndex);
        return triggers <= paused.Unobserved + 1;
    }

    public bool TryRouteToInspection(CameraFrame frame)
    {
        lock (gate)
        {
            bool distinct = stream.ObserveDistinct(frame.Info);
            var previous = lastReceived;
            if (distinct)
            {
                if (previous != null) numberedGaps += Gap(previous.Number, frame.Info.Number);
                received++;
                lastReceived = frame.Info;
            }
            freeRunning |= !frame.Triggered;
            if (destination is not null && synchronized && (frame.ReceivedAt < activeSince || !frame.Triggered
                || (distinct && !MatchesBoundary(previous, frame.Info))))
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
                bool duplicate = !distinct || sequence.IsDuplicateOrThrow(frame.Info);
                var item = new InspectionFrame(frame, duplicate, received + EffectiveOffset)
                {
                    VerifyBoundary = duplicate ? null : verifyFirst
                };
                if (!duplicate)
                {
                    verifyFirst = null;
                    if (starting is null) CommitBoundary();
                }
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
            pendingBoundary = null;
            verifyFirst = null;
            if (starting is not null)
                foreach (var item in starting) item.Frame.Storage?.Dispose();
            starting = null;
            synchronized = false;
            lastPreview = null;
        }
    }
}
