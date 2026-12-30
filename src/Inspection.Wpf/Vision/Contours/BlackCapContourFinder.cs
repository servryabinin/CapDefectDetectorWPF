using Inspection.Wpf.Vision.Contours.Helpers;
using OpenCvSharp;
using static Inspection.Wpf.Vision.Contours.Helpers.ContourGeometry;

namespace Inspection.Wpf.Vision.Contours;

/// <summary>Чёрные крышки. Выбор способа поиска хранится в рецепте.</summary>
internal sealed class BlackCapContourFinder(DarkContourSettings settings) : CapContourFinder
{
    protected override CapContourResult? FindCore(Mat image)
    {
        using var analysis = Analyze(image);
        if (analysis.Failure != null) return null;
        return new CapContourResult
        {
            Contour = analysis.Outline,
            Mask = analysis.Mask.Clone(),
            Rim = analysis.Rim,
            BeltHoles = analysis.BeltHoles,
            HoleRadius = analysis.HoleRadius,
            Clipped = analysis.Clipped
        };
    }

    // Окно настройки отображает пройденные этапы, даже если итоговый контур не найден.
    public BlackCapAnalysis Analyze(Mat bgr)
    {
        var result = new BlackCapAnalysis();
        try
        {
            if (settings.Adaptive)
                AdaptiveBlackContour.Process(bgr, settings, result);
            else
                ProcessLegacy(bgr, settings, result);
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    // Прежний расчёт сохраняет геометрию уже настроенных рецептов.
    private static void ProcessLegacy(Mat bgr, DarkContourSettings cfg, BlackCapAnalysis result)
    {
        if (bgr.Empty() || bgr.Type() != MatType.CV_8UC3 || Math.Min(bgr.Width, bgr.Height) < 200)
            throw new ArgumentException("Ожидается исходный кадр BGR, 8 бит на канал, от 200 пикселей по каждой оси.");
        var g = result.Smoothed;
        Cv2.CvtColor(bgr, g, ColorConversionCodes.BGR2GRAY);
        int size = 2 * cfg.BlurRadius + 1;
        if (size > 1) Cv2.GaussianBlur(g, g, new Size(size, size), cfg.Sigma);
        var s = new GraySamples(g);
        result.Insert = FindInsert(g, s, cfg, result);
        if (result.Insert is not { } insert)
        {
            RecoverSilhouette(bgr, cfg, result, "Вставка не найдена. Проверьте её радиус и сдвиг порогов на этапе 03.");
            return;
        }
        var profile = BlackCapColorModel.MeasureColor(bgr, insert, cfg);
        result.Contrast = Round(profile.Delta);
        // Внутри алгоритма чёрных крышек выбираем признак, по которому пластик
        // лучше отделяется от ленты. Выбранный в рецепте алгоритм при этом сохраняется.
        bool useColorSignal = profile.Delta >= 11;
        using var signal = new Mat();
        using var edge = new Mat();
        if (useColorSignal)
        {
            result.Channel = profile.Label;
            BlackCapColorModel.MakeSignal(bgr, signal, edge, profile, cfg, size);
            result.ColorThreshold = Math.Clamp(Round(Math.Clamp(profile.Delta * .42, 10, 52)) - cfg.ThresholdBias, 3, 240);
        }
        int edgeThreshold = edge.Empty() ? result.ColorThreshold :
            Math.Max(6, result.ColorThreshold + Round(.42 * .55 * profile.LowDifference));
        var rimSamples = useColorSignal ? new GraySamples(edge.Empty() ? signal : edge) : s;
        if (FitRim(rimSamples, insert, cfg, useColorSignal ? edgeThreshold : null) is not { } fit)
        {
            RecoverSilhouette(bgr, cfg, result, "Обод не найден. Проверьте отношение радиусов и контраст на этапе 04.");
            return;
        }
        var rim = fit.rim;
        result.Rim = rim;
        result.Support = fit.support;
        var c = new Point(Round(rim.Center.X), Round(rim.Center.Y));
        double r = Radius(rim);
        var (dark, light) = useColorSignal ? (0, 0) : Thresholds(s, rim);
        double hole = cfg.HolePercent / 100 * r;
        var holes = cfg.ExcludeHoles
            ? DetectHoles(s, rim, useColorSignal ? 14 : dark + 2, hole, useColorSignal && profile.Weight == 0)
            : [];
        result.HoleRadius = Round(hole + (useColorSignal ? .035 : .02) * r);
        result.BeltHoles = holes;
        using var roi = new Mat(g.Size(), MatType.CV_8UC1, Scalar.Black);
        Cv2.Circle(roi, c, Round(r * 1.61), Scalar.White, -1);
        foreach (var p in holes) Cv2.Circle(roi, p, result.HoleRadius, Scalar.Black, -1);
        if (useColorSignal)
        {
            // Камера видит пластик поверх отверстия. Ограничиваем вычитание внешней стороной обода.
            Cv2.Ellipse(roi, new RotatedRect(rim.Center, new Size2f(rim.Size.Width+3, rim.Size.Height+3),rim.Angle),Scalar.White,-1);
            BlackCapColorModel.ColorMaterial(g, signal, roi, cfg, result, rim);
            ThinFlashRecovery.Recover(bgr, profile, rim, cfg, result);
        }
        else DarkMaterial(bgr, g, s, roi, cfg, result, rim, dark, light, profile);
        Finish(cfg, result, rim, useColorSignal);
    }

    // Светлая вставка видна даже тогда, когда крупный облой перекрывает часть обода.
    private static RotatedRect? FindInsert(Mat g, GraySamples s, DarkContourSettings cfg, BlackCapAnalysis result)
    {
        double scale = Math.Min(s.W, s.H);
        double target = cfg.InsertPercent / 100;
        double ratio = target / .18;
        // Верхние 5 % кадра обычно принадлежат вставке. На светлых кадрах
        // пропускаем уровни, на которых порог выделяет текстуру всей ленты.
        var histogram = new int[256];
        for (int i = 0; i < s.Data.Length; i += 17) histogram[s.Data[i]]++;
        int bright = 255, count = 0;
        while (bright > 0 && (count += histogram[bright]) < s.Data.Length / 340) bright--;
        // Сначала сохраняем выбор основного прохода. При замкнутом блике на ободе
        // вставка становится вложенной белой областью. CComp возвращает и такие
        // области на верхнем уровне, а чёрные отверстия имеют родителя.
        int[] levels = [22, 28, 34, 40, 52, 68, 85, 110, 136, 155, 190, 207, 224, 240, 247];
        return Search(levels, RetrievalModes.External)
            ?? Search(levels, RetrievalModes.CComp)
            ?? Search(IntermediateLevels(levels), RetrievalModes.CComp);

        static IEnumerable<int> IntermediateLevels(int[] levels)
        {
            for (int i = 1; i < levels.Length; i++)
            {
                int step = (levels[i] - levels[i - 1]) / 3;
                yield return levels[i - 1] + step;
                yield return levels[i] - step;
            }
        }

        RotatedRect? Search(IEnumerable<int> thresholds, RetrievalModes mode)
        {
            double best = double.MaxValue;
            RotatedRect? anchor = null;
            using var level = new Mat();
            foreach (int levelBase in thresholds)
            {
                int t = Math.Clamp(levelBase + cfg.InsertBias, 1, 254);
                if (t < .28 * bright || t > bright + 12) continue;
                Cv2.Threshold(g, level, t, 255, ThresholdTypes.Binary);
                Cv2.FindContours(level, out Point[][] contours, out var hierarchy, mode, ContourApproximationModes.ApproxNone);
                for (int i = 0; i < contours.Length; i++)
                {
                    if (hierarchy[i].Parent >= 0) continue;
                    var c = contours[i];
                    if (c.Length < 40 || Cv2.ContourArea(c) / Sq(scale * ratio) is < .052 or > .146) continue;
                    var e = Cv2.FitEllipse(c);
                    double r = Radius(e);
                    if (r / (scale * ratio) is < .145 or > .212 || e.Size.Width < .79 * e.Size.Height) continue;
                    var residuals = new List<double>(c.Length);
                    foreach (var p in c) residuals.Add(Math.Abs(Math.Sqrt(Sq(p.X - e.Center.X) + Sq(p.Y - e.Center.Y)) - r));
                    double score = Quantile(residuals, .80) + .15 * Math.Abs(target * scale - r);
                    if (score >= best || score > scale * .014) continue;
                    best = score;
                    anchor = e;
                    result.InsertThreshold = t;
                }
            }
            return anchor;
        }
    }

    // Блики на облое могут смещать обод наружу. Уточняем положение по нескольким направлениям.
    private static (RotatedRect rim, double support)? FitRim(GraySamples s, RotatedRect insert, DarkContourSettings cfg, int? colorThreshold)
    {
        var c = insert.Center;
        double r = Radius(insert);
        var hits = new List<Point>();
        var distances = new List<double>();
        int d = Math.Max(3, Round(.07 * r));
        for (int a = 0; a < Rays; a++)
        {
            double top = 0;
            int pick = 0;
            for (int k = Round((cfg.RimRatio - .20) * r); k <= Round((cfg.RimRatio + .19) * r); k++)
            {
                if (!s.Inside(Pixel(c, k + d, a)) || !s.Inside(Pixel(c, k - d, a))) continue;
                int v = s.At(Pixel(c, k, a)), l = s.At(Pixel(c, k - d, a)), h = s.At(Pixel(c, k + d, a));
                if (colorThreshold is int gate)
                {
                    // The last material pixel before the belt, not a highlight on the inner thread.
                    if (v >= gate && s.At(Pixel(c, k + 1, a)) < gate && l - h >= cfg.MinRise)
                    {
                        double edge = Math.Min(70, l - h) - .65 * Math.Abs(k - cfg.RimRatio * r);
                        if (edge > top) { top = edge; pick = k; }
                    }
                    continue;
                }
                double score = Math.Min(60, v - l) + .6 * Math.Min(60, v - h) - Math.Abs(k - cfg.RimRatio * r) * .35;
                if (v >= 19 && v - l >= cfg.MinRise && score > top) { top = score; pick = k; }
            }
            if (top < 8) continue;
            hits.Add(Pixel(c, pick, a));
            distances.Add(pick);
        }
        if (hits.Count < .40 * Rays) return null;
        double median = Quantile(distances, .5);
        var rim = new RotatedRect(c, new Size2f((float)(2 * median), (float)(2 * median)), 0);
        foreach (double tolerance in new[] { .139, .093, .062, .047, .039 })
        {
            var inliers = hits.Where(p => Math.Abs(RimDistance(rim, p)) <= r * tolerance).ToArray();
            if (inliers.Length < .32 * Rays) return null;
            rim = Cv2.FitEllipse(inliers);
        }
        double support = hits.Count(p => Math.Abs(RimDistance(rim, p)) <= .04 * r) / (double)Rays;
        if (support < .39 || Radius(rim) / r < cfg.RimRatio - .16 || Radius(rim) / r > cfg.RimRatio + .18 || rim.Size.Width < .84 * rim.Size.Height
           || Sq(c.X - rim.Center.X) + Sq(c.Y - rim.Center.Y) > Sq(.18 * r)) return null;
        return (rim, support);
    }

    private static (int dark, int light) Thresholds(GraySamples s, RotatedRect rim)
    {
        var plastic = new List<double>();
        var belt = new List<double>();
        for (int a = 0; a < Rays; a += 2)
        {
            foreach (var k in new[] { .77, .81, .85, .89 })
            {
                var p = Pixel(rim.Center, k * Radius(rim), a);
                if (s.Inside(p)) plastic.Add(s.At(p));
            }
            foreach (var k in new[] { 1.14, 1.22, 1.30, 1.38 })
            {
                var p = Pixel(rim.Center, k * Radius(rim), a);
                if (s.Inside(p)) belt.Add(s.At(p));
            }
        }
        double black = Quantile(plastic, .25), background = Quantile(belt, .55);
        return (Round(black + Math.Clamp((background - black) * .12, 1, 2)), Round(Math.Max(39, Math.Min(95, Quantile(belt, .90) * 1.48))));
    }

    // Отверстие ленты может касаться крышки. Проверяем видимую дугу и тёмную сердцевину.
    private static Point[] DetectHoles(GraySamples s, RotatedRect rim, int dark, double hole, bool reflective)
    {
        double r = Radius(rim);
        var found = new List<(Point p, double score)>();
        int step = reflective ? 4 : 3;
        for (int y = 0; y < s.H; y += step)
            for (int x = Round(s.W * .36); x < s.W * .62; x += step)
            {
                double d2 = Sq(x - rim.Center.X) + Sq(y - rim.Center.Y);
                if (d2 < Sq(.91 * r) || d2 > Sq(r * 1.82) || Math.Abs(y - rim.Center.Y) < .72 * r) continue;
                if (reflective && d2 > Sq(1.38 * r)) continue;
                if (!reflective && d2 > Sq(1.09 * r) && s.Data[y * s.W + x] > dark - 2) continue;
                int core = 0, arc = 0, available = 0;
                double total = 0;
                var center = new Point2f(x, y);
                for (int a = 0; a < Rays; a += 10)
                {
                    var mid = Pixel(center, .62 * hole, a);
                    if (!s.Inside(mid)) continue;
                    available++;
                    int middle = s.At(mid);
                    if (middle <= dark - 3) core++;
                    var outer = Pixel(center, (reflective ? 1.32 : 1.18) * hole, a);
                    if (!s.Inside(outer)) continue;
                    var inner = Pixel(center, .86 * hole, a);
                    if (Sq(inner.X - rim.Center.X) + Sq(inner.Y - rim.Center.Y) < Sq(1.01 * r)) continue;
                    int inside = Math.Min(s.At(inner),s.At(Pixel(center,.74 * hole,a))), outside = s.At(outer);
                    if (reflective)
                    {
                        // Светлое пятно внутри отверстия может примыкать к крышке.
                        // Проверяем тёмную дугу вокруг пятна, независимо от яркости центра.
                        inside = Math.Min(inside, Math.Min(s.At(Pixel(center,.97 * hole,a)), s.At(Pixel(center,1.05 * hole,a))));
                    }
                    bool arcContrast = reflective
                        ? inside <= .8 * outside && outside >= 18 && outside - inside >= 6
                        : inside <= dark + 2 && outside - inside >= 6 && outside >= dark + 3;
                    if (arcContrast && outside < 55)
                    {
                        arc++;
                        total += Math.Min(16, outside - inside);
                    }
                }
                if ((arc >= 10 && core >= available * .5) || (arc >= 8 && d2 < Sq(1.08 * r)) ||
                    (arc >= 10 && reflective) || (arc >= 7 && available < 32 && core >= available * .65))
                    found.Add((new(x, y), total + arc * 7 + core));
            }
        var keep = new List<Point>();
        foreach (var f in found.OrderByDescending(f => f.score))
        {
            if (keep.Count > 0 && Math.Abs(f.p.X - keep[0].X - .045 * (f.p.Y - keep[0].Y)) > .14 * r) continue;
            if (!keep.Any(q => Math.Abs(q.Y - f.p.Y) < 3.3 * hole)) keep.Add(f.p);
        }
        return keep.ToArray();
    }

    private static void DarkMaterial(Mat bgr, Mat g, GraySamples s, Mat roi, DarkContourSettings cfg, BlackCapAnalysis result, RotatedRect rim,
        int dark, int light, CapColorProfile profile)
    {
        double r = Radius(rim);
        dark = Math.Clamp(Math.Min(dark, 11) + cfg.ThresholdBias, 0, 252);
        result.DarkThreshold = dark;
        result.LightThreshold = light;
        using var ink = new Mat();
        using var glints = new Mat();
        Cv2.Threshold(g, ink, dark, 255, ThresholdTypes.BinaryInv);
        BlackCapColorModel.AddDarkColor(bgr, g, ink, profile, rim, cfg);
        // A textured bright area of the conveyor can exceed the global light
        // threshold. A true specular highlight also rises over its local mean.
        using var local = new Mat();
        int span = Round(.09 * r) * 2 + 1;
        Cv2.Blur(g, local, new Size(span, span));
        Cv2.Subtract(g, local, local);
        Cv2.Threshold(local, local, cfg.GlintContrast, 255, ThresholdTypes.Binary);
        Cv2.Threshold(g, glints, light, 255, ThresholdTypes.Binary);
        Cv2.BitwiseAnd(glints, local, glints);
        Cv2.BitwiseAnd(ink, roi, ink);
        Cv2.BitwiseAnd(glints, roi, glints);
        var body = new RotatedRect(rim.Center, new Size2f(rim.Size.Width + 4, rim.Size.Height + 4), rim.Angle);
        Cv2.Ellipse(ink, body, Scalar.Black, -1);
        foreach (var p in result.BeltHoles) Cv2.Circle(ink, p, result.HoleRadius + Round(.05 * r), Scalar.Black, -1);
        using var despeckle = Disk(.012 * r);
        Cv2.MorphologyEx(ink, ink, MorphTypes.Open, despeckle);
        using var nearby = new Mat();
        int reach = Round(.11 * r) * 2 + 1;
        using var nearKernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(reach, reach));
        Cv2.Dilate(ink, nearby, nearKernel);
        using var weak = new Mat();
        Cv2.Threshold(g, weak, dark + 3, 255, ThresholdTypes.BinaryInv);
        // Dark corners of the vignetted ROI can be as dark as plastic.
        // Allow growth there only where the material or a reflection is clear.
        int side = Round(r * .32);
        using (var left = weak.ColRange(0, side))
        using (var right = weak.ColRange(s.W - side, s.W))
        {
            left.SetTo(Scalar.Black);
            right.SetTo(Scalar.Black);
        }
        Cv2.BitwiseOr(weak, ink, weak);
        Cv2.BitwiseAnd(weak, nearby, weak);
        // Keep highlights that belong to a larger glossy extension.
        Cv2.Dilate(nearby, nearby, nearKernel);
        Cv2.BitwiseAnd(glints, nearby, glints);
        using var grain = Disk(.007 * r);
        Cv2.MorphologyEx(glints, glints, MorphTypes.Open, grain);
        Cv2.BitwiseOr(weak, glints, weak);
        Cv2.BitwiseAnd(weak, roi, result.Material);
        Cv2.Ellipse(result.Material, body, Scalar.White, -1);
    }

    private static void RecoverSilhouette(Mat bgr, DarkContourSettings cfg, BlackCapAnalysis result, string failure)
    {
        double radius = Math.Min(bgr.Width, bgr.Height) * cfg.InsertPercent / 100 * cfg.RimRatio;
        var outline = ColorSilhouette.Find(bgr, cfg, radius, result);
        if (outline is null)
        {
            result.Failure = failure;
            return;
        }
        SmoothOutline(result, outline, radius);
    }

    private static void Finish(DarkContourSettings cfg, BlackCapAnalysis result, RotatedRect rim, bool useColorSignal)
    {
        double r = Radius(rim);
        using var ink = new Mat();
        using var close = Disk(cfg.ClosePercent / 100 * r);
        using var open = Disk(cfg.OpenPercent / 100 * r);
        if (result.ThinFlashRegions > 0) CloseWithMargin(result.Material, ink, close);
        else Cv2.MorphologyEx(result.Material, ink, MorphTypes.Close, close);
        Cv2.MorphologyEx(ink, ink, MorphTypes.Open, open);
        if (!useColorSignal)
        {
            var body = new RotatedRect(rim.Center, new Size2f(rim.Size.Width + 4, rim.Size.Height + 4), rim.Angle);
            foreach (var p in result.BeltHoles) BridgeHole(ink, p, body, Round((cfg.HolePercent / 100 + .044) * Radius(body)));
            Cv2.Ellipse(ink, body, Scalar.White, -1);
        }
        Cv2.FindContours(ink, out Point[][] cc, out _, RetrievalModes.External, ContourApproximationModes.ApproxNone);
        var outline = cc.FirstOrDefault(x => Cv2.PointPolygonTest(x, rim.Center, false) >= 0);
        if (outline is null)
        {
            result.Failure = "Не удалось замкнуть контур на этапе 07.";
            return;
        }
        SmoothOutline(result, outline, r);
    }

    private static void SmoothOutline(BlackCapAnalysis result, Point[] outline, double r)
    {
        var mask = result.Mask;
        mask.Create(result.Smoothed.Size(), MatType.CV_8UC1);
        mask.SetTo(Scalar.Black);
        Cv2.DrawContours(mask, new[] { outline }, 0, Scalar.White, -1);
        // Close only after removing unrelated islands. Closing the whole frame
        // with this larger kernel would bridge the gap to a conveyor hole.
        using var finish = Disk(.07 * r);
        if (result.ThinFlashRegions > 0 || result.Rim is null) CloseWithMargin(mask, mask, finish);
        else Cv2.MorphologyEx(mask, mask, MorphTypes.Close, finish, borderType: BorderTypes.Replicate);
        Cv2.MedianBlur(mask, mask, 5);
        Cv2.FindContours(mask, out Point[][] smooth, out _, RetrievalModes.External, ContourApproximationModes.ApproxNone);
        var main = result.Rim is { } rim
            ? smooth.FirstOrDefault(x => Cv2.PointPolygonTest(x, rim.Center, false) >= 0)
            : smooth.MaxBy(x => Cv2.ContourArea(x));
        if (main is not { Length: >= 5 })
        {
            result.Failure = "Не удалось замкнуть контур на этапе 07.";
            return;
        }
        outline = main;
        if (smooth.Length > 1)
        {
            mask.SetTo(Scalar.Black);
            Cv2.DrawContours(mask, new[] { outline }, 0, Scalar.White, -1);
        }
        result.Clipped = outline.Any(p => p.X == 0 || p.Y == 0 || p.X >= mask.Width - 1 || p.Y >= mask.Height - 1);
        if (result.Rim is { } fitted)
        {
            var c = new Point(Round(fitted.Center.X), Round(fitted.Center.Y));
            result.Clipped |= outline.Any(p => Sq(p.X - c.X) + Sq(p.Y - c.Y) >= Sq(1.60 * r));
        }
        result.Outline = outline;
    }

    // Восстанавливаем силуэт у отверстия по высоте соседних столбцов маски.
    private static void BridgeHole(Mat ink, Point hole, RotatedRect body, int d)
    {
        int sign = hole.Y > body.Center.Y ? 1 : -1;
        int Flank(int x)
        {
            for (int j = d; j >= -2 * d; j--)
            {
                int y = hole.Y + j * sign;
                if ((uint)y < ink.Height && ink.At<byte>(y, x) != 0) return j;
            }
            return -2 * d;
        }
        if (hole.X - d < 0 || hole.X + d >= ink.Width) return;
        int lo = Flank(hole.X - d), hi = Flank(hole.X + d);
        if (lo < -d || hi < -d || Math.Abs(lo - hi) > 1.3 * d) return;
        for (int i = -d; i <= d; i++)
        {
            int cut = Round(lo + (hi - lo) * (i + d) / (2.0 * d));
            int depth = Round(Math.Sqrt(d * d - i * i));
            for (int j = -depth; j <= Math.Min(cut, depth); j++)
            {
                int y = hole.Y + j * sign;
                if ((uint)y < ink.Height) ink.Set(y, hole.X + i, (byte)255);
            }
        }
    }
}
