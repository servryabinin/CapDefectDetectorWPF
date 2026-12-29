using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Xml.Linq;
using MvCameraControl;

namespace Inspection.Camera.Mvs;

internal sealed class MvsCamera(IDevice device, CameraInfo info, Action<IDevice> close) : ICamera, IPooledCapture, IPreviewBoundary
{
    private readonly PixelPool buffers = new();
    private readonly MvsDiagnostics diagnostics = new(device);
    private int disposed;
    private bool triggered;
    public CameraInfo Info { get; } = info;
    public bool IsConnected => Volatile.Read(ref disposed) == 0 && device.IsConnected;

    public IReadOnlyList<CameraParameterInfo> ReadParameters()
    {
        var parameters = device.Parameters;
        Check(parameters.GetGenICamXML(out string xml), "Чтение списка параметров камеры");
        var document = XDocument.Parse(xml);
        var result = new List<CameraParameterInfo>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        var nodes = document.Descendants()
            .Where(node => node.Attribute("Name") is not null)
            .GroupBy(node => (string)node.Attribute("Name")!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);

        void AddNode(XElement element, int depth)
        {
            string name = (string)element.Attribute("Name")!;
            if (!seen.Add(name) || parameters.GetNodeInterfaceType(name, out var type) != MvError.MV_OK)
                return;

            if (type == XmlInterfaceType.ICategory)
            {
                string categoryName = element.Elements().FirstOrDefault(child => child.Name.LocalName == "DisplayName")?.Value ?? name;
                result.Add(new CameraParameterInfo(name, categoryName, "ICategory", "", "RO", [], 0, 0, 0, depth));
                foreach (string reference in element.Elements()
                    .Where(child => child.Name.LocalName == "pFeature")
                    .Select(child => child.Value.Trim())
                    .Where(value => value.Length > 0))
                {
                    if (nodes.TryGetValue(reference, out var child))
                        AddNode(child, depth + 1);
                }
                return;
            }

            if (type is XmlInterfaceType.IPort or XmlInterfaceType.IEnumEntry or XmlInterfaceType.IBase or XmlInterfaceType.IValue)
                return;
            if (parameters.GetNodeAccessMode(name, out var access) != MvError.MV_OK)
                return;
            if (access is not (XmlAccessMode.RO or XmlAccessMode.RW))
                return;

            string interfaceName = type.ToString();
            string accessName = access.ToString();
            string value = "";
            double minimum = 0, maximum = 0, increment = 1;
            string[] enumValues = [];
            if (access is XmlAccessMode.RO or XmlAccessMode.RW)
            {
                switch (type)
                {
                    case XmlInterfaceType.IInteger:
                        if (parameters.GetIntValue(name, out var intValue) != MvError.MV_OK)
                            return;
                        value = intValue.CurValue.ToString(System.Globalization.CultureInfo.InvariantCulture);
                        minimum = intValue.Min; maximum = intValue.Max; increment = Math.Max(1, intValue.Inc);
                        break;
                    case XmlInterfaceType.IFloat:
                        if (parameters.GetFloatValue(name, out var floatValue) != MvError.MV_OK)
                            return;
                        value = floatValue.CurValue.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
                        minimum = floatValue.Min; maximum = floatValue.Max; increment = 0.01;
                        break;
                    case XmlInterfaceType.IBoolean:
                        if (parameters.GetBoolValue(name, out bool boolValue) != MvError.MV_OK)
                            return;
                        value = boolValue ? "true" : "false";
                        break;
                    case XmlInterfaceType.IEnumeration:
                        if (parameters.GetEnumValue(name, out var enumValue) != MvError.MV_OK)
                            return;
                        value = enumValue.CurEnumEntry.Symbolic;
                        enumValues = enumValue.SupportEnumEntries.Take((int)enumValue.SupportedNum)
                            .Select(entry => entry.Symbolic).Where(symbol => !string.IsNullOrEmpty(symbol)).ToArray();
                        break;
                    case XmlInterfaceType.IString:
                        if (parameters.GetStringValue(name, out var stringValue) != MvError.MV_OK)
                            return;
                        value = stringValue.CurValue;
                        break;
                    default:
                        return;
                }
            }
            string displayName = element.Elements().FirstOrDefault(child => child.Name.LocalName == "DisplayName")?.Value ?? name;
            result.Add(new CameraParameterInfo(name, displayName, interfaceName, value, accessName,
                enumValues, minimum, maximum, increment, depth));
        }

        if (nodes.TryGetValue("Root", out var root))
            AddNode(root, 0);
        foreach (var element in nodes.Values)
            AddNode(element, 0);

        return result;
    }

