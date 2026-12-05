using FlowCut.Core.History;
using FlowCut.Core.Model;
using FlowCut.Core.Time;

namespace FlowCut.Core.Editing;

[Flags]
public enum SessionChange { None = 0, Structure = 1, Selection = 2, Playhead = 4, Media = 8, History = 16, Canvas = 32, All = 63 }

/// <summary>
/// The editing façade the UI talks to: owns the project, the undo history,
/// the playhead and the selection, and enforces the magnetic main track.
/// All methods are meant to be called on the UI thread; render workers use <see cref="Snapshot"/>.
/// </summary>
public sealed class EditorSession
{
    private bool _mediaDirty;

    public EditorSession(Project? project = null)
    {
        Project = project ?? new Project();
        History.Changed += () => Changed?.Invoke(this, SessionChange.History);
    }

    public Project Project { get; private set; }
    public Sequence Sequence => Project.Sequence;
    public CommandHistory History { get; } = new();
    public string? FilePath { get; set; }
    public long Playhead { get; private set; }
    public Guid? SelectedClipId { get; private set; }
    public bool IsDirty => History.IsDirty || _mediaDirty;

    public event EventHandler<SessionChange>? Changed;

    public TimelineEditor Editor => new(Project.Sequence, Project.FindMedia);
    public (Track Track, Clip Clip)? Selected => SelectedClipId is Guid id ? Sequence.Find(id) : null;

    // ------------------------------------------------------------------ core plumbing

    /// <summary>Runs an edit as one undoable step. The op returns false to cancel without a history entry.</summary>
    public bool Execute(string label, Func<TimelineEditor, Sequence, bool> op, string? mergeKey = null)
    {
        var before = Sequence.Clone();
        bool ok;
        try { ok = op(Editor, Sequence); }
        catch { Project.Sequence = before; throw; }
        if (!ok) { Project.Sequence = before; return false; }
        EnforceMagnetic();
        History.Push(new HistoryEntry(label, before, Sequence.Clone(), mergeKey));
        Project.Modified = DateTime.UtcNow;
        if (SelectedClipId is Guid id && Sequence.Find(id) == null) SelectedClipId = null;
        Raise(SessionChange.Structure | SessionChange.Selection);
        return true;
    }

    private void EnforceMagnetic()
    {
        var main = Sequence.MainTrack;
        if (Sequence.Magnetic && main != null) Editor.CloseGaps(main);
    }

    public void Undo() { var e = History.Undo(); if (e != null) Restore(e.Before); }
    public void Redo() { var e = History.Redo(); if (e != null) Restore(e.After); }

    /// <summary>Jumps to any step in the history panel.</summary>
    public void JumpTo(int position)
    {
        var s = History.StateAt(position);
        if (s == null) return;
        History.MoveTo(position);
        Restore(s);
    }

    private void Restore(Sequence s)
    {
        Project.Sequence = s.Clone();
        if (SelectedClipId is Guid id && Sequence.Find(id) == null) SelectedClipId = null;
        Raise(SessionChange.Structure | SessionChange.Selection | SessionChange.Canvas);
    }

    private void Raise(SessionChange c) => Changed?.Invoke(this, c);

    public void MarkSaved() { _mediaDirty = false; History.MarkSaved(); }

    /// <summary>Flags unsaved work that isn't in the history (e.g. a recovered autosave).</summary>
    public void MarkDirty() { _mediaDirty = true; Raise(SessionChange.History); }

    public void Load(Project p, string? path)
    {
        Project = p;
        FilePath = path;
        Playhead = 0;
        SelectedClipId = null;
        History.Clear();
        _mediaDirty = false;
        Raise(SessionChange.All);
    }

    /// <summary>A deep copy that render, preview and export workers can read without locking.</summary>
    public RenderSnapshot Snapshot() => new(Sequence.Clone(), Project.Media.ToDictionary(m => m.Id, m => m.Clone()));

    // ------------------------------------------------------------------ playhead and selection

    public void SetPlayhead(long t)
    {
        t = Math.Clamp(t, 0, Math.Max(0, Sequence.Duration));
        if (t == Playhead) return;
        Playhead = t;
        Raise(SessionChange.Playhead);
    }

    public void StepFrames(int frames)
    {
        var r = Sequence.Rate;
        SetPlayhead(r.FrameToTime(Math.Max(0, r.TimeToFrame(Playhead) + frames)));
    }

