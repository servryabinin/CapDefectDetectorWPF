using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Markup;
using Inspection.Camera;
using Inspection.Camera.Mvs;
using Inspection.Wpf.Equipment;
using Inspection.Wpf.Logging;

namespace Inspection.Wpf;

public partial class App : Application
{
    private readonly MvsCameraProvider cameraProvider = new();

    protected override void OnExit(ExitEventArgs e)
    {
        try { cameraProvider.Dispose(); }
        catch (Exception ex) { SystemLog.Error("Камера", "Ошибка завершения MVS SDK", ex); }
        finally { SystemLog.Flush(); base.OnExit(e); }
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        FrameworkElement.LanguageProperty.OverrideMetadata(typeof(FrameworkElement),
            new FrameworkPropertyMetadata(XmlLanguage.GetLanguage(CultureInfo.CurrentCulture.IetfLanguageTag)));
        base.OnStartup(e);
        SystemLog.Initialize();
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            SystemLog.Critical("Исключение приложения", "Необработанное исключение", args.ExceptionObject as Exception
                ?? new Exception(args.ExceptionObject?.ToString() ?? "Неизвестная ошибка"));
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            SystemLog.Error("Фоновая задача", "Необработанное исключение фоновой задачи", args.Exception);
            args.SetObserved();
        };
        DispatcherUnhandledException += (_, args) =>
        {
            SystemLog.Critical("Интерфейс", "Необработанное исключение WPF", args.Exception);
        };
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        EquipmentSession? equipment = null;
        bool handedOff = false;
        try
        {
            equipment = new EquipmentSession(new CameraSession(cameraProvider));
            if (new InitializationWindow(equipment).ShowDialog() != true)
                return;

            MainWindow = new MainWindow(equipment);
            MainWindow.Show();
            ShutdownMode = ShutdownMode.OnMainWindowClose;
            handedOff = true;
        }
        catch (Exception ex)
        {
            SystemLog.Critical("Запуск", "Не удалось запустить приложение", ex);
            MessageBox.Show(ex.Message, "CapDefect Detector", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            if (!handedOff)
            {
                try { if (equipment is not null) await equipment.DisposeAsync(); }
                catch (Exception ex) { SystemLog.Error("Завершение", "Ошибка отключения оборудования", ex); }
                Shutdown();
            }
        }
    }
}
