using OpenCvSharp;
using static Inspection.Wpf.Vision.Contours.Helpers.ContourGeometry;

namespace Inspection.Wpf.Vision.Contours.Helpers;

/// <summary>Порог и границу оцениваем на текущем кадре. Выступы ищет отдельный детектор облоя.</summary>
internal static class AdaptiveBlackContour
{
    // Для эллипса нужны как минимум пять точек.
    private const int EllipsePoints = 5;

    public static void Process(Mat image, DarkContourSettings cfg, BlackCapAnalysis a)
    {
        if (image.Empty() || image.Type() != MatType.CV_8UC3)
            throw new ArgumentException("Ожидается исходный кадр BGR, 8 бит на канал.");
        Cv2.CvtColor(image, a.Smoothed, ColorConversionCodes.BGR2GRAY);
        int size = 2 * cfg.BlurRadius + 1;
        if (cfg.BlurRadius > 0) Cv2.GaussianBlur(a.Smoothed, a.Smoothed, new Size(size, size), cfg.Sigma);
        double expected = Math.Min(image.Width, image.Height) * cfg.InsertPercent / 100;
        a.Insert = FindInsert(a, expected, cfg);
        if (a.Insert is { } insert && TryBody(image, insert, cfg, a)) return;

        // Смятая или повёрнутая на бок крышка может не иметь видимого круглого обода.
        // В этом случае сохраняем фактическую форму и не подставляем окружность.
        double radius = expected * cfg.RimRatio;
        var outline = ColorSilhouette.Find(image, cfg, radius, a);
        if (outline is null)
        {
            a.Failure = a.Insert is null ? "Вставка не найдена. Проверьте радиус и сдвиг порогов."
                : "Обод не найден. Проверьте отношение радиусов, контраст и минимальную долю обода.";
            return;
        }
        a.Mask.Create(image.Size(), MatType.CV_8UC1);
        a.Mask.SetTo(Scalar.Black);
        Cv2.DrawContours(a.Mask, [outline], 0, Scalar.White, -1);
        Finish(a, cfg);
    }

    private static RotatedRect? FindInsert(BlackCapAnalysis a, double expected, DarkContourSettings cfg)
    {
        var gray = a.Smoothed;
        // Отсчитываем от светлого конца гистограммы площади дисков, соответствующих
        // размеру вставки. Разброс размеров ограничиваем половиной ширины стенки.
        const int levels = byte.MaxValue + 1;
        using var hist = new Mat();
        Cv2.CalcHist([gray], [0], null, hist, 1, [levels], [new Rangef(0, levels)]);
        int Level(double radius)
        {
            double count = Math.PI * Sq(radius);
            for (int i = byte.MaxValue; i > 0; i--)
            {
                count -= hist.At<float>(i);
                if (count <= 0) return i - 1;
            }
            return 0;
        }

        double span = expected * (cfg.RimRatio - 1) / 2;
        using var mask = new Mat();
        int otsu = Round(Cv2.Threshold(gray, mask, 0, byte.MaxValue, ThresholdTypes.Otsu));
        int low = Level(expected + span), high = Level(expected - span);
        int target = Level(expected);
        int[] candidates = [otsu, target, low, high, (target + low) / 2, (high + target) / 2];
        double best = double.PositiveInfinity;
        RotatedRect? selected = null;
        foreach (int t in candidates.Select(v => Math.Clamp(v + cfg.InsertBias, 0, byte.MaxValue - 1)).Distinct())
        {
            Cv2.Threshold(gray, mask, t, byte.MaxValue, ThresholdTypes.Binary);
            Cv2.FindContours(mask, out Point[][] contours, out var hierarchy, RetrievalModes.CComp, ContourApproximationModes.ApproxSimple);
            for (int i = 0; i < contours.Length; i++)
            {
                var c = contours[i];
                if (hierarchy[i].Parent >= 0 || c.Length < EllipsePoints) continue;
                var box = Cv2.BoundingRect(c);
                if (Math.Abs(box.Width / 2.0 - expected) > span || Math.Abs(box.Height / 2.0 - expected) > span) continue;
                var e = Cv2.FitEllipse(c);
                if (!Valid(e, gray) || Math.Abs(e.Size.Width / 2 - expected) > span ||
                    Math.Abs(e.Size.Height / 2 - expected) > span) continue;
                double r = Radius(e);
                // Расхождение с площадью диска штрафует незамкнутые дуги.
                double score = Math.Abs(r - expected) + Math.Abs(e.Size.Width - e.Size.Height) / 2
                    + Math.Abs(r - Math.Sqrt(Cv2.ContourArea(c) / Math.PI));
                if (score >= best || score > span) continue;
                best = score;
                selected = e;
                a.InsertThreshold = t;
            }
        }
        return selected;
    }

