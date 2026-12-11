namespace Inspection.Wpf.Equipment;

internal sealed record EncoderCalibration(double WheelDiameterMm = 48, int TicksPerTurn = 600,
    double CameraDistanceMm = 50, double RejectDistanceMm = 330)
{
    public double TicksPerMm => TicksPerTurn / (Math.PI * WheelDiameterMm);
    public double MmPerTick => 1 / TicksPerMm;
    public double CameraTicks => Math.Round(CameraDistanceMm * TicksPerMm);
    public double RejectTicks => Math.Round(RejectDistanceMm * TicksPerMm);

    public bool IsValid => double.IsFinite(WheelDiameterMm) && WheelDiameterMm > 0 && TicksPerTurn > 0
        && double.IsFinite(CameraDistanceMm) && double.IsFinite(RejectDistanceMm)
        && CameraDistanceMm >= 0 && RejectDistanceMm >= 0
        && CameraTicks is >= 0 and <= ushort.MaxValue && RejectTicks is >= 0 and <= ushort.MaxValue;
}
