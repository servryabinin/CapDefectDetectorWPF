using System.ComponentModel;
using System.Reflection;

namespace Inspection.Wpf.Settings;

internal static class EnumHelper
{
    public static string Description<T>(T value) where T : struct, Enum =>
        typeof(T).GetField(value.ToString())?.GetCustomAttribute<DescriptionAttribute>()?.Description
        ?? value.ToString();

    public static T FromDescription<T>(string description) where T : struct, Enum
    {
        foreach (T value in Enum.GetValues<T>())
            if (string.Equals(Description(value), description, StringComparison.OrdinalIgnoreCase))
                return value;
        throw new ArgumentException($"Неизвестное значение {typeof(T).Name}: {description}.", nameof(description));
    }

    public static IReadOnlyList<(T Value, string Label)> Values<T>() where T : struct, Enum =>
        Enum.GetValues<T>().Select(value => (value, Description(value))).ToArray();
}
