using System.Diagnostics;
using System.Globalization;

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

    public async Task<IReadOnlyList<CameraParameterApplyFailure>> ApplyParametersAsync(IReadOnlyDictionary<string, string> values)
    {
        await lifecycle.WaitAsync();
        try
        {
            var device = camera ?? throw new InvalidOperationException("Сначала подключите камеру.");
            if (worker != null)
                throw new InvalidOperationException("Остановите видеопоток перед изменением настроек камеры.");
            return await Task.Run<IReadOnlyList<CameraParameterApplyFailure>>(() =>
            {
                var current = device.ReadParameters().ToDictionary(parameter => parameter.Name, StringComparer.Ordinal);
                var failures = new List<CameraParameterApplyFailure>();
                var attempted = new Dictionary<string, (CameraParameterInfo Parameter, string Value)>(StringComparer.Ordinal);
                var orderedValues = values.OrderBy(pair =>
                    pair.Key.Equals("SaturationEnable", StringComparison.OrdinalIgnoreCase)
                        ? string.Equals(pair.Value, "true", StringComparison.OrdinalIgnoreCase) ? 0 : 2
                        : 1);
                foreach (var (name, value) in orderedValues)
                {
                    if (!current.TryGetValue(name, out var parameter))
                    {
                        Trace.TraceWarning("Сохранённый параметр камеры {0} отсутствует или сейчас недоступен для чтения; пропущен.", name);
                        failures.Add(new(name, name, null, "параметр отсутствует или недоступен для чтения."));
                        continue;
                    }
                    if (Equivalent(parameter, value))
                        continue;
                    if (parameter.Access != "RW")
                    {
                        Trace.TraceWarning("Сохранённый параметр камеры {0} сейчас доступен только для чтения; пропущен.", name);
                        failures.Add(new(name, parameter.DisplayName, parameter.Value,
                            "параметр сейчас доступен только для чтения."));
                        continue;
                    }
                    if (string.IsNullOrWhiteSpace(value) && parameter.Type != "IString")
                    {
                        Trace.TraceWarning("Пустое сохранённое значение параметра камеры {0} пропущено.", name);
                        continue;
                    }
                    if (!Validate(parameter, value, out string validationError))
                    {
                        failures.Add(new(name, parameter.DisplayName, parameter.Value, validationError));
                        continue;
                    }

                    try
                    {
                        device.SetParameter(name, value);
                        attempted[name] = (parameter, value);
                        if (name.Equals("SaturationEnable", StringComparison.OrdinalIgnoreCase)
                            && string.Equals(value, "true", StringComparison.OrdinalIgnoreCase))
                            current = device.ReadParameters().ToDictionary(item => item.Name, StringComparer.Ordinal);
                    }
                    catch (Exception ex)
                    {
                        failures.Add(new(name, parameter.DisplayName, parameter.Value, ex.Message));
                        Trace.TraceWarning("Не удалось применить параметр камеры {0}: {1}", name, ex.Message);
                    }
                }

                if (attempted.Count > 0)
                {
                    try
                    {
                        var after = device.ReadParameters().ToDictionary(parameter => parameter.Name, StringComparer.Ordinal);
                        foreach (var (name, write) in attempted)
                        {
                            if (after.TryGetValue(name, out var actual) && Equivalent(actual, write.Value))
                                continue;
                            string? actualValue = after.TryGetValue(name, out actual) ? actual.Value : null;
                            failures.Add(new(name, write.Parameter.DisplayName, actualValue,
                                "камера не подтвердила записанное значение."));
                        }
                    }
                    catch (Exception ex)
                    {
                        Trace.TraceWarning("Не удалось проверить результат записи параметров камеры: {0}", ex.Message);
                    }
                }
                return failures;
            });
        }
        finally { lifecycle.Release(); }
    }

    public async Task<string> SaveUserSetAsync()
    {
        await lifecycle.WaitAsync();
        try
        {
            if (worker != null)
                throw new InvalidOperationException("Остановите видеопоток перед сохранением User Set камеры.");
            var device = camera ?? throw new InvalidOperationException("Сначала подключите камеру.");
            return await Task.Run(device.SaveUserSet);
        }
        finally { lifecycle.Release(); }
    }

    private static bool Equivalent(CameraParameterInfo parameter, string desired)
    {
        if (parameter.Type == "IInteger")
            return long.TryParse(parameter.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long current)
                && long.TryParse(desired, NumberStyles.Integer, CultureInfo.InvariantCulture, out long requested)
                && current == requested;
        if (parameter.Type == "IFloat")
            return TryParseFloat(parameter.Value, out double current) && TryParseFloat(desired, out double requested)
                && Math.Abs(current - requested) <= Math.Max(1e-7, Math.Abs(current) * 1e-7);
        if (parameter.Type == "IBoolean")
            return bool.TryParse(parameter.Value, out bool current) && bool.TryParse(desired, out bool requested)
                && current == requested;
        return string.Equals(parameter.Value, desired, StringComparison.Ordinal);
    }

    private static bool Validate(CameraParameterInfo parameter, string value, out string error)
    {
        error = "";
        if (parameter.Type == "IInteger")
        {
            if (!long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long number)
                || number < parameter.Minimum || number > parameter.Maximum)
                error = $"Значение «{value}» вне допустимого диапазона {parameter.Minimum}–{parameter.Maximum}.";
            return error.Length == 0;
        }
        if (parameter.Type == "IFloat")
        {
            if (!TryParseFloat(value, out double number) || number < parameter.Minimum || number > parameter.Maximum)
                error = $"Значение «{value}» вне допустимого диапазона {parameter.Minimum}–{parameter.Maximum}.";
            return error.Length == 0;
        }
        if (parameter.Type == "IBoolean" && !bool.TryParse(value, out _))
        {
            error = $"Ожидалось логическое значение, получено «{value}».";
            return false;
        }
        if (parameter.Type == "IEnumeration" && parameter.EnumValues.Length > 0
            && !parameter.EnumValues.Contains(value, StringComparer.Ordinal))
        {
            error = $"Значение «{value}» отсутствует среди доступных вариантов.";
            return false;
        }
        return true;
    }

    private static bool TryParseFloat(string value, out double number) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.CurrentCulture, out number)
        || double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out number);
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
