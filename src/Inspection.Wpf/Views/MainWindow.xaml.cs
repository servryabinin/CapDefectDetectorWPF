using System.ComponentModel;
using System.Windows;
using Inspection.Wpf.Equipment;
using Inspection.Wpf.ViewModels;

namespace Inspection.Wpf;

public partial class MainWindow : Window
{
    private readonly MainViewModel model;
    private bool shutdownStarted;
    private bool shutdownComplete;

    internal MainWindow(EquipmentSession equipment)
    {
        InitializeComponent();
        model = new MainViewModel(equipment,
            () => new CameraConnectionWindow(equipment) { Owner = this }.ShowDialog(),
            () => new ControllerConnectionWindow(equipment) { Owner = this }.ShowDialog());
        DataContext = model;
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (shutdownComplete)
            return;

        e.Cancel = true;
        if (shutdownStarted)
            return;

        shutdownStarted = true;
        await model.ShutdownAsync();
        shutdownComplete = true;
        _ = Dispatcher.InvokeAsync(Close);
    }
}