    public void Select(Guid? clipId)
    {
        if (clipId == SelectedClipId) return;
        SelectedClipId = clipId;
        Raise(SessionChange.Selection);
    }

    // ------------------------------------------------------------------ media

    public void AddMedia(MediaAsset m)
    {
        if (Project.Media.Any(x => string.Equals(x.Path, m.Path, StringComparison.OrdinalIgnoreCase))) return;
        Project.Media.Add(m);
        _mediaDirty = true;
        Raise(SessionChange.Media);
    }

    public bool RemoveMedia(Guid id)
    {
        if (Sequence.Tracks.Any(t => t.Clips.Any(c => c.MediaId == id))) return false;
        Project.Media.RemoveAll(m => m.Id == id);
        _mediaDirty = true;
        Raise(SessionChange.Media);
        return true;
    }

    /// <summary>
    /// CapCut-style add: with no position given, video and images go to the end of the
    /// main track and audio to the first free audio track at the playhead.
    /// </summary>
    public Clip? AddToTimeline(Guid mediaId, long? at = null, Guid? trackId = null)
    {
        var m = Project.FindMedia(mediaId);
        if (m == null) return null;
        Clip? created = null;
        Execute($"Add {m.Name}", (ed, seq) =>
        {
            var kind = m.Kind == MediaKind.Audio ? TrackKind.Audio : TrackKind.Video;
            var track = trackId is Guid tid ? seq.FindTrack(tid) : null;
            if (track != null && (track.Kind != kind || track.Locked)) track = null;
            long start = at ?? (kind == TrackKind.Video && track == null ? seq.MainTrack?.End ?? 0 : Playhead);
            var clip = ed.CreateClip(m, start);
            if (track == null)
            {
                if (kind == TrackKind.Video && at == null && seq.MainTrack is { Locked: false } main) track = main;
                else track = ed.FindOrCreateFreeTrack(kind, clip.Start, clip.End, skipMain: false);
            }
            bool ripple = seq.Magnetic && track == seq.MainTrack;
            if (!ripple && track.Overlaps(clip.Start, clip.End))
                track = ed.FindOrCreateFreeTrack(kind, clip.Start, clip.End, skipMain: true);
            created = clip;
            return ed.Insert(track, clip, ripple);
        });
        if (created != null) Select(created.Id);
        return created;
    }

    // ------------------------------------------------------------------ edits

    public bool SplitAtPlayhead()
    {
        var sel = Selected;
        long t = Playhead;
        if (sel is (Track tr, Clip c) && c.Start < t && t < c.End)
            return Execute("Split", (ed, _) => ed.Split(tr, c, t) != null);
        return Execute("Split all tracks", (ed, _) => ed.SplitAll(t) > 0);
    }

    /// <summary>Blade tool: cuts one clip at time t and selects the right-hand part.</summary>
    public bool SplitAt(Guid clipId, long t)
    {
        Clip? right = null;
        bool ok = Execute("Split", (ed, seq) => seq.Find(clipId) is (Track tr, Clip c) && (right = ed.Split(tr, c, t)) != null);
        if (ok && right != null) Select(right.Id);
        return ok;
    }

    public bool DeleteSelected(bool ripple)
    {
        if (Selected is not (Track _, Clip c)) return false;
        return Execute(ripple ? "Ripple delete" : "Delete", (ed, seq) =>
        {
            var f = seq.Find(c.Id)!.Value;
            return ripple ? ed.RippleDelete(f.Track, f.Clip) : ed.Lift(f.Track, f.Clip);
        });
    }

    public bool MoveClip(Guid clipId, Guid toTrackId, long newStart)
    {
        return Execute("Move clip", (ed, seq) =>
        {
            if (seq.Find(clipId) is not (Track from, Clip clip)) return false;
            var to = seq.FindTrack(toTrackId);
            if (to == null) return false;
            if (seq.Magnetic && to == seq.MainTrack) return ed.MoveRipple(from, clip, to, newStart);
            if (ed.Move(from, clip, to, newStart)) return true;
            // Spot taken: drop it on a free track of the same kind instead.
            var free = ed.FindOrCreateFreeTrack(to.Kind, newStart, newStart + clip.Duration, skipMain: true);
            return ed.Move(from, clip, free, newStart);
        });
    }

