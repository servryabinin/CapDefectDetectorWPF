using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Inspection.Wpf.Equipment;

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
        CameraSettings.IsEnabled = ControllerSettings.IsEnabled = Actions.IsEnabled = false;
        try
        {
            await ConnectAsync(CameraStatus, "Подключение камеры…", equipment.OpenSavedCameraAsync, DescribeCamera);
            await ConnectAsync(ControllerStatus, "Подключение ПР205…", equipment.OpenSavedControllerAsync, DescribeController);
        }
        finally
        {
            busy = false;
            CameraSettings.IsEnabled = ControllerSettings.IsEnabled = Actions.IsEnabled = true;
        }
    }

    private static async Task ConnectAsync(TextBlock status, string pending, Func<Task> connect, Func<string?> connected)
    {
        SetStatus(status, pending, Brushes.DimGray);
        try
        {
            await connect();
            ShowStatus(status, connected(), "Устройство не подключено");
        }
        catch (Exception ex)
        {
            SetStatus(status, "[Ошибка] " + ex.Message, Brushes.Firebrick);
        }
    }

    private string? DescribeCamera() => equipment.Camera.ConnectedCamera is { } camera
        ? $"Камера подключена ({camera.Address})" : null;

    private string? DescribeController() => equipment.Controller.IsConnected
        ? $"ПР205 подключён ({equipment.Settings.ControllerAddress}:{equipment.Settings.ControllerPort})" : null;

    private static void ShowStatus(TextBlock status, string? connected, string disconnected) =>
        SetStatus(status, connected is null ? disconnected : "[ОК] " + connected,
            connected is null ? Brushes.Firebrick : Brushes.ForestGreen);

    private static void SetStatus(TextBlock status, string text, Brush color)
    {
        status.Text = text;
        status.Foreground = color;
        status.ToolTip = text;
    }

    private void OpenCameraSettings(object sender, RoutedEventArgs e)
    {
        new CameraConnectionWindow(equipment) { Owner = this }.ShowDialog();
        ShowStatus(CameraStatus, DescribeCamera(), "Камера не подключена");
    }

    private void OpenControllerSettings(object sender, RoutedEventArgs e)
    {
        new ControllerConnectionWindow(equipment) { Owner = this }.ShowDialog();
        ShowStatus(ControllerStatus, DescribeController(), "ПР205 не подключён");
    }

    private async void Retry(object sender, RoutedEventArgs e) => await InitializeEquipmentAsync();
    private void Continue(object sender, RoutedEventArgs e) => DialogResult = true;
    private void Exit(object sender, RoutedEventArgs e) => DialogResult = false;

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        e.Cancel |= busy;
    }
}
