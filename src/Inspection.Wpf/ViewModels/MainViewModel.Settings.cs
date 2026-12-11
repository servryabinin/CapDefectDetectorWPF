using System.Diagnostics;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows.Input;
using System.Windows.Media;
using Inspection.Camera;
using Inspection.Wpf.Equipment;
using Inspection.Wpf.Settings;
using Microsoft.Win32;

namespace Inspection.Wpf.ViewModels;

internal sealed partial class MainViewModel
{
    private Profiles<CameraOptions> cameraProfiles = null!;
    private Profiles<ModuleOptions> moduleProfiles = null!;
    private readonly List<AsyncCommand> settingsCommands = [];
    private string? selectedCameraProfile;
    private string? selectedModuleProfile;
    private EncoderCalibration calibration = new();
    private bool moduleApplied;
    private bool loadingModule;
    private bool moduleRejectEnabled;
    private bool moduleSoundEnabled;
    private int modulePulse;
    private int moduleCameraOffset;
    private int moduleRejectOffset;

    public IReadOnlyList<string> CameraProfileNames { get; private set; } = [];
    public IReadOnlyList<string> ModuleProfileNames { get; private set; } = [];
    public string CameraProfileName { get; set; } = "";
    public string ModuleProfileName { get; set; } = "";
    public string ModuleStatus => moduleApplied ? "Настройки применены" : "Настройки не применены";
    public Brush ModuleStatusBrush => moduleApplied ? Brushes.Green : Brushes.Red;
    public ObservableCollection<ModuleRegisterRow> ModuleRegisterRows { get; } = [];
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

