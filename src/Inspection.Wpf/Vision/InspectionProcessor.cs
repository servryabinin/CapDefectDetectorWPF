using OpenCvSharp;

namespace Inspection.Wpf.Vision;

internal static class InspectionProcessor
{
    public static bool PreviewContour(Mat image, CapRecipe recipe, Action<ContourStage, Mat> preview)
    {
        Validate(recipe);
        using var contours = new CapContourUtils(recipe);
        using var gray = image.CvtColor(ColorConversionCodes.BGR2GRAY);
        using var result = contours.GetCapContour(gray, image, preview);
        return result?.Contour is { Length: >= 5 };
    }

    public static IReadOnlyList<DefectType> Inspect(Mat image, CapRecipe recipe, DefectSettings settings,
        IReadOnlyList<DefectType> enabled, Action<Mat> output, Action<string, Mat>? preview = null)
    {
        Validate(recipe);
        Validate(settings, enabled);
        using var contours = new CapContourUtils(recipe);
        using var gray = image.CvtColor(ColorConversionCodes.BGR2GRAY);
        using var contour = contours.GetCapContour(gray, image);
        if (contour?.Contour is not { Length: >= 5 } points)
            throw new InvalidOperationException("Контур крышки не найден. Проверьте изображение и параметры рецепта.");

        using var draw = image.Clone();
        Cv2.DrawContours(draw, [points], -1, Scalar.LimeGreen, 2);
        preview?.Invoke("Оригинал", image);
        var defects = new List<DefectType>();
        foreach (var type in enabled)
        {
            bool defect = type switch
            {
                DefectType.Ovality => Ovality(draw, points, settings.Ovality, preview),
                DefectType.Inclusion => Inclusion(gray, draw, points, settings.Inclusion, preview),
                DefectType.Paint => Paint(image, draw, points, settings.Paint, preview),
                DefectType.Obloy => Obloy(image, draw, points, contour.Blur2, settings.Obloy, preview),
                DefectType.Underfill => Underfill(image, draw, points, settings.Underfill, preview),
                _ => throw new ArgumentOutOfRangeException(nameof(enabled))
            };
            if (defect)
                defects.Add(type);
        }

        output(draw);
        preview?.Invoke("Итог", draw);
        return defects;
    }

    private static bool Ovality(Mat draw, Point[] contour, OvalityDefectSettings settings,
        Action<string, Mat>? preview)
    {
        bool defect = new CapOvalityDefectUtils(settings).CheckOvality(draw, contour);
        preview?.Invoke("Коэффициент овальности", draw);
        return defect;
    }

    private static bool Inclusion(Mat gray, Mat draw, Point[] contour, InclusionDefectSettings settings,
        Action<string, Mat>? preview)
    {
        var detector = new CapInclusionDefectUtils(settings);
        if (preview != null)
        {
            using var area = draw.Clone();
            detector.DrawSearchArea(area, contour);
            preview("Регион", area);
        }

        using var binary = detector.AdaptiveBinarizeStep(gray, contour);
        preview?.Invoke("Адаптивная бинаризация", binary);
        using var morph = detector.MorphologyStep(binary);
        preview?.Invoke("Морфология", morph);
        bool defect = detector.DetectInclusionsStep(morph, draw, CancellationToken.None);
        preview?.Invoke("Ограничения размеров вкраплений", draw);
        return defect;
    }

    private static bool Paint(Mat image, Mat draw, Point[] contour, PaintDefectSettings settings, Action<string, Mat>? preview)
    {
        var detector = new CapPaintDefectUtils(settings);
        using var white = detector.CreateWhiteMaskStep(image, contour);
        preview?.Invoke("Маска белого", white);
        using var masked = detector.CreateMaskedDefectsStep(white, image, contour);
        preview?.Invoke("Область поиска непрокраса", masked);
        bool defect = detector.DrawPaintDefectContoursStep(masked, image, draw, CancellationToken.None);
        preview?.Invoke("Контуры", draw);
        return defect;
    }

    private static bool Obloy(Mat image, Mat draw, Point[] contour, Mat blur, ObloyDefectSettings settings,
        Action<string, Mat>? preview)
    {
        using var detector = new CapObloyDefectUtils(settings);
        var center = detector.ComputeCenter(contour);
        using var mask = new Mat(image.Size(), MatType.CV_8UC1, Scalar.Black);
        detector.CreateCapMask(mask, image, center, detector.ComputeRadius(contour, center));
        preview?.Invoke("Маска крышки", mask);
        preview?.Invoke("Предполагаемый облой", blur);
        using var masked = detector.ApplyCapMask(mask, blur);
        preview?.Invoke("Определение зоны анализа", masked);
        using var filtered = detector.FilterNoise(masked);
        preview?.Invoke("Фильтрация шума в зоне поиска", filtered);
        using var morph = detector.ApplyMorphology(filtered);
        preview?.Invoke("Морфология", morph);
        var valid = detector.Analyze(morph);
        bool defect = detector.HasFlash(valid);
        detector.DrawIfNeeded(defect, draw, valid);
        preview?.Invoke("Ограничения размеров облоя", draw);
        return defect;
    }

