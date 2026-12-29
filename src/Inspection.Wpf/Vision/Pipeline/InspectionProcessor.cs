using Inspection.Wpf.Vision.Contours;
using Inspection.Wpf.Vision.Contours.Helpers;
using OpenCvSharp;
using System.Diagnostics;

namespace Inspection.Wpf.Vision;

internal static class InspectionProcessor
{
    public static string PreviewContour(Mat image, CapRecipe recipe, Action<Mat> preview)
    {
        Validate(recipe);
        using var result = CapContourFinder.Create(recipe).Find(image);
        if (result?.Contour is not { Length: >= 5 } points)
            return "Контур не найден";
        using var output = ImageDrawingService.DrawContour(image, points);
        preview(output);
        return result.Clipped ? "Контур обрезан" : "";
    }

    public static IReadOnlyList<DefectType> Inspect(Mat image, CapRecipe recipe, DefectSettings settings,
        IReadOnlyList<DefectType> enabled, Action<Mat> output, DetectorPreview? preview = null,
        Action<DefectType, TimeSpan>? detectorTiming = null) =>
        TryInspect(image, recipe, settings, enabled, output, preview, detectorTiming)
        ?? throw new InvalidOperationException("Контур крышки не найден. Проверьте изображение и параметры рецепта.");

    // null означает только отсутствие пригодного контура. Ошибки обработки идут вызывающему коду.
    public static IReadOnlyList<DefectType>? TryInspect(Mat image, CapRecipe recipe, DefectSettings settings,
        IReadOnlyList<DefectType> enabled, Action<Mat> output, DetectorPreview? preview = null,
        Action<DefectType, TimeSpan>? detectorTiming = null, Action<string>? underfillSkipped = null)
    {
        Validate(recipe);
        Validate(settings, enabled);
        using var contour = CapContourFinder.Create(recipe).Find(image);
        if (contour?.Contour is not { Length: >= 5 } points)
            return null;

        using var gray = image.CvtColor(ColorConversionCodes.BGR2GRAY);
        var marks = new List<ImageMark> { new(points, Scalar.LimeGreen) };
        preview?.Invoke(DetectorStage.Original, image, $"{image.Width} × {image.Height} пикс.  ·  BGR, 8 бит на канал");
        var defects = new List<DefectType>();
        foreach (var type in enabled)
        {
            if (type == DefectType.ContourNotFound) continue; // Причина NG без собственного детектора.
            var stopwatch = Stopwatch.StartNew();
            bool defect = type switch
            {
                DefectType.Ovality => Ovality(points, settings.Ovality, marks, preview, image),
                DefectType.Inclusion => Inclusion(gray, points, settings.Inclusion, marks, preview, image),
                DefectType.Paint => Paint(image, points, settings.Paint, marks, preview),
                DefectType.Obloy => Obloy(image, contour, recipe.CapType, settings.Obloy, marks, preview),
                DefectType.Underfill => Underfill(image, points, settings.Underfill, marks, preview, underfillSkipped),
                _ => throw new ArgumentOutOfRangeException(nameof(enabled))
            };
            stopwatch.Stop();
            detectorTiming?.Invoke(type, stopwatch.Elapsed);
            if (defect)
                defects.Add(type);
        }

        using var draw = ImageDrawingService.Draw(image, marks);
        output(draw);
        preview?.Invoke(DetectorStage.Result, draw, defects.Count == 0 ? "OK  ·  Дефект не обнаружен" : "NG  ·  Обнаружен дефект");
        return defects;
    }

    private static bool Ovality(Point[] contour, OvalityDefectSettings settings, List<ImageMark> marks,
        DetectorPreview? preview, Mat image)
    {
        bool defect = new CapOvalityDefectUtils(settings).CheckOvality(contour, out var ellipse, out var ratio);
        marks.Add(new(ImageDrawingService.Ellipse(ellipse), defect ? Scalar.Red : Scalar.LimeGreen,
            Text: $"Ratio: {ratio:F4}", TextOrigin: new Point(12, 28)));
        if (preview is not null)
        {
            using var stage = ImageDrawingService.Draw(image, [marks[^1]]);
            preview(DetectorStage.Ovality, stage, $"Отношение осей  ·  {ratio:F4}");
        }
        return defect;
    }

