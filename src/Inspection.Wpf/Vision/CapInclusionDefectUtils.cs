using System;
using System.Threading;
using OpenCvSharp;
using Point = OpenCvSharp.Point;
using Size = OpenCvSharp.Size;

namespace Inspection.Wpf.Vision
{
    internal sealed class CapInclusionDefectUtils
    {
        private readonly double _coefCapRadiusInclusion;

        private readonly AdaptiveThresholdTypes _adaptiveType;
        private readonly ThresholdTypes _thresholdType;
        private readonly int _blockSize;
        private readonly double _c;

        private readonly MorphShapes _morphShape;
        private readonly MorphTypes _morphType;
        private readonly int _kernelSize;
        private readonly int _morphIterations;

        private readonly double _minAreaInclusion;
        private readonly double _maxAreaInclusion;
        private readonly double _inclusionThreshold;

        public CapInclusionDefectUtils(InclusionDefectSettings settings)
        {
            _coefCapRadiusInclusion = settings.CoefCapRadiusInclusion;

            _adaptiveType = settings.AdaptiveType;
            _thresholdType = settings.ThresholdType;
            _blockSize = settings.BlockSize;
            _c = settings.C;

            _morphShape = settings.MorphShape;
            _morphType = settings.MorphType;
            _kernelSize = settings.KernelSize;
            _morphIterations = settings.MorphIterations;

            _minAreaInclusion = settings.MinAreaInclusion;
            _maxAreaInclusion = settings.MaxAreaInclusion;
            _inclusionThreshold = settings.InclusionThreshold;
        }

        public void DrawSearchArea(Mat drawFrame, Point[] capContour)
        {
            Cv2.Polylines(drawFrame, [GetSearchArea(capContour)], true, new Scalar(255, 0, 0), 2, LineTypes.AntiAlias);
        }

        public Point[] GetSearchArea(Point[] capContour)
        {
            RotatedRect ellipse = Cv2.FitEllipse(capContour);
            int radius = Math.Max(1, (int)Math.Round(ComputeRadius(ellipse)));
            return Cv2.Ellipse2Poly((Point)ellipse.Center, new Size(radius, radius), 0, 0, 360, 5);
        }

        public Mat AdaptiveBinarizeStep(Mat gray, Point[] capContour)
        {
            RotatedRect ellipse = Cv2.FitEllipse(capContour);

            using Mat mask = CreateMask(gray.Size(), ellipse.Center, ComputeRadius(ellipse));

            using Mat cropped = new Mat();
            gray.CopyTo(cropped, mask);

            Mat binary = new Mat();

            Cv2.AdaptiveThreshold(cropped,binary,255,_adaptiveType,_thresholdType,_blockSize,_c);

            return binary;
        }

        public Mat MorphologyStep(Mat binary)
        {
            Mat result = new Mat();

            using (var kernel = Cv2.GetStructuringElement(_morphShape,new Size(_kernelSize, _kernelSize)))
            {
                Cv2.MorphologyEx(binary,result,_morphType,kernel,iterations: _morphIterations);
            }

            return result;
        }

        private float ComputeRadius(RotatedRect ellipse)
        {
            return (float)(_coefCapRadiusInclusion * (ellipse.Size.Width + ellipse.Size.Height) / 4.0);
        }

        private Mat CreateMask(Size size, Point2f center, float radius)
        {
            Mat mask = Mat.Zeros(size, MatType.CV_8UC1);
            Cv2.Circle(mask, (Point)center, (int)radius, Scalar.White, -1);
            return mask;
        }

        public Point[][] FindInclusions(Mat filteredBinary, CancellationToken token)
        {
            Cv2.FindContours(
                filteredBinary,
                out Point[][] contours,
                out _,
                RetrievalModes.List,
                ContourApproximationModes.ApproxSimple);

            var found = new List<Point[]>();

            foreach (var contour in contours)
            {
                token.ThrowIfCancellationRequested();

                double area = Cv2.ContourArea(contour);

                if (area > _minAreaInclusion &&
                    area < _maxAreaInclusion &&
                    IsCircularContour(contour))
                {
                    found.Add(contour);
                }
            }

            return found.ToArray();
        }

        private bool IsCircularContour(Point[] contour)
        {
            double perimeter = Cv2.ArcLength(contour, true);
            double area = Cv2.ContourArea(contour);

            if (perimeter <= 0) return false;

            double circularity = (4 * Math.PI * area) / (perimeter * perimeter);
            return circularity > _inclusionThreshold;
        }
    }
}
