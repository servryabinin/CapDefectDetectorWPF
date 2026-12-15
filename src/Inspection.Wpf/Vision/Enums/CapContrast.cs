using System.ComponentModel;

namespace Inspection.Wpf.Vision;

public enum CapContrast
{
    [Description("Не указано")] Unspecified,
    [Description("Крышка слабоконтрастная (желтая, оранжевая, и т.д.)")] Low,
    [Description("Крышка сильноконтрастная (зеленая, синяя и т.д.)")] High
}
