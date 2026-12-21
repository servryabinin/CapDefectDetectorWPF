using OpenCvSharp;

namespace Inspection.Wpf.Vision;

internal static partial class CapSegmenter
{
    // Координаты образцов берём относительно найденной вставки, а не центра кадра.
    // Медиана подавляет печать, блики, отверстия ленты и локальные выступы.
    private readonly record struct Profile(int High, int Low, double Weight, double Offset, double Delta,
        double LowBelt, double LowDifference, double[] Belt, double[] Wall)
    {
        public string Label => Weight == 0 ? Channel(High) : $"{Channel(High)} − {Channel(Low)}";
        private static string Channel(int c) => c switch { 0 => "B", 1 => "G", _ => "R" };
    }

    private static Profile MeasureColor(Mat bgr, RotatedRect insert, DarkContourSettings cfg)
    {
        double radius = Radius(insert) * cfg.RimRatio;
        double[] Sample(double[] distances)
        {
            var b = new List<double>();
            var g = new List<double>();
            var r = new List<double>();
            for (int a = 0; a < Rays; a += 3)
            foreach (double f in distances)
            {
                var p = Pixel(insert.Center, radius * f, a);
                if ((uint)p.X >= bgr.Width || (uint)p.Y >= bgr.Height) continue;
                Vec3b v = bgr.At<Vec3b>(p.Y, p.X);
                b.Add(v.Item0);
                g.Add(v.Item1);
                r.Add(v.Item2);
            }
            if (b.Count < 20) return [0, 0, 0];
            return [Q(b, .5), Q(g, .5), Q(r, .5)];
        }
        var cap = Sample([.74, .78, .82, .86]);
        var belt = Sample([1.16, 1.22, 1.28, 1.34]);
        double[] diff = [cap[0]-belt[0], cap[1]-belt[1], cap[2]-belt[2]];
        int high = Array.IndexOf(diff, diff.Max()), low = Array.IndexOf(diff, diff.Min());
        // Если один канал темнее фона, вычитание усиливает цветовой контраст.
        double weight = diff[low] < -5 && low != high && diff[high] > 4 ? 1 : 0;
        return new(high, low, weight, belt[high] - weight * belt[low], diff[high] - weight * diff[low], belt[low], diff[low], belt, cap);
    }

    // У тёмного пластика и затенённой ленты яркость иногда совпадает.
    // Исключаем общую для трёх каналов яркость и измеряем сдвиг оттенка от
    // ленты к пластику. Нулю соответствует лента, единице — образец пластика.
    private static void AddDarkColor(Mat bgr, Mat gray, Mat ink, Profile profile, RotatedRect rim, DarkContourSettings cfg)
    {
        // Пересчитываем оттенок по всей стенке уже после точной локализации обода.
        // При разнице в 3–5 единиц сдвиг узкого кольца выборки меняет результат.
        double radius = Radius(rim);
        var center = new Point(Round(rim.Center.X), Round(rim.Center.Y));
        using var ring = new Mat(gray.Size(), MatType.CV_8UC1, Scalar.Black);
        Cv2.Circle(ring, center, Round(.85 * radius), Scalar.White, -1);
        Cv2.Circle(ring, center, Round(.75 * radius), Scalar.Black, -1);
        var wall = Cv2.Mean(bgr, ring);
        double[] difference = [wall.Val0 - profile.Belt[0], wall.Val1 - profile.Belt[1], wall.Val2 - profile.Belt[2]];
        double mean = difference.Average();
        double[] axis = difference.Select(v => v - mean).ToArray();
        double norm2 = axis.Sum(Sq);
        if (norm2 < 6) return;
        using var coeff = new Mat(1, 4, MatType.CV_32FC1);
        double zero = 0;
        for (int j = 0; j < 3; j++)
        {
            double w = 100 * axis[j] / norm2;
            coeff.Set(0, j, (float)w);
            zero += w * profile.Belt[j];
        }
        // Если простое обесцвечивание ленты уже даёт отклик пластика,
        // тень под ободом неотличима по этому признаку. Оставляем яркость и блики.
        if (-zero >= 80) return;
        coeff.Set(0, 3, (float)(64 - zero));
        using var score = new Mat();
        int size = 2 * Round(.023 * radius) + 1;
        Cv2.Blur(bgr, score, new Size(size, size));
        Cv2.Transform(score, score, coeff);
        Cv2.Threshold(score, score, Math.Clamp(64 + 65 - 2 * cfg.ThresholdBias, 64, 230), 255, ThresholdTypes.Binary);
        using var dim = new Mat();
        Cv2.Threshold(gray, dim, profile.Belt.Average() + cfg.ThresholdBias, 255, ThresholdTypes.BinaryInv);
        Cv2.BitwiseAnd(score, dim, score);
        using var clean = Disk(.025 * radius);
        Cv2.MorphologyEx(score, score, MorphTypes.Open, clean);
        Cv2.BitwiseOr(ink, score, ink);
    }

