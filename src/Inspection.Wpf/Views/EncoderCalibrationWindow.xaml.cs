using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Inspection.Wpf.Equipment;

namespace Inspection.Wpf;

public partial class EncoderCalibrationWindow : Window
{
    internal EncoderCalibrationWindow(EncoderCalibration calibration)
    {
        InitializeComponent();
        Diameter.Text = calibration.WheelDiameterMm.ToString(CultureInfo.CurrentCulture);
        Pulses.Text = calibration.TicksPerTurn.ToString(CultureInfo.CurrentCulture);
        ToCamera.Text = calibration.CameraDistanceMm.ToString(CultureInfo.CurrentCulture);
        ToReject.Text = calibration.RejectDistanceMm.ToString(CultureInfo.CurrentCulture);
        ToCameraTolerance.Text = calibration.CameraToleranceMm.ToString(CultureInfo.CurrentCulture);
        ToRejectTolerance.Text = calibration.RejectToleranceMm.ToString(CultureInfo.CurrentCulture);
    }

    internal EncoderCalibration? Value { get; private set; }

    private void Recalculate(object sender, TextChangedEventArgs e)
    {
        if (AcceptButton is null || ToCameraTolerance is null || ToRejectTolerance is null)
            return;
        var valid = TryRead(out var result);
        Value = valid ? result : null;
        AcceptButton.IsEnabled = valid;
        MillimetersPerTick.Text = valid ? $"{result.MmPerTick:F4}" : "—";
        TicksPerMillimeter.Text = valid ? $"{result.TicksPerMm:F4}" : "—";
        CameraTicks.Text = valid ? $"{result.CameraTicks:F0}" : "—";
        RejectTicks.Text = valid ? $"{result.RejectTicks:F0}" : "—";
        CameraToleranceTicks.Text = valid ? $"{result.CameraToleranceTicks:F0}" : "—";
        RejectToleranceTicks.Text = valid ? $"{result.RejectToleranceTicks:F0}" : "—";
        Status.Text = valid ? "" : "Проверьте значения. Диаметр и число тиков за оборот должны быть положительными, результат — от 0 до 65535 тиков.";
    }

    private bool TryRead(out EncoderCalibration calibration)
    {
        calibration = new();
        if (!int.TryParse(Diameter.Text, NumberStyles.Integer, CultureInfo.CurrentCulture, out int diameter)
            || diameter is < 1 or > 500
            || !int.TryParse(Pulses.Text, NumberStyles.Integer, CultureInfo.CurrentCulture, out int pulses)
            || pulses is < 1 or > 15000
            || !double.TryParse(ToCamera.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out double camera)
            || camera is < 1 or > 10000
            || !double.TryParse(ToReject.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out double reject)
            || reject is < 1 or > 10000
            || !double.TryParse(ToCameraTolerance.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out double cameraTolerance)
            || cameraTolerance is < 0 or > 10000
            || !double.TryParse(ToRejectTolerance.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out double rejectTolerance)
            || rejectTolerance is < 0 or > 10000)
            return false;
        calibration = new(diameter, pulses, camera, reject, cameraTolerance, rejectTolerance);
        return calibration.IsValid;
    }

    private void Accept(object sender, RoutedEventArgs e)
    {
        if (Value is not null)
            DialogResult = true;
    }
}
