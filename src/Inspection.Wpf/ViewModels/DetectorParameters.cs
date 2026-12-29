using Inspection.Wpf.Settings;
using Inspection.Wpf.Vision;
using OpenCvSharp;
using static Inspection.Wpf.Vision.DetectorParameterLabels;

namespace Inspection.Wpf.ViewModels;

internal sealed record DetectorStep(DetectorStage Stage, string Header, params DetectorParameterRow[] Fields);

internal static class DetectorParameters
{
    // The table can switch profiles. Always resolve the current settings when reading or writing a value.
    public static DetectorStep[] Create(DefectType type, Func<DefectSettings> current, Action changed)
    {
        DetectorParameterRow Number<T>(string label, Func<T> get, Action<T> set,
            decimal min, decimal max, decimal step) where T : struct =>
            DetectorParameterRow.Number(label, get, set, min, max, step, changed);

        DetectorParameterRow Choice<T>(string label, Func<T> get, Action<T> set, T[]? choices = null,
            Func<bool>? enabled = null) where T : struct, Enum =>
            DetectorParameterRow.Choice(label, get, set,
                (choices ?? Enum.GetValues<T>()).Select(v => new DetectorParameterChoice(v, EnumHelper.Description(v))),
                changed, enabled);

        InclusionDefectSettings Inclusion() => current().Inclusion;
        PaintDefectSettings Paint() => current().Paint;
        ObloyDefectSettings Obloy() => current().Obloy;
        UnderfillDefectSettings Underfill() => current().Underfill;

        DetectorStep Correction()
        {
            var contrast = Choice(UnderfillContrast, () => Underfill().Contrast, v => Underfill().Contrast = v,
                enabled: () => Underfill().CapType == CapType.Colored);
            return new(DetectorStage.ColorCorrection, "Коррекция цвета",
                Number(UnderfillCorrectionIntensity, () => Underfill().CapsColor, v => Underfill().CapsColor = v, 1, 255, 1),
                Choice(UnderfillCapType, () => Underfill().CapType, v =>
                {
                    Underfill().CapType = v;
                    if (v != CapType.Colored) Underfill().Contrast = CapContrast.Unspecified;
                    contrast.RefreshValue();
                }),
                contrast);
        }

        DetectorStep[] steps = type switch
        {
            DefectType.Ovality =>
            [
                new(DetectorStage.Ovality, "Аппроксимация эллипсом",
                    Number(OvalityThreshold, () => current().Ovality.OvalityThreshold,
                        v => current().Ovality.OvalityThreshold = v, 0.1m, 1, 0.001m))
            ],
            DefectType.Inclusion =>
            [
                new(DetectorStage.Region, "Область поиска",
                    Number(InclusionRadiusCoefficient, () => Inclusion().CoefCapRadiusInclusion,
                        v => Inclusion().CoefCapRadiusInclusion = v, 0.1m, 0.99m, 0.01m)),
                new(DetectorStage.AdaptiveThreshold, "Адаптивная бинаризация",
                    Choice(InclusionAdaptiveType, () => Inclusion().AdaptiveType, v => Inclusion().AdaptiveType = v),
                    Choice(InclusionThresholdType, () => Inclusion().ThresholdType, v => Inclusion().ThresholdType = v,
                        [ThresholdTypes.Binary, ThresholdTypes.BinaryInv]),
                    Number(InclusionBlockSize, () => Inclusion().BlockSize, v => Inclusion().BlockSize = v, 3, 51, 2),
                    Number(InclusionOffsetC, () => Inclusion().C, v => Inclusion().C = v, -20, 20, 1)),
                new(DetectorStage.Morphology, "Морфология",
                    Choice(InclusionMorphType, () => Inclusion().MorphType, v => Inclusion().MorphType = v),
                    Number(InclusionKernelSize, () => Inclusion().KernelSize, v => Inclusion().KernelSize = v, 1, 15, 2),
                    Choice(InclusionMorphShape, () => Inclusion().MorphShape, v => Inclusion().MorphShape = v),
                    Number(InclusionMorphIterations, () => Inclusion().MorphIterations, v => Inclusion().MorphIterations = v, 1, 10, 1)),
                new(DetectorStage.Inclusions, "Отбор вкраплений",
                    Number(InclusionMinimumArea, () => Inclusion().MinAreaInclusion, v => Inclusion().MinAreaInclusion = v, 1, 10000, 1),
                    Number(InclusionMaximumArea, () => Inclusion().MaxAreaInclusion, v => Inclusion().MaxAreaInclusion = v, 1, 10000, 1),
                    Number(InclusionRoundness, () => Inclusion().InclusionThreshold, v => Inclusion().InclusionThreshold = v, 0.01m, 1, 0.01m))
            ],
            DefectType.Paint =>
            [
                new(DetectorStage.CapContour, "Контур крышки"),
                new(DetectorStage.WhiteMask, "Маска белого",
                    Number(PaintMinimumSaturation, () => Paint().SMin, v => Paint().SMin = v, 0.01m, 1, 0.01m),
                    Number(PaintMaximumSaturation, () => Paint().SMax, v => Paint().SMax = v, 0.01m, 1, 0.01m),
                    Number(PaintMinimumBrightness, () => Paint().VMin, v => Paint().VMin = v, 0.01m, 1, 0.01m),
                    Number(PaintMaximumBrightness, () => Paint().VMax, v => Paint().VMax = v, 0.01m, 1, 0.01m)),
                new(DetectorStage.PaintRegion, "Область поиска непрокраса"),
                new(DetectorStage.PaintContours, "Контуры непрокраса",
                    Number(PaintMinimumArea, () => Paint().MinAreaInpaintDefect, v => Paint().MinAreaInpaintDefect = v, 1, 10000, 1),
                    Number(PaintWhiteThreshold, () => Paint().MinInpaintWhiteThreshold, v => Paint().MinInpaintWhiteThreshold = v, 1, 255, 1))
            ],
            DefectType.Obloy =>
            [
                new(DetectorStage.CapContour, "Контур из рецепта"),
                new(DetectorStage.FlashRim, "Опорный эллипс",
                    Number(ObloyFitTolerance, () => Obloy().FitTolerance, v => Obloy().FitTolerance = v, 0.5m, 20, 0.5m)),
                new(DetectorStage.FlashBand, "Зона поиска облоя",
                    Number(ObloyInnerMargin, () => Obloy().InnerMargin, v => Obloy().InnerMargin = v, 0, 30, 1),
                    Number(ObloyContourOffset, () => Obloy().CapFlashOffset, v => Obloy().CapFlashOffset = v, 1, 100, 1),
                    Number(ObloyEdgeTolerance, () => Obloy().EdgeTolerance, v => Obloy().EdgeTolerance = v, 0, 20, 0.5m),
                    Number(ObloyConnectionGap, () => Obloy().ConnectionGap, v => Obloy().ConnectionGap = v, 0, 20, 0.5m)),
                new(DetectorStage.Silhouette, "Маска материала",
                    Number(ObloyBlurRadius, () => Obloy().BlurRadius, v => Obloy().BlurRadius = v, 0, 10, 1),
                    Number(ObloyThresholdPercent, () => Obloy().ThresholdPercent, v => Obloy().ThresholdPercent = v, 1, 100, 1),
                    Number(ObloyColorGain, () => Obloy().ColorGain, v => Obloy().ColorGain = v, 0, 5, 0.1m),
                    Number(ObloyGlintContrast, () => Obloy().GlintContrast, v => Obloy().GlintContrast = v, 1, 255, 1)),
                new(DetectorStage.FlashRegion, "Выступы за ободом",
                    Choice(ObloyMorphType, () => Obloy().MorphType, v => Obloy().MorphType = v),
                    Number(ObloyKernelSize, () => Obloy().KernelSize, v => Obloy().KernelSize = v, 1, 11, 2),
                    Choice(ObloyMorphShape, () => Obloy().MorphShape, v => Obloy().MorphShape = v),
                    Number(ObloyMorphIterations, () => Obloy().MorphIterations, v => Obloy().MorphIterations = v, 1, 50, 1)),
                new(DetectorStage.FlashContours, "Отбор участков облоя",
                    Number(ObloyNoiseThreshold, () => Obloy().NoiseContourArea, v => Obloy().NoiseContourArea = v, 1, 1000, 1),
                    Number(ObloyMinimumArea, () => Obloy().MinAreaObloy, v => Obloy().MinAreaObloy = v, 1, 10000, 1),
                    Number(ObloyMinimumHeight, () => Obloy().MinHeight, v => Obloy().MinHeight = v, 0, 120, 0.5m),
                    Number(ObloyMinimumArc, () => Obloy().MinArcLength, v => Obloy().MinArcLength = v, 0, 1000, 1))
            ],
            DefectType.Underfill =>
            [
                Correction(),
                new(DetectorStage.CrownMask, "Маска коронки",
                    Number(UnderfillCrownRadiusPart, () => Underfill().CoefCapRadiusUnderFill, v => Underfill().CoefCapRadiusUnderFill = v, 0.001m, 1, 0.01m)),
                new(DetectorStage.Stripe, "Развёртка",
                    Number(UnderfillCrownHeightCoefficient, () => Underfill().RectHeightCoef, v => Underfill().RectHeightCoef = v, 0, 1, 0.01m),
                    Number(UnderfillInnerOffset, () => Underfill().InnerOffset, v => Underfill().InnerOffset = v, 0, 30, 1),
                    Number(UnderfillCrownWidth, () => Underfill().UnderfillRectWidth, v => Underfill().UnderfillRectWidth = v, 64, 1024, 32)),
                new(DetectorStage.Signal, "Сигнал коронки",
                    Number(UnderfillCorrugationsCount, () => Underfill().CorrugationsCountForUnderFill,
                        v => Underfill().CorrugationsCountForUnderFill = v, 1, 20, 1))
            ],
            _ => throw new ArgumentOutOfRangeException(nameof(type))
        };

        return [new(DetectorStage.Original, "Исходное изображение"), .. steps, new(DetectorStage.Result, "Результат проверки")];
    }
}
