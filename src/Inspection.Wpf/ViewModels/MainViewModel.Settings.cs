using System.Diagnostics;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows.Input;
using System.Windows.Media;
using Inspection.Camera;
using Inspection.Wpf.Equipment;
using Inspection.Wpf.Settings;
using Inspection.Wpf.Logging;
using Microsoft.Win32;

namespace Inspection.Wpf.ViewModels;

internal sealed partial class MainViewModel
{
    private Profiles<CameraProfileOptions> cameraProfiles = null!;
    private Profiles<ModuleOptions> moduleProfiles = null!;
    private readonly List<AsyncCommand> settingsCommands = [];
    private string? selectedCameraProfile;
    private string? selectedModuleProfile;
    private bool cameraProfileDirty;
    private bool cameraApplied;
    private bool moduleProfileDirty;
    private IReadOnlyList<string> cameraProfileFileNames = [];
    private IReadOnlyList<string> moduleProfileFileNames = [];
    private EncoderCalibration calibration = new();
    private bool moduleApplied;
    private bool loadingModule;
    private bool moduleRejectEnabled;
    private bool moduleSoundEnabled;
    private bool moduleTestMode;
    private int modulePulse;
    private int moduleCameraOffset;
    private int moduleRejectOffset;
    private int moduleCameraTolerance;
    private int moduleRejectTolerance;

    public IReadOnlyList<string> CameraProfileNames { get; private set; } = [];
    public IReadOnlyList<string> ModuleProfileNames { get; private set; } = [];
    public bool CameraProfileIsDirty => cameraProfileDirty;
    public bool ModuleProfileIsDirty => moduleProfileDirty;
    public string CameraSaveHeader => cameraProfileDirty ? "Сохранение настроек камеры (не сохранено)" : "Сохранение настроек камеры";
    public string ModuleSaveHeader => moduleProfileDirty ? "Сохранение настроек модуля (не сохранено)" : "Сохранение настроек модуля";
    public string CameraSettingsStatus => cameraApplied ? "Настройки применены" : "Настройки не применены";
    public Brush CameraSettingsStatusBrush => cameraApplied ? Brushes.Green : Brushes.Red;
    public string CameraProfileName { get; set; } = "";
    public string ModuleProfileName { get; set; } = "";
    public bool MonitorCamera
    {
        get => equipment.Settings.MonitorCamera;
        set { if (value != MonitorCamera) equipment.Save(equipment.Settings with { MonitorCamera = value }); }
    }
    public bool MonitorModule
    {
        get => equipment.Settings.MonitorModule;
        set { if (value != MonitorModule) equipment.Save(equipment.Settings with { MonitorModule = value }); }
    }
    private bool BlowUnavailable => !equipment.TestModeActive && moduleRejectEnabled
        && (modulePulse == 0 || moduleRejectOffset == 0);
    public string ModuleStatus => !moduleApplied ? "Настройки не применены"
        : BlowUnavailable ? "Настройки применены · сдув отключён (нулевое время или расстояние)"
        : !equipment.TestModeActive ? "Настройки применены"
        : !equipment.Controller.IsConnected ? "Тестовый режим на ПК · ПР205 не подключён"
        : equipment.Controller.LineStatus.TrackingStatus == 3 ? "Тестовый режим · отбраковка отключена"
        : "Тестовый режим на ПК · нет подтверждения ПР205";
    public Brush ModuleStatusBrush => !moduleApplied ? Brushes.Red
        : equipment.TestModeActive || BlowUnavailable ? Brushes.DarkOrange : Brushes.Green;
    public ObservableCollection<ModuleRegisterRow> ModuleRegisterRows { get; } = [];
    public ObservableCollection<CameraParameterRow> CameraParameterRows { get; } = [];
    public double ModuleTableHeight => 30 + ModuleRegisterRows.Count * 34;
    public IReadOnlyList<string> OutputModes { get; } = ["Все", "OK", "NG"];
    public string SelectedOutputMode
    {
        get => OutputModes.Contains(equipment.Settings.DisplayMode) ? equipment.Settings.DisplayMode : "Все";
        set
        {
            if (!OutputModes.Contains(value) || value == equipment.Settings.DisplayMode)
                return;
            equipment.Save(equipment.Settings with { DisplayMode = value });
            PropertyChanged?.Invoke(this, new(nameof(SelectedOutputMode)));
        }
    }
    public bool ModuleRejectEnabled { get => moduleRejectEnabled; set { if (moduleRejectEnabled != value) { moduleRejectEnabled = value; MarkModulePending(); } } }
    public bool ModuleSoundEnabled { get => moduleSoundEnabled; set { if (moduleSoundEnabled != value) { moduleSoundEnabled = value; MarkModulePending(); } } }
    public int ModulePulse { get => modulePulse; set { if (modulePulse != value) { modulePulse = value; MarkModulePending(); } } }
    public int ModuleCameraOffset { get => moduleCameraOffset; set { if (moduleCameraOffset != value) { moduleCameraOffset = value; MarkModulePending(); } } }
    public int ModuleRejectOffset { get => moduleRejectOffset; set { if (moduleRejectOffset != value) { moduleRejectOffset = value; MarkModulePending(); } } }
    public string CaptureFolder => equipment.Files.ImagesFolder;
    public string CameraSerial => equipment.CameraSettings.Serial;

