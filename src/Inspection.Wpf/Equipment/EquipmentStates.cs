using System.ComponentModel;

namespace Inspection.Wpf.Equipment;

internal enum ProcessingState
{
    [Description("Не включено")] Off,
    [Description("Захват изображения")] Capture,
    [Description("Анализ")] Analysis
}

internal enum ConnectionState
{
    [Description("Подключено")] Connected,
    [Description("Не подключено")] Disconnected
}

internal enum LineEquipmentState
{
    [Description("Нет данных")] Unknown,
    [Description("Исправен")] Healthy,
    [Description("Неисправен")] Fault
}
