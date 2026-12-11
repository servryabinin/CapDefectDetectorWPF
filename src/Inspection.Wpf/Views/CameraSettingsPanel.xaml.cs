using System.Windows.Controls;
using Inspection.Wpf.ViewModels;

namespace Inspection.Wpf;

public partial class CameraSettingsPanel : UserControl
{
    public CameraSettingsPanel()
    {
        InitializeComponent();
    }

    private async void CameraSettingsLoaded(object sender, System.Windows.RoutedEventArgs e)
    {
        if (DataContext is MainViewModel model && model.CameraParameterRows.Count == 0)
            await model.LoadCameraParametersAsync();
    }
}
