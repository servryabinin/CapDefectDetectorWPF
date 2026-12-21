using System.ComponentModel;
using System.Text.Json.Serialization;

namespace Inspection.Wpf.Vision;

public enum RecipeAlgorithm
{
    [Description("Крышка бесцветная/цветная")] Color,
    [Description("Крышка черная")] Dark
}

public sealed record CapRecipe
{
    public string Name { get; set; } = "";
    // Сохраняем совместимость с профилями и черновиками, где есть только CapType.
    // При переключении на чёрную крышку подтип цветной ветки не теряется.
    [JsonIgnore]
    public RecipeAlgorithm Algorithm { get; set; }
    public CapType CapType
    {
        get => Algorithm == RecipeAlgorithm.Dark ? CapType.Dark : ColorType;
        set
        {
            Algorithm = value == CapType.Dark ? RecipeAlgorithm.Dark : RecipeAlgorithm.Color;
            if (Algorithm == RecipeAlgorithm.Color)
                ColorType = value == CapType.Colored ? CapType.Colored : CapType.Colorless;
        }
    }
    public CapType ColorType { get; set; } = CapType.Colorless;
    public CapContrast Contrast { get; set; }
    public byte CapsColor { get; set; } = 128;
    public int Window { get; set; } = 5;
    public int MorphSize { get; set; } = 3;
    public int MorphSize2 { get; set; } = 3;
    public int CameraSaturation { get; set; } = 128;
    public float ContourCorrectionColor { get; set; } = 1.15f;
    public DarkContourSettings Dark { get; set; } = new();
}
