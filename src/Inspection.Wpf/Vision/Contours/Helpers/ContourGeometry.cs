using OpenCvSharp;

namespace Inspection.Wpf.Vision.Contours.Helpers;

internal static class ContourGeometry
{
    public const int Rays = 360;
    private static readonly double[] Cos = Enumerable.Range(0, Rays).Select(i => Math.Cos(i * Math.PI / 180)).ToArray();
    private static readonly double[] Sin = Enumerable.Range(0, Rays).Select(i => Math.Sin(i * Math.PI / 180)).ToArray();
    public static int Round(double v) => (int)Math.Round(v);
    public static double Sq(double x) => x * x;
    public static double Radius(RotatedRect e) => (e.Size.Width + e.Size.Height) * 0.25;
    public static Point Pixel(Point2f c, double r, int a) => new(Round(c.X + r * Cos[a]), Round(c.Y + r * Sin[a]));
    public static double Quantile(List<double> vs, double fraction)
    {
        vs.Sort();
        return vs[Round((vs.Count - 1) * fraction)];
    }

    public static double RimDistance(RotatedRect e, Point p)
    {
        double a = e.Angle * Math.PI / 180, ca = Math.Cos(a), sa = Math.Sin(a);
        double x = p.X - e.Center.X, y = p.Y - e.Center.Y;
        return Radius(e) * (Math.Sqrt(Sq((ca * x + sa * y) * 2 / e.Size.Width) + Sq((-sa * x + ca * y) * 2 / e.Size.Height)) - 1);
    }

    public static Mat Disk(double radius)
    {
        int n = radius <= 0 ? 1 : Math.Max(1, Round(radius)) * 2 + 1;
        return Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(n, n));
    }

    // При обычном замыкании расширенный объект может упереться в край кадра,
    // и последующая эрозия уже не восстановит узкую чёрную полоску фона.
    public static void CloseWithMargin(Mat src, Mat dst, Mat kernel)
    {
        int pad = kernel.Width;
        using var padded = new Mat();
        Cv2.CopyMakeBorder(src, padded, pad, pad, pad, pad, BorderTypes.Replicate);
        Cv2.MorphologyEx(padded, padded, MorphTypes.Close, kernel);
        using var middle = new Mat(padded, new Rect(pad, pad, src.Width, src.Height));
        middle.CopyTo(dst);
    }
}
