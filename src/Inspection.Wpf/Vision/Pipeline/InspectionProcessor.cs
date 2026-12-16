using OpenCvSharp;
using System.Diagnostics;

namespace Inspection.Wpf.Vision;

internal static class InspectionProcessor
{
    public static bool PreviewContour(Mat image, CapRecipe recipe, Action<ContourStage, Mat> preview)
    {
        Validate(recipe);
        using var contours = new CapContourUtils(recipe);
        using var gray = image.CvtColor(ColorConversionCodes.BGR2GRAY);
        using var result = contours.GetCapContour(gray, image, preview);
        bool found = result?.Contour is { Length: >= 5 };
        using var output = found
            ? ImageDrawingService.Draw(image, [new ImageMark(result!.Contour!, Scalar.Red)])
            : image.Clone();
        preview(ContourStage.Corrected, output);
        return found;
    }

    public static IReadOnlyList<DefectType> Inspect(Mat image, CapRecipe recipe, DefectSettings settings,
        IReadOnlyList<DefectType> enabled, Action<Mat> output, Action<string, Mat>? preview = null,
        Action<DefectType, TimeSpan>? detectorTiming = null)
    {
        Validate(recipe);
        Validate(settings, enabled);
        using var contours = new CapContourUtils(recipe);
        using var gray = image.CvtColor(ColorConversionCodes.BGR2GRAY);
        using var contour = contours.GetCapContour(gray, image);
        if (contour?.Contour is not { Length: >= 5 } points)
            throw new InvalidOperationException("Контур крышки не найден. Проверьте изображение и параметры рецепта.");

        var marks = new List<ImageMark> { new(points, Scalar.LimeGreen) };
        preview?.Invoke("Оригинал", image);
        var defects = new List<DefectType>();
        foreach (var type in enabled)
        {
            var stopwatch = Stopwatch.StartNew();
            bool defect = type switch
            {
                DefectType.Ovality => Ovality(points, settings.Ovality, marks, preview, image),
                DefectType.Inclusion => Inclusion(gray, points, settings.Inclusion, marks, preview, image),
                DefectType.Paint => Paint(image, points, settings.Paint, marks, preview),
                DefectType.Obloy => Obloy(image, points, contour.Blur2, settings.Obloy, marks, preview),
                DefectType.Underfill => Underfill(image, points, settings.Underfill, marks, preview),
                _ => throw new ArgumentOutOfRangeException(nameof(enabled))
            };
            stopwatch.Stop();
            detectorTiming?.Invoke(type, stopwatch.Elapsed);
            if (defect)
                defects.Add(type);
        }

        using var draw = ImageDrawingService.Draw(image, marks);
        output(draw);
        preview?.Invoke("Итог", draw);
        return defects;
    }

    private static bool Ovality(Point[] contour, OvalityDefectSettings settings, List<ImageMark> marks,
        Action<string, Mat>? preview, Mat image)
    {
        bool defect = new CapOvalityDefectUtils(settings).CheckOvality(contour, out var ellipse, out var ratio);
        marks.Add(new(ImageDrawingService.Ellipse(ellipse), defect ? Scalar.Red : Scalar.LimeGreen,
            Text: $"Ratio: {ratio:F4}", TextOrigin: new Point(12, 28)));
        if (preview is not null)
        {
            using var stage = ImageDrawingService.Draw(image, marks);
            preview(DetectorParameterLabels.OvalityThreshold, stage);
        }
        return defect;
    }

    private static bool Inclusion(Mat gray, Point[] contour, InclusionDefectSettings settings,
        List<ImageMark> marks, Action<string, Mat>? preview, Mat image)
    {
        var detector = new CapInclusionDefectUtils(settings);
        var areaMark = new ImageMark(detector.GetSearchArea(contour), new Scalar(255, 0, 0), 2,
            Filled: true, Opacity: 0.18);
        marks.Add(areaMark);
        if (preview != null)
        {
            using var area = ImageDrawingService.Draw(image, marks);
            preview("Регион", area);
        }

        using var binary = detector.AdaptiveBinarizeStep(gray, contour);
        preview?.Invoke("Адаптивная бинаризация", binary);
        using var morph = detector.MorphologyStep(binary);
        preview?.Invoke("Морфология", morph);
        var found = detector.FindInclusions(morph, CancellationToken.None);
        foreach (var item in found)
            marks.Add(new(ImageDrawingService.Rectangle(Cv2.BoundingRect(item)), Scalar.Red));
        if (preview != null)
        {
            using var stage = ImageDrawingService.Draw(image, marks);
            preview("Ограничения размеров вкраплений", stage);
        }
        return found.Length > 0;
    }

