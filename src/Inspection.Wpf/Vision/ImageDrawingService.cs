using OpenCvSharp;

namespace Inspection.Wpf.Vision;

internal sealed record ImageMark(Point[] Points, Scalar Color, int Thickness = 2, bool Closed = true);

internal static class ImageDrawingService
{
    public static Mat Draw(Mat source, IEnumerable<ImageMark> marks)
    {
        var result = source.Clone();
        foreach (var mark in marks)
        {
            if (mark.Points.Length >= 2)
                Cv2.Polylines(result, [mark.Points], mark.Closed, mark.Color, mark.Thickness, LineTypes.AntiAlias);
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
