using Inspection.Wpf.Vision.Contours;
using Inspection.Wpf.Vision.Contours.Helpers;
using OpenCvSharp;
using static Inspection.Wpf.Vision.Contours.Helpers.ContourGeometry;

namespace Inspection.Wpf.Vision;

/// <summary>Ищет пластик за опорным ободом на исходном кадре. Маска рецепта не используется.</summary>
internal sealed class CapObloyDefectUtils(ObloyDefectSettings settings)
{
    public RotatedRect ReferenceRim(CapContourResult cap)
    {
        if (cap.Rim is { } measured) return measured;

        // Крупный выступ уводит эллипс в свою сторону. Пробуем исключить одну
        // непрерывную дугу и выбираем гипотезу с наибольшей поддержкой контура.
        var points = cap.Contour!;
        Rect box = Cv2.BoundingRect(points);
        var fallback = new RotatedRect(new Point2f(box.X + (box.Width - 1) / 2f, box.Y + (box.Height - 1) / 2f),
            new Size2f(Math.Max(2, box.Width - 1), Math.Max(2, box.Height - 1)), 0);
        bool Plausible(RotatedRect e) =>
            float.IsFinite(e.Angle) && box.Contains((Point)e.Center) &&
            e.Size.Width >= 2 && e.Size.Height >= 2 &&
            Math.Max(e.Size.Width, e.Size.Height) <= 1.6 * Math.Max(box.Width, box.Height);

        var best = fallback;
        double bestScore = -1;
        double tolerance = settings.FitTolerance;
        for (int i = 0; i <= 8; i++)
        {
            int length = i == 0 ? points.Length : points.Length * 2 / 3;
            if (length < 5) break;
            var sample = points;
            if (i > 0)
            {
                sample = new Point[length];
                int start = (i - 1) * points.Length / 8;
                int first = Math.Min(length, points.Length - start);
                Array.Copy(points, start, sample, 0, first);
                Array.Copy(points, 0, sample, first, length - first);
            }
            var ellipse = Cv2.FitEllipse(sample);
            if (!Plausible(ellipse)) continue;
            double score = 0;
            foreach (var p in points)
            {
                double d = RimDistance(ellipse, p) / tolerance;
                score += Math.Max(0, 1 - d * d);
            }
            if (score > bestScore) (best, bestScore) = (ellipse, score);
            if (score >= .94 * points.Length) break;
        }
        var support = points.Where(p => Math.Abs(RimDistance(best, p)) <= tolerance).ToArray();
        if (support.Length >= Math.Max(5, points.Length / 3))
        {
            var refined = Cv2.FitEllipse(support);
            if (Plausible(refined)) best = refined;
        }
        return best;
    }

    public double OuterDistance => settings.EdgeTolerance + settings.CapFlashOffset;

    public static RotatedRect Offset(RotatedRect rim, double distance)
    {
        float scale = (float)Math.Max(.01, 1 + distance / Radius(rim));
        return new RotatedRect(rim.Center, new Size2f(rim.Size.Width * scale, rim.Size.Height * scale), rim.Angle);
    }

    // Две маски одного размера с исходником, чтобы координаты разметки не менялись.
    // material включает внутреннюю полоску, search содержит только зону за допуском.
    public (RotatedRect Rim, string Mode, bool Recovered) BuildMasks(Mat image, CapType type, CapContourResult cap, Mat material, Mat search)
    {
        if (image.Empty() || image.Type() != MatType.CV_8UC3)
            throw new ArgumentException("Для проверки облоя нужен цветной кадр BGR, 8 бит на канал.", nameof(image));
        material.Create(image.Size(), MatType.CV_8UC1);
        search.Create(image.Size(), MatType.CV_8UC1);
        var rim = ReferenceRim(cap);
        var first = Segment(image, type, cap, rim, material, search);

        // Если цветной рецепт захватил только вставку, за ней видно почти
        // сплошное кольцо пластика. Принимаем больший обод только при наличии
        // выраженного перехода к ленте на большинстве лучей.
        if (type == CapType.Colored && cap.Rim is null && rim.Size.Width >= .82 * rim.Size.Height)
        {
            using var outside = new Mat();
            Cv2.BitwiseAnd(material, search, outside);
            if (Cv2.CountNonZero(outside) > .70 * Cv2.CountNonZero(search) && TryOuterRim(image, rim) is { } outer)
            {
                var corrected = Segment(image, type, cap, outer, material, search);
                return (corrected.Rim, corrected.Mode, true);
            }
        }
        return (first.Rim, first.Mode, false);
    }

