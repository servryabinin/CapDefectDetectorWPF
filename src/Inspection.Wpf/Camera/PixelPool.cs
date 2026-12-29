namespace Inspection.Camera;

// Exact lengths are required by the MVS converter, WPF and raw archive.
// Bound idle buffers even if ROI or pixel format changes repeatedly.
internal sealed class PixelPool
{
    private readonly List<byte[]> idle = [];
    private int bytes;

    public PixelLease Rent(int length) => new(this, Take(length));

    internal byte[] Take(int length)
    {
        lock (idle)
        {
            for (int i = idle.Count - 1; i >= 0; i--)
            {
                if (idle[i].Length != length) continue;
                var buffer = idle[i];
                idle.RemoveAt(i);
                bytes -= length;
                return buffer;
            }
        }
        return new byte[length];
    }

    internal void Return(byte[] buffer)
    {
        lock (idle)
        {
            const int limit = 32 * 1024 * 1024;
            if (buffer.Length > limit) return;
            while (idle.Count >= 12 || bytes + buffer.Length > limit)
            {
                bytes -= idle[0].Length;
                idle.RemoveAt(0);
            }
            idle.Add(buffer);
            bytes += buffer.Length;
        }
    }
}

// One reference per asynchronous consumer. A new lease is created for each
// capture, so a late reader cannot resurrect a buffer already back in the pool.
internal sealed class PixelLease(PixelPool pool, byte[] buffer) : IDisposable
{
    private int references = 1;
    public byte[] Buffer { get; } = buffer;
    private byte[]? converted;
    public int Size => Buffer.Length + (converted?.Length ?? 0);
    public byte[] ConversionBuffer(int length) => converted ??= pool.Take(length);

    public void Retain()
    {
        int count;
        do
        {
            count = Volatile.Read(ref references);
            ObjectDisposedException.ThrowIf(count <= 0, this);
        } while (Interlocked.CompareExchange(ref references, count + 1, count) != count);
    }

    public void Dispose()
    {
        int left = Interlocked.Decrement(ref references);
        if (left < 0) throw new InvalidOperationException("Повторный возврат буфера изображения.");
        if (left != 0) return;
        pool.Return(Buffer);
        if (converted != null) pool.Return(converted);
    }
}