    private static bool Valid(RotatedRect e, Mat image) =>
        e.Size.Width > 0 && e.Size.Height > 0 && float.IsFinite(e.Angle) &&
        e.Center.X >= 0 && e.Center.X < image.Width && e.Center.Y >= 0 && e.Center.Y < image.Height;

    private static double Median(double[] values)
    {
        Array.Sort(values);
        return (values[values.Length / 2] + values[(values.Length - 1) / 2]) / 2;
    }

    private static double Mad(double[] values, double median) =>
        Median(Array.ConvertAll(values, value => Math.Abs(value - median)));

    private static bool TryBody(Mat image, RotatedRect insert, DarkContourSettings cfg, BlackCapAnalysis a)
    {
        double inner = Radius(insert);
        double expected = inner * cfg.RimRatio;
        double span = (expected - inner) / 2;
        var center = insert.Center;
        // Парные пробы посередине стенки и на таком же расстоянии снаружи.
        var wall = new List<Vec3b>(Rays);
        var belt = new List<Vec3b>(Rays);
        var grayWall = new List<double>(Rays);
        var grayBelt = new List<double>(Rays);
        var gray = new GraySamples(a.Smoothed);
        for (int angle = 0; angle < Rays; angle++)
        {
            var p = Pixel(center, expected - span, angle);
            var q = Pixel(center, expected + span, angle);
            if (!gray.Inside(p) || !gray.Inside(q)) continue;
            wall.Add(image.At<Vec3b>(p.Y, p.X));
            belt.Add(image.At<Vec3b>(q.Y, q.X));
            grayWall.Add(gray.At(p));
            grayBelt.Add(gray.At(q));
        }
        if (belt.Count < EllipsePoints) return false;
        // Яркостный или разностный канал выбираем по изменению относительно шума ленты.
        var delta = new double[3];
        var noise = new double[3];
        for (int ch = 0; ch < delta.Length; ch++)
        {
            var outside = belt.Select(v => (double)v[ch]).ToArray();
            double background = Median(outside);
            noise[ch] = Mad(outside, background);
            delta[ch] = Median(wall.Select(v => (double)v[ch]).ToArray()) - background;
        }
        int high = Array.IndexOf(delta, delta.Max()), low = Array.IndexOf(delta, delta.Min());
        bool contrast = delta[high] > noise[high] && delta[high] >= cfg.MinRise;
        bool subtract = contrast && delta[low] < -noise[low];
        double beltBrightness = Median(grayBelt.ToArray()), plastic = Median(grayWall.ToArray());
        var samples = gray;
        int edgeThreshold = 0;
        using var signal = new Mat();
        if (contrast)
        {
            a.Channel = subtract ? $"{"BGR"[high]} − {"BGR"[low]}" : "BGR"[high].ToString();
            Cv2.ExtractChannel(image, signal, high);
            int size = 2 * cfg.BlurRadius + 1;
            if (cfg.BlurRadius > 0) Cv2.GaussianBlur(signal, signal, new Size(size, size), cfg.Sigma);
            // У блестящей кромки R, G и B почти совпадают. Для локализации
            // используем яркий канал, для маски сохраняем цветовой контраст.
            samples = new GraySamples(signal);
            double wallHigh = Median(wall.Select(v => (double)v[high]).ToArray());
            double beltHigh = Median(belt.Select(v => (double)v[high]).ToArray());
            edgeThreshold = Math.Clamp(Round((wallHigh + beltHigh) / 2) - cfg.ThresholdBias, 1, byte.MaxValue);
            if (subtract)
            {
                using var second = image.ExtractChannel(low);
                if (cfg.BlurRadius > 0) Cv2.GaussianBlur(second, second, new Size(size, size), cfg.Sigma);
                Cv2.Subtract(signal, second, signal);
            }
            double Level(List<Vec3b> points) => Median(points.Select(v => (double)v[high] - (subtract ? v[low] : 0)).ToArray());
            double inside = Level(wall), outside = Level(belt);
            a.Contrast = Round(inside - outside);
            a.ColorThreshold = Math.Clamp(Round((inside + outside) / 2) - cfg.ThresholdBias, 1, byte.MaxValue);
        }
        else
        {
            a.DarkThreshold = Math.Clamp(Round((beltBrightness + plastic) / 2) + cfg.ThresholdBias, 0, byte.MaxValue);
            a.LightThreshold = Math.Min(byte.MaxValue, Round(beltBrightness) + cfg.GlintContrast);
        }

        var hits = new List<Point>(Rays);
        int step = cfg.BlurRadius + 1;
        for (int angle = 0; angle < Rays; angle++)
        {
            double best = double.NegativeInfinity;
            Point? pick = null;
            for (int k = Round(expected - span); k <= Round(expected + span); k++)
            {
                var left = Pixel(center, k - step, angle);
                var right = Pixel(center, k + step, angle);
                if (!samples.Inside(left) || !samples.Inside(right)) continue;
                var p = Pixel(center, k, angle);
                int l = samples.At(left), v = samples.At(p), h = samples.At(right);
                int rise;
                if (contrast)
                {
                    if (v < edgeThreshold || samples.At(Pixel(center, k + 1, angle)) >= edgeThreshold) continue;
                    rise = l - h;
                }
                else
                {
                    if (v < beltBrightness || l > a.DarkThreshold && v < a.LightThreshold) continue;
                    rise = v - l;
                }
                if (rise < cfg.MinRise) continue;
                double score = rise / (1 + Sq((k - expected) / span));
                if (score <= best) continue;
                pick = contrast ? p : Pixel(center, k + 1, angle);
                best = score;
            }
            if (pick is { } point) hits.Add(point);
        }
        if (!Fit(hits, insert, expected, span, cfg, a)) return false;
        var rim = a.Rim!.Value;
        double radius = Radius(rim);
        a.HoleRadius = Round(radius * cfg.HolePercent / 100);
        if (cfg.ExcludeHoles) a.BeltHoles = Holes(a.Smoothed, rim, a.HoleRadius, beltBrightness);
        // Форма берётся с кадра. Подогнанный эллипс задаёт геометрию зоны поиска облоя.
        BuildMask(a, cfg, hits, span, signal);
        return true;
    }