    public bool TrimStart(Guid clipId, long newStart, string? mergeKey = null) =>
        Execute("Trim start", (ed, seq) => seq.Find(clipId) is (Track t, Clip c) && ed.TrimStart(t, c, newStart), mergeKey);

    public bool TrimEnd(Guid clipId, long newEnd, bool ripple = false, string? mergeKey = null) =>
        Execute(ripple ? "Ripple trim" : "Trim end", (ed, seq) => seq.Find(clipId) is (Track t, Clip c) && ed.TrimEnd(t, c, newEnd, ripple || (seq.Magnetic && t == seq.MainTrack)), mergeKey);

    public bool Roll(Guid leftClipId, long newCut) =>
        Execute("Roll edit", (ed, seq) => seq.Find(leftClipId) is (Track t, Clip c) && t.AdjacentAfter(c) is Clip r && ed.Roll(t, c, r, newCut));

    public bool Slip(Guid clipId, long delta) =>
        Execute("Slip", (ed, seq) => seq.Find(clipId) is (Track _, Clip c) && ed.Slip(c, delta), "slip:" + clipId);

    public bool Slide(Guid clipId, long delta) =>
        Execute("Slide", (ed, seq) => seq.Find(clipId) is (Track t, Clip c) && ed.Slide(t, c, delta), "slide:" + clipId);

    public bool SetTransition(Guid clipId, Transition? tr) =>
        Execute(tr == null ? "Remove transition" : $"Transition: {tr.Type}", (ed, seq) =>
        {
            if (seq.Find(clipId) is not (Track t, Clip c)) return false;
            ed.SetTransition(t, c, tr);
            return true;
        });

    /// <summary>Property edits (opacity, blend, volume, fades). Slider drags merge into one step.</summary>
    public bool UpdateClip(Guid clipId, string label, Action<Clip> change) =>
        Execute(label, (_, seq) =>
        {
            if (seq.Find(clipId) is not (Track _, Clip c)) return false;
            change(c);
            c.Opacity = Math.Clamp(c.Opacity, 0, 1);
            c.Volume = Math.Clamp(c.Volume, 0, 4);
            c.FadeIn = Math.Clamp(c.FadeIn, 0, c.Duration);
            c.FadeOut = Math.Clamp(c.FadeOut, 0, c.Duration - c.FadeIn);
            return true;
        }, "clip:" + clipId + ":" + label);

    public bool CloseGapAtPlayhead()
    {
        long t = Playhead;
        return Execute("Close gap", (ed, seq) => seq.Tracks.Where(x => !x.Locked).Aggregate(false, (any, tr) => ed.CloseGapAt(tr, t) | any));
    }

    public bool AddTrack(TrackKind kind) => Execute($"Add {kind.ToString().ToLower()} track", (ed, _) => { ed.AddTrack(kind); return true; });

    public bool UpdateTrack(Guid trackId, string label, Action<Track> change) =>
        Execute(label, (_, seq) => { var t = seq.FindTrack(trackId); if (t == null) return false; change(t); return true; });

    public bool SetCanvas(int width, int height) =>
        Execute("Canvas size", (_, seq) => { seq.Width = Math.Clamp(width / 2 * 2, 16, 8192); seq.Height = Math.Clamp(height / 2 * 2, 16, 8192); return true; });

    public bool SetFrameRate(FrameRate r) =>
        Execute("Frame rate", (_, seq) =>
        {
            seq.Rate = r;
            foreach (var c in seq.Tracks.SelectMany(t => t.Clips)) { c.Start = r.Snap(c.Start); c.Duration = Math.Max(r.FrameDuration, r.Snap(c.Duration)); }
            return true;
        });

    public bool SetBackground(string hex) =>
        Execute("Background colour", (_, seq) => { seq.Background = hex; return true; }, "background");

    public bool SetMagnetic(bool on) => Execute(on ? "Magnetic timeline on" : "Magnetic timeline off", (_, seq) => { seq.Magnetic = on; return true; });
}

/// <summary>Immutable-by-convention copy of what renderers need.</summary>
public sealed record RenderSnapshot(Sequence Sequence, IReadOnlyDictionary<Guid, MediaAsset> Media)
{
    public MediaAsset? FindMedia(Guid id) => Media.TryGetValue(id, out var m) ? m : null;
}
