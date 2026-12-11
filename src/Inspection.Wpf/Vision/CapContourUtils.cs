using OpenCvSharp;
using Point = OpenCvSharp.Point;
using Size = OpenCvSharp.Size;

namespace Inspection.Wpf.Vision
{
    internal sealed class CapContourUtils : IDisposable
    {
        private const byte GREEN_THRESHOLD = 40;
        private readonly CapRecipe recipe;
        private readonly Mat _element1;
        private readonly Mat _element2;

        public CapContourUtils(CapRecipe settings)
        {
            recipe = settings with { };
            int dilation = recipe.MorphSize;
            int erosion = recipe.MorphSize2;
            _element1 = Cv2.GetStructuringElement(MorphShapes.Rect,
                new Size(2 * dilation + 1, 2 * dilation + 1), new Point(dilation, dilation));
            _element2 = Cv2.GetStructuringElement(MorphShapes.Cross,
                new Size(2 * erosion + 1, 2 * erosion + 1), new Point(erosion, erosion));
        }

        #region Общий метод по нахождению контура
        public CapContourResult? GetCapContour(Mat gray, Mat image, Action<ContourStage, Mat>? preview = null)
        {
            if (gray.Empty() || image.Empty())
                return null;

            preview?.Invoke(ContourStage.Original, image);
            var result = recipe.CapType == CapType.Dark ? GetBlackOrBrownContour(image, preview) : GetColorCapContour(image, preview);
            if (preview is not null)
            {
                using var draw = image.Clone();
                if (result.Contour is { Length: > 0 } contour)
                    Cv2.Polylines(draw, [contour], true, Scalar.Red, 2);
                preview(ContourStage.Corrected, draw);
            }
            return result;
        }

        private CapContourResult GetColorCapContour(Mat image, Action<ContourStage, Mat>? preview)
        {
            using Mat sat = ApplySaturationStep(image, recipe.CameraSaturation);
            preview?.Invoke(ContourStage.Saturation, sat);
            using Mat caps = ApplyCapsColorStep(sat, recipe.CapsColor, recipe.CapType, recipe.Contrast);
            preview?.Invoke(ContourStage.Color, caps);
            Mat[] channels = ApplyWindowStep(caps, recipe.Window);
            using var blue = channels[0];
            using var green = channels[1];
            using var red = channels[2];
            preview?.Invoke(ContourStage.Window, green);
            ApplyMorphologyStep(channels, _element1, _element2);
            preview?.Invoke(ContourStage.Morphology, red);
            return new CapContourResult
            {
                Contour = CorrectContour(GetMaxContour(red), recipe.ContourCorrectionColor),
                Blur2 = red.Clone()
            };
        }

        private CapContourResult GetBlackOrBrownContour(Mat image, Action<ContourStage, Mat>? preview)
        {
            using Mat sat = ApplySaturationStep(image, recipe.CameraSaturationBlackOrBrown);
            preview?.Invoke(ContourStage.Saturation, sat);
            using Mat gray = ApplyGrayStep(sat);
            using Mat blurred = ApplyMedianStep(gray, recipe.MedianFilter);
            preview?.Invoke(ContourStage.Median, blurred);
            using Mat edges = ApplyCannyStep(blurred, recipe.CannyThreshold);
            preview?.Invoke(ContourStage.Canny, edges);
            return new CapContourResult
            {
                Contour = CorrectContour(ApplyEllipseStep(edges), recipe.ContourCorrectionBlackOrBrown),
                Blur2 = edges.Clone()
            };
        }
        #endregion

        #region Методы для нахождения цветных крышек
        public Mat ApplyCapsColorStep(Mat input, byte capsColor, CapType type, CapContrast contrast)
        {
            Mat result = input.Clone();

            NonlinearBackgroundDecolorization(result, capsColor, type == CapType.Colored,
                type == CapType.Colored && contrast == CapContrast.Low,
                type == CapType.Colored && contrast == CapContrast.High);

            return result;
        }

        public Mat[] ApplyWindowStep(Mat input, int window)
        {
            Mat[] channels;

            Cv2.Split(input, out channels);

            Cv2.GaussianBlur(channels[0], channels[1], new Size(window, window), 4);

            return channels;
        }

