using System.ComponentModel;
using System.Reflection;

namespace Inspection.Wpf.Vision;

public static class DetectorParameterLabels
{
    public enum OvalityParameter
    {
        [Description("Коэффициент овальности")] Threshold
    }

    public enum InclusionParameter
    {
        [Description("Коэффициент от радиуса крышки")] RadiusCoefficient,
        [Description("Тип адаптивного алгоритма")] AdaptiveType,
        [Description("Тип бинаризации")] ThresholdType,
        [Description("Размер окна")] BlockSize,
        [Description("Сдвиг фильтра C")] OffsetC,
        [Description("Тип морфологии")] MorphType,
        [Description("Размер ядра")] KernelSize,
        [Description("Форма ядра")] MorphShape,
        [Description("Количество итераций")] MorphIterations,
        [Description("Минимальная площадь вкрапления")] MinimumArea,
        [Description("Максимальная площадь вкрапления")] MaximumArea,
        [Description("Коэффициент округлости вкраплений")] Roundness
    }

    public enum PaintParameter
    {
        [Description("Минимальная насыщенность S-канала")] MinimumSaturation,
        [Description("Максимальная насыщенность S-канала")] MaximumSaturation,
        [Description("Минимальная яркость V-канала")] MinimumBrightness,
        [Description("Максимальная яркость V-канала")] MaximumBrightness,
        [Description("Минимальная площадь непрокраса")] MinimumArea,
        [Description("Близость к белому (от 1 до 255)")] WhiteThreshold
    }

    public enum ObloyParameter
    {
        [Description("Допуск подгонки по контуру, пикс.")] FitTolerance,
        [Description("Захват внутрь, пикс.")] InnerMargin,
        [Description("Ширина поиска снаружи, пикс.")] ContourOffset,
        [Description("Допуск края, пикс.")] EdgeTolerance,
        [Description("Разрыв у обода, пикс.")] ConnectionGap,
        [Description("Радиус сглаживания, пикс.")] BlurRadius,
        [Description("Порог контраста, %")] ThresholdPercent,
        [Description("Усиление цвета, ×")] ColorGain,
        [Description("Контраст бликов")] GlintContrast,
        [Description("Фильтр шума, пикс.²")] NoiseThreshold,
        [Description("Тип морфологии")] MorphType,
        [Description("Размер ядра")] KernelSize,
        [Description("Форма ядра")] MorphShape,
        [Description("Количество итераций")] MorphIterations,
        [Description("Мин. площадь облоя, пикс.²")] MinimumArea,
        [Description("Мин. высота от обода, пикс.")] MinimumHeight,
        [Description("Мин. длина по дуге, пикс.")] MinimumArc
    }

    public enum UnderfillParameter
    {
        [Description("Интенсивность коррекции")] CorrectionIntensity,
        [Description("Тип крышки")] CapType,
        [Description("Контрастность")] Contrast,
        [Description("Часть радиуса для обрезки коронки")] CrownRadiusPart,
        [Description("Внутренний отступ")] InnerOffset,
        [Description("Коэффициент высоты коронки")] CrownHeightCoefficient,
        [Description("Ширина вырезанной коронки")] CrownWidth,
        [Description("Количество зубцов на коронке")] CorrugationsCount
    }

    public static string OvalityThreshold => Description(OvalityParameter.Threshold);
    public static string InclusionRadiusCoefficient => Description(InclusionParameter.RadiusCoefficient);
    public static string InclusionAdaptiveType => Description(InclusionParameter.AdaptiveType);
    public static string InclusionThresholdType => Description(InclusionParameter.ThresholdType);
    public static string InclusionBlockSize => Description(InclusionParameter.BlockSize);
    public static string InclusionOffsetC => Description(InclusionParameter.OffsetC);
    public static string InclusionMorphType => Description(InclusionParameter.MorphType);
    public static string InclusionKernelSize => Description(InclusionParameter.KernelSize);
    public static string InclusionMorphShape => Description(InclusionParameter.MorphShape);
    public static string InclusionMorphIterations => Description(InclusionParameter.MorphIterations);
    public static string InclusionMinimumArea => Description(InclusionParameter.MinimumArea);
    public static string InclusionMaximumArea => Description(InclusionParameter.MaximumArea);
    public static string InclusionRoundness => Description(InclusionParameter.Roundness);
    public static string PaintMinimumSaturation => Description(PaintParameter.MinimumSaturation);
    public static string PaintMaximumSaturation => Description(PaintParameter.MaximumSaturation);
    public static string PaintMinimumBrightness => Description(PaintParameter.MinimumBrightness);
    public static string PaintMaximumBrightness => Description(PaintParameter.MaximumBrightness);
    public static string PaintMinimumArea => Description(PaintParameter.MinimumArea);
    public static string PaintWhiteThreshold => Description(PaintParameter.WhiteThreshold);
    public static string ObloyFitTolerance => Description(ObloyParameter.FitTolerance);
    public static string ObloyInnerMargin => Description(ObloyParameter.InnerMargin);
    public static string ObloyContourOffset => Description(ObloyParameter.ContourOffset);
    public static string ObloyEdgeTolerance => Description(ObloyParameter.EdgeTolerance);
    public static string ObloyConnectionGap => Description(ObloyParameter.ConnectionGap);
    public static string ObloyBlurRadius => Description(ObloyParameter.BlurRadius);
    public static string ObloyThresholdPercent => Description(ObloyParameter.ThresholdPercent);
    public static string ObloyColorGain => Description(ObloyParameter.ColorGain);
    public static string ObloyGlintContrast => Description(ObloyParameter.GlintContrast);
    public static string ObloyNoiseThreshold => Description(ObloyParameter.NoiseThreshold);
    public static string ObloyMorphType => Description(ObloyParameter.MorphType);
    public static string ObloyKernelSize => Description(ObloyParameter.KernelSize);
    public static string ObloyMorphShape => Description(ObloyParameter.MorphShape);
    public static string ObloyMorphIterations => Description(ObloyParameter.MorphIterations);
    public static string ObloyMinimumArea => Description(ObloyParameter.MinimumArea);
    public static string ObloyMinimumHeight => Description(ObloyParameter.MinimumHeight);
    public static string ObloyMinimumArc => Description(ObloyParameter.MinimumArc);
    public static string UnderfillCorrectionIntensity => Description(UnderfillParameter.CorrectionIntensity);
    public static string UnderfillCapType => Description(UnderfillParameter.CapType);
    public static string UnderfillContrast => Description(UnderfillParameter.Contrast);
    public static string UnderfillCrownRadiusPart => Description(UnderfillParameter.CrownRadiusPart);
    public static string UnderfillInnerOffset => Description(UnderfillParameter.InnerOffset);
    public static string UnderfillCrownHeightCoefficient => Description(UnderfillParameter.CrownHeightCoefficient);
    public static string UnderfillCrownWidth => Description(UnderfillParameter.CrownWidth);
    public static string UnderfillCorrugationsCount => Description(UnderfillParameter.CorrugationsCount);

    private static string Description<T>(T value) where T : struct, Enum =>
        typeof(T).GetField(value.ToString())?.GetCustomAttribute<DescriptionAttribute>()?.Description
        ?? value.ToString();
}
