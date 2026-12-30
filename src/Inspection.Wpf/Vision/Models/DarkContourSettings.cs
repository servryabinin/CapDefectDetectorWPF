namespace Inspection.Wpf.Vision;

// Размеры в процентах масштабируются с кадром или найденным радиусом обода.
public sealed record DarkContourSettings(
    int BlurRadius = 2,
    double Sigma = 1.2,
    double InsertPercent = 18,
    int InsertBias = 0,
    double RimRatio = 1.63,
    int MinRise = 7,
    bool ExcludeHoles = true,
    double HolePercent = 14.6,
    int ThresholdBias = 0,
    int GlintContrast = 24,
    double ClosePercent = 4.9,
    double OpenPercent = 2.1,
    int Tolerance = 5, // Сохранение старых рецептов, в поиске контура не используется.
    double Gain = 1.3,
    bool Adaptive = false,
    int MinSupportPercent = 40,
    int MedianRadius = 2)
{
    public void Validate()
    {
        if (BlurRadius is < 0 or > 10 || !(Sigma is >= .1 and <= 10) ||
            !(InsertPercent is >= 10 and <= 23) || InsertBias is < -21 or > 150 ||
            !(RimRatio is >= 1.25 and <= 2.1) || MinRise is < 1 or > 120 ||
            !(HolePercent is >= 5 and <= 25) || ThresholdBias is < -25 or > 30 ||
            GlintContrast is < 0 or > 200 || !(ClosePercent is >= 0 and <= 15) ||
            !(OpenPercent is >= 0 and <= 10) || !(Gain is >= 1 and <= 5) ||
            MinSupportPercent is < 1 or > 100 || MedianRadius is < 0 or > 10)
            throw new ArgumentException("Проверьте параметры контура чёрной крышки.");
    }
}