    public void MarkCameraPending()
    {
        if (cameraProfileDirty)
            return;
        cameraProfileDirty = true;
        cameraApplied = false;
        SystemLog.Info("Камера", $"Изменены параметры профиля «{selectedCameraProfile}»; нужно сохранить настройки");
        RefreshProfileChoices();
        NotifyDirtyState();
    }

    public void SavePendingEquipmentProfiles()
    {
        if (cameraProfileDirty)
        {
            string name = selectedCameraProfile ?? throw new InvalidOperationException("Не выбраны настройки камеры для сохранения.");
            var profile = equipment.CameraSettings with { Parameters = GetCameraParameterValues() };
            equipment.SelectCameraProfile(name, profile);
            cameraProfileDirty = false;
            SystemLog.Info("Камера", $"Сохранён профиль «{name}» при завершении приложения");
        }
        if (moduleProfileDirty)
        {
            string name = selectedModuleProfile ?? throw new InvalidOperationException("Не выбраны настройки модуля для сохранения.");
            var profile = ReadModule();
            moduleProfiles.Write(name, profile, overwrite: true);
            equipment.SelectModuleProfile(name, profile);
            moduleProfileDirty = false;
            SystemLog.Info("Модуль", $"Сохранён профиль «{name}» при завершении приложения");
        }
        RefreshProfileChoices();
        NotifyDirtyState();
    }

    public void ValidatePendingEquipmentProfiles()
    {
        if (moduleProfileDirty)
            _ = ReadModule();
    }

    public void DiscardPendingEquipmentProfiles()
    {
        cameraProfileDirty = false;
        moduleProfileDirty = false;
        RefreshProfileChoices();
        NotifyDirtyState();
    }

    private void RefreshProfileChoices()
    {
        CameraProfileNames = cameraProfileFileNames;
        ModuleProfileNames = moduleProfileFileNames;
    }

    private void NotifyDirtyState()
    {
        foreach (var name in new[] { nameof(CameraProfileNames), nameof(ModuleProfileNames), nameof(SelectedCameraProfile),
                     nameof(SelectedModuleProfile), nameof(CameraProfileIsDirty), nameof(ModuleProfileIsDirty),
                     nameof(CameraSaveHeader), nameof(ModuleSaveHeader), nameof(CameraSettingsStatus),
                     nameof(CameraSettingsStatusBrush) })
            PropertyChanged?.Invoke(this, new(name));
    }

    public async Task LoadCameraParametersAsync()
    {
        if (!IsAdministrator)
            return;
        await RunAsync(async () =>
        {
            var parameters = await equipment.Camera.ReadParametersAsync();
            CameraParameterRows.Clear();
            foreach (var parameter in parameters)
                CameraParameterRows.Add(CreateCameraParameterRow(parameter));
        });
    }

