using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading.Channels;
using Inspection.Camera;
using Inspection.Wpf.Archive;
using Inspection.Wpf.Equipment;
using Inspection.Wpf.Reports;
using Inspection.Wpf.Settings;
using Inspection.Wpf.Vision;
using Xunit;

namespace Inspection.Tests;

public sealed class Pr205CaptureTests
{
    private static Task<Pr205Start?> StartAsync(EquipmentSession equipment) =>
        equipment.StartAnalysisAsync(new InspectionFrameRouter(), Channel.CreateBounded<InspectionFrame>(16).Writer, () => false);

    [Fact]
    public void ExistingProfilesGetCaptureAndTrackingRegisters()
    {
        var map = JsonSerializer.Deserialize<Pr205RegisterMap>("""{"QualitySignalRegister":16465}""")!;
        Assert.Equal(16700, map.CaptureActiveRegister);
        Assert.Equal(16702, map.TrackingStatusRegister);
        Assert.Equal(16704, map.MissedPhotoRegister);
        Assert.Equal(16714, map.TestModeRegister);
        Assert.Equal(16716, map.GeometryHoldRegister);
        Assert.Equal(16718, map.StartPhaseRegister);
        Assert.Equal(16720, map.FaultReasonRegister);
        Assert.Equal(16722, map.CapturePhotosRegister);
        Assert.Equal(16724, map.StartSkippedRegister);
        Assert.Equal(16726, map.PhotoPulseRegister);
        var old = JsonSerializer.Deserialize<ModuleOptions>("""{"PulseMs":34}""")!;
        Assert.False(old.TestMode);
        Assert.Equal(10, old.PhotoPulseMs);
        Assert.Equal(34, old.PulseMs);
    }

