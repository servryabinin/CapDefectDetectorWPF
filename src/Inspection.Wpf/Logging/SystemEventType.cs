using System.ComponentModel;

namespace Inspection.Wpf.Logging;

internal enum SystemEventType
{
    [Description("Отладка")] Debug,
    [Description("Информация")] Information,
    [Description("Предупреждение")] Warning,
    [Description("Ошибка")] Error,
    [Description("Критическая ошибка")] Critical
}
