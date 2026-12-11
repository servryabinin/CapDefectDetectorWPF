using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Inspection.Camera;
using Inspection.Wpf.Settings;
using Inspection.Wpf.Vision;

namespace Inspection.Wpf.Equipment;

internal sealed class EquipmentSession : IAsyncDisposable
{
    public EquipmentSession(CameraSession camera, string? settingsPath = null)
    {
        Camera = camera;
        Files = new ApplicationFiles(settingsPath ?? ApplicationFiles.DefaultSettingsPath);
        Files.Initialize(migrate: settingsPath is null);
        var loaded = LoadSettings();
        var startupTime = DateTimeOffset.Now;
        var cycleStart = loaded.CycleStartedAt ?? new DateTimeOffset(startupTime.Year, startupTime.Month, startupTime.Day,
            startupTime.Hour, startupTime.Minute, 0, startupTime.Offset);
        Settings = loaded with
        {
            SaveBad = true,
            SaveDuplicate = true,
            CycleStartedAt = cycleStart
        };
        if (!File.Exists(Files.SettingsPath) || Settings != loaded)
            Save(Settings);
    }

    public ApplicationFiles Files { get; }
    public CameraSession Camera { get; }
    public Pr205Session Controller { get; } = new();
    public LocalConfig Settings { get; private set; }
    public string? SettingsWarning { get; private set; }

    public Task OpenSavedCameraAsync() =>
        OpenCameraAsync(Settings.CameraSerial, Settings.CameraAddress);

    public async Task OpenCameraAsync(string serial, string address = "")
    {
        if (Camera.ConnectedCamera is { } current
            && (serial.Length > 0 ? SameSerial(current, serial) : current.Address == address))
            return;

        var cameras = await Camera.DiscoverAsync();
        var selected = cameras.FirstOrDefault(c => serial.Length > 0 ? SameSerial(c, serial) : c.Address == address);
        if (selected is null)
            throw new InvalidOperationException($"Камера GigE {(!string.IsNullOrEmpty(serial) ? serial : address)} не найдена.");

        await OpenCameraAsync(selected);
    }

    public async Task OpenCameraAsync(CameraInfo cameraInfo)
    {
        if (Camera.ConnectedCamera is not { } current || !SameSerial(current, cameraInfo.SerialNumber)
            || current.Address != cameraInfo.Address || current.Transport != cameraInfo.Transport)
            await Camera.ConnectAsync(cameraInfo);

        Save(Settings with { CameraSerial = cameraInfo.SerialNumber, CameraAddress = cameraInfo.Address });
    }

    private static bool SameSerial(CameraInfo camera, string serial) =>
        string.Equals(camera.SerialNumber, serial, StringComparison.OrdinalIgnoreCase);

    public Task OpenSavedControllerAsync() =>
        OpenControllerAsync(ParseAddress(Settings.ControllerAddress), Settings.ControllerPort);

    public async Task OpenControllerAsync(IPAddress address, int port)
    {
        await Controller.ConnectAsync(address, port);
        Save(Settings with { ControllerAddress = address.ToString(), ControllerPort = port });
    }

    public async Task ApplyModuleAsync(ModuleOptions module)
    {
        if (module.PulseMs is < 0 or > 65535 || module.CameraOffset is < 0 or > 65535 || module.RejectOffset is < 0 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(module), "Значения ПР205 должны быть от 0 до 65535.");

        // Register addresses match the established WinForms PR205 mapping.
        await Controller.WriteRegisterAsync(16402, (ushort)module.CameraOffset);
        await Controller.WriteRegisterAsync(16404, (ushort)module.RejectOffset);
        await Controller.WriteRegisterAsync(16466, (ushort)module.PulseMs);
        await Controller.WriteRegisterAsync(16401, module.RejectEnabled ? (ushort)1 : (ushort)0);
        Save(Settings with { ModuleProfile = Settings.ModuleProfile, Module = module });
    }

    public static IPAddress ParseAddress(string value)
    {
        if (IPAddress.TryParse(value.Trim(), out var address) && address.AddressFamily == AddressFamily.InterNetwork
            && value.Count(c => c == '.') == 3)
            return address;

        throw new FormatException("Введите корректный IP-адрес IPv4.");
    }

    private LocalConfig LoadSettings()
    {
        try
        {
            if (File.Exists(Files.SettingsPath))
            {
                var fields = JsonSettings.Read<LocalConfig>(Files.SettingsPath);
                if (fields is { CameraSerial: not null, CameraAddress: not null, ControllerAddress: not null,
                                ControllerPort: >= 1 and <= 65535 })
                    return fields;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Trace.TraceWarning(ex.Message);
        }
        return new();
    }

    public void Save(LocalConfig settings)
    {
        Settings = settings;
        SettingsWarning = null;
        try
        {
            JsonSettings.Write(Files.SettingsPath, settings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SettingsWarning = "Не удалось сохранить настройки оборудования.";
            Trace.TraceWarning(ex.Message);
        }
    }

    public async ValueTask DisposeAsync()
    {
        try { await Camera.DisconnectAsync(); }
        finally { await Controller.DisposeAsync(); }
    }
}

internal sealed record LocalConfig(string CameraSerial = "", string CameraAddress = "169.254.205.254",
    string ControllerAddress = "10.10.69.38", int ControllerPort = 502,
    string? Recipe = null, string? Detectors = null, CameraOptions? CameraFrame = null,
    int CaptureCycleHours = 6, bool SaveGood = false, bool SaveBad = true, bool SaveDuplicate = true,
    string? CameraProfile = null, string? ModuleProfile = null, ModuleOptions? Module = null, DefectSettings? DetectorDraft = null, DefectType[]? EnabledDetectors = null,
    DateTimeOffset? CycleStartedAt = null, string DisplayMode = "Все");

internal sealed record ModuleOptions(bool RejectEnabled = false, bool SoundEnabled = false,
    int PulseMs = 0, int CameraOffset = 0, int RejectOffset = 0, EncoderCalibration? Calibration = null);
