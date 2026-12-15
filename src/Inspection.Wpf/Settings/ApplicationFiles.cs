using System.IO;

namespace Inspection.Wpf.Settings;

internal sealed class ApplicationFiles(string settingsPath)
{
    public const string RecipeFolder = "RecipeSettings";
    public const string DetectorsFolder = "DetectorsSettings";
    public const string CameraFolder = "CameraSettings";
    public const string ModuleFolder = "ModuleSettings";
    public static string DefaultSettingsPath => Path.Combine(AppContext.BaseDirectory, "Settings", "local_settings.json");

    public string SettingsPath { get; } = Path.GetFullPath(settingsPath);
    public string SettingsFolder => Path.GetDirectoryName(SettingsPath)!;
    public string ImagesFolder => Path.Combine(Path.GetDirectoryName(SettingsFolder) ?? SettingsFolder, "SavedImages");

    public Profiles<T> Profiles<T>(string folder, Func<string, T?> read) where T : class =>
        new(Path.Combine(SettingsFolder, folder), read);

    public bool Initialize()
    {
        bool missing = false;
        foreach (var folder in new[] { RecipeFolder, DetectorsFolder, CameraFolder, ModuleFolder })
        {
            missing |= !Directory.Exists(Path.Combine(SettingsFolder, folder));
            Directory.CreateDirectory(Path.Combine(SettingsFolder, folder));
        }
        Directory.CreateDirectory(ImagesFolder);
        JsonSettings.NormalizeUnicodeEscapes(SettingsPath);
        foreach (var folder in new[] { RecipeFolder, DetectorsFolder, CameraFolder, ModuleFolder })
            foreach (string file in Directory.EnumerateFiles(Path.Combine(SettingsFolder, folder), "*.json"))
                JsonSettings.NormalizeUnicodeEscapes(file);
        return missing;
    }

}
