using System.Windows.Controls;
using Inspection.Wpf.ViewModels;

namespace Inspection.Wpf;

public partial class EventLogView : UserControl
{
    public EventLogView() => InitializeComponent();

    private void Older(object sender, System.Windows.RoutedEventArgs e) => (DataContext as MainViewModel)?.Logs.Older();
    private void Newer(object sender, System.Windows.RoutedEventArgs e) => (DataContext as MainViewModel)?.Logs.Newer();
    private void Latest(object sender, System.Windows.RoutedEventArgs e) => (DataContext as MainViewModel)?.Logs.Reload();
}
