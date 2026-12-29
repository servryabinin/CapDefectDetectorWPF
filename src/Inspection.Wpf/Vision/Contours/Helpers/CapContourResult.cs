using OpenCvSharp;

namespace Inspection.Wpf.Vision.Contours.Helpers;

internal sealed class CapContourResult : IDisposable
{
    public Point[]? Contour { get; init; }
    public required Mat Mask { get; init; }
    public bool Clipped { get; init; }
    // Геометрия до замыкания силуэта, если обод удалось найти по вставке.
    public RotatedRect? Rim { get; init; }
    public Point[] BeltHoles { get; init; } = [];
    public int HoleRadius { get; init; }

    public void Dispose() => Mask.Dispose();
}
