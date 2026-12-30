using Inspection.Wpf;
using Inspection.Wpf.Settings;
using Inspection.Wpf.ViewModels;
using Inspection.Wpf.Vision;
using OpenCvSharp;
using Xunit;

namespace Inspection.Tests;

public sealed class DetectorStudioTests
{
    [Theory]
    [InlineData(DefectType.Ovality, 3, 1)]
    [InlineData(DefectType.Inclusion, 6, 12)]
    [InlineData(DefectType.Paint, 6, 6)]
    [InlineData(DefectType.Obloy, 6, 6)]
    [InlineData(DefectType.Underfill, 6, 8)]
    public void StudioShowsEveryStepAndMatchesInspection(DefectType type, int stageCount, int fieldCount)
    {
        var settings = new DefectSettings();
        var recipe = new CapRecipe { CapType = CapType.Dark };
        using var image = new Mat(InspectionFrameTests.CapSize, InspectionFrameTests.CapSize,
            MatType.CV_8UC3, InspectionFrameTests.CapPixels());
        var input = VisionImages.Write(image);
        var editor = new DetectorEditor(type, recipe, settings, input, () => Task.FromResult(input));
        var steps = editor.CreateSteps(() => { });
        var fields = steps.SelectMany(s => s.Fields.Cast<DetectorParameterRow>()).ToArray();

        Assert.Equal(stageCount, steps.Length);
        Assert.Equal(fieldCount, fields.Length);
        Assert.Equal(fieldCount, fields.Select(f => f.Name).Distinct().Count());
        Assert.All(fields, f => Assert.True(f.IsChoice || f.IsNumeric));
        editor.Validate();

        var preview = editor.PreparePreview(input)();
        Assert.Equal(stageCount, preview.Pictures.Length);
        Assert.All(preview.Pictures, picture => Assert.True(picture?.IsFrozen));
        Assert.All(preview.Captions, caption => Assert.False(string.IsNullOrWhiteSpace(caption)));
        using var result = VisionImages.Read(preview.Pictures[^1]!);
        var defects = InspectionProcessor.Inspect(image, recipe, settings, [type],
            output => Assert.Equal(0, Cv2.Norm(result, output, NormTypes.L2)));
        Assert.Equal(defects.Contains(type), preview.HasDefect);
    }

    [Fact]
    public void RecalculationsUseTheSelectedRecipeAndSnapshotTheThreshold()
    {
        using var image = new Mat(340, 360, MatType.CV_8UC3, Scalar.Black);
        Cv2.Ellipse(image, new Point(180, 170), new Size(110, 85), 0, 0, 360, Scalar.LimeGreen, -1);
        var input = VisionImages.Write(image);
        // Keep the synthetic ellipse within the recipe's correction limit to isolate the detector threshold.
        var recipe = new CapRecipe { CapType = CapType.Colored, Contrast = CapContrast.High, ContourCorrectionColor = 2f };
        var editor = new DetectorEditor(DefectType.Ovality, recipe, new(), input, () => Task.FromResult(input));
        var threshold = editor.CreateSteps(() => { }).SelectMany(s => s.Fields.Cast<DetectorParameterRow>()).Single();
        threshold.NumericText = "0,6";
        var first = editor.PreparePreview(input);
        threshold.NumericText = "0.95";
        var second = editor.PreparePreview(input);
        var original = first();
        var updated = second();
        Assert.False(original.HasDefect, original.Captions[1]);
        Assert.True(updated.HasDefect, updated.Captions[1]);
    }

    [Fact]
    public void DetectorResetAndValidationUseOnlyTheirOwnDraft()
    {
        var original = new DefectSettings { Name = "Контроль" };
        original.Paint.SMin = 0.4;
        original.Inclusion.BlockSize = 21;
        var draft = JsonSettings.Clone(original);
        var editor = new DetectorEditor(DefectType.Inclusion, new(), draft, null, () => throw new NotSupportedException());
        var fields = editor.CreateSteps(() => { }).SelectMany(s => s.Fields.Cast<DetectorParameterRow>());
        var size = fields.Single(f => f.Name == DetectorParameterLabels.InclusionBlockSize);
        size.NumericText = "4";
        Assert.Throws<ArgumentException>(editor.Validate);
        size.NumericText = "7.5";
        Assert.Throws<FormatException>(editor.Validate);
        size.NumericText = "7";
        editor.Validate();
        Assert.Equal(7, draft.Inclusion.BlockSize);
        Assert.Equal(21, original.Inclusion.BlockSize);
        editor.Reset();
        Assert.Equal(new InclusionDefectSettings().BlockSize, draft.Inclusion.BlockSize);
        Assert.Equal(0.4, draft.Paint.SMin);
        Assert.Equal(original.Name, draft.Name);
    }

    [Fact]
    public void FlashEditorKeepsOneVisibleThresholdAndOneAreaFilter()
    {
        var type = CapType.Dark;
        var draft = new DefectSettings();
        var steps = DetectorParameters.Create(DefectType.Obloy, () => draft, () => { }, () => type);
        var selection = steps.Single(s => s.Stage == DetectorStage.FlashBinary).Fields;
        var mode = selection.Single(f => f.IsChoice);
        var threshold = selection.Single(f => f.IsNumeric);
        var area = Assert.Single(steps.Single(s => s.Stage == DetectorStage.FlashContours).Fields);
        Assert.Equal(DetectorParameterLabels.ObloyMinimumArea, area.Name);
        area.NumericText = "35";
        Assert.Equal(35, draft.Obloy.MinAreaObloy);
        threshold.NumericText = "9";
        Assert.Equal(9, draft.Obloy.DarkThreshold);
        mode.SelectedValue = ObloyMode.Color;
        Assert.Equal(draft.Obloy.ColorThreshold.ToString(), threshold.NumericText);
        threshold.NumericText = "151";
        mode.SelectedValue = ObloyMode.Recipe;
        Assert.Equal("9", threshold.NumericText);
        type = CapType.Colored;
        threshold.RefreshValue();
        Assert.Equal("151", threshold.NumericText);
        type = CapType.Colorless;
        threshold.RefreshValue();
        Assert.Equal(draft.Obloy.LightThreshold.ToString(), threshold.NumericText);
    }

    [Fact]
    public void UnderfillKeepsContrastLinkedToCapTypeWhenChangingProfiles()
    {
        var draft = new DefectSettings();
        var fields = DetectorParameters.Create(DefectType.Underfill, () => draft, () => { }, () => CapType.Colorless)
            .Single(s => s.Stage == DetectorStage.ColorCorrection).Fields;
        var type = fields.Single(f => f.Name == DetectorParameterLabels.UnderfillCapType);
        var contrast = fields.Single(f => f.Name == DetectorParameterLabels.UnderfillContrast);
        Assert.False(contrast.Enabled);
        type.SelectedValue = CapType.Colored;
        Assert.True(contrast.Enabled);
        contrast.SelectedValue = CapContrast.High;
        Assert.Equal(CapContrast.High, draft.Underfill.Contrast);
        type.SelectedValue = CapType.Dark;
        Assert.False(contrast.Enabled);
        Assert.Equal(CapContrast.Unspecified, contrast.SelectedValue);
        var previous = draft;
        draft = new();
        foreach (var field in fields) field.RefreshValue();
        type.SelectedValue = CapType.Colored;
        Assert.Equal(CapType.Dark, previous.Underfill.CapType);
        Assert.Equal(CapType.Colored, draft.Underfill.CapType);
    }
}
