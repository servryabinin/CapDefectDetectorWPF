using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using Inspection.Camera;
using Inspection.Wpf.Settings;
using Inspection.Wpf.Security;
using Inspection.Wpf.Vision;
using Inspection.Wpf.Logging;

namespace Inspection.Wpf.Equipment;

internal sealed class EquipmentSession : IAsyncDisposable
{
    public EquipmentSession(CameraSession camera, string? settingsPath = null)
    {
        Camera = camera;
        Files = new ApplicationFiles(settingsPath ?? ApplicationFiles.DefaultSettingsPath);
        CreatedDefaultSettings = Files.Initialize();
        var loaded = LoadSettings();
        var cameraProfiles = Files.Profiles(ApplicationFiles.CameraFolder, JsonSettings.ReadCameraProfile);
        var moduleProfiles = Files.Profiles(ApplicationFiles.ModuleFolder, JsonSettings.Read<ModuleOptions>);
        var recipeProfiles = Files.Profiles(ApplicationFiles.RecipeFolder, JsonSettings.ReadRecipe);
        var detectorProfiles = Files.Profiles(ApplicationFiles.DetectorsFolder, JsonSettings.Read<DefectSettings>);
        CreatedDefaultSettings |= cameraProfiles.Names().Count == 0 || moduleProfiles.Names().Count == 0
            || recipeProfiles.Names().Count == 0 || detectorProfiles.Names().Count == 0;
        string recipeName = recipeProfiles.ResolveInitial(loaded.Recipe, name => new CapRecipe { Name = name });
        string detectorName = detectorProfiles.ResolveInitial(loaded.Detectors, name => new DefectSettings { Name = name });
        string cameraName = cameraProfiles.ResolveInitial(loaded.CameraProfile, _ => new(
            new CameraOptions("", 496, 532, 450), "", "169.254.205.254"));
        string moduleName = moduleProfiles.ResolveInitial(loaded.ModuleProfile, _ => new());
        CameraSettings = cameraProfiles.Read(cameraName);
        ModuleSettings = moduleProfiles.Read(moduleName);
        var startupTime = DateTimeOffset.Now;
        var cycleStart = loaded.CycleStartedAt ?? new DateTimeOffset(startupTime.Year, startupTime.Month, startupTime.Day,
            startupTime.Hour, startupTime.Minute, 0, startupTime.Offset);
        Settings = loaded with
        {
            AdminPasswordHash = !string.IsNullOrEmpty(loaded.AdminPassword)
                ? AdminPassword.Hash(loaded.AdminPassword)
                : loaded.AdminPasswordHash ?? AdminPassword.Hash("admin"),
            AdminPassword = null,
            AdminSessionSeconds = loaded.AdminSessionSeconds > 0 ? loaded.AdminSessionSeconds : 300,
            Recipe = recipeName,
            Detectors = detectorName,
            CameraProfile = cameraName,
            ModuleProfile = moduleName,
            CameraFrame = null,
            CameraSerial = null,
            CameraAddress = null,
            ControllerAddress = null,
            ControllerPort = null,
            Module = null,
            SaveBad = true,
            SaveDuplicate = true,
            CycleStartedAt = cycleStart
        };
        if (!File.Exists(Files.SettingsPath) || Settings != loaded)
            Save(Settings);
        SystemLog.Info("Настройки", $"Загружены профили: рецепт «{recipeName}», дефекты «{detectorName}», камера «{cameraName}», модуль «{moduleName}»");
        SystemLog.Info("Настройки", $"Каталог файлов настроек: {Files.SettingsFolder}");
    }

    public ApplicationFiles Files { get; }
    public bool CreatedDefaultSettings { get; }
    public CameraSession Camera { get; }
    public Pr205Session Controller { get; } = new();
    public LocalConfig Settings { get; private set; }
    public CameraProfileOptions CameraSettings { get; private set; }
    public ModuleOptions ModuleSettings { get; private set; }
    public string? SettingsWarning { get; private set; }
    public bool ApplicationActive { get; private set; }
    public bool CaptureActive => Controller.CaptureActive;
    // Saving a profile can change ModuleSettings before the session has ended.
    // Stop commands must still go to the registers used by the running controller.
    private Pr205RegisterMap? activeRegisters;
    public string LastQualitySignal { get; private set; } = "Ожидание";

    public Task OpenSavedCameraAsync() =>
        OpenCameraAsync(CameraSettings.Serial, CameraSettings.Address);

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

