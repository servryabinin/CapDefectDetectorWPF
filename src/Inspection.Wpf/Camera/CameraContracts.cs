namespace Inspection.Camera;

public sealed record CameraInfo(string Vendor, string Model, string SerialNumber, string Transport, string Address, bool? Available = null);
public sealed record CameraOptions(string TriggerSource, int? Width, int? Height, float? ExposureMicroseconds, long? Saturation = null);
public sealed record CameraParameterInfo(string Name, string DisplayName, string Type, string Value, string Access,
    string[] EnumValues, double Minimum, double Maximum, double Increment, int Depth = 0);
public sealed record CameraParameterApplyFailure(string Name, string DisplayName, string? CurrentValue, string Error);
public sealed record FrameInfo(ulong Number, int Width, int Height, string PixelFormat,
    ulong DeviceTimestamp, long HostTimestamp, uint TriggerIndex, uint LostPackets);
public sealed record CameraFrame(FrameInfo Info, ReadOnlyMemory<byte> Pixels, byte[]? PreviewBgr24)
{
    // Same monotonic clock as the analysis activation boundary, independent of the camera clock.
    public long ReceivedAt { get; init; } = System.Diagnostics.Stopwatch.GetTimestamp();
    public bool Triggered { get; init; }
}

public interface ICamera : IDisposable
{
    CameraInfo Info { get; }
    bool IsConnected { get; }
    IReadOnlyList<CameraParameterInfo> ReadParameters();
    void SetParameter(string name, string value);
    string SaveUserSet();
    void Configure(CameraOptions options);
    void Start();
    CameraFrame? Grab(bool includePreview);
    CameraFrame CaptureSingle();
    void Stop();
}

public interface ICameraProvider
{
    IReadOnlyList<CameraInfo> Discover();
    ICamera Open(CameraInfo camera);
}

internal sealed class CameraRestoreException(string message, Exception innerException) : System.IO.IOException(message, innerException);
