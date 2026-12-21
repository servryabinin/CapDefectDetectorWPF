using OpenCvSharp;
using Point = OpenCvSharp.Point;
using Size = OpenCvSharp.Size;

namespace Inspection.Wpf.Vision
{
    internal sealed class CapContourUtils
    {
        private const byte GREEN_THRESHOLD = 40;
        private readonly CapRecipe recipe;
        public CapContourUtils(CapRecipe settings) => recipe = settings with { };

        public CapContourResult? GetCapContour(Mat image, Action<ContourStage, Mat>? preview = null)
        {
            if (image.Empty()) return null;

            preview?.Invoke(ContourStage.Original, image);
            if (recipe.Algorithm == RecipeAlgorithm.Color)
                return GetColorCapContour(image, preview);

            using var analysis = CapSegmenter.Segment(image, recipe.Dark);
            if (analysis.Failure != null) return null;
            return new CapContourResult
            {
                Contour = analysis.Outline,
                Mask = analysis.Mask.Clone(),
                Clipped = analysis.Clipped
            };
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
            using var dilation = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(2 * recipe.MorphSize + 1, 2 * recipe.MorphSize + 1));
            using var erosion = Cv2.GetStructuringElement(MorphShapes.Cross, new Size(2 * recipe.MorphSize2 + 1, 2 * recipe.MorphSize2 + 1));
            ApplyMorphologyStep(channels, dilation, erosion, preview);
            preview?.Invoke(ContourStage.Morphology, red);
            return new CapContourResult
            {
                Contour = CorrectContour(GetMaxContour(red), recipe.ContourCorrectionColor),
                Mask = red.Clone()
            };
        }


        #region Методы для нахождения цветных крышек
        public Mat ApplyCapsColorStep(Mat input, byte capsColor, CapType type, CapContrast contrast)
        {
            Mat result = input.Clone();

            NonlinearBackgroundDecolorization(result, capsColor, type, contrast);

            return result;
        }

        public Mat[] ApplyWindowStep(Mat input, int window)
        {
            Mat[] channels;

            Cv2.Split(input, out channels);

            Cv2.GaussianBlur(channels[0], channels[1], new Size(window, window), 4);

            return channels;
        }

        private static void ApplyMorphologyStep(Mat[] channels, Mat element1, Mat element2, Action<ContourStage, Mat>? preview)
        {
            Cv2.Threshold(channels[1], channels[0], 128, 255, ThresholdTypes.Otsu | ThresholdTypes.Binary);
            preview?.Invoke(ContourStage.Binary, channels[0]);
            Cv2.MorphologyEx(channels[0], channels[1], MorphTypes.Dilate, element1);
            preview?.Invoke(ContourStage.Dilation, channels[1]);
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

        public static void NonlinearBackgroundDecolorization(Mat img, byte nWhite, CapType capType, CapContrast contrast)
        {
            if (img.Empty() || img.Type() != MatType.CV_8UC3)
                throw new ArgumentException("Ожидается 3-канальное 8-битное изображение.");
            if (nWhite == 0)
                throw new ArgumentOutOfRangeException(nameof(nWhite), "Порог коррекции должен быть больше нуля.");

            bool isColored = capType == CapType.Colored;
            bool isYellowCap = isColored && contrast == CapContrast.Low;
            bool isGreenColor = isColored && contrast == CapContrast.High;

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

    }
}