    public void SetParameter(string name, string value)
    {
        var parameters = device.Parameters;
        Check(parameters.GetNodeInterfaceType(name, out var type), $"Чтение типа параметра {name}");
        Check(parameters.GetNodeAccessMode(name, out var access), $"Проверка доступа к параметру {name}");
        if (access == XmlAccessMode.WO)
        {
            Trace.TraceWarning("Параметр камеры {0} доступен только для записи без чтения; его сохранённое значение пропущено.", name);
            return;
        }
        if (access != XmlAccessMode.RW)
            throw new InvalidOperationException($"Параметр «{name}» доступен только для чтения.");

        if (string.IsNullOrWhiteSpace(value) && type != XmlInterfaceType.IString)
        {
            Trace.TraceWarning("Пустое сохранённое значение параметра камеры {0} пропущено.", name);
            return;
        }

        int result;
        try
        {
            result = type switch
            {
                XmlInterfaceType.IInteger => parameters.SetIntValue(name, long.Parse(value, System.Globalization.CultureInfo.InvariantCulture)),
                XmlInterfaceType.IFloat => parameters.SetFloatValue(name, ParseFloat(value)),
                XmlInterfaceType.IBoolean => parameters.SetBoolValue(name, bool.Parse(value)),
                XmlInterfaceType.IEnumeration => parameters.SetEnumValueByString(name, value),
                XmlInterfaceType.IString => parameters.SetStringValue(name, value),
                _ => throw new InvalidOperationException($"Тип параметра «{name}» нельзя изменить из таблицы.")
            };
        }
        catch (Exception ex) when (name == "Saturation" && ex is FormatException or OverflowException)
        {
            Trace.TraceWarning("Камера {0} не приняла значение Saturation='{1}': {2}; остальные параметры продолжают применяться.",
                Info.SerialNumber, value, ex.Message);
            return;
        }

        if (result != MvError.MV_OK && name == "Saturation")
        {
            Trace.TraceWarning("Камера {0} не приняла настройку Saturation={1} (MVS 0x{2:X8}); остальные параметры и получение кадров продолжаются.",
                Info.SerialNumber, value, result);
            return;
        }
        Check(result, $"Запись параметра {name}");
    }

