using System.Collections;
using System.Windows.Media.Imaging;
using Inspection.Wpf.Studio;

namespace Inspection.Wpf.ViewModels;

internal sealed record StudioStep(string Header, ICollection Fields, string Template, string? Hint = null);

internal abstract class StudioEditor(BitmapSource? input, Func<Task<BitmapSource>> captureImage)
{
    public abstract string Title { get; }
    public abstract string Heading { get; }
    public abstract string InputTitle { get; }
    public BitmapSource? Input { get; set; } = input;
    public Task<BitmapSource> CaptureAsync() => captureImage();
    public abstract StudioStep[] CreateSteps(Action changed);
    public abstract void Reset();
    public abstract void Validate();

    // Snapshot the UI draft before handing the frame to the background worker.
    public abstract Func<FramePreview> PreparePreview(BitmapSource frame);
}
