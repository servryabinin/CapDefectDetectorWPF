using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Threading;
using Inspection.Wpf.Settings;

namespace Inspection.Wpf.Logging;

internal sealed record LogDate(DateOnly Date)
{
    public override string ToString() => Date.ToString("dd.MM.yyyy", CultureInfo.CurrentCulture);
}

internal sealed record LogTypeChoice(string Value, string Label)
{
    public override string ToString() => Label;
}

internal sealed class LogWorkspace : INotifyPropertyChanged, IDisposable
{
    private readonly Dispatcher dispatcher = Application.Current.Dispatcher;
    private IReadOnlyList<SystemLogEntry> loadedEntries = [];
    private LogDate? selectedDate;
    private LogTypeChoice? selectedType;
    private static readonly LogTypeChoice AllTypes = new("", "Все события");

    public LogWorkspace()
    {
        foreach (var date in SystemLog.AvailableDates()) Dates.Add(new(date));
        foreach (var choice in EnumHelper.Values<SystemEventType>()) Types.Add(new(choice.Value.ToString(), choice.Label));
        TypeChoices = [AllTypes, .. Types];
        selectedType = AllTypes;
        selectedDate = Dates.FirstOrDefault(item => item.Date == DateOnly.FromDateTime(DateTime.Today)) ?? Dates.FirstOrDefault();
        if (selectedDate is not null) LoadDay(selectedDate.Date);
        SystemLog.EventWritten += OnEventWritten;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public ObservableCollection<LogDate> Dates { get; } = [];
    public ObservableCollection<LogTypeChoice> Types { get; } = [];
    public IReadOnlyList<LogTypeChoice> TypeChoices { get; }
    public ObservableCollection<SystemLogEntry> Events { get; } = [];
    public LogDate? SelectedDate
    {
        get => selectedDate;
        set
        {
            if (selectedDate == value) return;
            selectedDate = value;
            if (value is not null) LoadDay(value.Date);
            Changed(nameof(SelectedDate));
        }
    }
    public LogTypeChoice? SelectedType
    {
        get => selectedType;
        set { if (selectedType == value) return; selectedType = value; ApplyFilters(); Changed(nameof(SelectedType)); }
    }

    private void OnEventWritten(SystemLogEntry entry) => dispatcher.BeginInvoke(() =>
    {
        if (!Dates.Any(item => item.Date == DateOnly.FromDateTime(entry.Timestamp)))
        {
            var date = new LogDate(DateOnly.FromDateTime(entry.Timestamp));
            int position = Dates.TakeWhile(item => item.Date > date.Date).Count();
            Dates.Insert(position, date);
            Changed(nameof(Dates));
        }
        if (SelectedDate?.Date == DateOnly.FromDateTime(entry.Timestamp))
        {
            loadedEntries = [.. loadedEntries, entry];
            if (Matches(entry)) Events.Add(entry);
            Changed(nameof(VisibleCount));
            Changed(nameof(LoadedCount));
        }
    }, DispatcherPriority.Background);

    private void LoadDay(DateOnly date)
    {
        loadedEntries = SystemLog.ReadDay(date);
        ApplyFilters();
        Changed(nameof(LoadedCount));
    }

    private void ApplyFilters()
    {
        var filtered = loadedEntries.Where(Matches).ToArray();
        Events.Clear();
        foreach (var entry in filtered) Events.Add(entry);
        Changed(nameof(VisibleCount));
        Changed(nameof(LoadedCount));
    }

    private bool Matches(SystemLogEntry entry)
    {
        string? type = SelectedType?.Value;
        return string.IsNullOrEmpty(type) || entry.Type.ToString() == type;
    }

    public int LoadedCount => loadedEntries.Count;
    public int VisibleCount => Events.Count;
    private void Changed(string property) => PropertyChanged?.Invoke(this, new(property));
    public void Dispose() => SystemLog.EventWritten -= OnEventWritten;
}