    private RotatedRect? TryOuterRim(Mat image, RotatedRect insert)
    {
        var cfg = new DarkContourSettings(BlurRadius: settings.BlurRadius);
        // Рецепт может выделить саму вставку или кольцо вокруг неё. Оценку
        // масштаба берём из тех же пропорций кадра, что и при поиске вставки.
        double nominal = Math.Min(image.Width, image.Height) * cfg.InsertPercent / 100 * cfg.RimRatio;
        cfg = cfg with { RimRatio = Math.Clamp(nominal / Radius(insert), 1.25, cfg.RimRatio) };
        var profile = BlackCapColorModel.MeasureColor(image, insert, cfg);
        if (profile.Delta < 11) return null;
        using var signal = new Mat();
        using var edge = new Mat();
        BlackCapColorModel.MakeSignal(image, signal, edge, profile, cfg, 2 * cfg.BlurRadius + 1);
        int threshold = Round(Math.Clamp(profile.Delta * .42, 10, 52));
        if (!edge.Empty()) threshold = Math.Max(6, threshold + Round(.42 * .55 * profile.LowDifference));
        var fit = BlackCapContourFinder.FitRim(new GraySamples(edge.Empty() ? signal : edge), insert, cfg, threshold);
        return fit is { support: >= .60 } found ? found.rim : null;
    }

    private unsafe (RotatedRect Rim, string Mode) Segment(Mat image, CapType type, CapContourResult cap,
        RotatedRect rim, Mat material, Mat search)
    {
        material.SetTo(Scalar.Black);
        search.SetTo(Scalar.Black);
        double radius = Radius(rim);
        var profile = BlackCapColorModel.MeasureColor(image, rim.Center, radius);
        double belt = profile.Belt.Average(), wall = profile.Wall.Average();
        int high = profile.High, low = profile.Low;
        double tint = profile.Belt[high] - profile.Belt[low];
        double colorDelta = profile.Wall[high] - profile.Wall[low] - tint;
        bool dark = type == CapType.Dark && profile.Delta < 11;
        bool color = !dark && type != CapType.Colorless && colorDelta >= 12;
        double fraction = settings.ThresholdPercent / 100.0;
        double contrast = Math.Clamp(Math.Abs(wall - belt) * fraction, 5, 48);
        double darkLimit = Math.Min(wall + 2, .45 * belt) + (.30 - fraction) * 14;
        double glint = belt + settings.GlintContrast;
        double colorLimit = Math.Clamp(colorDelta * fraction, 9, 26);
        int other = high == low ? high : 3 - high - low;
        bool twoChannels = color && profile.Wall[other] - profile.Wall[low] >
            .55 * (profile.Wall[high] - profile.Wall[low]);
        double direction = Math.Sign(wall - belt);

        var bounds = Offset(rim, OuterDistance + settings.FitTolerance + settings.BlurRadius + 2).BoundingRect()
            .Intersect(new Rect(0, 0, image.Width, image.Height));
        using var roi = new Mat(image, bounds);
        using var smooth = new Mat();
        using var highlights = new Mat(image.Size(), MatType.CV_8UC1, Scalar.Black);
        using var tintAverage = new Mat();
        if (twoChannels && settings.BlurRadius > 0)
            Cv2.Blur(roi, tintAverage, new Size(settings.BlurRadius * 2 + 3, settings.BlurRadius * 2 + 3));
        int size = 2 * settings.BlurRadius + 1;
        if (size > 1) Cv2.GaussianBlur(roi, smooth, new Size(size, size), 0);
        var pixels = size > 1 ? smooth : roi;

        // Уравнение повёрнутого эллипса. Считаем отклик только в кольце.
        double angle = rim.Angle * Math.PI / 180, ca = Math.Cos(angle), sa = Math.Sin(angle);
        double a = 4 / Sq(rim.Size.Width), b = 4 / Sq(rim.Size.Height);
        double inner = Sq(Math.Max(0, 1 - settings.InnerMargin / radius));
        double outer = Sq(1 + (OuterDistance + settings.FitTolerance) / radius);
        Span<int> support = stackalloc int[20];
        support.Clear();
        bool hasTint = !tintAverage.Empty();
        double supportBoundary = Sq(1 + settings.FitTolerance / radius);
        for (int y = bounds.Y; y < bounds.Bottom; y++)
        {
            byte* src = (byte*)pixels.Ptr(y - bounds.Y);
            byte* local = hasTint ? (byte*)tintAverage.Ptr(y - bounds.Y) : src;
            byte* mask = (byte*)material.Ptr(y);
            byte* bright = (byte*)highlights.Ptr(y);
            double dy = y - rim.Center.Y;
            for (int x = bounds.X; x < bounds.Right; x++)
            {
                double dx = x - rim.Center.X;
                double d = a * Sq(ca * dx + sa * dy) + b * Sq(-sa * dx + ca * dy);
                if (d < inner || d > outer) continue;
                byte* p = src + 3 * (x - bounds.X);
                double gray = (p[0] + p[1] + p[2]) / 3.0;
                bool plastic;
                if (dark) plastic = gray <= darkLimit;
                else if (color)
                {
                    // У тонкой плёнки в тени слабый абсолютный контраст,
                    // но сохраняется отношение ведущего канала к слабому.
                    double chroma = (p[high] - p[low]) * settings.ColorGain;
                    plastic = chroma >= colorLimit + Math.Max(0, tint);
                    if (twoChannels && !plastic)
                    {
                        byte* q = local + 3 * (x - bounds.X);
                        double leading = .5 * (q[high] + q[other]);
                        plastic = leading >= 10 && (leading - q[low]) * settings.ColorGain >=
                            Math.Max(5, (leading + 3) * (fraction + .04));
                    }
                }
                else plastic = (gray - belt) * direction >= contrast;
                if (plastic)
                {
                    mask[x] = 255;
                    if (d > 1 && d <= supportBoundary)
                    {
                        int bin = (int)(radius * (Math.Sqrt(d) - 1));
                        if ((uint)bin < support.Length) support[bin]++;
                    }
                }
                else if (gray >= glint) bright[x] = 255;
            }
        }
        // Отражение в отверстии ленты само по себе не подтверждает наличие пластика.
        using var near = new Mat();
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(7, 7));
        Cv2.Dilate(material, near, kernel);
        Cv2.BitwiseAnd(highlights, near, highlights);
        Cv2.BitwiseOr(material, highlights, material);

