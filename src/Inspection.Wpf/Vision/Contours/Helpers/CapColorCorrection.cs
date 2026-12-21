using OpenCvSharp;

namespace Inspection.Wpf.Vision.Contours.Helpers;

/// <summary>Коррекция фона для поиска цветных и бесцветных крышек и для детектора недолива.</summary>
internal static class CapColorCorrection
{
    private const byte GreenThreshold = 40;

    public static Mat Apply(Mat image, byte threshold, CapType type, CapContrast contrast)
    {
        var result = image.Clone();
        try
        {
            ApplyInPlace(result, threshold, type, contrast);
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    private static void ApplyInPlace(Mat img, byte threshold, CapType capType, CapContrast contrast)
    {
        if (img.Empty() || img.Type() != MatType.CV_8UC3)
            throw new ArgumentException("Ожидается 3-канальное 8-битное изображение.");
        if (threshold == 0)
            throw new ArgumentOutOfRangeException(nameof(threshold), "Порог коррекции должен быть больше нуля.");

        bool isColored = capType == CapType.Colored;
        bool lowContrast = isColored && contrast == CapContrast.Low;
        bool highContrast = isColored && contrast == CapContrast.High;

        int total = img.Rows * img.Cols * 3;

        unsafe
        {
            byte* data = (byte*)img.DataPointer;

            // Для сильного контраста вместо выбеливания измеряем разность каналов.
            if (!highContrast)
            {
                for (int i = 0; i < total; i++)
                {
                    int val = (255 * data[i]) / threshold;
                    if (val > 255) val = 255;
                    data[i] = (byte)val;
                }
            }
            else
            {
                for (int i = 0; i < total; i += 3)
                {
                    data[i + 1] = (byte)Math.Abs(
                        data[i + 1] - ((data[i] + data[i + 2]) >> 1)
                    );
                }
            }

            if (!isColored) return;
            for (int i = 0; i < total; i += 3)
            {
                if (highContrast)
                    data[i] = data[i + 1] < GreenThreshold ? (byte)0 : (byte)255;
                else if (lowContrast)
                    data[i] = (byte)((3 * data[i + 2] + data[i + 1]) >> 2);
                else
                    data[i] = (byte)Math.Abs(data[i] - ((data[i + 1] + data[i + 2]) >> 1));
            }
        }
    }
}
