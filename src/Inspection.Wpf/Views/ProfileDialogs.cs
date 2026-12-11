using System.Windows;
using Inspection.Wpf.Settings;

namespace Inspection.Wpf;

internal static class ProfileDialogs
{
    public static bool Save<T>(Profiles<T> profiles, string name, T profile, string category) where T : class
    {
        bool overwrite = profiles.Exists(name);
        if (overwrite && MessageBox.Show($"Настройки {category} «{name}» уже есть. Переписать настройки?",
                "Сохранение настроек", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            return false;

        profiles.Write(name, profile, overwrite);
        return true;
    }

    public static void Saved(string category, string? warning = null) =>
        MessageBox.Show($"Настройки {category} сохранены." + (warning is null ? "" : Environment.NewLine + warning),
            "Сохранение настроек", MessageBoxButton.OK, warning is null ? MessageBoxImage.Information : MessageBoxImage.Warning);
}