    [Fact]
    public async Task TestModeIsStoredInTheProfileAndWorksWithoutAController()
    {
        var temp = Directory.CreateTempSubdirectory("pr205-local-");
        try
        {
            string path = Path.Combine(temp.FullName, "Settings", "config.json");
            using var device = new InspectionFrameTests.WaitingCamera();
            await using (var equipment = new EquipmentSession(new CameraSession(device), path))
            {
                await Assert.ThrowsAsync<ArgumentException>(() =>
                    equipment.ApplyModuleAsync(new(TestMode: true, Registers: new(TestModeRegister: 16720))));
                var test = new ModuleOptions(TestMode: true, PhotoPulseMs: 17,
                    Registers: new(TestModeRegister: 16720, FaultReasonRegister: 16721, PhotoPulseRegister: 16730));
                await equipment.ApplyModuleAsync(test);
                Assert.True(equipment.TestModeActive);
                Assert.False(equipment.Controller.IsConnected);
                equipment.Files.Profiles(ApplicationFiles.ModuleFolder, JsonSettings.Read<ModuleOptions>)
                    .Write("Стенд", test, overwrite: true);
                equipment.SelectModuleProfile("Стенд", test);
            }
            await using var loaded = new EquipmentSession(new CameraSession(device), path);
            Assert.True(loaded.TestModeActive);
            Assert.Equal(17, loaded.ModuleSettings.PhotoPulseMs);
            Assert.Equal(16730, loaded.ModuleSettings.Registers!.PhotoPulseRegister);
            Assert.Equal(16720, loaded.ModuleSettings.Registers!.TestModeRegister);
            Assert.Equal(16721, loaded.ModuleSettings.Registers.FaultReasonRegister);
            await loaded.SetCaptureActiveAsync(true);
            Assert.Null(await StartAsync(loaded));
            await loaded.SendQualitySignalAsync(new(1, QualityCode.Good));
            await loaded.SendQualitySignalAsync(new(1, QualityCode.Bad));
            Assert.False(loaded.CaptureActive);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task VirtualFramesProduceReportsButNoLineCommandsAndProductionCanResume()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var writes = new ConcurrentQueue<(int Address, int Value)>();
        var server = ServeAsync(listener, writes, timeout.Token);
        var temp = Directory.CreateTempSubdirectory("pr205-virtual-");
        try
        {
            using var device = new InspectionFrameTests.WaitingCamera();
            var camera = new CameraSession(device);
            await using var equipment = new EquipmentSession(camera, Path.Combine(temp.FullName, "Settings", "config.json"));
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            await equipment.OpenControllerAsync(IPAddress.Loopback, port);
            var production = equipment.ModuleSettings with { RejectEnabled = true, PulseMs = 10, CameraOffset = 10, RejectOffset = 25 };
            writes.Clear();
            await equipment.ApplyModuleAsync(production with { TestMode = true });
            Assert.Equal([(16700, 0), (16400, 0), (16401, 0), (16714, 1)], writes.Take(4).ToArray());
            Assert.DoesNotContain((16401, 1), writes);
            Assert.Equal((ushort)3, equipment.Controller.LineStatus.TrackingStatus);
            Assert.True(equipment.Controller.IsConnected);
            writes.Clear();
            await camera.ConnectAsync(device.Info);
            await camera.StartAsync();
            await equipment.SetCaptureActiveAsync(true);
            Assert.False(equipment.CaptureActive);
            await equipment.ApplyModuleAsync(production with { TestMode = true, PulseMs = 0, RejectOffset = 0 });
            Assert.DoesNotContain(writes, w => w.Address is 16700 or 16400 or 16465 or 16714 or 16716 or 16401);
            writes.Clear();
            await Assert.ThrowsAsync<InvalidOperationException>(() => equipment.ApplyModuleAsync(production));
            equipment.SelectModuleProfile("По умолчанию", production);
            Assert.True(equipment.TestModeActive);

            var router = new InspectionFrameRouter();
            int reports = 0;
            await using var archive = new ImageArchive(temp.FullName);
            var run = new InspectionRun(new() { CapType = CapType.Dark }, () => new(), () => [DefectType.Ovality],
                archive, () => new(SaveBad: false, SaveDuplicate: false),
                equipment.SendQualitySignalAsync, new(), (_, _) => reports++);
            Assert.Null(await equipment.StartAnalysisAsync(router, run.Input, () => false));
            for (ulong n = 1; n <= 3; n++)
                Assert.True(router.TryRouteToInspection(new CameraFrame(
                    new FrameInfo(n, InspectionFrameTests.CapSize, InspectionFrameTests.CapSize, "Bgr24", n, 0, (uint)n, 0),
                    default, n == 2 ? new byte[InspectionFrameTests.CapSize * InspectionFrameTests.CapSize * 3]
                        : InspectionFrameTests.CapPixels())
                    { Triggered = true }));
            router.Stop();
            await run.DisposeAsync();
            Assert.Equal(3, reports);
            Assert.Equal(3, run.Counts.Total);
            Assert.Equal(1, run.Counts.ContourNotFound);
            Assert.Equal(1, run.Counts.Bad);
            await equipment.SendQualitySignalAsync(new(1, QualityCode.Bad));
            await equipment.StopAnalysisAsync();
            await equipment.SetCaptureActiveAsync(false);
            await camera.StopAsync();
            Assert.Empty(writes);

            await equipment.ApplyModuleAsync(production);
            Assert.False(equipment.TestModeActive);
            Assert.Equal((ushort)0, equipment.Controller.LineStatus.TrackingStatus);
            Assert.Contains((16714, 0), writes);
            Assert.Contains((16401, 1), writes);
            await camera.StartAsync();
            await equipment.SetCaptureActiveAsync(true);
            await StartAsync(equipment);
            await equipment.SendQualitySignalAsync(new(1, QualityCode.Bad));
            Assert.Equal([(16700, 1), (16700, 2), (16400, 1), (16700, 1), (16465, 32774)], writes.TakeLast(5).ToArray());
        }
        finally
        {
            temp.Delete(recursive: true);
        }
        await server.WaitAsync(timeout.Token);
    }

    [Fact]
    public async Task EchoOfModeWriteAloneCannotConfirmTheInterlock()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var writes = new ConcurrentQueue<(int Address, int Value)>();
        var server = ServeAsync(listener, writes, timeout.Token, ignoreTestMode: true);
        var temp = Directory.CreateTempSubdirectory("pr205-unconfirmed-");
        try
        {
            using var device = new InspectionFrameTests.WaitingCamera();
            await using var equipment = new EquipmentSession(new CameraSession(device), Path.Combine(temp.FullName, "Settings", "config.json"));
            await equipment.OpenControllerAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
            writes.Clear();
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                equipment.ApplyModuleAsync(equipment.ModuleSettings with { TestMode = true, RejectEnabled = true }));
            Assert.False(equipment.ApplicationActive);
            Assert.False(equipment.TestModeActive);
            Assert.Equal([(16700, 0), (16400, 0), (16401, 0), (16714, 1)], writes.ToArray());
        }
        finally
        {
            temp.Delete(recursive: true);
        }
        await server.WaitAsync(timeout.Token);
    }

    [Fact]
    public async Task MissingContoursSendNgOncePerCapAndDoNotInterruptTheNextFrame()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var writes = new ConcurrentQueue<(int Address, int Value)>();
        var server = ServeAsync(listener, writes, timeout.Token);
        var temp = Directory.CreateTempSubdirectory("pr205-contour-");
        try
        {
            using var device = new InspectionFrameTests.WaitingCamera();
            var camera = new CameraSession(device);
            await using var equipment = new EquipmentSession(camera, Path.Combine(temp.FullName, "Settings", "config.json"));
            await equipment.OpenControllerAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
            await camera.ConnectAsync(device.Info);
            await camera.StartAsync();
            await equipment.SetCaptureActiveAsync(true);
            var reports = Path.Combine(temp.FullName, "Reports");
            await using (var store = new DailyReportStore(reports))
            {
                var router = new InspectionFrameRouter();
                await using var archive = new ImageArchive(temp.FullName);
                var run = new InspectionRun(new() { CapType = CapType.Dark }, () => new(), () => [DefectType.Ovality],
                    archive, () => new(SaveBad: false, SaveDuplicate: false),
                    equipment.SendQualitySignalAsync, new(), store.Record);
                await equipment.StartAnalysisAsync(router, run.Input, () => false);
                writes.Clear();
                const int size = InspectionFrameTests.CapSize;
                var good = InspectionFrameTests.CapPixels();
                var blank = new byte[size * size * 3];
                foreach (ulong n in new ulong[] { 1, 2, 2, 3, 4 })
                    Assert.True(router.TryRouteToInspection(new CameraFrame(
                        new FrameInfo(n, size, size, "Bgr24", n, 0, (uint)n, 0),
                        default, n is 2 or 3 ? blank : good) { Triggered = true }));
                router.Stop();
                run.Input.TryComplete();
                await run.Completion.WaitAsync(timeout.Token);
                var result = run.AcquireResult();
                using var storage = result!.Storage;
                Assert.Empty(result.Defects);
                await run.DisposeAsync().AsTask().WaitAsync(timeout.Token);
                Assert.Equal([(16465, 32773), (16465, 32778), (16465, 32782), (16465, 32785)], writes.ToArray());
                Assert.Equal(4, run.Counts.Total);
                Assert.Equal(2, run.Counts.Good);
                Assert.Equal(2, run.Counts.Bad);
                Assert.Equal(2, run.Counts.ContourNotFound);
                Assert.Equal(1, run.Counts.Duplicates);
                Assert.Equal(0, run.Counts.Ovality);
            }
            await equipment.StopAnalysisAsync();
            await equipment.SetCaptureActiveAsync(false);
            await camera.StopAsync();

            var saved = Directory.GetFiles(temp.FullName, "*.png", SearchOption.AllDirectories);
            Assert.Equal(2, saved.Length);
            foreach (var file in saved)
            {
                Assert.Equal("NG", Path.GetFileName(Path.GetDirectoryName(file)));
                Assert.Contains("_Контур не найден_", Path.GetFileName(file));
                using var image = OpenCvSharp.Cv2.ImDecode(File.ReadAllBytes(file), OpenCvSharp.ImreadModes.Grayscale);
                Assert.False(image.Empty());
                Assert.Equal(0, image.CountNonZero());
            }
            await using var reloaded = new DailyReportStore(reports);
            var days = reloaded.Snapshot().Values;
            Assert.Equal(4, days.Sum(d => d.Total));
            Assert.Equal(2, days.Sum(d => d.Bad));
            Assert.Equal(2, days.Sum(d => d.Defects.GetValueOrDefault(DefectType.ContourNotFound)));
        }
        finally
        {
            temp.Delete(recursive: true);
        }
        await server.WaitAsync(timeout.Token);
    }

    [Fact]
    public async Task BlockedArchiveCannotDelayStopOrChangeOrderOfQualityWrites()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        var writes = new ConcurrentQueue<(int Address, int Value)>();
        var server = ServeAsync(listener, writes, token);
        var temp = Directory.CreateTempSubdirectory("pr205-busy-archive-");
        try
        {
            using var device = new InspectionFrameTests.WaitingCamera();
            var camera = new CameraSession(device);
            await using var equipment = new EquipmentSession(camera, Path.Combine(temp.FullName, "Settings", "config.json"));
            await equipment.OpenControllerAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
            await camera.ConnectAsync(device.Info);
            await camera.StartAsync();
            await equipment.SetCaptureActiveAsync(true);
            var router = new InspectionFrameRouter();
            var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var release = new ManualResetEventSlim();
            var saved = new ConcurrentQueue<ImageCategory>();
            await using var archive = new ImageArchive(temp.FullName, item =>
            {
                writing.TrySetResult();
                release.Wait(token);
                saved.Enqueue(item.Category);
            });
            var run = new InspectionRun(new() { CapType = CapType.Dark }, () => new(), () => [DefectType.Ovality],
                archive, () => new(SaveGood: true), equipment.SendQualitySignalAsync, new(), (_, _) => { });
            await equipment.StartAnalysisAsync(router, run.Input, () => false);
            writes.Clear();
            const int size = InspectionFrameTests.CapSize;
            var good = InspectionFrameTests.CapPixels();
            var blank = new byte[size * size * 3];
            void Shot(ulong n, byte[] image, uint lost = 0) =>
                Assert.True(router.TryRouteToInspection(new CameraFrame(
                    new FrameInfo(n, size, size, "Bgr24", n, 0, (uint)n, lost), default, image) { Triggered = true }));
            try
            {
                Shot(1, good);
                await writing.Task.WaitAsync(token);
                Assert.Equal([(16465, 32773)], writes.ToArray());
                Shot(2, blank);
                Shot(2, blank);
                Shot(3, good, lost: 17);
                Shot(4, good);
                router.Stop();
                await run.DisposeAsync().AsTask().WaitAsync(token);
                Assert.Equal([(16465, 32773), (16465, 32778), (16465, 32783), (16465, 32785)], writes.ToArray());
                await equipment.StopAnalysisAsync().WaitAsync(token);
                Assert.Empty(saved);
            }
            finally { release.Set(); }
            await archive.DisposeAsync();
            Assert.Equal([ImageCategory.OK, ImageCategory.NG, ImageCategory.Duplicate,
                ImageCategory.Incomplete, ImageCategory.OK], saved.ToArray());
            await equipment.SetCaptureActiveAsync(false);
            await camera.StopAsync();
        }
        finally { temp.Delete(true); }
        await server.WaitAsync(token);
    }

    [Fact]
    public async Task CameraMustBeRunningBeforeCaptureAndCaptureBeforeAnalysis()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var writes = new ConcurrentQueue<(int Address, int Value)>();
        var server = ServeAsync(listener, writes, timeout.Token);
        var temp = Directory.CreateTempSubdirectory("pr205-test-");
        try
        {
            using var device = new InspectionFrameTests.WaitingCamera();
            var camera = new CameraSession(device);
            await using var equipment = new EquipmentSession(camera, Path.Combine(temp.FullName, "Settings", "config.json"));
            await equipment.OpenControllerAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
            Assert.Equal([(16700, 0), (16400, 0)], writes.Take(2).ToArray());
            await Assert.ThrowsAsync<InvalidOperationException>(() => equipment.SetCaptureActiveAsync(true));
            await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(equipment));
            await camera.ConnectAsync(device.Info);
            await camera.StartAsync();
            await equipment.SetCaptureActiveAsync(true);
            Assert.True(equipment.CaptureActive);
            await StartAsync(equipment);
            await equipment.SendQualitySignalAsync(new(1, QualityCode.Bad));
            await equipment.StopAnalysisAsync();
            Assert.True(equipment.CaptureActive);
            await equipment.SetCaptureActiveAsync(false);
            await camera.StopAsync();
            Assert.False(equipment.CaptureActive);
            await Assert.ThrowsAsync<InvalidOperationException>(() => equipment.SendQualitySignalAsync(new(1, QualityCode.Good)));
            Assert.Equal([(16400, 0), (16700, 1), (16700, 2), (16400, 1), (16700, 1), (16465, 32774), (16400, 0), (16700, 0)],
                writes.TakeLast(8).ToArray());
            await equipment.Controller.TestAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
            Assert.Equal((ushort)0, equipment.Controller.LineStatus.TrackingStatus);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
        await server.WaitAsync(timeout.Token);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReconnectClearsCaptureAndAnalysisBeforePublishingTheConnection(bool testMode)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var writes = new ConcurrentQueue<(int, int)>();
        var first = ServeAsync(listener, writes, timeout.Token, breakAfterCapture: true);
        Task second;
        await using (var controller = new Pr205Session())
        {
            await controller.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
            controller.ConfigureLineRegisters(new(), testMode);
            await controller.WriteRegisterAsync(16700, 1);
            await first.WaitAsync(timeout.Token);
            second = ServeAsync(listener, writes, timeout.Token);
            while (writes.Count < 3 || !controller.IsConnected)
                await Task.Delay(20, timeout.Token);
            Assert.False(controller.CaptureActive);
            (int, int)[] expected = testMode
                ? [(16700, 1), (16700, 0), (16400, 0), (16401, 0), (16714, 1)]
                : [(16700, 1), (16700, 0), (16400, 0)];
            Assert.Equal(expected, writes.ToArray());
        }
        await second.WaitAsync(timeout.Token);
    }

    [Fact]
    public async Task LiveApplyPreservesCaptureAndQualityAndAcceptsZeroSettings()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var writes = new ConcurrentQueue<(int Address, int Value)>();
        var acknowledge = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = ServeAsync(listener, writes, timeout.Token, holdAck: acknowledge.Task);
        var temp = Directory.CreateTempSubdirectory("pr205-live-");
        try
        {
            using var device = new InspectionFrameTests.WaitingCamera();
            var camera = new CameraSession(device);
            await using var equipment = new EquipmentSession(camera, Path.Combine(temp.FullName, "Settings", "config.json"));
            await equipment.OpenControllerAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
            var profile = equipment.ModuleSettings with
            {
                RejectEnabled = true, PulseMs = 0, CameraOffset = 358, RejectOffset = 1349,
                CameraTolerance = 20, RejectTolerance = 20
            };
            await equipment.ApplyModuleAsync(profile);
            Assert.Contains((16726, 10), writes);
            Assert.Contains((16466, 0), writes);
            Assert.DoesNotContain((16401, 1), writes);
            await camera.ConnectAsync(device.Info);
            await camera.StartAsync();
            await equipment.SetCaptureActiveAsync(true);
            writes.Clear();
            await equipment.ApplyModuleAsync(profile with { PulseMs = 12 });
            Assert.Equal([(16466, 12), (16401, 1)], writes.ToArray());
            await StartAsync(equipment);
            writes.Clear();
            var pulse = profile with { PulseMs = 12, PhotoPulseMs = 5 };
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => equipment.ApplyModuleAsync(pulse with { PhotoPulseMs = 4 }));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => equipment.ApplyModuleAsync(pulse with { PhotoPulseMs = 65536 }));
            await Assert.ThrowsAsync<ArgumentException>(() => equipment.ApplyModuleAsync(pulse with { Registers = new(PhotoPulseRegister: 16465) }));
            Assert.Empty(writes);
            await equipment.SendQualitySignalAsync(new(8191, QualityCode.Good));
            await equipment.ApplyModuleAsync(pulse);
            await equipment.SendQualitySignalAsync(new(8192, QualityCode.Bad));
            Assert.Equal([(16465, 65533), (16726, 5), (16465, 32770)], writes.ToArray());
            Assert.True(equipment.CaptureActive);
            writes.Clear();
            var changed = pulse with { CameraOffset = 1400, RejectOffset = 2400, SoundEnabled = true };
            equipment.SelectModuleProfile("Стенд", changed);
            await equipment.SendQualitySignalAsync(new(1, QualityCode.Good));
            var update = equipment.ApplyModuleAsync(changed);
            while (!writes.Contains((16716, 1)))
                await Task.Delay(1, timeout.Token);
            await equipment.SendQualitySignalAsync(new(1, QualityCode.Bad)).WaitAsync(timeout.Token);
            Assert.Equal([(16465, 32773), (16716, 1), (16465, 32774)], writes.ToArray());
            acknowledge.SetResult();
            await update.WaitAsync(timeout.Token);
            await equipment.SendQualitySignalAsync(new(1, QualityCode.Good));
            Assert.Equal([(16465, 32773), (16716, 1), (16465, 32774), (16402, 1400), (16404, 2400),
                (16409, 20), (16464, 20), (16716, 0), (16408, 1), (16465, 32773)], writes.ToArray());
            writes.Clear();
            await equipment.ApplyModuleAsync(changed with
            {
                PulseMs = 0, CameraOffset = 0, RejectOffset = 0, CameraTolerance = 0, RejectTolerance = 0
            });
            Assert.Equal([(16401, 0), (16716, 1), (16402, 0), (16404, 0), (16409, 0), (16464, 0),
                (16716, 0), (16466, 0)], writes.ToArray());
            Assert.True(equipment.CaptureActive);
            Assert.True(equipment.ApplicationActive);
            Assert.Equal("Good", equipment.LastQualitySignal);
            writes.Clear();
            await Assert.ThrowsAsync<InvalidOperationException>(() => equipment.ApplyModuleAsync(changed with { TestMode = true }));
            await Assert.ThrowsAsync<InvalidOperationException>(() => equipment.ApplyModuleAsync(changed with
            {
                Registers = new(QualitySignalRegister: 16800)
            }));
            await Assert.ThrowsAsync<ArgumentException>(() => equipment.ApplyModuleAsync(changed with { RejectOffset = 1399 }));
            Assert.Empty(writes);
            await equipment.SendQualitySignalAsync(new(1, QualityCode.Bad));
            Assert.Equal([(16465, 32774)], writes.ToArray());
            await equipment.StopAnalysisAsync();
            await equipment.SetCaptureActiveAsync(false);
            await camera.StopAsync();
        }
        finally { temp.Delete(recursive: true); }
        await server.WaitAsync(timeout.Token);
    }

    [Fact]
    public async Task RejectedLiveWriteDoesNotCommitMixedGeometryAndRetryCanRestoreOldValues()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var writes = new ConcurrentQueue<(int Address, int Value)>();
        var server = ServeAsync(listener, writes, timeout.Token, rejectWrite: (16404, 200));
        var temp = Directory.CreateTempSubdirectory("pr205-retry-");
        try
        {
            using var device = new InspectionFrameTests.WaitingCamera();
            var camera = new CameraSession(device);
            await using var equipment = new EquipmentSession(camera, Path.Combine(temp.FullName, "Settings", "config.json"));
            await equipment.OpenControllerAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
            var original = equipment.ModuleSettings with { CameraOffset = 10, RejectOffset = 30 };
            await equipment.ApplyModuleAsync(original);
            await camera.ConnectAsync(device.Info);
            await camera.StartAsync();
            await equipment.SetCaptureActiveAsync(true);
            await StartAsync(equipment);
            writes.Clear();
            await Assert.ThrowsAnyAsync<IOException>(() => equipment.ApplyModuleAsync(original with { CameraOffset = 100, RejectOffset = 200 }));
            Assert.Equal([(16716, 1), (16402, 100), (16404, 200)], writes.ToArray());
            Assert.Equal(original, equipment.ModuleSettings);
            await equipment.SendQualitySignalAsync(new(1, QualityCode.Good));
            writes.Clear();
            await equipment.ApplyModuleAsync(original);
            Assert.Contains((16402, 10), writes);
            Assert.Contains((16404, 30), writes);
            Assert.Contains((16716, 0), writes);
            Assert.DoesNotContain(writes, w => w.Address is 16400 or 16700 or 16465 or 16714);
            Assert.True(equipment.CaptureActive);
            await equipment.StopAnalysisAsync();
            await equipment.SetCaptureActiveAsync(false);
            await camera.StopAsync();
        }
        finally { temp.Delete(recursive: true); }
        await server.WaitAsync(timeout.Token);
    }

    [Fact]
    public async Task OldFirmwareEchoCannotStartLiveGeometryWrites()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var writes = new ConcurrentQueue<(int Address, int Value)>();
        var server = ServeAsync(listener, writes, timeout.Token, holdAck: Task.Delay(Timeout.Infinite, timeout.Token));
        var temp = Directory.CreateTempSubdirectory("pr205-old-");
        try
        {
            using var device = new InspectionFrameTests.WaitingCamera();
            var camera = new CameraSession(device);
            await using var equipment = new EquipmentSession(camera, Path.Combine(temp.FullName, "Settings", "config.json"));
            await equipment.OpenControllerAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
            await camera.ConnectAsync(device.Info);
            await camera.StartAsync();
            await equipment.SetCaptureActiveAsync(true);
            await StartAsync(equipment);
            writes.Clear();
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                equipment.ApplyModuleAsync(equipment.ModuleSettings with { CameraOffset = 10, RejectOffset = 30 }));
            Assert.Contains("16716", error.Message);
            await equipment.SendQualitySignalAsync(new(1, QualityCode.Bad));
            Assert.Equal([(16716, 1), (16465, 32774)], writes.ToArray());
            await equipment.StopAnalysisAsync();
            await equipment.SetCaptureActiveAsync(false);
            await camera.StopAsync();
        }
        finally { temp.Delete(recursive: true); }
        await server.WaitAsync(timeout.Token);
    }

    [Theory]
    [InlineData("normal")]
    [InlineData("old")]
    [InlineData("old-tagged")]
    [InlineData("extra")]
    [InlineData("aborted")]
    [InlineData("fault")]
    [InlineData("wrap")]
    [InlineData("missing")]
    [InlineData("lost-preview")]
    [InlineData("lost-wrap")]
    public async Task StartOnMovingLine(string scenario)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var token = timeout.Token;
        var writes = new ConcurrentQueue<(int Address, int Value)>();
        var router = new InspectionFrameRouter();
        var queue = Channel.CreateBounded<InspectionFrame>(16);
        static CameraFrame Shot(ulong n) => new(new(n, 1, 1, "Bgr24", n, 0, (uint)n, 0), default, null) { Triggered = true };
        int polls = 0;
        bool wrap = scenario is "wrap" or "lost-wrap";
        int lost = scenario is "lost-preview" or "lost-wrap" ? 2 : 0;
        int preview = wrap ? 65535 : scenario == "extra" ? 0 : 1 + lost;
        int atPause = scenario == "extra" ? 0 : preview + 1;
        ulong first = wrap ? 65537UL : 103UL;
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = ServeAsync(listener, writes, token, rejectRead: scenario == "missing" ? 16722 : null, startup: (capture, analysis) =>
        {
            if (scenario == "old-tagged") return new((StartPhase)101, TrackingFault.None, 0, 0);
            if (scenario == "old") return new((StartPhase)1, TrackingFault.None, 0, 0);
            if (capture == 2 && analysis == 0)
            {
                if (polls++ == 0) return new(StartPhase.Preview, TrackingFault.None, preview, 0);
                paused.TrySetResult();
                return new(StartPhase.Paused, TrackingFault.None, atPause, 0);
            }
            if (capture == 2) return new(StartPhase.Armed, TrackingFault.None, atPause, 0);
            if (analysis == 0) return new(StartPhase.Preview, TrackingFault.None, polls == 0 ? preview : atPause, 0);
            Assert.True(router.TryRouteToInspection(Shot(first)));
            Assert.True(router.TryRouteToInspection(Shot(first + 1)));
            Assert.False(queue.Reader.TryRead(out _));
            if (scenario == "fault") return new(StartPhase.Idle, TrackingFault.UnexpectedQuality, 4, 0);
            return new(StartPhase.Running, TrackingFault.None, atPause + 2, 1);
        });
        var temp = Directory.CreateTempSubdirectory("pr205-sync-");
        try
        {
            using var device = new InspectionFrameTests.WaitingCamera();
            var camera = new CameraSession(device);
            await using var equipment = new EquipmentSession(camera, Path.Combine(temp.FullName, "Settings", "config.json"));
            await equipment.OpenControllerAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
            await camera.ConnectAsync(device.Info);
            router.ResetStream();
            await camera.StartAsync();
            await equipment.SetCaptureActiveAsync(true);
            writes.Clear();
            ulong early = first - 2 - (ulong)lost;
            if (wrap)
                for (ulong n = 1; n < early; n++)
                    router.TryRouteToInspection(Shot(n));
            Assert.False(router.TryRouteToInspection(Shot(early)));
            Assert.False(router.TryRouteToInspection(Shot(early))); // duplicate
            bool closing = false;
            var start = equipment.StartAnalysisAsync(router, queue.Writer, () => closing);
            if (scenario is not ("old" or "old-tagged" or "extra" or "missing"))
            {
                await paused.Task.WaitAsync(token);
                await Task.Delay(20, token);
                Assert.DoesNotContain((16400, 1), writes);
                closing = scenario == "aborted";
                Assert.False(router.TryRouteToInspection(Shot(first - 1)));
            }
            if (scenario is "normal" or "wrap" or "lost-preview" or "lost-wrap")
            {
                var result = await start.WaitAsync(token);
                Assert.Equal(atPause + 2 - lost, router.Received);
                Assert.Equal(atPause + 2, router.PhotoPosition);
                Assert.Equal(1, result!.Skipped);
                Assert.Equal(atPause, result.Photos);
                for (ulong n = first; n <= first + 2; n++)
                {
                    if (n == first + 2) Assert.True(router.TryRouteToInspection(Shot(n)));
                    var item = await queue.Reader.ReadAsync(token);
                    Assert.Equal(lost > 0 && n == first, item.VerifyBoundary != null);
                    if (item.VerifyBoundary != null) await item.VerifyBoundary();
                    Assert.Equal(n, item.Frame.Info.Number);
                    Assert.Equal(atPause + 1 + (long)(n - first), item.Photo);
                    await equipment.SendQualitySignalAsync(new(item.Photo, n != first + 1 ? QualityCode.Good : QualityCode.Bad));
                }
                Assert.Equal([(16700, 2), (16400, 1), (16700, 1), (16465, 32773 + 4*(atPause%8192)), (16465, 32778 + 4*(atPause%8192)), (16465, 32781 + 4*(atPause%8192))], writes.ToArray());
                router.Stop();
                await equipment.StopAnalysisAsync();
            }
            else
            {
                var error = await Assert.ThrowsAsync<InvalidOperationException>(() => start.WaitAsync(token));
                if (scenario == "fault") Assert.Contains("код 1", error.Message);
                if (scenario == "missing")
                {
                    Assert.Contains("16722", error.Message);
                    Assert.Contains("0x02", error.Message);
                }
                if (scenario == "old-tagged") Assert.Contains("PR205_K7_GapQuality.owle", error.Message);
                if (scenario is "old" or "old-tagged" or "missing") Assert.Empty(writes);
                else Assert.Equal([(16400, 0), (16700, 1)], writes.TakeLast(2).ToArray());
                Assert.DoesNotContain(writes, w => w.Address == 16465);
                Assert.False(router.TryRouteToInspection(Shot(106)));
                Assert.False(queue.Reader.TryRead(out _));
            }
            await equipment.SetCaptureActiveAsync(false);
            await camera.StopAsync();
        }
        finally { temp.Delete(recursive: true); }
        await server.WaitAsync(token);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TailLossRequiresFreshPlcAgreementBeforeAnyQuality(bool missedFirstProductionShot)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var writes = new ConcurrentQueue<(int Address, int Value)>();
        var router = new InspectionFrameRouter();
        const int size = InspectionFrameTests.CapSize;
        var good = InspectionFrameTests.CapPixels();
        var bad = new byte[size * size * 3];
        CameraFrame Shot(ulong n) => new(new(n, size, size, "Bgr24", n * 10, 0, (uint)n, 0),
            default, n == 102 ? bad : good) { Triggered = true };
        var server = ServeAsync(listener, writes, token, startup: (capture, analysis) =>
        {
            if (capture == 2) return new(analysis == 0 ? StartPhase.Paused : StartPhase.Armed, TrackingFault.None, 100, 0);
            if (analysis == 0) return new(StartPhase.Preview, TrackingFault.None, 100, 0);
            foreach (ulong n in new ulong[] { 101, 102, 102, 103 })
                Assert.True(router.TryRouteToInspection(Shot(n)));
            return new(StartPhase.Running, TrackingFault.None, missedFirstProductionShot ? 104 : 103, 0);
        });
        var temp = Directory.CreateTempSubdirectory("preview-loss-");
        try
        {
            using var device = new InspectionFrameTests.WaitingCamera { Clock = 1000 };
            var camera = new CameraSession(device);
            await using var equipment = new EquipmentSession(camera, Path.Combine(temp.FullName, "Settings", "config.json"));
            await equipment.OpenControllerAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
            await camera.ConnectAsync(device.Info);
            await camera.StartAsync();
            await equipment.SetCaptureActiveAsync(true, router);
            for (ulong n = 1; n <= 98; n++) Assert.False(router.TryRouteToInspection(Shot(n)));
            await using var archive = new ImageArchive(temp.FullName);
            var run = new InspectionRun(new() { CapType = CapType.Dark }, () => new(), () => [DefectType.Ovality],
                archive, () => new(SaveBad: false, SaveDuplicate: false),
                equipment.SendQualitySignalAsync, new(), (_, _) => { });
            writes.Clear();
            await equipment.StartAnalysisAsync(router, run.Input, () => false).WaitAsync(token);
            Assert.Equal(101, router.Received);
            Assert.Equal(103, router.PhotoPosition);
            if (missedFirstProductionShot)
            {
                await Assert.ThrowsAsync<CaptureMismatchException>(() => run.DisposeAsync().AsTask().WaitAsync(token));
                Assert.DoesNotContain(writes, w => w.Address == 16465);
            }
            else
            {
                await run.DisposeAsync();
                Assert.Equal([(16700, 2), (16400, 1), (16700, 1),
                    (16465, 32768 + 4*101 + 1), (16465, 32768 + 4*102 + 2), (16465, 32768 + 4*103 + 1)],
                    writes.ToArray());
            }
            router.Stop();
            await equipment.StopAnalysisAsync();
            await equipment.SetCaptureActiveAsync(false);
            await camera.StopAsync();
        }
        finally { temp.Delete(recursive: true); }
        await server.WaitAsync(token);
    }

    // Echo FC06 and emulate consecutive FC03 registers on loopback only.
    internal static async Task ServeAsync(TcpListener listener, ConcurrentQueue<(int, int)> writes, CancellationToken token,
        bool breakAfterCapture = false, bool ignoreTestMode = false, Task? holdAck = null, (int, int)? rejectWrite = null,
        Func<Task>? disconnectBeforeQualityReply = null, Func<int, int, Pr205Start>? startup = null, int? rejectRead = null,
        Func<ushort, ushort>? qualityRead = null)
    {
        using var socket = await listener.AcceptTcpClientAsync(token);
        var stream = socket.GetStream();
        var frame = new byte[12];
        byte trackingStatus = 0;
        ushort quality = 0;
        int capture = 0, analysis = 0;
        Pr205Start state = new(StartPhase.Idle, TrackingFault.None, 0, 0);
        while (await stream.ReadAsync(frame.AsMemory(0, 1), token) != 0)
        {
            await stream.ReadExactlyAsync(frame.AsMemory(1), token);
            int address = BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(8));
            if (frame[7] == 6)
            {
                int value = BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(10));
                writes.Enqueue((address, value));
                if (disconnectBeforeQualityReply != null && address == 16465)
                {
                    await disconnectBeforeQualityReply().WaitAsync(token);
                    return;
                }
                if (rejectWrite == (address, value))
                {
                    frame[5] = 3;
                    frame[7] = 0x86;
                    frame[8] = 3;
                    await stream.WriteAsync(frame.AsMemory(0, 9), token);
                    continue;
                }
                if (address == 16714 && !ignoreTestMode)
                    trackingStatus = frame[11] == 1 ? (byte)3 : (byte)0;
                if (address == 16716)
                    trackingStatus = value == 1 ? (byte)5 : (byte)0;
                if (address == 16700) capture = value;
                if (address == 16400) analysis = value;
                if (address == 16465) quality = (ushort)value;
                await stream.WriteAsync(frame, token);
                if (breakAfterCapture && address == 16700)
                    return;
            }
            else
            {
                Assert.Equal(3, frame[7]);
                int count = BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(10));
                var response = new byte[9 + 2 * count];
                frame.AsSpan(0, 8).CopyTo(response);
                response[5] = (byte)(3 + 2 * count);
                response[8] = (byte)(2 * count);
                if (address == 16465 && qualityRead != null)
                {
                    Assert.Equal(1, count);
                    quality = qualityRead(quality);
                    BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(9), quality);
                }
                if (address is >= 16718 and <= 16725 || address == rejectRead)
                {
                    if (count != 1 || address % 2 != 0 || address == rejectRead)
                    {
                        response[5] = 3;
                        response[7] = 0x83;
                        response[8] = 2;
                        await stream.WriteAsync(response.AsMemory(0, 9), token);
                        continue;
                    }
                    if (address == 16718)
                    {
                        var phase = (capture, analysis) switch
                        {
                            (1, 0) => StartPhase.Preview, (2, 0) => StartPhase.Paused,
                            (2, 1) => StartPhase.Armed, (1, 1) => StartPhase.Running, _ => StartPhase.Idle
                        };
                        state = startup?.Invoke(capture, analysis) ?? new(phase, TrackingFault.None, 0, 0);
                    }
                    BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(9), address switch
                    {
                        16718 => (ushort)state.Phase,
                        16720 => (ushort)state.Fault,
                        16722 => unchecked((ushort)state.Photos),
                        16724 => state.Skipped,
                        _ => throw new InvalidOperationException()
                    });
                }
                if (address <= 16702 && 16702 < address + count && !(trackingStatus == 5 && holdAck is { IsCompleted: false }))
                    response[10 + 2 * (16702 - address)] = trackingStatus;
                await stream.WriteAsync(response, token);
            }
        }
    }
}
