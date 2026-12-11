using System.ComponentModel;
using System.Runtime.CompilerServices;
using Inspection.Camera;

namespace Inspection.Wpf.Equipment;

internal sealed class CameraParameterRow : INotifyPropertyChanged
{
    private string value;

    public CameraParameterRow(CameraParameterInfo parameter, string? savedValue = null)
    {
        Name = parameter.Name;
        DisplayName = parameter.DisplayName;
        IndentedDisplayName = string.Concat(Enumerable.Repeat("\u00A0", Math.Clamp(parameter.Depth, 0, 12) * 4)) + parameter.DisplayName;
        Type = parameter.Type;
        Access = parameter.Access;
        value = savedValue ?? parameter.Value;
        EnumValues = parameter.EnumValues;
        Minimum = parameter.Minimum;
        Maximum = parameter.Maximum;
        Increment = parameter.Increment;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public string Name { get; }
    public string DisplayName { get; }
    public string IndentedDisplayName { get; }
    public string Type { get; }
    public string Access { get; }
    public string[] EnumValues { get; }
    public double Minimum { get; }
    public double Maximum { get; }
    public double Increment { get; }
    public bool IsWritable => Access == "RW" && !IsUserSetControl;
    public bool IsCategory => Type == "ICategory";
    public bool IsUserSetControl => Name.Equals("UserSetSelector", StringComparison.OrdinalIgnoreCase)
        || Name.Equals("UserSetDefault", StringComparison.OrdinalIgnoreCase)
        || Name.Equals("UserSetDefaultSelector", StringComparison.OrdinalIgnoreCase);
    public bool IsNumber => Type is "IInteger" or "IFloat";
    public bool IsBoolean => Type == "IBoolean";
    public bool IsEnumeration => Type == "IEnumeration";
    public bool IsString => Type == "IString";
    public string Value
    {
        get => value;
        set
        {
            if (this.value == value)
                return;
            this.value = value;
            Changed();
            Changed(nameof(BooleanValue));
            Changed(nameof(DecimalMinimum));
            Changed(nameof(DecimalMaximum));
            Changed(nameof(DecimalIncrement));
        }
    }
    public bool BooleanValue
    {
        get => bool.TryParse(Value, out bool parsed) && parsed;
        set => Value = value ? "true" : "false";
    }
    public decimal DecimalMinimum => ToDecimal(Minimum, 0);
    public decimal DecimalMaximum => ToDecimal(Maximum, decimal.MaxValue);
    public decimal DecimalIncrement => Math.Max(ToDecimal(Increment, 1), 0.000001m);

    private static decimal ToDecimal(double value, decimal fallback)
    {
        try { return (decimal)value; }
        catch (OverflowException) { return fallback; }
    }

    private void Changed([CallerMemberName] string? property = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
}
