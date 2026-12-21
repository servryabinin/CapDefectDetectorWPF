using OpenCvSharp;

namespace Inspection.Wpf.Vision.Contours.Helpers;

internal sealed class CapContourResult : IDisposable
{
    public Point[]? Contour { get; init; }
    public required Mat Mask { get; init; }
    public bool Clipped { get; init; }

    public void Dispose() => Mask.Dispose();
}
