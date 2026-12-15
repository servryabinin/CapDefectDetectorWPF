using System.ComponentModel;

namespace Inspection.Wpf.Vision;

public enum CapType
{
    [Description("Не указано")] Unspecified,
    [Description("Крышка черная/коричневая")] Dark,
    [Description("Крышка бесцветная (белая, серая и т.д.)")] Colorless,
    [Description("Крышка цветная")] Colored
}
