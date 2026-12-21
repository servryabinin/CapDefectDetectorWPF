using System.ComponentModel;

namespace Inspection.Wpf.Vision;

public enum DefectType
{
    [Description("Овальность")] Ovality,
    [Description("Вкрапления")] Inclusion,
    [Description("Непрокрас")] Paint,
    [Description("Облой")] Obloy,
    [Description("Недолив")] Underfill,
    // Причина NG до запуска детекторов. Отдельной настройки включения нет.
    [Description("Контур не найден")] ContourNotFound
}
