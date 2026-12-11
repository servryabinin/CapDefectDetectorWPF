using System.Diagnostics;

namespace Inspection.Camera;

// The presentation layer serializes lifecycle calls. Only the acquisition worker grabs frames.
public sealed class CameraSession(ICameraProvider provider)
{
    private ICamera? camera;
    private CancellationTokenSource? cancellation;
    private Task? worker;
    private CameraFrame? latestPreview;

    // Invoked on the capture worker. Subscribers must return promptly.
    public event Action<CameraFrame>? FrameReceived;

    public CameraInfo? ConnectedCamera => camera?.Info;
    public CameraFrame? LatestPreview => Volatile.Read(ref latestPreview);
    public Task? Completion => worker;

    public Task<IReadOnlyList<CameraInfo>> DiscoverAsync() => Task.Run(provider.Discover);

    public async Task ConnectAsync(CameraInfo selected)
    {
        var next = await Task.Run(() => provider.Open(selected));
        try
        {
            await DisconnectAsync();
            camera = next;
        }
        catch
        {
            await Task.Run(next.Dispose);
            throw;
        }
    }

    public Task ConfigureAsync(CameraOptions options)
    {
        var device = camera ?? throw new InvalidOperationException("Сначала подключите камеру.");
        if (worker != null)
            throw new InvalidOperationException("Остановите видеопоток перед изменением настроек.");

        return Task.Run(() => device.Configure(options));
    }

    public async Task StartAsync()
    {
        var device = camera ?? throw new InvalidOperationException("Сначала подключите камеру.");
        if (worker != null)
            throw new InvalidOperationException("Захват уже запущен.");

        await Task.Run(device.Start);
        Volatile.Write(ref latestPreview, null);
        cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        worker = Task.Factory.StartNew(() => Capture(device, token), CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    private void Capture(ICamera device, CancellationToken token)
    {
        var previewClock = Stopwatch.StartNew();
        try
        {
            while (!token.IsCancellationRequested)
            {
                bool previewDue = previewClock.ElapsedMilliseconds >= 100;
                var frame = device.Grab(previewDue);
                if (frame is null)
                    continue;

                FrameReceived?.Invoke(frame);
                if (frame.PreviewBgr24 is not null)
                {
                    Volatile.Write(ref latestPreview, frame);
                    previewClock.Restart();
                }
            }
        }
        finally
        {
            device.Stop();
        }
    }

    public async Task StopAsync()
    {
        if (worker == null)
            return;
        try
        {
            cancellation!.Cancel();
            await worker;
        }
        finally
        {
            worker = null;
            cancellation!.Dispose();
            cancellation = null;
        }
    }

    public async Task DisconnectAsync()
    {
        try
        {
            await StopAsync();
        }
        finally
        {
            var device = camera;
            camera = null;
            Volatile.Write(ref latestPreview, null);
            if (device != null)
                await Task.Run(device.Dispose);
        }
    }
}
