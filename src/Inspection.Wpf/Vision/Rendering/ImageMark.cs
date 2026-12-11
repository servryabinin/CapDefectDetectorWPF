using OpenCvSharp;

namespace Inspection.Wpf.Vision;

internal sealed record ImageMark(Point[] Points, Scalar Color, int Thickness = 2, bool Closed = true,
    bool Filled = false, double Opacity = 0.22, Point[][]? Holes = null,
    string? Text = null, Point? TextOrigin = null);