    private static void MakeSignal(Mat bgr, Mat signal, Mat edge, Profile profile, DarkContourSettings cfg, int size)
    {
        using var high = new Mat();
        using var low = new Mat();
        Cv2.ExtractChannel(bgr, high, profile.High);
        Cv2.ExtractChannel(bgr, low, profile.Low);
        Cv2.AddWeighted(high, 1, low, -profile.Weight, -profile.Offset, signal);
        if (size > 1) Cv2.GaussianBlur(signal, signal, new Size(size, size), cfg.Sigma);
        // На глянцевом ободе каналы выравниваются. Для локализации края
        // сохраняем вклад яркости, а для выделения облоя оставляем цветовую разность.
        if (profile.Weight > 0)
        {
            Cv2.AddWeighted(high, 1, low, -.45, -profile.Offset - .55 * profile.LowBelt, edge);
            if (size > 1) Cv2.GaussianBlur(edge, edge, new Size(size, size), cfg.Sigma);
        }
    }

    private static void ColorMaterial(Mat gray, Mat signal, Mat roi, DarkContourSettings cfg, ContourAnalysis result, RotatedRect rim)
    {
        double r = Radius(rim);
        using var seed = new Mat();
        Cv2.Threshold(signal, seed, result.ColorThreshold - 1, 255, ThresholdTypes.Binary);
        // Участки слабого контраста и блики учитываем только рядом с материалом.
        using var expanded = new Mat();
        using var kernel = Disk(.025 * r);
        Cv2.Dilate(seed, expanded, kernel);
        using var weak = new Mat();
        Cv2.Threshold(signal, weak, Math.Max(6, .62 * result.ColorThreshold), 255, ThresholdTypes.Binary);
        using var local = new Mat();
        int n = 2 * Round(.09 * r) + 1;
        Cv2.Blur(gray, local, new Size(n, n));
        Cv2.Subtract(gray, local, local);
        Cv2.Threshold(local, local, cfg.GlintContrast, 255, ThresholdTypes.Binary);
        Cv2.BitwiseOr(weak, local, weak);
        Cv2.BitwiseAnd(weak, expanded, weak);
        Cv2.BitwiseOr(weak, seed, weak);
        Cv2.BitwiseAnd(weak, roi, result.Material);
        // Поддерживаем только центр, наружную границу определяют пиксели кадра.
        Cv2.Circle(result.Material, new Point(Round(rim.Center.X), Round(rim.Center.Y)), Round(.67 * r), Scalar.White, -1);
        using var grain = Disk(.02 * r);
        Cv2.MorphologyEx(result.Material, result.Material, MorphTypes.Open, grain);
        // Сначала убираем изолированные блики. Иначе замыкание приклеивает к
        // крышке яркое отражение внутри отверстия конвейера.
        Cv2.FindContours(result.Material, out Point[][] blobs, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        var main = blobs.FirstOrDefault(b => Cv2.PointPolygonTest(b, rim.Center, false) >= 0);
        result.Material.SetTo(Scalar.Black);
        if (main != null) Cv2.DrawContours(result.Material, [main], 0, Scalar.White, -1);
    }
}
