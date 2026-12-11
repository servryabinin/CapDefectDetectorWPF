using OpenCvSharp;

namespace Inspection.Wpf.Vision;

internal sealed class CapOvalityDefectUtils(OvalityDefectSettings settings)
{
    public bool CheckOvality(Mat draw, Point[] contour)
    {
        RotatedRect ellipse = Cv2.FitEllipse(contour);
        float major = Math.Max(ellipse.Size.Width, ellipse.Size.Height);
        float minor = Math.Min(ellipse.Size.Width, ellipse.Size.Height);
        float ratio = major > 0 ? minor / major : 0;
        bool defect = ratio < settings.OvalityThreshold;
        Scalar color = defect ? Scalar.Red : Scalar.Lime;
        Cv2.Ellipse(draw, ellipse, color, 2);
        Cv2.PutText(draw, $"Ratio: {ratio:F5}", new Point(10, 30), HersheyFonts.HersheySimplex, 1, color, 2);
        return defect;
    }
}