    public string SaveUserSet()
    {
        var parameters = device.Parameters;
        if (parameters.GetNodeInterfaceType("UserSetSelector", out var selectorType) != MvError.MV_OK
            || selectorType != XmlInterfaceType.IEnumeration
            || parameters.GetEnumValue("UserSetSelector", out var selector) != MvError.MV_OK)
            throw new NotSupportedException("Камера не предоставляет UserSetSelector для сохранения настроек во внутреннюю память.");

        string[] availableSets = selector.SupportEnumEntries.Take((int)selector.SupportedNum)
            .Select(entry => entry.Symbolic).Where(value => !string.IsNullOrWhiteSpace(value)).ToArray();
        string selectedSet = selector.CurEnumEntry.Symbolic;
        string? startupSet = null;
        string[] availableStartupSets = [];
        bool canConfigureDefault = false;
        if (parameters.GetNodeInterfaceType("UserSetDefault", out var defaultType) == MvError.MV_OK
            && defaultType == XmlInterfaceType.IEnumeration
            && parameters.GetNodeAccessMode("UserSetDefault", out var defaultAccess) == MvError.MV_OK
            && defaultAccess == XmlAccessMode.RW
            && parameters.GetEnumValue("UserSetDefault", out var defaultValue) == MvError.MV_OK)
        {
            canConfigureDefault = true;
            startupSet = defaultValue.CurEnumEntry.Symbolic;
            availableStartupSets = defaultValue.SupportEnumEntries.Take((int)defaultValue.SupportedNum)
                .Select(entry => entry.Symbolic).ToArray();
        }
        string? targetSet = availableSets.FirstOrDefault(value =>
            value.Equals(selectedSet, StringComparison.OrdinalIgnoreCase)
            && !value.Equals("Default", StringComparison.OrdinalIgnoreCase));
        targetSet ??= availableSets.FirstOrDefault(value => value.Equals(startupSet, StringComparison.OrdinalIgnoreCase)
            && !value.Equals("Default", StringComparison.OrdinalIgnoreCase));
        targetSet ??= availableSets.FirstOrDefault(value => value.Equals("UserSet1", StringComparison.OrdinalIgnoreCase));
        targetSet ??= availableSets.FirstOrDefault(value => !value.Equals("Default", StringComparison.OrdinalIgnoreCase));
        if (targetSet is null)
            throw new NotSupportedException("Камера не предлагает доступный для записи User Set; заводской Default перезаписывать нельзя.");

        if (!targetSet.Equals(selectedSet, StringComparison.Ordinal))
            Check(parameters.SetEnumValueByString("UserSetSelector", targetSet), "Выбор User Set камеры");
        Check(parameters.SetCommandValue("UserSetSave"), "Сохранение User Set камеры");

        bool configuredAsDefault = false;
        if (canConfigureDefault && availableStartupSets.Any(value => value.Equals(targetSet, StringComparison.OrdinalIgnoreCase)))
        {
            if (targetSet.Equals(startupSet, StringComparison.OrdinalIgnoreCase))
                configuredAsDefault = true;
            else
            {
                int result = parameters.SetEnumValueByString("UserSetDefault", targetSet);
                configuredAsDefault = result == MvError.MV_OK;
                if (!configuredAsDefault)
                    Trace.TraceWarning("User Set {0} сохранён, но не удалось назначить его набором по умолчанию (MVS 0x{1:X8}).", targetSet, result);
            }
        }

        if (!configuredAsDefault)
            Trace.TraceWarning("User Set {0} сохранён. Камера не подтвердила настройку UserSetDefault; автозагрузка при включении может остаться прежней.", targetSet);
        return configuredAsDefault
            ? $"{targetSet} (набор по умолчанию)"
            : $"{targetSet} (сохранён; набор по умолчанию не изменён)";
    }

