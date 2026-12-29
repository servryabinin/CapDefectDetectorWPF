using OpenCvSharp;
using System.Text.Json.Serialization;

namespace Inspection.Wpf.Vision;

public class ObloyDefectSettings : IJsonOnDeserializing
{
    // Размеры задаются в пикселях исходного кадра. Имена прежних полей сохранены для JSON.
    public double FitTolerance { get; set; } = 3;
    public int InnerMargin { get; set; } = 4;
    public double CapFlashOffset { get; set; } = 40;
    public double EdgeTolerance { get; set; } = 2;
    public double ConnectionGap { get; set; } = 8;

    public int BlurRadius { get; set; } = 2;
    public int ThresholdPercent { get; set; } = 30;
    public double ColorGain { get; set; } = 1;
    public int GlintContrast { get; set; } = 32;

    public double NoiseContourArea { get; set; } = 6;
    public MorphShapes MorphShape { get; set; } = MorphShapes.Ellipse;
    public MorphTypes MorphType { get; set; } = MorphTypes.Close;
    public int KernelSize { get; set; } = 3;
    public int MorphIterations { get; set; } = 1;

    public double MinAreaObloy { get; set; } = 150;
    public double MinHeight { get; set; } = 6;
    public double MinArcLength { get; set; } = 2;

    // У старых профилей ширина кольца могла быть всего 3 пикселя.
    // Сохраняем их прежний отступ, не добавляем недостижимый порог высоты.
    void IJsonOnDeserializing.OnDeserializing()
    {
        EdgeTolerance = 3;
        MinHeight = 0;
        MinArcLength = 0;
    }
}
