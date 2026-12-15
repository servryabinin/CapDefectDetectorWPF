using System.ComponentModel;

namespace Inspection.Wpf.Vision;

public enum ContourStage
{
    [Description("Оригинал")] Original,
    [Description("Насыщенность")] Saturation,
    [Description("Цвет")] Color,
    [Description("Окно")] Window,
    [Description("Морфология")] Morphology,
    [Description("Медианный фильтр")] Median,
    [Description("Canny")] Canny,
    [Description("Скорректированный")] Corrected
}
