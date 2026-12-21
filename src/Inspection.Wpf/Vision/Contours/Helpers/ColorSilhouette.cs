using OpenCvSharp;
using static Inspection.Wpf.Vision.Contours.Helpers.ContourGeometry;

namespace Inspection.Wpf.Vision.Contours.Helpers;

// Крышка на боку, смятый обод или крупный облой. Восстанавливаем только
// видимый силуэт, если на кадре достаточно пластика одного оттенка.
internal static class ColorSilhouette
{
    public static Point[]? Find(Mat bgr, DarkContourSettings cfg, double radius, BlackCapAnalysis result)
    {
        double expectedArea = Math.PI * Sq(radius);
        using var blurred = new Mat();
        int size = 2 * cfg.BlurRadius + 1;
        Cv2.GaussianBlur(bgr, blurred, new Size(size, size), cfg.Sigma);
        using var hsv = blurred.CvtColor(ColorConversionCodes.BGR2HSV);
        // На почти чёрных пикселях шум каналов даёт большую насыщенность.
        using var seed = hsv.InRange(new Scalar(0, 125, 32), new Scalar(180, 255, 255));
        if (seed.CountNonZero() < .25 * expectedArea) return null;
        var mean = Cv2.Mean(blurred, seed);
        double[] channels = [mean.Val0, mean.Val1, mean.Val2];
        int high = Array.IndexOf(channels, channels.Max()), low = Array.IndexOf(channels, channels.Min());
        if (channels[high] - channels[low] < 20) return null;

        // Относительный контраст сохраняет затенённую стенку. При близких
        // ведущих каналах усредняем их, чтобы шум ленты не расширял контур.
        using var strong = blurred.ExtractChannel(high);
        using var weak = blurred.ExtractChannel(low);
        int middle = 3 - high - low;
        if (channels[middle] >= .77 * channels[high])
        {
            using var other = blurred.ExtractChannel(middle);
            Cv2.AddWeighted(strong, .5, other, .5, 0, strong);
        }
        using var material = new Mat();
        Cv2.AddWeighted(strong, .61, weak, -1, 0, material);
        Cv2.Threshold(material, material, Math.Max(1, 3 - cfg.ThresholdBias), 255, ThresholdTypes.Binary);
        using var open = Disk(cfg.OpenPercent / 100 * radius);
        Cv2.MorphologyEx(material, material, MorphTypes.Open, open);

        // Блики теряют цвет. Учитываем их лишь рядом с подтверждённым пластиком.
        using var nearby = new Mat();
        using var close = Disk(cfg.ClosePercent / 100 * radius);
        Cv2.Dilate(material, nearby, close);
        using var glints = result.Smoothed.Threshold(channels[high] + cfg.GlintContrast, 255, ThresholdTypes.Binary);
        Cv2.BitwiseAnd(glints, nearby, glints);
        Cv2.BitwiseOr(material, glints, material);
        using var closed = new Mat();
        CloseWithMargin(material, closed, close);
        Cv2.FindContours(closed, out Point[][] blobs, out _, RetrievalModes.External, ContourApproximationModes.ApproxNone);
        var outline = blobs.MaxBy(c => Cv2.ContourArea(c));
        if (outline is null) return null;
        double area = Cv2.ContourArea(outline);
        if (area / expectedArea is < .45 or > 1.8 || area > .65 * bgr.Width * bgr.Height) return null;
        var box = Cv2.BoundingRect(outline);
        if (Math.Min(box.Width, box.Height) < 1.15 * radius || Math.Max(box.Width, box.Height) > 3 * radius ||
            area < .48 * box.Width * box.Height) return null;
        if (result.Insert is { } insert && Cv2.PointPolygonTest(outline, insert.Center, false) < 0) return null;

        // Отсекаем тонкие цветные рамки и скопления бликов с пустой серединой.
        using var filled = new Mat(bgr.Size(), MatType.CV_8UC1, Scalar.Black);
        Cv2.DrawContours(filled, [outline], 0, Scalar.White, -1);
        Cv2.BitwiseAnd(seed, filled, seed);
        if (seed.CountNonZero() < .4 * area) return null;
        Cv2.BitwiseAnd(material, filled, result.Material);
        return outline;
    }
}
