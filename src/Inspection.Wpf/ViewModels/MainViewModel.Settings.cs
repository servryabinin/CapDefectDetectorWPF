using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows.Input;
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

    public IReadOnlyList<string> CameraProfileNames { get; private set; } = [];
    public IReadOnlyList<string> ModuleProfileNames { get; private set; } = [];
    public string CameraProfileName { get; set; } = "";
    public string ModuleProfileName { get; set; } = "";
    public string ModuleStatus { get; private set; } = "Локальные настройки";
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
    public bool ModuleRejectEnabled { get; set; }
    public bool ModuleSoundEnabled { get; set; }
    public int ModulePulse { get; set; }
    public int ModuleCameraOffset { get; set; }
    public int ModuleRejectOffset { get; set; }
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
                equipment.Save(equipment.Settings with { ModuleProfile = value, Module = profile });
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
        settingsCommands.Add(new(() => RunAsync(() =>
        {
            SaveModule(ReadModule());
            ProfileDialogs.Saved("модуля", equipment.SettingsWarning);
            return Task.CompletedTask;
        }), () => Idle));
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
        ModuleRejectEnabled = module.RejectEnabled;
        ModuleSoundEnabled = module.SoundEnabled;
        calibration = module.Calibration ?? new();
        ModulePulse = module.PulseMs;
        ModuleCameraOffset = module.CameraOffset;
        ModuleRejectOffset = module.RejectOffset;
    }

    private ModuleOptions ReadModule()
    {
        if (ModulePulse is < 0 or > 65535 || ModuleCameraOffset is < 0 or > 65535 || ModuleRejectOffset is < 0 or > 65535)
            throw new ArgumentException("Введите значения ПР205 от 0 до 65535.");
        return new(ModuleRejectEnabled, ModuleSoundEnabled, ModulePulse, ModuleCameraOffset, ModuleRejectOffset, calibration);
    }

    private void SaveModule(ModuleOptions profile)
    {
        equipment.Save(equipment.Settings with { ModuleProfile = selectedModuleProfile, Module = profile });
        ModuleStatus = equipment.SettingsWarning ?? "Сохранено локально";
    }
}