    public int CycleHours
    {
        get => equipment.Settings.CaptureCycleHours;
        set
        {
            if (value is < 1 or > 24)
                throw new ArgumentOutOfRangeException(nameof(value), "Цикл сохранения должен быть от 1 до 24 часов.");
            if (value != CycleHours)
            {
                SystemLog.Info("Сохранение изображений", $"Цикл создания папок изменён: {value} ч");
                var now = DateTimeOffset.Now;
                var anchor = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, now.Offset);
                equipment.Save(equipment.Settings with { CaptureCycleHours = value, CycleStartedAt = anchor });
            }
        }
    }

    public bool SaveGood
    {
        get => equipment.Settings.SaveGood;
        set { if (value != SaveGood) { SystemLog.Info("Сохранение изображений", $"Сохранение OK: {(value ? "включено" : "отключено")}"); equipment.Save(equipment.Settings with { SaveGood = value }); } }
    }

    public bool SaveBad
    {
        get => equipment.Settings.SaveBad;
        set { if (value != SaveBad) { SystemLog.Info("Сохранение изображений", $"Сохранение NG: {(value ? "включено" : "отключено")}"); equipment.Save(equipment.Settings with { SaveBad = value }); } }
    }

    public ICommand SaveCameraProfile => settingsCommands[0];
    public ICommand SaveModuleProfile => settingsCommands[1];
    public ICommand RememberModule => settingsCommands[2];
    public bool SaveDuplicate
    {
        get => equipment.Settings.SaveDuplicate;
        set { if (value != SaveDuplicate) { SystemLog.Info("Сохранение изображений", $"Сохранение дубликатов: {(value ? "включено" : "отключено")}"); equipment.Save(equipment.Settings with { SaveDuplicate = value }); } }
    }

    public ICommand OpenCaptureFolder => settingsCommands[3];
    public ICommand CalibrateEncoder => settingsCommands[4];

    public string? SelectedCameraProfile
    {
        get => selectedCameraProfile;
        set
        {
            if (!IsAdministrator || value is null || value == selectedCameraProfile)
                return;
            _ = RunAsync(async () =>
            {
                var profile = cameraProfiles.Read(value);
                LoadCameraFrame(profile.Frame);
                selectedCameraProfile = CameraProfileName = value;
                // Remember the selected profile immediately, including when the camera is offline.
                // Startup reads this name and reapplies that profile after reconnecting.
                equipment.SelectCameraProfile(value, profile);
                cameraProfileDirty = false;
                SystemLog.Info("Камера", $"Выбран профиль «{value}»");
                IReadOnlyList<CameraParameterApplyFailure> failures = [];
                if (equipment.Camera.ConnectedCamera is not null)
                {
                    await equipment.Camera.ConfigureAsync(profile.Frame);
                    if (profile.Parameters is { Count: > 0 })
                        failures = await equipment.Camera.ApplyParametersAsync(profile.Parameters);
                    await RefreshCameraParametersAsync();
                    profile = profile with { Parameters = GetCameraParameterValues() };
                    equipment.SelectCameraProfile(value, profile);
                }
                cameraApplied = equipment.Camera.IsConnected && failures.Count == 0;
                RefreshProfileChoices();
                NotifyDirtyState();
                if (failures.Count > 0)
                    throw new InvalidOperationException("Некоторые параметры камера не приняла. Остальные настройки применены; отклонённые параметры возвращены к текущим значениям:\n"
                        + string.Join("\n", failures.Select(failure => $"• {failure.DisplayName}: {failure.Error}")));
            });
        }
    }

    public string? SelectedModuleProfile
    {
        get => selectedModuleProfile;
        set
        {
            if (value is null || value == selectedModuleProfile)
                return;
            _ = RunAsync(async () =>
            {
                var profile = moduleProfiles.Read(value);
                LoadModule(profile);
                selectedModuleProfile = ModuleProfileName = value;
                moduleProfileDirty = false;
                var selected = ReadModule() with { Address = profile.Address, Port = profile.Port };
                equipment.SelectModuleProfile(value, selected);
                await equipment.OpenControllerAsync(EquipmentSession.ParseAddress(selected.Address), selected.Port);
                SystemLog.Info("Модуль", $"Выбран профиль «{value}»");
                moduleApplied = true;
                RefreshProfileChoices();
                NotifyDirtyState();
                Notify();
            });
        }
    }

    private void InitializeSettings(Func<EncoderCalibration, EncoderCalibration?> calibrate)
    {
        cameraProfiles = equipment.Files.Profiles(ApplicationFiles.CameraFolder, JsonSettings.ReadCameraProfile);
        moduleProfiles = equipment.Files.Profiles(ApplicationFiles.ModuleFolder, JsonSettings.Read<ModuleOptions>);
        cameraProfileFileNames = cameraProfiles.Names();
        moduleProfileFileNames = moduleProfiles.Names();
        selectedCameraProfile = equipment.Settings.CameraProfile;
        selectedModuleProfile = equipment.Settings.ModuleProfile;
        cameraApplied = equipment.Camera.IsConnected;
        RefreshProfileChoices();
        CameraProfileName = selectedCameraProfile ?? "";
        ModuleProfileName = selectedModuleProfile ?? "";
        LoadCameraFrame(equipment.CameraSettings.Frame);
        LoadModule(equipment.ModuleSettings);

        settingsCommands.Add(new(() => RunAsync(() =>
        {
            RequireCameraAdministrator();
            var profile = equipment.CameraSettings with { Parameters = GetCameraParameterValues() };
            var name = CameraProfileName.Trim();
            if (!ProfileDialogs.Save(cameraProfiles, name, profile, "камеры"))
                return Task.CompletedTask;
            selectedCameraProfile = CameraProfileName = name;
            cameraProfileDirty = false;
            cameraProfileFileNames = cameraProfiles.Names();
            RefreshProfileChoices();
            equipment.SelectCameraProfile(name, profile);
            SystemLog.Info("Камера", $"Сохранён профиль «{name}»");
            NotifyDirtyState();
            ProfileDialogs.Saved("камеры", equipment.SettingsWarning);
            return Task.CompletedTask;
        }), () => CanEdit && IsAdministrator));
        settingsCommands.Add(new(() => RunAsync(() =>
        {
            var profile = ReadModule();
            var name = ModuleProfileName.Trim();
            if (!ProfileDialogs.Save(moduleProfiles, name, profile, "модуля"))
                return Task.CompletedTask;
            selectedModuleProfile = ModuleProfileName = name;
            moduleProfileDirty = false;
            moduleProfileFileNames = moduleProfiles.Names();
            RefreshProfileChoices();
            SaveModule(profile);
            SystemLog.Info("Модуль", $"Сохранён профиль «{name}»");
            NotifyDirtyState();
            ProfileDialogs.Saved("модуля", equipment.SettingsWarning);
            return Task.CompletedTask;
        }), () => Idle));
        settingsCommands.Add(new(() => RunAsync(async () =>
        {
            moduleApplied = false;
            Notify();
            SystemLog.Info("Модуль", "Запущено применение настроек модуля");
            await equipment.ApplyModuleAsync(ReadModule());
            moduleApplied = true;
            Notify();
        }), () => Idle && (equipment.Controller.IsConnected || moduleTestMode)));
        settingsCommands.Add(new(() => RunAsync(() =>
        {
            Directory.CreateDirectory(CaptureFolder);
            Process.Start(new ProcessStartInfo(CaptureFolder) { UseShellExecute = true });
            return Task.CompletedTask;
        }), () => Idle));
        settingsCommands.Add(new(() => RunAsync(() =>
        {
            if (calibrate(calibration) is { } result)
            {
                calibration = result;
                ModuleCameraOffset = (int)result.CameraTicks;
                ModuleRejectOffset = (int)result.RejectTicks;
                FindModuleRow(ModuleRegisterKey.CameraOffset).Value = ModuleCameraOffset.ToString(CultureInfo.CurrentCulture);
                FindModuleRow(ModuleRegisterKey.RejectOffset).Value = ModuleRejectOffset.ToString(CultureInfo.CurrentCulture);
                FindModuleRow(ModuleRegisterKey.CameraTolerance).Value = ((int)result.CameraToleranceTicks).ToString(CultureInfo.CurrentCulture);
                FindModuleRow(ModuleRegisterKey.RejectTolerance).Value = ((int)result.RejectToleranceTicks).ToString(CultureInfo.CurrentCulture);
                SaveModule(ReadModule());
            }
            return Task.CompletedTask;
        }), () => Idle));
    }

    private void LoadCameraFrame(CameraOptions frame)
    {
        Width = frame.Width?.ToString(CultureInfo.CurrentCulture) ?? Width;
        Height = frame.Height?.ToString(CultureInfo.CurrentCulture) ?? Height;
        Exposure = frame.ExposureMicroseconds?.ToString(CultureInfo.CurrentCulture) ?? Exposure;
        Saturation = frame.Saturation?.ToString(CultureInfo.CurrentCulture) ?? Saturation;
    }

    private Dictionary<string, string> GetCameraParameterValues() => CameraParameterRows
        .Where(row => row.IsWritable && row.Type is not "ICommand")
        .ToDictionary(row => row.Name, row => row.Value, StringComparer.Ordinal);

    private async Task RefreshCameraParametersAsync()
    {
        var parameters = await equipment.Camera.ReadParametersAsync();
        CameraParameterRows.Clear();
        foreach (var parameter in parameters)
            CameraParameterRows.Add(CreateCameraParameterRow(parameter));
    }

    private CameraParameterRow CreateCameraParameterRow(CameraParameterInfo parameter)
    {
        var row = new CameraParameterRow(parameter);
        row.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(CameraParameterRow.Value))
                MarkCameraPending();
        };
        return row;
    }

    private void LoadModule(ModuleOptions module)
    {
        loadingModule = true;
        ModuleRejectEnabled = module.RejectEnabled;
        ModuleSoundEnabled = module.SoundEnabled;
        moduleTestMode = module.TestMode;
        calibration = module.Calibration ?? new();
        ModulePulse = module.PulseMs;
        ModuleCameraOffset = module.CameraOffset;
        ModuleRejectOffset = module.RejectOffset;
        moduleCameraTolerance = module.CameraTolerance;
        moduleRejectTolerance = module.RejectTolerance;
        CreateModuleRegisterRows(module.Registers ?? new Pr205RegisterMap(), module.PhotoPulseMs);
        loadingModule = false;
        moduleApplied = equipment.TestModeActive && moduleTestMode || equipment.Controller.IsConnected && equipment.ApplicationActive;
    }

    private ModuleOptions ReadModule()
    {
        int Value(ModuleRegisterKey key, string parameter)
        {
            var row = FindModuleRow(key);
            if (!int.TryParse(row.Value, NumberStyles.Integer, CultureInfo.CurrentCulture, out int value) || value < row.Minimum || value > 65535)
                throw new FormatException($"Введите целое значение от {row.Minimum} до 65535: {parameter}.");
            return value;
        }

        bool Flag(ModuleRegisterKey key, string parameter)
        {
            int value = Value(key, parameter);
            if (value is not (0 or 1))
                throw new FormatException($"Для параметра «{parameter}» допустимы только 0 или 1.");
            return value == 1;
        }

        var registers = new Pr205RegisterMap(
            FindModuleRow(ModuleRegisterKey.ConnectTest).RegisterValue("Проверка соединения"),
            FindModuleRow(ModuleRegisterKey.Pulse).RegisterValue("Время сдува"),
            FindModuleRow(ModuleRegisterKey.CameraOffset).RegisterValue("Расстояние до камеры"),
            FindModuleRow(ModuleRegisterKey.RejectOffset).RegisterValue("Расстояние до отбраковщика"),
            FindModuleRow(ModuleRegisterKey.RejectEnabled).RegisterValue("Разрешение отбраковки"),
            FindModuleRow(ModuleRegisterKey.SoundEnabled).RegisterValue("Разрешение звукового сигнала"),
            FindModuleRow(ModuleRegisterKey.StartRecognition).RegisterValue("Запуск анализа"),
            FindModuleRow(ModuleRegisterKey.ApplicationActive).RegisterValue("Состояние ПО"),
            FindModuleRow(ModuleRegisterKey.QualitySignal).RegisterValue("Результат крышки"),
            FindModuleRow(ModuleRegisterKey.CameraTolerance).RegisterValue("Допуск фотографирования"),
            FindModuleRow(ModuleRegisterKey.RejectTolerance).RegisterValue("Допуск отбраковки"),
            FindModuleRow(ModuleRegisterKey.SensorStatus).RegisterValue("Проверка исправности датчика"),
            FindModuleRow(ModuleRegisterKey.EncoderStatus).RegisterValue("Проверка исправности энкодера"),
            FindModuleRow(ModuleRegisterKey.RedLight).RegisterValue("Красный сигнал"),
            FindModuleRow(ModuleRegisterKey.OrangeLight).RegisterValue("Оранжевый сигнал"),
            FindModuleRow(ModuleRegisterKey.GreenLight).RegisterValue("Зелёный сигнал"),
            FindModuleRow(ModuleRegisterKey.Buzzer).RegisterValue("Звуковой сигнал"),
            FindModuleRow(ModuleRegisterKey.CaptureActive).RegisterValue("Захват изображений"),
            FindModuleRow(ModuleRegisterKey.TrackingStatus).RegisterValue("Состояние очереди крышек"),
            FindModuleRow(ModuleRegisterKey.TestMode).RegisterValue("Тестовый режим"),
            FindModuleRow(ModuleRegisterKey.GeometryHold).RegisterValue("Обновление расстояний и допусков"),
            FindModuleRow(ModuleRegisterKey.StartPhase).RegisterValue("Этап запуска"),
            FindModuleRow(ModuleRegisterKey.FaultReason).RegisterValue("Причина сбоя очереди"),
            FindModuleRow(ModuleRegisterKey.CapturePhotos).RegisterValue("Импульсы фото за сеанс"),
            FindModuleRow(ModuleRegisterKey.StartSkipped).RegisterValue("Пропуски фото при запуске"),
            FindModuleRow(ModuleRegisterKey.NoQuality).RegisterValue("Без качества к сдуву"),
            PhotoPulseRegister: FindModuleRow(ModuleRegisterKey.PhotoPulse).RegisterValue("Длительность импульса на фотографирование"),
            MissedPhotoRegister: FindModuleRow(ModuleRegisterKey.MissedPhoto).RegisterValue("Пропуски фотографирования"));
        return new(Flag(ModuleRegisterKey.RejectEnabled, "Разрешение отбраковки"),
            Flag(ModuleRegisterKey.SoundEnabled, "Разрешение звукового сигнала"),
            Value(ModuleRegisterKey.Pulse, "Время сдува"), Value(ModuleRegisterKey.CameraOffset, "Расстояние от датчика до камеры"),
            Value(ModuleRegisterKey.RejectOffset, "Расстояние от датчика до отбраковщика"), calibration, registers,
            equipment.ModuleSettings.Address, equipment.ModuleSettings.Port,
            Value(ModuleRegisterKey.CameraTolerance, "Допуск фотографирования"),
            Value(ModuleRegisterKey.RejectTolerance, "Допуск отбраковки"),
            TestMode: Flag(ModuleRegisterKey.TestMode, "Тестовый режим"),
            PhotoPulseMs: Value(ModuleRegisterKey.PhotoPulse, "Длительность импульса на фотографирование"));
    }

    private void CreateModuleRegisterRows(Pr205RegisterMap registers, int photoPulseMs)
    {
        ModuleRegisterRows.Clear();
        Add(ModuleRegisterKey.PhotographyGroup, "Настройки фотографирования", "", 0);
        Add(ModuleRegisterKey.CameraOffset, "Расстояние от датчика до камеры, шаги", moduleCameraOffset.ToString(CultureInfo.CurrentCulture), registers.CameraOffsetRegister);
        Add(ModuleRegisterKey.CameraTolerance, "Допуск фотографирования, шаги", moduleCameraTolerance.ToString(CultureInfo.CurrentCulture), registers.CameraToleranceRegister);
        Add(ModuleRegisterKey.PhotoPulse, "Длительность импульса на фотографирование, мс", photoPulseMs.ToString(CultureInfo.CurrentCulture), registers.PhotoPulseRegister);
        Add(ModuleRegisterKey.RejectGroup, "Настройки отбраковки", "", 0);
        Add(ModuleRegisterKey.RejectOffset, "Расстояние от датчика до отбраковщика, шаги", moduleRejectOffset.ToString(CultureInfo.CurrentCulture), registers.BreakerOffsetRegister);
        Add(ModuleRegisterKey.RejectTolerance, "Допуск отбраковки, шаги", moduleRejectTolerance.ToString(CultureInfo.CurrentCulture), registers.BreakerToleranceRegister);
        Add(ModuleRegisterKey.Pulse, "Время сдува, мс", modulePulse.ToString(CultureInfo.CurrentCulture), registers.BreakingTimeRegister);
        Add(ModuleRegisterKey.RejectEnabled, "Разрешить отбраковку", moduleRejectEnabled ? "1" : "0", registers.BreakerAllowRegister);
        Add(ModuleRegisterKey.QualitySignal, "Сигнал качества", "—", registers.QualitySignalRegister, signal: true);
        Add(ModuleRegisterKey.LineEquipmentGroup, "Состояние оборудования на линии", "", 0);
        Add(ModuleRegisterKey.SensorStatus, "Проверка исправности датчика", "—", registers.SensorStatusRegister, signal: true);
        Add(ModuleRegisterKey.EncoderStatus, "Проверка исправности энкодера", "—", registers.EncoderStatusRegister, signal: true);
        Add(ModuleRegisterKey.TrafficGroup, "Светофор", "", 0);
        Add(ModuleRegisterKey.RedLight, "Красный сигнал", "—", registers.RedLightRegister, signal: true);
        Add(ModuleRegisterKey.OrangeLight, "Оранжевый сигнал", "—", registers.OrangeLightRegister, signal: true);
        Add(ModuleRegisterKey.GreenLight, "Зелёный сигнал", "—", registers.GreenLightRegister, signal: true);
        Add(ModuleRegisterKey.Buzzer, "Звуковой сигнал", "—", registers.BuzzerRegister, signal: true);
        Add(ModuleRegisterKey.ServiceGroup, "Служебные параметры", "", 0);
        Add(ModuleRegisterKey.TestMode, "Тестовый режим", moduleTestMode ? "1" : "0", registers.TestModeRegister);
        Add(ModuleRegisterKey.SoundEnabled, "Разрешить звуковой сигнал", moduleSoundEnabled ? "1" : "0", registers.SoundSignalAllowRegister);
        Add(ModuleRegisterKey.ConnectTest, "Проверка соединения", "—", registers.ConnectTestRegister, signal: true);
        Add(ModuleRegisterKey.CaptureActive, "Захват изображений: вкл/выкл", "—", registers.CaptureActiveRegister, signal: true);
        Add(ModuleRegisterKey.TrackingStatus, "Состояние очереди крышек", "—", registers.TrackingStatusRegister, signal: true);
        Add(ModuleRegisterKey.StartPhase, "Этап запуска", "—", registers.StartPhaseRegister, signal: true);
        Add(ModuleRegisterKey.FaultReason, "Причина сбоя очереди", "—", registers.FaultReasonRegister, signal: true);
        Add(ModuleRegisterKey.CapturePhotos, "Импульсы фото за сеанс", "—", registers.CapturePhotosRegister, signal: true);
        Add(ModuleRegisterKey.MissedPhoto, "Пропуски фотографирования", "—", registers.MissedPhotoRegister, signal: true);
        Add(ModuleRegisterKey.NoQuality, "Без качества к сдуву", "—", registers.NoQualityRegister, signal: true);
        Add(ModuleRegisterKey.StartSkipped, "Пропуски фото при запуске", "—", registers.StartSkippedRegister, signal: true);
        Add(ModuleRegisterKey.GeometryHold, "Обновление расстояний и допусков", "—", registers.GeometryHoldRegister, signal: true);
        Add(ModuleRegisterKey.StartRecognition, "Анализ: запущен/отключен", "—", registers.StartRecognizeProcessingRegister, signal: true);
        Add(ModuleRegisterKey.ApplicationActive, "ПО: запущено/отключено", "—", registers.IsApplicationActiveRegister, signal: true);

        void Add(ModuleRegisterKey key, string name, string value, int register, bool signal = false) =>
            ModuleRegisterRows.Add(new ModuleRegisterRow(key, name, value, register, signal, ModuleRowChanged));
    }

    private ModuleRegisterRow FindModuleRow(ModuleRegisterKey key) => ModuleRegisterRows.First(row => row.Key == key);

    private void ModuleRowChanged(ModuleRegisterRow row)
    {
        if (loadingModule)
            return;
        if (!row.IsSignal && int.TryParse(row.Value, NumberStyles.Integer, CultureInfo.CurrentCulture, out int value))
        {
            switch (row.Key)
            {
                case ModuleRegisterKey.Pulse: modulePulse = value; break;
                case ModuleRegisterKey.CameraOffset: moduleCameraOffset = value; break;
                case ModuleRegisterKey.RejectOffset: moduleRejectOffset = value; break;
                case ModuleRegisterKey.CameraTolerance: moduleCameraTolerance = value; break;
                case ModuleRegisterKey.RejectTolerance: moduleRejectTolerance = value; break;
                case ModuleRegisterKey.RejectEnabled when value is 0 or 1: moduleRejectEnabled = value == 1; break;
                case ModuleRegisterKey.SoundEnabled when value is 0 or 1: moduleSoundEnabled = value == 1; break;
                case ModuleRegisterKey.TestMode when value is 0 or 1:
                    moduleTestMode = value == 1;
                    settingsCommands[2].Refresh();
                    break;
            }
        }
        MarkModulePending();
    }

    private void UpdateModuleSignalRows(bool analysisActive)
    {
        if (ModuleRegisterRows.Count == 0)
            return;
        FindModuleRow(ModuleRegisterKey.ConnectTest).SetSignalValue("—");
        FindModuleRow(ModuleRegisterKey.QualitySignal).SetSignalValue("—");
        bool connected = equipment.Controller.IsConnected;
        FindModuleRow(ModuleRegisterKey.CaptureActive).SetSignalValue(Display(connected ? equipment.CaptureActive : null));
        FindModuleRow(ModuleRegisterKey.StartRecognition).SetSignalValue(Display(connected ? analysisActive && !equipment.TestModeActive : null));
        FindModuleRow(ModuleRegisterKey.ApplicationActive).SetSignalValue("—");
        var line = equipment.Controller.LineStatus;
        var start = line.Start;
        FindModuleRow(ModuleRegisterKey.StartPhase).SetSignalValue(start is null ? "—" : EnumHelper.Description(start.Phase));
        FindModuleRow(ModuleRegisterKey.FaultReason).SetSignalValue(start is null ? "—" : EnumHelper.Description(start.Fault));
        FindModuleRow(ModuleRegisterKey.CapturePhotos).SetSignalValue(start?.Photos.ToString() ?? "—");
        FindModuleRow(ModuleRegisterKey.MissedPhoto).SetSignalValue(start?.MissedPhotos?.ToString() ?? "—");
        FindModuleRow(ModuleRegisterKey.NoQuality).SetSignalValue(start?.NoQuality?.ToString() ?? "—");
        FindModuleRow(ModuleRegisterKey.StartSkipped).SetSignalValue(start?.Skipped.ToString() ?? "—");
        FindModuleRow(ModuleRegisterKey.GeometryHold).SetSignalValue(Display(line.TrackingStatus is null ? null : line.TrackingStatus == 5));
        FindModuleRow(ModuleRegisterKey.TrackingStatus).SetSignalValue(line.TrackingStatus switch
        {
            0 => "Норма", 1 => "Сбой очереди", 2 => "Ошибка настроек",
            3 => "Тестовый режим", 4 => "Ожидание сброса", 5 => "Запись настроек", 6 => "Прежние расстояния", _ => "—"
        });
        static string Display(bool? value) => value is null ? "—" : value.Value ? "1" : "0";
        FindModuleRow(ModuleRegisterKey.RedLight).SetSignalValue(Display(line.Red));
        FindModuleRow(ModuleRegisterKey.OrangeLight).SetSignalValue(Display(line.Orange));
        FindModuleRow(ModuleRegisterKey.GreenLight).SetSignalValue(Display(line.Green));
        FindModuleRow(ModuleRegisterKey.Buzzer).SetSignalValue(Display(line.Buzzer));
    }

    private void SaveModule(ModuleOptions profile)
    {
        if (selectedModuleProfile is { } name)
            moduleProfiles.Write(name, profile, overwrite: true);
        equipment.SelectModuleProfile(selectedModuleProfile ?? "По умолчанию", profile);
        moduleProfileDirty = false;
        RefreshProfileChoices();
        NotifyDirtyState();
    }

    private void MarkModulePending()
    {
        if (loadingModule)
            return;
        bool wasDirty = moduleProfileDirty;
        moduleApplied = false;
        moduleProfileDirty = true;
        if (!wasDirty)
            SystemLog.Info("Модуль", $"Изменены параметры профиля «{selectedModuleProfile}»; нужно сохранить настройки");
        RefreshProfileChoices();
        NotifyDirtyState();
        PropertyChanged?.Invoke(this, new(nameof(ModuleStatus)));
        PropertyChanged?.Invoke(this, new(nameof(ModuleStatusBrush)));
    }
}
