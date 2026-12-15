using System.Windows;
using System.Windows.Media;

namespace Inspection.Wpf.Reports;

public sealed class DefectPieChart : FrameworkElement
{
    public static readonly DependencyProperty ItemsProperty = DependencyProperty.Register(nameof(Items),
        typeof(System.Collections.IEnumerable), typeof(DefectPieChart),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public System.Collections.IEnumerable? Items
    {
        get => (System.Collections.IEnumerable?)GetValue(ItemsProperty);
        set => SetValue(ItemsProperty, value);
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        double radius = Math.Min(ActualWidth, ActualHeight) / 2 - 8;
        if (radius <= 0) return;
        var center = new Point(ActualWidth / 2, ActualHeight / 2);
        var items = Items?.OfType<ReportDefectRow>().Where(item => item.Count > 0).ToArray() ?? [];
        double total = items.Sum(item => (double)item.Count);
        if (total == 0)
        {
            dc.DrawEllipse(Brushes.WhiteSmoke, new Pen(Brushes.LightGray, 1), center, radius, radius);
            return;
        }
        if (items.Length == 1)
        {
            dc.DrawEllipse(items[0].Color, null, center, radius, radius);
            return;
        }
        double angle = -Math.PI / 2;
        foreach (var item in items)
        {
            double next = angle + 2 * Math.PI * item.Count / total;
            Point At(double a) => new(center.X + radius * Math.Cos(a), center.Y + radius * Math.Sin(a));
            var geometry = new StreamGeometry();
            using (var context = geometry.Open())
            {
                context.BeginFigure(center, true, true);
                context.LineTo(At(angle), true, false);
                context.ArcTo(At(next), new Size(radius, radius), 0, next - angle > Math.PI,
                    SweepDirection.Clockwise, true, false);
            }
            geometry.Freeze();
            dc.DrawGeometry(item.Color, new Pen(Brushes.White, 1), geometry);
            angle = next;
        }
    }
}
