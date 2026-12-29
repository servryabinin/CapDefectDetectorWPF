namespace Inspection.Camera;

public sealed record CameraInfo(string Vendor, string Model, string SerialNumber, string Transport, string Address, bool? Available = null);
public sealed record CameraOptions(string TriggerSource, int? Width, int? Height, float? ExposureMicroseconds, long? Saturation = null);
public sealed record CameraParameterInfo(string Name, string DisplayName, string Type, string Value, string Access,
    string[] EnumValues, double Minimum, double Maximum, double Increment, int Depth = 0);
public sealed record CameraParameterApplyFailure(string Name, string DisplayName, string? CurrentValue, string Error);
public sealed record FrameInfo(ulong Number, int Width, int Height, string PixelFormat,
    ulong DeviceTimestamp, long HostTimestamp, uint TriggerIndex, uint LostPackets)
{
    // Legacy GigE block IDs wrap from 65535 to 1. Extended counters can include zero.
    internal static bool IsNext(ulong previous, ulong current) =>
        current == unchecked(previous + 1) || previous == ushort.MaxValue && current == 1
        || previous == uint.MaxValue && current == 0;
}
public sealed record CameraFrame(FrameInfo Info, ReadOnlyMemory<byte> Pixels, byte[]? PreviewBgr24)
{
    // Same monotonic clock as the analysis activation boundary, independent of the camera clock.
    public long ReceivedAt { get; init; } = System.Diagnostics.Stopwatch.GetTimestamp();
    public bool Triggered { get; init; }
    internal PixelLease? Storage { get; init; }
    internal TimeSpan? PauseAtReceive { get; init; }
    internal CameraFrame Snapshot() => Storage is null ? this :
        this with { Storage = null, Pixels = Pixels.ToArray(), PreviewBgr24 = PreviewBgr24?.ToArray() };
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

// Only CameraSession consumes this borrowed stream. Public ICamera.Grab stays owned.
internal interface IPooledCapture
{
    CameraFrame? GrabPooled(uint timeoutMs);
}

// Called only by the grab worker after a complete empty read during the K7 pause.
// null: another frame is pending. Zero: no device clock available.
internal interface IPreviewBoundary
{
    ulong? ReadPreviewBoundary();
}

public interface ICameraProvider
{
    IReadOnlyList<CameraInfo> Discover();
    ICamera Open(CameraInfo camera);
}

internal sealed class CameraRestoreException(string message, Exception innerException) : System.IO.IOException(message, innerException);
