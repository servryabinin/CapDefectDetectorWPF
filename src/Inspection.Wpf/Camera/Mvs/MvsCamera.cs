using System.Runtime.InteropServices;
using MvCameraControl;

namespace Inspection.Camera.Mvs;

internal sealed class MvsCamera(IDevice device, CameraInfo info, Action releaseSdk) : ICamera
{
    public CameraInfo Info { get; } = info;

    public void Configure(CameraOptions options)
    {
        var parameters = device.Parameters;
        if (options.Width is int width)
            Check(parameters.SetIntValue("Width", width), "Ширина");
        if (options.Height is int height)
            Check(parameters.SetIntValue("Height", height), "Высота");
        if (options.ExposureMicroseconds is float exposure)
        {
            Check(parameters.SetEnumValueByString("ExposureAuto", "Off"), "Автоэкспозиция");
            Check(parameters.SetFloatValue("ExposureTime", exposure), "Экспозиция");
        }

        if (options.Saturation is long saturation)
            Check(parameters.SetIntValue("Saturation", saturation), "Сатурация");

        if (options.TriggerSource.Length != 0)
        {
            Check(parameters.SetEnumValueByString("AcquisitionMode", "Continuous"), "Режим получения");
            Check(parameters.SetEnumValueByString("TriggerSelector", "FrameStart"), "Тип триггера");
            Check(parameters.SetEnumValueByString("TriggerMode", "Off"), "Режим триггера");
            if (options.TriggerSource != "Off")
            {
                Check(parameters.SetEnumValueByString("TriggerSource", options.TriggerSource), "Источник триггера");
                Check(parameters.SetEnumValueByString("TriggerMode", "On"), "Включение триггера");
            }
        }

    }

    public void Start() => Check(device.StreamGrabber.StartGrabbing(), "Запуск получения кадров");

    public CameraFrame? Grab(bool includePreview)
    {
        var stream = device.StreamGrabber;
        int result = stream.GetImageBuffer(200, out var buffer);
        if (result == MvError.MV_E_NODATA && device.IsConnected)
            return null;

        Check(result, "Получение кадра");
        try
        {
            var image = buffer.Image;
            int width = checked((int)image.Width);
            int height = checked((int)image.Height);
            var pixels = new byte[checked((int)image.ImageSize)];
            Marshal.Copy(image.PixelDataPtr, pixels, 0, pixels.Length);
            var metadata = new FrameInfo(buffer.FrameNum, width, height, image.PixelType.ToString(),
                (ulong)buffer.DevTimeStamp, (long)buffer.HostTimeStamp, buffer.TriggerIndex, buffer.LostPacket);
            byte[]? preview = includePreview ? ConvertPreview(image, pixels, width, height) : null;
            return new CameraFrame(metadata, pixels, preview);
        }
        finally
        {
            Check(stream.FreeImageBuffer(buffer), "Освобождение буфера кадра");
        }
    }

    private byte[] ConvertPreview(IImage image, byte[] raw, int width, int height)
    {
        const MvGvspPixelType format = MvGvspPixelType.PixelType_Gvsp_BGR8_Packed;
        int length = checked(width * height * 3);
        if (image.PixelType == format && raw.Length == length)
            return raw;

        var preview = new byte[length];
        Check(device.PixelTypeConverter.ConvertPixelType(image, preview, out ulong written, format), "Преобразование кадра");
        if (written != (ulong)preview.Length)
            throw new InvalidOperationException("MVS вернул неполное изображение для просмотра.");
        return preview;
    }

    public void Stop() => Check(device.StreamGrabber.StopGrabbing(), "Остановка получения кадров");

    public void Dispose()
    {
        try { Check(device.Close(), "Закрытие камеры"); }
        finally
        {
            try { device.Dispose(); }
            finally { releaseSdk(); }
        }
    }

    internal static void Check(int result, string operation)
    {
        if (result != MvError.MV_OK)
            throw new InvalidOperationException($"{operation}. MVS 0x{result:X8}");
    }
}