        // Размытие и цветной ореол могут расширить весь обод. Поправку
        // ограничиваем допуском и требуем поддержки большей части периметра
        // в каждой полоске шириной 1 пиксель. Локальный выступ её не сдвигает.
        int shift = 0;
        while (shift < support.Length && support[shift] > .60 * Math.Tau * (radius + shift))
            shift++;
        if (shift > 0) rim = Offset(rim, Math.Min(settings.FitTolerance, shift));
        Cv2.Ellipse(search, Offset(rim, OuterDistance), Scalar.White, -1);
        Cv2.BitwiseAnd(material, search, material);
        Cv2.Ellipse(search, Offset(rim, settings.EdgeTolerance), Scalar.Black, -1);
        foreach (var p in cap.BeltHoles)
        {
            Cv2.Circle(material, p, cap.HoleRadius, Scalar.Black, -1);
            Cv2.Circle(search, p, cap.HoleRadius, Scalar.Black, -1);
        }
        return (rim, dark ? "Тёмный пластик" : color ? "Цветовой контраст" : "Яркость");
    }

    public void Extract(Mat material, Mat search, RotatedRect rim, Mat candidates)
    {
        // Проверяем связь с ободом ДО удаления допуска. Заливка нужна только
        // для проверки связности, её пиксели не добавляются к площади выступа.
        using var connected = material.Clone();
        Cv2.Ellipse(connected, Offset(rim, settings.ConnectionGap), Scalar.White, -1);
        Cv2.FloodFill(connected, (Point)rim.Center, Scalar.All(128), out _, flags: FloodFillFlags.Link8);
        Cv2.InRange(connected, Scalar.All(128), Scalar.All(128), connected);
        Cv2.BitwiseAnd(connected, material, candidates);
        Cv2.BitwiseAnd(candidates, search, candidates);

        // Число белых пикселей, включая выступы толщиной в один пиксель.
        // Контурная площадь таких объектов может быть нулевой.
        if (settings.NoiseContourArea > 1)
        {
            foreach (var (points, area) in Components(candidates))
                if (area < settings.NoiseContourArea)
                    Cv2.FloodFill(candidates, points[0], Scalar.Black, out _, flags: FloodFillFlags.Link8);
        }
        if (settings.KernelSize > 1)
        {
            using var kernel = Cv2.GetStructuringElement(settings.MorphShape, new Size(settings.KernelSize, settings.KernelSize));
            Cv2.MorphologyEx(candidates, candidates, settings.MorphType, kernel, iterations: settings.MorphIterations);
            Cv2.BitwiseAnd(candidates, search, candidates);
        }
    }

    private static IEnumerable<(Point[] Points, int Area)> Components(Mat mask)
    {
        using var copy = mask.Clone();
        Cv2.FindContours(mask, out Point[][] contours, out var hierarchy, RetrievalModes.CComp, ContourApproximationModes.ApproxNone);
        for (int i = 0; i < contours.Length; i++)
        {
            if (hierarchy[i].Parent >= 0) continue;
            Point[] points = contours[i];
            int pixels = Cv2.FloodFill(copy, points[0], Scalar.Black, out _, flags: FloodFillFlags.Link8);
            yield return (points, pixels);
        }
    }

    public List<(Point[] Points, int Area, double Height, double Length)> Analyze(Mat candidates, RotatedRect rim)
    {
        var found = new List<(Point[], int, double, double)>();
        foreach (var (points, area) in Components(candidates))
        {
            if (area < settings.MinAreaObloy) continue;
            double height = points.Max(p => RimDistance(rim, p));
            if (height < settings.MinHeight) continue;

            // Вычитаем наибольший угловой промежуток, в том числе через границу ±π.
            var angles = Array.ConvertAll(points, p => Math.Atan2(p.Y - rim.Center.Y, p.X - rim.Center.X));
            Array.Sort(angles);
            double gap = Math.Tau + angles[0] - angles[^1];
            for (int i = 1; i < angles.Length; i++)
                gap = Math.Max(gap, angles[i] - angles[i - 1]);
            double length = 1 + (Math.Tau - gap) * Radius(rim);
            if (length >= settings.MinArcLength) found.Add((points, area, height, length));
        }
        return found;
    }
}