    // Удаляем точки, не согласующиеся с остальными. Оценка масштаба через
    // MAD для нормального шума, универсальный порог sqrt(2 ln N). Один пиксель
    // оставляем на округление координат. На каждом повторе выборка уменьшается.
    private static bool Fit(List<Point> hits, RotatedRect insert, double expected, double span,
        DarkContourSettings cfg, BlackCapAnalysis a)
    {
        const double normalUpperQuartile = 0.6744897501960817;
        int required = Math.Max(EllipsePoints, (int)Math.Ceiling(Rays * cfg.MinSupportPercent / 100.0));
        if (hits.Count < required) return false;
        var distances = hits.Select(p => Math.Sqrt(Sq(p.X - insert.Center.X) + Sq(p.Y - insert.Center.Y))).ToArray();
        float diameter = (float)(2 * Median(distances));
        var rim = new RotatedRect(insert.Center, new Size2f(diameter, diameter), 0);
        bool fitted = false;
        while (hits.Count >= required)
        {
            var errors = hits.Select(p => RimDistance(rim, p)).ToArray();
            double median = Median(errors);
            double sigma = Mad(errors, median) / normalUpperQuartile;
            double tolerance = Math.Max(1, sigma * Math.Sqrt(2 * Math.Log(hits.Count)));
            int removed = hits.RemoveAll(p => Math.Abs(RimDistance(rim, p) - median) > tolerance);
            if (hits.Count < required) return false;
            if (fitted && removed == 0)
            {
                // На слишком широком разбросе точек обод неотличим от стенки.
                if (tolerance > span) return false;
                break;
            }
            rim = Cv2.FitEllipse(hits);
            fitted = true;
            if (!Valid(rim, a.Smoothed) || Math.Abs(rim.Size.Width / 2 - expected) > span ||
                Math.Abs(rim.Size.Height / 2 - expected) > span ||
                Sq(rim.Center.X - insert.Center.X) + Sq(rim.Center.Y - insert.Center.Y) > Sq(span)) return false;
        }
        a.Rim = rim;
        a.Support = hits.Count / (double)Rays;
        return true;
    }

