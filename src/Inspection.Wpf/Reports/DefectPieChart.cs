using System.Windows;
using System.Windows.Media;
using System.Globalization;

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
        var labels = new List<(ReportDefectRow Item, Point Edge, double DesiredY, bool Right)>();
        double angle = -Math.PI / 2;
        foreach (var item in items)
        {
            double next = angle + 2 * Math.PI * item.Count / total;
            Point At(double a) => new(center.X + radius * Math.Cos(a), center.Y + radius * Math.Sin(a));
            if (items.Length == 1)
                dc.DrawEllipse(item.Color, null, center, radius, radius);
            else
            {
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
            }
            double middle = (angle + next) / 2;
            Point edge = At(middle);
            labels.Add((item, edge, edge.Y, Math.Cos(middle) >= 0));
            angle = next;
        }

        if (radius < 20) return;
        foreach (bool right in new[] { false, true })
        {
            var side = labels.Where(label => label.Right == right).OrderBy(label => label.DesiredY).ToArray();
            if (side.Length == 0) continue;
            double lineHeight = Math.Min(20, radius * 1.5 / side.Length);
            if (lineHeight < 2) continue;
            var positions = new double[side.Length];
            for (int i = 0; i < side.Length; i++)
                positions[i] = Math.Max(Math.Clamp(center.Y + (side[i].DesiredY - center.Y) * 0.65,
                        center.Y - radius * 0.75 + lineHeight / 2, center.Y + radius * 0.75 - lineHeight / 2),
                    i == 0 ? 0 : positions[i - 1] + lineHeight);
            double overflow = Math.Max(0, positions[^1] - (center.Y + radius * 0.75 - lineHeight / 2));
            for (int i = 0; i < side.Length; i++)
            {
                double y = positions[i] - overflow;
                var text = new FormattedText(side[i].Item.Name, CultureInfo.CurrentCulture,
                    FlowDirection.LeftToRight, new Typeface("Segoe UI"), Math.Min(11, lineHeight - 1),
                    Brushes.Black, VisualTreeHelper.GetDpi(this).PixelsPerDip)
                {
                    MaxTextWidth = Math.Max(1, radius * 0.95),
                    MaxLineCount = 1,
                    Trimming = TextTrimming.CharacterEllipsis
                };
                double x = center.X + (right ? 1 : -1) * radius * 0.35 - text.Width / 2;
                x = Math.Clamp(x, center.X - radius + 3, center.X + radius - text.Width - 3);
                var box = new Rect(x - 2, y - text.Height / 2 - 1, text.Width + 4, text.Height + 2);
                dc.DrawLine(new Pen(Brushes.White, 1), side[i].Edge, new Point(x + text.Width / 2, y));
                dc.DrawRoundedRectangle(Brushes.White, null, box, 2, 2);
                dc.DrawText(text, new Point(x, y - text.Height / 2));
            }
        }
    }
}
