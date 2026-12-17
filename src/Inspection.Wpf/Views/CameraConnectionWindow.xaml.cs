using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Inspection.Camera;
using Inspection.Wpf.Equipment;
using Inspection.Wpf.Settings;
using Inspection.Wpf.Logging;

namespace Inspection.Wpf;

public partial class CameraConnectionWindow : Window
{
    private readonly EquipmentSession equipment;
    private IReadOnlyList<CameraInfo> discovered = [];
    private bool busy;

    internal CameraConnectionWindow(EquipmentSession equipment)
    {
        this.equipment = equipment;
        InitializeComponent();
        Serial.Text = equipment.CameraSettings.Serial;
        ContentRendered += OnFirstRender;
    }

    private async void OnFirstRender(object? sender, EventArgs e)
    {
        ContentRendered -= OnFirstRender;
        await RefreshAsync();
    }

    private async Task RefreshAsync() => await RunAsync(async () =>
    {
        discovered = await equipment.Camera.DiscoverAsync();
        return discovered.Count == 0 ? "Камеры GigE не обнаружены." : $"Найдено камер: {discovered.Count}.";
    });

    private async Task RunAsync(Func<Task<string>> operation)
    {
        if (busy)
            return;
        busy = true;
        Form.IsEnabled = false;
        Status.Foreground = Brushes.DimGray;
        Status.Text = "Выполняется…";
        try
        {
            Status.Text = await operation();
            Status.Foreground = Brushes.DarkGreen;
        }
        catch (Exception ex)
        {
            SystemLog.Error("Камера", "Ошибка операции подключения или поиска камер", ex);
            Status.Text = ex.Message;
            Status.Foreground = Brushes.Firebrick;
        }
        finally
        {
            var serial = Serial.Text;
            var rows = discovered.Select(info => new CameraRow(info,
                equipment.Camera.ConnectedCamera is { } current &&
                current.SerialNumber == info.SerialNumber && current.Address == info.Address)).ToArray();
            Cameras.ItemsSource = rows;
            Cameras.SelectedItem = rows.FirstOrDefault(row => string.Equals(row.Info.SerialNumber, serial, StringComparison.OrdinalIgnoreCase));
            Form.IsEnabled = true;
            busy = false;
        }
    }

    private async void ToggleCamera(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { DataContext: CameraRow row })
            return;

        Serial.Text = row.Info.SerialNumber;
        await RunAsync(async () =>
        {
            if (row.Connected)
            {
                await equipment.Camera.DisconnectAsync();
                SystemLog.Info("Камера", $"Отключена камера {row.Info.SerialNumber}");
                Serial.Clear();
                discovered = await equipment.Camera.DiscoverAsync();
                return "Камера отключена.";
            }
            await equipment.OpenCameraAsync(row.Info);
            return equipment.SettingsWarning ?? $"Камера подключена ({row.Info.Address}).";
        });
    }

    private void SelectCamera(object sender, SelectionChangedEventArgs e)
    {
        if (Cameras.SelectedItem is CameraRow row)
            Serial.Text = row.Info.SerialNumber;
    }

    private async void Refresh(object sender, RoutedEventArgs e) => await RefreshAsync();

    private async void Accept(object sender, RoutedEventArgs e)
    {
        if (busy)
            return;
        var serial = Serial.Text.Trim();
        if (serial.Length == 0 || equipment.Camera.ConnectedCamera?.SerialNumber.Equals(serial, StringComparison.OrdinalIgnoreCase) == true)
        {
            DialogResult = true;
            return;
        }
        bool connected = false;
        await RunAsync(async () =>
        {
            await equipment.OpenCameraAsync(serial);
            connected = equipment.SettingsWarning is null;
            return equipment.SettingsWarning ?? "Камера подключена.";
        });
        if (connected)
            DialogResult = true;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        e.Cancel |= busy;
    }

    public sealed record CameraRow(CameraInfo Info, bool Connected)
    {
        public string Availability => Connected ? EnumHelper.Description(ConnectionState.Connected)
            : Info.Available == true ? "Доступна" : "Недоступна";
    }
}
