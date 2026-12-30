using OpenCvSharp;

namespace Inspection.Wpf.Vision;

internal static class ImageDrawingService
{
    public static Mat DrawContour(Mat source, Point[] contour) =>
        Draw(source, [new ImageMark(contour, new Scalar(34, 227, 255), 2)]);

    public static Mat Draw(Mat source, IReadOnlyList<ImageMark> marks)
    {
        var result = source.Clone();
        foreach (var mark in marks)
        {
            if (mark.Filled && mark.Points.Length >= 3)
            {
                using var mask = new Mat(source.Size(), MatType.CV_8UC1, Scalar.Black);
                Cv2.FillPoly(mask, [mark.Points], Scalar.White, LineTypes.AntiAlias);
                if (mark.Holes is not null)
                    foreach (var hole in mark.Holes.Where(points => points.Length >= 3))
                        Cv2.FillPoly(mask, [hole], Scalar.Black, LineTypes.AntiAlias);
                using var tinted = new Mat(source.Size(), source.Type(), mark.Color);
                using var blended = new Mat();
                Cv2.AddWeighted(source, 1 - mark.Opacity, tinted, mark.Opacity, 0, blended);
                blended.CopyTo(result, mask);
            }
        }

        // Заливка следующего детектора не должна скрывать отметки уже найденных дефектов.
        foreach (var mark in marks)
        {
            if (mark.Points.Length >= 2)
                Cv2.Polylines(result, [mark.Points], mark.Closed, mark.Color, mark.Thickness, LineTypes.AntiAlias);
            if (!string.IsNullOrWhiteSpace(mark.Text) && mark.TextOrigin is { } origin)
                Cv2.PutText(result, mark.Text, origin, HersheyFonts.HersheySimplex, 0.65, mark.Color, 2, LineTypes.AntiAlias);
        }
        return result;
    }

    public static Point[] Rectangle(Rect rect) =>
    [
        rect.TopLeft,
        new Point(rect.Right, rect.Top),
        rect.BottomRight,
        new Point(rect.Left, rect.Bottom)
    ];

    public static Point[] Ellipse(RotatedRect ellipse)
    {
        var axes = new Size(Math.Max(1, (int)Math.Round(ellipse.Size.Width / 2)),
            Math.Max(1, (int)Math.Round(ellipse.Size.Height / 2)));
        return Cv2.Ellipse2Poly((Point)ellipse.Center, axes, (int)Math.Round(ellipse.Angle), 0, 360, 5);
    }
}