        await Camera.ConfigureAsync(CameraSettings.Frame);
        if (CameraSettings.Parameters is { Count: > 0 } parameters)
        {
            var failures = await Camera.ApplyParametersAsync(parameters);
            if (failures.Count > 0)
            {
                var normalized = new Dictionary<string, string>(parameters, StringComparer.Ordinal);
                foreach (var failure in failures)
                {
                    if (failure.CurrentValue is null)
                        normalized.Remove(failure.Name);
                    else
                        normalized[failure.Name] = failure.CurrentValue;
                    Trace.TraceWarning("Параметр камеры {0} оставлен в текущем значении при подключении: {1}",
                        failure.Name, failure.Error);
                }
                CameraSettings = CameraSettings with { Parameters = normalized };
            }
        }

        CameraSettings = CameraSettings with { Serial = cameraInfo.SerialNumber, Address = cameraInfo.Address };
        Files.Profiles(ApplicationFiles.CameraFolder, JsonSettings.ReadCameraProfile)
            .Write(Settings.CameraProfile ?? "По умолчанию", CameraSettings, overwrite: true);
        SystemLog.Info("Камера", $"Подключена камера {cameraInfo.SerialNumber} по адресу {cameraInfo.Address}; загружен профиль «{Settings.CameraProfile}»");
    }

    private static bool SameSerial(CameraInfo camera, string serial) =>
        string.Equals(camera.SerialNumber, serial, StringComparison.OrdinalIgnoreCase);

    public Task OpenSavedControllerAsync() =>
        OpenControllerAsync(ParseAddress(ModuleSettings.Address), ModuleSettings.Port);

    public async Task OpenControllerAsync(IPAddress address, int port)
    {
        var module = ModuleSettings;
        var registers = module.Registers ?? new Pr205RegisterMap();
        ValidateRegisterMap(registers);
        await Controller.ConnectAsync(address, port, checked((ushort)registers.ConnectTestRegister));
        SystemLog.Info("Модуль", $"Подключение установлено: {address}:{port}");
        Controller.ConfigureLineRegisters(registers);
        activeRegisters = registers;
        ModuleSettings = module with { Address = address.ToString(), Port = port };
        try
        {
            await SetCaptureActiveAsync(false);
            await SetAnalysisActiveAsync(false);
            await ApplyModuleAsync(ModuleSettings with { Registers = registers });
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or ArgumentException)
        {
            throw new InvalidOperationException("Соединение установлено, но настройки модуля не применены. "
                + "Часть регистров могла быть записана. " + ex.Message, ex);
        }
    }

    public async Task ApplyModuleAsync(ModuleOptions module)
    {
        if (module.PulseMs is < 0 or > 65535 || module.CameraOffset is < 0 or > 65535 || module.RejectOffset is < 0 or > 65535
            || module.CameraTolerance is < 0 or > 65535 || module.RejectTolerance is < 0 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(module), "Значения ПР205 должны быть от 0 до 65535.");

        var registers = module.Registers ?? new Pr205RegisterMap();
        SystemLog.Info("Модуль", "Применяются параметры ПР205");
        ValidateRegisterMap(registers);
        Controller.ConfigureLineRegisters(registers);
        activeRegisters = registers;
        await Controller.WriteRegisterAsync((ushort)registers.CameraOffsetRegister, (ushort)module.CameraOffset);
        await Controller.WriteRegisterAsync((ushort)registers.BreakerOffsetRegister, (ushort)module.RejectOffset);
        await Controller.WriteRegisterAsync((ushort)registers.CameraToleranceRegister, (ushort)module.CameraTolerance);
        await Controller.WriteRegisterAsync((ushort)registers.BreakerToleranceRegister, (ushort)module.RejectTolerance);
        await Controller.WriteRegisterAsync((ushort)registers.BreakingTimeRegister, (ushort)module.PulseMs);
        await Controller.WriteRegisterAsync((ushort)registers.BreakerAllowRegister, module.RejectEnabled ? (ushort)1 : (ushort)0);
        await Controller.WriteRegisterAsync((ushort)registers.SoundSignalAllowRegister, module.SoundEnabled ? (ushort)1 : (ushort)0);
        await Controller.WriteRegisterAsync((ushort)registers.IsApplicationActiveRegister, 1);
        ApplicationActive = true;
        ModuleSettings = module with { Registers = registers };
        SystemLog.Info("Модуль", "Параметры ПР205 применены");
    }

    public void SelectCameraProfile(string name, CameraProfileOptions profile)
    {
        CameraSettings = profile;
        Files.Profiles(ApplicationFiles.CameraFolder, JsonSettings.ReadCameraProfile).Write(name, profile, overwrite: true);
        Save(Settings with { CameraProfile = name });
    }

    public void SelectModuleProfile(string name, ModuleOptions profile)
    {
        ModuleSettings = profile;
        Save(Settings with { ModuleProfile = name });
    }

    public async Task SetCaptureActiveAsync(bool active)
    {
        var map = activeRegisters ?? throw new InvalidOperationException("ПР205 не настроен.");
        if (active)
        {
            if (Camera.Completion is not { IsCompleted: false })
                throw new InvalidOperationException("Сначала запустите получение кадров с камеры.");
            // A previous connection may have ended without a stop acknowledgement.
            await SetAnalysisActiveAsync(false);
        }
        await Controller.WriteRegisterAsync(checked((ushort)map.CaptureActiveRegister), active ? (ushort)1 : (ushort)0);
        SystemLog.Info("ПР205", $"Захват изображений {(active ? "разрешён" : "отключён")} (регистр {map.CaptureActiveRegister})");
    }

    public Task SetAnalysisActiveAsync(bool active)
    {
        var map = activeRegisters ?? throw new InvalidOperationException("ПР205 не настроен.");
        if (active && !CaptureActive)
            throw new InvalidOperationException("ПР205 не подтвердил захват. Остановите и заново запустите получение изображений.");
        return Controller.WriteRegisterAsync(checked((ushort)map.StartRecognizeProcessingRegister), active ? (ushort)1 : (ushort)0);
    }

    public async Task SendQualitySignalAsync(bool isGood)
    {
        var map = activeRegisters ?? throw new InvalidOperationException("ПР205 не настроен.");
        if (!CaptureActive)
            throw new InvalidOperationException("Сеанс захвата на ПР205 прерван. Отправка качества остановлена.");
        await Controller.WriteRegisterAsync(checked((ushort)map.QualitySignalRegister), isGood ? (ushort)1 : (ushort)2);
        LastQualitySignal = isGood ? "Good" : "Bad";
    }

    private static void ValidateRegisterMap(Pr205RegisterMap registers)
    {
        int[] values = [registers.ConnectTestRegister, registers.BreakingTimeRegister, registers.CameraOffsetRegister,
            registers.BreakerOffsetRegister, registers.BreakerAllowRegister, registers.SoundSignalAllowRegister,
            registers.StartRecognizeProcessingRegister, registers.IsApplicationActiveRegister,
            registers.QualitySignalRegister, registers.CameraToleranceRegister, registers.BreakerToleranceRegister,
            registers.SensorStatusRegister, registers.EncoderStatusRegister, registers.RedLightRegister,
            registers.OrangeLightRegister, registers.GreenLightRegister, registers.BuzzerRegister,
            registers.CaptureActiveRegister, registers.TrackingStatusRegister];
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
                if (fields is not null)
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
        settings = settings with { CameraSerial = null, CameraAddress = null, ControllerAddress = null,
            ControllerPort = null, CameraFrame = null, Module = null };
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
                    var registers = activeRegisters ?? ModuleSettings.Registers ?? new Pr205RegisterMap();
                    await Controller.WriteRegisterAsync((ushort)registers.CaptureActiveRegister, 0);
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

internal sealed record LocalConfig(
    string? Recipe = null, string? Detectors = null,
    int CaptureCycleHours = 6, bool SaveGood = false, bool SaveBad = true, bool SaveDuplicate = true,
    string? CameraProfile = null, string? ModuleProfile = null, DefectSettings? DetectorDraft = null, DefectType[]? EnabledDetectors = null,
    DateTimeOffset? CycleStartedAt = null, string DisplayMode = "Все", bool MonitorCamera = true, bool MonitorModule = true,
    CapRecipe? RecipeDraft = null)
{
    public int AdminSessionSeconds { get; init; } = 300;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? AdminPassword { get; init; }
    public string? AdminPasswordHash { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? CameraSerial { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? CameraAddress { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ControllerAddress { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? ControllerPort { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public CameraOptions? CameraFrame { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ModuleOptions? Module { get; init; }
}

internal sealed record ModuleOptions(bool RejectEnabled = false, bool SoundEnabled = false,
    int PulseMs = 0, int CameraOffset = 0, int RejectOffset = 0, EncoderCalibration? Calibration = null,
    Pr205RegisterMap? Registers = null, string Address = "10.10.69.38", int Port = 502,
    int CameraTolerance = 0, int RejectTolerance = 0);

internal sealed record CameraProfileOptions(CameraOptions Frame, string Serial, string Address,
    Dictionary<string, string>? Parameters = null);
