using System.Diagnostics;
using System.Windows.Media.Imaging;
using Inspection.Wpf.Settings;
using Inspection.Wpf.Vision;
using Inspection.Wpf.Vision.Contours;
using OpenCvSharp;

namespace Inspection.Wpf.Studio;

internal sealed class FramePreview(int count = 8)
{
    internal BitmapSource?[] Pictures { get; } = new BitmapSource?[count];
    internal string?[] Captions { get; } = new string?[count];
    internal double Milliseconds { get; private set; }
    internal bool Warning { get; private set; }
    internal string Status { get; private set; } = "";

    internal bool? HasDefect { get; private set; }

    internal static FramePreview RunDetector(BitmapSource input, CapRecipe recipe, DefectSettings settings,
        DefectType detector, DetectorStage[] order)
    {
        using var source = VisionImages.Read(input);
        var view = new FramePreview(order.Length);
        var timer = Stopwatch.StartNew();
        var found = InspectionProcessor.Inspect(source, recipe, settings, [detector], _ => { },
            (stage, image, caption) =>
            {
                timer.Stop();
                view.Add(Array.IndexOf(order, stage), image, caption);
                timer.Start();
            });
        timer.Stop();
        view.Milliseconds = timer.Elapsed.TotalMilliseconds;
        view.HasDefect = found.Count != 0;
        view.Status = found.Count == 0 ? "OK  ·  Дефект не обнаружен" : $"NG  ·  {EnumHelper.Description(detector)}";
        return view;
    }

    internal static FramePreview Run(BitmapSource input, CapRecipe recipe)
    {
        InspectionProcessor.Validate(recipe);
        using var source = VisionImages.Read(input);
        return recipe.Algorithm == RecipeAlgorithm.Dark
            ? Dark(source, recipe.Dark) : Color(source, recipe);
    }

    private static FramePreview Color(Mat source, CapRecipe recipe)
    {
        var view = new FramePreview();
        var captions = new[]
        {
            $"{source.Width} × {source.Height} пикс.  ·  BGR, 8 бит на канал",
            $"Насыщенность  ·  {recipe.CameraSaturation}",
            recipe.ColorType == CapType.Colored && recipe.Contrast == CapContrast.High
                ? "Сильный контраст  ·  без порога цвета" : $"Порог цвета  ·  {recipe.CapsColor}",
            $"Фильтр Гаусса  ·  {recipe.Window} × {recipe.Window}",
            "Автоматический порог Оцу",
            $"Дилатация  ·  радиус {recipe.MorphSize} пикс.",
            $"Эрозия  ·  радиус {recipe.MorphSize2} пикс.  ·  медиана 5 × 5",
            "Внешний контур крышки"
        };
        var timer = Stopwatch.StartNew();
        var finder = new ColorOrColorlessCapContourFinder(recipe, (stage, mat) =>
        {
            timer.Stop();
            view.Add((int)stage, mat, captions[(int)stage]);
            timer.Start();
        });
        using var result = finder.Find(source);
        timer.Stop();
        view.Milliseconds = timer.Elapsed.TotalMilliseconds;
        if (result?.Contour is not { Length: >= 5 } points)
        {
            view.Warning = true;
            view.Status = "Контур крышки не найден. Проверьте маску и параметры.";
            return view;
        }
        using var final = ImageDrawingService.DrawContour(source, points);
        view.Add((int)ContourStage.Corrected, final, captions[(int)ContourStage.Corrected]);
        view.Status = "Контур крышки построен.";
        return view;
    }

