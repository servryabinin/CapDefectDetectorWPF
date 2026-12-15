using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Inspection.Wpf.Controls;

public sealed class RoundedImage : Image
{
    private static readonly Brush Surface = new SolidColorBrush(Color.FromRgb(248, 249, 251));
    private static readonly Pen Outline = new(new SolidColorBrush(Color.FromRgb(214, 220, 229)), 1);

    protected override void OnRender(DrawingContext drawingContext)
    {
        var bounds = new Rect(RenderSize);
        if (bounds.Width < 1 || bounds.Height < 1)
            return;

        var radius = Math.Min(12, Math.Min(bounds.Width, bounds.Height) / 2);
        drawingContext.DrawRoundedRectangle(Surface, null, bounds, radius, radius);
        drawingContext.PushClip(new RectangleGeometry(bounds, radius, radius));
        base.OnRender(drawingContext);
        drawingContext.Pop();

        var outlineBounds = new Rect(0.5, 0.5, bounds.Width - 1, bounds.Height - 1);
        var outlineRadius = Math.Max(0, radius - 0.5);
        drawingContext.DrawRoundedRectangle(null, Outline, outlineBounds, outlineRadius, outlineRadius);
    }
}
