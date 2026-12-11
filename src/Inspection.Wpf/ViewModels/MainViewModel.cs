using System.ComponentModel;
using System.Globalization;
using System.IO;
using Inspection.Wpf.Equipment;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Inspection.Camera;
using Microsoft.Win32;

namespace Inspection.Wpf.ViewModels;

internal sealed partial class MainViewModel : INotifyPropertyChanged
{
    private readonly CameraSession session;
    private readonly DispatcherTimer timer;
    private readonly AsyncCommand[] commands;
    private Task? operation;
    private bool lastControllerStatus;
    private bool Connected => session.ConnectedCamera is not null;
    private readonly EquipmentSession equipment;
    private bool running;
    private bool closing;
    private CameraFrame? displayedFrame;

    public MainViewModel(EquipmentSession equipment, Action configureCamera, Action configureController, Func<DetectorEditor, bool> showEditor, Action validateInputs)
    {
        this.equipment = equipment;
        Vision = new VisionWorkspace(equipment, showEditor, validateInputs);
        InitializeSettings();
        session = equipment.Camera;
        lastControllerStatus = equipment.Controller.IsConnected;
        commands =
        [
            new(() => RunAsync(() =>
            {
                var before = session.ConnectedCamera;
                configureCamera();
                if (before != session.ConnectedCamera)
                    displayedFrame = null;
                return Task.CompletedTask;
            }), () => Idle && !running),
            new(() => RunAsync(() => { configureController(); return Task.CompletedTask; }), () => Idle),
            new(() => RunAsync(ToggleStreamAsync), () => Idle && Connected),
            new(() => RunAsync(() => OpenImageAsync(image => Preview = image)), () => Idle && !running),
            new(() => RunAsync(ApplyCameraSettingsAsync), () => Idle && Connected && !running),
            new(() => RunAsync(() => OpenImageAsync(image => Vision.SetRecipeImage((BitmapSource)image))), () => Idle),
            new(() => RunAsync(() => OpenImageAsync(image => Vision.SetTestImage((BitmapSource)image))), () => Idle),
            new(() => RunAsync(() => CopyCameraPreviewAsync(image => Vision.SetRecipeImage((BitmapSource)image))), () => Idle && displayedFrame != null),
            new(() => RunAsync(() => CopyCameraPreviewAsync(image => Vision.SetTestImage((BitmapSource)image))), () => Idle && displayedFrame != null)
        ];
        timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        timer.Tick += (_, _) => RenderPreview();
        timer.Start();
    }

    public VisionWorkspace Vision { get; }
    public event PropertyChangedEventHandler? PropertyChanged;
    public ICommand Connect => commands[0];
    public ICommand ConnectController => commands[1];
    public ICommand ToggleStream => commands[2];
    public ICommand OpenImage => commands[3];
    public ICommand ApplyCameraSettings => commands[4];
    public ICommand OpenRecipeImage => commands[5];
    public ICommand OpenTestImage => commands[6];
    public ICommand PreviewForRecipe => commands[7];
    public ICommand PreviewForTest => commands[8];

    public bool Idle => !closing && operation == null;
    public bool CanEdit => Idle && !running;
    public string StreamLabel => running ? "Остановить" : "Получить изображение";
    public string CameraStatus => Connected ? "Подключена" : "Не подключена";
    public string StreamStatus => running ? "Запущен" : "Не запущен";
    public string Feedback { get; private set; } = "";
    public string FrameDetails { get; private set; } = "";
    public ImageSource? Preview { get; private set; }
    public string CameraAddress => session.ConnectedCamera?.Address ?? equipment.Settings.CameraAddress;
    public string ControllerAddress => equipment.Settings.ControllerAddress;
    public int ControllerPort => equipment.Settings.ControllerPort;
    public string ControllerStatus => equipment.Controller.IsConnected ? "Подключён" : "Не подключён";
    public string? ControllerError => equipment.Controller.Error;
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

    private async Task ToggleStreamAsync()
    {
        if (running)
        {
            running = false;
            await session.StopAsync();
            return;
        }

        if (equipment.Settings.CameraFrame is { } saved)
            await session.ConfigureAsync(saved);
        await session.StartAsync();
        displayedFrame = null;
        Preview = null;
        FrameDetails = "Ожидание кадра";
        running = true;
    }

    private CameraOptions ReadCameraFrame()
    {
        int width = ParseInteger(Width, 32, 500, "Ширина");
        int height = ParseInteger(Height, 32, 536, "Высота");
        int exposure = ParseInteger(Exposure, 15, 9999555, "Экспозиция");
        int saturation = ParseInteger(Saturation, 0, 255, "Сатурация");
        return new CameraOptions("", width, height, exposure, saturation);
    }

    private async Task ApplyCameraSettingsAsync()
    {
        var cameraFrame = ReadCameraFrame();
        await session.ConfigureAsync(cameraFrame);
        equipment.Save(equipment.Settings with { CameraFrame = cameraFrame });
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
        if (lastControllerStatus != equipment.Controller.IsConnected)
        {
            lastControllerStatus = equipment.Controller.IsConnected;
            Notify();
        }

        if (!running || closing)
            return;

        if (session.Completion is { IsCompleted: true })
        {
            _ = RunAsync(async () =>
            {
                running = false;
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
        try { await equipment.DisposeAsync(); }
        catch (Exception ex) { System.Diagnostics.Trace.TraceError(ex.ToString()); }
    }

    private void Notify()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
        foreach (var command in commands.Concat(settingsCommands))
            command.Refresh();
    }
}
