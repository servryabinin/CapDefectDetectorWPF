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
        double labelWidth = Math.Min(105, ActualWidth * 0.28);
        double radius = Math.Min(ActualHeight / 2 - 8, ActualWidth / 2 - labelWidth - 12);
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

        foreach (bool right in new[] { false, true })
        {
            var side = labels.Where(label => label.Right == right).OrderBy(label => label.DesiredY).ToArray();
            if (side.Length == 0) continue;
            double lineHeight = Math.Min(18, (ActualHeight - 4) / side.Length);
            if (lineHeight <= 0) continue;
            var positions = new double[side.Length];
            for (int i = 0; i < side.Length; i++)
                positions[i] = Math.Max(Math.Clamp(side[i].DesiredY, lineHeight / 2, ActualHeight - lineHeight / 2),
                    i == 0 ? 0 : positions[i - 1] + lineHeight);
            double overflow = Math.Max(0, positions[^1] - (ActualHeight - lineHeight / 2));
            for (int i = 0; i < side.Length; i++)
            {
                double y = positions[i] - overflow;
                double bendX = center.X + (right ? radius + 5 : -radius - 5);
                double endX = right ? ActualWidth - labelWidth : labelWidth;
                var pen = new Pen(side[i].Item.Color, 1);
                dc.DrawLine(pen, side[i].Edge, new Point(bendX, y));
                dc.DrawLine(pen, new Point(bendX, y), new Point(endX, y));
                var text = new FormattedText(side[i].Item.Name, CultureInfo.CurrentCulture,
                    FlowDirection.LeftToRight, new Typeface("Segoe UI"), Math.Min(11, lineHeight - 1),
                    Brushes.Black, VisualTreeHelper.GetDpi(this).PixelsPerDip)
                {
                    MaxTextWidth = Math.Max(1, labelWidth - 3),
                    MaxLineCount = 1,
                    Trimming = TextTrimming.CharacterEllipsis,
                    TextAlignment = right ? TextAlignment.Left : TextAlignment.Right
                };
                dc.DrawText(text, new Point(right ? endX + 2 : 1, y - text.Height / 2));
            }
        }
    }
}
