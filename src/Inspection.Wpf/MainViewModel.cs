using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Inspection.Camera;
using Microsoft.Win32;

namespace Inspection.Wpf;

internal sealed class MainViewModel : INotifyPropertyChanged
{
    private readonly CameraSession session;
    private readonly DispatcherTimer timer;
    private readonly AsyncCommand[] commands;
    private Task? operation;
    private bool connected;
    private bool running;
    private bool closing;
    private CameraFrame? displayedFrame;
    private CameraInfo? selected;

    public MainViewModel(CameraSession session)
    {
        this.session = session;
        commands =
        [
            new(() => RunAsync(DiscoverAsync), () => Idle && !connected),
            new(() => RunAsync(ConnectAsync), () => Idle && (connected || SelectedCamera != null)),
            new(() => RunAsync(ToggleStreamAsync), () => Idle && connected),
            new(() => RunAsync(OpenImageAsync), () => Idle && !running)
        ];
        timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        timer.Tick += (_, _) => RenderPreview();
        timer.Start();
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public ICommand Discover => commands[0];
    public ICommand Connect => commands[1];
    public ICommand ToggleStream => commands[2];
    public ICommand OpenImage => commands[3];
    public IReadOnlyList<CameraInfo> Cameras { get; private set; } = [];
    public CameraInfo? SelectedCamera
    {
        get => selected;
        set
        {
            if (selected == value)
                return;
            selected = value;
            Notify();
        }
    }

    public bool Idle => !closing && operation == null;
    public bool CanEdit => Idle && !running;
    public bool CanSelectCamera => Idle && !connected;
    public string ConnectLabel => connected ? "Отключить камеру" : "Подключиться к камере";
    public string StreamLabel => running ? "Остановить видеопоток" : "Получить изображение";
    public string CameraStatus => connected ? $"Подключена · {SelectedCamera?.Model}" : "Не подключена";
    public string StreamStatus => running ? "Запущен" : "Не запущен";
    public string Feedback { get; private set; } = "";
    public string FrameDetails { get; private set; } = "";
    public ImageSource? Preview { get; private set; }
    public string Width { get; set; } = "";
    public string Height { get; set; } = "";
    public string Exposure { get; set; } = "";
    public string TriggerSource { get; set; } = "";
    public IReadOnlyDictionary<string, string> TriggerModes { get; } = new Dictionary<string, string>
    {
        [""] = "Настройки камеры",
        ["Off"] = "Непрерывная съёмка",
        ["Line0"] = "Внешний вход Line0",
        ["Line1"] = "Внешний вход Line1",
        ["Line2"] = "Внешний вход Line2",
        ["Line3"] = "Внешний вход Line3"
    };

    private async Task RunAsync(Func<Task> action)
    {
        if (!Idle)
            return;

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        operation = completion.Task;
        Feedback = "";
        Notify();
        try { await action(); }
        catch (Exception ex) { Feedback = ex.Message; }
        finally
        {
            operation = null;
            completion.SetResult();
            Notify();
        }
    }

    private async Task DiscoverAsync()
    {
        Cameras = await session.DiscoverAsync();
        SelectedCamera = Cameras.FirstOrDefault();
        if (Cameras.Count == 0)
            Feedback = "Камеры GigE не обнаружены.";
    }

    private async Task ConnectAsync()
    {
        if (connected)
        {
            running = false;
            connected = false;
            await session.DisconnectAsync();
            return;
        }
        await session.ConnectAsync(SelectedCamera!);
        connected = true;
    }

    private async Task ToggleStreamAsync()
    {
        if (running)
        {
            running = false;
            await session.StopAsync();
            return;
        }

        float? exposure = null;
        if (!string.IsNullOrWhiteSpace(Exposure))
        {
            if (!float.TryParse(Exposure, NumberStyles.Float, CultureInfo.CurrentCulture, out var value)
                || !float.IsFinite(value) || value <= 0)
                throw new FormatException("Введите положительную экспозицию в микросекундах.");
            exposure = value;
        }

        await session.StartAsync(new CameraOptions(TriggerSource ?? "",
            ParseDimension(Width, "ширину"), ParseDimension(Height, "высоту"), exposure));
        displayedFrame = null;
        Preview = null;
        FrameDetails = "Ожидание кадра";
        running = true;
    }

    private static int? ParseDimension(string text, string label)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        if (int.TryParse(text, out int value) && value > 0)
            return value;
        throw new FormatException($"Введите {label} в пикселях целым положительным числом.");
    }

    private Task OpenImageAsync()
    {
        var dialog = new OpenFileDialog { Filter = "Изображения|*.png;*.jpg;*.jpeg;*.bmp;*.tif;*.tiff" };
        if (dialog.ShowDialog() != true)
            return Task.CompletedTask;
        using var stream = File.OpenRead(dialog.FileName);
        var image = BitmapFrame.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        Preview = image;
        FrameDetails = $"{image.PixelWidth} × {image.PixelHeight} · {Path.GetFileName(dialog.FileName)}";
        return Task.CompletedTask;
    }

    private void RenderPreview()
    {
        if (!running || closing)
            return;

        if (session.Completion is { IsCompleted: true })
        {
            _ = RunAsync(async () =>
            {
                running = false;
                connected = false;
                await session.DisconnectAsync();
            });
            return;
        }

        var frame = session.LatestPreview;
        if (frame?.PreviewBgr24 is not { } pixels || ReferenceEquals(frame, displayedFrame))
            return;

        var info = frame.Info;
        Preview = BitmapSource.Create(info.Width, info.Height, 96, 96,
            PixelFormats.Bgr24, null, pixels, info.Width * 3);
        displayedFrame = frame;
        FrameDetails = $"Кадр {info.Number} · {info.Width} × {info.Height} · "
            + $"{info.PixelFormat.Replace("PixelType_Gvsp_", "")} · триггер {info.TriggerIndex}\n"
            + $"Метка камеры {info.DeviceTimestamp} · потеряно пакетов {info.LostPackets}";
        Notify();
    }

    public async Task ShutdownAsync()
    {
        if (closing)
            return;
        closing = true;
        timer.Stop();
        Notify();
        if (operation != null)
            await operation;
        try { await session.DisconnectAsync(); }
        catch (Exception ex) { System.Diagnostics.Trace.TraceError(ex.ToString()); }
    }

    private void Notify()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
        foreach (var command in commands)
            command.Refresh();
    }
}
