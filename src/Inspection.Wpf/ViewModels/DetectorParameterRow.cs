using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows.Input;

namespace Inspection.Wpf.ViewModels;

internal sealed class DetectorParameterRow : INotifyPropertyChanged
{
    private readonly Func<object?>? getValue;
    private readonly Action<object?>? setValue;
    private readonly Action? changed;
    private string? numericText;
    private object? selectedValue;
    private bool booleanValue;

    private DetectorParameterRow(string name, bool isCategory, Func<object?>? getValue,
        Action<object?>? setValue, Action? changed, bool isNumeric, bool isChoice, bool isBoolean,
        decimal minimum, decimal maximum, decimal increment, IReadOnlyList<DetectorParameterChoice> choices,
        ICommand? editCommand)
    {
        Name = name;
        IsCategory = isCategory;
        this.getValue = getValue;
        this.setValue = setValue;
        this.changed = changed;
        IsNumeric = isNumeric;
        IsChoice = isChoice;
        IsBoolean = isBoolean;
        Minimum = minimum;
        Maximum = maximum;
        Increment = increment;
        Choices = choices;
        EditCommand = editCommand;
        RefreshValue();
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public string Name { get; }
    public bool IsCategory { get; }
    public bool IsNumeric { get; }
    public bool IsChoice { get; }
    public bool IsBoolean { get; }
    public decimal Minimum { get; }
    public decimal Maximum { get; }
    public decimal Increment { get; }
    public IReadOnlyList<DetectorParameterChoice> Choices { get; }
    public ICommand? EditCommand { get; }

    public string NumericText
    {
        get => numericText ?? "";
        set
        {
            if (!IsNumeric || string.Equals(numericText, value, StringComparison.Ordinal))
                return;
            numericText = value;
            if (TryConvertNumber(value, getValue!(), out var converted))
            {
                setValue!(converted);
                changed?.Invoke();
            }
            OnPropertyChanged();
        }
    }

    public object? SelectedValue
    {
        get => selectedValue;
        set
        {
            if (!IsChoice || Equals(selectedValue, value))
                return;
            selectedValue = value;
            setValue!(value);
            changed?.Invoke();
            OnPropertyChanged();
        }
    }

    public bool BooleanValue
    {
        get => booleanValue;
        set
        {
            if (!IsBoolean || booleanValue == value)
                return;
            booleanValue = value;
            setValue!(value);
            changed?.Invoke();
            OnPropertyChanged();
        }
    }

    public void RefreshValue()
    {
        if (IsNumeric)
            numericText = Convert.ToString(getValue!(), CultureInfo.CurrentCulture) ?? "";
        else if (IsChoice)
            selectedValue = getValue!();
        else if (IsBoolean)
            booleanValue = (bool)getValue!()!;
        OnPropertyChanged(nameof(NumericText));
        OnPropertyChanged(nameof(SelectedValue));
        OnPropertyChanged(nameof(BooleanValue));
    }

    public static DetectorParameterRow Category(string name, ICommand command) =>
        new(name, true, null, null, null, false, false, false, 0, 0, 0, [], command);

    public static DetectorParameterRow Number<T>(string name, Func<T> get, Action<T> set,
        decimal minimum, decimal maximum, decimal increment, Action changed) where T : struct =>
        new(name, false, () => get(), value => set((T)value!), changed, true, false, false,
            minimum, maximum, increment, [], null);

    public static DetectorParameterRow Boolean(string name, Func<bool> get, Action<bool> set, Action changed) =>
        new(name, false, () => get(), value => set((bool)value!), changed, false, false, true,
            0, 0, 0, [], null);

    public static DetectorParameterRow Choice<T>(string name, Func<T> get, Action<T> set,
        IEnumerable<DetectorParameterChoice> choices, Action changed) where T : struct, Enum =>
        new(name, false, () => get(), value => set((T)value!), changed, false, true, false,
            0, 0, 0, choices.ToArray(), null);

    private static bool TryConvertNumber(string text, object? current, out object? converted)
    {
        converted = null;
        var type = current?.GetType();
        if (type == typeof(double) && double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out var dbl))
            converted = dbl;
        else if (type == typeof(int) && int.TryParse(text, NumberStyles.Integer, CultureInfo.CurrentCulture, out var integer))
            converted = integer;
        else if (type == typeof(byte) && byte.TryParse(text, NumberStyles.Integer, CultureInfo.CurrentCulture, out var octet))
            converted = octet;
        return converted is not null;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

internal sealed record DetectorParameterChoice(object Value, string Label);
