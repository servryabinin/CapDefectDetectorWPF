using System.Diagnostics;
using System.Globalization;
using System.IO;
using Inspection.Wpf.Settings;

namespace Inspection.Wpf.Logging;

internal sealed record SystemLogEntry(DateTime Timestamp, SystemEventType Type, string Source, string Message)
{
    public string TypeLabel => EnumHelper.Description(Type);
    public string TimeLabel => Timestamp.ToString("HH:mm:ss.fff", CultureInfo.CurrentCulture);
    public string EventText => string.IsNullOrWhiteSpace(Source) ? Message : $"{Source}: {Message}";
}

internal static class SystemLog
{
    private static readonly object Gate = new();
    private static bool initialized;
    public static string DirectoryPath { get; private set; } = Path.Combine(AppContext.BaseDirectory, "Logs");
    public static event Action<SystemLogEntry>? EventWritten;

    public static void Initialize()
    {
        lock (Gate)
        {
            if (initialized) return;
            try { Directory.CreateDirectory(DirectoryPath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                DirectoryPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "CapDefectDetector", "Logs");
                Directory.CreateDirectory(DirectoryPath);
            }
            Trace.AutoFlush = true;
            Trace.Listeners.Add(new FileAndUiTraceListener());
            initialized = true;
        }
        Info("Приложение", "CapDefect Detector запущен");
    }

    public static void Write(SystemEventType type, string source, string message)
    {
        if (!initialized) Initialize();
        var entry = new SystemLogEntry(DateTime.Now, type, source, message);
        Append(entry);
    }

    public static void Debug(string source, string message) => Write(SystemEventType.Debug, source, message);
    public static void Info(string source, string message) => Write(SystemEventType.Information, source, message);
    public static void Warning(string source, string message) => Write(SystemEventType.Warning, source, message);
    public static void Error(string source, string message, Exception? exception = null) =>
        Write(SystemEventType.Error, source, exception is null ? message : $"{message} — {exception}");
    public static void Critical(string source, string message, Exception exception) =>
        Write(SystemEventType.Critical, source, $"{message} — {exception}");

    public static IReadOnlyList<DateOnly> AvailableDates()
    {
        try
        {
            return Directory.EnumerateFiles(DirectoryPath, "capdefect-*.log")
                .Select(path => Path.GetFileNameWithoutExtension(path)[10..])
                .Select(value => DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var date) ? date : (DateOnly?)null)
                .Where(date => date.HasValue).Select(date => date!.Value).OrderDescending().ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    public static IReadOnlyList<SystemLogEntry> ReadDay(DateOnly day)
    {
        string path = FileFor(day);
        if (!File.Exists(path)) return [];
        var entries = new List<SystemLogEntry>();
        try
        {
            foreach (string line in File.ReadLines(path))
            {
                var parsed = Parse(line);
                if (parsed is not null) entries.Add(parsed);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { Error("Журнал событий", $"Не удалось прочитать файл {path}", ex); }
        return entries;
    }

    private static string FileFor(DateOnly date) => Path.Combine(DirectoryPath, $"capdefect-{date:yyyy-MM-dd}.log");

    private static void Append(SystemLogEntry entry)
    {
        var day = DateOnly.FromDateTime(entry.Timestamp);
        string line = string.Join(" | ", entry.Timestamp.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture),
            Level(entry.Type), Clean(entry.Source), Environment.CurrentManagedThreadId.ToString(CultureInfo.InvariantCulture),
            Clean(entry.Message));
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(DirectoryPath);
                File.AppendAllText(FileFor(day), line + Environment.NewLine, new System.Text.UTF8Encoding(false));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Debug.WriteLine($"Unable to write application log: {ex}");
            }
        }
        foreach (Action<SystemLogEntry> listener in EventWritten?.GetInvocationList().Cast<Action<SystemLogEntry>>() ?? [])
        {
            try { listener(entry); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Unable to publish log event to UI: {ex}"); }
        }
    }

    private static SystemLogEntry? Parse(string line)
    {
        string[] fields = line.Split(" | ", 5, StringSplitOptions.None);
        if (fields.Length != 5 || !DateTime.TryParseExact(fields[0], "yyyy-MM-dd HH:mm:ss.fff",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var timestamp))
            return null;
        var type = fields[1] switch
        {
            "DEBUG" => SystemEventType.Debug,
            "WARNING" => SystemEventType.Warning,
            "ERROR" => SystemEventType.Error,
            "CRITICAL" => SystemEventType.Critical,
            _ => SystemEventType.Information
        };
        return new(timestamp, type, fields[2], fields[4]);
    }

    private static string Level(SystemEventType type) => type switch
    {
        SystemEventType.Debug => "DEBUG", SystemEventType.Warning => "WARNING",
        SystemEventType.Error => "ERROR", SystemEventType.Critical => "CRITICAL", _ => "INFO"
    };

    private static string Clean(string value) => value.Replace('\r', ' ').Replace('\n', ' ').Trim();

    private sealed class FileAndUiTraceListener : TraceListener
    {
        public override void Write(string? message) { if (!string.IsNullOrWhiteSpace(message)) Info("Trace", message); }
        public override void WriteLine(string? message) { if (!string.IsNullOrWhiteSpace(message)) Info("Trace", message); }
        public override void TraceEvent(TraceEventCache? eventCache, string source, TraceEventType eventType,
            int id, string? message)
        {
            if (string.IsNullOrWhiteSpace(message)) return;
            var type = eventType switch
            {
                TraceEventType.Verbose => SystemEventType.Debug,
                TraceEventType.Warning => SystemEventType.Warning,
                TraceEventType.Error => SystemEventType.Error,
                TraceEventType.Critical => SystemEventType.Critical,
                _ => SystemEventType.Information
            };
            SystemLog.Write(type, source, message);
        }
        public override void TraceEvent(TraceEventCache? eventCache, string source, TraceEventType eventType,
            int id, string? format, params object?[]? args) => TraceEvent(eventCache, source, eventType, id,
                args is null ? format : string.Format(CultureInfo.CurrentCulture, format ?? "", args));
    }
}
