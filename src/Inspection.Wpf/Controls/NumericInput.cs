using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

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

    private void Step(decimal amount)
    {
        var current = decimal.TryParse(Text, NumberStyles.Number, CultureInfo.CurrentCulture, out var value)
            ? value
            : Minimum;
        SetCurrentValue(TextProperty, Math.Clamp(current + amount, Minimum, Maximum).ToString(CultureInfo.CurrentCulture));
    }
}
