namespace Inspection.Wpf.Vision;

internal sealed record InspectionCounts(int Total = 0, int Good = 0, int Bad = 0, int Duplicates = 0,
    int Ovality = 0, int Inclusion = 0, int Paint = 0, int Obloy = 0, int Underfill = 0, int ContourNotFound = 0, int MissedFrames = 0,
    double FrameMilliseconds = 0, double OvalityMilliseconds = 0, double InclusionMilliseconds = 0,
    double PaintMilliseconds = 0, double ObloyMilliseconds = 0, double UnderfillMilliseconds = 0)
{
    public double OvalityPercent => Percent(Ovality);
    public double InclusionPercent => Percent(Inclusion);
    public double PaintPercent => Percent(Paint);
    public double ObloyPercent => Percent(Obloy);
    public double UnderfillPercent => Percent(Underfill);
    public double GoodPercent => Percent(Good);
    public double BadPercent => Percent(Bad);
    private double Percent(int count) => Total == 0 ? 0 : count * 100.0 / Total;
}
