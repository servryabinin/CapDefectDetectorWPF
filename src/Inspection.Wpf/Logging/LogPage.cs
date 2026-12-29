using System.IO;
using System.Text;

namespace Inspection.Wpf.Logging;

// Cursors are byte offsets, so older pages stay put while the file is growing.
// Read complete UTF-8 lines backwards. A partial write is retried on the next poll.
internal sealed record LogPage(List<SystemLogEntry> Items, long End, bool HasOlder)
{
    internal const int Limit = 5000;

    public static LogPage Read(string file, string? type, long? before = null, long since = 0,
        CancellationToken token = default)
    {
        if (!File.Exists(file)) return new([], 0, false);
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        long cursor = Math.Min(before ?? long.MaxValue, stream.Length);
        if (since > cursor) since = 0;
        if (since == cursor) return new([], since, false);
        var block = new byte[65536];
        List<SystemLogEntry> items = [];
        long end = since, lineEnd = -1, blockEnd = cursor;
        byte[]? level = Enum.TryParse<SystemEventType>(type, out var filter)
            ? Encoding.UTF8.GetBytes($" | {SystemLog.Level(filter)} | ") : null;
        bool older = false;

        bool TakeLine(long offset)
        {
            if (lineEnd < 0) return true;
            int length = checked((int)(lineEnd - offset));
            ReadOnlySpan<byte> line;
            if (lineEnd <= blockEnd)
                line = block.AsSpan((int)(offset - cursor), length);
            else
            {
                var bytes = new byte[length];
                stream.Position = offset;
                stream.ReadExactly(bytes);
                line = bytes;
            }
            // Skip non-matching records before allocating strings for a whole shift.
            if (level != null)
            {
                int field = line.IndexOf(" | "u8);
                if (field < 0 || !line[field..].StartsWith(level)) return true;
            }
            if (SystemLog.Parse(Encoding.UTF8.GetString(line).TrimEnd('\r').TrimStart('\uFEFF')) is not { } entry
                || (!string.IsNullOrEmpty(type) && entry.Type.ToString() != type)) return true;
            if (items.Count == Limit) return false;
            items.Add(entry with { FileOffset = offset });
            return true;
        }

        while (cursor > since && !older)
        {
            token.ThrowIfCancellationRequested();
            int size = (int)Math.Min(block.Length, cursor - since);
            blockEnd = cursor;
            cursor -= size;
            stream.Position = cursor;
            stream.ReadExactly(block.AsSpan(0, size));
            for (int j = size - 1; j >= 0; j--)
            {
                if (block[j] != '\n') continue;
                if (lineEnd < 0) end = cursor + j + 1;
                else if (!TakeLine(cursor + j + 1)) { older = true; break; }
                lineEnd = cursor + j;
            }
        }
        if (!older) older = !TakeLine(since);
        items.Reverse();
        return new(items, end, older);
    }
}
