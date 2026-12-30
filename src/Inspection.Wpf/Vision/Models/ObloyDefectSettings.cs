using System.ComponentModel;
using System.Text.Json.Serialization;

namespace Inspection.Wpf.Vision;

public enum ObloyMode
{
    [Description("По рецепту")] Recipe,
    [Description("Тёмные участки")] Dark,
    [Description("Светлые участки")] Light,
    [Description("Цветные участки")] Color
}

public class ObloyDefectSettings
{
    // Общие границы полей редактора и проверки файла профиля.
    public const int MaxRimOffset = 20;
    public const int MaxSearchWidth = 100;
    public const int MaxBlurRadius = 10;
    public const int MaxAreaSetting = 10000;

    // Сохраняем имена существующих настроек в файлах профилей.
    [JsonPropertyName("EdgeTolerance")]
    public double RimOffset { get; set; } = 3;

    [JsonPropertyName("CapFlashOffset")]
    public double SearchWidth { get; set; } = 40;

    public int BlurRadius { get; set; } = 2;
    public ObloyMode Mode { get; set; } = ObloyMode.Recipe;
    public int DarkThreshold { get; set; } = 10;
    public int LightThreshold { get; set; } = 150;
    public int ColorThreshold { get; set; } = 140;
    public double MinAreaObloy { get; set; } = 150;

    public ObloyMode ResolveMode(CapType type) => Mode != ObloyMode.Recipe ? Mode : type switch
    {
        CapType.Dark => ObloyMode.Dark,
        CapType.Colored => ObloyMode.Color,
        _ => ObloyMode.Light
    };

    public int GetThreshold(CapType type) => ResolveMode(type) switch
    {
        ObloyMode.Dark => DarkThreshold,
        ObloyMode.Color => ColorThreshold,
        _ => LightThreshold
    };

    public void SetThreshold(CapType type, int value)
    {
        switch (ResolveMode(type))
        {
            case ObloyMode.Dark: DarkThreshold = value; break;
            case ObloyMode.Color: ColorThreshold = value; break;
            case ObloyMode.Light: LightThreshold = value; break;
        }
    }
}
