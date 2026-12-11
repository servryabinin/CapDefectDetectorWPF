using System;
using OpenCvSharp;
using Point = OpenCvSharp.Point;
using Size = OpenCvSharp.Size;

namespace Inspection.Wpf.Vision
{
    internal sealed class CapObloyDefectUtils : IDisposable
    {
        private readonly double _capFlashOffset;
        private readonly double _noiseContourArea;
        private readonly int _morphIterations;
        private readonly MorphShapes _morphShape;
        private readonly MorphTypes _morphType;
        private readonly int _kernelSize;
        private readonly double _minAreaObloy;

        private readonly Mat _elementMask;

        public CapObloyDefectUtils(ObloyDefectSettings settings)
        {
            _capFlashOffset = settings.CapFlashOffset;
            _noiseContourArea = settings.NoiseContourArea;
            _kernelSize = settings.KernelSize;
            _morphShape = settings.MorphShape;
            _morphType = settings.MorphType;
            _morphIterations = settings.MorphIterations;
            _minAreaObloy = settings.MinAreaObloy;

            _elementMask = Cv2.GetStructuringElement(
                _morphShape,
                new Size(_kernelSize, _kernelSize),
                new Point(_kernelSize / 2, _kernelSize / 2));
        }

        public Mat ApplyCapMask(Mat capRadiusMask, Mat blur2)
        {
            using Mat resizedMask = new Mat();

            if (capRadiusMask.Size() != blur2.Size())
            {
                Cv2.Resize(capRadiusMask,resizedMask,blur2.Size(),0,0,InterpolationFlags.Nearest);
            }
            else
            {
                capRadiusMask.CopyTo(resizedMask);
            }

            if (resizedMask.Type() != blur2.Type())
            {
                resizedMask.ConvertTo(resizedMask, blur2.Type());
            }

            Mat result = new Mat();
            Cv2.BitwiseAnd(resizedMask, blur2, result);


            return result;
        }

        public Mat ApplyMorphology(Mat andResult)
        {
            Mat morphed = new Mat();
            Cv2.MorphologyEx(andResult, morphed, _morphType, _elementMask);

            return morphed;
        }

        public List<Point[]> Analyze(Mat input)
        {
            Cv2.FindContours(
                input,
                out Point[][] contours,
                out _,
                RetrievalModes.External,
                ContourApproximationModes.ApproxSimple);

            var validContours = new List<Point[]>();

            foreach (var c in contours)
            {
                double area = Cv2.ContourArea(c);

                if (area >= _minAreaObloy)
                {
                    validContours.Add(c);
                }
            }

            return validContours;
        }

        public bool HasFlash(List<Point[]> validContours)
        {
            return validContours.Count > 0;
        }

        public void DrawIfNeeded(bool isDefect, Mat drawFrame, List<Point[]> validContours)
        {
            if (!isDefect) return;

            Cv2.DrawContours(drawFrame, validContours, -1, Scalar.Red, 2);
        }

        public Point ComputeCenter(Point[] contour)
        {
            var m = Cv2.Moments(contour);

            if (Math.Abs(m.M00) < 1e-6)
                return new Point(0, 0);

            double cx = m.M10 / m.M00;
            double cy = m.M01 / m.M00;

            if (double.IsNaN(cx) || double.IsNaN(cy) ||
                double.IsInfinity(cx) || double.IsInfinity(cy))
                return new Point(0, 0);

            return new Point((int)cx, (int)cy);
        }

        public double ComputeRadius(Point[] capContour, Point center)
        {
            double sum = 0;

            foreach (var pt in capContour)
            {
                double dx = pt.X - center.X;
                double dy = pt.Y - center.Y;
                sum += Math.Sqrt(dx * dx + dy * dy);
            }

            return sum / capContour.Length;
        }

        public void CreateCapMask(Mat capRadiusMask, Mat image, Point center, double radius)
        {
            if (capRadiusMask == null || capRadiusMask.Empty())
                return;

            if (radius <= 0 || double.IsNaN(radius) || double.IsInfinity(radius))
                return;

            GetIdealCapMask(
                capRadiusMask,
                center,
                (float)(radius + 3f),
                (float)(radius + 3f + _capFlashOffset));
        }

        public Mat FilterNoise(Mat blur2)
        {
            Mat filtered = Mat.Zeros(blur2.Size(), MatType.CV_8UC1);

            Cv2.FindContours(
                blur2,
                out Point[][] contours,
                out _,
                RetrievalModes.External,
                ContourApproximationModes.ApproxSimple);

            foreach (var contour in contours)
            {
                if (Cv2.ContourArea(contour) < _noiseContourArea)
                    continue;

                Cv2.DrawContours(
                    filtered,
                    new[] { contour },
                    -1,
                    Scalar.White,
                    -1);
            }

            return filtered;
        }

        public void GetIdealCapMask(Mat mask, Point center, float innerRadius, float outerRadius)
        {
            if (mask == null || mask.Empty())
                return;

            if (innerRadius < 0) innerRadius = 0;
            if (outerRadius < 0) outerRadius = 0;

            if (outerRadius <= innerRadius)
                return;

            mask.SetTo(0);

            using var outer = new Mat(mask.Size(), MatType.CV_8UC1, Scalar.Black);
            using var inner = new Mat(mask.Size(), MatType.CV_8UC1, Scalar.Black);

            Cv2.Circle(outer, center, (int)outerRadius, Scalar.White, -1);
            Cv2.Circle(inner, center, (int)innerRadius, Scalar.White, -1);

            Cv2.Subtract(outer, inner, mask);
        }

        public void Dispose()
        {
            _elementMask?.Dispose();
        }
    }
}