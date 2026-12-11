using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Inspection.Wpf.Vision;

namespace Inspection.Wpf.Settings;

internal static class JsonSettings
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static T? Read<T>(string path) => JsonSerializer.Deserialize<T>(File.ReadAllText(path), Options);

    public static T Clone<T>(T value) => JsonSerializer.Deserialize<T>(
        JsonSerializer.SerializeToUtf8Bytes(value, Options), Options)!;

    public static void Write<T>(string path, T value, bool overwrite = true)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(value, Options));
            File.Move(temporary, path, overwrite);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    public static CapRecipe ReadRecipe(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var root = document.RootElement;
        var recipe = root.Deserialize<CapRecipe>(Options) ?? throw new JsonException("Рецепт пуст.");
        if (!root.EnumerateObject().Any(p => p.Name.Equals(nameof(CapRecipe.CapType), StringComparison.OrdinalIgnoreCase)))
        {
            bool Flag(string name, bool fallback = false)
            {
                foreach (var property in root.EnumerateObject())
                    if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                        return property.Value.ValueKind == JsonValueKind.True;
                return fallback;
            }

            recipe.CapType = Flag("IsBlackOrBrown") ? CapType.Dark :
                Flag("IsColored", true) ? CapType.Colored : CapType.Colorless;
            recipe.Contrast = recipe.CapType == CapType.Colored
                ? Flag("IsGreen") ? CapContrast.High : Flag("IsYellow") ? CapContrast.Low : CapContrast.Unspecified
                : CapContrast.Unspecified;
        }

        if (recipe.CapType != CapType.Colored)
            recipe.Contrast = CapContrast.Unspecified;
        return recipe;
    }
}

internal sealed class Profiles<T>(string directory, Func<string, T?> read) where T : class
{
    public string DirectoryPath { get; } = directory;

    public IReadOnlyList<string> Names() => Directory.Exists(DirectoryPath)
        ? Directory.EnumerateFiles(DirectoryPath, "*.json").Select(Path.GetFileNameWithoutExtension)
            .OfType<string>().Order(StringComparer.CurrentCultureIgnoreCase).ToArray()
        : [];

    public T Read(string name) => read(FilePath(name)) ?? throw new InvalidDataException("Файл настроек пуст.");

    public bool Exists(string name) => File.Exists(FilePath(name));

    public void Write(string name, T profile, bool overwrite = false) =>
        JsonSettings.Write(FilePath(name), profile, overwrite);

    private string FilePath(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            name is "." or ".." || name.EndsWith('.'))
            throw new ArgumentException("Введите допустимое имя файла настроек.");
        return Path.Combine(DirectoryPath, name + ".json");
    }
}
