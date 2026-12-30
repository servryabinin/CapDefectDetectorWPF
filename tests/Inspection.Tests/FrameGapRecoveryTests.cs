using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using Inspection.Camera;
using Inspection.Wpf.Archive;
using Inspection.Wpf.Equipment;
using Inspection.Wpf.Vision;
using Xunit;

namespace Inspection.Tests;

public sealed class FrameGapRecoveryTests
{
    private const int Size = InspectionFrameTests.CapSize;
    private static CameraFrame Shot(ulong number, ulong timestamp, uint trigger = 0, byte[]? pixels = null) =>
        new(new(number, Size, Size, "Bgr24", timestamp, 0, trigger, 0), default, pixels) { Triggered = true };

    private static byte[] RibbedCapPixels()
    {
        var good = InspectionFrameTests.CapPixels();
        // Недолив проверяет периодичность рифлений на стенке годной крышки.
        double count = new UnderfillDefectSettings().CorrugationsCountForUnderFill;
        for (int y = 0; y < Size; y++)
        for (int x = 0; x < Size; x++)
        {
            int dx = x - Size / 2, dy = y - Size / 2;
            if (dx * dx + dy * dy is < 80 * 80 or > 90 * 90) continue;
            byte value = (byte)(10 + 5 * Math.Cos(count * Math.Atan2(dy, dx)));
            Array.Fill(good, value, (y * Size + x) * 3, 3);
        }
        return good;
    }

    [Fact]
    public void OrdinaryAndGapResultsUseDisjointWordsAcrossCounterWraps()
    {
        Assert.Equal(32818, new PhotoQuality(12, QualityCode.Bad).Encode());
        Assert.Equal(4146, new PhotoQuality(12, QualityCode.Bad, 2).Encode());
        foreach (long photo in new long[] { 511, 512, 8191, 8192, 65535, 65536, 4294967295, 4294967296 })
        foreach (var code in Enum.GetValues<QualityCode>())
        {
            var regular = new PhotoQuality(photo, code);
            Assert.Equal(32768 + photo % 8192 * 4 + (int)code, (long)regular.Encode());
            for (int missing = 1; missing <= 15; missing++)
            {
                var combined = regular with { MissedBefore = missing };
                int word = combined.Encode();
                Assert.InRange(word, 2049, 32767);
                Assert.Equal(missing, word / 2048);
                Assert.Equal(photo % 512, (long)(word % 2048 / 4));
                Assert.Equal((int)code, word % 4);
                long last = photo - missing + 15;
                Assert.True(combined.FitsActiveWindow(last, photo));
                Assert.False(combined.FitsActiveWindow(last + 1, photo));
                Assert.False(combined.FitsActiveWindow(photo, last + 1));
                Assert.False(combined.FitsActiveWindow(photo - 1, photo));
            }
        }
        foreach (int missing in new[] { -1, 16, 512 })
            Assert.Throws<ArgumentOutOfRangeException>(() => new PhotoQuality(1000, QualityCode.Bad, missing).Encode());
        Assert.Throws<ArgumentOutOfRangeException>(() => new PhotoQuality(2, QualityCode.Good, 2).Encode());
        Assert.Throws<ArgumentOutOfRangeException>(() => new PhotoQuality(12, (QualityCode)0, 2).Encode());
    }

