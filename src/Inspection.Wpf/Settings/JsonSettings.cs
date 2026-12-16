using System.IO;
using System.Text.Json;
using System.Text.Encodings.Web;
using System.Text.Json.Serialization;
using System.Text;
using System.Diagnostics;
using Inspection.Wpf.Vision;
using Inspection.Wpf.Equipment;
using Inspection.Camera;

namespace Inspection.Wpf.Settings;

internal static class JsonSettings
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() }
    };

    public static T? Read<T>(string path) => JsonSerializer.Deserialize<T>(File.ReadAllText(path), Options);

    public static CameraProfileOptions? ReadCameraProfile(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        if (document.RootElement.TryGetProperty("Frame", out _))
        {
            var profile = document.RootElement.Deserialize<CameraProfileOptions>(Options);
            // Saturation is now managed through the live GenICam parameter table. Older profiles
            // stored hard-coded defaults that overwrote values configured directly in MVS.
            if (profile is null)
                return null;

            var parameters = profile.Parameters;
            if (parameters is not null)
            {
                string[] userSetControls = ["UserSetSelector", "UserSetDefault", "UserSetDefaultSelector"];
                if (parameters.Keys.Any(name => userSetControls.Contains(name, StringComparer.OrdinalIgnoreCase)))
                    parameters = parameters.Where(pair => !userSetControls.Contains(pair.Key, StringComparer.OrdinalIgnoreCase))
                        .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);

                string? saturationName = parameters.Keys.FirstOrDefault(name => name.Equals("Saturation", StringComparison.OrdinalIgnoreCase));
                string? enableName = parameters.Keys.FirstOrDefault(name => name.Equals("SaturationEnable", StringComparison.OrdinalIgnoreCase));
                bool removeSaturation = saturationName is not null
                    && long.TryParse(parameters[saturationName], out long saturation) && saturation == 128;
                bool removeEnable = enableName is not null
                    && string.Equals(parameters[enableName], "false", StringComparison.OrdinalIgnoreCase);
                if (removeSaturation || removeEnable)
                {
                    parameters = new Dictionary<string, string>(parameters, StringComparer.Ordinal);
                    if (removeSaturation)
                        parameters.Remove(saturationName!);
                    if (removeEnable)
                        parameters.Remove(enableName!);
                }
            }
            return profile with { Frame = profile.Frame with { Saturation = null }, Parameters = parameters };
        }
        var old = document.RootElement.Deserialize<CameraOptions>(Options);
        return old is null ? null : new CameraProfileOptions(old with { Saturation = null }, "", "169.254.205.254");
    }

    public static T Clone<T>(T value) => JsonSerializer.Deserialize<T>(
        JsonSerializer.SerializeToUtf8Bytes(value, Options), Options)!;

    public static bool AreEqual<T>(T left, T right) =>
        JsonSerializer.SerializeToUtf8Bytes(left, Options).AsSpan()
            .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(right, Options));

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

    public static void NormalizeUnicodeEscapes(string path)
    {
        string? temporary = null;
        try
        {
            if (!File.Exists(path))
                return;

            string source = File.ReadAllText(path);
            if (!source.Contains("\\u", StringComparison.OrdinalIgnoreCase))
                return;

            temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            using var document = JsonDocument.Parse(source);
            File.WriteAllText(temporary, JsonSerializer.Serialize(document.RootElement, Options), new UTF8Encoding(false));
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Trace.TraceWarning("Не удалось обновить JSON-кодировку {0}: {1}", path, ex.Message);
        }
        finally
        {
            try
            {
                if (temporary is not null && File.Exists(temporary))
                    File.Delete(temporary);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Trace.TraceWarning("Не удалось удалить временный JSON-файл {0}: {1}", temporary, ex.Message);
            }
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
    public const string DefaultName = "По умолчанию";
    public string DirectoryPath { get; } = directory;

    public IReadOnlyList<string> Names() => Directory.Exists(DirectoryPath)
        ? Directory.EnumerateFiles(DirectoryPath, "*.json").Select(Path.GetFileNameWithoutExtension)
            .OfType<string>().Order(StringComparer.CurrentCultureIgnoreCase).ToArray()
        : [];

    public T Read(string name) => read(FilePath(name)) ?? throw new InvalidDataException("Файл настроек пуст.");

    public bool Exists(string name) => File.Exists(FilePath(name));

    public string ResolveInitial(string? preferred, Func<string, T> createDefault)
    {
        var names = Names();
        if (preferred is not null && names.FirstOrDefault(name =>
                string.Equals(name, preferred, StringComparison.OrdinalIgnoreCase)) is { } selected)
            return selected;
        if (names.FirstOrDefault(name => string.Equals(name, DefaultName, StringComparison.OrdinalIgnoreCase)) is { } existing)
            return existing;
        if (names.Count > 0)
            return names[0];
        Write(DefaultName, createDefault(DefaultName));
        return DefaultName;
    }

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
