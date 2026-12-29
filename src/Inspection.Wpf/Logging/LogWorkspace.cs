using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Globalization;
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
    private readonly DispatcherTimer timer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
    private readonly Stack<long> pages = new();
    private CancellationTokenSource? loading;
    private long end;
    private bool older, disposed;
    private DateOnly today = DateOnly.FromDateTime(DateTime.Today);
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
        timer.Tick += Poll;
        timer.Start();
        Reload();
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public ObservableCollection<LogDate> Dates { get; } = [];
    public ObservableCollection<LogTypeChoice> Types { get; } = [];
    public IReadOnlyList<LogTypeChoice> TypeChoices { get; }
    public ObservableCollection<SystemLogEntry> Events { get; private set; } = [];
    public LogDate? SelectedDate
    {
        get => selectedDate;
        set
        {
            if (selectedDate == value) return;
            selectedDate = value;
            Reload();
            Changed(nameof(SelectedDate));
        }
    }
    public LogTypeChoice? SelectedType
    {
        get => selectedType;
        set { if (selectedType == value) return; selectedType = value; Reload(); Changed(nameof(SelectedType)); }
    }

    public int VisibleCount => Events.Count;
    public bool CanGoBack => older && Events.Count > 0;
    public bool CanGoForward => pages.Count > 0;
    public string? ReadError { get; private set; }

    public void Older()
    {
        if (!CanGoBack) return;
        pages.Push(Events[0].FileOffset);
        Load(false);
    }

    public void Newer()
    {
        if (!CanGoForward) return;
        pages.Pop();
        Load(false);
    }

    public void Reload()
    {
        pages.Clear();
        Load(false);
    }

    private void Poll(object? sender, EventArgs e)
    {
        var date = DateOnly.FromDateTime(DateTime.Today);
        if (!Dates.Any(d => d.Date == date) && File.Exists(SystemLog.FileFor(date)))
        {
            var next = new LogDate(date);
            Dates.Insert(0, next);
            if (selectedDate is null || (selectedDate.Date == today && pages.Count == 0))
                SelectedDate = next;
            today = date;
        }
        if (loading is null && pages.Count == 0) Load(true);
    }

    // Tail the committed log instead of dispatching one UI callback per frame.
    private async void Load(bool append)
    {
        loading?.Cancel();
        if (disposed || selectedDate is null) return;
        using var request = new CancellationTokenSource();
        loading = request;
        var file = SystemLog.FileFor(selectedDate.Date);
        var type = selectedType?.Value;
        long? before = pages.Count == 0 ? null : pages.Peek();
        if (!append)
        {
            Events.Clear();
            older = false;
            end = 0;
            NotifyPage();
        }
        long since = end;
        try
        {
            var page = await Task.Run(() => LogPage.Read(file, type, before, since, request.Token), request.Token);
            if (request.IsCancellationRequested) return;
            ReadError = null;
            if (page.End < since) { Events.Clear(); older = false; }
            end = page.End;
            int extra = Events.Count + page.Items.Count - LogPage.Limit;
            older |= page.HasOlder || extra > 0;
            if (Events.Count == 0 && page.Items.Count != 0)
            {
                Events = new(page.Items);
                Changed(nameof(Events));
            }
            else
            {
                for (int i = 0; i < extra; i++) Events.RemoveAt(0);
                foreach (var item in page.Items) Events.Add(item);
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!request.IsCancellationRequested) ReadError = ex.Message;
        }
        finally
        {
            if (loading == request)
            {
                loading = null;
                NotifyPage();
            }
        }
    }

    private void NotifyPage()
    {
        Changed(nameof(VisibleCount));
        Changed(nameof(CanGoBack));
        Changed(nameof(CanGoForward));
        Changed(nameof(ReadError));
    }

    private void Changed(string property) => PropertyChanged?.Invoke(this, new(property));
    public void Dispose()
    {
        disposed = true;
        timer.Stop();
        loading?.Cancel();
    }
}
