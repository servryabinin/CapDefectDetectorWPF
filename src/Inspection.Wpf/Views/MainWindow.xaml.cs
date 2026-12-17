using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using Inspection.Wpf.Equipment;
using Inspection.Wpf.Controls;
using Inspection.Wpf.ViewModels;
using Inspection.Wpf.Logging;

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
        SystemLog.Info("Приложение", "Основное окно открыто");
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
            model.Vision.RecipeEdited();
        else if (path?.StartsWith("Vision.Settings.", StringComparison.Ordinal) == true)
            model.Vision.QueueDetectorPreview();
    }

    private void ChangeProfile(object sender, RoutedEventArgs e) =>
        new RoleWindow(model) { Owner = this }.ShowDialog();

    protected override async void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (shutdownComplete)
            return;

        e.Cancel = true;
        if (shutdownStarted)
            return;

        var changed = model.UnsavedSettingsDescriptions;
        if (changed.Count > 0)
        {
            string message = "Следующие настройки были изменены:\n"
                + string.Join("\n", changed.Select(item => "   " + item))
                + "\n\nСохранить изменения?";
            var choice = MessageBox.Show(message, "Несохранённые настройки", MessageBoxButton.YesNoCancel,
                MessageBoxImage.Warning);
            if (choice == MessageBoxResult.Cancel)
                return;
            if (choice == MessageBoxResult.Yes)
            {
                try { model.SavePendingSettings(); }
                catch (Exception ex)
                {
                    MessageBox.Show("Не удалось сохранить настройки:\n" + ex.Message, "Ошибка сохранения",
                        MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }
            }
            else
                model.DiscardPendingSettings();
        }

        shutdownStarted = true;
        SystemLog.Info("Приложение", "Окно закрывается");
        await model.ShutdownAsync();
        shutdownComplete = true;
        _ = Dispatcher.InvokeAsync(Close);
    }
}
