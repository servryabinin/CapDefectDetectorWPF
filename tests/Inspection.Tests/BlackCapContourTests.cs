using Inspection.Wpf;
using Inspection.Wpf.Studio;
using Inspection.Wpf.Vision;
using Inspection.Wpf.Vision.Contours;
using OpenCvSharp;
using Xunit;

namespace Inspection.Tests;

public sealed class BlackCapContourTests
{
    [Theory]
    [InlineData(5, 55)]
    [InlineData(42, 46)]
    public void AdaptiveInsertUsesFrameBrightnessEvenWithClosedBrightRim(int backing, int insert)
    {
        using var image = new Mat(320, 320, MatType.CV_8UC3, Scalar.All(35));
        var center = new Point(160, 160);
        Cv2.Circle(image, center, 96, Scalar.All(120), -1);
        Cv2.Circle(image, center, 92, Scalar.All(5), -1);
        Cv2.Circle(image, center, 74, Scalar.All(backing), -1);
        Cv2.Circle(image, center, 58, Scalar.All(insert), -1);
        using var result = new BlackCapContourFinder(new(BlurRadius: 0, Adaptive: true)).Analyze(image);
        Assert.Null(result.Failure);
        Assert.NotNull(result.Rim);
        Assert.InRange(result.InsertThreshold, backing, insert - 1);
        Assert.InRange(Cv2.ContourArea(result.Outline), 26000, 32000);
    }

    [Theory]
    [InlineData(14.6, 2)]
    [InlineData(17.5, 0)]
    public void AdaptiveHoleSizeIsExactAndStudioMatchesInspection(double percent, int medianRadius)
    {
        using var image = new Mat(320, 320, MatType.CV_8UC3, InspectionFrameTests.CapPixels());
        var cfg = new DarkContourSettings(Adaptive: true, HolePercent: percent, MedianRadius: medianRadius);
        Cv2.Circle(image, new Point(160, 39), (int)Math.Round(percent * .96), Scalar.All(4), -1);
        using var a = new BlackCapContourFinder(cfg).Analyze(image);
        Assert.Null(a.Failure);
        var rim = Assert.IsType<RotatedRect>(a.Rim);
        Assert.Single(a.BeltHoles);
        Assert.Equal((int)Math.Round((rim.Size.Width + rim.Size.Height) / 4 * percent / 100), a.HoleRadius);
        using var noHoles = new BlackCapContourFinder(cfg with { ExcludeHoles = false }).Analyze(image);
        Assert.Empty(noHoles.BeltHoles);
        var recipe = new CapRecipe { CapType = CapType.Dark, Dark = cfg };
        var preview = FramePreview.Run(VisionImages.Write(image), recipe);
        using var mask = VisionImages.Read(preview.Pictures[6]!);
        using var expected = a.Mask.CvtColor(ColorConversionCodes.GRAY2BGR);
        Assert.Equal(0, Cv2.Norm(mask, expected, NormTypes.L2));
    }

    [Fact]
    public void AdaptiveContourKeepsDarkWallBetweenTwoHighlights()
    {
        using var image = new Mat(320, 320, MatType.CV_8UC3, InspectionFrameTests.CapPixels());
        // Перепад между лентой и пластиком недостаточен для измерения обода в нижнем секторе.
        Cv2.Rectangle(image, new Rect(100, 230, 120, 90), Scalar.All(6), -1);
        using var result = new BlackCapContourFinder(new(Adaptive: true)).Analyze(image);
        Assert.Null(result.Failure);
        Assert.NotNull(result.Rim);
        Assert.True(result.Support < 1);
        Assert.Equal(255, result.Mask.At<byte>(250, 160));
        Assert.Equal(0, result.Mask.At<byte>(260, 160));
    }

