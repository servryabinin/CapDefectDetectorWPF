using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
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
        TestModeActive = ModuleSettings.TestMode;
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
    // Saving a profile must not change how an in-flight frame is routed.
    public bool TestModeActive { get; private set; }
    // Saving a profile can change ModuleSettings before the session has ended.
    // Stop commands must still go to the registers used by the running controller.
    private Pr205RegisterMap? activeRegisters;
    // Saving a profile is independent of writing the running PLC.
    private ModuleOptions? appliedModule;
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
        if (Camera.Completion is not null || CaptureActive)
            throw new InvalidOperationException("Перед сменой подключения ПР205 остановите получение изображений.");
        var module = ModuleSettings;
        var registers = module.Registers ?? new Pr205RegisterMap();
        ValidateRegisterMap(registers);
        await Controller.ConnectAsync(address, port, checked((ushort)registers.ConnectTestRegister));
        SystemLog.Info("Модуль", $"Подключение установлено: {address}:{port}");
        ModuleSettings = module with { Address = address.ToString(), Port = port };
        try
        {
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
        if (module.PhotoPulseMs is < ModuleOptions.MinPhotoPulseMs or > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(module), $"Длительность импульса на фотографирование должна быть от {ModuleOptions.MinPhotoPulseMs} до 65535 мс.");
        if (module.PulseMs is < 0 or > 65535 || module.CameraOffset is < 0 or > 65535 || module.RejectOffset is < 0 or > 65535
            || module.CameraTolerance is < 0 or > 65535 || module.RejectTolerance is < 0 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(module), "Значения ПР205 должны быть от 0 до 65535.");
        if (!module.TestMode && module.CameraOffset > 0 && module.CameraTolerance > module.CameraOffset)
            throw new ArgumentException("Допуск фотографирования превышает расстояние до камеры.");
        if (!module.TestMode && module.RejectOffset > 0 && module.RejectOffset - module.CameraOffset <= module.RejectTolerance)
            throw new ArgumentException("Окно отбраковки должно начинаться после позиции камеры.");

        var registers = module.Registers ?? new Pr205RegisterMap();
        SystemLog.Info("Модуль", "Применяются параметры ПР205");
        ValidateRegisterMap(registers);
        module = module with { Registers = registers };
        if (Camera.Completion is not null || CaptureActive)
        {
            await ApplyRunningModuleAsync(module, registers);
            return;
        }

        ApplicationActive = false;
        Controller.ConfigureLineRegisters(registers, module.TestMode);
        activeRegisters = registers;
        if (module.TestMode && !Controller.IsConnected)
        {
            TestModeActive = true;
            ModuleSettings = appliedModule = module;
            LastQualitySignal = "Тестовый режим";
            SystemLog.Warning("Модуль", "Тестовый режим включён локально. ПР205 недоступен, состояние физических выходов не подтверждено.");
            return;
        }

        // Clear run commands before changing the interlock, including on startup.
        await Controller.WriteRegisterAsync((ushort)registers.CaptureActiveRegister, 0);
        await Controller.WriteRegisterAsync((ushort)registers.StartRecognizeProcessingRegister, 0);
        await Controller.WriteRegisterAsync((ushort)registers.BreakerAllowRegister, 0);
        await Controller.WriteRegisterAsync((ushort)registers.TestModeRegister, module.TestMode ? (ushort)1 : (ushort)0);
        // After a restart the controller may still be in the previous session's mode.
        await Controller.ConfirmTestModeAsync(module.TestMode);
        await WritePhotoPulseAsync(registers, module.PhotoPulseMs, live: false);
        await WriteGeometryAsync(module, registers, live: false);
        await Controller.WriteRegisterAsync((ushort)registers.BreakingTimeRegister, (ushort)module.PulseMs);
        if (module.BlowEnabled)
            await Controller.WriteRegisterAsync((ushort)registers.BreakerAllowRegister, 1);
        await Controller.WriteRegisterAsync((ushort)registers.SoundSignalAllowRegister, module.SoundEnabled ? (ushort)1 : (ushort)0);
        await Controller.WriteRegisterAsync((ushort)registers.IsApplicationActiveRegister, 1);
        ApplicationActive = true;
        TestModeActive = module.TestMode;
        LastQualitySignal = TestModeActive ? "Тестовый режим" : "Ожидание";
        ModuleSettings = appliedModule = module;
        SystemLog.Info("Модуль", TestModeActive
            ? "Тестовый режим. Захват и анализ выполняются на ПК, сигналы качества и команды сдува отключены."
            : $"Параметры ПР205 применены. Рабочий режим. Импульс К7 {module.PhotoPulseMs} мс.");
    }

    private async Task WritePhotoPulseAsync(Pr205RegisterMap registers, int durationMs, bool live)
    {
        try
        {
            if (live)
                await Controller.WriteLiveAsync(registers.PhotoPulseRegister, durationMs, TestModeActive);
            else
                await Controller.WriteRegisterAsync((ushort)registers.PhotoPulseRegister, (ushort)durationMs);
        }
        catch (ModbusRegisterException ex)
        {
            throw new IOException($"ПР205 не принял длительность импульса К7. Проверьте схему с таймером К7 и регистр {registers.PhotoPulseRegister}.", ex);
        }
    }

    private async Task ApplyRunningModuleAsync(ModuleOptions module, Pr205RegisterMap registers)
    {
        if (module.TestMode != TestModeActive || (activeRegisters ?? ModuleSettings.Registers ?? new()) != registers)
            throw new InvalidOperationException("Для смены тестового режима или адресов регистров остановите получение изображений.");
        if (TestModeActive && !Controller.IsConnected)
        {
            ModuleSettings = appliedModule = module;
            SystemLog.Warning("Модуль", "Настройки тестового режима применены локально. ПР205 недоступен.");
            return;
        }
        if (!ApplicationActive || !Controller.IsConnected || (!TestModeActive && !CaptureActive))
            throw new InvalidOperationException("ПР205 не подтвердил текущий сеанс. Проверьте подключение модуля.");

        var previous = appliedModule;
        bool geometryChanged = previous is null || module.CameraOffset != previous.CameraOffset
            || module.RejectOffset != previous.RejectOffset || module.CameraTolerance != previous.CameraTolerance
            || module.RejectTolerance != previous.RejectTolerance;

        // A failed FC06 can leave a partly written batch. Retry the full set
        // even if the user reverts the fields to the last successful profile.
        appliedModule = null;
        // Never clear capture/analysis or touch the quality register. Disable the
        // valve before removing its pulse/station and enable it only after setup.
        if (!module.BlowEnabled && previous?.BlowEnabled != false)
            await Controller.WriteLiveAsync(registers.BreakerAllowRegister, 0, TestModeActive);
        if (geometryChanged)
        {
            if (!TestModeActive)
                await Controller.SetGeometryHoldAsync(registers, true);
            await WriteGeometryAsync(module, registers, live: true);
            if (!TestModeActive)
                await Controller.SetGeometryHoldAsync(registers, false);
        }
        if (previous?.PhotoPulseMs != module.PhotoPulseMs)
            await WritePhotoPulseAsync(registers, module.PhotoPulseMs, live: true);
        if (previous?.PulseMs != module.PulseMs)
            await Controller.WriteLiveAsync(registers.BreakingTimeRegister, module.PulseMs, TestModeActive);
        if (previous?.SoundEnabled != module.SoundEnabled)
            await Controller.WriteLiveAsync(registers.SoundSignalAllowRegister, module.SoundEnabled ? 1 : 0, TestModeActive);
        if (module.BlowEnabled && previous?.BlowEnabled != true)
            await Controller.WriteLiveAsync(registers.BreakerAllowRegister, 1, TestModeActive);
        ModuleSettings = appliedModule = module;
        SystemLog.Info("Модуль", $"Настройки применены без остановки захвата. Камера {module.CameraOffset} шагов (допуск {module.CameraTolerance}), импульс К7 {module.PhotoPulseMs} мс, отбраковщик {module.RejectOffset} шагов (допуск {module.RejectTolerance}), сдув {(module.BlowEnabled ? module.PulseMs : 0)} мс.");
    }

    private async Task WriteGeometryAsync(ModuleOptions module, Pr205RegisterMap registers, bool live)
    {
        Task Write(int register, int value) => live
            ? Controller.WriteLiveAsync(register, value, module.TestMode)
            : Controller.WriteRegisterAsync((ushort)register, (ushort)value);
        await Write(registers.CameraOffsetRegister, module.CameraOffset);
        await Write(registers.BreakerOffsetRegister, module.RejectOffset);
        await Write(registers.CameraToleranceRegister, module.CameraTolerance);
        await Write(registers.BreakerToleranceRegister, module.RejectTolerance);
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

    public async Task SetCaptureActiveAsync(bool active, InspectionFrameRouter? router = null)
    {
        if (TestModeActive) return;
        var map = activeRegisters ?? throw new InvalidOperationException("ПР205 не настроен.");
        if (active)
        {
            if (!ApplicationActive || appliedModule is null || Controller.LineStatus.TrackingStatus is 3 or 4)
                throw new InvalidOperationException("ПР205 не готов к рабочему режиму. Проверьте применение настроек модуля.");
            if (Camera.Completion is not { IsCompleted: false })
                throw new InvalidOperationException("Сначала запустите получение кадров с камеры.");
            // A previous connection may have ended without a stop acknowledgement.
            await StopAnalysisAsync();
        }
        await Controller.WriteRegisterAsync(checked((ushort)map.CaptureActiveRegister), active ? (ushort)1 : (ushort)0);
        if (active && router is not null)
            Controller.WatchCapture(new CaptureAlignment(() => router.PhotoPosition));
        SystemLog.Info("ПР205", $"Захват изображений {(active ? "разрешён" : "отключён")} (регистр {map.CaptureActiveRegister})");
    }

    public async Task<Pr205Start?> StartAnalysisAsync(InspectionFrameRouter router,
        ChannelWriter<InspectionFrame> writer, Func<bool> stopping)
    {
        if (TestModeActive)
        {
            router.StartLocal(writer);
            return null;
        }
        var map = activeRegisters ?? throw new InvalidOperationException("ПР205 не настроен.");
        void CheckSession()
        {
            if (stopping() || TestModeActive || !CaptureActive || Camera.Completion is not { IsCompleted: false })
                throw new InvalidOperationException("Запуск анализа прерван. Проверьте захват камеры и подключение ПР205.");
        }

        CheckSession();
        // Never send the new pause command until this PLC confirms preview mode.
        await Controller.WaitForPhaseAsync(StartPhase.Preview).ConfigureAwait(false);
        CheckSession();
        long start = Stopwatch.GetTimestamp();
        try
        {
            await Controller.WriteLiveAsync(map.CaptureActiveRegister, 2, testMode: false).ConfigureAwait(false);
            await Controller.WaitForPhaseAsync(StartPhase.Paused).ConfigureAwait(false);
            long photos = await Controller.ReadCapturePhotosAsync().ConfigureAwait(false);
            var boundary = await router.DrainPreviewAsync(photos, TimeSpan.FromSeconds(2),
                Camera.WaitForPreviewBoundaryAsync).ConfigureAwait(false);
            long previewFrames = router.Received;
            CheckSession();
            await Controller.WriteLiveAsync(map.StartRecognizeProcessingRegister, 1, testMode: false).ConfigureAwait(false);
            await Controller.WaitForPhaseAsync(StartPhase.Armed).ConfigureAwait(false);
            if (await Controller.ReadCapturePhotosAsync().ConfigureAwait(false) != photos)
                throw new InvalidOperationException("ПР205 выдал импульс фото во время паузы. Запуск анализа отменён.");
            CheckSession();
            ushort skipped = 0;
            await router.StartSynchronizedAsync(writer, photos, async () =>
            {
                await Controller.WriteLiveAsync(map.CaptureActiveRegister, 1, testMode: false).ConfigureAwait(false);
                await Controller.WaitForPhaseAsync(StartPhase.Running).ConfigureAwait(false);
                skipped = await Controller.ReadStartSkippedAsync().ConfigureAwait(false);
                CheckSession();
            }, boundary, () => VerifyFirstPhotoAsync(router), Controller.ReadRunningPhotosAsync).ConfigureAwait(false);
            Controller.WatchCapture(new CaptureAlignment(() => router.PhotoPosition,
                error => router.FailSynchronization(writer, error), () => router.Received));
            if (boundary is { } paused)
                SystemLog.Warning("ПР205 · синхронизация", $"До анализа недополучено кадров — {paused.Missing}. "
                    + $"Следующий рабочий номер фото — {photos + 1}. За пропуски качество не отправляется.");
            SystemLog.Info("ПР205", $"Запуск подтверждён за {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F1} мс. "
                + $"До анализа импульсов — {photos}, уникальных кадров — {previewFrames}. Пропущено при запуске — {skipped}.");
            return new(StartPhase.Running, TrackingFault.None, photos, skipped);
        }
        catch (Exception failure)
        {
            router.Stop();
            if (CaptureActive)
            {
                try
                {
                    // Clear analysis before releasing the pause. A reconnect
                    // invalidates capture, so no command is replayed on a new link.
                    await Controller.WriteLiveAsync(map.StartRecognizeProcessingRegister, 0, testMode: false).ConfigureAwait(false);
                    await Controller.WriteLiveAsync(map.CaptureActiveRegister, 1, testMode: false).ConfigureAwait(false);
                    await Controller.WaitForPhaseAsync(StartPhase.Preview).ConfigureAwait(false);
                }
                catch (Exception reset)
                {
                    throw new InvalidOperationException($"{failure.Message} Возврат к просмотру не подтверждён. {reset.Message}", failure);
                }
            }
            throw;
        }
    }

    // Only the FIFO consumer calls this, before any result of the run. A missing
    // last preview frame can conceal a gap at the first production trigger.
    private async Task VerifyFirstPhotoAsync(InspectionFrameRouter router)
    {
        long start = Stopwatch.GetTimestamp();
        while (true)
        {
            long position = router.PhotoPosition;
            long pulses = await Controller.ReadCapturePhotosAsync().ConfigureAwait(false);
            if (pulses == position) return;
            if (pulses < position || Stopwatch.GetElapsedTime(start).TotalMilliseconds >= 80)
                throw new CaptureMismatchException($"Не подтверждён первый кадр анализа. Импульсов ПР205 — {pulses}, "
                    + $"ожидаемый номер фото по кадрам — {position}. Качество не отправлено. Проверьте синхронизацию линии.");
            // A later shot may already be in transit. Compare FRESH counts again.
            await Task.Delay(5).ConfigureAwait(false);
        }
    }

    public Task StopAnalysisAsync()
    {
        if (TestModeActive) return Task.CompletedTask;
        // Reconnect clears both run commands before publishing the replacement.
        // Do not write to the failed session while unwinding the inspection loop.
        if (!Controller.IsConnected) return Task.CompletedTask;
        var map = activeRegisters ?? throw new InvalidOperationException("ПР205 не настроен.");
        return Controller.WriteRegisterAsync(checked((ushort)map.StartRecognizeProcessingRegister), 0);
    }

    public async Task SendQualitySignalAsync(PhotoQuality quality)
    {
        if (TestModeActive) return;
        var map = activeRegisters ?? throw new InvalidOperationException("ПР205 не настроен.");
        if (!CaptureActive)
            throw new InvalidOperationException("Сеанс захвата на ПР205 прерван. Отправка качества остановлена.");
        await Controller.WriteQualityAsync(map.QualitySignalRegister, quality).ConfigureAwait(false);
        LastQualitySignal = quality.Code.ToString();
    }

    private static void ValidateRegisterMap(Pr205RegisterMap registers)
    {
        int[] values = [registers.ConnectTestRegister, registers.BreakingTimeRegister, registers.CameraOffsetRegister,
            registers.BreakerOffsetRegister, registers.BreakerAllowRegister, registers.SoundSignalAllowRegister,
            registers.StartRecognizeProcessingRegister, registers.IsApplicationActiveRegister,
            registers.QualitySignalRegister, registers.CameraToleranceRegister, registers.BreakerToleranceRegister,
            registers.SensorStatusRegister, registers.EncoderStatusRegister, registers.RedLightRegister,
            registers.OrangeLightRegister, registers.GreenLightRegister, registers.BuzzerRegister,
            registers.CaptureActiveRegister, registers.TrackingStatusRegister, registers.TestModeRegister,
            registers.GeometryHoldRegister, registers.StartPhaseRegister, registers.FaultReasonRegister,
            registers.CapturePhotosRegister, registers.StartSkippedRegister, registers.NoQualityRegister, registers.PhotoPulseRegister,
            registers.MissedPhotoRegister];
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
    int CameraTolerance = 0, int RejectTolerance = 0, bool TestMode = false, int PhotoPulseMs = 10)
{
    public const int MinPhotoPulseMs = 5;
    [JsonIgnore] public bool BlowEnabled => RejectEnabled && !TestMode && PulseMs > 0 && RejectOffset > 0;
}

internal sealed record CameraProfileOptions(CameraOptions Frame, string Serial, string Address,
    Dictionary<string, string>? Parameters = null);
