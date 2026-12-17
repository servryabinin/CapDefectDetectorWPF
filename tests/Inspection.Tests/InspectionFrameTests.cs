using System.Threading.Channels;
using Inspection.Camera;
using Inspection.Wpf.Vision;
using Xunit;

namespace Inspection.Tests;

public sealed class InspectionFrameTests
{
    private readonly InspectionFrameRouter router = new();
    private readonly Channel<InspectionFrame> queue = Channel.CreateUnbounded<InspectionFrame>();

    private static CameraFrame Frame(ulong number, uint trigger = 0, uint lost = 0, bool triggered = false)
        => new(new FrameInfo(number, 96, 96, "Bgr24", number + 10, 0, trigger, lost), default, null)
            { Triggered = triggered };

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
            await router.StartAsync(queue.Writer, () => Task.CompletedTask);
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
    public async Task OnlyFramesReceivedAfterConfirmationReachAnalysis()
    {
        var ack = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.False(router.TryRouteToInspection(Frame(7)));
        var start = router.StartAsync(queue.Writer, () => ack.Task);
        Assert.False(router.TryRouteToInspection(Frame(8)));
        var stillConverting = Frame(9);
        ack.SetResult();
        await start;
        Assert.False(router.TryRouteToInspection(stillConverting));
        Assert.True(router.TryRouteToInspection(Frame(10)));
        Assert.True(queue.Reader.TryRead(out var result));
        Assert.Equal(10UL, result.Frame.Info.Number);
        Assert.False(queue.Reader.TryRead(out _));
        router.Stop();
        Assert.False(router.TryRouteToInspection(Frame(11)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TriggerDuringStartIsNeverAssignedToTheNextCap(bool conversionDelayed)
    {
        var ack = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var start = router.StartAsync(queue.Writer, () => ack.Task);
        var ambiguous = Frame(5, triggered: true);
        if (!conversionDelayed)
            router.TryRouteToInspection(ambiguous);
        ack.SetResult();
        if (conversionDelayed)
        {
            await start;
            router.TryRouteToInspection(ambiguous);
            await Assert.ThrowsAsync<InvalidOperationException>(() => queue.Reader.Completion.WaitAsync(TimeSpan.FromSeconds(2)));
        }
        else
            await Assert.ThrowsAsync<InvalidOperationException>(() => start);

        Assert.False(router.TryRouteToInspection(Frame(6, triggered: true)));
        Assert.False(queue.Reader.TryRead(out _));
    }

    [Fact]
    public async Task FailedStartKeepsPreviewAndAllowsRetry()
    {
        await Assert.ThrowsAsync<TimeoutException>(() => router.StartAsync(queue.Writer,
            () => Task.FromException(new TimeoutException())));
        Assert.False(router.TryRouteToInspection(Frame(80)));
        await router.StartAsync(queue.Writer, () => Task.CompletedTask);
        Assert.True(router.TryRouteToInspection(Frame(81)));
        Assert.True(queue.Reader.TryRead(out var result));
        Assert.Equal(81UL, result.Frame.Info.Number);
    }

    [Fact]
    public async Task FirstAnalysisFrameIsCheckedAgainstLastPreview()
    {
        router.TryRouteToInspection(Frame(100));
        await router.StartAsync(queue.Writer, () => Task.CompletedTask);
        router.TryRouteToInspection(Frame(102));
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
        var loss = Assert.Throws<InvalidOperationException>(() => monitor.IsDuplicateOrThrow(Frame(103, 503, 4).Info));
        Assert.Contains("пакетов: 4", loss.Message);
    }

    [Fact]
    public async Task OverflowEndsRunWithoutOverwritingOlderFramesAndCanRestart()
    {
        var small = Channel.CreateBounded<InspectionFrame>(1);
        await router.StartAsync(small.Writer, () => Task.CompletedTask);
        router.TryRouteToInspection(Frame(7));
        router.TryRouteToInspection(Frame(8));
        Assert.False(router.TryRouteToInspection(Frame(9)));
        Assert.True(small.Reader.TryRead(out var earlier));
        Assert.Equal(7UL, earlier.Frame.Info.Number);
        await Assert.ThrowsAsync<InvalidOperationException>(() => small.Reader.Completion.WaitAsync(TimeSpan.FromSeconds(2)));
        router.Stop();
        router.ResetStream();
        await router.StartAsync(queue.Writer, () => Task.CompletedTask);
        router.TryRouteToInspection(Frame(1));
        Assert.True(queue.Reader.TryRead(out var next));
        Assert.Equal(1UL, next.Frame.Info.Number);
    }

    internal static byte[] CapPixels()
    {
        // Synthetic silhouette for the dark-cap contour and ovality detector.
        var pixels = new byte[96 * 96 * 3];
        for (int y = 0; y < 96; y++)
            for (int x = 0; x < 96; x++)
                if ((x - 48) * (x - 48) + (y - 48) * (y - 48) < 30 * 30)
                    Array.Fill(pixels, (byte)255, (y * 96 + x) * 3, 3);

        return pixels;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RealProcessorStopsQualityAtGapOrFailedWrite(bool failWrite)
    {
        var pixels = CapPixels();
        int signals = 0;
        var run = new InspectionRun(new() { CapType = CapType.Dark }, () => new(), () => [DefectType.Ovality],
            new(AppContext.BaseDirectory), () => new(SaveBad: false, SaveDuplicate: false),
            _ =>
            {
                signals++;
                return failWrite && signals == 2 ? Task.FromException(new TimeoutException()) : Task.CompletedTask;
            }, new(), (_, _) => { });
        await router.StartAsync(run.Input, () => Task.CompletedTask);
        foreach (ulong number in new ulong[] { 105, 106, 106, 107, 109, 110 })
            router.TryRouteToInspection(Frame(number) with { PreviewBgr24 = pixels });
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => run.Completion.WaitAsync(TimeSpan.FromSeconds(10)));
        if (failWrite)
        {
            Assert.IsType<TimeoutException>(error.InnerException);
            Assert.Contains("№106", error.Message);
            Assert.Equal(2, signals);
            return;
        }
        Assert.Contains("№108", error.Message);
        Assert.Equal(3, signals);
        Assert.Equal(3, run.Counts.Total);
        Assert.Equal(1, run.Counts.Duplicates);
    }

    internal sealed class WaitingCamera : ICamera, ICameraProvider
    {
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
            return Deliver.WaitOne(50) ? Frame(42, triggered: true) with { PreviewBgr24 = [1, 2, 3] } : null;
        }
        public CameraFrame CaptureSingle() => throw new NotSupportedException();
        public IReadOnlyList<CameraParameterInfo> ReadParameters() => throw new NotSupportedException();
        public void SetParameter(string name, string value) => throw new NotSupportedException();
        public string SaveUserSet() => throw new NotSupportedException();
        public void Configure(CameraOptions options) => throw new NotSupportedException();
        public void Dispose() => Deliver.Dispose();
    }
}
