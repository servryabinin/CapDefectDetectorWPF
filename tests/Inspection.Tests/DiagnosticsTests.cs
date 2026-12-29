using System.Text;
using System.Threading.Channels;
using Inspection.Camera;
using Inspection.Wpf.Archive;
using Inspection.Wpf.Equipment;
using Inspection.Wpf.Logging;
using Inspection.Wpf.Vision;
using Xunit;

namespace Inspection.Tests;

public sealed class DiagnosticsTests
{
    [Fact]
    public void BackwardPagesAndFilterCoverTheWholeFileWithoutReadingPartialWrites()
    {
        string file = Path.GetTempFileName();
        try
        {
            static string Entry(int index, string level = "INFO") =>
                $"2026-12-28 22:21:51.618 | {level} | Контроль качества | 7 | Кадр №{index}";
            File.WriteAllLines(file, Enumerable.Range(1, 12016)
                .Select(i => Entry(i, i is 1 or 6000 or 12016 ? "ERROR" : "INFO")), Encoding.UTF8);
            var newest = LogPage.Read(file, null);
            Assert.Equal(5000, newest.Items.Count);
            Assert.Equal("Кадр №7017", newest.Items[0].Message);
            Assert.True(newest.HasOlder);
            var prev = LogPage.Read(file, "", newest.Items[0].FileOffset);
            var first = LogPage.Read(file, "", prev.Items[0].FileOffset);
            Assert.False(first.HasOlder);
            Assert.Equal(Enumerable.Range(1, 12016).Select(i => $"Кадр №{i}"),
                first.Items.Concat(prev.Items).Concat(newest.Items).Select(x => x.Message));
            Assert.Equal(["Кадр №1", "Кадр №6000", "Кадр №12016"],
                LogPage.Read(file, "Error").Items.Select(x => x.Message));
            File.AppendAllText(file, Entry(12017));
            var partial = LogPage.Read(file, "", since: newest.End);
            Assert.Equal(newest.End, partial.End);
            Assert.Empty(partial.Items);
            File.AppendAllText(file, "\n" + Entry(12018) + new string('я', 70000) + "\n");
            var update = LogPage.Read(file, "", since: partial.End);
            Assert.Equal(2, update.Items.Count);
            Assert.Equal("Кадр №12017", update.Items[0].Message);
            Assert.EndsWith(new string('я', 70000), update.Items[1].Message);
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public void CameraSnapshotSurvivesRecyclingRawAndConvertedBuffers()
    {
        var pool = new PixelPool();
        var original = pool.Rent(4);
        var bgr = original.ConversionBuffer(12);
        Array.Fill(original.Buffer, (byte)71);
        Array.Fill(bgr, (byte)115);
        var frame = Shot(1, original, 2) with { PreviewBgr24 = bgr };
        var snapshot = frame.Snapshot();
        original.Dispose();
        using var next = pool.Rent(4);
        Assert.Same(original.Buffer, next.Buffer);
        Assert.Same(bgr, next.ConversionBuffer(12));
        Array.Clear(next.Buffer);
        Array.Clear(bgr);
        Assert.All(snapshot.Pixels.ToArray(), value => Assert.Equal(71, value));
        Assert.All(snapshot.PreviewBgr24!, value => Assert.Equal(115, value));
        Assert.Null(snapshot.Storage);
        Assert.Throws<ObjectDisposedException>(() => original.Retain());
    }

    [Fact]
    public void StreamingBuffersReuseLargeArraysAfterWarmup()
    {
        var pool = new PixelPool();
        const int length = 496 * 524;
        using (var first = pool.Rent(length))
            first.ConversionBuffer(length * 3);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            using var storage = pool.Rent(length);
            storage.ConversionBuffer(length * 3);
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(allocated < length, $"Allocated {allocated} bytes");
    }

    [Fact]
    public void MissedPhotoCounterWrapsAndResetsWithoutFalseAlarms()
    {
        var counter = new CapturePhotoCounter();
        Assert.Equal(16704, new Pr205RegisterMap().MissedPhotoRegister);
        Assert.Equal(0, counter.ObserveMissed(16704, 65534, 3));
        Assert.Equal(3, counter.ObserveMissed(16704, 1, 4));
        Assert.Equal(0, counter.ObserveMissed(16704, 1, 5));
        Assert.Equal(0, counter.ObserveMissed(16704, 0, 6));
        Assert.Equal(0, counter.ObserveMissed(17000, 50, 7));
    }

    private static CameraFrame Shot(ulong n, PixelLease lease, int size) =>
        new(new(n, size, size, "Bgr24", n, 0, 0, 0), lease.Buffer, lease.Buffer)
            { Triggered = true, Storage = lease };

    [Fact]
    public async Task RejectedStartReleasesStagedPixelsAndNeverIssuesAQuality()
    {
        var pool = new PixelPool();
        var router = new InspectionFrameRouter();
        var queue = Channel.CreateBounded<InspectionFrame>(2);
        var lease = pool.Rent(12);
        await Assert.ThrowsAsync<IOException>(() => router.StartSynchronizedAsync(queue.Writer, 0, () =>
        {
            Assert.True(router.TryRouteToInspection(Shot(1, lease, 2)));
            lease.Dispose();
            using var next = pool.Rent(12);
            Assert.NotSame(lease.Buffer, next.Buffer);
            throw new IOException("Нет подтверждения запуска");
        }));
        Assert.False(queue.Reader.TryRead(out _));
        using var reused = pool.Rent(12);
        Assert.Same(lease.Buffer, reused.Buffer);
    }

    [Fact]
    public async Task DelayedArchiveAndPooledFramesKeepOriginalImagesAndSequentialQualityUntilGap()
    {
        const int size = InspectionFrameTests.CapSize;
        var pool = new PixelPool();
        var router = new InspectionFrameRouter();
        var saved = new List<byte>();
        var writes = new List<PhotoQuality>();
        var archiveReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        var archive = new ImageArchive("", item =>
        {
            archiveReady.TrySetResult();
            if (resume.Wait(TimeSpan.FromSeconds(10))) saved.Add(item.Pixels.Span[0]);
        });
        var run = new InspectionRun(new() { CapType = CapType.Dark }, () => new(), () => [DefectType.Ovality],
            archive, () => new(SaveGood: true, SaveBad: true), async result =>
            {
                await Task.Delay(2);
                writes.Add(result);
            }, new(), (_, _) => { });
        router.StartLocal(run.Input);
        var good = InspectionFrameTests.CapPixels();
        try
        {
            for (int i = 1; i <= 10; i++)
            {
                using var owner = pool.Rent(good.Length);
                if (i % 2 == 0) good.CopyTo(owner.Buffer, 0);
                else Array.Clear(owner.Buffer);
                owner.Buffer[0] = (byte)i;
                Assert.True(router.TryRouteToInspection(Shot((ulong)(32680 + i), owner, size)));
            }
            using var gap = pool.Rent(good.Length);
            Assert.True(router.TryRouteToInspection(Shot(32693, gap, size)));
            Assert.False(router.TryRouteToInspection(Shot(32694, gap, size)));
            await archiveReady.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => run.Completion.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Contains("32691", error.Message);
            Assert.Equal(Enumerable.Range(1, 10).Select(n => new PhotoQuality(n,
                n % 2 == 0 ? QualityCode.Good : QualityCode.Bad)), writes);
            // Churn the pool while the disk writer still owns every saved image.
            for (int n = 0; n < 20; n++)
            {
                using var reuse = pool.Rent(good.Length);
                Array.Fill(reuse.Buffer, (byte)255);
            }
        }
        finally
        {
            resume.Set();
            router.Stop();
            try { await run.DisposeAsync(); } catch (InvalidOperationException) when (run.Completion.IsFaulted) { }
            await archive.DisposeAsync();
        }
        Assert.Equal(Enumerable.Range(1,10).Select(n => (byte)n), saved);
    }
}
