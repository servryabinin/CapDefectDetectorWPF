using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Inspection.Wpf.Controls;

public sealed class NumericInput : TextBox
{
    public static readonly RoutedCommand Increase = new(nameof(Increase), typeof(NumericInput));
    public static readonly RoutedCommand Decrease = new(nameof(Decrease), typeof(NumericInput));

    public static readonly DependencyProperty MinimumProperty = DependencyProperty.Register(
        nameof(Minimum), typeof(decimal), typeof(NumericInput), new PropertyMetadata(0m));
    public static readonly DependencyProperty MaximumProperty = DependencyProperty.Register(
        nameof(Maximum), typeof(decimal), typeof(NumericInput), new PropertyMetadata(100m));
    public static readonly DependencyProperty IncrementProperty = DependencyProperty.Register(
        nameof(Increment), typeof(decimal), typeof(NumericInput), new PropertyMetadata(1m));
    public decimal Minimum { get => (decimal)GetValue(MinimumProperty); set => SetValue(MinimumProperty, value); }
    public decimal Maximum { get => (decimal)GetValue(MaximumProperty); set => SetValue(MaximumProperty, value); }
    public decimal Increment { get => (decimal)GetValue(IncrementProperty); set => SetValue(IncrementProperty, value); }
    public bool AllowAlternateDecimalSeparator { get; set; }

    public NumericInput()
    {
        CommandBindings.Add(new CommandBinding(Increase, (_, _) => Step(Increment)));
        CommandBindings.Add(new CommandBinding(Decrease, (_, _) => Step(-Increment)));
        InputBindings.Add(new KeyBinding(Increase, Key.Up, ModifierKeys.None));
        InputBindings.Add(new KeyBinding(Decrease, Key.Down, ModifierKeys.None));
    }

    public static void ValidateVisibleValues(DependencyObject root)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is NumericInput { IsVisible: true, IsEnabled: true } field)
            {
                field.GetBindingExpression(TextProperty)?.UpdateSource();
                if (Validation.GetHasError(field) ||
                    !field.TryRead(out var value) ||
                    value < field.Minimum || value > field.Maximum)
                    throw new FormatException($"Введите значение от {field.Minimum} до {field.Maximum}.");
            }
            else
                ValidateVisibleValues(child);
        }
    }

    internal static bool TryReadDecimal(string text, out decimal value) =>
        decimal.TryParse(text.Trim().Replace(',', '.'), NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign,
            CultureInfo.InvariantCulture, out value);

    private bool TryRead(out decimal value) => AllowAlternateDecimalSeparator
        ? TryReadDecimal(Text, out value)
        : decimal.TryParse(Text, NumberStyles.Number, CultureInfo.CurrentCulture, out value);

    private void Step(decimal amount)
    {
        var current = TryRead(out var value) ? value : Minimum;
        SetCurrentValue(TextProperty, Math.Clamp(current + amount, Minimum, Maximum).ToString(CultureInfo.CurrentCulture));
    }
}
