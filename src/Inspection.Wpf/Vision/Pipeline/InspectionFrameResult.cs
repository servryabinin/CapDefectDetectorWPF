using Inspection.Wpf.Archive;
using Inspection.Camera;

namespace Inspection.Wpf.Vision;

internal sealed record InspectionFrameResult(long Sequence, byte[] Bgr24, int Width, int Height,
    ImageCategory Category, IReadOnlyList<DefectType> Defects, PixelLease? Storage);
