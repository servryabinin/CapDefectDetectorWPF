using Inspection.Wpf.Settings;
using Inspection.Wpf.ViewModels;
using Inspection.Wpf.Vision;
using Inspection.Wpf.Vision.Contours;
using OpenCvSharp;
using Xunit;

namespace Inspection.Tests;

public sealed class RecipeTests
{
    [Fact]
    public void AlgorithmAndColorChoicesEnableOnlyApplicableSettings()
    {
        var recipe = new CapRecipe();
        int edits = 0;
        var fields = new RecipeParameters(recipe, () => edits++);
        Assert.Equal(2, fields.Algorithm.Choices.Length);
        Assert.Equal(16, fields.Dark.Count);
        var subtype = Assert.IsType<RecipeChoice>(fields.Color[0]);
        var contrast = Assert.IsType<RecipeChoice>(fields.Color[1]);
        var threshold = fields.Color.Single(f => f.Stage == 3);
        Assert.Equal(2, subtype.Choices.Length);
        Assert.False(contrast.Enabled);
        Assert.True(threshold.Enabled);
        subtype.Selected = CapType.Colored;
        Assert.True(contrast.Enabled);
        contrast.Selected = CapContrast.High;
        Assert.False(threshold.Enabled);
        subtype.Selected = CapType.Colorless;
        Assert.False(contrast.Enabled);
        Assert.True(threshold.Enabled);
        subtype.Selected = CapType.Colored;
        contrast.Selected = CapContrast.Low;
        Assert.True(threshold.Enabled);
        fields.Algorithm.Selected = RecipeAlgorithm.Dark;
        Assert.All(fields.Color, f => Assert.False(f.Enabled));
        var adaptive = fields.Dark.OfType<RecipeFlag>().Single(f => f.Stage == 1);
        Assert.False(adaptive.Checked);
        Assert.Equal(2, fields.Dark.Count(f => !f.Enabled));
        adaptive.Checked = true;
        Assert.All(fields.Dark, f => Assert.True(f.Enabled));
        var holes = fields.Dark.OfType<RecipeFlag>().Single(f => f.Stage == 5);
        holes.Checked = false;
        Assert.False(fields.Dark.OfType<RecipeNumber>().Single(n => n.Stage == 5).Enabled);
        fields.Algorithm.Selected = RecipeAlgorithm.Color;
        Assert.Equal(CapType.Colored, recipe.CapType);
        Assert.Equal(CapContrast.Low, recipe.Contrast);
        Assert.Equal(9, edits);
    }

    [Fact]
    public void SwitchingAdaptiveContourPreservesDisabledSettings()
    {
        var recipe = new CapRecipe { CapType = CapType.Dark };
        var fields = new RecipeParameters(recipe, () => { });
        var adaptive = fields.Dark.OfType<RecipeFlag>().Single(f => f.Stage == 1);
        var support = fields.Dark.OfType<RecipeNumber>().Single(n => n.Name == "Мин. доля обода, %");
        var median = fields.Dark.OfType<RecipeNumber>().Single(n => n.Name == "Радиус медианы, пикс.");
        adaptive.Checked = true;
        support.Text = "63";
        median.Text = "4";
        adaptive.Checked = false;
        Assert.False(support.Enabled);
        Assert.False(median.Enabled);
        adaptive.Checked = true;
        Assert.True(support.Enabled);
        Assert.True(median.Enabled);
        Assert.Equal("63", support.Text);
        Assert.Equal("4", median.Text);
    }

    [Theory]
    [InlineData("1,8")]
    [InlineData("1.8")]
    public void DraftIsIsolatedAndAcceptPreservesSelectedAlgorithm(string input)
    {
        var initial = new CapRecipe { Name = "Образец", CapType = CapType.Colored, Contrast = CapContrast.Low };
        var editor = new RecipeEditor(initial, RecipeAlgorithm.Dark, null, () => throw new NotSupportedException());
        var fields = new RecipeParameters(editor.Draft, () => { });
        var sigma = fields.Dark.OfType<RecipeNumber>().Single(n => n.Name == "Сигма");
        sigma.Text = input;
        Assert.Throws<FormatException>(() => sigma.Text = "0");
        Assert.Equal(1.2, initial.Dark.Sigma);
        Assert.Equal(CapType.Colored, initial.CapType);
        var accepted = editor.Accept(initial.Algorithm);
        Assert.Equal(CapType.Colored, accepted.CapType);
        Assert.Equal(1.8, accepted.Dark.Sigma);
        Assert.Equal(CapContrast.Low, accepted.Contrast);
        editor.Reset();
        Assert.Equal(new DarkContourSettings(), editor.Draft.Dark);
        Assert.Equal(1.8, accepted.Dark.Sigma);
    }

