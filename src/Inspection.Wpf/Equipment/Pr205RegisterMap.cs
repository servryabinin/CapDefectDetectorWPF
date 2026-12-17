namespace Inspection.Wpf.Equipment;

internal sealed record Pr205RegisterMap(
    int ConnectTestRegister = 16403,
    int BreakingTimeRegister = 16466,
    int CameraOffsetRegister = 16402,
    int BreakerOffsetRegister = 16404,
    int BreakerAllowRegister = 16401,
    int SoundSignalAllowRegister = 16408,
    int StartRecognizeProcessingRegister = 16400,
    int IsApplicationActiveRegister = 16406,
    int QualitySignalRegister = 16465,
    int CameraToleranceRegister = 16409,
    int BreakerToleranceRegister = 16464,
    int SensorStatusRegister = 16414,
    int EncoderStatusRegister = 16415,
    int RedLightRegister = 16410,
    int OrangeLightRegister = 16411,
    int GreenLightRegister = 16412,
    int BuzzerRegister = 16413,
    int CaptureActiveRegister = 16700,
    int TrackingStatusRegister = 16702,
    int TestModeRegister = 16714);
