using System.Threading.Channels;
using Inspection.Camera;
using Inspection.Wpf.Archive;
using Inspection.Wpf.Equipment;
using Inspection.Wpf.Logging;
using Inspection.Wpf.Vision;
using Xunit;

namespace Inspection.Tests;

public sealed class InspectionFrameTests
{
    private readonly InspectionFrameRouter router = new();
    private readonly Channel<InspectionFrame> queue = Channel.CreateUnbounded<InspectionFrame>();

    private static CameraFrame Frame(ulong number, uint trigger = 0, uint lost = 0, bool triggered = false)
        => new(new FrameInfo(number, CapSize, CapSize, "Bgr24", number + 10, 0, trigger, lost), default, null)
            { Triggered = triggered };

    [Fact]
    public async Task WarmupExercisesEveryDetectorForAllFiveContourModesOffline()
    {
        var completed = new List<DefectType>();
        await Task.Run(() => InspectionWarmup.Run((type, _) => completed.Add(type)));

        DefectType[] detectors = [DefectType.Ovality, DefectType.Inclusion, DefectType.Paint,
            DefectType.Obloy, DefectType.Underfill];
        Assert.Equal(Enumerable.Repeat(detectors, 5).SelectMany(types => types), completed);
    }

    [Fact]
    public async Task SetupCanCaptureOneImageWithoutStartingInspectionOrStream()
    {
        using var camera = new WaitingCamera();
        var session = new CameraSession(camera);
        int published = 0;
        session.FrameReceived += _ => published++;
        await session.ConnectAsync(camera.Info);
        try
        {
            var shot = await session.CaptureSetupFrameAsync();
            Assert.Equal(43UL, shot.Info.Number);
            Assert.Equal(CapSize * CapSize * 3, shot.PreviewBgr24!.Length);
            Assert.Equal(0, published);
            Assert.Null(session.Completion);
            Assert.False(camera.Waiting.Task.IsCompleted);
        }
        finally { await session.DisconnectAsync(); }
    }

