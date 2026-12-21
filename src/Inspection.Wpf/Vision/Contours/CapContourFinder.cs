using Inspection.Wpf.Vision.Contours.Helpers;
using OpenCvSharp;

namespace Inspection.Wpf.Vision.Contours;

/// <summary>Выбирает алгоритм по рецепту и возвращает внешний контур и бинарную маску крышки.</summary>
internal abstract class CapContourFinder
{
    public static CapContourFinder Create(CapRecipe recipe) => recipe.Algorithm switch
    {
        RecipeAlgorithm.Color => new ColorOrColorlessCapContourFinder(recipe),
        RecipeAlgorithm.Dark => new BlackCapContourFinder(recipe.Dark),
        _ => throw new ArgumentOutOfRangeException(nameof(recipe), recipe.Algorithm, "Неизвестный алгоритм поиска контура.")
    };

    public CapContourResult? Find(Mat image) => image.Empty() ? null : FindCore(image);

    protected abstract CapContourResult? FindCore(Mat image);
}
