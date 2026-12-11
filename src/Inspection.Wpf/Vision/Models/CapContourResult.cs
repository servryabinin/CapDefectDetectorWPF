using OpenCvSharp;

namespace Inspection.Wpf.Vision;

internal sealed class CapContourResult : IDisposable
{
    public Point[]? Contour { get; init; }
    public required Mat Blur2 { get; init; }

    public void Dispose() => Blur2.Dispose();
}
