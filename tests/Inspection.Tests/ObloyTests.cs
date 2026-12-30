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
        // Такое же пятно за пределами кольца не должно попасть в маску.
        Cv2.Circle(image, new Point(160, 10), 5, plastic, -1);
        using var original = image.Clone();
        using var cap = new CapContourResult
        {
            Mask = new Mat(image.Size(), MatType.CV_8UC1, Scalar.Black),
            Contour = Cv2.Ellipse2Poly(Center, new Size(95, 95), 0, 0, 360, 2)
        };
        Cv2.Circle(cap.Mask, Center, 95, Scalar.White, -1);
        Assert.Equal(0, cap.Mask.At<byte>(160, 266));

        var settings = new ObloyDefectSettings { BlurRadius = 0, RimOffset = 0, MinAreaObloy = 10 };
        var detector = new CapObloyDefectUtils(settings);
        using var zone = new Mat(image.Size(), MatType.CV_8UC1);
        using var mask = new Mat();
        detector.BuildBand(cap, zone);
        detector.Binarize(image, type, zone, mask);
        Assert.Single(detector.Analyze(mask, out int area));
        Assert.InRange(area, 12, 14);
        Assert.Equal(0, mask.At<byte>(10, 160));
        Assert.Equal(0, Cv2.Norm(original, image, NormTypes.L2));
        Assert.Equal(0, cap.Mask.At<byte>(160, 266));

        settings.MinAreaObloy = area;
        Assert.Single(detector.Analyze(mask, out _));
        settings.MinAreaObloy = area + 1;
        Assert.Empty(detector.Analyze(mask, out int measured));
        Assert.Equal(area, measured);
    }

    [Fact]
    public void ZoneExcludesTheRimAndKnownBeltHolesAndHonorsBothBounds()
    {
        using var image = new Mat(320, 320, MatType.CV_8UC3, Scalar.All(28));
        Cv2.Circle(image, Center, 95, Scalar.All(5), -1);
        Cv2.Rectangle(image, new Rect(63, 154, 5, 13), Scalar.All(5), -1);
        Cv2.Circle(image, new Point(160, 55), 12, Scalar.All(5), -1);
        using var cap = new CapContourResult
        {
            Rim = new RotatedRect(new Point2f(160, 160), new Size2f(190, 190), 0),
            BeltHoles = [new Point(160, 55)], HoleRadius = 13, Mask = new Mat()
        };
        var settings = new ObloyDefectSettings { BlurRadius = 0, RimOffset = 0, MinAreaObloy = 8 };
        var detector = new CapObloyDefectUtils(settings);
        using var zone = new Mat(image.Size(), MatType.CV_8UC1);
        using var mask = new Mat();
        detector.BuildBand(cap, zone);
        detector.Binarize(image, CapType.Dark, zone, mask);
        Assert.Single(detector.Analyze(mask, out _));
        Assert.Equal(0, mask.At<byte>(55, 160));
        Assert.Equal(0, mask.At<byte>(160, 160));
        settings.RimOffset = 3;
        settings.SearchWidth = 5;
        detector.BuildBand(cap, zone);
        detector.Binarize(image, CapType.Dark, zone, mask);
        Assert.Empty(detector.Analyze(mask, out _));
        Assert.Equal(255, zone.At<byte>(160, 60));
        Assert.Equal(0, zone.At<byte>(160, 55));
    }

    [Fact]
    public void TiltedOvalUsesTheRecipeContourButMeasuresTheTabOnTheImage()
    {
        using var mask = new Mat(320, 320, MatType.CV_8UC1, Scalar.Black);
        Cv2.Ellipse(mask, Center, new Size(100, 84), 20, 0, 360, Scalar.White, -1);
        Cv2.FindContours(mask, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        var original = contours[0].ToArray();
        using var cap = new CapContourResult { Mask = mask.Clone(), Contour = contours[0] };
        using var image = mask.CvtColor(ColorConversionCodes.GRAY2BGR);
        var detector = new CapObloyDefectUtils(new());
        using var zone = new Mat(image.Size(), MatType.CV_8UC1);
        using var binary = new Mat();
        detector.BuildBand(cap, zone);
        detector.Binarize(image, CapType.Colorless, zone, binary);
        Assert.Empty(detector.Analyze(binary, out _));
        Cv2.Rectangle(image, new Rect(245, 139, 43, 41), Scalar.White, -1);
        detector.Binarize(image, CapType.Colorless, zone, binary);
        var tab = Assert.Single(detector.Analyze(binary, out _));
        Assert.True(Cv2.BoundingRect(tab).Contains(new Point(280, 160)));
        Assert.Equal(original, cap.Contour);
    }

    [Fact]
    public void EachConnectedAreaIsMeasuredSeparatelyWithNoShapeFilter()
    {
        using var mask = new Mat(20, 20, MatType.CV_8UC1, Scalar.Black);
        Cv2.Rectangle(mask, new Rect(1, 1, 6, 6), Scalar.White, -1);
        Cv2.Rectangle(mask, new Rect(2, 2, 4, 4), Scalar.Black, -1);
        Cv2.Rectangle(mask, new Rect(11, 11, 4, 4), Scalar.White, -1);
        var settings = new ObloyDefectSettings { MinAreaObloy = 20 };
        var detector = new CapObloyDefectUtils(settings);
        Assert.Single(detector.Analyze(mask, out int largest));
        Assert.Equal(20, largest);
        settings.MinAreaObloy = 16;
        Assert.Equal(2, detector.Analyze(mask, out _).Count);
        settings.MinAreaObloy = 21;
        Assert.Empty(detector.Analyze(mask, out _));
    }

    [Fact]
    public void DarkAndLightThresholdsIncludeTheSelectedLevel()
    {
        using var image = new Mat(1, 3, MatType.CV_8UC3, Scalar.All(70));
        image.Set(0, 0, new Vec3b(69, 69, 69));
        image.Set(0, 2, new Vec3b(71, 71, 71));
        using var zone = new Mat(image.Size(), MatType.CV_8UC1, Scalar.White);
        using var mask = new Mat();
        var settings = new ObloyDefectSettings { BlurRadius = 0, DarkThreshold = 70, LightThreshold = 70 };
        var detector = new CapObloyDefectUtils(settings);
        detector.Binarize(image, CapType.Dark, zone, mask);
        Assert.Equal(2, Cv2.CountNonZero(mask));
        Assert.Equal(0, mask.At<byte>(0, 2));
        settings.Mode = ObloyMode.Light;
        detector.Binarize(image, CapType.Dark, zone, mask);
        Assert.Equal(2, Cv2.CountNonZero(mask));
        Assert.Equal(0, mask.At<byte>(0, 0));
        settings.Mode = ObloyMode.Color;
        detector.Binarize(image, CapType.Dark, zone, mask);
        Assert.Equal(0, Cv2.CountNonZero(mask));
    }

    [Fact]
    public void ResultShowsThinInnerAndThickOuterBlueEdgesOnlyWhenFlashIsEnabled()
    {
        var recipe = new CapRecipe { CapType = CapType.Dark };
        var settings = new DefectSettings();
        settings.Obloy.RimOffset = 14;
        settings.Obloy.SearchWidth = 24;
        using var image = new Mat(320, 320, MatType.CV_8UC3, InspectionFrameTests.CapPixels());

        // На тестовом кадре радиус обода около 96 пикселей, фон BGR (26, 26, 26).
        var defects = InspectionProcessor.Inspect(image, recipe, settings, [DefectType.Obloy], result =>
        {
            Vec3b Pixel(int radius) => result.At<Vec3b>(Center.Y, Center.X + radius);
            int BlueWidth(int radius) => Enumerable.Range(radius - 4, 9).Count(r => Pixel(r).Item0 > 200);

            Assert.Equal(new Vec3b(26, 26, 26), Pixel(103));
            Assert.Equal(1, BlueWidth(110));
            Assert.Equal(new Vec3b(136, 14, 14), Pixel(122)); // 48 % синего
            Assert.True(BlueWidth(134) > BlueWidth(110));
            Assert.Equal(new Vec3b(26, 26, 26), Pixel(142));
        });
        Assert.Empty(defects);
        InspectionProcessor.Inspect(image, recipe, settings, [DefectType.Ovality], result =>
            Assert.Equal(new Vec3b(26, 26, 26), result.At<Vec3b>(Center.Y, Center.X + 122)));
    }

    [Fact]
    public void SearchBandFillDoesNotCoverExistingDefectMarks()
    {
        using var image = new Mat(100, 100, MatType.CV_8UC3, Scalar.All(26));
        var defect = new ImageMark(ImageDrawingService.Rectangle(new Rect(10, 40, 8, 20)), Scalar.Red);
        var inner = Cv2.Ellipse2Poly(new Point(50, 50), new Size(25, 25), 0, 0, 360, 5);
        var outer = Cv2.Ellipse2Poly(new Point(50, 50), new Size(45, 45), 0, 0, 360, 5);
        var band = new ImageMark(outer, Scalar.Blue, Filled: true, Opacity: 0.48, Holes: [inner]);
        using var result = ImageDrawingService.Draw(image, [defect, band]);
        Assert.Equal(new Vec3b(0, 0, 255), result.At<Vec3b>(50, 10));
        Assert.Equal(new Vec3b(136, 14, 14), result.At<Vec3b>(50, 14));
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
            File.WriteAllText(path, """{"Obloy":{"CapFlashOffset":80,"EdgeTolerance":0.5,"BlurRadius":1,"MorphType":"Erode","MinHeight":40,"MinAreaObloy":123}}""");
            var settings = JsonSettings.Read<DefectSettings>(path)!;
            Assert.Equal(80, settings.Obloy.SearchWidth);
            Assert.Equal(0.5, settings.Obloy.RimOffset);
            Assert.Equal(123, settings.Obloy.MinAreaObloy);
            Assert.Equal(1, settings.Obloy.BlurRadius);
            Assert.Equal(ObloyMode.Recipe, settings.Obloy.Mode);
            settings.Obloy.Mode = ObloyMode.Color;
            settings.Obloy.SetThreshold(CapType.Dark, 96);
            var copy = JsonSettings.Clone(settings);
            InspectionProcessor.Validate(copy, [DefectType.Obloy]);
            Assert.Equal(0.5, copy.Obloy.RimOffset);
            Assert.Equal(96, copy.Obloy.GetThreshold(CapType.Dark));
            Assert.Equal(ObloyMode.Color, copy.Obloy.Mode);
            copy.Obloy.ColorThreshold = 256;
            Assert.Throws<ArgumentException>(() => InspectionProcessor.Validate(copy, [DefectType.Obloy]));
            copy.Obloy.ColorThreshold = 0;
            copy.Obloy.BlurRadius = -1;
            Assert.Throws<ArgumentException>(() => InspectionProcessor.Validate(copy, [DefectType.Obloy]));
            InspectionProcessor.Validate(copy, [DefectType.Ovality]);
        }
        finally { File.Delete(path); }
    }
}
