using Inspection.Wpf.Settings;
using Inspection.Wpf.Vision;
using Inspection.Wpf.Vision.Contours.Helpers;
using OpenCvSharp;
using Xunit;

namespace Inspection.Tests;

public sealed class ObloyTests
{
    private static readonly Point Center = new(160, 160);

    [Theory]
    [InlineData(CapType.Colored)]
    [InlineData(CapType.Colorless)]
    [InlineData(CapType.Dark)]
    public void OnePixelWideFlashSurvivesOnlyInTheIndependentMask(CapType type)
    {
        using var image = new Mat(320, 320, MatType.CV_8UC3, Scalar.All(28));
        Scalar plastic = type switch
        {
            CapType.Colored => new(5, 65, 155),
            CapType.Dark => Scalar.All(5),
            _ => Scalar.All(185)
        };
        Cv2.Circle(image, Center, 95, plastic, -1);
        Cv2.Line(image, new Point(250, 160), new Point(268, 160), plastic);
        Cv2.Circle(image, new Point(160, 44), 5, plastic, -1); // отдельная соринка
        using var original = image.Clone();
        using var cap = new CapContourResult
        {
            Mask = new Mat(image.Size(), MatType.CV_8UC1, Scalar.Black),
            Contour = Cv2.Ellipse2Poly(Center, new Size(95, 95), 0, 0, 360, 2)
        };
        Cv2.Circle(cap.Mask, Center, 95, Scalar.White, -1);
        Assert.Equal(0, cap.Mask.At<byte>(160, 266));

        var settings = new ObloyDefectSettings
        {
            BlurRadius = 0, EdgeTolerance = 0, ConnectionGap = 1, KernelSize = 1,
            NoiseContourArea = 2, MinAreaObloy = 10, MinArcLength = 0, MinHeight = 10
        };
        var detector = new CapObloyDefectUtils(settings);
        using var material = new Mat();
        using var search = new Mat();
        var (rim, _, _) = detector.BuildMasks(image, type, cap, material, search);
        using var candidates = new Mat();
        detector.Extract(material, search, rim, candidates);
        var flash = Assert.Single(detector.Analyze(candidates, rim));
        Assert.InRange(flash.Area, 12, 14);
        Assert.InRange(flash.Height, 12, 14);
        Assert.Equal(0, candidates.At<byte>(44, 160));
        Assert.Equal(0, Cv2.Norm(original, image, NormTypes.L2));
        Assert.Equal(0, cap.Mask.At<byte>(160, 266));
        settings.MinHeight = 20;
        Assert.Empty(detector.Analyze(candidates, rim));
        settings.MinHeight = 0;
        settings.MinArcLength = 8;
        Assert.Empty(detector.Analyze(candidates, rim));
        settings.MinArcLength = 0;
        settings.MinAreaObloy = 20;
        Assert.Empty(detector.Analyze(candidates, rim));
    }

    [Fact]
    public void TwoPixelHighTabAtAngleWrapIsMeasuredAndBeltHoleIsExcluded()
    {
        var rim = new RotatedRect(new Point2f(160, 160), new Size2f(190, 190), 0);
        using var image = new Mat(320, 320, MatType.CV_8UC3, Scalar.All(28));
        Cv2.Circle(image, Center, 95, Scalar.All(5), -1);
        Cv2.Rectangle(image, new Rect(63, 154, 5, 13), Scalar.All(5), -1);
        Cv2.Circle(image, new Point(160, 55), 12, Scalar.All(5), -1);
        using var cap = new CapContourResult
        {
            Rim = rim, BeltHoles = [new Point(160, 55)], HoleRadius = 13, Mask = new Mat()
        };
        var settings = new ObloyDefectSettings
        {
            BlurRadius = 0, EdgeTolerance = 0, KernelSize = 1, MinHeight = 1, MinAreaObloy = 8
        };
        var detector = new CapObloyDefectUtils(settings);
        using var material = new Mat();
        using var search = new Mat();
        using var candidates = new Mat();
        detector.BuildMasks(image, CapType.Dark, cap, material, search);
        detector.Extract(material, search, rim, candidates);
        var tab = Assert.Single(detector.Analyze(candidates, rim));
        Assert.InRange(tab.Height, 2, 2.5);
        Assert.InRange(tab.Length, 10, 15);
        Assert.Equal(0, material.At<byte>(55, 160));
        settings.EdgeTolerance = 3;
        detector.BuildMasks(image, CapType.Dark, cap, material, search);
        detector.Extract(material, search, rim, candidates);
        Assert.Empty(detector.Analyze(candidates, rim));
    }

