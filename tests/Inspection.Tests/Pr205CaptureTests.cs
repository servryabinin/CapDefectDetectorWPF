using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Inspection.Camera;
using Inspection.Wpf.Equipment;
using Inspection.Wpf.Reports;
using Inspection.Wpf.Settings;
using Inspection.Wpf.Vision;
using Xunit;

namespace Inspection.Tests;

public sealed class Pr205CaptureTests
{
    [Fact]
    public void ExistingProfilesGetCaptureAndTrackingRegisters()
    {
        var map = JsonSerializer.Deserialize<Pr205RegisterMap>("""{"QualitySignalRegister":16465}""")!;
        Assert.Equal(16700, map.CaptureActiveRegister);
        Assert.Equal(16702, map.TrackingStatusRegister);
        Assert.Equal(16714, map.TestModeRegister);
        Assert.False(JsonSerializer.Deserialize<ModuleOptions>("{}")!.TestMode);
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
                var test = new ModuleOptions(TestMode: true, Registers: new(TestModeRegister: 16720));
                await equipment.ApplyModuleAsync(test);
                Assert.True(equipment.TestModeActive);
                Assert.False(equipment.Controller.IsConnected);
                equipment.Files.Profiles(ApplicationFiles.ModuleFolder, JsonSettings.Read<ModuleOptions>)
                    .Write("Стенд", test, overwrite: true);
                equipment.SelectModuleProfile("Стенд", test);
            }
            await using var loaded = new EquipmentSession(new CameraSession(device), path);
            Assert.True(loaded.TestModeActive);
            Assert.Equal(16720, loaded.ModuleSettings.Registers!.TestModeRegister);
            await loaded.SetCaptureActiveAsync(true);
            await loaded.SetAnalysisActiveAsync(true);
            await loaded.SendQualitySignalAsync(true);
            await loaded.SendQualitySignalAsync(false);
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
            await equipment.SetAnalysisActiveAsync(true);
            Assert.False(equipment.CaptureActive);
            await Assert.ThrowsAsync<InvalidOperationException>(() => equipment.ApplyModuleAsync(production));
            equipment.SelectModuleProfile("По умолчанию", production);
            Assert.True(equipment.TestModeActive);

            var router = new InspectionFrameRouter();
            int reports = 0;
            var run = new InspectionRun(new() { CapType = CapType.Dark }, () => new(), () => [DefectType.Ovality],
                new(temp.FullName), () => new(SaveBad: false, SaveDuplicate: false),
                equipment.SendQualitySignalAsync, new(), (_, _) => reports++);
            router.StartLocal(run.Input);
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
            await equipment.SendQualitySignalAsync(false);
            await equipment.SetAnalysisActiveAsync(false);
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
            await equipment.SetAnalysisActiveAsync(true);
            await equipment.SendQualitySignalAsync(false);
            Assert.Equal([(16700, 1), (16400, 1), (16465, 2)], writes.TakeLast(3).ToArray());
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
                var run = new InspectionRun(new() { CapType = CapType.Dark }, () => new(), () => [DefectType.Ovality],
                    new(temp.FullName), () => new(SaveBad: false, SaveDuplicate: false),
                    equipment.SendQualitySignalAsync, new(), store.Record);
                await router.StartAsync(run.Input, () => equipment.SetAnalysisActiveAsync(true));
                writes.Clear();
                const int size = InspectionFrameTests.CapSize;
                var good = InspectionFrameTests.CapPixels();
                var blank = new byte[size * size * 3];
                foreach (ulong n in new ulong[] { 1, 2, 2, 3, 4 })
                    Assert.True(router.TryRouteToInspection(new CameraFrame(
                        new FrameInfo(n, size, size, "Bgr24", n, 0, (uint)n, 0),
                        default, n is 2 or 3 ? blank : good) { Triggered = true }));
                router.Stop();
                await run.DisposeAsync().AsTask().WaitAsync(timeout.Token);
                Assert.Equal([(16465, 1), (16465, 2), (16465, 2), (16465, 1)], writes.ToArray());
                Assert.Equal(4, run.Counts.Total);
                Assert.Equal(2, run.Counts.Good);
                Assert.Equal(2, run.Counts.Bad);
                Assert.Equal(2, run.Counts.ContourNotFound);
                Assert.Equal(1, run.Counts.Duplicates);
                Assert.Equal(0, run.Counts.Ovality);
                Assert.Empty(run.LatestResult!.Defects);
            }
            await equipment.SetAnalysisActiveAsync(false);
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
            await Assert.ThrowsAsync<InvalidOperationException>(() => equipment.SetAnalysisActiveAsync(true));
            await camera.ConnectAsync(device.Info);
            await camera.StartAsync();
            await equipment.SetCaptureActiveAsync(true);
            Assert.True(equipment.CaptureActive);
            await equipment.SetAnalysisActiveAsync(true);
            await equipment.SendQualitySignalAsync(false);
            await equipment.SetAnalysisActiveAsync(false);
            Assert.True(equipment.CaptureActive);
            await equipment.SetCaptureActiveAsync(false);
            await camera.StopAsync();
            Assert.False(equipment.CaptureActive);
            await Assert.ThrowsAsync<InvalidOperationException>(() => equipment.SendQualitySignalAsync(true));
            Assert.Equal([(16400, 0), (16700, 1), (16400, 1), (16465, 2), (16400, 0), (16700, 0)],
                writes.TakeLast(6).ToArray());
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

    // Echo FC06 and emulate one holding register per FC03 read on loopback only.
    private static async Task ServeAsync(TcpListener listener, ConcurrentQueue<(int, int)> writes, CancellationToken token,
        bool breakAfterCapture = false, bool ignoreTestMode = false)
    {
        using var socket = await listener.AcceptTcpClientAsync(token);
        var stream = socket.GetStream();
        var frame = new byte[12];
        byte trackingStatus = 0;
        while (await stream.ReadAsync(frame.AsMemory(0, 1), token) != 0)
        {
            await stream.ReadExactlyAsync(frame.AsMemory(1), token);
            int address = BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(8));
            if (frame[7] == 6)
            {
                writes.Enqueue((address, BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(10))));
                if (address == 16714 && !ignoreTestMode)
                    trackingStatus = frame[11] == 1 ? (byte)3 : (byte)0;
                await stream.WriteAsync(frame, token);
                if (breakAfterCapture && address == 16700)
                    return;
            }
            else
            {
                Assert.Equal(3, frame[7]);
                frame[5] = 5;
                frame[8] = 2;
                frame[9] = 0;
                frame[10] = address == 16702 ? trackingStatus : (byte)0;
                await stream.WriteAsync(frame.AsMemory(0, 11), token);
            }
        }
    }
}
