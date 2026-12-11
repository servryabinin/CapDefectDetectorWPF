using System.ComponentModel;
using System.Windows;
using Inspection.Camera;
using Inspection.Camera.Mvs;
using Inspection.Wpf.ViewModels;

namespace Inspection.Wpf;

public partial class MainWindow : Window
{
    private readonly MainViewModel model = new(new CameraSession(new MvsCameraProvider()));
    private bool shutdownStarted;
    private bool shutdownComplete;

    public MainWindow()
    {
        InitializeComponent();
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