    [Theory]
    [InlineData("normal")]
    [InlineData("obloy")]
    [InlineData("adaptive")]
    [InlineData("classic")]
    [InlineData("wrap")]
    [InlineData("damaged")]
    [InlineData("stuck-before")]
    [InlineData("too-few-pulses")]
    [InlineData("extra-pulse")]
    [InlineData("stuck-register")]
    [InlineData("bad-phase")]
    [InlineData("write-error")]
    public async Task QualityWireOrderAndRegisterReset(string scenario)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var writes = new ConcurrentQueue<(int Address, int Value)>();
        var reads = new ConcurrentQueue<int>();
        int preview = scenario == "wrap" ? 65533 : 8;
        int offset = preview - 8;
        int Word(int index, int code) => 32768 + (offset + index) % 8192 * 4 + code;
        int ok9 = Word(9, 1), ok13 = Word(13, 1);
        int combined = 2 * 2048 + ((offset + 12) % 512) * 4 + (scenario == "damaged" ? 3 : 2);
        int previousRead = 0, runningReads = 0;
        var server = Pr205CaptureTests.ServeAsync(listener, writes, token,
            rejectWrite: scenario == "write-error" ? (16465, combined) : null,
            startup: (capture, analysis) =>
            {
                if (capture == 2) return new(analysis == 0 ? StartPhase.Paused : StartPhase.Armed, TrackingFault.None, preview, 0);
                if (analysis == 0) return new(StartPhase.Preview, TrackingFault.None, preview, 0);
                runningReads++;
                if (runningReads == 1) return new(StartPhase.Running, TrackingFault.None, preview, 0);
                long count = scenario switch { "too-few-pulses" => 12, "extra-pulse" => 14, _ => offset + 13 };
                return new(scenario == "bad-phase" ? StartPhase.Preview : StartPhase.Running, TrackingFault.None, count, 0);
            },
            qualityRead: word =>
            {
                reads.Enqueue(word);
                if (scenario == "stuck-register" && word == combined) return word;
                if (scenario == "stuck-before" && word == ok9) return word;
                // Each FC06 stays visible for one extra read before the PLC clears it.
                if (word == previousRead) return 0;
                previousRead = word;
                return word;
            });

