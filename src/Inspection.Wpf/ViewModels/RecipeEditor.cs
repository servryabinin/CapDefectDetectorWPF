using System.Windows.Media.Imaging;
using Inspection.Wpf.Vision;

namespace Inspection.Wpf.ViewModels;

internal sealed class RecipeEditor(CapRecipe current, RecipeAlgorithm algorithm,
    BitmapSource? input, Func<Task<BitmapSource>> captureImage)
{
    // DarkContourSettings — неизменяемая запись. Изменения не затрагивают исходный рецепт.
    public CapRecipe Draft { get; private set; } = current with { Algorithm = algorithm };
    public BitmapSource? Input { get; set; } = input;
    public Task<BitmapSource> CaptureAsync() => captureImage();

    public void Reset()
    {
        Draft = algorithm == RecipeAlgorithm.Dark
            ? Draft with { Dark = new() }
            : new CapRecipe { Name = Draft.Name, Dark = Draft.Dark };
    }

    public CapRecipe Accept(RecipeAlgorithm selected) => Draft with { Algorithm = selected };
}
