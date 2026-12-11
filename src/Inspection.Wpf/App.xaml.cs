using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Markup;
using Inspection.Camera;
using Inspection.Camera.Mvs;
using Inspection.Wpf.Equipment;

namespace Inspection.Wpf;

public partial class App : Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        FrameworkElement.LanguageProperty.OverrideMetadata(typeof(FrameworkElement),
            new FrameworkPropertyMetadata(XmlLanguage.GetLanguage(CultureInfo.CurrentCulture.IetfLanguageTag)));
        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        EquipmentSession? equipment = null;
        bool handedOff = false;
        try
        {
            equipment = new EquipmentSession(new CameraSession(new MvsCameraProvider()));
            if (new InitializationWindow(equipment).ShowDialog() != true)
                return;

            MainWindow = new MainWindow(equipment);
            MainWindow.Show();
            ShutdownMode = ShutdownMode.OnMainWindowClose;
            handedOff = true;
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "CapDefect Detector", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            if (!handedOff)
            {
                try { if (equipment is not null) await equipment.DisposeAsync(); }
                catch (Exception ex) { Trace.TraceError(ex.ToString()); }
                Shutdown();
            }
        }
    }
}