    [Fact]
    public async Task GrabStartedBeforeConfirmationDeliversFirstFrameToAnalysisAndSetup()
    {
        using var camera = new WaitingCamera();
        var session = new CameraSession(camera);
        session.FrameReceived += frame => router.TryRouteToInspection(frame);
        await session.ConnectAsync(camera.Info);
        await session.StartAsync();
        try
        {
            await camera.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(2));
            var setup = session.CaptureSetupFrameAsync();
            router.StartLocal(queue.Writer);
            camera.Deliver.Set();
            var first = await queue.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Same(first.Frame, await setup);
            Assert.Equal(42UL, first.Frame.Info.Number);
            Assert.False(queue.Reader.TryRead(out _));
        }
        finally
        {
            await session.DisconnectAsync();
        }
    }

    [Fact]
    public async Task PreviewDrainFailsOnMissingOrFreeRunningFrames()
    {
        router.TryRouteToInspection(Frame(7, triggered: true));
        await Assert.ThrowsAsync<InvalidOperationException>(() => router.DrainPreviewAsync(2, TimeSpan.Zero));
        router.ResetStream();
        router.TryRouteToInspection(Frame(8));
        await Assert.ThrowsAsync<InvalidOperationException>(() => router.DrainPreviewAsync(1, TimeSpan.Zero));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LatePreviewCannotBecomeProductionFrame(bool conversionDelayed)
    {
        var old = Frame(5, triggered: true);
        await router.DrainPreviewAsync(0, TimeSpan.FromSeconds(1));
        if (!conversionDelayed) router.TryRouteToInspection(old);
        await Assert.ThrowsAsync<InvalidOperationException>(() => router.StartSynchronizedAsync(queue.Writer, 0, () =>
        {
            if (conversionDelayed) router.TryRouteToInspection(old);
            return Task.CompletedTask;
        }));
        Assert.False(router.TryRouteToInspection(Frame(6, triggered: true)));
        Assert.False(queue.Reader.TryRead(out _));
    }

    [Fact]
    public async Task TooManyFramesBeforeRunningConfirmationAbortWithoutPublishingAny()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => router.StartSynchronizedAsync(queue.Writer, 0, () =>
        {
            for (ulong i = 1; i <= 17; i++)
                router.TryRouteToInspection(Frame(i, triggered: true));
            return Task.CompletedTask;
        }));
        Assert.False(queue.Reader.TryRead(out _));
    }

    [Fact]
    public async Task FailedStartKeepsPreviewAndAllowsRetry()
    {
        await Assert.ThrowsAsync<TimeoutException>(() => router.StartSynchronizedAsync(queue.Writer, 0,
            () => Task.FromException(new TimeoutException())));
        Assert.False(router.TryRouteToInspection(Frame(80, triggered: true)));
        await router.StartSynchronizedAsync(queue.Writer, 1, () => Task.CompletedTask);
        Assert.True(router.TryRouteToInspection(Frame(81, triggered: true)));
        Assert.True(queue.Reader.TryRead(out var result));
        Assert.Equal(81UL, result.Frame.Info.Number);
        router.Stop();
        await router.DrainPreviewAsync(2, TimeSpan.Zero);
        await router.StartSynchronizedAsync(queue.Writer, 2, () => Task.CompletedTask);
        Assert.True(router.TryRouteToInspection(Frame(82, triggered: true)));
        Assert.True(queue.Reader.TryRead(out var next));
        Assert.Equal(82UL, next.Frame.Info.Number);
    }

    [Fact]
    public async Task RebaseSurvivesAnalysisRestartButNotNewCapture()
    {
        router.TryRouteToInspection(Frame(65534, triggered: true));
        router.TryRouteToInspection(Frame(1, triggered: true)); // missing 65535
        var pause = await router.DrainPreviewAsync(3, TimeSpan.FromSeconds(1), _ => Task.FromResult(0UL));
        await Assert.ThrowsAsync<TimeoutException>(() => router.StartSynchronizedAsync(queue.Writer, 3,
            () => Task.FromException(new TimeoutException()), pause));
        Assert.Equal(2, router.PhotoPosition);
        await router.StartSynchronizedAsync(queue.Writer, 3, () => Task.CompletedTask, pause);
        Assert.True(router.TryRouteToInspection(Frame(2, triggered: true)));
        Assert.True(queue.Reader.TryRead(out var a));
        Assert.Equal(4, a.Photo);
        Assert.Null(a.VerifyBoundary);
        router.Stop();
        Assert.Null(await router.DrainPreviewAsync(4, TimeSpan.Zero));
        await router.StartSynchronizedAsync(queue.Writer, 4, () => Task.CompletedTask);
        Assert.True(router.TryRouteToInspection(Frame(3, triggered: true)));
        Assert.True(queue.Reader.TryRead(out var b));
        Assert.Equal(5, b.Photo);
        Assert.Equal(4, router.Received);
        router.Stop();
        router.ResetStream();
        Assert.Equal(0, router.PhotoPosition);
        Assert.Equal(0, router.Received);
    }

    [Theory]
    [InlineData(11, 21, 11)] // captured before the timestamp latch
    [InlineData(13, 30, 13)] // one more frame lost AFTER the pause
    [InlineData(12, 30, 14)] // trigger counter skipped an extra pulse
    public async Task AmbiguousFirstFrameNeverEntersFifo(int number, int timestamp, int trigger)
    {
        router.TryRouteToInspection(Frame(10, 10, triggered: true));
        var pause = await router.DrainPreviewAsync(2, TimeSpan.FromSeconds(1), _ => Task.FromResult(22UL));
        await router.StartSynchronizedAsync(queue.Writer, 2, () => Task.CompletedTask, pause, () => Task.CompletedTask);
        var shot = Frame((ulong)number, (uint)trigger, triggered: true);
        Assert.False(router.TryRouteToInspection(shot with { Info = shot.Info with { DeviceTimestamp = (ulong)timestamp } }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => queue.Reader.Completion.WaitAsync(TimeSpan.FromSeconds(1)));
        Assert.False(queue.Reader.TryRead(out _));
    }

    [Fact]
    public async Task FirstFrameCanFollowAnEntirelyLostPreviewOnlyWithConfirmedClock()
    {
        var pause = await router.DrainPreviewAsync(2, TimeSpan.FromSeconds(1), _ => Task.FromResult(20UL));
        await router.StartSynchronizedAsync(queue.Writer, 2, () => Task.CompletedTask, pause, () => Task.CompletedTask);
        router.Stop(); // no frame yet, the next run must obtain a fresh boundary
        Assert.Equal(0, router.PhotoPosition);
        pause = await router.DrainPreviewAsync(2, TimeSpan.FromSeconds(1), _ => Task.FromResult(21UL));
        await router.StartSynchronizedAsync(queue.Writer, 2, () => Task.CompletedTask, pause, () => Task.CompletedTask);
        Assert.True(router.TryRouteToInspection(Frame(12, triggered: true)));
        Assert.True(queue.Reader.TryRead(out var result));
        Assert.Equal(3, result.Photo);
        Assert.NotNull(result.VerifyBoundary);
        Assert.Equal(1, router.Received);
        Assert.Equal(3, router.PhotoPosition);
        Assert.True(router.TryRouteToInspection(Frame(14, triggered: true)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => queue.Reader.Completion.WaitAsync(TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public async Task LateInFlightImageRemovesDeficitWithoutApplyingAnOffset()
    {
        router.TryRouteToInspection(Frame(20, triggered: true));
        var pause = await router.DrainPreviewAsync(2, TimeSpan.FromSeconds(1), _ =>
        {
            router.TryRouteToInspection(Frame(21, triggered: true));
            return Task.FromResult(32UL);
        });
        Assert.Null(pause);
        await router.StartSynchronizedAsync(queue.Writer, 2, () => Task.CompletedTask, pause, () => Task.CompletedTask);
        Assert.True(router.TryRouteToInspection(Frame(22, triggered: true)));
        Assert.True(queue.Reader.TryRead(out var result));
        Assert.Equal(3, result.Photo);
        Assert.Null(result.VerifyBoundary);
        Assert.Equal(router.Received, router.PhotoPosition);
    }

    [Fact]
    public async Task TailNeedsCameraClockAndPauseMustRemainStable()
    {
        router.TryRouteToInspection(Frame(10, triggered: true));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            router.DrainPreviewAsync(2, TimeSpan.FromSeconds(1), _ => Task.FromResult(0UL)));
        var pause = await router.DrainPreviewAsync(2, TimeSpan.FromSeconds(1), _ => Task.FromResult(22UL));
        Assert.False(router.TryRouteToInspection(Frame(11, triggered: true)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => router.StartSynchronizedAsync(queue.Writer,
            2, () => Task.CompletedTask, pause, () => Task.CompletedTask));
        Assert.Null(await router.DrainPreviewAsync(2, TimeSpan.Zero));
        Assert.False(queue.Reader.TryRead(out _));
    }

    [Fact]
    public async Task LostPreviewNeverMasksMissingFirstProductionFrame()
    {
        router.TryRouteToInspection(Frame(10, triggered: true));
        router.TryRouteToInspection(Frame(12, triggered: true));
        var boundary = await router.DrainPreviewAsync(3, TimeSpan.FromSeconds(1), _ => Task.FromResult(0UL));
        await router.StartSynchronizedAsync(queue.Writer, 3, () => Task.CompletedTask, boundary);
        router.TryRouteToInspection(Frame(14, triggered: true));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => queue.Reader.Completion.WaitAsync(TimeSpan.FromSeconds(1)));
        Assert.Contains("№13", error.Message);
        Assert.False(queue.Reader.TryRead(out _));
    }

    [Fact]
    public async Task FirstAnalysisFrameIsCheckedAgainstLastPreview()
    {
        router.TryRouteToInspection(Frame(100, triggered: true));
        await router.StartSynchronizedAsync(queue.Writer, 1, () => Task.CompletedTask);
        router.TryRouteToInspection(Frame(102, triggered: true));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => queue.Reader.Completion.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Contains("№101", error.Message);
        Assert.Contains("№102", error.Message);
    }

    [Fact]
    public void HandlesDuplicatesAndCounterWrap()
    {
        var monitor = new FrameSequenceMonitor(null);
        Assert.False(monitor.IsDuplicateOrThrow(Frame(65534, uint.MaxValue - 1).Info));
        Assert.False(monitor.IsDuplicateOrThrow(Frame(65535, uint.MaxValue).Info));
        Assert.True(monitor.IsDuplicateOrThrow(Frame(65534, uint.MaxValue - 1).Info));
        Assert.False(monitor.IsDuplicateOrThrow(Frame(1, 0).Info));
        Assert.False(monitor.IsDuplicateOrThrow(Frame(2, 1).Info));
        monitor = new FrameSequenceMonitor(Frame(uint.MaxValue).Info);
        Assert.False(monitor.IsDuplicateOrThrow(Frame(0).Info));
        Assert.False(monitor.IsDuplicateOrThrow(Frame(1).Info));
    }

    [Fact]
    public void DetectsTriggerGapAndDamagedFrameIndependently()
    {
        var monitor = new FrameSequenceMonitor(Frame(102, 502).Info);
        var trigger = Assert.Throws<InvalidOperationException>(() => monitor.IsDuplicateOrThrow(Frame(103, 504).Info));
        Assert.Contains("триггеров", trigger.Message);
        Assert.False(monitor.IsDuplicateOrThrow(Frame(103, 503, 4).Info));
        Assert.False(monitor.IsDuplicateOrThrow(Frame(104, 504).Info));
        Assert.Throws<InvalidOperationException>(() => monitor.IsDuplicateOrThrow(Frame(106, 506, 1).Info));
    }

    [Fact]
    public async Task OverflowEndsRunWithoutOverwritingOlderFramesAndCanRestart()
    {
        var small = Channel.CreateBounded<InspectionFrame>(1);
        router.StartLocal(small.Writer);
        router.TryRouteToInspection(Frame(7));
        router.TryRouteToInspection(Frame(8));
        Assert.False(router.TryRouteToInspection(Frame(9)));
        Assert.True(small.Reader.TryRead(out var earlier));
        Assert.Equal(7UL, earlier.Frame.Info.Number);
        await Assert.ThrowsAsync<InvalidOperationException>(() => small.Reader.Completion.WaitAsync(TimeSpan.FromSeconds(2)));
        router.Stop();
        router.ResetStream();
        router.StartLocal(queue.Writer);
        router.TryRouteToInspection(Frame(1));
        Assert.True(queue.Reader.TryRead(out var next));
        Assert.Equal(1UL, next.Frame.Info.Number);
    }

    internal const int CapSize = 320;

    internal static byte[] CapPixels()
    {
        // A bright insert, dark wall and reflective rim as seen by the production camera.
        var pixels = new byte[CapSize * CapSize * 3];
        for (int y = 0; y < CapSize; y++)
        for (int x = 0; x < CapSize; x++)
        {
            int dx = x - CapSize / 2, dy = y - CapSize / 2;
            int d2 = dx * dx + dy * dy;
            byte value = d2 < 58 * 58 ? (byte)165 : d2 < 93 * 93 ? (byte)5 :
                d2 <= 96 * 96 ? (byte)90 : (byte)26;
            Array.Fill(pixels, value, (y * CapSize + x) * 3, 3);
        }

        return pixels;
    }

    [Fact]
    public async Task MissingContourStillCountsAndContinuesWhenArchiveCannotBeWritten()
    {
        string blockedPath = Path.GetTempFileName();
        try
        {
            var signals = new List<bool>();
            await using var archive = new ImageArchive(blockedPath);
            var run = new InspectionRun(new() { CapType = CapType.Dark }, () => new(), () => [DefectType.Ovality],
                archive, () => new(SaveBad: false),
                q => { signals.Add(q.Code == QualityCode.Good); return Task.CompletedTask; }, new(), (_, _) => { });
            Assert.True(run.Input.TryWrite(new(Frame(1) with { PreviewBgr24 = new byte[CapSize * CapSize * 3] }, false, 1)));
            Assert.True(run.Input.TryWrite(new(Frame(2) with { PreviewBgr24 = CapPixels() }, false, 2)));
            await run.DisposeAsync();
            Assert.Equal([false, true], signals);
            Assert.Equal(1, run.Counts.ContourNotFound);
            Assert.Equal(1, run.Counts.Bad);
            Assert.Equal(1, run.Counts.Good);
        }
        finally { File.Delete(blockedPath); }
    }

    [Fact]
    public async Task InvalidFrameIsNotReportedAsMissingContour()
    {
        int signals = 0;
        await using var archive = new ImageArchive(AppContext.BaseDirectory);
        var run = new InspectionRun(new() { CapType = CapType.Dark }, () => new(), () => [DefectType.Ovality],
            archive, () => new(),
            _ => { signals++; return Task.CompletedTask; }, new(), (_, _) => { });
        Assert.True(run.Input.TryWrite(new(Frame(1) with { PreviewBgr24 = [] }, false, 1)));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => run.DisposeAsync().AsTask());
        Assert.Contains("Некорректный размер кадра", error.Message);
        Assert.Equal(0, signals);
        Assert.Equal(0, run.Counts.Total);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedWriteDoesNotStopAnalysisButRealFrameGapStillDoes(bool failWrite)
    {
        var pixels = CapPixels();
        int signals = 0;
        await using var archive = new ImageArchive(AppContext.BaseDirectory);
        var run = new InspectionRun(new() { CapType = CapType.Dark }, () => new(), () => [DefectType.Ovality],
            archive, () => new(SaveBad: false, SaveDuplicate: false),
            _ =>
            {
                signals++;
                return failWrite && signals == 2 ? Task.FromException(new TimeoutException()) : Task.CompletedTask;
            }, new(), (_, _) => { });
        router.StartLocal(run.Input);
        foreach (ulong number in new ulong[] { 105, 106, 106, 107, 109, 110 })
            router.TryRouteToInspection(Frame(number) with { PreviewBgr24 = pixels });
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => run.Completion.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Contains("№108", error.Message);
        Assert.Equal(3, signals);
        Assert.Equal(3, run.Counts.Total);
        Assert.Equal(1, run.Counts.Duplicates);
    }

    [Fact]
    public async Task IncompleteFrameGetsOwnIdAndArchiveButNoGoodOrBadVerdict()
    {
        var temp = Directory.CreateTempSubdirectory("incomplete-");
        try
        {
            var signals = new List<PhotoQuality>();
            int reports = 0;
            await using var archive = new ImageArchive(temp.FullName);
            var run = new InspectionRun(new() { CapType = CapType.Dark }, () => new(), () => [DefectType.Ovality],
                archive, () => new(SaveBad: false, SaveGood: false, SaveDuplicate: false),
                q => { signals.Add(q); return Task.CompletedTask; }, new(), (_, _) => reports++);
            router.TryRouteToInspection(Frame(77, triggered: true));
            await router.StartSynchronizedAsync(run.Input, 1, () => Task.CompletedTask);
            var damaged = Frame(78, lost: 98, triggered: true) with { PreviewBgr24 = CapPixels() };
            router.TryRouteToInspection(damaged);
            router.TryRouteToInspection(damaged);
            router.TryRouteToInspection(Frame(79, lost: 2, triggered: true) with { Pixels = new byte[] { 4, 5 } });
            router.TryRouteToInspection(Frame(80, triggered: true) with { PreviewBgr24 = CapPixels() });
            router.Stop();
            await run.DisposeAsync();
            Assert.Equal([new(2, QualityCode.Unchecked), new(3, QualityCode.Unchecked), new(4, QualityCode.Good)], signals);
            Assert.Equal(1, reports);
            Assert.Equal(1, run.Counts.Good);
            Assert.Equal(0, run.Counts.Bad);
            await archive.DisposeAsync();
            Assert.NotEmpty(temp.GetFiles("*Неполный кадр*.png", SearchOption.AllDirectories));
            var raw = Assert.Single(temp.GetFiles("*Неполный кадр*.raw", SearchOption.AllDirectories));
            Assert.Equal(new byte[] { 4, 5 }, File.ReadAllBytes(raw.FullName));
        }
        finally { temp.Delete(true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MissingUnderfillSignalSkipsOnlyThatCheck(bool onlyUnderfill)
    {
        var settings = new DefectSettings();
        settings.Underfill.RectHeightCoef = 0.0001;
        var signals = new List<QualityCode>();
        var warnings = new System.Collections.Concurrent.ConcurrentQueue<SystemLogEntry>();
        SystemLog.EventWritten += warnings.Enqueue;
        var temp = Directory.CreateTempSubdirectory("underfill-");
        try
        {
            await using var archive = new ImageArchive(temp.FullName);
            var run = new InspectionRun(new() { CapType = CapType.Dark }, () => settings,
                () => onlyUnderfill ? [DefectType.Underfill] : [DefectType.Underfill, DefectType.Ovality],
                archive, () => new(SaveBad: false, SaveGood: false),
                q => { signals.Add(q.Code); return Task.CompletedTask; }, new(), (_, _) => { });
            router.StartLocal(run.Input);
            router.TryRouteToInspection(Frame(510) with { PreviewBgr24 = CapPixels() });
            router.TryRouteToInspection(Frame(511) with { PreviewBgr24 = new byte[CapSize * CapSize * 3] });
            await run.DisposeAsync();
            Assert.Equal([onlyUnderfill ? QualityCode.Unchecked : QualityCode.Good, QualityCode.Bad], signals);
            Assert.Contains(warnings, x => x.Message.Contains("Кадр №510") && x.Message.Contains("сигнал для анализа недолива"));
        }
        finally
        {
            SystemLog.EventWritten -= warnings.Enqueue;
            temp.Delete(true);
        }
    }

    internal sealed class WaitingCamera : ICamera, ICameraProvider, IPreviewBoundary
    {
        public ulong Clock { get; init; }
        public ulong? ReadPreviewBoundary() => Clock;
        public TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public AutoResetEvent Deliver { get; } = new(false);
        public CameraInfo Info { get; } = new("test", "camera", "1", "test", "");
        public bool IsConnected => true;
        public IReadOnlyList<CameraInfo> Discover() => [Info];
        public ICamera Open(CameraInfo camera) => this;
        public void Start() { }
        public void Stop() { }
        public CameraFrame? Grab(bool includePreview)
        {
            Waiting.TrySetResult();
            return Deliver.WaitOne(50) ? Frame(42, triggered: true) with { PreviewBgr24 = CapPixels() } : null;
        }
        public CameraFrame CaptureSingle() => Frame(43) with { PreviewBgr24 = CapPixels() };
        public IReadOnlyList<CameraParameterInfo> ReadParameters() => throw new NotSupportedException();
        public void SetParameter(string name, string value) => throw new NotSupportedException();
        public string SaveUserSet() => throw new NotSupportedException();
        public void Configure(CameraOptions options) => throw new NotSupportedException();
        public void Dispose() => Deliver.Dispose();
    }
}
