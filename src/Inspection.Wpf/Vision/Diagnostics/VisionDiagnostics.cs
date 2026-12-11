using System.Diagnostics;

namespace Inspection.Wpf.Vision;

internal static class VisionDiagnostics
{
    public static void Log(Exception exception, string context) =>
        Trace.TraceError("{0}: {1}", context, exception);
}