    private static Point[] Holes(Mat gray, RotatedRect rim, int radius, double background)
    {
        if (radius <= 0) return [];
        using var dark = new Mat();
        Cv2.Threshold(gray, dark, Round(background / 2), byte.MaxValue, ThresholdTypes.BinaryInv);
        Cv2.Ellipse(dark, rim, Scalar.Black, -1);
        Cv2.FindContours(dark, out Point[][] blobs, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        var found = new List<Point>();
        var arcs = new List<Point>();
        // Оцениваем размер по видимой части. Контур может быть усечён крышкой,
        // а описанная окружность — захватывать тени вплоть до углов квадрата.
        double minRadius = radius / Math.Sqrt(2);
        double maxRadius = Math.Sqrt(2) * radius;
        foreach (var blob in blobs)
        {
            var box = Cv2.BoundingRect(blob);
            if (Math.Max(box.Width, box.Height) < radius) continue;
            Cv2.MinEnclosingCircle(blob, out Point2f center, out float r);
            if (r < minRadius || r > maxRadius) continue;
            var point = new Point(Round(center.X), Round(center.Y));
            double distance = RimDistance(rim, point);
            if (distance < -radius) continue;
            // У обода остаётся только дуга. Принимаем её, если другие
            // отверстия подтверждают положение ряда вдоль ленты.
            if (distance <= radius) arcs.Add(point);
            else if (Cv2.ContourArea(blob) >= Sq(radius)) found.Add(point);
        }
        var aligned = arcs.Where(p => found.Any(q => Math.Abs(q.X - p.X) <= 2 * radius)).ToArray();
        return [.. found, .. aligned];
    }

    private static void BuildMask(BlackCapAnalysis a, DarkContourSettings cfg, List<Point> hits, double span, Mat signal)
    {
        var rim = a.Rim!.Value;
        double radius = Radius(rim);
        if (signal.Empty())
        {
            a.Material.Create(a.Smoothed.Size(), MatType.CV_8UC1);
            a.Material.SetTo(Scalar.Black);
        }
        else
        {
            Cv2.InRange(signal, Scalar.All(a.ColorThreshold), Scalar.White, a.Material);
            using var band = new Mat(a.Smoothed.Size(), MatType.CV_8UC1, Scalar.Black);
            var axes = new Size2f(rim.Size.Width + (float)(2 * span), rim.Size.Height + (float)(2 * span));
            Cv2.Ellipse(band, new RotatedRect(rim.Center, axes, rim.Angle), Scalar.White, -1);
            foreach (var hole in a.BeltHoles)
                Cv2.Circle(band, hole, a.HoleRadius, Scalar.Black, -1);
            Cv2.BitwiseAnd(a.Material, band, a.Material);
        }
        // На тёмной стенке между бликами может пропасть целая дуга. Замыкание
        // такой дуги отрезком срезает часть крышки. У цветного материала в этих
        // местах уже есть маска по цвету, в том числе у смятых крышек.
        var polygon = signal.Empty() ? InterpolateDarkRim(hits, rim) : hits.ToArray();
        Cv2.FillPoly(a.Material, [polygon], Scalar.White);
        using var open = Disk(cfg.OpenPercent / 100 * radius);
        using var close = Disk(cfg.ClosePercent / 100 * radius);
        Cv2.MorphologyEx(a.Material, a.Mask, MorphTypes.Open, open);
        CloseWithMargin(a.Mask, a.Mask, close);
        Finish(a, cfg);
    }

    // В координатах эллипса обод становится единичной окружностью. Измеренные
    // точки сохраняем, в пропусках интерполируем их отклонения по углу.
    private static Point[] InterpolateDarkRim(List<Point> hits, RotatedRect rim)
    {
        double angle = rim.Angle * Math.PI / 180;
        var (sin, cos) = Math.SinCos(angle);
        double a = rim.Size.Width / 2, b = rim.Size.Height / 2;
        (double Angle, double Radius) Polar(Point p)
        {
            double x = p.X - rim.Center.X, y = p.Y - rim.Center.Y;
            double u = (x * cos + y * sin) / a, v = (y * cos - x * sin) / b;
            return (Math.Atan2(v, u), Math.Sqrt(u * u + v * v));
        }

        var polygon = new List<Point>(Rays);
        var previous = Polar(hits[^1]);
        foreach (var hit in hits)
        {
            var current = Polar(hit);
            double arc = Math.IEEERemainder(current.Angle - previous.Angle, Math.Tau);
            int steps = Round(arc * Rays / Math.Tau);
            for (int j = 1; j < steps; j++)
            {
                double t = (double)j / steps;
                double radius = previous.Radius + t * (current.Radius - previous.Radius);
                var (s, c) = Math.SinCos(previous.Angle + t * arc);
                double u = radius * a * c, v = radius * b * s;
                polygon.Add(new Point(Round(rim.Center.X + u * cos - v * sin),
                    Round(rim.Center.Y + u * sin + v * cos)));
            }
            polygon.Add(hit);
            previous = current;
        }
        return polygon.ToArray();
    }

    private static void Finish(BlackCapAnalysis a, DarkContourSettings cfg)
    {
        if (cfg.MedianRadius > 0) Cv2.MedianBlur(a.Mask, a.Mask, 2 * cfg.MedianRadius + 1);
        Cv2.FindContours(a.Mask, out Point[][] parts, out _, RetrievalModes.External, ContourApproximationModes.ApproxNone);
        var outline = a.Rim is { } rim
            ? parts.FirstOrDefault(c => Cv2.PointPolygonTest(c, rim.Center, false) >= 0)
            : parts.MaxBy(c => Cv2.ContourArea(c));
        if (outline is not { Length: >= EllipsePoints })
        {
            a.Failure = "Не удалось замкнуть контур на этапе 07.";
            return;
        }
        a.Mask.SetTo(Scalar.Black);
        Cv2.DrawContours(a.Mask, [outline], 0, Scalar.White, -1);
        a.Outline = outline;
        a.Clipped = outline.Any(p => p.X == 0 || p.Y == 0 || p.X == a.Mask.Width - 1 || p.Y == a.Mask.Height - 1);
    }
}
