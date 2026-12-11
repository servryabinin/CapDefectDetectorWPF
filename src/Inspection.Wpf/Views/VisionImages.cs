using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OpenCvSharp;

namespace Inspection.Wpf;

internal static class VisionImages
{
    public static Mat Read(BitmapSource source)
    {
        var converted = new FormatConvertedBitmap(source, PixelFormats.Bgr24, null, 0);
        int stride = checked(converted.PixelWidth * 3);
        byte[] pixels = new byte[checked(stride * converted.PixelHeight)];
        converted.CopyPixels(pixels, stride, 0);
        var mat = new Mat(converted.PixelHeight, converted.PixelWidth, MatType.CV_8UC3);
        Marshal.Copy(pixels, 0, mat.Data, pixels.Length);
        return mat;
    }

    public static BitmapSource Write(Mat image)
    {
        if (image.Empty())
            throw new InvalidOperationException("Не удалось получить изображение этапа обработки.");
        int stride = checked((int)image.Step());
        var bitmap = BitmapSource.Create(image.Width, image.Height, 96, 96,
            image.Channels() == 1 ? PixelFormats.Gray8 : PixelFormats.Bgr24, null,
            image.Data, checked(stride * image.Height), stride);
        bitmap.Freeze();
        return bitmap;
    }

    public static BitmapSource Frozen(BitmapSource image)
    {
        if (image.IsFrozen)
            return image;
        var snapshot = image.CloneCurrentValue();
        snapshot.Freeze();
        return snapshot;
    }
}
