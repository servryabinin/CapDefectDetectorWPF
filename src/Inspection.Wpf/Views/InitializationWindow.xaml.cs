using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Inspection.Wpf.Equipment;
using Inspection.Wpf.Settings;
using Inspection.Wpf.Logging;
using Inspection.Wpf.Vision;

namespace Inspection.Wpf;

public partial class InitializationWindow : Window
{
    private readonly EquipmentSession equipment;
    private bool busy;

    internal InitializationWindow(EquipmentSession equipment)
    {
        this.equipment = equipment;
        InitializeComponent();
        ContentRendered += OnFirstRender;
    }

    private async void OnFirstRender(object? sender, EventArgs e)
    {
        ContentRendered -= OnFirstRender;
        await InitializeEquipmentAsync();
    }

    private async Task InitializeEquipmentAsync()
    {
        busy = true;
        CameraSettings.IsEnabled = ControllerSettings.IsEnabled = ContinueButton.IsEnabled = false;
        try
        {
            var warmup = WarmupAsync();
            await ConnectAsync(CameraStatus, CameraSettings, "Подключение камеры…", equipment.OpenSavedCameraAsync, DescribeCamera);
            Progress.Value++;
            await ConnectAsync(ControllerStatus, ControllerSettings, "Подключение ПР205…", equipment.OpenSavedControllerAsync, DescribeController);
            Progress.Value++;
            SetStatus(FolderStatus, equipment.CreatedDefaultSettings
                ? "Созданы настройки по умолчанию" : "Проверено каталогов: 4", Brushes.ForestGreen);
            SystemLog.Info("Инициализация", equipment.CreatedDefaultSettings
                ? "Папки проверены, созданы настройки по умолчанию" : "Проверено каталогов с настройками: 4");
            Progress.Value++;
            bool warmed = await warmup;
            InitializationStatus.Text = warmed ? "Инициализация завершена" : "Инициализация завершена с предупреждением";
            InitializationStatus.Foreground = warmed ? Brushes.ForestGreen : Brushes.DarkOrange;
        }
        finally
        {
            busy = false;
            CameraSettings.IsEnabled = ControllerSettings.IsEnabled = ContinueButton.IsEnabled = true;
        }
    }

    private async Task<bool> WarmupAsync()
    {
        try
        {
            long elapsed = await Task.Run(() =>
            {
                var timer = Stopwatch.StartNew();
                InspectionWarmup.Run();
                return timer.ElapsedMilliseconds;
            });
            SetStatus(WarmupStatus, $"Готово за {elapsed} мс", Brushes.ForestGreen);
            SystemLog.Info("Инициализация", $"Проверка методов поиска контура и дефектов завершена за {elapsed} мс.");
            return true;
        }
        catch (Exception ex)
        {
            SetStatus(WarmupStatus, "Прогрев не завершён. Подробности в журнале.", Brushes.DarkOrange);
            SystemLog.Error("Инициализация", "Ошибка прогрева поиска контура и детекторов", ex);
            return false;
        }
        finally
        {
            Progress.Value++;
        }
    }

    private static async Task ConnectAsync(TextBlock status, Button indicator, string pending, Func<Task> connect, Func<string?> connected)
    {
        SetStatus(status, pending, Brushes.DimGray);
        try
        {
            await connect();
            ShowStatus(status, indicator, connected(), EnumHelper.Description(ConnectionState.Disconnected));
        }
        catch (Exception ex)
        {
            SystemLog.Warning("Инициализация", $"Не выполнено действие «{pending}»: {ex.Message}");
            SetStatus(status, "[Ошибка] " + ex.Message, Brushes.Firebrick);
            indicator.Background = Brushes.Firebrick;
        }
    }

    private string? DescribeCamera() => equipment.Camera.ConnectedCamera is { } camera
        ? $"{EnumHelper.Description(ConnectionState.Connected)}: камера ({camera.Address})" : null;

    private string? DescribeController() => equipment.Controller.IsConnected
        ? $"{EnumHelper.Description(ConnectionState.Connected)}: ПР205 ({equipment.ModuleSettings.Address}:{equipment.ModuleSettings.Port})" : null;

    private static void ShowStatus(TextBlock status, Button indicator, string? connected, string disconnected)
    {
        var color = connected is null ? Brushes.Firebrick : Brushes.ForestGreen;
        SetStatus(status, connected ?? disconnected, color);
        indicator.Background = color;
    }

    private static void SetStatus(TextBlock status, string text, Brush color)
    {
        status.Text = text;
        status.Foreground = color;
        status.ToolTip = text;
    }

    private void OpenCameraSettings(object sender, RoutedEventArgs e)
    {
        new CameraConnectionWindow(equipment) { Owner = this }.ShowDialog();
        ShowStatus(CameraStatus, CameraSettings, DescribeCamera(), EnumHelper.Description(ConnectionState.Disconnected));
    }

    private void OpenControllerSettings(object sender, RoutedEventArgs e)
    {
        new ControllerConnectionWindow(equipment) { Owner = this }.ShowDialog();
        ShowStatus(ControllerStatus, ControllerSettings, DescribeController(), EnumHelper.Description(ConnectionState.Disconnected));
    }

    private void Continue(object sender, RoutedEventArgs e) => DialogResult = true;

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        e.Cancel |= busy;
    }
}
