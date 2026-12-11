namespace Inspection.Wpf.Vision;

public enum CapType { Unspecified, Dark, Colorless, Colored }
public enum CapContrast { Unspecified, Low, High }
public enum DefectType { Ovality, Inclusion, Paint, Obloy, Underfill }
public enum ContourStage { Original, Saturation, Color, Window, Morphology, Median, Canny, Corrected }

public sealed record CapRecipe
{
    public string Name { get; set; } = "";
    public CapType CapType { get; set; }
    public CapContrast Contrast { get; set; }
    public byte CapsColor { get; set; } = 128;
    public int Window { get; set; } = 5;
    public int MorphSize { get; set; } = 3;
    public int MorphSize2 { get; set; } = 3;
    public int CameraSaturation { get; set; } = 128;
    public float ContourCorrectionColor { get; set; } = 1.15f;
    public int CameraSaturationBlackOrBrown { get; set; } = 128;
    public int MedianFilter { get; set; } = 3;
    public int CannyThreshold { get; set; } = 10;
    public float ContourCorrectionBlackOrBrown { get; set; } = 1.15f;
}
