using System.Runtime.InteropServices;
using OpenCvSharp;

namespace Inspection.Wpf.Vision.Contours.Helpers;

internal sealed class GraySamples(Mat g)
{
    public readonly int W = g.Width, H = g.Height;
    public readonly byte[] Data = Flatten(g);
    private static byte[] Flatten(Mat g)
    {
        byte[] data = new byte[g.Width * g.Height];
        Marshal.Copy(g.Data, data, 0, data.Length);
        return data;
    }
    public bool Inside(Point p) => (uint)p.X < W && (uint)p.Y < H;
    public int At(Point p) => Data[p.Y * W + p.X];
}