    [Theory]
    [InlineData("Unspecified", CapType.Colorless)]
    [InlineData("Colorless", CapType.Colorless)]
    [InlineData("Colored", CapType.Colored)]
    [InlineData("Dark", CapType.Dark)]
    public void OldRecipesLoadAndNewSettingsRoundTrip(string type, CapType expected)
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, $$"""{"CapType":"{{type}}","CannyThreshold":7,"MedianFilter":5,"CapsColor":99}""");
            var recipe = JsonSettings.ReadRecipe(path);
            Assert.Equal(expected, recipe.CapType);
            Assert.Equal(99, recipe.CapsColor);
            Assert.Equal(new DarkContourSettings(), recipe.Dark);
            InspectionProcessor.Validate(recipe);
            recipe.Dark = new(3, 1.6, 18.5, -4, 1.57, 8, false, 15, -3, 41, 5.2, 1.7, 8, 1.4, true, 55, 1);
            recipe.ColorType = CapType.Colored;
            recipe.Contrast = CapContrast.High;
            JsonSettings.Write(path, recipe);
            Assert.DoesNotContain("CannyThreshold", File.ReadAllText(path));
            Assert.Equal(recipe, JsonSettings.ReadRecipe(path));
            Assert.Equal(recipe, JsonSettings.Clone(recipe));
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(CapType.Colorless, typeof(ColorOrColorlessCapContourFinder))]
    [InlineData(CapType.Colored, typeof(ColorOrColorlessCapContourFinder))]
    [InlineData(CapType.Dark, typeof(BlackCapContourFinder))]
    public void RecipeChoosesContourFinder(CapType type, Type expected)
    {
        var finder = CapContourFinder.Create(new CapRecipe { CapType = type });
        Assert.IsType(expected, finder);
        using var empty = new Mat();
        Assert.Null(finder.Find(empty));
    }

    [Fact]
    public void DarkBranchReturnsStudioSilhouetteAndNoFallbackForMissingInsert()
    {
        using var img = new Mat(InspectionFrameTests.CapSize, InspectionFrameTests.CapSize,
            MatType.CV_8UC3, InspectionFrameTests.CapPixels());
        var recipe = new CapRecipe { CapType = CapType.Dark };
        using var expected = new BlackCapContourFinder(recipe.Dark).Analyze(img);
        using var result = CapContourFinder.Create(recipe).Find(img);
        Assert.NotNull(result);
        Assert.Equal(expected.Outline, result.Contour);
        Assert.Equal(0, Cv2.Norm(expected.Mask, result.Mask, NormTypes.L2));
        Assert.Equal(MatType.CV_8UC1, result.Mask.Type());
        using var empty = new Mat(img.Size(), img.Type(), Scalar.Black);
        Assert.Null(CapContourFinder.Create(recipe).Find(empty));
        Assert.Throws<InvalidOperationException>(() =>
            InspectionProcessor.Inspect(empty, recipe, new(), [DefectType.Ovality], _ => { }));
    }

    [Fact]
    public void StrongContrastIgnoresColorThresholdAndShowsAllStages()
    {
        using var img = new Mat(340, 360, MatType.CV_8UC3, Scalar.Black);
        Cv2.Circle(img, new Point(180, 170), 100, Scalar.LimeGreen, -1);
        var recipe = new CapRecipe { CapType = CapType.Colored, Contrast = CapContrast.High, CapsColor = 1 };
        var stages = new List<ContourStage>();
        var finder = new ColorOrColorlessCapContourFinder(recipe, (stage, _) => stages.Add(stage));
        using var first = finder.Find(img);
        using var second = CapContourFinder.Create(recipe with { CapsColor = 255 }).Find(img);
        Assert.NotNull(first?.Contour);
        Assert.Equal(first.Contour, second?.Contour);
        Assert.Equal(Enum.GetValues<ContourStage>().Where(x => x != ContourStage.Corrected), stages);
    }
}
