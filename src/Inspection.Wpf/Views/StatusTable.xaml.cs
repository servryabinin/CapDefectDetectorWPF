using System.Collections;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Inspection.Wpf;

public partial class StatusTable : UserControl
{
    public static readonly DependencyProperty RowsProperty = DependencyProperty.Register(nameof(Rows),
        typeof(IEnumerable), typeof(StatusTable), new PropertyMetadata(null, RowsChanged));

    public IEnumerable? Rows
    {
        get => (IEnumerable?)GetValue(RowsProperty);
        set => SetValue(RowsProperty, value);
    }

    public StatusTable() => InitializeComponent();

    private static void RowsChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var table = (StatusTable)sender;
        if (table.StatusGrid is not null)
            table.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(table.StretchRows));
    }

    private void GridSizeChanged(object sender, SizeChangedEventArgs e) => StretchRows();
    private void GridLoaded(object sender, RoutedEventArgs e) => StretchRows();

    private void StretchRows()
    {
        if (StatusGrid is null || StatusGrid.ActualHeight <= 0)
            return;
        int count = Rows?.Cast<object>().Count() ?? 0;
        if (count > 0)
            StatusGrid.RowHeight = Math.Max(0, (StatusGrid.ActualHeight - StatusGrid.ColumnHeaderHeight - 3) / count);
    }
}
