using OpenCvSharp;

namespace Inspection.Wpf.Vision;

// A preview image belongs to one named step, independently of its localized title.
internal enum DetectorStage
{
    Original,
    CapContour,
    Ovality,
    Region,
    AdaptiveThreshold,
    Morphology,
    Inclusions,
    WhiteMask,
    PaintRegion,
    PaintContours,
    FlashRim,
    FlashBand,
    Silhouette,
    FlashRegion,
    FlashContours,
    ColorCorrection,
    CrownMask,
    Stripe,
    Signal,
    Result
}

internal delegate void DetectorPreview(DetectorStage stage, Mat image, string caption);
