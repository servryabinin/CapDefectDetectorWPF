using Inspection.Wpf.Vision.Contours.Helpers;
using OpenCvSharp;

namespace Inspection.Wpf.Vision;

/// <summary>Ищет облой на исходном кадре. Из рецепта берём только геометрию.</summary>
internal sealed class CapObloyDefectUtils(ObloyDefectSettings settings)
{
    public (RotatedRect Inner, RotatedRect Outer) BuildBand(CapContourResult cap, Mat band)
    {
        var rim = cap.Rim ?? Cv2.FitEllipse(cap.Contour!);
        RotatedRect Expand(double distance) => new(rim.Center,
            new Size2f(rim.Size.Width + (float)(2 * distance), rim.Size.Height + (float)(2 * distance)), rim.Angle);

        var inner = Expand(settings.RimOffset);
        var outer = Expand(settings.RimOffset + settings.SearchWidth);
        band.SetTo(Scalar.Black);
        Cv2.Ellipse(band, outer, Scalar.White, -1);
        Cv2.Ellipse(band, inner, Scalar.Black, -1);
        foreach (var hole in cap.BeltHoles)
            Cv2.Circle(band, hole, cap.HoleRadius, Scalar.Black, -1);
        return (inner, outer);
    }

    public void Binarize(Mat image, CapType type, Mat band, Mat binary, DetectorPreview? preview = null)
    {
        using var smooth = new Mat();
        int size = 2 * settings.BlurRadius + 1;
        if (settings.BlurRadius > 0)
            Cv2.GaussianBlur(image, smooth, new Size(size, size), 0);
        var pixels = settings.BlurRadius > 0 ? smooth : image;
        preview?.Invoke(DetectorStage.FlashBlur, pixels, settings.BlurRadius == 0 ? "Без сглаживания" : $"Окно {size} × {size} пикс.");

        var mode = settings.ResolveMode(type);
        int threshold = settings.GetThreshold(type);
        using var channel = new Mat();
        if (mode == ObloyMode.Color)
        {
            using var hsv = pixels.CvtColor(ColorConversionCodes.BGR2HSV);
            Cv2.ExtractChannel(hsv, channel, 1); // S — насыщенность
        }
        else Cv2.CvtColor(pixels, channel, ColorConversionCodes.BGR2GRAY);

        if (mode == ObloyMode.Dark)
            Cv2.InRange(channel, Scalar.Black, Scalar.All(threshold), binary);
        else
            Cv2.InRange(channel, Scalar.All(threshold), Scalar.White, binary);
        Cv2.BitwiseAnd(binary, band, binary);
        preview?.Invoke(DetectorStage.FlashBinary, binary, mode switch
        {
            ObloyMode.Dark => $"Яркость ≤ {threshold}",
            ObloyMode.Light => $"Яркость ≥ {threshold}",
            _ => $"Насыщенность ≥ {threshold}"
        });
    }

    public List<Point[]> Analyze(Mat binary, out int largestArea)
    {
        largestArea = 0;
        var found = new List<Point[]>();
        using var copy = binary.Clone();
        Cv2.FindContours(binary, out Point[][] contours, out var hierarchy, RetrievalModes.CComp, ContourApproximationModes.ApproxSimple);
        for (int i = 0; i < contours.Length; i++)
        {
            if (hierarchy[i].Parent >= 0) continue;
            // Считаем пиксели, чтобы не потерять выступы толщиной в один пиксель.
            var points = contours[i];
            int area = Cv2.FloodFill(copy, points[0], Scalar.Black, out _, flags: FloodFillFlags.Link8);
            largestArea = Math.Max(largestArea, area);
            if (area >= settings.MinAreaObloy) found.Add(points);
        }
        return found;
    }
}
