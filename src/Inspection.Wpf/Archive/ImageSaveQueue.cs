using Inspection.Camera;
using Inspection.Wpf.Equipment;
using Inspection.Wpf.Logging;
using Inspection.Wpf.Vision;

namespace Inspection.Wpf.Archive;

internal sealed record ImageSaveRequest(
    string Id, ImageCategory Category, DateTimeOffset Timestamp, LocalConfig Settings,
    int Width, int Height, ReadOnlyMemory<byte> Pixels, DefectType[] Defects, FrameInfo? Raw = null, PixelLease? Storage = null)
{
    public int ByteSize => Storage?.Size ?? Pixels.Length;
}

// One writer across analysis restarts. The lock protects admission and accounting only.
// Neither encoding nor a filesystem operation is allowed to hold it.
internal sealed class ImageSaveQueue : IAsyncDisposable
{
    private const int Capacity = 64;
    private const long ByteLimit = 128L * 1024 * 1024;
    private readonly Queue<ImageSaveRequest> pending = new(Capacity);
    private readonly Task worker;
    private long pendingBytes;
    private bool closed;

    public ImageSaveQueue(Action<ImageSaveRequest> save)
    {
        worker = Task.Factory.StartNew(() => Consume(save), CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    public bool TryEnqueue(ImageSaveRequest item)
    {
        // Keep one quarter of both budgets available for NG and incomplete frames.
        bool important = item.Category is ImageCategory.NG or ImageCategory.Incomplete;
        int limit = important ? Capacity : Capacity * 3 / 4;
        long bytes = important ? ByteLimit : ByteLimit * 3 / 4;
        lock (pending)
        {
            if (closed || pending.Count >= limit || pendingBytes + item.ByteSize > bytes)
                return false;

            item.Storage?.Retain();
            pending.Enqueue(item);
            pendingBytes += item.ByteSize;
            Monitor.Pulse(pending);
            return true;
        }
    }

    private void Consume(Action<ImageSaveRequest> save)
    {
        while (true)
        {
            ImageSaveRequest item;
            lock (pending)
            {
                while (pending.Count == 0 && !closed)
                    Monitor.Wait(pending);
                if (pending.Count == 0)
                    return;
                item = pending.Dequeue();
                pendingBytes -= item.ByteSize;
            }

            try { save(item); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                SystemLog.Error("Сохранение изображений", $"{item.Id}. Не удалось сохранить кадр ({item.Category})", ex);
            }
            finally { item.Storage?.Dispose(); }
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (pending)
        {
            closed = true;
            Monitor.Pulse(pending);
        }
        return new ValueTask(worker);
    }
}
