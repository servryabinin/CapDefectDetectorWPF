using System.Buffers.Binary;
using System.Net;
using MvCameraControl;

namespace Inspection.Camera.Mvs;

public sealed class MvsCameraProvider : ICameraProvider
{
    private const DeviceTLayerType GigE = DeviceTLayerType.MvGigEDevice | DeviceTLayerType.MvGenTLGigEDevice;

    public IReadOnlyList<CameraInfo> Discover()
    {
        AcquireSdk();
        try
        {
            return Enumerate().Select(info => Describe(info) with
            {
                Available = DeviceEnumerator.IsDeviceAccessible(info, DeviceAccessMode.AccessExclusive)
            }).ToArray();
        }
        finally
        {
            ReleaseSdk();
        }
    }

    public ICamera Open(CameraInfo camera)
    {
        AcquireSdk();
        IDevice? device = null;
        try
        {
            var match = Enumerate().FirstOrDefault(candidate => Describe(candidate) == camera with { Available = null })
                ?? throw new InvalidOperationException("Камера больше не обнаруживается. Обновите список.");
            device = DeviceFactory.CreateDevice(match);
            MvsCamera.Check(device.Open(), "Открытие камеры");
            return new MvsCamera(device, camera, ReleaseSdk);
        }
        catch
        {
            try { device?.Dispose(); }
            finally { ReleaseSdk(); }
            throw;
        }
    }

    private static readonly object SdkLock = new();
    private static int sdkUsers;

    private static void AcquireSdk()
    {
        lock (SdkLock)
        {
            if (sdkUsers == 0)
                MvsCamera.Check(SDKSystem.Initialize(), "Инициализация MVS SDK");
            sdkUsers++;
        }
    }

    private static void ReleaseSdk()
    {
        lock (SdkLock)
        {
            if (--sdkUsers == 0)
                SDKSystem.Finalize();
        }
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