    private static bool Underfill(Mat image, Mat draw, Point[] contour, UnderfillDefectSettings settings,
        Action<string, Mat>? preview)
    {
        var detector = new CapUnderfillDefectUtils(settings);
        using var corrected = detector.CreateCorrectedImage(image);
        preview?.Invoke("Коррекция цвета", corrected);
        using var gray = detector.CreateGray(corrected);
        var (outer, inner) = detector.CreateEllipses(contour);
        if (preview != null)
        {
            using var ellipses = image.Clone();
            Cv2.Ellipse(ellipses, outer, Scalar.LimeGreen, 2);
            Cv2.Ellipse(ellipses, inner, Scalar.Red, 2);
            preview("Эллипсы", ellipses);
        }

        using var mask = detector.CreateCrownMask(image, outer, inner);
        using var masked = detector.ApplyMask(gray, mask);
        preview?.Invoke("Маска коронки", masked);
        int height = detector.CalculateRectHeight(outer);
        using var stripe = detector.CreateStripe(masked, outer, inner, height);
        preview?.Invoke("Развёртка", stripe);
        var signal = detector.BuildSignal(stripe, height);
        if (signal.Length == 0)
            throw new InvalidOperationException("Не удалось построить сигнал для анализа недолива.");
        if (preview != null)
        {
            using var plot = new Mat(128, signal.Length, MatType.CV_8UC3, Scalar.White);
            float min = signal.Min();
            float range = Math.Max(1f, signal.Max() - min);
            for (int i = 1; i < signal.Length; i++)
                Cv2.Line(plot, new Point(i - 1, (int)(125 - 122 * (signal[i - 1] - min) / range)),
                    new Point(i, (int)(125 - 122 * (signal[i] - min) / range)), Scalar.Blue);
            preview("Сигнал", plot);
        }

        bool defect = detector.AnalyzeUnderfillFFT(signal);
        detector.DrawResult(draw, inner, defect);
        return defect;
    }

    public static void Validate(DefectSettings settings, IReadOnlyList<DefectType>? detectors = null)
    {
        bool Includes(DefectType type) => detectors is null || detectors.Contains(type);

        if (Includes(DefectType.Ovality) && (settings.Ovality is null ||
            !(settings.Ovality.OvalityThreshold is > 0 and <= 1)))
            throw new ArgumentException("Коэффициент овальности должен быть больше 0 и не выше 1.");

        if (Includes(DefectType.Inclusion) && (settings.Inclusion is not { } inclusion ||
            inclusion.BlockSize is < 3 or > 51 || inclusion.BlockSize % 2 == 0 ||
            inclusion.KernelSize is < 1 or > 15 || inclusion.MorphIterations is < 1 or > 10 ||
            inclusion.ThresholdType is not (ThresholdTypes.Binary or ThresholdTypes.BinaryInv) ||
            !Enum.IsDefined(inclusion.AdaptiveType) || !Enum.IsDefined(inclusion.MorphType) || !Enum.IsDefined(inclusion.MorphShape) ||
            !(inclusion.MinAreaInclusion > 0 && inclusion.MaxAreaInclusion >= inclusion.MinAreaInclusion)))
            throw new ArgumentException("Проверьте параметры вкраплений. Размер окна должен быть нечётным, максимальная площадь не меньше минимальной.");

        if (Includes(DefectType.Paint) && (settings.Paint is not { } paint ||
            !(paint.SMin >= 0 && paint.SMax <= 1 && paint.SMin <= paint.SMax) ||
            !(paint.VMin >= 0 && paint.VMax <= 1 && paint.VMin <= paint.VMax) ||
            !(paint.MinInpaintWhiteThreshold is >= 1 and <= 255) || !(paint.MinAreaInpaintDefect > 0)))
            throw new ArgumentException("Проверьте границы S и V, порог белого и площадь непрокраса.");

        if (Includes(DefectType.Obloy) && (settings.Obloy is not { } obloy ||
            obloy.KernelSize is < 1 or > 11 || obloy.MorphIterations is < 1 or > 50 ||
            !Enum.IsDefined(obloy.MorphType) || !Enum.IsDefined(obloy.MorphShape) ||
            !(obloy.NoiseContourArea > 0 && obloy.CapFlashOffset >= 1 && obloy.MinAreaObloy > 0)))
            throw new ArgumentException("Проверьте размеры и параметры морфологии для облоя.");

        if (Includes(DefectType.Underfill) && (settings.Underfill is not { } underfill ||
            underfill.CapsColor == 0 || underfill.UnderfillRectWidth is < 1 or > 8192 ||
            !(underfill.CoefCapRadiusUnderFill is > 0 and <= 1) ||
            !(underfill.RectHeightCoef is > 0 and <= 1) || !(underfill.CorrugationsCountForUnderFill > 0)))
            throw new ArgumentException("Проверьте размеры коронки и параметры недолива.");
    }

    public static void Validate(CapRecipe recipe)
    {
        if (recipe.CapsColor == 0 || recipe.Window is < 1 or > 31 || recipe.Window % 2 == 0 ||
            recipe.MorphSize is < 1 or > 15 || recipe.MorphSize2 is < 1 or > 15 ||
            recipe.MedianFilter is < 1 or > 9 || recipe.MedianFilter % 2 == 0 ||
            recipe.CannyThreshold is < 0 or > 255 ||
            recipe.CameraSaturation is < 0 or > 255 || recipe.CameraSaturationBlackOrBrown is < 0 or > 255 ||
            !float.IsFinite(recipe.ContourCorrectionColor) || recipe.ContourCorrectionColor is < 0.5f or > 2f ||
            !float.IsFinite(recipe.ContourCorrectionBlackOrBrown) || recipe.ContourCorrectionBlackOrBrown is < 0.5f or > 2f)
            throw new ArgumentException("Проверьте параметры контура. Размеры окна и медианного фильтра должны быть нечётными.");
    }
}
