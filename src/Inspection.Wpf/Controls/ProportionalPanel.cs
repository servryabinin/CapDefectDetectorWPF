using System.Windows;
using System.Windows.Controls;

namespace Inspection.Wpf.Controls;

/// <summary>Reflows the original control rectangles. Text shrinks on smaller windows; images retain their own sizing mode.</summary>
public sealed class ProportionalPanel : Panel
{
    public static readonly DependencyProperty DesignSizeProperty = DependencyProperty.RegisterAttached(
        "DesignSize", typeof(Size), typeof(ProportionalPanel),
        new FrameworkPropertyMetadata(new Size(0, 0), FrameworkPropertyMetadataOptions.AffectsParentMeasure));

    public static void SetDesignSize(DependencyObject element, Size value) =>
        element.SetValue(DesignSizeProperty, value);

    public static Size GetDesignSize(DependencyObject element) =>
        (Size)element.GetValue(DesignSizeProperty);

    public static readonly DependencyProperty DesignFontSizeProperty = DependencyProperty.RegisterAttached(
        "DesignFontSize", typeof(double), typeof(ProportionalPanel),
        new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsParentMeasure));

    public static void SetDesignFontSize(DependencyObject element, double value) =>
        element.SetValue(DesignFontSizeProperty, value);

    public static double GetDesignFontSize(DependencyObject element) =>
        (double)element.GetValue(DesignFontSizeProperty);

    protected override Size MeasureOverride(Size availableSize)
    {
        var baseline = GetDesignSize(this);
        var size = new Size(double.IsFinite(availableSize.Width) ? availableSize.Width : baseline.Width,
            double.IsFinite(availableSize.Height) ? availableSize.Height : baseline.Height);

        var (scaleX, scaleY) = Scale(baseline, size);
        double fontScale = Math.Min(1, Math.Min(scaleX, scaleY));
        foreach (UIElement child in InternalChildren)
        {
            if (child is Control control && GetDesignFontSize(control) is > 0 and var fontSize && fontScale > 0)
                control.SetCurrentValue(Control.FontSizeProperty, fontSize * fontScale);
            child.Measure(Bounds(child, scaleX, scaleY).Size);
        }

        return new Size(0, 0);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var baseline = GetDesignSize(this);
        var (scaleX, scaleY) = Scale(baseline, finalSize);
        foreach (UIElement child in InternalChildren)
            child.Arrange(Bounds(child, scaleX, scaleY));

        return finalSize;
    }

    private static (double X, double Y) Scale(Size baseline, Size size) =>
        (baseline.Width > 0 ? size.Width / baseline.Width : 1,
         baseline.Height > 0 ? size.Height / baseline.Height : 1);

    private static Rect Bounds(UIElement child, double scaleX, double scaleY)
    {
        var element = GetDesignSize(child);
        double x = Canvas.GetLeft(child);
        double y = Canvas.GetTop(child);
        if (child is ComboBox && element.Height is > 0 and < 26)
        {
            double extra = 26 - element.Height;
            y = (double.IsNaN(y) ? 0 : y) - extra / 2;
            element.Height = 26;
        }
        // Give enlarged text a little more vertical space in the original compact layouts.
        if (GetDesignFontSize(child) is >= 12.5 and < 16)
        {
            double extra = child is Label && element.Height <= 26 ? 6
                : child is TextBox && element.Height < 18 ? 4 : 0;
            if (extra > 0)
            {
                y = (double.IsNaN(y) ? 0 : y) - extra / 2;
                element.Height += extra;
            }
        }
        return new Rect(double.IsNaN(x) ? 0 : x * scaleX, double.IsNaN(y) ? 0 : y * scaleY,
            element.Width * scaleX, element.Height * scaleY);
    }
}
