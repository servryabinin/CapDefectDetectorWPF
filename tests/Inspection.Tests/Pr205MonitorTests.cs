using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Inspection.Camera;
using Inspection.Wpf.Archive;
using Inspection.Wpf.Equipment;
using Inspection.Wpf.Logging;
using Inspection.Wpf.Settings;
using Inspection.Wpf.Vision;
using Xunit;

namespace Inspection.Tests;

public sealed class Pr205MonitorTests
{
    [Fact]
    public async Task MissedPhotoPollCannotBlockOrReorderQualityAcrossWrap()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var writes = new ConcurrentQueue<(int Address, int Value)>();
        var server = Pr205CaptureTests.ServeAsync(listener, writes, token);
        await using (var controller = new Pr205Session())
        {
            await controller.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
            await controller.WriteRegisterAsync(16700, 1);
            using var monitor = await listener.AcceptTcpClientAsync(token);
            await ReadBlock(monitor, token, 16403, 0);
            await ReadBlock(monitor, token, 16410, 0, 0, 1, 0, 0, 0);
            await ReadBlock(monitor, token, 16702, 0);
            await ReadBlock(monitor, token, 16718, 104);
            await ReadBlock(monitor, token, 16720, 0);
            await ReadBlock(monitor, token, 16722, 8194);
            await ReadBlock(monitor, token, 16724, 0);
            await ReadBlock(monitor, token, 16708, 0);
            var pending = await Request(monitor, token, 16704, 1);
            writes.Clear();
            foreach (var item in new PhotoQuality[] { new(8191, QualityCode.Good), new(8192, QualityCode.Bad),
                         new(8193, QualityCode.Unchecked), new(8194, QualityCode.Good) })
                await controller.WriteQualityAsync(16465, item).WaitAsync(token);
            Assert.Equal([(16465, 65533), (16465, 32770), (16465, 32775), (16465, 32777)], writes.ToArray());
            await Reply(monitor, token, pending, 42);
            while (controller.LineStatus.Start?.MissedPhotos != 42) await Task.Delay(5, token);
        }
        await server.WaitAsync(token);
    }

    [Fact]
    public async Task MissingPulseResponseStopsOnlyAnalysisAndBlocksBufferedQualityWithoutReordering()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var token = timeout.Token;
        var writes = new ConcurrentQueue<(int Address, int Value)>();
        var server = Pr205CaptureTests.ServeAsync(listener, writes, token);
        var temp = Directory.CreateTempSubdirectory("capture-alignment-");
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            using var device = new InspectionFrameTests.WaitingCamera();
            var camera = new CameraSession(device);
            await using var equipment = new EquipmentSession(camera, Path.Combine(temp.FullName, "Settings", "config.json"));
            await equipment.OpenControllerAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
            await camera.ConnectAsync(device.Info);
            var router = new InspectionFrameRouter();
            await camera.StartAsync();
            await equipment.SetCaptureActiveAsync(true, router);
            await using var archive = new ImageArchive(temp.FullName);
            var run = new InspectionRun(new() { CapType = CapType.Dark }, () => new(), () => [DefectType.Ovality],
                archive, () => new(SaveBad: false, SaveDuplicate: false),
                async quality =>
                {
                    if (quality.Photo == 5)
                    {
                        blocked.SetResult();
                        await resume.Task.WaitAsync(token);
                    }
                    await equipment.SendQualitySignalAsync(quality);
                }, new(), (_, _) => { });
            await equipment.StartAnalysisAsync(router, run.Input, () => false);
            writes.Clear();
            using var monitor = await listener.AcceptTcpClientAsync(token);
            await ReadBlock(monitor, token, 16403, 0);
            await ReadBlock(monitor, token, 16410, 0, 0, 1, 0, 0, 0);
            await ReadBlock(monitor, token, 16702, 0);
            await ReadBlock(monitor, token, 16718, 104);
            await ReadBlock(monitor, token, 16720, 0);
            var request = await Request(monitor, token, 16722, 1);
            const int size = InspectionFrameTests.CapSize;
            var good = InspectionFrameTests.CapPixels();
            var bad = new byte[size * size * 3];
            CameraFrame Shot(ulong n) => new(new(n + 50, size, size, "Bgr24", n, 0, 0, 0),
                default, n == 2 || n == 3 ? bad : good) { Triggered = true };
            for (ulong n = 1; n <= 5; n++) Assert.True(router.TryRouteToInspection(Shot(n)));
            await blocked.Task.WaitAsync(token);
            Assert.Equal([(16465, 32773), (16465, 32778), (16465, 32782), (16465, 32785)], writes.ToArray());
            await Reply(monitor, token, request, 6); // K7 pulsed six times, only five images
            await ReadBlock(monitor, token, 16724, 0);
            await ReadBlock(monitor, token, 16708, 0);
            await ReadBlock(monitor, token, 16704, 0);
            for (int i = 0; i < 4; i++) await ReadBlock(monitor, token, 16722, 6);
            await Assert.ThrowsAsync<CaptureMismatchException>(async () =>
            {
                while (await run.Input.WaitToWriteAsync(token)) await Task.Delay(5, token);
            });
            Assert.False(router.TryRouteToInspection(Shot(6)));
            resume.SetResult();
            var error = await Assert.ThrowsAsync<CaptureMismatchException>(() => run.Completion.WaitAsync(token));
            Assert.Contains("6 импульсов", error.Message);
            Assert.Contains("5 уникальных", error.Message);
            Assert.Equal(4, writes.Count);
            Assert.True(equipment.CaptureActive);
            Assert.True(equipment.Controller.IsConnected);
            router.Stop();
            await equipment.StopAnalysisAsync();
            Assert.True(equipment.CaptureActive);
            Assert.False(router.TryRouteToInspection(Shot(7)));
            Assert.Equal(7, router.Received);
            Assert.Equal((16400, 0), writes.Last());
            await equipment.SetCaptureActiveAsync(false);
            await camera.StopAsync();
        }
        finally
        {
            resume.TrySetResult();
            temp.Delete(recursive: true);
        }
        await server.WaitAsync(token);
    }

    [Fact]
    public async Task DelayedMonitorReplyCannotCreateASecondWrapAndOnlyCaptureStopResetsTotal()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var writes = new ConcurrentQueue<(int Address, int Value)>();
        int raw = 65534;
        var server = Pr205CaptureTests.ServeAsync(listener, writes, token, startup: (capture, _) =>
            new(capture == 2 ? StartPhase.Paused : StartPhase.Preview, TrackingFault.None, Volatile.Read(ref raw), 0));
        await using (var controller = new Pr205Session())
        {
            await controller.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
            async Task AssertCount(int sample, long expected)
            {
                Volatile.Write(ref raw, sample);
                await controller.WaitForPhaseAsync(StartPhase.Preview).WaitAsync(token);
                Assert.Equal(expected, await controller.ReadCapturePhotosAsync().WaitAsync(token));
            }

            await controller.WriteRegisterAsync(16700, 1);
            await AssertCount(65534, 65534);
            using var monitor = await listener.AcceptTcpClientAsync(token);
            await ReadBlock(monitor, token, 16403, 0);
            await ReadBlock(monitor, token, 16410, 0, 0, 1, 0, 0, 0);
            await ReadBlock(monitor, token, 16702, 0);
            await ReadBlock(monitor, token, 16718, 101);
            await ReadBlock(monitor, token, 16720, 0);
            var delayed = await Request(monitor, token, 16722, 1);
            await AssertCount(1, 65537);
            await Reply(monitor, token, delayed, 65535);
            await ReadBlock(monitor, token, 16724, 0);
            await ReadBlock(monitor, token, 16708, 0);
            await ReadBlock(monitor, token, 16704, 0);
            while (controller.LineStatus.Start is null) await Task.Delay(5, token);
            Assert.Equal(65537, controller.LineStatus.Start.Photos);

            await AssertCount(2, 65538);
            await AssertCount(45000, 110536);
            await AssertCount(65535, 131071);
            await controller.WriteRegisterAsync(16700, 2);
            await controller.WriteRegisterAsync(16700, 1);
            await AssertCount(0, 131072);
            await AssertCount(0, 131072);
            await controller.WriteRegisterAsync(16700, 0);
            await controller.WriteRegisterAsync(16700, 1);
            await AssertCount(3, 3);
            Assert.Equal([(16700, 1), (16700, 2), (16700, 1), (16700, 0), (16700, 1)], writes.ToArray());
        }
        await server.WaitAsync(token);
    }

    [Fact]
    public async Task MonitorTimeoutDoesNotBlockQualityOrResetCaptureAndReadChannelRecovers()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        var writes = new ConcurrentQueue<(int Address, int Value)>();
        var server = Pr205CaptureTests.ServeAsync(listener, writes, token);
        var temp = Directory.CreateTempSubdirectory("pr205-monitor-");
        var logs = new ConcurrentQueue<SystemLogEntry>();
        SystemLog.EventWritten += logs.Enqueue;
        try
        {
            using var device = new InspectionFrameTests.WaitingCamera();
            var camera = new CameraSession(device);
            await using var equipment = new EquipmentSession(camera, Path.Combine(temp.FullName, "Settings", "config.json"));
            await equipment.OpenControllerAsync(IPAddress.Loopback, port);
            await camera.ConnectAsync(device.Info);
            await camera.StartAsync();
            await equipment.SetCaptureActiveAsync(true);
            var router = new InspectionFrameRouter();
            await using var archive = new ImageArchive(temp.FullName);
            var run = new InspectionRun(new() { CapType = CapType.Dark }, () => new(), () => [DefectType.Ovality],
                archive, () => new(SaveBad: false, SaveDuplicate: false),
                equipment.SendQualitySignalAsync, new(), (_, _) => { });
            await equipment.StartAnalysisAsync(router, run.Input, () => false);
            writes.Clear();
            const int size = InspectionFrameTests.CapSize;
            var good = InspectionFrameTests.CapPixels();
            var bad = new byte[size * size * 3];

            using var stalled = await listener.AcceptTcpClientAsync(token);
            await ReadBlock(stalled, token, 16403, 0);
            await ReadBlock(stalled, token, 16410, 1, 0, 0, 1, 0, 1);
            await ReadBlock(stalled, token, 16702, 0);
            await ReadBlock(stalled, token, 16718, 104);
            await ReadBlock(stalled, token, 16720, 0);
            await Request(stalled, token, 16722, 1); // no reply while the quality FIFO runs
            int[] expected = [1, 2, 2, 1, 1, 2, 1, 2];
            for (int i = 0; i < expected.Length; i++)
            {
                ulong n = (ulong)(i + 1);
                Assert.True(router.TryRouteToInspection(new CameraFrame(
                    new FrameInfo(n, size, size, "Bgr24", n, 0, (uint)n, 0),
                    default, expected[i] == 1 ? good : bad) { Triggered = true }));
            }
            router.Stop();
            await run.DisposeAsync().AsTask().WaitAsync(token);
            Assert.Equal(expected.Select((v, i) => (16465, 32768 + (i + 1) * 4 + v)), writes.ToArray());
            Assert.DoesNotContain(logs, e => e.Message.Contains($":{port}, FC03") && e.Message.Contains("таймаут"));

            using var restored = await listener.AcceptTcpClientAsync(token);
            Assert.Contains(logs, e => e.Source == "ПР205 · мониторинг" && e.Message.Contains($":{port}, FC03")
                && e.Message.Contains("16722") && e.Message.Contains("таймаут") && e.Message.Contains("мс"));
            Assert.True(equipment.Controller.IsConnected);
            Assert.True(equipment.CaptureActive);
            Assert.Equal(LineEquipmentState.Unknown, equipment.Controller.LineStatus.Sensor);
            await ReadBlock(restored, token, 16403, 0);
            await ReadBlock(restored, token, 16410, 1, 0, 0, 1, 0, 1);
            await ReadBlock(restored, token, 16702, 0);
            await ReadBlock(restored, token, 16718, 104);
            await ReadBlock(restored, token, 16720, 0);
            await ReadBlock(restored, token, 16722, 8);
            await ReadBlock(restored, token, 16724, 0);
            await ReadBlock(restored, token, 16708, 1);
            await ReadBlock(restored, token, 16704, 17);
            while (equipment.Controller.LineStatus.TrackingStatus != 0) await Task.Delay(5, token);
            Assert.Equal(new LineStatus(LineEquipmentState.Healthy, LineEquipmentState.Fault, true, false, false, true, 0,
                new(StartPhase.Running, TrackingFault.None, 8, 0, 1, 17)),
                equipment.Controller.LineStatus);
            Assert.Contains(logs, e => e.Source == "ПР205" && e.Message.Contains("Без качества у отбраковщика: +1"));
            await equipment.SendQualitySignalAsync(new(9, QualityCode.Bad));
            Assert.Equal(expected.Append(2).Select((v, i) => (16465, 32768 + (i + 1) * 4 + v)), writes.ToArray());
            await equipment.StopAnalysisAsync();
            await equipment.SetCaptureActiveAsync(false);
            await camera.StopAsync();
        }
        finally
        {
            SystemLog.EventWritten -= logs.Enqueue;
            temp.Delete(recursive: true);
        }
        await server.WaitAsync(token);
    }

    [Fact]
    public async Task CustomRegisterMapGroupsOnlyNeighboursAndIsolatesRejectedAddresses()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var writes = new ConcurrentQueue<(int, int)>();
        var server = Pr205CaptureTests.ServeAsync(listener, writes, token);
        await using (var controller = new Pr205Session())
        {
            await controller.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, 600);
            controller.ConfigureLineRegisters(new(ConnectTestRegister: 600, RedLightRegister: 103, OrangeLightRegister: 102,
                GreenLightRegister: 100, BuzzerRegister: 101, SensorStatusRegister: 301, EncoderStatusRegister: 300,
                TrackingStatusRegister: 65535, StartPhaseRegister: 407, FaultReasonRegister: 800,
                CapturePhotosRegister: 409, StartSkippedRegister: 410), false);
            using var monitor = await listener.AcceptTcpClientAsync(token);
            await ReadBlock(monitor, token, 600, 0);
            await ReadBlock(monitor, token, 100, 1, 0, 0, 1);
            await RejectRead(monitor, token, 300, 2);
            await ReadBlock(monitor, token, 300, 1);
            await RejectRead(monitor, token, 301, 1);
            await ReadBlock(monitor, token, 65535, 1);
            await ReadBlock(monitor, token, 407, 0);
            await ReadBlock(monitor, token, 800, 2);
            await ReadBlock(monitor, token, 409, 65005);
            await ReadBlock(monitor, token, 410, 2);
            while (controller.LineStatus.TrackingStatus != 1) await Task.Delay(5, token);
            Assert.Equal(new LineStatus(LineEquipmentState.Unknown, LineEquipmentState.Fault, true, false, true, false, 1,
                new(StartPhase.Idle, TrackingFault.QualityTimeout, 65005, 2)),
                controller.LineStatus);
            Assert.True(controller.IsConnected);
            Assert.Empty(writes);
        }
        await server.WaitAsync(token);
    }

    [Fact]
    public async Task ActualDisconnectInvalidatesCaptureButDoesNotReplayOrFaultProcessingLoop()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        var writes = new ConcurrentQueue<(int Address, int Value)>();
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disconnect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = Pr205CaptureTests.ServeAsync(listener, writes, token, disconnectBeforeQualityReply: () =>
        {
            received.SetResult();
            return disconnect.Task;
        });
        var temp = Directory.CreateTempSubdirectory("pr205-lost-ack-");
        var logs = new ConcurrentQueue<SystemLogEntry>();
        SystemLog.EventWritten += logs.Enqueue;
        Task reconnect;
        try
        {
            using var device = new InspectionFrameTests.WaitingCamera();
            var camera = new CameraSession(device);
            await using var equipment = new EquipmentSession(camera, Path.Combine(temp.FullName, "Settings", "config.json"));
            await equipment.OpenControllerAsync(IPAddress.Loopback, port);
            await camera.ConnectAsync(device.Info);
            await camera.StartAsync();
            await equipment.SetCaptureActiveAsync(true);
            var router = new InspectionFrameRouter();
            await using var archive = new ImageArchive(temp.FullName);
            var run = new InspectionRun(new() { CapType = CapType.Dark }, () => new(), () => [DefectType.Ovality],
                archive, () => new(SaveBad: false, SaveDuplicate: false),
                equipment.SendQualitySignalAsync, new(), (_, _) => { });
            await equipment.StartAnalysisAsync(router, run.Input, () => false);
            writes.Clear();
            const int size = InspectionFrameTests.CapSize;
            foreach (ulong n in new ulong[] { 1, 2, 3 })
                Assert.True(router.TryRouteToInspection(new CameraFrame(
                    new FrameInfo(n, size, size, "Bgr24", n, 0, (uint)n, 0), default,
                    n == 1 ? new byte[size * size * 3] : InspectionFrameTests.CapPixels()) { Triggered = true }));
            router.Stop();
            await received.Task.WaitAsync(token);
            var pendingStop = equipment.StopAnalysisAsync();
            Assert.False(pendingStop.IsCompleted);
            disconnect.SetResult();
            // The replacement is reachable but the PLC has lost the original run.
            using (var probe = await listener.AcceptTcpClientAsync(token))
            {
                await ReadBlock(probe, token, 16718, 0);
                await ReadBlock(probe, token, 16722, 0);
            }
            await Assert.ThrowsAsync<InvalidOperationException>(() => pendingStop.WaitAsync(token));
            await run.DisposeAsync().AsTask().WaitAsync(token);
            Assert.Equal(3, run.Counts.Total);
            Assert.Contains(logs, e => e.Message.Contains("Кадр №1") && e.Message.Contains("Не подтверждена"));
            await server.WaitAsync(token);
            Assert.False(equipment.CaptureActive);
            await equipment.StopAnalysisAsync();
            await Assert.ThrowsAsync<InvalidOperationException>(() => equipment.Controller.WriteRegisterAsync(16400, 0));
            Assert.Contains(logs, e => e.Source == "ПР205 · качество" && e.Message.Contains($":{port}, FC06")
                && e.Message.Contains("16465") && e.Message.Contains("значение 32774") && e.Message.Contains("мс"));
            reconnect = Pr205CaptureTests.ServeAsync(listener, writes, token);
            while (!equipment.Controller.IsConnected) await Task.Delay(5, token);
            await Assert.ThrowsAsync<InvalidOperationException>(() => equipment.SendQualitySignalAsync(new(4, QualityCode.Good)));
            Assert.Equal([(16465, 32774), (16700, 0), (16400, 0)], writes.ToArray());
            await camera.StopAsync();
        }
        finally
        {
            SystemLog.EventWritten -= logs.Enqueue;
            temp.Delete(recursive: true);
        }
        await reconnect.WaitAsync(token);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SingleMissingEchoOrRejectedWriteNeverReplaysAndNextPhotoKeepsItsId(bool timeout)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var token = deadline.Token;
        var writes = new ConcurrentQueue<(int Address, int Value)>();
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = Pr205CaptureTests.ServeAsync(listener, writes, token,
            rejectWrite: timeout ? null : (16465, 32774),
            disconnectBeforeQualityReply: timeout ? () => lost.Task : null);
        Task? recovery = null;
        await using (var controller = new Pr205Session())
        {
            await controller.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
            await controller.WriteRegisterAsync(16700, 1);
            if (timeout)
                recovery = Pr205CaptureTests.ServeAsync(listener, writes, token,
                    startup: (_, _) => new(StartPhase.Running, TrackingFault.None, 2, 0));
            await Assert.ThrowsAnyAsync<IOException>(() => controller.WriteQualityAsync(16465, new(1, QualityCode.Bad)));
            lost.TrySetResult();
            Assert.True(controller.CaptureActive);
            await controller.WriteQualityAsync(16465, new(2, QualityCode.Good));
            Assert.Equal([(16700, 1), (16465, 32774), (16465, 32777)], writes.ToArray());
        }
        await server.WaitAsync(token);
        if (recovery != null) await recovery.WaitAsync(token);
    }

    [Fact]
    public void MissingCounterWrapDoesNotLogAStaleSampleTwice()
    {
        var counter = new CapturePhotoCounter();
        var events = new ConcurrentQueue<SystemLogEntry>();
        SystemLog.EventWritten += events.Enqueue;
        try
        {
            counter.ObserveTimeouts(65535, 101);
            counter.ObserveTimeouts(0, 102);
            counter.ObserveTimeouts(65535, 101);
            counter.ObserveTimeouts(0, 103);
            var warning = Assert.Single(events, e => e.Message.Contains("Без качества у отбраковщика"));
            Assert.Contains("+1.", warning.Message);
            SystemLog.Flush();
            Assert.Contains(SystemLog.ReadDay(DateOnly.FromDateTime(warning.Timestamp)),
                e => e.Message == warning.Message);
        }
        finally { SystemLog.EventWritten -= events.Enqueue; }
    }

    private static async Task<byte[]> Request(TcpClient socket, CancellationToken token, int address, int count)
    {
        byte[] frame = new byte[12];
        await socket.GetStream().ReadExactlyAsync(frame, token);
        Assert.Equal(3, frame[7]);
        Assert.Equal(address, BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(8)));
        Assert.Equal(count, BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(10)));
        return frame;
    }

    private static async Task ReadBlock(TcpClient socket, CancellationToken token, int address, params ushort[] values)
    {
        var request = await Request(socket, token, address, values.Length);
        await Reply(socket, token, request, values);
    }

    private static async Task Reply(TcpClient socket, CancellationToken token, byte[] request, params ushort[] values)
    {
        byte[] reply = new byte[9 + 2 * values.Length];
        request.AsSpan(0, 8).CopyTo(reply);
        reply[5] = (byte)(reply.Length - 6);
        reply[8] = (byte)(2 * values.Length);
        for (int i = 0; i < values.Length; i++)
            BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(9 + 2 * i), values[i]);
        await socket.GetStream().WriteAsync(reply, token);
    }

    private static async Task RejectRead(TcpClient socket, CancellationToken token, int address, int count)
    {
        var reply = await Request(socket, token, address, count);
        reply[5] = 3;
        reply[7] = 0x83;
        reply[8] = 2;
        await socket.GetStream().WriteAsync(reply.AsMemory(0, 9), token);
    }
}
