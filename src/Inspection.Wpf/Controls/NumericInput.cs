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

    public decimal Minimum { get; set; }
    public decimal Maximum { get; set; } = 100;
    public decimal Increment { get; set; } = 1;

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
                    !decimal.TryParse(field.Text, NumberStyles.Number, CultureInfo.CurrentCulture, out var value) ||
                    value < field.Minimum || value > field.Maximum)
                    throw new FormatException($"Введите значение от {field.Minimum} до {field.Maximum}.");
            }
            else
                ValidateVisibleValues(child);
        }
    }

    private void Step(decimal amount)
    {
        var current = decimal.TryParse(Text, NumberStyles.Number, CultureInfo.CurrentCulture, out var value)
            ? value
            : Minimum;
        SetCurrentValue(TextProperty, Math.Clamp(current + amount, Minimum, Maximum).ToString(CultureInfo.CurrentCulture));
    }
}
