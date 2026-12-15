using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Globalization;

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
            var bounds = Bounds(child, scaleX, scaleY);
            if (child is Control control && GetDesignFontSize(control) is > 0 and var fontSize && fontScale > 0)
            {
                var fittedSize = FitFont(control, fontSize * fontScale, bounds.Size);
                control.SetCurrentValue(Control.FontSizeProperty, fittedSize);
            }
            child.Measure(bounds.Size);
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

    private static double FitFont(Control control, double size, Size bounds)
    {
        // The original panels have fixed rectangles. Keep text within those rectangles
        // when the window is reduced or a field is unusually narrow.
        if (control is GroupBox || bounds.Width <= 0 || bounds.Height <= 0)
            return size;

        var (text, wrap) = control switch
        {
            Label { Content: TextBlock block } => (block.Text, block.TextWrapping != TextWrapping.NoWrap),
            ContentControl { Content: string value } => (value, control is Button),
            TextBox box => (box.Text, false),
            _ => (string.Empty, false)
        };
        var width = Math.Max(1, bounds.Width - (control is CheckBox ? 20 : 4));
        var height = Math.Max(1, bounds.Height - (control is TextBox or Button or ComboBox ? 4 : 0));
        var typeface = new Typeface(control.FontFamily, control.FontStyle, control.FontWeight, control.FontStretch);
        var dpi = VisualTreeHelper.GetDpi(control).PixelsPerDip;
        var minimum = Math.Min(size, 8);
        while (size > minimum)
        {
            var measured = new FormattedText(string.IsNullOrEmpty(text) ? "Аг" : text,
                CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, typeface, size, Brushes.Black, dpi);
            if (wrap)
                measured.MaxTextWidth = width;
            if (measured.Height <= height && (wrap || measured.WidthIncludingTrailingWhitespace <= width))
                break;
            size = Math.Max(minimum, size - 0.5);
        }
        return size;
    }

    private static Rect Bounds(UIElement child, double scaleX, double scaleY)
    {
        var element = GetDesignSize(child);
        double x = Canvas.GetLeft(child);
        double y = Canvas.GetTop(child);
        return new Rect(double.IsNaN(x) ? 0 : x * scaleX, double.IsNaN(y) ? 0 : y * scaleY,
            element.Width * scaleX, element.Height * scaleY);
    }
}
