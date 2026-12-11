using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using Inspection.Wpf.Equipment;
using Inspection.Wpf.Controls;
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
            () => new ControllerConnectionWindow(equipment) { Owner = this }.ShowDialog(),
            editor => new DetectorWindow(editor) { Owner = this }.ShowDialog() == true,
            () => NumericInput.ValidateVisibleValues(this),
            value =>
            {
                var dialog = new EncoderCalibrationWindow(value) { Owner = this };
                return dialog.ShowDialog() == true ? dialog.Value : null;
            });
        DataContext = model;
        AddHandler(TextBox.TextChangedEvent, new TextChangedEventHandler((_, e) => EditorValueChanged(e.OriginalSource)));
        AddHandler(ComboBox.SelectionChangedEvent, new SelectionChangedEventHandler((_, e) => EditorValueChanged(e.OriginalSource)));
    }

    private void EditorValueChanged(object source)
    {
        if (!IsLoaded)
            return;
        string? path = source switch
        {
            NumericInput field => field.GetBindingExpression(TextBox.TextProperty)?.ParentBinding.Path?.Path,
            ComboBox combo => combo.GetBindingExpression(ComboBox.SelectedItemProperty)?.ParentBinding.Path?.Path,
            _ => null
        };
        if (path?.StartsWith("Vision.Recipe.", StringComparison.Ordinal) == true)
            model.Vision.QueueRecipePreview();
        else if (path?.StartsWith("Vision.Settings.", StringComparison.Ordinal) == true)
            model.Vision.QueueDetectorPreview();
    }

    private void OpenCameraSettings(object sender, RoutedEventArgs e)
    {
        new CameraSettingsWindow { Owner = this, DataContext = model }.ShowDialog();
    }

    private void OpenModuleSettings(object sender, RoutedEventArgs e)
    {
        new ModuleSettingsWindow { Owner = this, DataContext = model }.ShowDialog();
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
