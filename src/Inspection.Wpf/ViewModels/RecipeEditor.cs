using System.Windows.Media.Imaging;
using Inspection.Wpf.Vision;
using Inspection.Wpf.Settings;
using Inspection.Wpf.Studio;

namespace Inspection.Wpf.ViewModels;

internal sealed class RecipeEditor(CapRecipe current, RecipeAlgorithm algorithm,
    BitmapSource? input, Func<Task<BitmapSource>> captureImage) : StudioEditor(input, captureImage)
{
    // DarkContourSettings — неизменяемая запись. Изменения не затрагивают исходный рецепт.
    public CapRecipe Draft { get; private set; } = current with { Algorithm = algorithm };
    public override string Title => $"Контур крышки — {EnumHelper.Description(Draft.Algorithm)}";
    public override string Heading => "Контур крышки";
    public override string InputTitle => "Кадр из рецепта";

    public override StudioStep[] CreateSteps(Action changed)
    {
        var parameters = new RecipeParameters(Draft, changed);
        bool dark = Draft.Algorithm == RecipeAlgorithm.Dark;
        var fields = dark ? parameters.Dark : parameters.Color;
        string[] titles = dark
            ? ["Исходное изображение", "Сглаживание", "Светлая вставка", "Обод крышки",
               "Отверстия ленты", "Пластик и блики", "Бинарная маска", "Контур крышки"]
            : ["Исходное изображение", "Насыщенность", "Коррекция цвета", "Сглаживание",
               "Бинаризация", "Дилатация", "Эрозия и сглаживание", "Контур крышки"];
        return titles.Select((title, i) => new StudioStep(title, fields.Where(x => x.Stage == i + 1).ToArray(),
            !dark && i == 0 ? "ColorSelection" : "StageParameter", (dark, i + 1) switch
            {
                (true, 8) => "Адаптивный контур используется для облоя. Остальные проверки сохраняют прежнюю геометрию.",
                (false, 5) => "Порог рассчитывается автоматически",
                _ => null
            })).ToArray();
    }

    public override void Validate() => InspectionProcessor.Validate(Draft);

    public override Func<FramePreview> PreparePreview(BitmapSource frame)
    {
        var snapshot = Draft with { };
        return () => FramePreview.Run(frame, snapshot);
    }

    public override void Reset()
    {
        Draft = algorithm == RecipeAlgorithm.Dark
            ? Draft with { Dark = new() }
            : new CapRecipe { Name = Draft.Name, Dark = Draft.Dark };
    }

    public CapRecipe Accept(RecipeAlgorithm selected) => Draft with { Algorithm = selected };
}
