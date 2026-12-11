using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Net;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Inspection.Camera;
using Microsoft.Win32;

namespace Inspection.Wpf.ViewModels;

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

    public MainViewModel(CameraSession session)
    {
        this.session = session;
        commands =
        [
            new(() => RunAsync(ConnectAsync), () => Idle),
            new(() => RunAsync(ToggleStreamAsync), () => Idle && connected),
            new(() => RunAsync(() => OpenImageAsync(image => Preview = image)), () => Idle && !running),
            new(() => RunAsync(ApplyCameraSettingsAsync), () => Idle && connected && !running),
            new(() => RunAsync(() => OpenImageAsync(image => RecipePreview = image)), () => Idle),
            new(() => RunAsync(() => OpenImageAsync(image => TestPreview = image)), () => Idle),
            new(() => RunAsync(() => CopyCameraPreviewAsync(image => RecipePreview = image)), () => Idle && displayedFrame != null),
            new(() => RunAsync(() => CopyCameraPreviewAsync(image => TestPreview = image)), () => Idle && displayedFrame != null)
        ];
        timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        timer.Tick += (_, _) => RenderPreview();
        timer.Start();
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public ICommand Connect => commands[0];
    public ICommand ToggleStream => commands[1];
    public ICommand OpenImage => commands[2];
    public ICommand ApplyCameraSettings => commands[3];
    public ICommand OpenRecipeImage => commands[4];
    public ICommand OpenTestImage => commands[5];
    public ICommand PreviewForRecipe => commands[6];
    public ICommand PreviewForTest => commands[7];

    public bool Idle => !closing && operation == null;
    public bool CanEdit => Idle && !running;
    public bool CanEditAddress => Idle && !connected;
    public string ConnectLabel => connected ? "Отключиться от камеры" : "Подключиться к камере";
    public string StreamLabel => running ? "Остановить" : "Получить изображение";
    public string CameraStatus => connected ? "Подключена" : "Не подключена";
    public string StreamStatus => running ? "Запущен" : "Не запущен";
    public string Feedback { get; private set; } = "";
    public string FrameDetails { get; private set; } = "";
    public ImageSource? Preview { get; private set; }
    public ImageSource? RecipePreview { get; private set; }
    public ImageSource? TestPreview { get; private set; }
    public string CameraAddress { get; set; } = "169.254.205.254";
    public string Width { get; set; } = "496";
    public string Height { get; set; } = "532";
    public string Exposure { get; set; } = "450";
    public string Saturation { get; set; } = "128";

    private async Task RunAsync(Func<Task> action)
    {
        if (!Idle)
            return;

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        operation = completion.Task;
        Feedback = "";
        Notify();
        try { await action(); }
        catch (Exception ex)
        {
            Feedback = ex.Message;
            if (!closing)
                System.Windows.MessageBox.Show(ex.Message, "CapDefect Detector",
                    System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
        }
        finally
        {
            operation = null;
            completion.SetResult();
            Notify();
        }
    }

    private async Task ConnectAsync()
    {
        if (connected)
        {
            running = false;
            connected = false;
            displayedFrame = null;
            await session.DisconnectAsync();
            return;
        }

        if (!IPAddress.TryParse(CameraAddress.Trim(), out var address)
            || address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            throw new FormatException("Введите IP-адрес камеры IPv4.");

        var cameras = await session.DiscoverAsync();
        var camera = cameras.FirstOrDefault(candidate => candidate.Address == address.ToString())
            ?? throw new InvalidOperationException($"Камера GigE с адресом {address} не найдена.");
        await session.ConnectAsync(camera);
        connected = true;
        Feedback = $"{camera.Vendor} {camera.Model} · {camera.SerialNumber}";
    }

    private async Task ToggleStreamAsync()
    {
        if (running)
        {
            running = false;
            await session.StopAsync();
            return;
        }

        await session.StartAsync();
        displayedFrame = null;
        Preview = null;
        FrameDetails = "Ожидание кадра";
        running = true;
    }

    private Task ApplyCameraSettingsAsync()
    {
        int width = ParseInteger(Width, 32, 500, "Ширина");
        int height = ParseInteger(Height, 32, 536, "Высота");
        int exposure = ParseInteger(Exposure, 15, 9999555, "Экспозиция");
        int saturation = ParseInteger(Saturation, 0, 255, "Сатурация");
        return session.ConfigureAsync(new CameraOptions("", width, height, exposure, saturation));
    }

    private static int ParseInteger(string text, int min, int max, string label)
    {
        if (int.TryParse(text, NumberStyles.Integer, CultureInfo.CurrentCulture, out int value)
            && value >= min && value <= max)
            return value;
        throw new FormatException($"{label}. Введите целое число от {min} до {max}.");
    }

    private Task OpenImageAsync(Action<ImageSource> display)
    {
        var dialog = new OpenFileDialog { Filter = "Изображения|*.png;*.jpg;*.jpeg;*.bmp;*.tif;*.tiff" };
        if (dialog.ShowDialog() != true)
            return Task.CompletedTask;
        using var stream = File.OpenRead(dialog.FileName);
        var image = BitmapFrame.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        display(image);
        if (ReferenceEquals(image, Preview))
        {
            displayedFrame = null;
            FrameDetails = $"{image.PixelWidth} × {image.PixelHeight} · {Path.GetFileName(dialog.FileName)}";
        }
        return Task.CompletedTask;
    }

    private Task CopyCameraPreviewAsync(Action<ImageSource> display)
    {
        if (displayedFrame is not null && Preview is not null)
            display(Preview);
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
