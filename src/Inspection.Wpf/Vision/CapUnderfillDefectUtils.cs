using System.Numerics;
using MathNet.Numerics.IntegralTransforms;
using OpenCvSharp;
using Point = OpenCvSharp.Point;

namespace Inspection.Wpf.Vision
{
    internal sealed class CapUnderfillDefectUtils
    {

        private readonly byte _capsColor;
        private readonly CapType _capType;
        private readonly CapContrast _contrast;

        private readonly double _coefCapRadiusUnderFill;

        private readonly double _rectHeightCoef;
        private readonly int _innerOffset;

        private readonly int _underfillRectWidth;

        private readonly double _corrugationsCountForUnderFill;


        private readonly double[] _sinTable;
        private readonly double[] _cosTable;

        public CapUnderfillDefectUtils(UnderfillDefectSettings settings)
        {
            _capsColor = settings.CapsColor;
            _capType = settings.CapType;
            _contrast = settings.Contrast;

            _coefCapRadiusUnderFill = settings.CoefCapRadiusUnderFill;
            _rectHeightCoef = settings.RectHeightCoef;
            _innerOffset = settings.InnerOffset;

            _underfillRectWidth = settings.UnderfillRectWidth;
            _sinTable = new double[_underfillRectWidth];
            _cosTable = new double[_underfillRectWidth];
            double dTheta = 2 * Math.PI / _underfillRectWidth;
            for (int i = 0; i < _underfillRectWidth; i++)
            {
                _sinTable[i] = Math.Sin(i * dTheta);
                _cosTable[i] = Math.Cos(i * dTheta);
            }

            _corrugationsCountForUnderFill = settings.CorrugationsCountForUnderFill;
        }

        public Mat CreateCorrectedImage(Mat image)
        {
            try
            {
                Mat result = image.Clone();

                bool colored = _capType == CapType.Colored;
                bool lowContrast = colored && _contrast == CapContrast.Low;
                bool highContrast = colored && _contrast == CapContrast.High;
                CapContourUtils.NonlinearBackgroundDecolorization(result, _capsColor, colored, lowContrast, highContrast);

                return result;
            }
            catch (Exception ex)
            {
                VisionDiagnostics.Log(ex, "CapUnderFillUtils - ошибка коррекции цвета");
                throw;
            }
        }

        public Mat CreateGray(Mat image)
        {
            try
            {
                Mat gray = new Mat();
                Cv2.CvtColor(image, gray, ColorConversionCodes.BGR2GRAY);

                return gray;
            }
            catch (Exception ex)
            {
                VisionDiagnostics.Log(ex, "CapUnderFillUtils - ошибка создания grayscale");
                throw;
            }
        }

        public (RotatedRect outerEllipse, RotatedRect innerEllipse) CreateEllipses(Point[] contour)
        {
            try
            {
                RotatedRect outerEllipse = Cv2.FitEllipse(contour);
                Size2f innerSize = new Size2f((float)(outerEllipse.Size.Width * _coefCapRadiusUnderFill), (float)(outerEllipse.Size.Height * _coefCapRadiusUnderFill));
                RotatedRect innerEllipse = new RotatedRect(outerEllipse.Center, innerSize, outerEllipse.Angle);

                return (outerEllipse, innerEllipse);
            }
            catch (Exception ex)
            {
                VisionDiagnostics.Log(ex, "CapUnderFillUtils - ошибка построения эллипсов");
                throw;
            }
        }

        public int CalculateRectHeight(RotatedRect ellipse)
        {
            return (int)(Math.Max(ellipse.Size.Width, ellipse.Size.Height) * _rectHeightCoef);
        }

        public Mat CreateCrownMask(Mat image, RotatedRect outerEllipse, RotatedRect innerEllipse)
        {
            try
            {
                Mat mask = Mat.Zeros(image.Size(), MatType.CV_8UC1);
                Cv2.Ellipse(mask, outerEllipse, Scalar.White, -1);
                Cv2.Ellipse(mask, innerEllipse, Scalar.Black, -1);

                return mask;
            }
            catch (Exception ex)
            {
                VisionDiagnostics.Log(ex, "CapUnderFillUtils - ошибка создания crown mask");

                throw;
            }
        }

        public Mat ApplyMask(Mat gray, Mat mask)
        {
            try
            {
                Mat result = new Mat();
                Cv2.BitwiseAnd(gray, gray, result, mask);
                return result;
            }
            catch (Exception ex)
            {
                VisionDiagnostics.Log(ex, "CapUnderFillUtils - ошибка применения маски");

                throw;
            }
        }


