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
    public bool ApplicationActive { get; private set; }
    public string LastQualitySignal { get; private set; } = "Ожидание";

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

        if (Settings.CameraFrame is { } cameraFrame)
            await Camera.ConfigureAsync(cameraFrame);

        Save(Settings with { CameraSerial = cameraInfo.SerialNumber, CameraAddress = cameraInfo.Address });
    }

    private static bool SameSerial(CameraInfo camera, string serial) =>
        string.Equals(camera.SerialNumber, serial, StringComparison.OrdinalIgnoreCase);

    public Task OpenSavedControllerAsync() =>
        OpenControllerAsync(ParseAddress(Settings.ControllerAddress), Settings.ControllerPort);

    public async Task OpenControllerAsync(IPAddress address, int port)
    {
        var module = Settings.Module ?? new ModuleOptions();
        var registers = module.Registers ?? new Pr205RegisterMap();
        await Controller.ConnectAsync(address, port, checked((ushort)registers.ConnectTestRegister));
        Save(Settings with { ControllerAddress = address.ToString(), ControllerPort = port });
        await ApplyModuleAsync(module with { Registers = registers });
    }

    public async Task ApplyModuleAsync(ModuleOptions module)
    {
        if (module.PulseMs is < 0 or > 65535 || module.CameraOffset is < 0 or > 65535 || module.RejectOffset is < 0 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(module), "Значения ПР205 должны быть от 0 до 65535.");

        var registers = module.Registers ?? new Pr205RegisterMap();
        ValidateRegisterMap(registers);
        await Controller.WriteRegisterAsync((ushort)registers.CameraOffsetRegister, (ushort)module.CameraOffset);
        await Controller.WriteRegisterAsync((ushort)registers.BreakerOffsetRegister, (ushort)module.RejectOffset);
        await Controller.WriteRegisterAsync((ushort)registers.BreakingTimeRegister, (ushort)module.PulseMs);
        await Controller.WriteRegisterAsync((ushort)registers.BreakerAllowRegister, module.RejectEnabled ? (ushort)1 : (ushort)0);
        await Controller.WriteRegisterAsync((ushort)registers.SoundSignalAllowRegister, module.SoundEnabled ? (ushort)1 : (ushort)0);
        await Controller.WriteRegisterAsync((ushort)registers.StartRecognizeProcessingRegister, 0);
        await Controller.WriteRegisterAsync((ushort)registers.IsApplicationActiveRegister, 1);
        ApplicationActive = true;
        var applied = module with { Registers = registers };
        Save(Settings with { ModuleProfile = Settings.ModuleProfile, Module = applied });
    }

    public Task SetAnalysisActiveAsync(bool active)
    {
        var map = Settings.Module?.Registers ?? new Pr205RegisterMap();
        return Controller.WriteRegisterAsync(checked((ushort)map.StartRecognizeProcessingRegister), active ? (ushort)1 : (ushort)0);
    }

    public async Task SendQualitySignalAsync(bool isGood)
    {
        var map = Settings.Module?.Registers ?? new Pr205RegisterMap();
        await Controller.WriteRegisterAsync(checked((ushort)map.QualitySignalRegister), isGood ? (ushort)1 : (ushort)2);
        LastQualitySignal = isGood ? "Good" : "Bad";
    }

    private static void ValidateRegisterMap(Pr205RegisterMap registers)
    {
        int[] values = [registers.ConnectTestRegister, registers.BreakingTimeRegister, registers.CameraOffsetRegister,
            registers.BreakerOffsetRegister, registers.BreakerAllowRegister, registers.SoundSignalAllowRegister,
            registers.StartRecognizeProcessingRegister, registers.IsApplicationActiveRegister,
            registers.SemaphoreGreenRegister, registers.QualitySignalRegister];
        if (values.Any(value => value is < 0 or > ushort.MaxValue) || values.Distinct().Count() != values.Length)
            throw new ArgumentException("Адреса регистров ПР205 должны быть уникальными числами от 0 до 65535.");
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
        finally
        {
            try
            {
                if (Controller.IsConnected)
                {
                    var registers = Settings.Module?.Registers ?? new Pr205RegisterMap();
                    await Controller.WriteRegisterAsync((ushort)registers.StartRecognizeProcessingRegister, 0);
                    await Controller.WriteRegisterAsync((ushort)registers.BreakerAllowRegister, 0);
                    await Controller.WriteRegisterAsync((ushort)registers.SoundSignalAllowRegister, 0);
                    await Controller.WriteRegisterAsync((ushort)registers.IsApplicationActiveRegister, 0);
                }
            }
            catch (Exception ex) { Trace.TraceWarning("Не удалось отправить сигнал завершения в ПР205: {0}", ex.Message); }
            ApplicationActive = false;
            await Controller.DisposeAsync();
        }
    }
}

internal sealed record LocalConfig(string CameraSerial = "", string CameraAddress = "169.254.205.254",
    string ControllerAddress = "10.10.69.38", int ControllerPort = 502,
    string? Recipe = null, string? Detectors = null, CameraOptions? CameraFrame = null,
    int CaptureCycleHours = 6, bool SaveGood = false, bool SaveBad = true, bool SaveDuplicate = true,
    string? CameraProfile = null, string? ModuleProfile = null, ModuleOptions? Module = null, DefectSettings? DetectorDraft = null, DefectType[]? EnabledDetectors = null,
    DateTimeOffset? CycleStartedAt = null, string DisplayMode = "Все");

internal sealed record ModuleOptions(bool RejectEnabled = false, bool SoundEnabled = false,
    int PulseMs = 0, int CameraOffset = 0, int RejectOffset = 0, EncoderCalibration? Calibration = null,
    Pr205RegisterMap? Registers = null);
