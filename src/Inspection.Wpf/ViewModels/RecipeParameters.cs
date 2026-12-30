using System.ComponentModel;
using System.Globalization;
using Inspection.Wpf.Controls;
using Inspection.Wpf.Settings;
using Inspection.Wpf.Vision;

namespace Inspection.Wpf.ViewModels;

// Таблица рецепта и карточки этапов используют одни и те же поля и ограничения.
internal sealed class RecipeParameters
{
    public RecipeChoice Algorithm { get; }
    public IReadOnlyList<RecipeField> Color { get; }
    public IReadOnlyList<RecipeField> Dark { get; }

    public RecipeParameters(CapRecipe recipe, Action edited)
    {
        void Changed()
        {
            foreach (var field in Color!.Concat(Dark!))
                field.RefreshEnabled();
            edited();
        }

        bool ColorEnabled() => recipe.Algorithm == RecipeAlgorithm.Color;
        bool DarkEnabled() => recipe.Algorithm == RecipeAlgorithm.Dark;
        bool AdaptiveEnabled() => DarkEnabled() && recipe.Dark.Adaptive;
        bool Colored() => recipe.ColorType == CapType.Colored;
        RecipeChoice Size(string label, int stage, IEnumerable<int> values, Func<int> get, Action<int> set) =>
            new(label, stage, ColorEnabled, values.Select(n => new RecipeOption(n, n.ToString())).ToArray(),
                () => get(), v => { set((int)v); edited(); });

        Algorithm = new RecipeChoice("Тип крышки", 0, () => true,
            EnumHelper.Values<RecipeAlgorithm>().Select(x => new RecipeOption(x.Value, x.Label)).ToArray(),
            () => recipe.Algorithm, v => { recipe.Algorithm = (RecipeAlgorithm)v; Changed(); });
        Color =
        [
            new RecipeChoice("Тип крышки бесцветная/цветная", 1, ColorEnabled,
                [new(CapType.Colorless, "Крышка бесцветная"), new(CapType.Colored, "Крышка цветная")],
                () => recipe.ColorType, v => { recipe.ColorType = (CapType)v; Changed(); }),
            new RecipeChoice("Контрастность крышки", 1, () => ColorEnabled() && Colored(),
                EnumHelper.Values<CapContrast>().Select(x => new RecipeOption(x.Value, x.Label)).ToArray(),
                () => recipe.Contrast, v => { recipe.Contrast = (CapContrast)v; Changed(); }),
            new RecipeNumber("Насыщенность камеры", 2, ColorEnabled, 0, 255, 1,
                () => recipe.CameraSaturation, v => recipe.CameraSaturation = (int)v, edited),
            new RecipeNumber("Порог цвета крышки", 3, () => ColorEnabled() && (!Colored() || recipe.Contrast != CapContrast.High),
                1, 255, 1, () => recipe.CapsColor, v => recipe.CapsColor = (byte)v, edited),
            Size("Размер окна фильтра", 4, Enumerable.Range(0, 16).Select(n => 2 * n + 1), () => recipe.Window, v => recipe.Window = v),
            Size("Размер дилатации", 6, Enumerable.Range(1, 15), () => recipe.MorphSize, v => recipe.MorphSize = v),
            Size("Размер эрозии", 7, Enumerable.Range(1, 15), () => recipe.MorphSize2, v => recipe.MorphSize2 = v),
            new RecipeNumber("Коррекция контура", 8, ColorEnabled, .5m, 2, .05m,
                () => recipe.ContourCorrectionColor, v => recipe.ContourCorrectionColor = (float)v, edited)
        ];

        RecipeNumber Number(string label, int stage, decimal min, decimal max, decimal step,
            Func<DarkContourSettings, double> read, Func<DarkContourSettings, double, DarkContourSettings> set,
            string hint, Func<bool>? enabled = null) =>
            new(label, stage, enabled ?? DarkEnabled, min, max, step, () => read(recipe.Dark),
                v => recipe.Dark = set(recipe.Dark, v), edited, hint);
        Dark =
        [
            new RecipeFlag("Адаптивный контур", 1, DarkEnabled, () => recipe.Dark.Adaptive,
                v => { recipe.Dark = recipe.Dark with { Adaptive = v }; Changed(); },
                "Оценивать границу по текущему кадру для просмотра и поиска облоя. Другие детекторы сохранят прежнюю геометрию."),
            Number("Яркость разметки, ×", 1, 1, 5, .1m, s => s.Gain, (s,v) => s with { Gain = v },
                "Яркость подложки при просмотре. На поиск контура не влияет."),
            Number("Радиус ядра, пикс.", 2, 0, 10, 1, s => s.BlurRadius, (s,v) => s with { BlurRadius = (int)v },
                "Размер ядра Гаусса равен удвоенному радиусу плюс 1. При нуле фильтр отключён."),
            Number("Сигма", 2, .1m, 10, .1m, s => s.Sigma, (s,v) => s with { Sigma = v },
                "Стандартное отклонение фильтра Гаусса."),
            Number("Радиус вставки, %", 3, 10, 23, .5m, s => s.InsertPercent, (s,v) => s with { InsertPercent = v },
                "Ожидаемый радиус светлой вставки в процентах от меньшей стороны кадра."),
            Number("Сдвиг порогов", 3, -21, 150, 1, s => s.InsertBias, (s,v) => s with { InsertBias = (int)v },
                "Поправка для всех уровней поиска светлой вставки."),
            Number("Отношение радиусов", 4, 1.25m, 2.1m, .01m, s => s.RimRatio, (s,v) => s with { RimRatio = v },
                "Отношение радиуса наружного обода к радиусу вставки."),
            Number("Мин. контраст", 4, 1, 120, 1, s => s.MinRise, (s,v) => s with { MinRise = (int)v },
                "Минимальный перепад на границе обода."),
            Number("Мин. доля обода, %", 4, 1, 100, 1, s => s.MinSupportPercent, (s,v) => s with { MinSupportPercent = (int)v },
                "Какая часть обода должна подтверждаться границами на снимке после удаления выбросов.", AdaptiveEnabled),
            new RecipeFlag("Исключать отверстия", 5, DarkEnabled, () => recipe.Dark.ExcludeHoles,
                v => { recipe.Dark = recipe.Dark with { ExcludeHoles = v }; Changed(); }),
            Number("Радиус отверстия, %", 5, 5, 25, .1m, s => s.HolePercent, (s,v) => s with { HolePercent = v },
                "Радиус отверстия ленты в процентах от радиуса обода.", () => DarkEnabled() && recipe.Dark.ExcludeHoles),
            Number("Поправка порога", 6, -25, 30, 1, s => s.ThresholdBias, (s,v) => s with { ThresholdBias = (int)v },
                "Положительная поправка расширяет область пластика."),
            Number("Контраст бликов", 6, 0, 200, 1, s => s.GlintContrast, (s,v) => s with { GlintContrast = (int)v },
                "Минимальное превышение яркости блика над фоном. На тёмном ободе в адаптивном режиме фон оценивается по ленте."),
            Number("Замыкание, %", 7, 0, 15, .1m, s => s.ClosePercent, (s,v) => s with { ClosePercent = v },
                "Радиус замыкания в процентах от радиуса обода. Соединяет соседние участки."),
            Number("Открытие, %", 7, 0, 10, .1m, s => s.OpenPercent, (s,v) => s with { OpenPercent = v },
                "Радиус открытия в процентах от радиуса обода. Удаляет мелкие участки."),
            Number("Радиус медианы, пикс.", 7, 0, 10, 1, s => s.MedianRadius, (s,v) => s with { MedianRadius = (int)v },
                "Финальное сглаживание маски. При радиусе 2 окно равно 5 × 5. Ноль отключает фильтр.", AdaptiveEnabled)
        ];
    }
}