    [Fact]
    public void StrictAdaptiveSupportAppliesToEveryDetectorEvenWithoutFlash()
    {
        using var image = new Mat(320, 320, MatType.CV_8UC3, InspectionFrameTests.CapPixels());
        Cv2.Rectangle(image, new Rect(100, 230, 120, 90), Scalar.All(6), -1);
        var recipe = new CapRecipe { CapType = CapType.Dark, Dark = new(Adaptive: true, MinSupportPercent: 100) };
        var settings = new DefectSettings();
        DefectType[] all = [DefectType.Ovality, DefectType.Paint, DefectType.Inclusion, DefectType.Underfill, DefectType.Obloy];
        foreach (var type in all)
            Assert.Null(InspectionProcessor.TryInspect(image, recipe, settings, [type], _ => { }));
        Assert.Null(InspectionProcessor.TryInspect(image, recipe, settings, all, _ => { }));
        recipe.Dark = recipe.Dark with { Adaptive = false };
        Assert.NotNull(InspectionProcessor.TryInspect(image, recipe, settings, all, _ => { }));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AllDetectorsUseTheRecipeContourAndKeepTheSourceImage(bool adaptive)
    {
        var recipe = new CapRecipe { CapType = CapType.Dark, Dark = new(Adaptive: adaptive) };
        var settings = new DefectSettings();
        using var image = new Mat(320, 320, MatType.CV_8UC3, InspectionFrameTests.CapPixels());
        Cv2.Rectangle(image, new Rect(250, 150, 25, 20), Scalar.All(5), -1);
        using var original = image.Clone();
        DefectType[] others = [DefectType.Ovality, DefectType.Paint, DefectType.Inclusion, DefectType.Underfill];
        using var recipeOutline = new Mat();
        using var paintOutline = new Mat();
        InspectionProcessor.PreviewContour(image, recipe, m => m.CopyTo(recipeOutline));
        var withoutFlash = InspectionProcessor.Inspect(image, recipe, settings, others, _ => { });
        var single = InspectionProcessor.Inspect(image, recipe, settings, [DefectType.Obloy], _ => { });
        Assert.Equal([DefectType.Obloy], single);
        var mixed = InspectionProcessor.Inspect(image, recipe, settings, [DefectType.Obloy, .. others], _ => { },
            (stage, frame, _) =>
            {
                if (stage == DetectorStage.CapContour) frame.CopyTo(paintOutline);
            });
        Assert.Equal(single.Concat(withoutFlash), mixed);
        Assert.False(paintOutline.Empty());
        Assert.Equal(0, Cv2.Norm(recipeOutline, paintOutline, NormTypes.L2));
        Assert.Equal(0, Cv2.Norm(original, image, NormTypes.L2));
    }

    [Fact]
    public void AdaptiveRejectsBlankFrameAndKeepsVisibleSilhouetteOnItsSide()
    {
        var finder = new BlackCapContourFinder(new(Adaptive: true));
        using var image = new Mat(320, 320, MatType.CV_8UC3, Scalar.All(24));
        Assert.Null(finder.Find(image));
        Point[] shape = [new(90, 0), new(183, 0), new(240, 95), new(150, 192), new(46, 106)];
        Cv2.FillConvexPoly(image, shape, new Scalar(5, 65, 75));
        using var result = finder.Find(image);
        Assert.NotNull(result);
        Assert.True(result.Clipped);
        Assert.InRange(Cv2.CountNonZero(result.Mask) / Cv2.ContourArea(shape), .95, 1.05);
    }

    [Theory]
    [InlineData(5, 55)]  // Замкнутый светлый обод окружает вставку на всех порогах.
    [InlineData(42, 46)] // Вставка отделяется от фона только между уровнями 40 и 52.
    public void RecoversInsertWithoutRelyingOnColor(int backing, int insert)
    {
        using var image = new Mat(320, 320, MatType.CV_8UC3, Scalar.All(35));
        var center = new Point(160, 160);
        Cv2.Circle(image, center, 96, Scalar.All(120), -1);
        Cv2.Circle(image, center, 92, Scalar.All(5), -1);
        Cv2.Circle(image, center, 74, Scalar.All(backing), -1);
        Cv2.Circle(image, center, 58, Scalar.All(insert), -1);
        using var result = new BlackCapContourFinder(new(BlurRadius: 0)).Analyze(image);

        Assert.Null(result.Failure);
        Assert.NotNull(result.Rim);
        Assert.NotNull(result.Insert);
        Assert.InRange(result.InsertThreshold, backing, insert - 1);
        Assert.InRange(Cv2.ContourArea(result.Outline), 26000, 32000);
        Assert.False(result.Clipped);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(50, false)]
    public void NonCircularSilhouetteMatchesStudioAndPreservesClipping(int y, bool clipped)
    {
        using var image = new Mat(320, 320, MatType.CV_8UC3, Scalar.All(24));
        Point[] shape = [new(90, y), new(183, y), new(240, y + 95), new(150, y + 192), new(46, y + 106)];
        Cv2.FillConvexPoly(image, shape, new Scalar(5, 65, 75));
        Cv2.Circle(image, new Point(290, 280), 12, new Scalar(5, 65, 75), -1);
        var recipe = new CapRecipe { CapType = CapType.Dark };
        using var result = CapContourFinder.Create(recipe).Find(image);
        Assert.NotNull(result);
        Assert.Equal(clipped, result.Clipped);
        Assert.Equal(255, result.Mask.At<byte>(y + 90, 150));
        Assert.Equal(0, result.Mask.At<byte>(280, 290));
        Assert.InRange(Cv2.CountNonZero(result.Mask) / Cv2.ContourArea(shape), .95, 1.05);

        var preview = FramePreview.Run(VisionImages.Write(image), recipe);
        Assert.Equal(clipped, preview.Warning);
        Assert.NotNull(preview.Pictures[6]);
        Assert.NotNull(preview.Pictures[7]);
        using var mask = VisionImages.Read(preview.Pictures[6]!);
        using var expected = result.Mask.CvtColor(ColorConversionCodes.GRAY2BGR);
        Assert.Equal(0, Cv2.Norm(mask, expected, NormTypes.L2));
    }

    [Fact]
    public void RejectsSmallColorSpotsAndUniformColorWithoutCap()
    {
        var finder = new BlackCapContourFinder(new());
        var plastic = new Scalar(5, 65, 75);
        using var image = new Mat(320, 320, MatType.CV_8UC3, Scalar.All(24));
        Cv2.Circle(image, new Point(160, 150), 18, plastic, -1);
        Assert.Null(finder.Find(image));
        image.SetTo(plastic);
        Assert.Null(finder.Find(image));
    }
}
