using System.Collections;
using System.Windows;
using System.Windows.Controls;

namespace Inspection.Wpf;

public partial class StatusTable : UserControl
{
    public static readonly DependencyProperty RowsProperty = DependencyProperty.Register(nameof(Rows),
        typeof(IEnumerable), typeof(StatusTable), new PropertyMetadata(null));

    public IEnumerable? Rows
    {
        get => (IEnumerable?)GetValue(RowsProperty);
        set => SetValue(RowsProperty, value);
    }

    public StatusTable() => InitializeComponent();

}