    [Fact]
    public void ColoredInsertDoesNotTurnTheEntireWallIntoFlash()
    {
        using var image = new Mat(320, 320, MatType.CV_8UC3, Scalar.All(28));
        Cv2.Circle(image, Center, 98, new Scalar(5, 90, 120), -1);
        Cv2.Circle(image, Center, 60, new Scalar(40, 195, 245), -1);
        using var cap = new CapContourResult
        {
            Contour = Cv2.Ellipse2Poly(Center, new Size(60, 60), 0, 0, 360, 2), Mask = new Mat()
        };
        var detector = new CapObloyDefectUtils(new());
        using var material = new Mat();
        using var search = new Mat();
        using var candidates = new Mat();
        var (rim, _, recovered) = detector.BuildMasks(image, CapType.Colored, cap, material, search);
        Assert.True(recovered);
        Assert.InRange(rim.Size.Width, 190f, 206f);
        detector.Extract(material, search, rim, candidates);
        Assert.Empty(detector.Analyze(candidates, rim));
        Assert.InRange(detector.ReferenceRim(cap).Size.Width, 119f, 121f);
    }

    [Fact]
    public void OvalRimExcludesLocalProtrusionWithoutChangingTheInputPoints()
    {
        using var mask = new Mat(320, 320, MatType.CV_8UC1, Scalar.Black);
        Cv2.Ellipse(mask, Center, new Size(100, 84), 20, 0, 360, Scalar.White, -1);
        Cv2.Rectangle(mask, new Rect(245, 139, 43, 41), Scalar.White, -1);
        Cv2.FindContours(mask, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        var original = contours[0].ToArray();
        using var cap = new CapContourResult { Mask = mask.Clone(), Contour = contours[0] };
        var rim = new CapObloyDefectUtils(new()).ReferenceRim(cap);
        Assert.InRange(rim.Center.X, 159f, 161f);
        Assert.InRange(rim.Center.Y, 159f, 161f);
        Assert.InRange(rim.Size.Width, 166f, 170f);
        Assert.InRange(rim.Size.Height, 198f, 202f);
        Assert.Equal(original, cap.Contour);
    }

    [Fact]
    public void ChangingFlashSettingsDoesNotChangeOtherDetectorsOrSource()
    {
        var recipe = new CapRecipe { CapType = CapType.Dark };
        var settings = new DefectSettings();
        using var image = new Mat(320, 320, MatType.CV_8UC3, InspectionFrameTests.CapPixels());
        Cv2.Rectangle(image, new Rect(250, 150, 25, 20), Scalar.All(5), -1);
        using var original = image.Clone();
        DefectType[] others = [DefectType.Ovality, DefectType.Inclusion, DefectType.Paint, DefectType.Underfill];
        var expected = InspectionProcessor.Inspect(image, recipe, settings, others, _ => { });
        var actual = InspectionProcessor.Inspect(image, recipe, settings, [DefectType.Obloy, .. others], _ => { });
        Assert.Contains(DefectType.Obloy, actual);
        Assert.Equal(expected, actual.Skip(1));
        settings.Obloy.MinAreaObloy = 10000;
        var adjusted = InspectionProcessor.Inspect(image, recipe, settings, [DefectType.Obloy, .. others], _ => { });
        Assert.Equal(expected.ToArray(), adjusted.ToArray());
        Assert.Equal(0, Cv2.Norm(original, image, NormTypes.L2));
    }

    [Fact]
    public void OldJsonRetainsItsThresholdsAndNewFieldsRoundTrip()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, """{"Obloy":{"CapFlashOffset":80,"MorphType":"Erode","MinAreaObloy":123}}""");
            var settings = JsonSettings.Read<DefectSettings>(path)!;
            Assert.Equal(80, settings.Obloy.CapFlashOffset);
            Assert.Equal(MorphTypes.Erode, settings.Obloy.MorphType);
            Assert.Equal(123, settings.Obloy.MinAreaObloy);
            Assert.Equal(3, settings.Obloy.EdgeTolerance);
            Assert.Equal(0, settings.Obloy.MinHeight);
            Assert.Equal(new ObloyDefectSettings().ThresholdPercent, settings.Obloy.ThresholdPercent);
            settings.Obloy.EdgeTolerance = 0.5;
            settings.Obloy.MinHeight = 1;
            var copy = JsonSettings.Clone(settings);
            InspectionProcessor.Validate(copy, [DefectType.Obloy]);
            Assert.Equal(0.5, copy.Obloy.EdgeTolerance);
            Assert.Equal(1, copy.Obloy.MinHeight);
            copy.Obloy.CapFlashOffset = 3;
            copy.Obloy.MinHeight = 6;
            Assert.Throws<ArgumentException>(() => InspectionProcessor.Validate(copy, [DefectType.Obloy]));
            copy.Obloy.MinHeight = 1;
            copy.Obloy.BlurRadius = -1;
            Assert.Throws<ArgumentException>(() => InspectionProcessor.Validate(copy, [DefectType.Obloy]));
            InspectionProcessor.Validate(copy, [DefectType.Ovality]);
        }
        finally { File.Delete(path); }
    }
}
