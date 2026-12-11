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

    public void Initialize(bool migrate)
    {
        foreach (var folder in new[] { RecipeFolder, DetectorsFolder, CameraFolder, ModuleFolder })
            Directory.CreateDirectory(Path.Combine(SettingsFolder, folder));
        Directory.CreateDirectory(ImagesFolder);
        if (migrate)
            MigrateSettings();

        JsonSettings.NormalizeUnicodeEscapes(SettingsPath);
        foreach (var folder in new[] { RecipeFolder, DetectorsFolder, CameraFolder, ModuleFolder })
            foreach (string file in Directory.EnumerateFiles(Path.Combine(SettingsFolder, folder), "*.json"))
                JsonSettings.NormalizeUnicodeEscapes(file);
    }

    private void MigrateSettings()
    {
        if (File.Exists(SettingsPath))
            return;

        string old = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CapDefectDetectorWPF");
        foreach (var (source, target) in new[]
        {
            ("recipes", RecipeFolder), ("detectors", DetectorsFolder), ("cameras", CameraFolder), ("modules", ModuleFolder)
        })
        {
            string from = Path.Combine(old, source);
            if (!Directory.Exists(from))
                continue;
            foreach (string file in Directory.EnumerateFiles(from, "*.json"))
            {
                string to = Path.Combine(SettingsFolder, target, Path.GetFileName(file));
                if (!File.Exists(to))
                    File.Copy(file, to);
            }
        }

        string previous = Path.Combine(old, "local_config.json");
        if (!File.Exists(previous))
            previous = Path.Combine(old, "equipment.json");
        if (File.Exists(previous))
            File.Copy(previous, SettingsPath);
    }
}
