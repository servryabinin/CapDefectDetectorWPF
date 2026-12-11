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

    public CameraFrame? Grab(bool includePreview) => Grab(includePreview, 200);

    private CameraFrame? Grab(bool includePreview, uint timeoutMs)
    {
        var stream = device.StreamGrabber;
        int result = stream.GetImageBuffer(timeoutMs, out var buffer);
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

    public CameraFrame CaptureSingle()
    {
        var parameters = device.Parameters;
        uint previousSelector = ReadEnum("TriggerSelector");
        uint previousAcquisition = ReadEnum("AcquisitionMode");
        uint? previousMode = null;
        uint? previousSource = null;
        bool started = false;
        CameraFrame? frame = null;
        Exception? captureError = null;
        try
        {
            Check(parameters.SetEnumValueByString("TriggerSelector", "FrameStart"), "Выбор триггера кадра");
            previousMode = ReadEnum("TriggerMode");
            previousSource = ReadEnum("TriggerSource");
            Check(parameters.SetEnumValueByString("AcquisitionMode", "Continuous"), "Режим получения");
            Check(parameters.SetEnumValueByString("TriggerMode", "Off"), "Отключение триггера");
            Check(parameters.SetEnumValueByString("TriggerSource", "Software"), "Программный триггер");
            Check(parameters.SetEnumValueByString("TriggerMode", "On"), "Включение триггера");
            Start();
            started = true;
            Check(device.StreamGrabber.ClearImageBuffer(), "Очистка буфера камеры");
            Check(parameters.SetCommandValue("TriggerSoftware"), "Команда съёмки");
            frame = Grab(true, 2000) ?? throw new TimeoutException("Камера не вернула кадр за 2 секунды.");
        }
        catch (Exception ex) { captureError = ex; }

        var restoreErrors = new List<Exception>();
        void Restore(Action action)
        {
            try { action(); }
            catch (Exception error) { restoreErrors.Add(error); }
        }

        if (started)
            Restore(Stop);
        if (previousSource is uint source)
        {
            Restore(() => Check(parameters.SetEnumValueByString("TriggerMode", "Off"), "Восстановление режима триггера"));
            Restore(() => Check(parameters.SetEnumValue("TriggerSource", source), "Восстановление источника триггера"));
        }
        if (previousMode is uint mode)
            Restore(() => Check(parameters.SetEnumValue("TriggerMode", mode), "Восстановление триггера"));
        Restore(() => Check(parameters.SetEnumValue("TriggerSelector", previousSelector), "Восстановление селектора триггера"));
        Restore(() => Check(parameters.SetEnumValue("AcquisitionMode", previousAcquisition), "Восстановление режима получения"));
        if (restoreErrors.Count > 0)
        {
            if (captureError is not null)
                restoreErrors.Insert(0, captureError);
            throw new CameraRestoreException("Не удалось восстановить исходный режим камеры. Проверьте настройки MVS и подключитесь снова.",
                new AggregateException(restoreErrors));
        }
        if (captureError is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(captureError);

        return frame!;
    }

    private uint ReadEnum(string node)
    {
        Check(device.Parameters.GetEnumValue(node, out var value), $"Чтение настройки {node}");
        return value.CurEnumEntry.Value;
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
