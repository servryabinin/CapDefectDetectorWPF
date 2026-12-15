using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Inspection.Wpf.Vision;

namespace Inspection.Wpf.Reports;

internal sealed record DailyReport(DateTimeOffset StartedAt, long Total, long Good, long Bad,
    Dictionary<DefectType, long> Defects);

internal sealed class DailyReportStore : IAsyncDisposable
{
    private readonly string folder;
    private readonly object gate = new();
    private readonly Dictionary<DateOnly, DailyReport> reports = [];
    private readonly CancellationTokenSource stop = new();
    private readonly Task writer;
    private long revision;
    private readonly HashSet<DateOnly> dirtyDates = [];
    public long Revision { get { lock (gate) return revision; } }

    public DailyReportStore(string folder)
    {
        this.folder = folder;
        try
        {
            Directory.CreateDirectory(folder);
            foreach (string file in Directory.EnumerateFiles(folder, "*.json"))
            {
                try
                {
                    if (!DateOnly.TryParseExact(Path.GetFileNameWithoutExtension(file), "yyyy-MM-dd",
                            out var date))
                        continue;
                    var report = JsonSerializer.Deserialize<DailyReport>(File.ReadAllText(file));
                    if (report is not null)
                        reports[date] = report;
                }
                catch (Exception ex) { Trace.TraceError("Не удалось прочитать отчёт {0}: {1}", file, ex); }
            }
        }
        catch (Exception ex) { Trace.TraceError("Не удалось открыть папку отчётов: {0}", ex); }
        writer = WriteLoopAsync();
    }

    public void Record(DateTimeOffset time, IReadOnlyCollection<DefectType> defects)
    {
        var date = DateOnly.FromDateTime(time.LocalDateTime);
        lock (gate)
        {
            if (!reports.TryGetValue(date, out var report))
                report = new(time, 0, 0, 0, []);
            var counts = new Dictionary<DefectType, long>(report.Defects);
            foreach (var defect in defects.Distinct())
                counts[defect] = counts.GetValueOrDefault(defect) + 1;
            reports[date] = report with
            {
                Total = report.Total + 1,
                Good = report.Good + (defects.Count == 0 ? 1 : 0),
                Bad = report.Bad + (defects.Count == 0 ? 0 : 1),
                Defects = counts
            };
            dirtyDates.Add(date);
            revision++;
        }
    }

    public IReadOnlyDictionary<DateOnly, DailyReport> Snapshot()
    {
        lock (gate)
            return new Dictionary<DateOnly, DailyReport>(reports);
    }

    private async Task WriteLoopAsync()
    {
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), stop.Token).ConfigureAwait(false);
                await FlushAsync().ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        await FlushAsync().ConfigureAwait(false);
    }

    private async Task FlushAsync()
    {
        Dictionary<DateOnly, DailyReport> snapshot;
        lock (gate)
        {
            if (dirtyDates.Count == 0)
                return;
            snapshot = dirtyDates.ToDictionary(date => date, date => reports[date]);
        }
        try
        {
            Directory.CreateDirectory(folder);
            foreach (var (date, report) in snapshot)
            {
                string path = Path.Combine(folder, $"{date:yyyy-MM-dd}.json");
                string temporary = path + ".tmp";
                await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(report)).ConfigureAwait(false);
                File.Move(temporary, path, overwrite: true);
            }
            lock (gate)
                foreach (var (date, report) in snapshot)
                    if (ReferenceEquals(reports[date], report))
                        dirtyDates.Remove(date);
        }
        catch (Exception ex) { Trace.TraceError("Не удалось сохранить дневной отчёт: {0}", ex); }
    }

    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        await writer.ConfigureAwait(false);
        stop.Dispose();
    }
}