        var temp = Directory.CreateTempSubdirectory("quality-gap-");
        try
        {
            using var device = new InspectionFrameTests.WaitingCamera();
            var camera = new CameraSession(device);
            await using var equipment = new EquipmentSession(camera, Path.Combine(temp.FullName, "Settings", "config.json"));
            await equipment.OpenControllerAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
            if (scenario == "adaptive")
            {
                var beforeWarmup = writes.Where(w => w.Address == 16465).ToArray();
                await Task.Run(() => InspectionWarmup.Run(), token);
                Assert.Equal(beforeWarmup, writes.Where(w => w.Address == 16465));
            }
            await camera.ConnectAsync(device.Info);
            var router = new InspectionFrameRouter();
            await camera.StartAsync();
            await equipment.SetCaptureActiveAsync(true, router);
            for (int n = 1; n <= preview; n++)
                Assert.False(router.TryRouteToInspection(Shot((ulong)(100 + n), (ulong)n)));
            await using var archive = new ImageArchive(temp.FullName);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var run = new InspectionRun(new() { CapType = CapType.Dark, Dark = new(Adaptive: scenario == "adaptive") }, () => new(),
                () => scenario switch
                {
                    "adaptive" or "classic" => [DefectType.Ovality, DefectType.Inclusion, DefectType.Paint,
                        DefectType.Obloy, DefectType.Underfill],
                    "obloy" => [DefectType.Obloy],
                    _ => [DefectType.Ovality]
                },
                archive, () => new(SaveBad: false, SaveDuplicate: false),
                async q =>
                {
                    await release.Task.WaitAsync(token);
                    await equipment.SendQualitySignalAsync(q);
                }, new(), (_, _) => { });
            await equipment.StartAnalysisAsync(router, run.Input, () => false);
            writes.Clear();
            bool allDetectors = scenario is "adaptive" or "classic";
            var good = allDetectors ? RibbedCapPixels() : InspectionFrameTests.CapPixels();
            var bad = new byte[Size * Size * 3];
            bool flash = scenario == "obloy" || allDetectors;
            if (flash)
            {
                bad = (byte[])good.Clone();
                for (int y = Size / 2 - 9; y <= Size / 2 + 9; y++)
                    Array.Fill(bad, (byte)5, (y * Size + Size / 2 + 90) * 3, 30 * 3);
            }
            // Camera numbers do not equal photo IDs. TriggerIndex is disabled.
            CameraFrame Image(int index, byte[]? pixels = null) =>
                Shot((ulong)(offset + 100 + index), (ulong)(offset + index), pixels: pixels);
            var resumed = Image(12, bad);
            if (scenario == "damaged")
                resumed = resumed with { Info = resumed.Info with { LostPackets = 2 } };
            Assert.True(router.TryRouteToInspection(Image(9, good)));
            Assert.True(router.TryRouteToInspection(resumed));
            Assert.True(router.TryRouteToInspection(Image(11))); // late
            Assert.True(router.TryRouteToInspection(resumed)); // duplicate
            Assert.True(router.TryRouteToInspection(Image(13, good)));
            Assert.Empty(writes);
            release.SetResult();

            if (flash || scenario is "normal" or "wrap" or "damaged")
            {
                await run.DisposeAsync();
                if (flash) Assert.Equal(1, run.Counts.Obloy);
                if (allDetectors) Assert.Equal((2, 1), (run.Counts.Good, run.Counts.Bad));
                Assert.Equal([(16465, ok9), (16465, combined), (16465, ok13)], writes.ToArray());
                Assert.Equal([ok9, ok9, combined, combined, ok13, ok13], reads.ToArray());
                Assert.True(runningReads >= 3);
                Assert.Equal(2, run.Counts.MissedFrames);
                Assert.Equal(scenario == "damaged" ? 2 : 3, run.Counts.Total);
                Assert.Equal(scenario == "damaged" ? 0 : 1, run.Counts.Duplicates);
                Assert.Equal(offset + 11, router.Received);
                Assert.Equal(offset + 13, router.PhotoPosition);
                router.Stop();
                Assert.Null(await router.DrainPreviewAsync(offset + 13, TimeSpan.Zero));
            }
            else
            {
                await Assert.ThrowsAsync<CaptureMismatchException>(() => run.DisposeAsync().AsTask().WaitAsync(token));
                int[] expected = scenario switch
                {
                    "stuck-register" or "write-error" => [ok9, combined],
                    _ => [ok9]
                };
                Assert.Equal(expected, writes.Select(w => w.Value));
                router.Stop();
            }
            await equipment.StopAnalysisAsync();
            await equipment.SetCaptureActiveAsync(false);
            await camera.StopAsync();
        }
        finally { temp.Delete(true); }
        await server.WaitAsync(token);
    }

    [Fact]
    public async Task MoreFramesArriveDuringVerificationAndSecondGapDoesNotOvertakeFirst()
    {
        var temp = Directory.CreateTempSubdirectory("gap-burst-");
        try
        {
            await using var archive = new ImageArchive(temp.FullName);
            var router = new InspectionFrameRouter();
            var sent = new ConcurrentQueue<(long, QualityCode, int)>();
            int inspections = 0;
            var inspectionStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var good = InspectionFrameTests.CapPixels();
            var run = new InspectionRun(new() { CapType = CapType.Dark }, () =>
            {
                if (++inspections == 2) inspectionStarted.TrySetResult();
                return new();
            }, () => [DefectType.Ovality],
                archive, () => new(SaveBad: false, SaveDuplicate: false),
                q => { sent.Enqueue((q.Photo, q.Code, q.MissedBefore)); return Task.CompletedTask; }, new(), (_, _) => { });
            // Initial preview already has one confirmed loss.
            router.TryRouteToInspection(Shot(67, 1));
            router.TryRouteToInspection(Shot(69, 3));
            var boundary = await router.DrainPreviewAsync(3, TimeSpan.FromSeconds(1), _ => Task.FromResult(0UL));
            int reads = 0;
            await router.StartSynchronizedAsync(run.Input, 3, () => Task.CompletedTask, boundary,
                () => Task.CompletedTask, async () =>
                {
                    if (++reads != 1) return 10;
                    readStarted.SetResult();
                    await release.Task;
                    return 6; // a stale sample in transit
                });
            Assert.True(router.TryRouteToInspection(Shot(70, 4, pixels: good)));
            Assert.True(router.TryRouteToInspection(Shot(72, 6, pixels: good)));
            await readStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(router.TryRouteToInspection(Shot(73, 7, pixels: good)));
            Assert.True(router.TryRouteToInspection(Shot(76, 10, pixels: good)));
            // The detector is running while FC03 is still blocked, but no quality can overtake it.
            await inspectionStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal([(4L, QualityCode.Good, 0)], sent.ToArray());
            release.SetResult();
            await run.DisposeAsync();
            Assert.True(reads >= 5);
            Assert.Equal([(4L, QualityCode.Good, 0), (6L, QualityCode.Good, 1),
                (7L, QualityCode.Good, 0), (10L, QualityCode.Good, 2)], sent.ToArray());
            Assert.Equal(3, run.Counts.MissedFrames);
            Assert.Equal(4, run.Counts.Good);
            Assert.Equal(6, router.Received);
            Assert.True(router.TryRouteToInspection(Shot(75, 9))); // old frame cannot claim another ID
            Assert.Equal(10, router.PhotoPosition);
            router.Stop();
            Assert.Null(await router.DrainPreviewAsync(10, TimeSpan.Zero));
        }
        finally { temp.Delete(true); }
    }

    [Theory]
    [InlineData(65534L, 2L, 65535L)]
    [InlineData(4294967294L, 1L, 0L)]
    public async Task HandlesFrameAndTriggerWrap(long before, long after, long late)
    {
        var router = new InspectionFrameRouter();
        var queue = Channel.CreateUnbounded<InspectionFrame>();
        await router.StartSynchronizedAsync(queue.Writer, 0, () => Task.CompletedTask,
            readRunningPhotos: () => Task.FromResult(5L));
        router.TryRouteToInspection(Shot((ulong)before, 10, uint.MaxValue - 1));
        router.TryRouteToInspection(Shot((ulong)after, 13, 1));
        router.TryRouteToInspection(Shot((ulong)late, late == 0 ? 12UL : 11UL, late == 0 ? 0 : uint.MaxValue));
        router.TryRouteToInspection(Shot((ulong)after + 1, 14, 2));
        Assert.Equal(1, (await queue.Reader.ReadAsync()).Photo);
        var item = await queue.Reader.ReadAsync();
        Assert.Equal(4, item.Photo);
        Assert.Equal(2, item.Gap!.Count);
        await item.VerifyBoundary!();
        Assert.Equal(5, (await queue.Reader.ReadAsync()).Photo);
        Assert.False(queue.Reader.TryRead(out _));
        Assert.Equal(3, router.Received);
        Assert.Equal(5, router.PhotoPosition);
    }

    [Theory]
    [InlineData(12, 12, 11)] // two missing frame numbers, one missing trigger
    [InlineData(12, 8, 12)]  // clock reset
    [InlineData(26, 26, 26)] // beyond the live queue
    [InlineData(8, 12, 12)]  // reverse
    public async Task AmbiguousJumpCannotReachTheQualityWorker(int number, int timestamp, int trigger)
    {
        var router = new InspectionFrameRouter();
        var queue = Channel.CreateUnbounded<InspectionFrame>();
        await router.StartSynchronizedAsync(queue.Writer, 0, () => Task.CompletedTask,
            readRunningPhotos: () => throw new InvalidOperationException("Unexpected read"));
        router.TryRouteToInspection(Shot(9, 9, 9));
        router.TryRouteToInspection(Shot((ulong)number, (ulong)timestamp, (uint)trigger));
        Assert.Equal(1, (await queue.Reader.ReadAsync()).Photo);
        await Assert.ThrowsAsync<InvalidOperationException>(() => queue.Reader.Completion.WaitAsync(TimeSpan.FromSeconds(1)));
    }
}
