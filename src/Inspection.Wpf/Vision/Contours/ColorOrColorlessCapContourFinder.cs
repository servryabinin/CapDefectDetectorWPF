using Inspection.Wpf.Vision.Contours.Helpers;
using OpenCvSharp;

namespace Inspection.Wpf.Vision.Contours;

/// <summary>Бесцветные и цветные крышки. Коррекция цвета, бинаризация и поиск наибольшего контура.</summary>
internal sealed class ColorOrColorlessCapContourFinder(CapRecipe settings, Action<ContourStage, Mat>? preview = null)
    : CapContourFinder
{
    private readonly CapRecipe recipe = settings with { };

    protected override CapContourResult FindCore(Mat image)
    {
        preview?.Invoke(ContourStage.Original, image);
        using var saturated = SimulateCameraSaturation(image, recipe.CameraSaturation);
        preview?.Invoke(ContourStage.Saturation, saturated);
        using var corrected = CapColorCorrection.Apply(saturated, recipe.CapsColor, recipe.CapType, recipe.Contrast);
        preview?.Invoke(ContourStage.Color, corrected);

        using var channel = new Mat();
        using var filtered = new Mat();
        Cv2.ExtractChannel(corrected, channel, 0);
        Cv2.GaussianBlur(channel, filtered, new Size(recipe.Window, recipe.Window), 4);
        preview?.Invoke(ContourStage.Window, filtered);
        Cv2.Threshold(filtered, channel, 128, 255, ThresholdTypes.Otsu | ThresholdTypes.Binary);
        preview?.Invoke(ContourStage.Binary, channel);

        using var dilation = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(2 * recipe.MorphSize + 1, 2 * recipe.MorphSize + 1));
        using var erosion = Cv2.GetStructuringElement(MorphShapes.Cross, new Size(2 * recipe.MorphSize2 + 1, 2 * recipe.MorphSize2 + 1));
        Cv2.MorphologyEx(channel, filtered, MorphTypes.Dilate, dilation);
        preview?.Invoke(ContourStage.Dilation, filtered);
        using var mask = new Mat();
        Cv2.MorphologyEx(filtered, mask, MorphTypes.Erode, erosion);
        Cv2.MedianBlur(mask, mask, 5);
        preview?.Invoke(ContourStage.Morphology, mask);

        return new CapContourResult
        {
            Contour = CorrectContour(GetMaxContour(mask), recipe.ContourCorrectionColor),
            Mask = mask.Clone()
        };
    }

    private static Mat SimulateCameraSaturation(Mat img, int saturation)
    {
        if (img.Empty())
            throw new ArgumentException("Изображение пустое.", nameof(img));

        float koeff = saturation / 128.0f;

        using Mat hsv = new Mat();
        Cv2.CvtColor(img, hsv, ColorConversionCodes.BGR2HSV);

        unsafe
        {
            byte* data = hsv.DataPointer;
            int total = hsv.Rows * hsv.Cols;

            for (int i = 0; i < total; i++)
            {
                int idx = i * 3;

                float val = data[idx + 1] * koeff;
                data[idx + 1] = (byte)Math.Min(255f, val);
            }
        }

        Mat result = new Mat();
        Cv2.CvtColor(hsv, result, ColorConversionCodes.HSV2BGR);

        return result;
    }

    private static Point[]? GetMaxContour(Mat image)
    {
        Cv2.FindContours(image, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);

        if (contours.Length == 0)
            return null;

        int maxInd = 0;
        double maxArea = 0;

        for (int i = 0; i < contours.Length; i++)
        {
            double area = Cv2.ContourArea(contours[i]);

            if (area > maxArea)
            {
                maxArea = area;
                maxInd = i;
            }
        }

        return contours[maxInd];
    }

    private static Point[]? CorrectContour(Point[]? contour, float threshold)
    {
        if (contour == null || contour.Length < 5)
            return contour;

        RotatedRect ellipse = Cv2.FitEllipse(contour);

        Point2f center = ellipse.Center;
        float a = ellipse.Size.Width / 2f;
        float b = ellipse.Size.Height / 2f;

        List<Point> fixedContour = new(contour.Length);

        foreach (var p in contour)
        {
            float dx = p.X - center.X;
            float dy = p.Y - center.Y;

            float norm = (dx * dx) / (a * a) + (dy * dy) / (b * b);

            if (norm > threshold)
            {
                float scale = 1.0f / (float)Math.Sqrt(norm);

                int nx = (int)(center.X + dx * scale);
                int ny = (int)(center.Y + dy * scale);

                fixedContour.Add(new Point(nx, ny));
            }
            else
            {
                fixedContour.Add(p);
            }
        }

        return fixedContour.ToArray();
    }
}
