using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using OpenCvSharp;
using Point = OpenCvSharp.Point;

namespace Inspection.Wpf.Vision
{
    internal sealed class CapPaintDefectUtils
    {
        private readonly double _minAreaInpaintDefect;
        private readonly double _minInpaintWhiteThreshold;

        private readonly double _sMin;
        private readonly double _sMax;
        private readonly double _vMin;
        private readonly double _vMax;

        public CapPaintDefectUtils(PaintDefectSettings settings)
        {
            _minAreaInpaintDefect = settings.MinAreaInpaintDefect;
            _minInpaintWhiteThreshold = settings.MinInpaintWhiteThreshold;

            _sMin = settings.SMin;
            _sMax = settings.SMax;
            _vMin = settings.VMin;
            _vMax = settings.VMax;
        }

        public Mat CreateWhiteMaskStep(Mat image, Point[] capContour)
        {
            using (Mat hsv = CreateHsv(image))
            using (Mat capMask = CreateCapMask(image, capContour))
            using (Mat maskedHSV = ApplyMaskToHsv(hsv, capMask))
            {
                return CreateWhiteMask(maskedHSV);
            }
        }

        public Mat CreateMaskedDefectsStep(Mat whiteMask, Mat image, Point[] capContour)
        {
            using (Mat capMask = CreateCapMask(image, capContour))
            using (Mat defectsMask = CreateDefectsMask(whiteMask))
            {
                return ApplyDefectsMask(defectsMask, capMask);
            }
        }

        public bool DrawPaintDefectContoursStep(Mat maskedDefects, Mat image, Mat drawFrame, CancellationToken token)
        {
            var contours = FindContours(maskedDefects, token);

            var significantContours = contours.Where(c => Cv2.ContourArea(c) > _minAreaInpaintDefect).ToList();

            var defects = ProcessContours(significantContours, image, token);

            DrawDefects(drawFrame, defects);

            return defects.Count > 0;
        }

        private Mat CreateHsv(Mat image)
        {
            try
            {
                Mat hsv = new Mat();
                Cv2.CvtColor(image, hsv, ColorConversionCodes.BGR2HSV);
                return hsv;
            }
            catch (Exception ex)
            {
                VisionDiagnostics.Log(ex, "CreateHsv - ошибка HSV");
                throw;
            }
        }

        private Mat CreateCapMask(Mat image, Point[] capContour)
        {
            try
            {
                Mat mask = Mat.Zeros(image.Size(), MatType.CV_8UC1);
                Cv2.FillPoly(mask, new[] { capContour }, new Scalar(255));
                return mask;
            }
            catch (Exception ex)
            {
                VisionDiagnostics.Log(ex, "CreateCapMask - ошибка маски");
                throw;
            }
        }

        private Mat ApplyMaskToHsv(Mat hsv, Mat capMask)
        {
            Mat result = new Mat();
            Cv2.BitwiseAnd(hsv, hsv, result, capMask);
            return result;
        }

        private Mat CreateWhiteMask(Mat hsv)
        {
            try
            {
                Mat whiteMask = new Mat();

                Cv2.InRange(
                    hsv,
                    new Scalar(0, 255 * _sMin, 255 * _vMin),
                    new Scalar(180, 255 * _sMax, 255 * _vMax),
                    whiteMask);

                return whiteMask;
            }
            catch (Exception ex)
            {
                VisionDiagnostics.Log(ex, "CreateWhiteMask - ошибка InRange");
                throw;
            }
        }

        private Mat CreateDefectsMask(Mat whiteMask)
        {
            Mat defectsMask = new Mat();
            Cv2.BitwiseNot(whiteMask, defectsMask);
            return defectsMask;
        }

        private Mat ApplyDefectsMask(Mat defectsMask, Mat capMask)
        {
            Mat result = new Mat();
            Cv2.BitwiseAnd(defectsMask, capMask, result);
            return result;
        }

        private Point[][] FindContours(Mat maskedDefects, CancellationToken token)
        {
            Cv2.FindContours(
                maskedDefects,
                out Point[][] contours,
                out _,
                RetrievalModes.External,
                ContourApproximationModes.ApproxSimple);

            token.ThrowIfCancellationRequested();
            return contours;
        }

        private List<Point[]> ProcessContours(List<Point[]> contours, Mat image, CancellationToken token)
        {
            var result = new List<Point[]>();

            foreach (var contour in contours)
            {
                token.ThrowIfCancellationRequested();

                try
                {
                    using (Mat contourMask = Mat.Zeros(image.Size(), MatType.CV_8UC1))
                    {
                        Cv2.FillPoly(contourMask, new[] { contour }, new Scalar(255));

                        using (Mat maskedImage = new Mat())
                        {
                            Cv2.BitwiseAnd(image, image, maskedImage, contourMask);

                            Scalar meanColor = Cv2.Mean(maskedImage, contourMask);

                            if (Math.Abs(meanColor.Val2 - 255) < _minInpaintWhiteThreshold)
                            {
                                result.Add(contour);
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    VisionDiagnostics.Log(ex, "ProcessContours - ошибка обработки контура");
                }
            }

            return result;
        }

        private void DrawDefects(Mat drawFrame, List<Point[]> defects)
        {
            if (defects.Count == 0)
                return;

            try
            {
                Cv2.DrawContours(drawFrame, defects, -1, new Scalar(0, 0, 255), 2);

                foreach (var contour in defects)
                {
                    Rect bbox = Cv2.BoundingRect(contour);
                    Cv2.Rectangle(drawFrame, bbox, new Scalar(0, 255, 255), 2);
                }
            }
            catch (Exception ex)
            {
                VisionDiagnostics.Log(ex, "DrawDefects - ошибка отрисовки");
            }
        }
    }
}