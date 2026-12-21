using OpenCvSharp;

namespace Inspection.Wpf.Vision;

internal static partial class CapSegmenter
{
    // У тонкой плёнки цветовой сигнал может быть в несколько раз слабее,
    // чем у стенки. Второй проход ищет тот же оттенок за номинальным ободом.
    private static void RecoverThinFlash(Mat bgr, Profile profile, RotatedRect rim, DarkContourSettings cfg, ContourAnalysis result)
    {
        if (profile.Weight == 0) return;
        int low = profile.Low, high = profile.High, other = 3 - high - low;
        double[] wall = profile.Wall;
        if (Math.Min(wall[high], wall[other]) - wall[low] <
            .55 * (Math.Max(wall[high], wall[other]) - wall[low])) return;

        // Для золотистого пластика два ведущих канала — R и G, ослабленный — B.
        // Используем только измеренный профиль кадра, без списка цветов и рецептов.
        double Chroma(double[] v)
        {
            double average = .5 * (v[high] + v[other]);
            return (average - v[low]) / (average + 3);
        }
        double belt = Chroma(profile.Belt);
        double separation = Chroma(wall) - belt;
        if (separation < .32) return;
        double correction = Math.Clamp(cfg.ThresholdBias * .005, -.1, .1);
        double strong = Math.Clamp(belt + .30 * separation, .41, .5) - correction;
        double weak = Math.Clamp(belt + .16 * separation, .30, .38) - correction;

        double scale = Radius(rim);
        using var filtered = new Mat();
        int n = 2 * Math.Max(1, Round(.02 * scale)) + 1;
        Cv2.Blur(bgr, filtered, new Size(n, n));

        // Линейное неравенство (1-t)·среднее − слабый канал > 3t
        // заменяет деление. Масштаб и смещение сохраняют точность около порога.
        using var coeff = new Mat(1, 4, MatType.CV_32FC1);
        void Select(Mat dst, double t)
        {
            coeff.Set(0, high, (float)(4 * (1 - t)));
            coeff.Set(0, other, (float)(4 * (1 - t)));
            coeff.Set(0, low, -8f);
            coeff.Set(0, 3, (float)(64 - 24 * t));
            Cv2.Transform(filtered, dst, coeff);
            Cv2.Threshold(dst, dst, 64, 255, ThresholdTypes.Binary);
        }
        using var core = new Mat();
        using var envelope = new Mat();
        Select(core, strong);
        Select(envelope, weak);

        // Возле чёрного отверстия отношение каналов нестабильно. Сохраняем
        // окрашенную плёнку над отверстием, даже если его край перекрыт крышкой.
        using var brightness = new Mat();
        coeff.Set(0, high, .5f);
        coeff.Set(0, other, .5f);
        coeff.Set(0, low, 0f);
        coeff.Set(0, 3, 0f);
        Cv2.Transform(filtered, brightness, coeff);
        double ambient = profile.Belt.Average();
        using var band = new Mat(bgr.Size(), MatType.CV_8UC1, Scalar.Black);
        var center = new Point(Round(rim.Center.X), Round(rim.Center.Y));
        Cv2.Circle(band, center, Round(1.52 * scale), Scalar.White, -1);
        float pad = (float)(.066 * scale);
        var inner = new RotatedRect(rim.Center, new Size2f(rim.Size.Width + pad, rim.Size.Height + pad), rim.Angle);
        Cv2.Ellipse(band, inner, Scalar.Black, -1);
        using var valid = new Mat();
        // В тени относительный контраст может вырасти за счёт малого знаменателя.
        // Для подтверждения участка нужна достаточная средняя яркость ведущих каналов.
        Cv2.Threshold(brightness, valid, Math.Max(12, .65 * ambient), 255, ThresholdTypes.Binary);
        Cv2.BitwiseAnd(valid, band, valid);
        Cv2.BitwiseAnd(core, valid, core);
        int required = Round(.006 * Sq(scale));
        if (Cv2.CountNonZero(core) < required) return;
        Cv2.Threshold(brightness, valid, Math.Max(10, .36 * ambient), 255, ThresholdTypes.Binary);
        Cv2.BitwiseAnd(envelope, valid, envelope);
        // В пределах радиуса фильтра у края кадра нет полного окружения.
        // Здесь границу подтверждаем только сильным сигналом.
        int border = n / 2;
        Cv2.Rectangle(band, new Rect(0, 0, band.Width, band.Height), Scalar.Black, 2 * border - 1);
        Cv2.BitwiseAnd(envelope, band, envelope);
        Cv2.BitwiseOr(envelope, core, envelope);
        using var close = Disk(.02 * scale);
        using var open = Disk(.012 * scale);
        CloseWithMargin(envelope, envelope, close);
        Cv2.MorphologyEx(envelope, envelope, MorphTypes.Open, open);
        Cv2.FindContours(envelope, out Point[][] blobs, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);

        using var island = new Mat(band.Size(), MatType.CV_8UC1, Scalar.Black);
        foreach (var blob in blobs)
        {
            var box = Cv2.BoundingRect(blob);
            if (Math.Max(box.Width, box.Height) < .24 * scale || Cv2.ContourArea(blob) < .012 * Sq(scale)) continue;
            if (blob.Min(p => Error(rim, p)) > .12 * scale) continue;
            island.SetTo(Scalar.Black);
            Cv2.DrawContours(island, [blob], 0, Scalar.White, -1);
            using var support = new Mat();
            Cv2.BitwiseAnd(core, island, support);
            if (Cv2.CountNonZero(support) < required) continue;

            // Заполняем разрыв до обода только в направлениях, где есть плёнка.
            // Лучи, не попавшие в этот участок, оставляют прежний силуэт без изменений.
            var sample = new Samples(island);
            Point? previous = null;
            var wedge = new Point[] { center, center, center };
            for (int a = 0; a <= Rays; a++)
            {
                int angle = a % Rays;
                Point? edge = null;
                for (int k = Round(1.53 * scale); k >= Round(.9 * scale); k--)
                {
                    var p = Pixel(rim.Center, k, angle);
                    if (!sample.Inside(p) || sample.At(p) == 0) continue;
                    edge = p;
                    break;
                }
                if (previous is { } p1 && edge is { } p2)
                {
                    wedge[1] = p1;
                    wedge[2] = p2;
                    Cv2.FillConvexPoly(island, wedge, Scalar.White);
                }
                previous = edge;
            }
            Cv2.BitwiseOr(result.Material, island, result.Material);
            result.ThinFlashRegions++;
        }
    }

    // При обычном замыкании расширенный объект может упереться в край кадра,
    // и последующая эрозия уже не восстановит узкую чёрную полоску фона.
    private static void CloseWithMargin(Mat src, Mat dst, Mat kernel)
    {
        int pad = kernel.Width;
        using var padded = new Mat();
        Cv2.CopyMakeBorder(src, padded, pad, pad, pad, pad, BorderTypes.Replicate);
        Cv2.MorphologyEx(padded, padded, MorphTypes.Close, kernel);
        using var middle = new Mat(padded, new Rect(pad, pad, src.Width, src.Height));
        middle.CopyTo(dst);
    }
}