    private static bool Paint(Mat image, Point[] contour, PaintDefectSettings settings, List<ImageMark> marks,
        Action<string, Mat>? preview)
    {
        var detector = new CapPaintDefectUtils(settings);
        marks.Add(new ImageMark(contour, new Scalar(255, 0, 0), 1, Filled: true, Opacity: 0.10));
        using var white = detector.CreateWhiteMaskStep(image, contour);
        preview?.Invoke("Маска белого", white);
        using var masked = detector.CreateMaskedDefectsStep(white, image, contour);
        preview?.Invoke("Область поиска непрокраса", masked);
        var found = detector.FindPaintDefectContoursStep(masked, image, CancellationToken.None);
        foreach (var item in found)
        {
            marks.Add(new(item, Scalar.Red));
            marks.Add(new(ImageDrawingService.Rectangle(Cv2.BoundingRect(item)), new Scalar(0, 255, 255)));
        }
        if (preview != null)
        {
            using var stage = ImageDrawingService.Draw(image, marks);
            preview("Контуры", stage);
        }
        return found.Length > 0;
    }

    private static bool Obloy(Mat image, Point[] contour, Mat blur, ObloyDefectSettings settings,
        List<ImageMark> marks, Action<string, Mat>? preview)
    {
        using var detector = new CapObloyDefectUtils(settings);
        var center = detector.ComputeCenter(contour);
        var radius = detector.ComputeRadius(contour, center);
        var inner = Circle(center, radius + 3);
        var outer = Circle(center, radius + 3 + settings.CapFlashOffset);
        var blue = new Scalar(255, 0, 0);
        var searchZone = new ImageMark(outer, blue, 2, Filled: true, Opacity: 0.48, Holes: [inner]);
        var capEdge = new ImageMark(inner, blue, 1);
        marks.Add(searchZone);
        marks.Add(capEdge);
        if (preview != null)
        {
            using var zone = ImageDrawingService.Draw(image, [searchZone, capEdge]);
            preview("Маска крышки", zone);
        }
        using var mask = new Mat(image.Size(), MatType.CV_8UC1, Scalar.Black);
        detector.CreateCapMask(mask, image, center, radius);
        preview?.Invoke("Предполагаемый облой", blur);
        using var masked = detector.ApplyCapMask(mask, blur);
        preview?.Invoke("Определение зоны анализа", masked);
        using var filtered = detector.FilterNoise(masked);
        preview?.Invoke("Фильтрация шума в зоне поиска", filtered);
        using var morph = detector.ApplyMorphology(filtered);
        preview?.Invoke("Морфология", morph);
        var valid = detector.Analyze(morph);
        bool defect = detector.HasFlash(valid);
        if (defect)
            marks.AddRange(valid.Select(points => new ImageMark(points, Scalar.Red)));
        if (preview != null)
        {
            using var stage = ImageDrawingService.Draw(image, marks);
            preview("Ограничения размеров облоя", stage);
        }
        return defect;
    }

    private static bool Underfill(Mat image, Point[] contour, UnderfillDefectSettings settings,
        List<ImageMark> marks, Action<string, Mat>? preview)
    {
        var detector = new CapUnderfillDefectUtils(settings);
        using var corrected = detector.CreateCorrectedImage(image);
        preview?.Invoke("Коррекция цвета", corrected);
        using var gray = detector.CreateGray(corrected);
        var (outer, inner) = detector.CreateEllipses(contour);
        var outerPoints = ImageDrawingService.Ellipse(outer);
        var innerPoints = ImageDrawingService.Ellipse(inner);
        marks.Add(new ImageMark(outerPoints, new Scalar(255, 0, 0), 2, Filled: true, Opacity: 0.20, Holes: [innerPoints]));
        if (preview != null)
        {
            using var ellipses = ImageDrawingService.Draw(image, marks);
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
        marks.Add(new(innerPoints, defect ? Scalar.Red : Scalar.LimeGreen));
        return defect;
    }

    private static Point[] Circle(Point center, double radius)
    {
        int r = Math.Max(1, (int)Math.Round(radius));
        return Cv2.Ellipse2Poly(center, new Size(r, r), 0, 0, 360, 5);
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
