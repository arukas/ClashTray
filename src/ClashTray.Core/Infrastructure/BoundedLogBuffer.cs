using ClashTray.Contracts;

namespace ClashTray.Core;

/// <summary>
/// Keeps the UI-facing log stream bounded and folds identical adjacent lines.
/// </summary>
public sealed class BoundedLogBuffer
{
    private readonly object _gate = new();
    private readonly LinkedList<LogEntry> _items = new();
    private readonly int _capacity;
    private IReadOnlyList<LogEntry> _snapshot = Array.Empty<LogEntry>();
    private bool _snapshotDirty;
    private long _nextSequence;
    private bool _awaitingHistory;

    public BoundedLogBuffer(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);

        _capacity = capacity;
    }

    internal static BoundedLogBuffer WithInitialHistory(int capacity) =>
        new(capacity) { _nextSequence = capacity, _awaitingHistory = true };

    // Reserve the first capacity sequence numbers for history so live rows keep
    // their identity even if the history response arrives after the WebSocket.
    internal void PrependInitialHistory(IReadOnlyList<LogEntry> history)
    {
        BoundedLogBuffer prefix = new(_capacity);
        foreach (LogEntry entry in history) { prefix.Add(entry); }
        IReadOnlyList<LogEntry> rows = prefix.Snapshot();
        lock (_gate)
        {
            if (!_awaitingHistory) { return; }
            _awaitingHistory = false;
            if (rows.Count == 0 || _nextSequence - _capacity > _capacity) { return; }
            int index = rows.Count - 1;
            if (_items.First is { } first && SameLine(first.Value, rows[index]))
            {
                first.Value = first.Value with { RepeatCount = CombinedCount(first.Value, rows[index--]) };
                _snapshotDirty = true;
            }
            for (; index >= 0 && _items.Count < _capacity; index--)
            {
                _items.AddFirst(rows[index] with { Sequence = index + 1 });
                _snapshotDirty = true;
            }
        }
    }

    public void Add(LogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        entry = entry with { Message = ErrorSanitizer.Sanitize(entry.Message) };
        lock (_gate)
        {
            LogEntry? last = _items.Last?.Value;
            if (last is not null && SameLine(last, entry))
            {
                _items.Last!.Value = last with
                {
                    Timestamp = entry.Timestamp,
                    RepeatCount = CombinedCount(last, entry)
                };
            }
            else
            {
                _items.AddLast(entry with { Sequence = ++_nextSequence });
            }

            while (_items.Count > _capacity)
            {
                _items.RemoveFirst();
            }

            _snapshotDirty = true;
        }
    }

    private static bool SameLine(LogEntry left, LogEntry right) =>
        left.Source == right.Source && left.Message == right.Message
        && string.Equals(left.Level, right.Level, StringComparison.OrdinalIgnoreCase);

    private static int CombinedCount(LogEntry left, LogEntry right) =>
        (int)Math.Min(int.MaxValue, (long)left.RepeatCount + right.RepeatCount);

    public IReadOnlyList<LogEntry> Snapshot()
    {
        lock (_gate)
        {
            if (_snapshotDirty)
            {
                _snapshot = _items.ToArray();
                _snapshotDirty = false;
            }

            return _snapshot;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _awaitingHistory = false;
            if (_items.Count == 0)
            {
                return;
            }

            _items.Clear();
            _snapshotDirty = true;
        }
    }
}
