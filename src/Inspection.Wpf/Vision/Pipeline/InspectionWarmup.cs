using OpenCvSharp;

namespace Inspection.Wpf.Vision;

/// <summary>Первый вызов OpenCV, поиска контура и детекторов до приёма кадров линии.</summary>
internal static class InspectionWarmup
{
    public static void Run(Action<DefectType, TimeSpan>? detectorTiming = null)
    {
        var detectors = Enum.GetValues<DefectType>().Where(t => t != DefectType.ContourNotFound).ToArray();
        var settings = new DefectSettings();
        // Локальный кадр BGR в том же формате, что и у InspectionRun.
        // Радиусы вставки и обода близки к 18 % и 30 % стороны кадра.
        const int size = 320;
        using var image = new Mat(size, size, MatType.CV_8UC3);
        var center = new Point(size / 2, size / 2);
        image.SetTo(Scalar.All(26));
        // Два отверстия ленты нужны для сортировки и отбора кандидатов.
        Cv2.Circle(image, new Point(center.X, 39), 14, Scalar.Black, -1);
        Cv2.Circle(image, new Point(center.X, size - 39), 14, Scalar.Black, -1);
        Cv2.Circle(image, center, 96, Scalar.All(90), -1);
        Cv2.Circle(image, center, 93, Scalar.All(5), -1);
        Cv2.Circle(image, center, 58, Scalar.All(165), -1);
        // Выступ за ободом и точка на вставке задействуют поиск дефектов.
        Cv2.Rectangle(image, new Rect(250, 150, 25, 20), Scalar.All(5), -1);
        Cv2.Circle(image, center, 6, Scalar.Black, -1);

        Inspect(new CapRecipe { CapType = CapType.Dark });
        Inspect(new CapRecipe { CapType = CapType.Dark, Dark = new(Adaptive: true) });

        image.SetTo(Scalar.All(26));
        Cv2.Circle(image, center, 96, Scalar.All(190), -1);
        Inspect(new CapRecipe { CapType = CapType.Colorless });

        Cv2.Circle(image, center, 96, new Scalar(25, 180, 55), -1);
        Inspect(new CapRecipe { CapType = CapType.Colored, Contrast = CapContrast.High });
        Inspect(new CapRecipe { CapType = CapType.Colored, Contrast = CapContrast.Low });

        // Вызываем только обработчик изображения. У него нет очереди кадров,
        // архива, счётчиков линии или соединения с контроллером.
        void Inspect(CapRecipe recipe) =>
            InspectionProcessor.Inspect(image, recipe, settings, detectors, static _ => { }, detectorTiming: detectorTiming);
    }
}