    private static bool Inclusion(Mat gray, Point[] contour, InclusionDefectSettings settings,
        List<ImageMark> marks, DetectorPreview? preview, Mat image)
    {
        var detector = new CapInclusionDefectUtils(settings);
        var areaMark = new ImageMark(detector.GetSearchArea(contour), new Scalar(255, 0, 0), 2,
            Filled: true, Opacity: 0.18);
        marks.Add(areaMark);
        if (preview != null)
        {
            using var area = ImageDrawingService.Draw(image, marks);
            preview(DetectorStage.Region, area, $"Доля радиуса крышки  ·  {settings.CoefCapRadiusInclusion:P0}");
        }

        using var binary = detector.AdaptiveBinarizeStep(gray, contour);
        preview?.Invoke(DetectorStage.AdaptiveThreshold, binary, $"{settings.AdaptiveType}  ·  окно {settings.BlockSize} × {settings.BlockSize}");
        using var morph = detector.MorphologyStep(binary);
        preview?.Invoke(DetectorStage.Morphology, morph, $"{settings.MorphType}  ·  ядро {settings.KernelSize} × {settings.KernelSize}  ·  итераций {settings.MorphIterations}");
        var found = detector.FindInclusions(morph, CancellationToken.None);
        foreach (var item in found)
            marks.Add(new(ImageDrawingService.Rectangle(Cv2.BoundingRect(item)), Scalar.Red));
        if (preview != null)
            PreviewContours(preview, DetectorStage.Inclusions, morph, found);
        return found.Length > 0;
    }

    private static bool Paint(Mat image, Point[] contour, PaintDefectSettings settings, List<ImageMark> marks,
        DetectorPreview? preview)
    {
        var detector = new CapPaintDefectUtils(settings);
        marks.Add(new ImageMark(contour, new Scalar(255, 0, 0), 1, Filled: true, Opacity: 0.10));
        if (preview != null)
        {
            using var outline = ImageDrawingService.DrawContour(image, contour);
            preview(DetectorStage.CapContour, outline, $"Площадь крышки  ·  {Cv2.ContourArea(contour):N0} пикс.²");
        }
        using var white = detector.CreateWhiteMaskStep(image, contour);
        preview?.Invoke(DetectorStage.WhiteMask, white, $"S  {settings.SMin:G} – {settings.SMax:G}  ·  V  {settings.VMin:G} – {settings.VMax:G}");
        using var masked = detector.CreateMaskedDefectsStep(white, image, contour);
        preview?.Invoke(DetectorStage.PaintRegion, masked, $"Область поиска  ·  {Cv2.CountNonZero(masked):N0} пикс.²");
        var found = detector.FindPaintDefectContoursStep(masked, image, CancellationToken.None);
        foreach (var item in found)
        {
            marks.Add(new(item, Scalar.Red));
            marks.Add(new(ImageDrawingService.Rectangle(Cv2.BoundingRect(item)), new Scalar(0, 255, 255)));
        }
        if (preview != null)
            PreviewContours(preview, DetectorStage.PaintContours, masked, found);
        return found.Length > 0;
    }

