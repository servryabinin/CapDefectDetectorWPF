using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Net;
using MvCameraControl;

namespace Inspection.Camera.Mvs;

public sealed class MvsCameraProvider : ICameraProvider, IDisposable
{
    private const DeviceTLayerType GigE = DeviceTLayerType.MvGigEDevice | DeviceTLayerType.MvGenTLGigEDevice;
    private const DeviceAccessMode Access = DeviceAccessMode.AccessExclusive;

    // EnumDevices заменяет общий список устройств внутри MVS. Пока используем
    // полученные IDeviceInfo, другой поиск или завершение SDK недопустимы.
    private static readonly object SdkLock = new();
    private static int sdkUsers;
    private bool initialized;
    private bool disposed;

    public IReadOnlyList<CameraInfo> Discover()
    {
        lock (SdkLock)
        {
            EnsureInitialized();
            return Enumerate().Select(info => Describe(info) with
            {
                Available = DeviceEnumerator.IsDeviceAccessible(info, Access)
            }).ToArray();
        }
    }

    public ICamera Open(CameraInfo camera)
    {
        lock (SdkLock)
        {
            EnsureInitialized();
            var match = Enumerate().FirstOrDefault(candidate => Describe(candidate) == camera with { Available = null })
                ?? throw new InvalidOperationException("Камера больше не обнаруживается. Обновите список.");
            // Состояние из окна выбора могло измениться в обе стороны.
            if (!DeviceEnumerator.IsDeviceAccessible(match, Access))
                throw Unavailable(camera);

            if (match is IGigEDeviceInfo { VirtualDevice: true })
            {
                var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                CheckVirtualCameraFolders(Path.Combine(windows, "Temp", "VirtualCamera", "Cameras"), camera.SerialNumber);
            }

            Trace.TraceInformation("MVS: открытие камеры {0} ({1}, {2})", camera.SerialNumber, camera.Address, camera.Transport);
            var device = DeviceFactory.CreateDevice(match);
            try
            {
                int result = device.Open();
                if (result is MvError.MV_E_ACCESS_DENIED or MvError.MV_E_BUSY)
                    throw Unavailable(camera, result);
                MvsCamera.Check(result, "Открытие камеры");
                var opened = new MvsCamera(device, camera, Close);
                sdkUsers++;
                return opened;
            }
            catch
            {
                device.Dispose();
                throw;
            }
        }
    }

    private static InvalidOperationException Unavailable(CameraInfo camera, int? code = null) =>
        new($"Камера {camera.SerialNumber} занята или недоступна. Закройте подключение в MVS или другом приложении и повторите попытку."
            + (code is int value ? $" MVS 0x{value:X8}" : ""));

    internal static void CheckVirtualCameraFolders(string camerasRoot, string serial)
    {
        if (string.IsNullOrEmpty(serial) || serial is "." or ".." || serial.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InvalidOperationException("Некорректный серийный номер виртуальной камеры MVS.");

        var folder = Path.Combine(camerasRoot, serial);
        if (!Directory.Exists(folder) || Directory.Exists(Path.Combine(folder, "RGB24")) ||
            Directory.Exists(Path.Combine(folder, "Mono8")))
            return;

        throw new InvalidOperationException($"У виртуальной камеры {serial} отсутствуют папки кадров. "
            + $"Восстановите RGB24 или Mono8 в {folder} и повторите подключение.");
    }

    // Приложение удерживает SDK между поиском, открытием и переподключениями.
    // Открытая камера дополнительно удерживает SDK до освобождения её дескриптора.
    private void EnsureInitialized()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (initialized) return;
        if (sdkUsers == 0)
            MvsCamera.Check(SDKSystem.Initialize(), "Инициализация MVS SDK");
        sdkUsers++;
        initialized = true;
    }

    private static void Close(IDevice device)
    {
        lock (SdkLock)
        {
            try { MvsCamera.Check(device.Close(), "Закрытие камеры"); }
            finally
            {
                try { device.Dispose(); }
                finally { ReleaseSdk(); }
            }
        }
    }

    public void Dispose()
    {
        lock (SdkLock)
        {
            if (disposed) return;
            disposed = true;
            if (initialized) ReleaseSdk();
        }
    }

    private static void ReleaseSdk()
    {
        if (--sdkUsers == 0)
            MvsCamera.Check(SDKSystem.Finalize(), "Завершение MVS SDK");
    }

    private static List<IDeviceInfo> Enumerate()
    {
        MvsCamera.Check(DeviceEnumerator.EnumDevices(GigE, out var devices), "Поиск камер GigE");
        return devices;
    }

    private static CameraInfo Describe(IDeviceInfo info)
    {
        var address = "";
        if (info is IGigEDeviceInfo gigE)
        {
            Span<byte> octets = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(octets, gigE.CurrentIp);
            address = new IPAddress(octets).ToString();
        }

        return new CameraInfo(info.ManufacturerName, info.ModelName, info.SerialNumber, info.TLayerType.ToString(), address);
    }
}