        public Mat CreateStripe(
            Mat maskedGray,
            RotatedRect outerEllipse,
            RotatedRect innerEllipse,
            int rectHeight)
        {
            try
            {
                Mat stripe = new Mat(rectHeight, _underfillRectWidth, MatType.CV_8UC1);
                float outerRadius = (float)(Math.Max(outerEllipse.Size.Width, outerEllipse.Size.Height) / 2);
                float innerRadius = (float)(Math.Max(innerEllipse.Size.Width, innerEllipse.Size.Height) / 2);
                float meanRadius = (outerRadius + innerRadius) / 2;
                Point center = new Point((int)outerEllipse.Center.X, (int)outerEllipse.Center.Y);
                GetStripeImg(maskedGray, stripe, _sinTable, _cosTable, center, (int)meanRadius, maskedGray.Width, maskedGray.Height, _underfillRectWidth, rectHeight, _innerOffset);

                return stripe;
            }
            catch (Exception ex)
            {
                VisionDiagnostics.Log(ex, "CapUnderFillUtils - ошибка создания stripe");

                throw;
            }
        }

        public float[] BuildSignal(Mat stripe, int rectHeight)
        {
            try
            {
                float[] signal = new float[_underfillRectWidth];
                GetWStatistics(stripe, signal, _underfillRectWidth, rectHeight);
                return signal;
            }
            catch (Exception ex)
            {
                VisionDiagnostics.Log(ex, "CapUnderFillUtils - ошибка построения сигнала");
                throw;
            }
        }

        public void DrawResult(Mat drawFrame, RotatedRect ellipse, bool defect)
        {
            try
            {
                Scalar color = defect ? new Scalar(0, 0, 255) : new Scalar(0, 255, 0);
                Cv2.Ellipse(drawFrame, ellipse, color, 2);
            }
            catch (Exception ex)
            {
                VisionDiagnostics.Log(ex, "CapUnderFillUtils - ошибка рисования результата");
            }
        }


        public bool AnalyzeUnderfillFFT(float[] signal)
        {
            try
            {
                if (signal == null || signal.Length < _underfillRectWidth)
                    return false;

                float[] data = new float[_underfillRectWidth];
                Array.Copy(signal, data, _underfillRectWidth);

                double mean = 0;
                for (int i = 0; i < _underfillRectWidth; i++)
                    mean += data[i];
                mean /= _underfillRectWidth;

                for (int i = 0; i < _underfillRectWidth; i++)
                    data[i] -= (float)mean;

                Complex[] complexData = new Complex[_underfillRectWidth];
                for (int i = 0; i < _underfillRectWidth; i++)
                    complexData[i] = new Complex(data[i], 0);

                Fourier.Forward(complexData);

                int minHarmonic = (int)Math.Max(1, _corrugationsCountForUnderFill - 2);

                int maxHarmonic = (int)Math.Min(_underfillRectWidth / 2, _corrugationsCountForUnderFill + 2);

                double maxMagnitude = 0;
                int maxIndex = minHarmonic;

                for (int i = minHarmonic; i <= maxHarmonic; i++)
                {
                    double magnitude = complexData[i].Magnitude;
                    if (magnitude > maxMagnitude)
                    {
                        maxMagnitude = magnitude;
                        maxIndex = i;
                    }
                }

                bool result;

                if (maxIndex >= _corrugationsCountForUnderFill - 1 && maxIndex <= _corrugationsCountForUnderFill + 1)
                {
                    result = false;
                }
                else
                {
                    result = true;
                }

                return result;
            }
            catch (Exception ex)
            {
                VisionDiagnostics.Log(ex, "AnalyzeUnderfillFFT - ошибка FFT");
                throw;
            }
        }

        public static void GetWStatistics(Mat src, float[] dst, int w, int h)
        {
            Array.Clear(dst, 0, dst.Length);

            unsafe
            {
                byte* srcPtr = (byte*)src.DataPointer;
                fixed (float* dstPtr = dst)
                {
                    for (int j = 0; j < h; j++)
                    {
                        byte* rowPtr = srcPtr + j * w;
                        for (int i = 0; i < w; i++)
                            dstPtr[i] += rowPtr[i];
                    }
                }
            }
        }

        public static void GetStripeImg(
            Mat src,
            Mat dst,
            double[] sinTable,
            double[] cosTable,
            Point center,
            int radius,
            int w,
            int h,
            int width,
            int height,
            int innerOffset)
        {
            int hr = radius - height;

            for (int j = 0; j < height; j++)
            {
                int r = hr + j + innerOffset;

                for (int i = 0; i < width; i++)
                {
                    double x = sinTable[i] * r + center.X;
                    double y = cosTable[i] * r + center.Y;

                    dst.Set<byte>(j, i, Bilinear8Bit(src, x, y, w, h));
                }
            }
        }

        public static byte Bilinear8Bit(Mat img, double x, double y, int w, int h)
        {
            int u = (int)x;
            int v = (int)y;

            if (u < 0 || v < 0 || u >= w - 1 || v >= h - 1)
                return 0;

            double dx = x - u;
            double dy = y - v;

            byte p1 = img.At<byte>(v, u);
            byte p2 = img.At<byte>(v, u + 1);
            byte p3 = img.At<byte>(v + 1, u);
            byte p4 = img.At<byte>(v + 1, u + 1);

            double interpolated =
                (1 - dx) * (1 - dy) * p1 +
                dx * (1 - dy) * p2 +
                (1 - dx) * dy * p3 +
                dx * dy * p4;

            return (byte)Math.Round(interpolated);
        }
    }
}
