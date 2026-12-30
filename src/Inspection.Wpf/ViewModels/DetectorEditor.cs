using System.Windows.Media.Imaging;
using Inspection.Wpf.Settings;
using Inspection.Wpf.Studio;
using Inspection.Wpf.Vision;

namespace Inspection.Wpf.ViewModels;

internal sealed class DetectorEditor(DefectType type, CapRecipe recipe, DefectSettings draft,
    BitmapSource? input, Func<Task<BitmapSource>> captureImage) : StudioEditor(input, captureImage)
{
    private DetectorStep[] steps = [];
    public DefectType Type { get; } = type;
    public override string Heading => EnumHelper.Description(Type);
    public override string Title => $"Настройка детектора — {Heading}";
    public override string InputTitle => "Кадр из тестирования";

    public override StudioStep[] CreateSteps(Action changed)
    {
        steps = DetectorParameters.Create(Type, () => draft, changed, () => recipe.CapType);
        return steps.Select(s => new StudioStep(s.Header, s.Fields, "DetectorParameter")).ToArray();
    }

    public override void Reset()
    {
        switch (Type)
        {
            case DefectType.Ovality: draft.Ovality = new(); break;
            case DefectType.Inclusion: draft.Inclusion = new(); break;
            case DefectType.Paint: draft.Paint = new(); break;
            case DefectType.Obloy: draft.Obloy = new(); break;
            case DefectType.Underfill: draft.Underfill = new(); break;
            default: throw new ArgumentOutOfRangeException(nameof(Type));
        }
    }

    public override void Validate()
    {
        foreach (var step in steps)
            foreach (var field in step.Fields)
                field.Validate();
        InspectionProcessor.Validate(draft, [Type]);
    }

    public override Func<FramePreview> PreparePreview(BitmapSource frame)
    {
        var snapshot = JsonSettings.Clone(draft);
        var order = steps.Select(s => s.Stage).ToArray();
        return () => FramePreview.RunDetector(frame, recipe, snapshot, Type, order);
    }
}
