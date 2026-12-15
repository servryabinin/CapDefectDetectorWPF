using System.Windows.Controls;
using System.ComponentModel;
using Inspection.Wpf.ViewModels;

namespace Inspection.Wpf;

public partial class HardwareSettingsView : UserControl
{
    public HardwareSettingsView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object sender, System.Windows.DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is INotifyPropertyChanged previous)
            previous.PropertyChanged -= OnModelChanged;
        if (e.NewValue is INotifyPropertyChanged current)
            current.PropertyChanged += OnModelChanged;
        SelectAvailableTab();
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == nameof(MainViewModel.IsAdministrator))
            SelectAvailableTab();
    }

    private void SelectAvailableTab()
    {
        if (DataContext is not MainViewModel { IsAdministrator: true } && SettingsTabs.SelectedIndex == 0)
            SettingsTabs.SelectedIndex = 1;
    }
}
