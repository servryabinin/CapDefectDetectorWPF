namespace Inspection.Wpf.Vision.Contours.Helpers;

internal readonly record struct CapColorProfile(int High, int Low, double Weight, double Offset, double Delta,
    double LowBelt, double LowDifference, double[] Belt, double[] Wall)
{
    public string Label => Weight == 0 ? Channel(High) : $"{Channel(High)} − {Channel(Low)}";
    private static string Channel(int c) => c switch { 0 => "B", 1 => "G", _ => "R" };
}
