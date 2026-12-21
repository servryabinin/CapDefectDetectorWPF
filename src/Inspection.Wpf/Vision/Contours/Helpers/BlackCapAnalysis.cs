using OpenCvSharp;

namespace Inspection.Wpf.Vision.Contours.Helpers;

internal sealed class BlackCapAnalysis : IDisposable
{
    // Матрицы принадлежат одному запуску. При неудаче остаются пройденные этапы.
    public Mat Smoothed { get; } = new();
    public Mat Material { get; } = new();
    public Mat Mask { get; } = new();
    public RotatedRect? Insert { get; set; }
    public int InsertThreshold { get; set; }
    public RotatedRect? Rim { get; set; }
    public double Support { get; set; }
    public int HoleRadius { get; set; }
    public Point[] BeltHoles { get; set; } = [];
    public int DarkThreshold { get; set; }
    public int LightThreshold { get; set; }
    public string Channel { get; set; } = "Тёмный";
    public int Contrast { get; set; }
    public int ColorThreshold { get; set; }
    public int ThinFlashRegions { get; set; }
    public Point[] Outline { get; set; } = [];
    public bool Clipped { get; set; }
    public string? Failure { get; set; }

    public void Dispose()
    {
        Smoothed.Dispose();
        Material.Dispose();
        Mask.Dispose();
    }
}
