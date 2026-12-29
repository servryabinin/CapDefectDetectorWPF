using System.Diagnostics;

namespace Inspection.Wpf.Logging;

// One lightweight sampler per active capture. Does not collect, suspend the
// application, or hold the lock used by camera/Modbus commands.
internal static class RuntimeDiagnostics
{
    private const double MiB = 1024 * 1024;
    private const string Source = "Диагностика · ПК";

    public static async Task MonitorAsync(CancellationToken token)
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            var previousPause = GC.GetTotalPauseDuration();
            long previousTime = Stopwatch.GetTimestamp();
            long allocated = GC.GetTotalAllocatedBytes();
            var cpu = process.TotalProcessorTime;
            long nextReport = 0;
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                long now = Stopwatch.GetTimestamp();
                var pause = GC.GetTotalPauseDuration();
                double seconds = Stopwatch.GetElapsedTime(previousTime, now).TotalSeconds;
                double paused = (pause - previousPause).TotalMilliseconds;
                long bytes = GC.GetTotalAllocatedBytes();
                process.Refresh();
                var cpuNow = process.TotalProcessorTime;
                bool slow = paused >= 50 || seconds >= 1.5;
                if (slow || now >= nextReport)
                {
                    var gc = GC.GetGCMemoryInfo();
                    string message = $"За {seconds:F2} с сумма пауз GC {paused:F1} мс, "
                        + $"последняя сборка №{gc.Index}, поколение {gc.Generation}, паузы {LastPauses(gc)} мс. "
                        + $"Сборок GC 0/1/2 — {GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)}. "
                        + $"Управляемая память {GC.GetTotalMemory(false) / MiB:F1} МиБ, выделено за интервал {(bytes - allocated) / MiB:F1} МиБ, "
                        + $"рабочий набор {process.WorkingSet64 / MiB:F1} МиБ, частная память {process.PrivateMemorySize64 / MiB:F1} МиБ, "
                        + $"CPU процесса {100 * (cpuNow - cpu).TotalSeconds / (seconds * Environment.ProcessorCount):F1} %.";
                    SystemLog.Sample(Source, message, slow);
                    nextReport = now + 60 * Stopwatch.Frequency;
                }
                previousPause = pause;
                previousTime = now;
                allocated = bytes;
                cpu = cpuNow;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { SystemLog.Warning(Source, $"Сбор статистики остановлен. {ex.Message}"); }
    }

    private static string LastPauses(GCMemoryInfo info) =>
        string.Join(" / ", info.PauseDurations.ToArray().Select(t => t.TotalMilliseconds.ToString("F1")));
}
