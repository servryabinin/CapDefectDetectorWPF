using System.Buffers.Binary;
using System.Net;
using MvCameraControl;

namespace Inspection.Camera.Mvs;

public sealed class MvsCameraProvider : ICameraProvider
{
    private const DeviceTLayerType GigE = DeviceTLayerType.MvGigEDevice | DeviceTLayerType.MvGenTLGigEDevice;

    public IReadOnlyList<CameraInfo> Discover()
    {
        MvsCamera.Check(SDKSystem.Initialize(), "Инициализация MVS SDK");
        try
        {
            return Enumerate().Select(Describe).ToArray();
        }
        finally
        {
            SDKSystem.Finalize();
        }
    }

    public ICamera Open(CameraInfo camera)
    {
        MvsCamera.Check(SDKSystem.Initialize(), "Инициализация MVS SDK");
        IDevice? device = null;
        try
        {
            var match = Enumerate().FirstOrDefault(candidate => Describe(candidate) == camera)
                ?? throw new InvalidOperationException("Камера больше не обнаруживается. Обновите список.");
            device = DeviceFactory.CreateDevice(match);
            MvsCamera.Check(device.Open(), "Открытие камеры");
            return new MvsCamera(device, camera);
        }
        catch
        {
            try { device?.Dispose(); }
            finally { SDKSystem.Finalize(); }
            throw;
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