internal abstract class RecipeField(string name, int stage, Func<bool> enabled, string? hint = null) : INotifyPropertyChanged
{
    public string Name => name;
    public string Hint => hint ?? name;
    public int Stage => stage;
    public bool Enabled => enabled();
    public event PropertyChangedEventHandler? PropertyChanged;
    public void RefreshEnabled() => PropertyChanged?.Invoke(this, new(nameof(Enabled)));
}

internal sealed record RecipeOption(object Value, string Label)
{
    public string ShortLabel => Label.Split(" (")[0];
}

internal sealed class RecipeChoice(string name, int stage, Func<bool> enabled, RecipeOption[] choices,
    Func<object> read, Action<object> write) : RecipeField(name, stage, enabled)
{
    public RecipeOption[] Choices => choices;
    public object Selected
    {
        get => read();
        set
        {
            if (value != null && !Equals(value, read()) && choices.Any(x => Equals(x.Value, value)))
                write(value);
        }
    }
}

internal sealed class RecipeFlag(string name, int stage, Func<bool> enabled, Func<bool> read, Action<bool> write, string? hint = null)
    : RecipeField(name, stage, enabled, hint)
{
    public bool Checked
    {
        get => read();
        set { if (read() != value) write(value); }
    }
}

internal sealed class RecipeNumber(string name, int stage, Func<bool> enabled, decimal min, decimal max, decimal step,
    Func<double> read, Action<double> write, Action changed, string? hint = null) : RecipeField(name, stage, enabled, hint)
{
    public decimal Minimum => min;
    public decimal Maximum => max;
    public decimal Increment => step;
    public string Text
    {
        get => ((decimal)read()).ToString("0.######", CultureInfo.CurrentCulture);
        set
        {
            if (!NumericInput.TryReadDecimal(value, out var n) || n < min || n > max || (step == 1 && n != decimal.Truncate(n)))
                throw new FormatException($"Введите {(step == 1 ? "целое число" : "число")} от {min} до {max}.");
            double before = read();
            if ((decimal)before == n) return;
            write((double)n);
            // Коррекция контура хранится во float. Повторная валидация текста
            // "1,15" не должна запускать ещё один пересчёт из-за округления.
            if (read() != before) changed();
        }
    }
}