        public void ApplyMorphologyStep(Mat[] channels, Mat element1, Mat element2)
        {
            Cv2.Threshold(channels[1], channels[0], 128, 255, ThresholdTypes.Otsu | ThresholdTypes.Binary);
            Cv2.MorphologyEx(channels[0], channels[1], MorphTypes.Dilate, element1);
            Cv2.MorphologyEx(channels[1], channels[2], MorphTypes.Erode, element2);
            Cv2.MedianBlur(channels[2], channels[2], 5);
        }

        public Point[]? GetMaxContour(Mat image)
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

        public static void NonlinearBackgroundDecolorization(Mat img, byte nWhite, bool isColored, bool isYellowCap, bool isGreenColor)
        {
            if (img.Empty() || img.Type() != MatType.CV_8UC3)
                throw new ArgumentException("Ожидается 3-канальное 8-битное изображение.");

            int total = img.Rows * img.Cols * 3;

            unsafe
            {
                byte* data = (byte*)img.DataPointer;

                // 1️ Выбеливание, если крышка не зелёная
                if (!isGreenColor)
                {
                    for (int i = 0; i < total; i++)
                    {
                        int val = (255 * data[i]) / nWhite;
                        if (val > 255) val = 255;
                        data[i] = (byte)val;
                    }
                }
                else
                {
                    // 2️ Ветка для зелёных крышек — как в C++-коде
                    for (int i = 0; i < total; i += 3)
                    {
                        data[i + 1] = (byte)Math.Abs(
                            data[i + 1] - ((data[i] + data[i + 2]) >> 1)
                        );
                    }
                }

                // 3 Если крышка цветная
                if (isColored)
                {
                    for (int i = 0; i < total; i += 3)
                    {
                        if (!isGreenColor)
                        {
                            if (isYellowCap)
                            {
                                data[i] = (byte)((3 * data[i + 2] + data[i + 1]) >> 2);
                            }
                            else
                            {
                                data[i] = (byte)Math.Abs(data[i] - ((data[i + 1] + data[i + 2]) >> 1));
                            }
                        }
                        else
                        {
                            // Для зелёных крышек — бинаризация по синему каналу
                            if (data[i + 1] < GREEN_THRESHOLD)
                            {
                                data[i] = (byte)0x00;
                            }
                            else
                            {
                                data[i] = (byte)0xFF;
                            }
                        }

                    }
                }
            }
        }
        #endregion

        #region Методы для нахождения черных/коричневых крышек
        public Mat ApplyGrayStep(Mat input)
        {
            Mat gray = new Mat();
            Cv2.CvtColor(input, gray, ColorConversionCodes.BGR2GRAY);
            return gray;
        }

        public Mat ApplyMedianStep(Mat input, int medianFilter)
        {
            Mat result = input.Clone();
            Cv2.MedianBlur(result, result, medianFilter);
            return result;
        }

        public Mat ApplyCannyStep(Mat input, int cannyThreshold)
        {
            Mat result = input.Clone();
            Cv2.Canny(result, result, cannyThreshold, 255);
            return result;
        }

        public Point[]? ApplyEllipseStep(Mat image)
        {
            Cv2.FindContours(image, out Point[][] contours, out _, RetrievalModes.List, ContourApproximationModes.ApproxSimple);

            var allPoints = new List<Point>();

            foreach (var cnt in contours)
                allPoints.AddRange(cnt);

            if (allPoints.Count < 5)
                return null;

            Point[] hull = Cv2.ConvexHull(allPoints.ToArray());

            if (hull.Length < 5)
                return hull;

            RotatedRect ellipse = Cv2.FitEllipse(hull);

            return Cv2.Ellipse2Poly((Point)ellipse.Center, new Size((int)(ellipse.Size.Width / 2), (int)(ellipse.Size.Height / 2)), (int)ellipse.Angle, 0, 360, 1);
        }
        #endregion

        #region Общие методы
        public Mat ApplySaturationStep(Mat input, int saturation)
        {
            return SimulateCameraSaturation(input, saturation);
        }

        public static Mat SimulateCameraSaturation(Mat img, int saturation)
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

        public Point[]? CorrectContour(Point[]? contour, float threshold)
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
        #endregion

        #region Освобождение памяти
        public void Dispose()
        {
            _element1.Dispose();
            _element2.Dispose();
        }
        #endregion
    }
}
