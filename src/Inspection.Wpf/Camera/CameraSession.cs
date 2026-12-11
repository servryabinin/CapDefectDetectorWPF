using System.Diagnostics;

namespace Inspection.Camera;

// Lifecycle operations share the device. Only the active capture operation reads its stream.
public sealed class CameraSession(ICameraProvider provider)
{
    private readonly SemaphoreSlim lifecycle = new(1, 1);
    private ICamera? camera;
    private CancellationTokenSource? cancellation;
    private Task? worker;
    private CameraFrame? latestPreview;

    // Invoked on the capture worker. Subscribers must return promptly.
    public event Action<CameraFrame>? FrameReceived;

    public CameraInfo? ConnectedCamera => camera?.Info;
    public bool IsConnected => camera?.IsConnected == true;
    public CameraFrame? LatestPreview => Volatile.Read(ref latestPreview);
    public Task? Completion => worker;

    public Task<IReadOnlyList<CameraInfo>> DiscoverAsync() => Task.Run(provider.Discover);

    public Task ConnectAsync(CameraInfo selected) => WithDeviceAsync(() => ConnectCoreAsync(selected));
    public Task ConfigureAsync(CameraOptions options) => WithDeviceAsync(() => ConfigureCoreAsync(options));
    public async Task<IReadOnlyList<CameraParameterInfo>> ReadParametersAsync()
    {
        await lifecycle.WaitAsync();
        try { return await Task.Run((camera ?? throw new InvalidOperationException("Сначала подключите камеру.")).ReadParameters); }
        finally { lifecycle.Release(); }
    }

    public async Task ApplyParametersAsync(IReadOnlyDictionary<string, string> values)
    {
        await lifecycle.WaitAsync();
        try
        {
            var device = camera ?? throw new InvalidOperationException("Сначала подключите камеру.");
            if (worker != null)
                throw new InvalidOperationException("Остановите видеопоток перед изменением настроек камеры.");
            await Task.Run(() =>
            {
                foreach (var (name, value) in values)
                    device.SetParameter(name, value);
            });
        }
        finally { lifecycle.Release(); }
    }
    public Task StartAsync() => WithDeviceAsync(StartCoreAsync);
    public Task StopAsync() => WithDeviceAsync(StopCoreAsync);
    public Task DisconnectAsync() => WithDeviceAsync(DisconnectCoreAsync);

    public async Task<CameraFrame> CaptureSingleAsync()
    {
        await lifecycle.WaitAsync();
        try { return await CaptureSingleCoreAsync(); }
        finally { lifecycle.Release(); }
    }

    public async Task<CameraFrame> CaptureSetupFrameAsync()
    {
        await lifecycle.WaitAsync();
        try
        {
            if (worker == null)
                return await Task.Run((camera ?? throw new InvalidOperationException("Сначала подключите камеру.")).CaptureSingle);

            // While acquisition is running the most recent triggered image is the desired setup frame.
            return LatestPreview ?? await WaitForPreviewAsync(TimeSpan.FromSeconds(2));
        }
        finally { lifecycle.Release(); }
    }

    private async Task<CameraFrame> WaitForPreviewAsync(TimeSpan timeout)
    {
        var completion = new TaskCompletionSource<CameraFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnFrame(CameraFrame frame)
        {
            if (frame.PreviewBgr24 is not null)
                completion.TrySetResult(frame);
        }
        FrameReceived += OnFrame;
        try
        {
            if (LatestPreview is { } latest)
                return latest;
            return await completion.Task.WaitAsync(timeout);
        }
        catch (TimeoutException ex)
        {
            throw new TimeoutException("Поток запущен, но камера пока не выдала кадр. Дождитесь следующего срабатывания датчика.", ex);
        }
        finally { FrameReceived -= OnFrame; }
    }

    private async Task WithDeviceAsync(Func<Task> action)
    {
        await lifecycle.WaitAsync();
        try { await action(); }
        finally { lifecycle.Release(); }
    }

    private async Task ConnectCoreAsync(CameraInfo selected)
    {
        var next = await Task.Run(() => provider.Open(selected));
        try
        {
            await DisconnectCoreAsync();
            camera = next;
        }
        catch
        {
            await Task.Run(next.Dispose);
            throw;
        }
    }

    private Task ConfigureCoreAsync(CameraOptions options)
    {
        var device = camera ?? throw new InvalidOperationException("Сначала подключите камеру.");
        if (worker != null)
            throw new InvalidOperationException("Остановите видеопоток перед изменением настроек.");

        return Task.Run(() => device.Configure(options));
    }

    private async Task StartCoreAsync()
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
                bool previewDue = previewClock.ElapsedMilliseconds >= 33;
                var handler = FrameReceived;
                var frame = device.Grab(previewDue || handler is not null);
                if (frame is null)
                    continue;

                handler?.Invoke(frame);
                if (previewDue && frame.PreviewBgr24 is not null)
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

    private async Task<CameraFrame> CaptureSingleCoreAsync()
    {
        var device = camera ?? throw new InvalidOperationException("Сначала подключите камеру.");
        bool resume = worker != null;
        if (resume)
            await StopCoreAsync();

        try
        {
            return await Task.Run(device.CaptureSingle);
        }
        catch (CameraRestoreException)
        {
            resume = false;
            try { await DisconnectCoreAsync(); }
            catch (Exception ex) { Trace.TraceError(ex.ToString()); }
            throw;
        }
        finally
        {
            if (resume)
                await StartCoreAsync();
        }
    }

    private async Task StopCoreAsync()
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

    private async Task DisconnectCoreAsync()
    {
        try
        {
            await StopCoreAsync();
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
