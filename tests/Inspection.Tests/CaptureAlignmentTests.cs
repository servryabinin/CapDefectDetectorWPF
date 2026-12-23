using System.Threading.Channels;
using Inspection.Camera;
using Inspection.Wpf.Equipment;
using Inspection.Wpf.Vision;
using Xunit;

namespace Inspection.Tests;

public sealed class CaptureAlignmentTests
{
    [Fact]
    public void InFlightFramesAndIntermittentOrStaleSamplesDoNotEndInspection()
    {
        var check = new CaptureAlignment(() => 0, e => throw e);
        for (int i = 0; i < 4; i++) check.Observe(30, 29, 29, i * 90);
        check.Observe(30, 29, 31, 360); // both frames arrived during FC03
        for (int i = 0; i < 4; i++) check.Observe(32, 31, 31, 450 + i * 90);
        check.Observe(33, 33, 33, 810);
        for (int i = 0; i < 4; i++) check.Observe(34, 33, 33, 900 + i * 90);
        check.Observe(35, 34, 34, 3000); // monitoring was temporarily unavailable
        for (int i = 0; i < 4; i++) check.Observe(40, 41, 41, 3100 + i * 90);
        Assert.Null(check.Fault);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public void RequiresBothElapsedTimeAndRepeatedMismatchEvenWhenTheLineKeepsMoving(int offset)
    {
        var errors = new List<CaptureMismatchException>();
        var check = new CaptureAlignment(() => 0, errors.Add);
        for (int i = 0; i < 5; i++)
        {
            long photos = 65534 + i;
            check.Observe(photos, photos + offset, photos + offset, 60 * i);
        }
        Assert.Empty(errors);
        check.Observe(65539, 65539 + offset, 65539 + offset, 300);
        check.Observe(65540, 65540, 65540, 500);
        Assert.Equal(Assert.Single(errors).Message, check.Fault);
        Assert.Contains("65539", check.Fault);
        Assert.Contains(offset > 0 ? "больше" : "меньше", check.Fault);
    }

    [Fact]
    public void OneMissedTriggerCannotHideBehindSubsequentFramesDuringPolling()
    {
        // Vary the conveyor period and the phase of FC03 relative to the camera.
        // Synthetic delivery latency 10 ms, PLC sample midway through a 12 ms read.
        for (int period = 50; period <= 120; period++)
        {
            foreach (int missing in new[] { 0, 1 })
            {
                var check = new CaptureAlignment(() => 0, _ => { });
                for (int t = 150; t < 5000 && check.Fault is null; t += check.IntervalMs)
                {
                    long photos = (t + 6) / period;
                    long before = (t - 10) / period - missing;
                    t += 12;
                    if (photos > (t - 10) / period - missing) t += CaptureAlignment.InTransitMs;
                    long after = (t - 10) / period - missing;
                    check.Observe(photos, before, after, t);
                }
                Assert.True((check.Fault is not null) == (missing == 1), $"period {period}, missed {missing}");
            }
        }
    }

    [Fact]
    public async Task OldCheckCannotCloseNewAnalysisAndPreviewDoesNotLatchAnAnalysisFault()
    {
        var router = new InspectionFrameRouter();
        var first = Channel.CreateUnbounded<InspectionFrame>();
        await router.StartSynchronizedAsync(first.Writer, 0, () => Task.CompletedTask);
        var old = new CaptureAlignment(() => router.Received, e => router.FailSynchronization(first.Writer, e));
        router.Stop();
        var preview = old.Preview();
        var second = Channel.CreateUnbounded<InspectionFrame>();
        await router.StartSynchronizedAsync(second.Writer, 0, () => Task.CompletedTask);
        for (int i = 0; i < 5; i++)
        {
            old.Observe(1, 0, 0, i * 100);
            preview.Observe(1, 0, 0, i * 100);
        }
        Assert.NotNull(old.Fault);
        Assert.Null(preview.Fault);
        var frame = new CameraFrame(new(150, 1, 1, "Bgr24", 1, 0, 0, 0), default, null) { Triggered = true };
        Assert.True(router.TryRouteToInspection(frame));
        Assert.True(router.TryRouteToInspection(frame));
        Assert.Equal(1, router.Received);
        Assert.False((await second.Reader.ReadAsync()).Duplicate);
        Assert.True((await second.Reader.ReadAsync()).Duplicate);
    }
}
