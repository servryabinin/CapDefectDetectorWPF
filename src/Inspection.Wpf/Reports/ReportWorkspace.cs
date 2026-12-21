using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Windows.Media;
using System.Windows.Threading;
using Inspection.Wpf.ViewModels;
using Inspection.Wpf.Vision;
using Inspection.Wpf.Settings;

namespace Inspection.Wpf.Reports;

internal sealed record ReportDate(DateOnly Date)
{
    public override string ToString() => Date.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);
}

internal sealed record ReportSummary(string StartedAt, long Total, long Good, long Bad, double GoodPercent, double BadPercent);
internal sealed record ReportDefectRow(string Name, long Count, double Percent, Brush Color);

internal sealed class ReportWorkspace : INotifyPropertyChanged, IDisposable
{
    private readonly DailyReportStore store;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private ReportDate? selectedDate;
    private ReportSummary? summary;
    private IReadOnlyList<ReportDefectRow> defects = [];
    private long revision = -1;
    private static readonly Brush[] Colors =
    [
        MakeBrush("#2878B5"), MakeBrush("#F28E2B"), MakeBrush("#2CA02C"),
        MakeBrush("#D62728"), MakeBrush("#9467BD"), MakeBrush("#526171")
    ];

    public ReportWorkspace(DailyReportStore store)
    {
        this.store = store;
        timer.Tick += (_, _) => Refresh();
        Refresh();
        timer.Start();
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public ObservableCollection<ReportDate> Dates { get; } = [];
    public ReportDate? SelectedDate
    {
        get => selectedDate;
        set
        {
            if (selectedDate == value) return;
            selectedDate = value;
            Changed(nameof(SelectedDate));
            UpdateReport(store.Snapshot());
        }
    }
    public ReportSummary? Summary => summary;
    public IReadOnlyList<ReportSummary> SummaryRows => summary is null ? [] : [summary];
    public IReadOnlyList<ReportDefectRow> Defects => defects;
    public string EmptyMessage => Summary is null ? "За выбранную дату нет данных." : "";
    public string ChartNote => "Доли на диаграмме рассчитаны по числу обнаруженных дефектов. На одной крышке может быть несколько дефектов.";

    private void Refresh()
    {
        long current = store.Revision;
        if (current == revision) return;
        revision = current;
        var snapshot = store.Snapshot();
        foreach (var date in snapshot.Keys.OrderDescending())
            if (!Dates.Any(item => item.Date == date))
                Dates.Insert(Dates.TakeWhile(item => item.Date > date).Count(), new(date));
        if (SelectedDate is null && Dates.Count > 0)
            SelectedDate = Dates[0];
        UpdateReport(snapshot);
    }

    private void UpdateReport(IReadOnlyDictionary<DateOnly, DailyReport> snapshot)
    {
        if (selectedDate is { } date && snapshot.TryGetValue(date.Date, out var report))
        {
            summary = new(report.StartedAt.ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss", CultureInfo.CurrentCulture),
                report.Total, report.Good, report.Bad,
                report.Total == 0 ? 0 : 100.0 * report.Good / report.Total,
                report.Total == 0 ? 0 : 100.0 * report.Bad / report.Total);
            defects = Enum.GetValues<DefectType>().Select((type, index) =>
            {
                long count = report.Defects.GetValueOrDefault(type);
                return new ReportDefectRow(EnumHelper.Description(type), count,
                    report.Bad == 0 ? 0 : 100.0 * count / report.Bad, Colors[index % Colors.Length]);
            }).ToArray();
        }
        else
        {
            summary = null;
            defects = [];
        }
        Changed(nameof(Summary));
        Changed(nameof(SummaryRows));
        Changed(nameof(Defects));
        Changed(nameof(EmptyMessage));
    }

    private static Brush MakeBrush(string color)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        brush.Freeze();
        return brush;
    }

    private void Changed(string name) => PropertyChanged?.Invoke(this, new(name));
    public void Dispose() => timer.Stop();
}
