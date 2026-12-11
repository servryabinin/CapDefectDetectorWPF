using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Inspection.Camera;
using Inspection.Wpf.Settings;

namespace Inspection.Wpf.Equipment;

internal sealed class EquipmentSession : IAsyncDisposable
{
    private static readonly string DefaultSettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CapDefectDetectorWPF", "local_config.json");

    private readonly string settingsPath;

    public EquipmentSession(CameraSession camera, string? settingsPath = null)
    {
        Camera = camera;
        this.settingsPath = settingsPath ?? DefaultSettingsPath;
        Settings = LoadSettings();
        if (!File.Exists(this.settingsPath))
            Save(Settings);
    }

    public string DataFolder => Path.GetDirectoryName(settingsPath)!;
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
            string previous = Path.Combine(DataFolder, "equipment.json");
            string source = File.Exists(settingsPath) ? settingsPath : previous;
            if (File.Exists(source))
            {
                var fields = JsonSettings.Read<LocalConfig>(source);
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
            JsonSettings.Write(settingsPath, settings);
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
    int CaptureCycleHours = 6, string? CaptureFolder = null, bool SaveGood = false, bool SaveBad = true,
    string? CameraProfile = null, string? ModuleProfile = null, ModuleOptions? Module = null);

internal sealed record ModuleOptions(bool RejectEnabled = false, bool SoundEnabled = false,
    int PulseMs = 0, int CameraOffset = 0, int RejectOffset = 0);
