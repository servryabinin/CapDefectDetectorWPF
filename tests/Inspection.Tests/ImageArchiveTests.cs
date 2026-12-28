using System.Collections.Concurrent;
using Inspection.Camera;
using Inspection.Wpf.Archive;
using Inspection.Wpf.Equipment;
using Inspection.Wpf.Logging;
using Inspection.Wpf.Vision;
using OpenCvSharp;
using Xunit;

namespace Inspection.Tests;

public sealed class ImageArchiveTests
{
    private static CameraFrame Shot(ulong number) =>
        new(new(number, 1, 1, "Bgr24", number, 0, 0, 0), default, [1, 2, 3]);

    [Fact]
    public async Task SaturatedArchiveReservesSpaceForRejectsAndCannotBlockQuality()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var saved = new List<ImageSaveRequest>();
        await using var archive = new ImageArchive("", item =>
        {
            writing.TrySetResult();
            release.Wait(timeout.Token);
            saved.Add(item);
        });
        var log = new ConcurrentQueue<SystemLogEntry>();
        SystemLog.EventWritten += log.Enqueue;
        var settings = new LocalConfig(SaveGood: true, SaveBad: false);
        try
        {
            archive.Enqueue(Shot(1), "first", ImageCategory.OK, settings, []);
            await writing.Task.WaitAsync(timeout.Token);
            for (int i = 0; i < 48; i++)
                archive.Enqueue(Shot(2), $"regular-{i}", ImageCategory.OK, settings, []);
            archive.Enqueue(Shot(3), "regular-full", ImageCategory.OK, settings, []);
            archive.Enqueue(Shot(4), "contour", ImageCategory.NG, settings, [DefectType.ContourNotFound]);
            for (int i = 0; i < 15; i++)
                archive.Enqueue(Shot(5), $"incomplete-{i}", ImageCategory.Incomplete, settings, []);

            var signals = new List<PhotoQuality>();
            var run = new InspectionRun(new() { CapType = CapType.Dark }, () => new(), () => [DefectType.Ovality],
                archive, () => settings, quality => { signals.Add(quality); return Task.CompletedTask; }, new(), (_, _) => { });
            for (ulong i = 6; i <= 8; i++)
            {
                var frame = Shot(i);
                Assert.True(run.Input.TryWrite(new(frame with { Info = frame.Info with { LostPackets = 1 } }, false, (long)i)));
            }
            await run.DisposeAsync().AsTask().WaitAsync(timeout.Token);
            Assert.Equal([new(6, QualityCode.Unchecked), new(7, QualityCode.Unchecked), new(8, QualityCode.Unchecked)], signals);
            Assert.Contains(log, x => x.Message.Contains("regular-full") && x.Message.Contains("не сохранён"));
            Assert.Contains(log, x => x.Message.Contains("фото №8.") && x.Message.Contains("не сохранён"));
            Assert.False(archive.DisposeAsync().IsCompleted);
        }
        finally
        {
            release.Set();
            SystemLog.EventWritten -= log.Enqueue;
        }
        await archive.DisposeAsync();
        Assert.Equal(65, saved.Count);
        Assert.Equal("first", saved[0].Id);
        Assert.Equal("contour", saved[49].Id);
        Assert.Equal("incomplete-14", saved[^1].Id);
    }

    [Fact]
    public async Task ArchiveContinuesAfterIoErrorAndKeepsOriginalFrameOptions()
    {
        var saved = new List<ImageSaveRequest>();
        var archive = new ImageArchive("", item =>
        {
            if (item.Id == "blocked") throw new IOException("test");
            saved.Add(item);
        });
        var settings = new LocalConfig(SaveGood: true, SaveBad: true, SaveDuplicate: false);
        var defects = new List<DefectType> { DefectType.Ovality };
        archive.Enqueue(Shot(1), "blocked", ImageCategory.OK, settings, []);
        archive.Enqueue(Shot(2), "saved", ImageCategory.NG, settings, defects);
        defects.Clear();
        settings = settings with { SaveGood = false, SaveBad = false };
        archive.Enqueue(Shot(3), "disabled", ImageCategory.OK, settings, []);
        archive.Enqueue(Shot(4), "disabled", ImageCategory.NG, settings, [DefectType.Ovality]);
        archive.Enqueue(Shot(5), "disabled", ImageCategory.Duplicate, settings, []);
        await archive.DisposeAsync();
        var result = Assert.Single(saved);
        Assert.Equal("saved", result.Id);
        Assert.True(result.Settings.SaveBad);
        Assert.Equal([DefectType.Ovality], result.Defects);
    }

    [Fact]
    public async Task ManualTestSavesOriginalPixelsAfterSourceMatIsDisposed()
    {
        var temp = Directory.CreateTempSubdirectory("image-test-");
        try
        {
            await using (var archive = new ImageArchive(temp.FullName))
            {
                using var image = new Mat(16, 16, MatType.CV_8UC3, new Scalar(50, 60, 70));
                archive.EnqueueTest(image, new(SaveGood: true), []);
                image.SetTo(Scalar.Black);
            }
            string path = Assert.Single(Directory.GetFiles(temp.FullName, "*.png", SearchOption.AllDirectories));
            using var png = Cv2.ImDecode(File.ReadAllBytes(path), ImreadModes.Color);
            Assert.Equal(new Vec3b(50, 60, 70), png.At<Vec3b>(0, 0));
            Assert.Empty(Directory.GetFiles(temp.FullName, "*.tmp", SearchOption.AllDirectories));
        }
        finally { temp.Delete(true); }
    }
}
