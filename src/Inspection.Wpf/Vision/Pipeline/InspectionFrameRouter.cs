using System.Diagnostics;
using System.Threading.Channels;
using Inspection.Camera;
using Inspection.Wpf.Equipment;
using Inspection.Wpf.Logging;

namespace Inspection.Wpf.Vision;

internal readonly record struct InspectionFrame(CameraFrame Frame, bool Duplicate, long Photo)
{
    public Func<Task>? VerifyBoundary { get; init; }
    public FrameGap? Gap { get; init; }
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
    private Func<Task<long>>? readRunningCount;
    private bool hasProductionFrame;
    private int reserved;
    private readonly Queue<FrameGap> recentGaps = new();
    private FrameInfo? lastReceived;
    private bool freeRunning;
    private bool synchronized;
    private List<InspectionFrame>? starting;
    private Exception? startError;

    public long Received
    {
        get { lock (gate) return received; }
    }

    // Keep the actual accepted frame count separate from the K7 position.
    // Later frames reserve their IDs immediately. No result can cross a gap
    // until the single FIFO consumer has verified it against the running PLC.
    public long PhotoPosition
    {
        get { lock (gate) return received + reserved + (starting is null ? EffectiveOffset : photoOffset); }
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
            recentGaps.Clear();
            reserved = 0;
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
        PreviewBoundary? boundary = null, Func<Task>? verifyBoundary = null,
        Func<Task<long>>? readRunningPhotos = null)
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
            readRunningCount = readRunningPhotos;
            hasProductionFrame = false;
            synchronized = true;
            destination = writer;
        }
        try
        {
            // The first production frame can beat the network reply. Only release
            // staged frames to the single consumer after the PLC confirms the running phase.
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

    // Called with gate held. Only a gap needs a callback allocation.
    private Func<Task> ReserveGap(ChannelWriter<InspectionFrame> writer, FrameGap gap, Func<Task<long>> readPhotos)
    {
        if (reserved + gap.Count >= InspectionRun.MaxPendingFrames)
            throw new InvalidOperationException("Пропущенные фото не помещаются в очередь ПР205. Анализ остановлен.");
        reserved += gap.Count;
        recentGaps.Enqueue(gap);
        if (recentGaps.Count > InspectionRun.MaxPendingFrames) recentGaps.Dequeue();
        long resumedPhoto = received + EffectiveOffset + reserved;
        return () => ConfirmGapAsync(writer, gap, resumedPhoto, readPhotos);
    }

    private async Task ConfirmGapAsync(ChannelWriter<InspectionFrame> writer, FrameGap gap, long photo,
        Func<Task<long>> readPhotos)
    {
        long start = Stopwatch.GetTimestamp();
        int matches = 0;
        while (true)
        {
            long before = PhotoPosition;
            long pulses = await readPhotos().ConfigureAwait(false);
            lock (gate)
            {
                if (destination != writer || !synchronized || reserved < gap.Count)
                    throw new CaptureMismatchException("Сеанс прерван до подтверждения пропущенных кадров. Качество не отправлено.");

                long position = received + photoOffset + reserved;
                // Do not wait for a stale target to be reached by the next cap.
                // Two fresh snapshots must each agree throughout the whole read.
                matches = before == position && pulses == position ? matches + 1 : 0;
                if (pulses < before || position - (photo - gap.Count) >= InspectionRun.MaxPendingFrames
                    || Stopwatch.GetElapsedTime(start).TotalMilliseconds > 150)
                    throw new CaptureMismatchException($"После кадра №{gap.Before.Number} получен №{gap.After.Number}. "
                        + $"Не подтверждена компенсация фото №{photo - gap.Count}–{photo - 1}. "
                        + $"Импульсов К7 — {pulses}, расчётный номер фото — {position}. Анализ остановлен.");
                if (matches == 2)
                {
                    photoOffset += gap.Count;
                    numberedGaps -= gap.Count;
                    reserved -= gap.Count;
                    return;
                }
            }
            if (matches == 0) await Task.Delay(5).ConfigureAwait(false);
        }
    }

    private bool MatchesBoundary(FrameInfo? previous, FrameInfo current)
    {
        if (pendingBoundary is not { } paused) return true;
        if (paused.Clock != 0 && current.DeviceTimestamp <= paused.Clock) return false;
        // Only the very first image after an unobserved preview tail can have
        // a bounded gap without a preceding production frame.
        if (!paused.HasUnobservedTail || verifyFirst == null || previous == null) return true;
        if (numberedGaps > paused.Missing) return false;
        uint triggers = unchecked(current.TriggerIndex - previous.TriggerIndex);
        return triggers <= paused.Unobserved + 1;
    }

    public bool TryRouteToInspection(CameraFrame frame)
    {
        lock (gate)
        {
            foreach (var skipped in recentGaps)
            {
                if (!frame.Triggered || !skipped.Contains(frame.Info)) continue;
                SystemLog.Warning("Контроль качества", $"Запоздавший кадр №{frame.Info.Number} из пропущенного диапазона. "
                    + "Повторный результат не отправляется.");
                return true;
            }
            bool distinct = stream.ObserveDistinct(frame.Info);
            var previous = lastReceived;
            if (distinct)
            {
                if (previous != null) numberedGaps += FrameGap.Missing(previous.Number, frame.Info.Number);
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
                FrameGap? gap = null;
                bool allowGap = synchronized && starting == null && hasProductionFrame && readRunningCount != null;
                bool duplicate = !distinct || sequence.IsDuplicateOrThrow(frame.Info, allowGap, out gap);
                var verify = gap != null ? ReserveGap(destination, gap, readRunningCount!)
                    : duplicate ? null : verifyFirst;
                var item = new InspectionFrame(frame, duplicate, received + EffectiveOffset + reserved)
                {
                    VerifyBoundary = verify,
                    Gap = gap
                };
                if (!duplicate)
                {
                    verifyFirst = null;
                    hasProductionFrame = true;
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
            readRunningCount = null;
            reserved = 0;
            hasProductionFrame = false;
            lastPreview = null;
        }
    }
}