    private static bool Obloy(Mat image, CapContourResult cap, CapType type, ObloyDefectSettings settings,
        List<ImageMark> marks, DetectorPreview? preview)
    {
        var detector = new CapObloyDefectUtils(settings);
        using var material = new Mat();
        using var search = new Mat();
        var (rim, mode, recovered) = detector.BuildMasks(image, type, cap, material, search);
        if (preview != null)
        {
            using var outline = ImageDrawingService.DrawContour(image, cap.Contour!);
            preview(DetectorStage.CapContour, outline, cap.Clipped ? "Контур обрезан" : "Основной контур крышки");
            using var fit = ImageDrawingService.Draw(image, [new(ImageDrawingService.Ellipse(rim), Scalar.Yellow)]);
            string source = recovered ? "Проверьте контур рецепта" : cap.Rim.HasValue ? "По вставке" : "По контуру";
            preview(DetectorStage.FlashRim, fit, $"{source}  ·  {rim.Size.Width:F1} × {rim.Size.Height:F1} пикс.");
            Point[] Edge(double offset) => ImageDrawingService.Ellipse(CapObloyDefectUtils.Offset(rim, offset));
            using var zone = ImageDrawingService.Draw(image, [
                new(Edge(detector.OuterDistance), Scalar.DodgerBlue, 1, Filled: true, Opacity: .35, Holes: [Edge(settings.EdgeTolerance)]),
                new(Edge(settings.EdgeTolerance), Scalar.Yellow, 1),
                new(Edge(-settings.InnerMargin), Scalar.LimeGreen, 1)]);
            preview(DetectorStage.FlashBand, zone, $"От {settings.EdgeTolerance:G} до {detector.OuterDistance:G} пикс. за ободом");
        }
        preview?.Invoke(DetectorStage.Silhouette, material, $"{mode}  ·  {Cv2.CountNonZero(material):N0} пикс.²");
        using var candidates = new Mat();
        detector.Extract(material, search, rim, candidates);
        preview?.Invoke(DetectorStage.FlashRegion, candidates, $"За допуском  ·  {Cv2.CountNonZero(candidates):N0} пикс.²");
        var found = detector.Analyze(candidates, rim);
        foreach (var item in found)
            marks.Add(new(item.Points.Length > 1 ? item.Points : ImageDrawingService.Rectangle(Cv2.BoundingRect(item.Points)), Scalar.Red));
        if (preview != null)
        {
            using var overlay = candidates.CvtColor(ColorConversionCodes.GRAY2BGR);
            foreach (var item in found)
                Cv2.Polylines(overlay, [item.Points], true, Scalar.Red, 2, LineTypes.AntiAlias);
            var largest = found.Count > 0 ? found.MaxBy(item => item.Area) : default;
            preview(DetectorStage.FlashContours, overlay, found.Count == 0 ? "Подходящих участков нет" :
                $"Найдено {found.Count}  ·  Макс. {largest.Area} пикс.²  ·  высота {largest.Height:F1}  ·  дуга {largest.Length:F1} пикс.");
        }
        return found.Count != 0;
    }

    private static void PreviewContours(DetectorPreview preview, DetectorStage step, Mat mask,
        IReadOnlyCollection<Point[]> contours)
    {
        using var overlay = mask.CvtColor(ColorConversionCodes.GRAY2BGR);
        foreach (var contour in contours)
            Cv2.Polylines(overlay, [contour], true, Scalar.Red, 2, LineTypes.AntiAlias);
        preview(step, overlay, $"Подходящих контуров  ·  {contours.Count}");
    }

