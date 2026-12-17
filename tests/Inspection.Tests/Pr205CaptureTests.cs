using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Inspection.Camera;
using Inspection.Wpf.Equipment;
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
            Assert.Equal((ushort)1, equipment.Controller.LineStatus.TrackingStatus);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
        await server.WaitAsync(timeout.Token);
    }

    [Fact]
    public async Task ReconnectClearsCaptureAndAnalysisBeforePublishingTheConnection()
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
            await controller.WriteRegisterAsync(16700, 1);
            await first.WaitAsync(timeout.Token);
            second = ServeAsync(listener, writes, timeout.Token);
            while (writes.Count < 3 || !controller.IsConnected)
                await Task.Delay(20, timeout.Token);
            Assert.False(controller.CaptureActive);
            Assert.Equal([(16700, 1), (16700, 0), (16400, 0)], writes.ToArray());
        }
        await second.WaitAsync(timeout.Token);
    }

    // Echo FC06 and emulate one holding register per FC03 read on loopback only.
    private static async Task ServeAsync(TcpListener listener, ConcurrentQueue<(int, int)> writes, CancellationToken token,
        bool breakAfterCapture = false)
    {
        using var socket = await listener.AcceptTcpClientAsync(token);
        var stream = socket.GetStream();
        var frame = new byte[12];
        while (await stream.ReadAsync(frame.AsMemory(0, 1), token) != 0)
        {
            await stream.ReadExactlyAsync(frame.AsMemory(1), token);
            int address = BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(8));
            if (frame[7] == 6)
            {
                writes.Enqueue((address, BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(10))));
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
                frame[10] = address == 16702 ? (byte)1 : (byte)0;
                await stream.WriteAsync(frame.AsMemory(0, 11), token);
            }
        }
    }
}
