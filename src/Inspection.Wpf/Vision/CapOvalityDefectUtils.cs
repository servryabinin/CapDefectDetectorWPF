using OpenCvSharp;

namespace Inspection.Wpf.Vision;

internal sealed class CapOvalityDefectUtils(OvalityDefectSettings settings)
{
    public bool CheckOvality(Point[] contour, out RotatedRect ellipse, out double ratio)
    {
        ellipse = Cv2.FitEllipse(contour);
        float major = Math.Max(ellipse.Size.Width, ellipse.Size.Height);
        float minor = Math.Min(ellipse.Size.Width, ellipse.Size.Height);
        ratio = major > 0 ? minor / major : 0;
        return ratio < settings.OvalityThreshold;
    }
}