    private static FramePreview Dark(Mat source, DarkContourSettings settings)
    {
        long start = Stopwatch.GetTimestamp();
        using var a = new BlackCapContourFinder(settings).Analyze(source);
        var view = new FramePreview { Milliseconds = Stopwatch.GetElapsedTime(start).TotalMilliseconds, Warning = a.Clipped || a.Failure != null };
        double gain = settings.Gain;
        view.Add(0, source, $"{source.Width} × {source.Height} пикс.  ·  BGR, 8 бит на канал");
        int kernel = 2 * settings.BlurRadius + 1;
        view.Add(1, a.Smoothed, kernel == 1 ? "Без сглаживания" : $"Фильтр Гаусса  ·  {kernel} × {kernel}");
        view.Status = a.Failure ?? "";
        var cyan = new Scalar(255, 221, 12);
        var yellow = new Scalar(34, 227, 255);
        var red = new Scalar(42, 63, 255);
        using var background = new Mat();
        source.ConvertTo(background, -1, gain);
        using var overlay = background.Clone();
        if (a.Insert is { } insert)
        {
            Cv2.Ellipse(overlay, insert, cyan, 2, LineTypes.AntiAlias);
            Cv2.DrawMarker(overlay, new Point((int)insert.Center.X, (int)insert.Center.Y), cyan, MarkerTypes.Cross, 16, 2);
            view.Add(2, overlay, $"Радиус {(insert.Size.Width + insert.Size.Height) / 4:F1} пикс.  ·  Порог {a.InsertThreshold}");
        }
        else view.Captions[2] = "Вставка не найдена";
        if (a.Rim is not { } rim)
        {
            if (a.Failure != null) return view;
            view.Captions[3] = "Круглый обод не определён";
            view.Captions[4] = "Поиск отверстий по ободу пропущен";
            view.Add(5, a.Material, "Пластик и блики по цвету");
            view.Add(6, a.Mask, $"Площадь силуэта  ·  {Cv2.CountNonZero(a.Mask):N0} пикс.²");
            using var silhouette = ImageDrawingService.DrawContour(background, a.Outline);
            view.Add(7, silhouette, "Видимый контур без окружности допуска");
            view.Status = a.Clipped ? "Часть крышки за границей кадра. Показан видимый контур."
                : "Контур построен по цвету без привязки к круглому ободу.";
            return view;
        }
        background.CopyTo(overlay);
        Cv2.Ellipse(overlay, rim, yellow, 2, LineTypes.AntiAlias);
        Cv2.DrawMarker(overlay, new Point((int)rim.Center.X, (int)rim.Center.Y), yellow, MarkerTypes.Cross, 16, 2);
        view.Add(3, overlay, $"Радиус {(rim.Size.Width + rim.Size.Height) / 4:F1} пикс.  ·  Лучей {a.Support * 100:F0} %");
        background.CopyTo(overlay);
        foreach (var p in a.BeltHoles) Cv2.Circle(overlay, p, a.HoleRadius, red, 2, LineTypes.AntiAlias);
        view.Add(4, overlay, settings.ExcludeHoles ? $"Найдено отверстий  ·  {a.BeltHoles.Length}" : "Исключение отключено");
        view.Add(5, a.Material, a.ThinFlashRegions > 0
            ? $"{a.Channel}  ·  Слабоконтрастных участков: {a.ThinFlashRegions}"
            : a.ColorThreshold > 0
            ? $"{a.Channel}  ·  Отличие от ленты ≥ {a.ColorThreshold}"
            : $"Тёмный пластик ≤ {a.DarkThreshold}  ·  Блики > {a.LightThreshold}");
        if (a.Failure != null) return view;
        view.Add(6, a.Mask, $"Площадь силуэта  ·  {Cv2.CountNonZero(a.Mask):N0} пикс.²");
        using var final = ImageDrawingService.DrawContour(background, a.Outline);
        // Только справочный показатель Studio. Он не меняет ни контур, ни решение детектора.
        using var outside = a.Mask.Clone();
        var margin = new Size2f(rim.Size.Width + 2 * settings.Tolerance, rim.Size.Height + 2 * settings.Tolerance);
        Cv2.Ellipse(outside, new RotatedRect(rim.Center, margin, rim.Angle), Scalar.Black, -1);
        view.Add(7, final, $"За пределами допуска  ·  {Cv2.CountNonZero(outside):N0} пикс.²");
        view.Status = a.Clipped ? "Контур касается границы области поиска. Проверьте маску." : "Контур крышки построен.";
        return view;
    }

    private void Add(int i, Mat image, string caption)
    {
        Pictures[i] = VisionImages.Write(image);
        Captions[i] = caption;
    }
}
