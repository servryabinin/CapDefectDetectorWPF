using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Inspection.Wpf.Equipment;

internal enum ModuleRegisterKey
{
    [Description("Время сдува")] Pulse,
    [Description("Расстояние до камеры")] CameraOffset,
    [Description("Расстояние до отбраковщика")] RejectOffset,
    [Description("Разрешить отбраковку")] RejectEnabled,
    [Description("Разрешить звуковой сигнал")] SoundEnabled,
    [Description("Проверка соединения")] ConnectTest,
    [Description("Сигнал качества")] QualitySignal,
    [Description("Состояние анализа")] StartRecognition,
    [Description("Захват изображений")] CaptureActive,
    [Description("Состояние очереди крышек")] TrackingStatus,
    [Description("Этап запуска")] StartPhase,
    [Description("Причина сбоя очереди")] FaultReason,
    [Description("Импульсы фото за сеанс")] CapturePhotos,
    [Description("Пропуски фото при запуске")] StartSkipped,
    [Description("Пропуски фотографирования")] MissedPhoto,
    [Description("Без качества к сдуву")] NoQuality,
    [Description("Обновление расстояний и допусков")] GeometryHold,
    [Description("Состояние ПО")] ApplicationActive,
    [Description("Настройки фотографирования")] PhotographyGroup,
    [Description("Настройки отбраковки")] RejectGroup,
    [Description("Служебные параметры")] ServiceGroup,
    [Description("Тестовый режим")] TestMode,
    [Description("Допуск фотографирования")] CameraTolerance,
    [Description("Длительность импульса на фотографирование")] PhotoPulse,
    [Description("Допуск отбраковки")] RejectTolerance,
    [Description("Состояние оборудования на линии")] LineEquipmentGroup,
    [Description("Проверка исправности датчика")] SensorStatus,
    [Description("Проверка исправности энкодера")] EncoderStatus,
    [Description("Светофор")] TrafficGroup,
    [Description("Красный сигнал")] RedLight,
    [Description("Оранжевый сигнал")] OrangeLight,
    [Description("Зелёный сигнал")] GreenLight,
    [Description("Звуковой сигнал")] Buzzer
}

internal sealed class ModuleRegisterRow : INotifyPropertyChanged
{
    private string value;
    private string register;
    private readonly Action<ModuleRegisterRow> changed;

    public ModuleRegisterRow(ModuleRegisterKey key, string name, string value, int register, bool signal, Action<ModuleRegisterRow> changed)
    {
        Key = key;
        Name = name;
        this.value = value;
        this.register = register.ToString(System.Globalization.CultureInfo.CurrentCulture);
        IsSignal = signal;
        this.changed = changed;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public ModuleRegisterKey Key { get; }
    public string Name { get; }
    public bool IsCategory => Key is ModuleRegisterKey.PhotographyGroup or ModuleRegisterKey.RejectGroup
        or ModuleRegisterKey.ServiceGroup or ModuleRegisterKey.LineEquipmentGroup or ModuleRegisterKey.TrafficGroup;
    public string IndentedName => IsCategory ? Name : "\u00A0\u00A0\u00A0\u00A0" + Name;
    public bool IsSignal { get; }
    public decimal Minimum => Key == ModuleRegisterKey.PhotoPulse ? ModuleOptions.MinPhotoPulseMs : 0;
    public bool IsTestMode => Key == ModuleRegisterKey.TestMode;
    public bool IsBoolean => Key is ModuleRegisterKey.RejectEnabled or ModuleRegisterKey.SoundEnabled or ModuleRegisterKey.TestMode;
    public bool BooleanValue
    {
        get => value == "1";
        set => Value = value ? "1" : "0";
    }

    public string Value
    {
        get => value;
        set
        {
            if (IsCategory || IsSignal || this.value == value)
                return;
            this.value = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(BooleanValue));
            changed(this);
        }
    }

    public string Register
    {
        get => register;
        set
        {
            if (register == value)
                return;
            register = value;
            OnPropertyChanged();
            changed(this);
        }
    }

    public int RegisterValue(string parameter)
    {
        if (!int.TryParse(register, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.CurrentCulture, out int result) || result is < 0 or > ushort.MaxValue)
            throw new FormatException($"Введите адрес регистра от 0 до 65535: {parameter}.");
        return result;
    }

    public void SetSignalValue(string next)
    {
        if (value == next)
            return;
        value = next;
        OnPropertyChanged(nameof(Value));
    }

    private void OnPropertyChanged([CallerMemberName] string? property = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
}
