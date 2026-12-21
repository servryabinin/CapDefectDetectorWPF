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
