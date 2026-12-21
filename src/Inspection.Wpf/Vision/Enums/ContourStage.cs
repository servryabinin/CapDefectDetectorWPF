using System.ComponentModel;

namespace Inspection.Wpf.Vision;

public enum ContourStage
{
    [Description("Оригинал")] Original,
    [Description("Насыщенность")] Saturation,
    [Description("Цвет")] Color,
    [Description("Окно")] Window,
    [Description("Бинаризация")] Binary,
    [Description("Дилатация")] Dilation,
    [Description("Эрозия и сглаживание")] Morphology,
    [Description("Контур крышки")] Corrected
}
