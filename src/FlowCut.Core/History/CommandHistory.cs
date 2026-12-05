using FlowCut.Core.Model;

namespace FlowCut.Core.History;

/// <summary>One undoable step: the sequence before and after the edit.</summary>
public sealed class HistoryEntry
{
    public HistoryEntry(string label, Sequence before, Sequence after, string? mergeKey = null)
    {
        Label = label; Before = before; After = after; MergeKey = mergeKey; When = DateTime.Now;
    }
    public string Label { get; }
    public Sequence Before { get; }
    public Sequence After { get; internal set; }
    public string? MergeKey { get; }
    public DateTime When { get; internal set; }
}

/// <summary>
/// Unlimited, snapshot-based undo/redo. Sequences are small (kilobytes), so
/// storing whole snapshots is simpler and safer than inverse operations, and
/// lets the history panel jump straight to any step.
/// </summary>
public sealed class CommandHistory
{
    private readonly List<HistoryEntry> _entries = new();
    private int _savedPosition;

    /// <summary>Number of entries currently applied (0 = original state).</summary>
    public int Position { get; private set; }
    public IReadOnlyList<HistoryEntry> Entries => _entries;
    public bool CanUndo => Position > 0;
    public bool CanRedo => Position < _entries.Count;
    public bool IsDirty => Position != _savedPosition;
    /// <summary>Slider drags with the same merge key inside this window become one step.</summary>
    public TimeSpan MergeWindow { get; set; } = TimeSpan.FromSeconds(1);

    public event Action? Changed;

    public void Push(HistoryEntry e)
    {
        if (Position < _entries.Count)
        {
            _entries.RemoveRange(Position, _entries.Count - Position);
            if (_savedPosition > Position) _savedPosition = -1; // saved state no longer reachable
        }
        if (e.MergeKey != null && Position > 0 && Position != _savedPosition)
        {
            var last = _entries[Position - 1];
            if (last.MergeKey == e.MergeKey && e.When - last.When < MergeWindow)
            {
                last.After = e.After;
                last.When = e.When;
                Changed?.Invoke();
                return;
            }
        }
        _entries.Add(e);
        Position++;
        Changed?.Invoke();
    }

    public HistoryEntry? Undo()
    {
        if (!CanUndo) return null;
        var e = _entries[--Position];
        Changed?.Invoke();
        return e;
    }

    public HistoryEntry? Redo()
    {
        if (!CanRedo) return null;
        var e = _entries[Position++];
        Changed?.Invoke();
        return e;
    }

    /// <summary>Sequence state after <paramref name="position"/> steps (for the history panel).</summary>
    public Sequence? StateAt(int position)
    {
        if (position < 0 || position > _entries.Count) return null;
        return position == 0 ? (_entries.Count > 0 ? _entries[0].Before : null) : _entries[position - 1].After;
    }

    public void MoveTo(int position)
    {
        Position = Math.Clamp(position, 0, _entries.Count);
        Changed?.Invoke();
    }

    public void MarkSaved() { _savedPosition = Position; Changed?.Invoke(); }

    public void Clear() { _entries.Clear(); Position = 0; _savedPosition = 0; Changed?.Invoke(); }
}
