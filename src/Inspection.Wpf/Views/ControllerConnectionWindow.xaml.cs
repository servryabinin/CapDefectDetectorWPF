using System.ComponentModel;
using System.Net;
using System.Windows;
using System.Windows.Media;
using Inspection.Wpf.Equipment;
using Inspection.Wpf.Logging;

namespace Inspection.Wpf;

public partial class ControllerConnectionWindow : Window
{
    private readonly EquipmentSession equipment;
    private bool busy;

    internal ControllerConnectionWindow(EquipmentSession equipment)
    {
        this.equipment = equipment;
        InitializeComponent();
        Address.Text = equipment.ModuleSettings.Address;
        Port.Text = equipment.ModuleSettings.Port.ToString();
    }

    private async Task RunAsync(Func<IPAddress, int, Task> action, bool connect)
    {
        if (busy)
            return;
        busy = true;
        Form.IsEnabled = false;
        Status.Foreground = Brushes.DimGray;
        Status.Text = connect ? "Подключение…" : "Тестирование…";
        bool close = false;
        try
        {
            var address = EquipmentSession.ParseAddress(Address.Text);
            if (!int.TryParse(Port.Text, out int port) || port is < 1 or > 65535)
                throw new FormatException("Введите порт от 1 до 65535.");
            await action(address, port);
            Status.Text = connect ? equipment.SettingsWarning ?? "ПР205 подключён." : "Тест пройден. ПР205 ответил.";
            Status.Foreground = Brushes.DarkGreen;
            close = connect && equipment.SettingsWarning is null;
        }
        catch (Exception ex)
        {
            SystemLog.Error("Модуль", "Ошибка проверки или подключения ПР205", ex);
            Status.Text = ex.Message;
            Status.Foreground = Brushes.Firebrick;
        }
        finally
        {
            busy = false;
            Form.IsEnabled = true;
        }

        if (close)
            DialogResult = true;
    }

    private async void TestConnection(object sender, RoutedEventArgs e) =>
        await RunAsync((address, port) => equipment.Controller.TestAsync(address, port,
            checked((ushort)(equipment.ModuleSettings.Registers ?? new Pr205RegisterMap()).ConnectTestRegister)), false);

    private async void Connect(object sender, RoutedEventArgs e) =>
        await RunAsync((address, port) => equipment.OpenControllerAsync(address, port), true);

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        e.Cancel |= busy;
    }
}