    private static float ParseFloat(string value)
    {
        if (float.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.CurrentCulture, out float parsed)
            || float.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out parsed))
            return parsed;
        throw new FormatException($"Некорректное числовое значение «{value}».");
    }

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
        {
            int result = parameters.SetIntValue("Saturation", saturation);
            if (result != MvError.MV_OK)
                Trace.TraceWarning("Камера {0} не приняла настройку Saturation={1} (MVS 0x{2:X8}); остальные параметры и получение кадров продолжаются.",
                    Info.SerialNumber, saturation, result);
        }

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

    public void Start() => Start(streaming: true);

    private void Start(bool streaming)
    {
        // Read the live mode: a saved MVS profile may have set it independently of CameraOptions.
        triggered = device.Parameters.GetEnumValue("TriggerMode", out var mode) != MvError.MV_OK
            || mode.CurEnumEntry.Symbolic != "Off";
        if (streaming) diagnostics.Configure();
        // OneByOne is the MVS default. Some devices reject the explicit strategy with MV_E_DEV_SUPPORT.
        Check(device.StreamGrabber.StartGrabbing(), "Запуск получения кадров");
    }

    public CameraFrame? Grab(bool includePreview) => Grab(includePreview, 200);

    public ulong? ReadPreviewBoundary()
    {
        var parameters = device.Parameters;
        Check(parameters.GetEnumValue("TriggerMode", out var mode), "Проверка внешнего триггера");
        if (mode.CurEnumEntry.Symbolic != "On")
            throw new InvalidOperationException("Для синхронизации включите внешний триггер камеры.");

        // Do not clear the SDK queue: every delivered preview frame must be counted.
        Check(device.StreamGrabber.GetValidImageNum(out uint ready), "Проверка очереди кадров MVS");
        if (ready != 0) return null;
        if (parameters.SetCommandValue("GevTimestampControlLatch") != MvError.MV_OK
            || parameters.GetIntValue("GevTimestampValue", out var clock) != MvError.MV_OK
            || clock.CurValue <= 0)
            return 0;
        return (ulong)clock.CurValue;
    }

    public CameraFrame? GrabPooled(uint timeoutMs)
    {
        // Only the capture worker queries the SDK. No concurrent access during shutdown.
        diagnostics.Poll();
        long started = Stopwatch.GetTimestamp();
        var frame = Grab(true, timeoutMs, reuse: true);
        diagnostics.Observe(frame, started);
        return frame;
    }

    private CameraFrame? Grab(bool includePreview, uint timeoutMs, bool reuse = false)
    {
        var stream = device.StreamGrabber;
        int result = stream.GetImageBuffer(timeoutMs, out var buffer);
        long receivedAt = Stopwatch.GetTimestamp();
        if (result == MvError.MV_E_NODATA && device.IsConnected)
            return null;

        Check(result, "Получение кадра");
        var paused = GC.GetTotalPauseDuration();
        PixelLease? storage = null;
        try
        {
            try
            {
                var image = buffer.Image;
                int width = checked((int)image.Width);
                int height = checked((int)image.Height);
                int length = checked((int)image.ImageSize);
                if (reuse) storage = buffers.Rent(length);
                var pixels = storage?.Buffer ?? new byte[length];
                Marshal.Copy(image.PixelDataPtr, pixels, 0, length);
                var metadata = new FrameInfo(buffer.FrameNum, width, height, image.PixelType.ToString(),
                    (ulong)buffer.DevTimeStamp, (long)buffer.HostTimeStamp, buffer.TriggerIndex, buffer.LostPacket);
                byte[]? preview = null;
                if (includePreview)
                {
                    try { preview = ConvertPreview(image, pixels, width, height, storage); }
                    catch (InvalidOperationException) when (metadata.LostPackets != 0)
                    {
                        // Keep the original payload for the incomplete-image archive.
                    }
                }
                return new CameraFrame(metadata, pixels, preview)
                    { ReceivedAt = receivedAt, Triggered = triggered, Storage = storage, PauseAtReceive = paused };
            }
            finally
            {
                Check(stream.FreeImageBuffer(buffer), "Освобождение буфера кадра");
            }
        }
        catch
        {
            storage?.Dispose();
            throw;
        }
    }

    public CameraFrame CaptureSingle()
    {
        var parameters = device.Parameters;
        uint previousAcquisition = ReadEnum("AcquisitionMode");
        uint previousMode = ReadEnum("TriggerMode");
        bool started = false;
        CameraFrame? frame = null;
        Exception? captureError = null;
        try
        {
            Check(parameters.SetEnumValueByString("AcquisitionMode", "Continuous"), "Режим получения");
            // Setup capture is a free-running acquisition. Do not select or fire a software trigger.
            Check(parameters.SetEnumValueByString("TriggerMode", "Off"), "Временный запуск потока камеры");
            Start(streaming: false);
            started = true;
            Check(device.StreamGrabber.ClearImageBuffer(), "Очистка буфера камеры");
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
        Restore(() => Check(parameters.SetEnumValue("TriggerMode", previousMode), "Восстановление режима получения кадра"));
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

    private byte[] ConvertPreview(IImage image, byte[] raw, int width, int height, PixelLease? storage)
    {
        const MvGvspPixelType format = MvGvspPixelType.PixelType_Gvsp_BGR8_Packed;
        int length = checked(width * height * 3);
        if (image.PixelType == format && raw.Length == length)
            return raw;

        var preview = storage?.ConversionBuffer(length) ?? new byte[length];
        Check(device.PixelTypeConverter.ConvertPixelType(image, preview, out ulong written, format), "Преобразование кадра");
        if (written != (ulong)preview.Length)
            throw new InvalidOperationException("MVS вернул неполное изображение для просмотра.");
        return preview;
    }

    public void Stop() => Check(device.StreamGrabber.StopGrabbing(), "Остановка получения кадров");

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 0)
            close(device);
    }

    internal static void Check(int result, string operation)
    {
        if (result != MvError.MV_OK)
            throw new InvalidOperationException($"{operation}. MVS 0x{result:X8}");
    }
}
