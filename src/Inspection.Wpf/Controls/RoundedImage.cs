using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Inspection.Wpf.Controls;

public sealed class RoundedImage : Image
{
    private static readonly Brush Surface = new SolidColorBrush(Color.FromRgb(248, 249, 251));
    private static readonly Pen Outline = new(new SolidColorBrush(Color.FromRgb(214, 220, 229)), 1);

    protected override Size MeasureOverride(Size availableSize)
    {
        // Image normally measures to zero when Source is null. Keep the frame visible.
        var width = double.IsFinite(availableSize.Width) ? availableSize.Width : Source?.Width ?? 160;
        var height = double.IsFinite(availableSize.Height) ? availableSize.Height : Source?.Height ?? 120;
        return new Size(Math.Max(0, width), Math.Max(0, height));
    }

    protected override Size ArrangeOverride(Size finalSize) => finalSize;

    protected override void OnRender(DrawingContext drawingContext)
    {
        var bounds = new Rect(RenderSize);
        if (bounds.Width < 1 || bounds.Height < 1)
            return;

        var radius = Math.Min(12, Math.Min(bounds.Width, bounds.Height) / 2);
        drawingContext.DrawRoundedRectangle(Surface, null, bounds, radius, radius);
        drawingContext.PushClip(new RectangleGeometry(bounds, radius, radius));
        if (Source is { Width: > 0, Height: > 0 } source)
        {
            var scaleX = bounds.Width / source.Width;
            var scaleY = bounds.Height / source.Height;
            if (Stretch == Stretch.Uniform)
                scaleX = scaleY = Math.Min(scaleX, scaleY);
            else if (Stretch == Stretch.UniformToFill)
                scaleX = scaleY = Math.Max(scaleX, scaleY);
            else if (Stretch == Stretch.None)
                scaleX = scaleY = 1;

            if (StretchDirection == StretchDirection.UpOnly)
            {
                scaleX = Math.Max(1, scaleX);
                scaleY = Math.Max(1, scaleY);
            }
            else if (StretchDirection == StretchDirection.DownOnly)
            {
                scaleX = Math.Min(1, scaleX);
                scaleY = Math.Min(1, scaleY);
            }

            var width = source.Width * scaleX;
            var height = source.Height * scaleY;
            drawingContext.DrawImage(source, new Rect((bounds.Width - width) / 2,
                (bounds.Height - height) / 2, width, height));
        }
        drawingContext.Pop();

        var outlineBounds = new Rect(0.5, 0.5, bounds.Width - 1, bounds.Height - 1);
        var outlineRadius = Math.Max(0, radius - 0.5);
        drawingContext.DrawRoundedRectangle(null, Outline, outlineBounds, outlineRadius, outlineRadius);
    }
}