    public int CycleHours
    {
        get => equipment.Settings.CaptureCycleHours;
        set
        {
            if (value is < 1 or > 24)
                throw new ArgumentOutOfRangeException(nameof(value), "Цикл сохранения должен быть от 1 до 24 часов.");
            if (value != CycleHours)
            {
                var now = DateTimeOffset.Now;
                var anchor = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, now.Offset);
                equipment.Save(equipment.Settings with { CaptureCycleHours = value, CycleStartedAt = anchor });
            }
        }
    }

    public bool SaveGood
    {
        get => equipment.Settings.SaveGood;
        set { if (value != SaveGood) equipment.Save(equipment.Settings with { SaveGood = value }); }
    }

    public bool SaveBad
    {
        get => equipment.Settings.SaveBad;
        set { if (value != SaveBad) equipment.Save(equipment.Settings with { SaveBad = value }); }
    }

    public ICommand SaveCameraProfile => settingsCommands[0];
    public ICommand SaveModuleProfile => settingsCommands[1];
    public ICommand RememberModule => settingsCommands[2];
    public bool SaveDuplicate
    {
        get => equipment.Settings.SaveDuplicate;
        set { if (value != SaveDuplicate) equipment.Save(equipment.Settings with { SaveDuplicate = value }); }
    }

    public ICommand OpenCaptureFolder => settingsCommands[3];
    public ICommand CalibrateEncoder => settingsCommands[4];

    public string? SelectedCameraProfile
    {
        get => selectedCameraProfile;
        set
        {
            if (value is null || value == selectedCameraProfile)
                return;
            _ = RunAsync(() =>
            {
                var profile = cameraProfiles.Read(value);
                LoadCameraFrame(profile);
                selectedCameraProfile = CameraProfileName = value;
                equipment.Save(equipment.Settings with { CameraProfile = value, CameraFrame = profile });
                return Task.CompletedTask;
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
            _ = RunAsync(() =>
            {
                var profile = moduleProfiles.Read(value);
                LoadModule(profile);
                selectedModuleProfile = ModuleProfileName = value;
                equipment.Save(equipment.Settings with { ModuleProfile = value, Module = ReadModule() });
                return Task.CompletedTask;
            });
        }
    }

    private void InitializeSettings(Func<EncoderCalibration, EncoderCalibration?> calibrate)
    {
        cameraProfiles = equipment.Files.Profiles(ApplicationFiles.CameraFolder, JsonSettings.Read<CameraOptions>);
        moduleProfiles = equipment.Files.Profiles(ApplicationFiles.ModuleFolder, JsonSettings.Read<ModuleOptions>);
        CameraProfileNames = cameraProfiles.Names();
        ModuleProfileNames = moduleProfiles.Names();
        selectedCameraProfile = equipment.Settings.CameraProfile;
        selectedModuleProfile = equipment.Settings.ModuleProfile;
        CameraProfileName = selectedCameraProfile ?? "";
        ModuleProfileName = selectedModuleProfile ?? "";
        if (equipment.Settings.CameraFrame is { } cameraFrame)
            LoadCameraFrame(cameraFrame);
        LoadModule(equipment.Settings.Module ?? new());

        settingsCommands.Add(new(() => RunAsync(() =>
        {
            var profile = ReadCameraFrame();
            var name = CameraProfileName.Trim();
            if (!ProfileDialogs.Save(cameraProfiles, name, profile, "камеры"))
                return Task.CompletedTask;
            selectedCameraProfile = CameraProfileName = name;
            CameraProfileNames = cameraProfiles.Names();
            equipment.Save(equipment.Settings with { CameraProfile = name, CameraFrame = profile });
            ProfileDialogs.Saved("камеры", equipment.SettingsWarning);
            return Task.CompletedTask;
        }), () => CanEdit));
        settingsCommands.Add(new(() => RunAsync(() =>
        {
            var profile = ReadModule();
            var name = ModuleProfileName.Trim();
            if (!ProfileDialogs.Save(moduleProfiles, name, profile, "модуля"))
                return Task.CompletedTask;
            selectedModuleProfile = ModuleProfileName = name;
            ModuleProfileNames = moduleProfiles.Names();
            SaveModule(profile);
            ProfileDialogs.Saved("модуля", equipment.SettingsWarning);
            return Task.CompletedTask;
        }), () => Idle));
        settingsCommands.Add(new(() => RunAsync(async () =>
        {
            moduleApplied = false;
            Notify();
            await equipment.ApplyModuleAsync(ReadModule());
            moduleApplied = true;
            Notify();
        }), () => Idle && equipment.Controller.IsConnected));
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

    private void LoadModule(ModuleOptions module)
    {
        loadingModule = true;
        ModuleRejectEnabled = module.RejectEnabled;
        ModuleSoundEnabled = module.SoundEnabled;
        calibration = module.Calibration ?? new();
        ModulePulse = module.PulseMs;
        ModuleCameraOffset = module.CameraOffset;
        ModuleRejectOffset = module.RejectOffset;
        CreateModuleRegisterRows(module.Registers ?? new Pr205RegisterMap());
        loadingModule = false;
        moduleApplied = equipment.Controller.IsConnected && equipment.ApplicationActive;
    }

    private ModuleOptions ReadModule()
    {
        int Value(ModuleRegisterKey key, string parameter)
        {
            if (!int.TryParse(FindModuleRow(key).Value, NumberStyles.Integer, CultureInfo.CurrentCulture, out int value) || value is < 0 or > 65535)
                throw new FormatException($"Введите целое значение от 0 до 65535: {parameter}.");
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
            FindModuleRow(ModuleRegisterKey.SemaphoreGreen).RegisterValue("Зелёный сигнал светофора"),
            FindModuleRow(ModuleRegisterKey.QualitySignal).RegisterValue("Результат крышки"));
        return new(Flag(ModuleRegisterKey.RejectEnabled, "Разрешение отбраковки"),
            Flag(ModuleRegisterKey.SoundEnabled, "Разрешение звукового сигнала"),
            Value(ModuleRegisterKey.Pulse, "Время сдува"), Value(ModuleRegisterKey.CameraOffset, "Расстояние от датчика до камеры"),
            Value(ModuleRegisterKey.RejectOffset, "Расстояние от датчика до отбраковщика"), calibration, registers);
    }

    private void CreateModuleRegisterRows(Pr205RegisterMap registers)
    {
        ModuleRegisterRows.Clear();
        Add(ModuleRegisterKey.Pulse, "Время сдува, мс", modulePulse.ToString(CultureInfo.CurrentCulture), registers.BreakingTimeRegister);
        Add(ModuleRegisterKey.CameraOffset, "Расстояние от датчика до камеры, шаги", moduleCameraOffset.ToString(CultureInfo.CurrentCulture), registers.CameraOffsetRegister);
        Add(ModuleRegisterKey.RejectOffset, "Расстояние от датчика до отбраковщика, шаги", moduleRejectOffset.ToString(CultureInfo.CurrentCulture), registers.BreakerOffsetRegister);
        Add(ModuleRegisterKey.RejectEnabled, "Разрешить отбраковку (0/1)", moduleRejectEnabled ? "1" : "0", registers.BreakerAllowRegister);
        Add(ModuleRegisterKey.SoundEnabled, "Разрешить звуковой сигнал (0/1)", moduleSoundEnabled ? "1" : "0", registers.SoundSignalAllowRegister);
        Add(ModuleRegisterKey.ConnectTest, "Проверка соединения", equipment.Controller.IsConnected ? "Связь есть" : "Нет связи", registers.ConnectTestRegister, signal: true);
        Add(ModuleRegisterKey.QualitySignal, "Результат крышки: OK=1, NG=2", equipment.LastQualitySignal, registers.QualitySignalRegister, signal: true);
        Add(ModuleRegisterKey.StartRecognition, "Анализ: остановлен/запущен", "0", registers.StartRecognizeProcessingRegister, signal: true);
        Add(ModuleRegisterKey.ApplicationActive, "ПО: выключено/включено", equipment.ApplicationActive ? "1" : "0", registers.IsApplicationActiveRegister, signal: true);
        Add(ModuleRegisterKey.SemaphoreGreen, "Зелёный сигнал светофора", "Регистр доступен, логикой не используется", registers.SemaphoreGreenRegister, signal: true);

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
                case ModuleRegisterKey.RejectEnabled when value is 0 or 1: moduleRejectEnabled = value == 1; break;
                case ModuleRegisterKey.SoundEnabled when value is 0 or 1: moduleSoundEnabled = value == 1; break;
            }
        }
        MarkModulePending();
    }

    private void UpdateModuleSignalRows(bool analysisActive)
    {
        if (ModuleRegisterRows.Count == 0)
            return;
        FindModuleRow(ModuleRegisterKey.ConnectTest).SetSignalValue(equipment.Controller.IsConnected ? "Связь есть" : "Нет связи");
        FindModuleRow(ModuleRegisterKey.QualitySignal).SetSignalValue(equipment.LastQualitySignal);
        FindModuleRow(ModuleRegisterKey.StartRecognition).SetSignalValue(analysisActive ? "1" : "0");
        FindModuleRow(ModuleRegisterKey.ApplicationActive).SetSignalValue(equipment.ApplicationActive ? "1" : "0");
    }

    private void SaveModule(ModuleOptions profile)
    {
        equipment.Save(equipment.Settings with { ModuleProfile = selectedModuleProfile, Module = profile });
    }

    private void MarkModulePending()
    {
        if (loadingModule)
            return;
        moduleApplied = false;
        PropertyChanged?.Invoke(this, new(nameof(ModuleStatus)));
        PropertyChanged?.Invoke(this, new(nameof(ModuleStatusBrush)));
    }
}