    private static bool Underfill(Mat image, Point[] contour, UnderfillDefectSettings settings,
        List<ImageMark> marks, DetectorPreview? preview, Action<string>? skipped)
    {
        var detector = new CapUnderfillDefectUtils(settings);
        using var corrected = detector.CreateCorrectedImage(image);
        preview?.Invoke(DetectorStage.ColorCorrection, corrected, $"Интенсивность коррекции  ·  {settings.CapsColor}");
        using var gray = detector.CreateGray(corrected);
        var (outer, inner) = detector.CreateEllipses(contour);
        var innerPoints = ImageDrawingService.Ellipse(inner);
        using var mask = detector.CreateCrownMask(image, outer, inner);
        using var masked = detector.ApplyMask(gray, mask);
        preview?.Invoke(DetectorStage.CrownMask, masked, $"Внутренний радиус  ·  {settings.CoefCapRadiusUnderFill:P1}");
        int height = detector.CalculateRectHeight(outer);
        if (height <= 0 && skipped is not null)
        {
            skipped("Высота развёртки меньше одного пикселя.");
            return false;
        }
        using var stripe = detector.CreateStripe(masked, outer, inner, height);
        preview?.Invoke(DetectorStage.Stripe, stripe, $"{stripe.Width} × {stripe.Height} пикс.");
        float[] signal;
        try
        {
            signal = detector.BuildSignal(stripe, height);
            if (signal.Length == 0 || Array.Exists(signal, v => !float.IsFinite(v)))
                throw new InvalidOperationException("Пустой сигнал или недопустимые значения яркости.");
        }
        catch (Exception ex) when (skipped is not null && ex is not OutOfMemoryException)
        {
            skipped(ex.Message);
            return false;
        }
        if (preview != null)
        {
            using var plot = new Mat(128, signal.Length, MatType.CV_8UC3, Scalar.White);
            float min = signal.Min();
            float range = Math.Max(1f, signal.Max() - min);
            for (int i = 1; i < signal.Length; i++)
                Cv2.Line(plot, new Point(i - 1, (int)(125 - 122 * (signal[i - 1] - min) / range)),
                    new Point(i, (int)(125 - 122 * (signal[i] - min) / range)), Scalar.Blue);
            preview(DetectorStage.Signal, plot, $"Отсчётов  ·  {signal.Length}");
        }

        bool defect = detector.AnalyzeUnderfillFFT(signal);
        marks.Add(new(innerPoints, defect ? Scalar.Red : Scalar.LimeGreen));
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
            !(obloy.FitTolerance is >= .5 and <= 20 && obloy.InnerMargin is >= 0 and <= 30 &&
              obloy.CapFlashOffset is >= 1 and <= 100 && obloy.EdgeTolerance is >= 0 and <= 20 &&
              obloy.ConnectionGap is >= 0 and <= 20 && obloy.BlurRadius is >= 0 and <= 10 &&
              obloy.ColorGain is >= 0 and <= 5 && obloy.GlintContrast is >= 1 and <= 255 &&
              obloy.ThresholdPercent is >= 1 and <= 100 && obloy.NoiseContourArea is >= 1 and <= 1000 &&
              obloy.MinAreaObloy is >= 1 and <= 10000 && obloy.MinHeight is >= 0 and <= 120 &&
              obloy.MinArcLength is >= 0 and <= 1000)))
            throw new ArgumentException("Проверьте зону поиска, пороги и настройки морфологии для облоя.");
        if (Includes(DefectType.Obloy) && settings.Obloy.MinHeight > settings.Obloy.EdgeTolerance + settings.Obloy.CapFlashOffset)
            throw new ArgumentException("Минимальная высота облоя выходит за границу зоны поиска. Увеличьте ширину зоны или уменьшите высоту.");

        if (Includes(DefectType.Underfill) && (settings.Underfill is not { } underfill ||
            underfill.CapsColor == 0 || underfill.UnderfillRectWidth is < 1 or > 8192 ||
            !(underfill.CoefCapRadiusUnderFill is > 0 and <= 1) ||
            !(underfill.RectHeightCoef is > 0 and <= 1) || !(underfill.CorrugationsCountForUnderFill > 0)))
            throw new ArgumentException("Проверьте размеры коронки и параметры недолива.");
    }

    public static void Validate(CapRecipe recipe)
    {
        if (recipe.Dark is null || recipe.ColorType is not (CapType.Colorless or CapType.Colored) ||
            !Enum.IsDefined(recipe.Algorithm) || !Enum.IsDefined(recipe.Contrast))
            throw new ArgumentException("Проверьте тип крышки и параметры рецепта.");
        recipe.Dark.Validate();
        if (recipe.CapsColor == 0 || recipe.Window is < 1 or > 31 || recipe.Window % 2 == 0 ||
            recipe.MorphSize is < 1 or > 15 || recipe.MorphSize2 is < 1 or > 15 ||
            recipe.CameraSaturation is < 0 or > 255 ||
            !float.IsFinite(recipe.ContourCorrectionColor) || recipe.ContourCorrectionColor is < 0.5f or > 2f)
            throw new ArgumentException("Проверьте параметры контура. Размер окна фильтра должен быть нечётным.");
    }
}
