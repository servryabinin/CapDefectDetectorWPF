using System.ComponentModel;
using System.Globalization;
using System.IO;
using Inspection.Wpf.Equipment;
using Inspection.Wpf.Archive;
using Inspection.Wpf.Reports;
using Inspection.Wpf.Logging;
using Inspection.Wpf.Settings;
using Inspection.Wpf.Vision;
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
    private readonly InspectionFrameRouter frameRouter = new();
    private readonly DispatcherTimer timer;
    private readonly AsyncCommand[] commands;
    private Task? operation;
    private bool lastControllerStatus;
    private bool lastCameraStatus;
    private LineStatus lastLineStatus = new(LineEquipmentState.Unknown, LineEquipmentState.Unknown);
    private bool Connected => session.IsConnected;
    private readonly EquipmentSession equipment;
    private readonly DailyReportStore reportStore;
    private bool running;
    private volatile bool closing;
    private CameraFrame? displayedFrame;
    private InspectionRun? inspection;
    private bool capturingSetup;
    private long displayedInspectionSequence;
    private string displayedInspectionMode = "";
    private bool connectionLossHandling;
    private int rawPreviewUpdatePending;

    public MainViewModel(EquipmentSession equipment, Action configureCamera, Action configureController,
        Func<DetectorEditor, bool> showEditor, Func<RecipeEditor, bool> showRecipeEditor,
        Action validateInputs, Func<EncoderCalibration, EncoderCalibration?> calibrate)
    {
        this.equipment = equipment;
        reportStore = new DailyReportStore(Path.Combine(equipment.Files.SettingsFolder, "Reports"));
        Reports = new ReportWorkspace(reportStore);
        Logs = new LogWorkspace();
        Vision = new VisionWorkspace(equipment, showEditor, showRecipeEditor, validateInputs, CaptureSetupImageAsync);
        InitializeSettings(calibrate);
        session = equipment.Camera;
        session.FrameBorrowed += OnCameraFrameReceived;
        lastControllerStatus = equipment.Controller.IsConnected;
        lastCameraStatus = equipment.Camera.IsConnected;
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
            new(() => RunAsync(() => { configureController(); return Task.CompletedTask; }), () => CanEdit),
            new(() => RunAsync(ToggleStreamAsync), () => Idle && Connected && inspection is null),
            new(() => RunAsync(() => OpenImageAsync(image => Preview = image)), () => Idle && !running),
            new(() => RunAsync(ApplyCameraSettingsAsync), () => Idle && Connected && !running && IsAdministrator),
            new(() => RunAsync(() => OpenImageAsync(image => Vision.SetRecipeImage((BitmapSource)image))), () => Idle),
            new(() => RunAsync(() => OpenImageAsync(image => Vision.SetTestImage((BitmapSource)image))), () => Idle),
            new(() => RunAsync(() => CaptureSetupAsync(image => Vision.SetRecipeImage(image))), () => Idle),
            new(() => RunAsync(() => CaptureSetupAsync(image => Vision.SetTestImage(image))), () => Idle),
            new(() => RunAsync(ToggleInspectionAsync), () => Idle && running)
        ];
        timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        timer.Tick += (_, _) => RenderPreview();
        timer.Start();
    }

    public VisionWorkspace Vision { get; }
    public ReportWorkspace Reports { get; }
    public LogWorkspace Logs { get; }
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

    public ICommand ToggleInspection => commands[9];
    public string InspectionLabel => inspection is null ? "Начать анализ" : "Остановить анализ";
    public Brush InspectionButtonBackground => inspection is null ? Brushes.RoyalBlue : Brushes.Firebrick;
    public InspectionCounts Counts { get; private set; } = new();

    public IReadOnlyList<string> UnsavedSettingsDescriptions
    {
        get
        {
            var items = new List<string>();
            if (Vision.RecipeIsDirty) items.Add($"Настройки рецепта: {Vision.CurrentRecipeName}");
            if (Vision.DetectorsAreDirty) items.Add($"Настройки дефектов: {Vision.CurrentDetectorName}");
            if (CameraProfileIsDirty) items.Add($"Настройки камеры: {selectedCameraProfile}");
            if (ModuleProfileIsDirty) items.Add($"Настройки модуля: {selectedModuleProfile}");
            return items;
        }
    }

    public void SavePendingSettings()
    {
        Vision.ValidatePendingSettings();
        ValidatePendingEquipmentProfiles();
        Vision.SavePendingSettings();
        SavePendingEquipmentProfiles();
        Notify();
    }

    public void DiscardPendingSettings()
    {
        Vision.DiscardPendingSettings();
        DiscardPendingEquipmentProfiles();
        Notify();
    }

    public bool Idle => !closing && !connectionLossHandling && operation == null;
    public bool CanEdit => Idle && !running;
    public string StreamLabel => running ? "Остановить" : "Получить изображение";
    public Brush StreamButtonBackground => running ? Brushes.Firebrick : Brushes.RoyalBlue;
    public string CameraStatus => EnumHelper.Description(ConnectionStateFor(Connected));
    public Brush CameraStatusBrush => ConnectionBrush(Connected);
    public string StreamStatus => running ? "Запущен" : "Не запущен";
    public ProcessingState Processing => inspection is not null ? ProcessingState.Analysis
        : running ? ProcessingState.Capture : ProcessingState.Off;
    public IReadOnlyList<EquipmentStatusRow> EquipmentStatuses =>
    [
        new("Камера", CameraStatus, CameraStatusBrush),
        new("Модуль", ControllerStatus, ControllerStatusBrush),
        new("Обработка", EnumHelper.Description(Processing), Processing switch
        {
            ProcessingState.Capture => Brushes.RoyalBlue,
            ProcessingState.Analysis => Brushes.ForestGreen,
            _ => Brushes.Black
        })
    ];
    public IReadOnlyList<EquipmentStatusRow> LineStatuses
    {
        get
        {
            var line = equipment.Controller.LineStatus;
            if (equipment.TestModeActive)
                return [LineRow("Датчик", LineEquipmentState.TestMode), LineRow("Энкодер", LineEquipmentState.TestMode)];
            var sensor = Processing == ProcessingState.Analysis ? line.Sensor : LineEquipmentState.NotChecked;
            var encoder = Processing == ProcessingState.Analysis ? line.Encoder : LineEquipmentState.NotChecked;
            return [LineRow("Датчик", sensor), LineRow("Энкодер", encoder)];
        }
    }

    public LineStatus TrafficStatus => equipment.Controller.LineStatus;

    private static EquipmentStatusRow LineRow(string name, LineEquipmentState state) =>
        new(name, EnumHelper.Description(state), state switch
        {
            LineEquipmentState.Healthy => Brushes.ForestGreen,
            LineEquipmentState.Fault => Brushes.Firebrick,
            LineEquipmentState.Unknown => Brushes.DimGray,
            LineEquipmentState.TestMode => Brushes.DarkOrange,
            _ => Brushes.Black
        });
    public string Feedback { get; private set; } = "";
    public string? CaptureWarning { get; private set; }
    public string FrameDetails { get; private set; } = "";
    public ImageSource? Preview { get; private set; }
    public string CameraAddress => session.ConnectedCamera?.Address ?? equipment.CameraSettings.Address;
    public string ControllerAddress => equipment.ModuleSettings.Address;
    public int ControllerPort => equipment.ModuleSettings.Port;
    public string ControllerStatus => EnumHelper.Description(ConnectionStateFor(equipment.Controller.IsConnected));
    public Brush ControllerStatusBrush => ConnectionBrush(equipment.Controller.IsConnected);
    private static ConnectionState ConnectionStateFor(bool connected) =>
        connected ? ConnectionState.Connected : ConnectionState.Disconnected;
    private static Brush ConnectionBrush(bool connected) =>
        connected ? Brushes.ForestGreen : Brushes.Firebrick;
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
            SystemLog.Error("Операция приложения", "Операция завершилась ошибкой", ex);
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
            SystemLog.Info("Камера", "Получение изображений остановлено");
            await StopStreamAsync();
            return;
        }

        // The selected profile is applied when the camera connects or when the operator applies it.
        // Rewriting ROI nodes such as Width/Height here can be rejected by MVS depending on the
        // camera's current acquisition state (MV_E_GC_ACCESS), even though the saved ROI is valid.
        if (moduleTestMode != equipment.TestModeActive)
            throw new InvalidOperationException("Перед захватом нажмите «Применить» в настройках модуля, чтобы переключить тестовый режим.");
        frameRouter.ResetStream();
        await session.StartAsync();
        try
        {
            if (equipment.TestModeActive)
                SystemLog.Info("Камера", "Тестовый режим. Получение кадров без запуска линии.");
            else if (equipment.Controller.IsConnected)
                await equipment.SetCaptureActiveAsync(true, frameRouter);
            else
                SystemLog.Warning("Камера", "Предпросмотр без ПР205. Команда на фотографирование не отправлена.");
            if (closing || session.Completion is not { IsCompleted: false })
                throw new InvalidOperationException("Запуск получения кадров прерван.");
        }
        catch
        {
            try { await StopStreamAsync(); }
            catch (Exception ex) { SystemLog.Error("Камера", "Ошибка отмены запуска захвата", ex); }
            throw;
        }
        SystemLog.Info("Камера", "Получение изображений запущено");
        displayedFrame = null;
        Preview = null;
        FrameDetails = "Ожидание кадра";
        running = true;
    }

    private async Task StopStreamAsync(bool disconnect = false)
    {
        running = false;
        try { await StopInspectionAsync(); }
        finally
        {
            try
            {
                if (equipment.Controller.IsConnected)
                    await equipment.SetCaptureActiveAsync(false);
            }
            finally
            {
                if (disconnect) await session.DisconnectAsync();
                else await session.StopAsync();
            }
        }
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
        RequireCameraAdministrator();
        SystemLog.Info("Камера", "Применяются параметры камеры");
        var cameraFrame = equipment.CameraSettings.Frame;
        var parameters = CameraParameterRows.Where(row => row.IsWritable && row.Type is not "ICommand")
            .ToDictionary(row => row.Name, row => row.Value, StringComparer.Ordinal);
        await session.ConfigureAsync(cameraFrame);
        var failures = await session.ApplyParametersAsync(parameters);
        await RefreshCameraParametersAsync();
        equipment.SelectCameraProfile(equipment.Settings.CameraProfile ?? "По умолчанию",
            equipment.CameraSettings with { Frame = cameraFrame, Parameters = GetCameraParameterValues() });
        cameraProfileDirty = false;
        RefreshProfileChoices();
        cameraApplied = failures.Count == 0;
        NotifyDirtyState();
        if (failures.Count > 0)
            throw new InvalidOperationException("Некоторые параметры камера не приняла. Остальные настройки применены; отклонённые параметры возвращены к текущим значениям:\n"
                + string.Join("\n", failures.Select(failure => $"• {failure.DisplayName}: {failure.Error}")));

        string userSet = await session.SaveUserSetAsync();
        SystemLog.Info("Камера", $"Параметры применены и сохранены в User Set {userSet}");
        Feedback = $"Параметры камеры применены и сохранены в User Set: {userSet}.";
        Notify();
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

    private async Task CaptureSetupAsync(Action<BitmapSource> display) => display(await CaptureSetupImageAsync());

    private async Task<BitmapSource> CaptureSetupImageAsync()
    {
        if (capturingSetup)
            throw new InvalidOperationException("Съёмка уже выполняется.");
        capturingSetup = true;
        try
        {
            var frame = await session.CaptureSetupFrameAsync();
            var info = frame.Info;
            var bitmap = BitmapSource.Create(info.Width, info.Height, 96, 96,
                PixelFormats.Bgr24, null, frame.PreviewBgr24!, info.Width * 3);
            bitmap.Freeze();
            return bitmap;
        }
        finally
        {
            capturingSetup = false;
            if (running && session.Completion is null)
            {
                await StopStreamAsync();
            }
            Notify();
        }
    }

    private async Task ToggleInspectionAsync()
    {
        if (inspection is null)
        {
            SystemLog.Info("Анализ", "Запуск анализа");
            if (session.Completion is not { IsCompleted: false })
                throw new InvalidOperationException("Получение кадров с камеры остановлено.");
            if (!equipment.TestModeActive && !equipment.CaptureActive)
                throw new InvalidOperationException("Для анализа подключите ПР205 и заново запустите получение изображений.");
            var prepared = Vision.PrepareInspection(Counts, reportStore.Record);
            try
            {
                CaptureWarning = null;
                var start = await equipment.StartAnalysisAsync(frameRouter, prepared.Input, () => closing);
                if (start is { Skipped: > 0 })
                {
                    CaptureWarning = $"Крышек без проверки при запуске — {start.Skipped}. Они прошли окно съёмки во время паузы.";
                    SystemLog.Warning("ПР205", CaptureWarning);
                }
            }
            catch
            {
                frameRouter.Stop();
                await prepared.DisposeAsync();
                throw;
            }
            inspection = prepared;
            Vision.SetAnalyzing(true);
            displayedInspectionSequence = 0;
            displayedInspectionMode = "";
            SystemLog.Info("Анализ", equipment.TestModeActive
                ? "Тестовый анализ запущен. Статистика и отчёты ведутся, качество в ПР205 не отправляется."
                : "ПР205 подтвердил запуск анализа. Кадры предпросмотра исключены из обработки.");
        }
        else
        {
            SystemLog.Info("Анализ", "Остановка анализа");
            await StopInspectionAsync();
        }
    }

    private async Task StopInspectionAsync()
    {
        var current = inspection;
        if (current is null)
            return;
        frameRouter.Stop();
        inspection = null;
        try { await current.DisposeAsync(); }
        finally
        {
            Counts = current.Counts;
            Vision.SetAnalyzing(false);
            CaptureWarning = null;
            await equipment.StopAnalysisAsync();
        }
    }

    private void RenderPreview()
    {
        UpdateRoleTime();
        UpdateModuleSignalRows(inspection is not null);
        if (inspection is not null && !connectionLossHandling)
        {
            string? lostDevice = equipment.Settings.MonitorCamera && (!session.IsConnected || session.Completion is { IsCompleted: true })
                ? "камерой"
                : !equipment.TestModeActive && equipment.Settings.MonitorModule && !equipment.Controller.IsConnected ? "модулем" : null;
            if (lostDevice is not null)
            {
                connectionLossHandling = true;
                _ = StopAfterConnectionLossAsync(lostDevice);
            }
        }
        try { Vision.EnsureImageCycleFolder(DateTimeOffset.Now); }
        catch (Exception ex) { System.Diagnostics.Trace.TraceWarning(ex.ToString()); }
        var lineStatus = equipment.Controller.LineStatus;
        // A changing exposure counter by itself is not a change of line status.
        var previousStatus = lastLineStatus;
        lastLineStatus = lineStatus;
        if (lineStatus != previousStatus && (lineStatus with { Start = previousStatus.Start }) != previousStatus)
        {
            bool trackingChanged = lineStatus.TrackingStatus != previousStatus.TrackingStatus;
            SystemLog.Info("Аппаратура на линии", $"Статус изменён: датчик — {EnumHelper.Description(lineStatus.Sensor)}, энкодер — {EnumHelper.Description(lineStatus.Encoder)}, светофор — красный {lineStatus.Red}, оранжевый {lineStatus.Orange}, зелёный {lineStatus.Green}, звук {lineStatus.Buzzer}");
            PropertyChanged?.Invoke(this, new(nameof(LineStatuses)));
            PropertyChanged?.Invoke(this, new(nameof(TrafficStatus)));
            if (trackingChanged)
                PropertyChanged?.Invoke(this, new(nameof(ModuleStatus)));
            if (trackingChanged && !equipment.TestModeActive && lineStatus.TrackingStatus == 6)
                SystemLog.Warning("ПР205", "Ошибка 5. Недопустимые расстояния или допуски. Анализ продолжается с прежними значениями.");
            if (trackingChanged && !equipment.TestModeActive && lineStatus.TrackingStatus is 1 or 2)
            {
                string message = lineStatus.TrackingStatus == 1
                    ? Pr205Start.DescribeFault(lineStatus.Start?.Fault ?? TrackingFault.None)
                        + " Новые результаты не принимаются. Остановите подачу, проверьте линию и после её очистки перезапустите анализ."
                    : Pr205Start.DescribeFault(TrackingFault.Geometry) + " Съёмка заблокирована.";
                var details = lineStatus.Start is { } diag
                    ? $" Импульсов за сеанс — {diag.Photos}, пропущено при запуске — {diag.Skipped}." : "";
                SystemLog.Warning("ПР205", message + details);
                if (inspection is not null)
                {
                    CaptureWarning = message;
                    PropertyChanged?.Invoke(this, new(nameof(CaptureWarning)));
                }
                if (!closing && running)
                    System.Windows.MessageBox.Show(message, "Контроль крышек", System.Windows.MessageBoxButton.OK,
                        System.Windows.MessageBoxImage.Warning);
            }
        }
        if (lastControllerStatus != equipment.Controller.IsConnected)
        {
            lastControllerStatus = equipment.Controller.IsConnected;
            SystemLog.Warning("Модуль", lastControllerStatus ? "Соединение с модулем восстановлено" : "Соединение с модулем потеряно");
            Notify();
            if (lastControllerStatus && running && !equipment.TestModeActive && !equipment.CaptureActive && !closing)
                System.Windows.MessageBox.Show("Связь с ПР205 восстановлена. Перед продолжением очистите линию, остановите и заново запустите получение изображений.",
                    "Контроль крышек", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
        }
        if (lastCameraStatus != session.IsConnected)
        {
            lastCameraStatus = session.IsConnected;
            SystemLog.Warning("Камера", lastCameraStatus ? "Соединение с камерой восстановлено" : "Соединение с камерой потеряно");
            Notify();
        }

        if (inspection is { } run)
        {
            if (Counts != run.Counts)
            {
                Counts = run.Counts;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Counts)));
            }
            if (run.Completion.IsCompleted && Idle)
            {
                _ = RunAsync(StopInspectionAsync);
                return;
            }

            var result = run.AcquireResult();
            using var resultOwner = result?.Storage;
            string mode = SelectedOutputMode;
            if (result is not null && (result.Sequence != displayedInspectionSequence || mode != displayedInspectionMode))
            {
                displayedInspectionSequence = result.Sequence;
                displayedInspectionMode = mode;
                bool show = mode == "Все" || mode == result.Category.ToString();
                if (show)
                {
                    UpdateLiveImage(result.Width, result.Height, result.Bgr24);
                    var details = result.Category == ImageCategory.Incomplete ? "Неполный кадр · без проверки"
                        : result.Category == ImageCategory.Duplicate
                        ? "Duplicate"
                        : result.Defects.Count == 0 ? "OK" : string.Join(", ", result.Defects.Select(EnumHelper.Description));
                    FrameDetails = $"Анализ · {details}";
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Preview)));
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(FrameDetails)));
                }
            }
            return;
        }

        if (!running || closing || capturingSetup)
            return;

        if (session.Completion is { IsCompleted: true })
        {
            _ = RunAsync(() => StopStreamAsync(disconnect: true));
            return;
        }

        var frame = session.AcquirePreview();
        using var owner = frame?.Storage;
        if (frame?.PreviewBgr24 is not { } pixels || ReferenceEquals(frame, displayedFrame))
            return;

        ShowRawCameraFrame(frame, pixels);
    }

    private void OnCameraFrameReceived(CameraFrame frame)
    {
        if (closing || frameRouter.TryRouteToInspection(frame) || capturingSetup || frame.PreviewBgr24 is null)
            return;

        if (Interlocked.Exchange(ref rawPreviewUpdatePending, 1) != 0)
            return;

        try
        {
            timer.Dispatcher.BeginInvoke(new Action(() =>
            {
                Interlocked.Exchange(ref rawPreviewUpdatePending, 0);
                if (closing || inspection is not null || capturingSetup)
                    return;
                var latest = session.AcquirePreview();
                using var owner = latest?.Storage;
                if (latest?.PreviewBgr24 is { } pixels)
                    ShowRawCameraFrame(latest, pixels);
            }), DispatcherPriority.Render);
        }
        catch (InvalidOperationException)
        {
            Interlocked.Exchange(ref rawPreviewUpdatePending, 0);
        }
    }

    private void UpdateLiveImage(int width, int height, byte[] pixels)
    {
        if (Preview is not WriteableBitmap bitmap || bitmap.IsFrozen || bitmap.PixelWidth != width
            || bitmap.PixelHeight != height || bitmap.Format != PixelFormats.Bgr24)
            Preview = bitmap = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgr24, null);
        bitmap.WritePixels(new System.Windows.Int32Rect(0, 0, width, height), pixels, width * 3, 0);
    }

    private void ShowRawCameraFrame(CameraFrame frame, byte[] pixels)
    {
        if (ReferenceEquals(frame, displayedFrame))
            return;
        var info = frame.Info;
        UpdateLiveImage(info.Width, info.Height, pixels);
        displayedFrame = frame;
        FrameDetails = $"Кадр {info.Number} · {info.Width} × {info.Height} · "
            + $"{info.PixelFormat.Replace("PixelType_Gvsp_", "")} · триггер {info.TriggerIndex}\n"
            + $"Метка камеры {info.DeviceTimestamp} · потеряно пакетов {info.LostPackets}";
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Preview)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(FrameDetails)));
    }

    private async Task StopAfterConnectionLossAsync(string lostDevice)
    {
        try
        {
            try { await StopInspectionAsync(); }
            catch (Exception ex) { System.Diagnostics.Trace.TraceError(ex.ToString()); }
            System.Windows.MessageBox.Show($"Разрыв соединения с {lostDevice}, анализ завершен автоматически",
                "CapDefect Detector", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
        }
        finally
        {
            connectionLossHandling = false;
            Notify();
        }
    }

    public async Task ShutdownAsync()
    {
        if (closing)
            return;
        closing = true;
        timer.Stop();
        SystemLog.Info("Приложение", "Завершение работы");
        Vision.FlushRecipeDraft();
        Reports.Dispose();
        Logs.Dispose();
        session.FrameBorrowed -= OnCameraFrameReceived;
        Notify();
        if (operation != null)
            await operation;
        try
        {
            if (running) await StopStreamAsync();
            else await StopInspectionAsync();
        }
        catch (Exception ex) { System.Diagnostics.Trace.TraceError(ex.ToString()); }
        await reportStore.DisposeAsync();
        try { await equipment.DisposeAsync(); }
        catch (Exception ex) { System.Diagnostics.Trace.TraceError(ex.ToString()); }
        await Vision.DisposeAsync();
    }

    private void Notify()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
        foreach (var command in commands.Concat(settingsCommands))
            command.Refresh();
    }
}

internal sealed record EquipmentStatusRow(string Element, string Status, Brush StatusBrush);
