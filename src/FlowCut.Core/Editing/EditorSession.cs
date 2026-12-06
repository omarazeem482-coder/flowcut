using FlowCut.Core.History;
using FlowCut.Core.Model;
using FlowCut.Core.Time;
using FlowCut.Core.Rendering;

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
    /// <summary>The project's main sequence (holds every composition).</summary>
    public Sequence Root => Project.Sequence;
    /// <summary>The composition being edited, or null for the main sequence.</summary>
    public Guid? ActiveCompId { get; private set; }
    /// <summary>The sequence shown in the timeline: the main one, or an opened precomp.</summary>
    public Sequence Sequence => ActiveCompId is Guid id && Root.FindComp(id) is { } c ? c : Root;
    public CommandHistory History { get; } = new();
    public string? FilePath { get; set; }
    public long Playhead { get; private set; }
    public Guid? SelectedClipId { get; private set; }
    public bool IsDirty => History.IsDirty || _mediaDirty;

    public event EventHandler<SessionChange>? Changed;

    public TimelineEditor Editor => new(Sequence, Project.FindMedia);
    public (Track Track, Clip Clip)? Selected => SelectedClipId is Guid id ? Sequence.Find(id) : null;

    // ------------------------------------------------------------------ core plumbing

    /// <summary>Runs an edit as one undoable step. The op returns false to cancel without a history entry.</summary>
    public bool Execute(string label, Func<TimelineEditor, Sequence, bool> op, string? mergeKey = null)
    {
        var before = Root.Clone();
        bool ok;
        try { ok = op(Editor, Sequence); }
        catch { Project.Sequence = before; throw; }
        if (!ok) { Project.Sequence = before; return false; }
        EnforceMagnetic();
        History.Push(new HistoryEntry(label, before, Root.Clone(), mergeKey));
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
        if (ActiveCompId is Guid ac && Root.FindComp(ac) == null) ActiveCompId = null;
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
        ActiveCompId = null;
        FilePath = path;
        Playhead = 0;
        SelectedClipId = null;
        History.Clear();
        _mediaDirty = false;
        Raise(SessionChange.All);
    }

    /// <summary>A deep copy that render, preview and export workers can read without locking.</summary>
    /// <param name="root">Snapshot the main sequence even while a precomp is open (export).</param>
    public RenderSnapshot Snapshot(bool root = false) => new((root ? Root : Sequence).Clone(), Project.Media.ToDictionary(m => m.Id, m => m.Clone()))
    {
        Comps = Root.Compositions.ToDictionary(c => c.Id, c => c.Clone()),
    };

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
        Execute("Canvas size", (_, _) =>
        {
            // Compositions share the canvas size so precomps line up.
            foreach (var sq in Root.Compositions.Prepend(Root)) { sq.Width = Math.Clamp(width / 2 * 2, 16, 8192); sq.Height = Math.Clamp(height / 2 * 2, 16, 8192); }
            return true;
        });

    public bool SetFrameRate(FrameRate r) =>
        Execute("Frame rate", (_, seq) =>
        {
            seq.Rate = r;
            foreach (var c in seq.Tracks.SelectMany(t => t.Clips)) { c.Start = r.Snap(c.Start); c.Duration = Math.Max(r.FrameDuration, r.Snap(c.Duration)); }
            return true;
        });

    public bool SetBackground(string hex) =>
        Execute("Background colour", (_, seq) => { seq.Background = hex; return true; }, "background");

    // ================================================================== Phase 2: layers and animation

    /// <summary>Adds a text, shape, solid, adjustment or particle clip at the playhead on a free overlay track.</summary>
    public Clip? AddGenerated(ClipKind kind, long? at = null, Action<Clip>? init = null, long? duration = null)
    {
        Clip? created = null;
        Execute($"Add {kind.ToString().ToLower()}", (ed, seq) =>
        {
            long start = seq.Rate.Snap(Math.Max(0, at ?? Playhead));
            var c = new Clip
            {
                Kind = kind, Start = start, Duration = Math.Max(seq.Rate.FrameDuration, duration ?? 5 * Flicks.PerSecond),
                Name = kind switch { ClipKind.Text => "Text", ClipKind.Shape => "Shape", ClipKind.Solid => "Colour", ClipKind.Adjustment => "Adjustment", ClipKind.Null => "Null", ClipKind.Camera => "Camera", _ => "Particles" },
            };
            switch (kind)
            {
                case ClipKind.Text: c.Text = new TextLayer(); break;
                case ClipKind.Shape: c.Shape = new ShapeLayer(); break;
                case ClipKind.Solid: c.SolidColor = "#202030"; break;
                case ClipKind.Particles: c.Particles = new ParticleLayer(); break;
            }
            init?.Invoke(c);
            var track = ed.FindOrCreateFreeTrack(TrackKind.Video, c.Start, c.End, skipMain: kind != ClipKind.Solid);
            created = c;
            return ed.Insert(track, c, ripple: false);
        });
        if (created != null) Select(created.Id);
        return created;
    }

    /// <summary>
    /// Inserts a full-canvas background on a new track directly behind <paramref name="clipId"/>, spanning its time.
    /// Use it after Remove background to drop a colour or image behind the cut-out. Returns the background clip.
    /// </summary>
    public Clip? AddBackgroundBehind(Guid clipId, ClipKind kind, Action<Clip>? init = null)
    {
        Clip? bg = null;
        Execute("Add background", (ed, seq) =>
        {
            if (seq.Find(clipId) is not (Track refTrack, Clip refClip)) return false;
            int refIndex = seq.Tracks.IndexOf(refTrack);
            var track = new Track { Kind = TrackKind.Video, Name = "Background" };
            seq.Tracks.Insert(refIndex, track); // earlier in the list = drawn behind the cut-out
            var c = new Clip { Kind = kind, Start = refClip.Start, Duration = refClip.Duration, Name = "Background" };
            if (kind == ClipKind.Solid) c.SolidColor = "#202030";
            init?.Invoke(c);
            track.Clips.Add(c);
            bg = c;
            return true;
        });
        if (bg != null) Select(bg.Id);
        return bg;
    }

    public Clip? AddColorBackgroundBehind(Guid clipId, string hex) => AddBackgroundBehind(clipId, ClipKind.Solid, c => c.SolidColor = hex);

    public Clip? AddImageBackgroundBehind(Guid clipId, Guid mediaId) => AddBackgroundBehind(clipId, ClipKind.Media, c => c.MediaId = mediaId);

    /// <summary>Playhead time inside the clip (clamped), used for keyframing.</summary>
    public long LocalTime(Clip c) => Math.Clamp(Playhead - c.Start, 0, c.Duration);

    /// <summary>The transform properties a one-click keyframe captures.</summary>
    private static readonly string[] TransformProps = { Prop.X, Prop.Y, Prop.Scale, Prop.Rotation, Prop.Opacity };

    /// <summary>True when the clip already has a transform keyframe at the playhead (so the button can toggle).</summary>
    public bool HasKeyframeAtPlayhead(Guid clipId)
    {
        if (Sequence.Find(clipId) is not (Track, Clip c)) return false;
        long t = LocalTime(c);
        return TransformProps.Any(p => c.Keyframes.TryGetValue(p, out var ks) && ks.Any(k => Math.Abs(k.Time - t) <= Flicks.PerSecond / 20));
    }

    /// <summary>Adjusts the scene light used to shade 3D layers and cast their shadows.</summary>
    public bool SetLight(string label, Action<SceneLight> change) => Execute(label, (_, seq) => { change(seq.Light); return true; }, mergeKey: "light:" + label);

    /// <summary>Turns a 3D layer's cast shadow on or off.</summary>
    public bool SetCastShadow(Guid clipId, bool on) => Execute(on ? "Cast shadow on" : "Cast shadow off", (_, seq) =>
    {
        if (seq.Find(clipId) is not (Track, Clip c)) return false;
        c.CastShadow = on;
        return true;
    });

    /// <summary>One-click keyframe: records the clip's current position, scale, rotation and opacity at the playhead.</summary>
    public bool AddKeyframeAtPlayhead(Guid clipId) => Execute("Add keyframe", (_, seq) =>
    {
        if (seq.Find(clipId) is not (Track, Clip c)) return false;
        long t = Math.Clamp(Playhead - c.Start, 0, c.Duration);
        foreach (var prop in TransformProps)
            Animation.SetKey(c, prop, t, Animation.Value(c, prop, t), Flicks.PerSecond / 20);
        return true;
    });

    /// <summary>Removes the transform keyframes at the playhead (the toggle-off of the keyframe button).</summary>
    public bool RemoveKeyframeAtPlayhead(Guid clipId) => Execute("Remove keyframe", (_, seq) =>
    {
        if (seq.Find(clipId) is not (Track, Clip c)) return false;
        long t = Math.Clamp(Playhead - c.Start, 0, c.Duration), w = Flicks.PerSecond / 20;
        bool any = false;
        foreach (var prop in TransformProps)
            if (c.Keyframes.TryGetValue(prop, out var ks))
                any |= ks.RemoveAll(k => Math.Abs(k.Time - t) <= w) > 0;
        return any;
    });

    /// <summary>
    /// Sets a property like After Effects: if it is animated, a keyframe is added or updated at
    /// the playhead; otherwise the static value changes.
    /// </summary>
    public bool SetProperty(Guid clipId, string prop, double value) =>
        Execute(Prop.Label(prop), (_, seq) =>
        {
            if (seq.Find(clipId) is not (Track _, Clip c)) return false;
            if (Animation.IsAnimated(c, prop)) Animation.SetKey(c, prop, LocalTime(c), value, seq.Rate.FrameDuration / 2);
            else Animation.SetBase(c, prop, value);
            return true;
        }, $"prop:{clipId}:{prop}");

    /// <summary>Sets several properties as one undo step (e.g. dragging a layer sets X and Y).</summary>
    public bool SetProperties(Guid clipId, string label, params (string Prop, double Value)[] values) =>
        Execute(label, (_, seq) =>
        {
            if (seq.Find(clipId) is not (Track _, Clip c)) return false;
            foreach (var (prop, value) in values)
            {
                if (Animation.IsAnimated(c, prop)) Animation.SetKey(c, prop, LocalTime(c), value, seq.Rate.FrameDuration / 2);
                else Animation.SetBase(c, prop, value);
            }
            return true;
        }, $"props:{clipId}:{label}");

    /// <summary>The stopwatch: starts animating a property (first keyframe at the playhead) or stops (keeps the current value).</summary>
    public bool ToggleAnimation(Guid clipId, string prop) =>
        Execute("Animate " + Prop.Label(prop), (_, seq) =>
        {
            if (seq.Find(clipId) is not (Track _, Clip c)) return false;
            long lt = LocalTime(c);
            double v = Animation.Value(c, prop, lt);
            if (Animation.IsAnimated(c, prop)) { c.Keyframes.Remove(prop); Animation.SetBase(c, prop, v); }
            else Animation.SetKey(c, prop, lt, v, 0);
            return true;
        });

    /// <summary>Adds a keyframe at the playhead holding the current value (the ◆ button).</summary>
    public bool AddKeyframe(Guid clipId, string prop) =>
        Execute("Add keyframe", (_, seq) =>
        {
            if (seq.Find(clipId) is not (Track _, Clip c)) return false;
            long lt = LocalTime(c);
            Animation.SetKey(c, prop, lt, Animation.Value(c, prop, lt), seq.Rate.FrameDuration / 2);
            return true;
        });

    public bool RemoveKeyframe(Guid clipId, string prop, long localTime) =>
        Execute("Delete keyframe", (_, seq) =>
        {
            if (seq.Find(clipId) is not (Track _, Clip c) || !c.Keyframes.TryGetValue(prop, out var keys)) return false;
            double v = Animation.Value(c, prop, localTime);
            int n = keys.RemoveAll(k => Math.Abs(k.Time - localTime) <= seq.Rate.FrameDuration / 2);
            if (keys.Count == 0) { c.Keyframes.Remove(prop); Animation.SetBase(c, prop, v); }
            return n > 0;
        });

    /// <summary>Edits one keyframe (graph editor: time, value, easing, bezier handles).</summary>
    public bool UpdateKeyframe(Guid clipId, string prop, int index, Action<Keyframe> change, string? mergeKey = null) =>
        Execute("Edit keyframe", (_, seq) =>
        {
            if (seq.Find(clipId) is not (Track _, Clip c) || !c.Keyframes.TryGetValue(prop, out var keys) || index < 0 || index >= keys.Count) return false;
            change(keys[index]);
            keys[index].Time = Math.Clamp(keys[index].Time, 0, c.Duration);
            keys.Sort((a, b) => a.Time.CompareTo(b.Time));
            return true;
        }, mergeKey);

    /// <summary>Easing for every keyframe of a property (quick presets).</summary>
    public bool SetEasing(Guid clipId, string prop, EasingKind easing) =>
        Execute("Easing: " + easing, (_, seq) =>
        {
            if (seq.Find(clipId) is not (Track _, Clip c) || !c.Keyframes.TryGetValue(prop, out var keys)) return false;
            foreach (var k in keys) k.Easing = easing;
            return true;
        });

    public Effect? AddEffect(Guid clipId, EffectType type)
    {
        Effect? fx = null;
        Execute("Add " + EffectCatalog.Get(type).Name, (_, seq) =>
        {
            if (seq.Find(clipId) is not (Track _, Clip c)) return false;
            fx = Effect.Create(type);
            c.Effects.Add(fx);
            return true;
        });
        return fx;
    }

    public bool RemoveEffect(Guid clipId, Guid effectId) =>
        Execute("Remove effect", (_, seq) =>
        {
            if (seq.Find(clipId) is not (Track _, Clip c)) return false;
            foreach (var k in c.Keyframes.Keys.Where(k => k.StartsWith($"fx.{effectId:N}.")).ToList()) c.Keyframes.Remove(k);
            return c.Effects.RemoveAll(e => e.Id == effectId) > 0;
        });

    public bool MoveEffect(Guid clipId, Guid effectId, int delta) =>
        Execute("Reorder effects", (_, seq) =>
        {
            if (seq.Find(clipId) is not (Track _, Clip c)) return false;
            int i = c.Effects.FindIndex(e => e.Id == effectId), j = i + delta;
            if (i < 0 || j < 0 || j >= c.Effects.Count) return false;
            (c.Effects[i], c.Effects[j]) = (c.Effects[j], c.Effects[i]);
            return true;
        });

    public bool UpdateEffect(Guid clipId, Guid effectId, string label, Action<Effect> change) =>
        Execute(label, (_, seq) =>
        {
            if (seq.Find(clipId) is not (Track _, Clip c) || c.Effects.FirstOrDefault(e => e.Id == effectId) is not Effect fx) return false;
            change(fx);
            return true;
        }, $"fx:{effectId}:{label}");

    public Mask? AddMask(Guid clipId, MaskShape shape)
    {
        Mask? m = null;
        Execute("Add mask", (_, seq) =>
        {
            if (seq.Find(clipId) is not (Track _, Clip c)) return false;
            m = new Mask { Shape = shape };
            c.Masks.Add(m);
            return true;
        });
        return m;
    }

    /// <summary>
    /// Turns the masked region of a clip (a head, an object, anything you drew a mask around) into its own
    /// layer on a new track above, so you can animate it separately — the original clip is kept and shows the
    /// full image again. Run it again on more regions to pull out several parts. With
    /// <paramref name="hideOnOriginal"/> the region is also cut out of the clip below, so the part detaches
    /// cleanly (leaving a gap). Needs at least one mask.
    /// </summary>
    public Clip? CutOutToNewLayer(Guid clipId, bool hideOnOriginal = false)
    {
        Clip? cut = null;
        Execute("Cut out to its own layer", (_, seq) =>
        {
            if (seq.Find(clipId) is not (Track refTrack, Clip refClip)) return false;
            var region = refClip.Masks.Where(m => !m.IsCrop).ToList();
            if (region.Count == 0) return false; // need a drawn region first
            int refIndex = seq.Tracks.IndexOf(refTrack);
            var track = new Track { Kind = TrackKind.Video, Name = "Cutout" };
            seq.Tracks.Insert(refIndex + 1, track); // later in the list = drawn on top
            var clone = refClip.Clone();             // keeps the region masks → shows only that part
            clone.Id = Guid.NewGuid();
            clone.Name = "Cutout";
            clone.Effects = refClip.Effects.Select(e => e.Clone()).ToList();
            track.Clips.Add(clone);
            if (hideOnOriginal)
                foreach (var m in region) m.Invert = !m.Invert; // base hides the cut-out region
            else
                refClip.Masks.RemoveAll(m => !m.IsCrop);        // base shows the full image again
            cut = clone;
            return true;
        });
        if (cut != null) Select(cut.Id);
        return cut;
    }

    /// <summary>Adds a pen-drawn bezier mask (points in layer fractions).</summary>
    public Mask? AddPathMask(Guid clipId, IReadOnlyList<MaskPoint> points)
    {
        if (points.Count < 3) return null;
        Mask? m = null;
        Execute("Draw mask", (_, seq) =>
        {
            if (seq.Find(clipId) is not (Track _, Clip c)) return false;
            m = new Mask { Shape = MaskShape.Path, Feather = 4, Points = points.Select(p => p.Clone()).ToList() };
            c.Masks.Add(m);
            return true;
        });
        return m;
    }

    public bool UpdateMask(Guid clipId, Guid maskId, string label, Action<Mask> change) =>
        Execute(label, (_, seq) =>
        {
            if (seq.Find(clipId) is not (Track _, Clip c) || c.Masks.FirstOrDefault(x => x.Id == maskId) is not Mask m) return false;
            change(m);
            return true;
        }, $"mask:{maskId}:{label}");

    public bool RemoveMask(Guid clipId, Guid maskId) =>
        Execute("Remove mask", (_, seq) => seq.Find(clipId) is (Track _, Clip c) && c.Masks.RemoveAll(m => m.Id == maskId) > 0);

    /// <summary>Changes constant speed, keeping the same source range (the clip gets shorter or longer).</summary>
    public bool SetSpeed(Guid clipId, double speed) =>
        Execute($"Speed {speed:0.##}×", (ed, seq) =>
        {
            if (seq.Find(clipId) is not (Track tr, Clip c) || speed <= 0) return false;
            long srcLen = c.SourceLength;
            double k = c.Speed / speed;
            foreach (var keys in c.Keyframes.Values) foreach (var key in keys) key.Time = (long)(key.Time * k);
            c.Keyframes.Remove(Prop.Speed);
            c.Speed = speed;
            c.Duration = Math.Max(seq.Rate.FrameDuration, seq.Rate.Snap((long)(srcLen / speed)));
            var next = tr.Clips.Where(x => x.Id != c.Id && x.Start >= c.Start).OrderBy(x => x.Start).FirstOrDefault();
            if (next != null && next.Start < c.End && !(seq.Magnetic && tr == seq.MainTrack))
                c.Duration = Math.Max(seq.Rate.FrameDuration, next.Start - c.Start);
            if (seq.Magnetic && tr == seq.MainTrack)
            {
                // Ripple: push later clips so they don't overlap.
                long end = c.End;
                foreach (var x in tr.Clips.Where(x => x.Id != c.Id && x.Start >= c.Start).OrderBy(x => x.Start)) { x.Start = end; end = x.End; }
            }
            return true;
        });

    /// <summary>Speed ramp presets (montage, hero, bullet) as keyframes on speed.</summary>
    public bool SetSpeedRamp(Guid clipId, string preset) =>
        Execute("Speed ramp: " + preset, (_, seq) =>
        {
            if (seq.Find(clipId) is not (Track _, Clip c)) return false;
            long d = c.Duration;
            var keys = preset switch
            {
                "Montage" => new[] { (0.0, 1.0), (0.3, 3.0), (0.7, 3.0), (1.0, 1.0) },
                "Hero" => new[] { (0.0, 2.0), (0.4, 0.3), (0.6, 0.3), (1.0, 2.0) },
                "Bullet" => new[] { (0.0, 1.0), (0.45, 0.15), (0.55, 0.15), (1.0, 1.0) },
                "Flash in" => new[] { (0.0, 4.0), (0.3, 1.0), (1.0, 1.0) },
                _ => Array.Empty<(double, double)>(),
            };
            c.Keyframes.Remove(Prop.Speed);
            foreach (var (u, v) in keys) Animation.SetKey(c, Prop.Speed, (long)(u * d), v, 0).Easing = EasingKind.EaseInOut;
            return true;
        });

    public bool SetReverse(Guid clipId, bool reverse) =>
        Execute(reverse ? "Reverse" : "Play forward", (_, seq) => { if (seq.Find(clipId) is not (Track _, Clip c)) return false; c.Reverse = reverse; return true; });

    /// <summary>Freezes the frame under the playhead for <paramref name="duration"/>, pushing the rest of the clip later.</summary>
    public bool FreezeFrame(Guid clipId, long duration) =>
        Execute("Freeze frame", (ed, seq) =>
        {
            if (seq.Find(clipId) is not (Track tr, Clip c) || c.IsGenerated) return false;
            long t = seq.Rate.Snap(Math.Clamp(Playhead, c.Start, c.End - seq.Rate.FrameDuration));
            long src = c.SourceTimeAt(t);
            var right = t > c.Start ? ed.Split(tr, c, t) : c;
            if (right == null) return false;
            foreach (var x in tr.Clips.Where(x => x.Start >= t)) x.Start += duration;
            var freeze = c.Clone();
            freeze.Id = Guid.NewGuid();
            freeze.Start = t; freeze.Duration = duration; freeze.SourceIn = src; freeze.Speed = 0; freeze.Reverse = false;
            freeze.Keyframes.Clear(); freeze.TransitionIn = null; freeze.FadeIn = freeze.FadeOut = 0; freeze.Volume = 0;
            tr.Clips.Add(freeze);
            tr.Sort();
            return true;
        });

    public bool SetMagnetic(bool on) => Execute(on ? "Magnetic timeline on" : "Magnetic timeline off", (_, seq) => { seq.Magnetic = on; return true; });

    /// <summary>Sets (or clears, with null/empty) the expression on a property.</summary>
    public bool SetExpression(Guid clipId, string prop, string? expr) => Execute(string.IsNullOrWhiteSpace(expr) ? "Remove expression" : "Expression", (_, seq) =>
    {
        if (seq.Find(clipId) is not (Track, Clip c) || prop == Prop.Speed) return false;
        if (string.IsNullOrWhiteSpace(expr)) return c.Expressions.Remove(prop);
        if (c.Expressions.TryGetValue(prop, out var old) && old == expr) return false;
        c.Expressions[prop] = expr.Trim();
        return true;
    }, "expr:" + clipId + prop);

    /// <summary>Turns corner pin on (starting from where the layer's corners are now) or off.</summary>
    public bool SetCornerPin(Guid clipId, bool on) => Execute(on ? "Corner pin" : "Corner pin off", (_, seq) =>
    {
        if (seq.Find(clipId) is not (Track, Clip c) || c.CornerPin == on) return false;
        if (on)
        {
            c.CornerPin = false;
            var l = FrameEvaluator.ClipLayer(seq, c, Math.Clamp(Playhead, c.Start, c.End - 1), 0, Project.FindMedia);
            if (l == null) return false;
            var corners = new[] { (0.0, 0.0), (l.ContentW, 0.0), (l.ContentW, l.ContentH), (0.0, l.ContentH) };
            for (int i = 0; i < 4; i++)
            {
                var (x, y) = l.Transform.Apply(corners[i].Item1, corners[i].Item2);
                if (!Animation.IsAnimated(c, Prop.PinX(i))) Animation.SetBase(c, Prop.PinX(i), Math.Round(x, 1));
                if (!Animation.IsAnimated(c, Prop.PinY(i))) Animation.SetBase(c, Prop.PinY(i), Math.Round(y, 1));
            }
        }
        c.CornerPin = on;
        return true;
    });

    /// <summary>
    /// AutoCut: lays the given clips on the main track, cut on the music's beats (every <paramref name="beatsPerCut"/> beats),
    /// with the music underneath. Each shot uses a different part of its video; pictures can be any length.
    /// Appends after whatever is already on the main track. Returns the number of shots placed.
    /// </summary>
    public int AutoCut(IReadOnlyList<Guid> mediaIds, Guid musicId, IReadOnlyList<double> beats, int beatsPerCut, TransitionType? transition = null)
    {
        int placed = 0;
        Execute("AutoCut", (ed, seq) =>
        {
            var music = Project.FindMedia(musicId);
            var shots = mediaIds.Select(Project.FindMedia).Where(m => m is { HasVideo: true }).Select(m => m!).ToList();
            var main = seq.MainTrack;
            if (music == null || shots.Count == 0 || main == null || main.Locked) return false;
            long start = main.End;
            long musicLen = music.Duration;
            // Cut points: the beat grid, every N beats, starting at 0.
            var cuts = new List<long> { 0 };
            var grid = beats.Where(b => b > 0.05).Select(Flicks.FromSeconds).Where(t => t < musicLen).ToList();
            for (int i = Math.Max(1, beatsPerCut) - 1; i < grid.Count; i += Math.Max(1, beatsPerCut)) cuts.Add(grid[i]);
            if (cuts.Count < 2) for (long t = Flicks.FromSeconds(2); t < musicLen; t += Flicks.FromSeconds(2)) cuts.Add(t); // no beat found: every 2 s
            cuts.Add(musicLen);
            cuts = cuts.Distinct().OrderBy(t => t).ToList();
            int next = 0;
            for (int k = 0; k + 1 < cuts.Count; k++)
            {
                long len = seq.Rate.Snap(cuts[k + 1]) - seq.Rate.Snap(cuts[k]);
                if (len < seq.Rate.FrameDuration * 2) continue;
                // The next shot that is long enough (pictures always are).
                MediaAsset? m = null;
                for (int tries = 0; tries < shots.Count; tries++)
                {
                    var cand = shots[(next + tries) % shots.Count];
                    if (cand.IsStill || cand.Duration >= len) { m = cand; next = (next + tries + 1) % shots.Count; break; }
                }
                if (m == null) continue;
                var c = ed.CreateClip(m, start + seq.Rate.Snap(cuts[k]));
                c.Duration = len;
                if (!m.IsStill)
                {
                    // A different moment each time the same video comes back.
                    double frac = (placed * 0.381966) % 1;
                    c.SourceIn = seq.Rate.Snap((long)((m.Duration - len) * frac));
                }
                else AnimationPresets.Apply(c, "zoom", AnimPhase.In, len / 3, seq.Width, seq.Height); // gentle move on stills
                if (transition is TransitionType tt && placed > 0 && placed % 4 == 0)
                    c.TransitionIn = new Transition { Type = tt, Duration = Math.Min(len / 2, Flicks.FromSeconds(0.4)) };
                if (ed.Insert(main, c, ripple: false)) placed++;
            }
            if (placed == 0) return false;
            var song = ed.CreateClip(music, start);
            song.Duration = Math.Min(musicLen, main.End - start);
            song.FadeOut = Math.Min(Flicks.FromSeconds(1.5), song.Duration / 4);
            ed.Insert(ed.FindOrCreateFreeTrack(TrackKind.Audio, song.Start, song.End, skipMain: true), song, ripple: false);
            return true;
        });
        return placed;
    }

    /// <summary>Crops the clip by fractions of its own size from each side (0 = no crop). All zero removes the crop.</summary>
    public bool SetCrop(Guid clipId, double left, double top, double right, double bottom) => Execute("Crop", (_, seq) =>
    {
        if (seq.Find(clipId) is not (Track, Clip c)) return false;
        left = Math.Clamp(left, 0, 0.95); top = Math.Clamp(top, 0, 0.95);
        right = Math.Clamp(right, 0, 0.95 - left); bottom = Math.Clamp(bottom, 0, 0.95 - top);
        c.Masks.RemoveAll(m => m.IsCrop);
        if (left + top + right + bottom > 1e-6)
            c.Masks.Insert(0, new Mask { IsCrop = true, Shape = MaskShape.Rectangle, X = left, Y = top, W = 1 - left - right, H = 1 - top - bottom, Feather = 0 });
        return true;
    }, "crop:" + clipId);

    /// <summary>Saves the given clips (with their media) as a template.</summary>
    public Persistence.ClipTemplate MakeTemplate(IEnumerable<Guid> clipIds, string name)
    {
        var found = clipIds.Select(id => Sequence.Find(id)).Where(f => f != null).Select(f => f!.Value).ToList();
        var t = new Persistence.ClipTemplate { Name = name };
        if (found.Count == 0) return t;
        long start = found.Min(f => f.Clip.Start);
        var rows = found.Select(f => Sequence.Tracks.IndexOf(f.Track)).Distinct().OrderBy(x => x).ToList();
        foreach (var (tr, c) in found)
        {
            var cc = c.Clone();
            cc.Start -= start;
            t.Clips.Add(new Persistence.TemplateClip { Row = rows.IndexOf(Sequence.Tracks.IndexOf(tr)), Clip = cc });
        }
        t.Media = found.Where(f => !f.Clip.IsGenerated).Select(f => Project.FindMedia(f.Clip.MediaId)).Where(m => m != null).Select(m => m!.Clone()).DistinctBy(m => m.Id).ToList();
        return t;
    }

    /// <summary>Inserts a template at the playhead on free tracks (one undo step). Returns the new clips.</summary>
    public List<Clip> InsertTemplate(Persistence.ClipTemplate t)
    {
        var made = new List<Clip>();
        // Media: reuse what's already in the project (same file), otherwise add it.
        var mediaMap = new Dictionary<Guid, Guid>();
        foreach (var m in t.Media)
        {
            var have = Project.Media.FirstOrDefault(x => string.Equals(x.Path, m.Path, StringComparison.OrdinalIgnoreCase));
            if (have == null) { have = m.Clone(); have.Id = Guid.NewGuid(); AddMedia(have); }
            mediaMap[m.Id] = have.Id;
        }
        Execute("Insert " + t.Name, (ed, seq) =>
        {
            long at = seq.Rate.Snap(Playhead);
            var ids = t.Clips.ToDictionary(x => x.Clip.Id, _ => Guid.NewGuid());
            foreach (var row in t.Clips.GroupBy(x => x.Row).OrderBy(g => g.Key))
            {
                var clips = row.Select(x => x.Clip).ToList();
                long lo = at + clips.Min(c => c.Start), hi = at + clips.Max(c => c.End);
                var kind = clips.Any(c => !c.IsGenerated && t.Media.FirstOrDefault(m => m.Id == c.MediaId)?.Kind == MediaKind.Audio) ? TrackKind.Audio : TrackKind.Video;
                var track = ed.FindOrCreateFreeTrack(kind, lo, hi, skipMain: true);
                foreach (var src in clips.OrderBy(c => c.Start))
                {
                    var c = src.Clone();
                    c.Id = ids[src.Id];
                    c.Start = at + src.Start;
                    if (!c.IsGenerated && mediaMap.TryGetValue(c.MediaId, out var mid)) c.MediaId = mid;
                    if (c.ParentId is Guid p) c.ParentId = ids.TryGetValue(p, out var np) ? np : null;
                    if (ed.Insert(track, c, ripple: false)) made.Add(c);
                }
            }
            return made.Count > 0;
        });
        return made;
    }

    /// <summary>Puts a video clip's sound on its own audio track (same timing) and mutes the video.</summary>
    public Clip? ExtractAudio(Guid clipId)
    {
        Clip? made = null;
        Execute("Extract audio", (ed, seq) =>
        {
            if (seq.Find(clipId) is not (Track { Kind: TrackKind.Video }, Clip c) || Project.FindMedia(c.MediaId) is not { HasAudio: true }) return false;
            var a = c.Clone();
            a.Id = Guid.NewGuid();
            a.Effects.Clear(); a.Masks.Clear(); a.TransitionIn = null; a.ParentId = null; a.Background = BackgroundFill.None;
            foreach (var p in a.Keyframes.Keys.Where(k => k is not (Prop.Volume or Prop.Speed)).ToList()) a.Keyframes.Remove(p);
            var track = ed.FindOrCreateFreeTrack(TrackKind.Audio, a.Start, a.End, skipMain: true);
            if (!ed.Insert(track, a, ripple: false)) return false;
            c.Volume = 0; c.Keyframes.Remove(Prop.Volume); c.Expressions.Remove(Prop.Volume);
            made = a;
            return true;
        });
        return made;
    }

    public enum SplitLayout { SideBySide, Stacked, ThreeColumns, Grid2x2, BigAndSmall }

    /// <summary>
    /// Arranges the video clips visible at the playhead (bottom track first) into a split-screen layout:
    /// each fills its cell and is cropped to it.
    /// </summary>
    public int ApplySplitScreen(SplitLayout layout)
    {
        int n = 0;
        Execute("Split screen", (_, seq) =>
        {
            long t = Playhead;
            var clips = seq.VideoTracks.Where(tr => !tr.Locked && !tr.Hidden).Select(tr => tr.ClipAt(t)).Where(c => c is { Kind: ClipKind.Media }).Select(c => c!).ToList();
            var cells = layout switch
            {
                SplitLayout.SideBySide => new[] { (0.0, 0.0, 0.5, 1.0), (0.5, 0.0, 0.5, 1.0) },
                SplitLayout.Stacked => new[] { (0.0, 0.0, 1.0, 0.5), (0.0, 0.5, 1.0, 0.5) },
                SplitLayout.ThreeColumns => new[] { (0.0, 0.0, 1 / 3.0, 1.0), (1 / 3.0, 0.0, 1 / 3.0, 1.0), (2 / 3.0, 0.0, 1 / 3.0, 1.0) },
                SplitLayout.Grid2x2 => new[] { (0.0, 0.0, 0.5, 0.5), (0.5, 0.0, 0.5, 0.5), (0.0, 0.5, 0.5, 0.5), (0.5, 0.5, 0.5, 0.5) },
                _ => new[] { (0.0, 0.0, 1.0, 1.0), (0.62, 0.06, 0.32, 0.32) }, // picture in picture
            };
            double W = seq.Width, H = seq.Height;
            for (int i = 0; i < Math.Min(cells.Length, clips.Count); i++)
            {
                var c = clips[i];
                var m = Project.FindMedia(c.MediaId);
                if (m == null || m.Width <= 0) continue;
                var (cx, cy, cw, ch) = cells[i];
                double fit = Math.Min(W / m.Width, H / m.Height);
                double cellW = cw * W, cellH = ch * H;
                double s = Math.Max(cellW / (m.Width * fit), cellH / (m.Height * fit));
                foreach (var p in new[] { Prop.X, Prop.Y, Prop.Scale, Prop.Rotation }) c.Keyframes.Remove(p);
                c.Scale = s; c.Rotation = 0; c.AnchorX = c.AnchorY = 0.5;
                c.X = (cx + cw / 2) * W - W / 2; c.Y = (cy + ch / 2) * H - H / 2;
                double dispW = m.Width * fit * s, dispH = m.Height * fit * s;
                double padX = Math.Max(0, (dispW - cellW) / 2 / dispW), padY = Math.Max(0, (dispH - cellH) / 2 / dispH);
                c.Masks.RemoveAll(x => x.IsCrop);
                if (padX + padY > 1e-6) c.Masks.Insert(0, new Mask { IsCrop = true, Shape = MaskShape.Rectangle, X = padX, Y = padY, W = 1 - 2 * padX, H = 1 - 2 * padY, Feather = 0 });
                n++;
            }
            return n > 0;
        });
        return n;
    }

    /// <summary>Applies a one-click filter (look) to a clip, replacing its previous filter; null removes it.</summary>
    public bool ApplyFilter(Guid clipId, string? filterId) => Execute(filterId == null ? "Remove filter" : "Filter: " + filterId, (_, seq) =>
    {
        if (seq.Find(clipId) is not (Track, Clip c)) return false;
        FilterPresets.Apply(c, filterId);
        return true;
    });

    /// <summary>Applies a CapCut-style In/Out/Loop animation preset (replacing the previous one in that slot).</summary>
    public bool ApplyAnimation(Guid clipId, string presetId, AnimPhase phase, double seconds) =>
        Execute($"Animation: {presetId}", (_, seq) =>
        {
            if (seq.Find(clipId) is not (Track, Clip c)) return false;
            AnimationPresets.Apply(c, presetId, phase, seq.Rate.Snap(Flicks.FromSeconds(seconds)), seq.Width, seq.Height);
            return true;
        });

    public bool ClearAnimation(Guid clipId, AnimPhase phase, double seconds) => Execute("Remove animation", (_, seq) =>
    {
        if (seq.Find(clipId) is not (Track, Clip c)) return false;
        AnimationPresets.Clear(c, phase, Flicks.FromSeconds(seconds));
        return true;
    });

    // ------------------------------------------------------------------ stand-alone motion animators

    /// <summary>Adds a motion animator (head bob, pulse, sway…) with its default settings; returns its id.</summary>
    public Guid? AddAnimator(Guid clipId, AnimatorType type)
    {
        Animator? made = null;
        Execute($"Add {AnimatorCatalog.DisplayName(type)}", (_, seq) =>
        {
            if (seq.Find(clipId) is not (Track, Clip c)) return false;
            made = Animator.Create(type);
            c.Animators.Add(made);
            return true;
        });
        return made is null ? null : clipId; // the clip is the handle; animators are addressed by index
    }

    public bool RemoveAnimator(Guid clipId, int index) => Execute("Remove animator", (_, seq) =>
    {
        if (seq.Find(clipId) is not (Track, Clip c) || index < 0 || index >= c.Animators.Count) return false;
        c.Animators.RemoveAt(index);
        return true;
    });

    public bool ToggleAnimator(Guid clipId, int index, bool on) => Execute(on ? "Enable animator" : "Disable animator", (_, seq) =>
    {
        if (seq.Find(clipId) is not (Track, Clip c) || index < 0 || index >= c.Animators.Count) return false;
        c.Animators[index].Enabled = on;
        return true;
    });

    /// <summary>Changes one slider of one animator. Coalesces while dragging via <paramref name="mergeKey"/>.</summary>
    public bool SetAnimatorParam(Guid clipId, int index, string name, double value) => Execute("Adjust animator", (_, seq) =>
    {
        if (seq.Find(clipId) is not (Track, Clip c) || index < 0 || index >= c.Animators.Count) return false;
        c.Animators[index].Params[name] = value;
        return true;
    }, mergeKey: $"anim:{clipId}:{index}:{name}");

    /// <summary>Adds a one-click "look": a tuned stack of animators.</summary>
    /// <summary>Applies a one-click text style to a text clip (keeps its words). Returns false if not a text clip.</summary>
    public bool ApplyTitlePreset(Guid clipId, string presetId) => Execute("Text style: " + presetId, (_, seq) =>
    {
        if (seq.Find(clipId) is not (Track, Clip c) || c.Text is null || TitlePresets.Find(presetId) is null) return false;
        TitlePresets.Apply(c.Text, presetId);
        return true;
    });

    /// <summary>Adds a new styled title at the playhead.</summary>
    public Clip? AddTitle(string presetId, string? words = null)
    {
        var c = AddGenerated(ClipKind.Text, init: cl =>
        {
            cl.Text ??= new TextLayer();
            if (words != null) cl.Text.Text = words;
            TitlePresets.Apply(cl.Text, presetId);
        });
        return c;
    }

    public bool AddAnimatorCombo(Guid clipId, string comboId) => Execute("Add look", (_, seq) =>
    {
        if (seq.Find(clipId) is not (Track, Clip c) || AnimatorCombos.Find(comboId) is not { } combo) return false;
        c.Animators.AddRange(AnimatorCombos.Build(combo));
        return true;
    });

    public bool ClearAnimators(Guid clipId) => Execute("Remove all animators", (_, seq) =>
    {
        if (seq.Find(clipId) is not (Track, Clip c) || c.Animators.Count == 0) return false;
        c.Animators.Clear();
        return true;
    });

    public bool SetAnimatorReactive(Guid clipId, int index, bool on) => Execute(on ? "React to audio" : "Stop reacting", (_, seq) =>
    {
        if (seq.Find(clipId) is not (Track, Clip c) || index < 0 || index >= c.Animators.Count) return false;
        c.Animators[index].Reactive = on;
        return true;
    });

    public bool SetAnimatorSensitivity(Guid clipId, int index, double value) => Execute("Audio sensitivity", (_, seq) =>
    {
        if (seq.Find(clipId) is not (Track, Clip c) || index < 0 || index >= c.Animators.Count) return false;
        c.Animators[index].Sensitivity = value;
        return true;
    }, mergeKey: $"animsens:{clipId}:{index}");

    // ------------------------------------------------------------------ keyframes on the timeline

    /// <summary>Clip-local times that hold at least one keyframe (any property), sorted.</summary>
    public static List<long> KeyTimes(Clip c) =>
        c.Keyframes.Values.SelectMany(k => k).Select(k => k.Time).Where(t => t >= 0 && t <= c.Duration).Distinct().OrderBy(t => t).ToList();

    /// <summary>Moves every keyframe at <paramref name="from"/> to <paramref name="to"/> (clip-local), replacing any already there.</summary>
    public bool MoveKeyTime(Guid clipId, long from, long to, string? mergeKey = null) => Execute("Move keyframes", (_, seq) =>
    {
        if (seq.Find(clipId) is not (Track, Clip c)) return false;
        to = Math.Clamp(seq.Rate.Snap(to), 0, c.Duration);
        if (to == from) return false;
        bool any = false;
        foreach (var keys in c.Keyframes.Values)
        {
            var k = keys.FirstOrDefault(x => x.Time == from);
            if (k == null) continue;
            keys.RemoveAll(x => x.Time == to && x != k);
            k.Time = to;
            keys.Sort((a, b) => a.Time.CompareTo(b.Time));
            any = true;
        }
        return any;
    }, mergeKey);

    public bool SetEasingAt(Guid clipId, long time, EasingKind easing) => Execute("Easing: " + easing, (_, seq) =>
    {
        if (seq.Find(clipId) is not (Track, Clip c)) return false;
        bool any = false;
        foreach (var k in c.Keyframes.Values.SelectMany(x => x).Where(x => x.Time == time)) { k.Easing = easing; any = true; }
        return any;
    });

    public bool DeleteKeysAt(Guid clipId, long time) => Execute("Delete keyframes", (_, seq) =>
    {
        if (seq.Find(clipId) is not (Track, Clip c)) return false;
        int n = 0;
        foreach (var keys in c.Keyframes.Values) n += keys.RemoveAll(k => k.Time == time);
        foreach (var p in c.Keyframes.Where(kv => kv.Value.Count == 0).Select(kv => kv.Key).ToList()) c.Keyframes.Remove(p);
        return n > 0;
    });

    private List<(string Prop, Keyframe Key)>? _keyClipboard;
    public bool HasCopiedKeys => _keyClipboard is { Count: > 0 };

    /// <summary>Copies the keyframes at one time (all properties) for pasting elsewhere.</summary>
    public int CopyKeysAt(Guid clipId, long time)
    {
        if (Sequence.Find(clipId) is not (Track, Clip c)) return 0;
        _keyClipboard = c.Keyframes.SelectMany(kv => kv.Value.Where(k => k.Time == time).Select(k => (kv.Key, k.Clone()))).ToList();
        return _keyClipboard.Count;
    }

    /// <summary>Pastes copied keyframes at the playhead on the given clip (properties that don't exist there are skipped).</summary>
    public bool PasteKeys(Guid clipId) => _keyClipboard is { Count: > 0 } clip && Execute("Paste keyframes", (_, seq) =>
    {
        if (seq.Find(clipId) is not (Track, Clip c)) return false;
        long lt = Math.Clamp(seq.Rate.Snap(Playhead - c.Start), 0, c.Duration);
        foreach (var (prop, k) in clip)
        {
            if (prop.StartsWith("fx.") && !Animation.TryEffectParam(c, prop, out Effect _, out string _)) continue;
            var nk = Animation.SetKey(c, prop, lt, k.Value, 0);
            nk.Easing = k.Easing; nk.X1 = k.X1; nk.Y1 = k.Y1; nk.X2 = k.X2; nk.Y2 = k.Y2;
        }
        return true;
    });

    /// <summary>Moves the playhead to the selected clip's next (+1) or previous (−1) keyframe.</summary>
    public bool JumpToKeyframe(int dir)
    {
        if (Selected is not (Track, Clip c)) return false;
        long lt = Playhead - c.Start;
        var times = KeyTimes(c);
        long? t = dir > 0 ? times.Where(x => x > lt).Select(x => (long?)x).FirstOrDefault() : times.Where(x => x < lt).Select(x => (long?)x).LastOrDefault();
        if (t == null) return false;
        SetPlayhead(c.Start + t.Value);
        return true;
    }

    // ------------------------------------------------------------------ markers

    public Marker? AddMarker(long? at = null, string label = "", string color = "#FFC83D")
    {
        Marker? m = null;
        Execute("Add marker", (_, seq) =>
        {
            long t = seq.Rate.Snap(Math.Max(0, at ?? Playhead));
            if (seq.Markers.Any(x => x.Time == t)) return false;
            seq.Markers.Add(m = new Marker(t, label, color));
            seq.Markers.Sort((a, b) => a.Time.CompareTo(b.Time));
            return true;
        });
        return m;
    }

    /// <summary>Adds many markers at once (beat detection) as one undo step; skips times that already have one.</summary>
    public int AddMarkers(IEnumerable<long> times, string label, string color)
    {
        int n = 0;
        Execute("Add beat markers", (_, seq) =>
        {
            var have = seq.Markers.Select(x => x.Time).ToHashSet();
            foreach (var t0 in times)
            {
                long t = seq.Rate.Snap(Math.Max(0, t0));
                if (have.Add(t)) { seq.Markers.Add(new Marker(t, label, color)); n++; }
            }
            seq.Markers.Sort((a, b) => a.Time.CompareTo(b.Time));
            return n > 0;
        });
        return n;
    }

    public bool RemoveMarker(Guid id) => Execute("Remove marker", (_, seq) => seq.Markers.RemoveAll(m => m.Id == id) > 0);
    public bool ClearMarkers() => Execute("Clear markers", (_, seq) => { int n = seq.Markers.Count; seq.Markers.Clear(); return n > 0; });

    /// <summary>Jumps the playhead to the next (+1) or previous (−1) marker.</summary>
    public bool JumpToMarker(int direction)
    {
        var m = direction > 0 ? Sequence.Markers.FirstOrDefault(x => x.Time > Playhead) : Sequence.Markers.LastOrDefault(x => x.Time < Playhead);
        if (m == null) return false;
        SetPlayhead(m.Time);
        return true;
    }

    // ------------------------------------------------------------------ parenting and precomps

    /// <summary>Links a clip to a parent (null object or any layer). Pass null to unlink. Refuses loops.</summary>
    public bool SetParent(Guid childId, Guid? parentId) => Execute(parentId == null ? "Unparent" : "Parent", (_, seq) =>
    {
        if (seq.Find(childId) is not (Track, Clip child)) return false;
        if (parentId is not Guid pid) { if (child.ParentId == null) return false; child.ParentId = null; return true; }
        if (pid == childId || seq.Find(pid) is not (Track, Clip parent)) return false;
        for (var p = parent; p.ParentId is Guid up; ) // no cycles
        {
            if (up == childId) return false;
            if (seq.Find(up) is not (Track, Clip next)) break;
            p = next;
        }
        long lt = Math.Clamp(Playhead - parent.Start, 0, Math.Max(0, parent.Duration - 1));
        child.ParentId = pid;
        child.ParentRestX = Animation.Value(parent, Prop.X, lt);
        child.ParentRestY = Animation.Value(parent, Prop.Y, lt);
        child.ParentRestRotation = Animation.Value(parent, Prop.Rotation, lt);
        child.ParentRestScale = Animation.Value(parent, Prop.Scale, lt);
        return true;
    });

    /// <summary>
    /// Moves the given video clips into a new composition and puts one precomp clip in their place
    /// (on the lowest of their tracks). Returns the precomp clip.
    /// </summary>
    public Clip? Precompose(IReadOnlyCollection<Guid> clipIds, string? name = null)
    {
        Clip? made = null;
        Execute("Precompose", (ed, seq) =>
        {
            var found = clipIds.Select(id => seq.Find(id)).Where(f => f is (Track { Kind: TrackKind.Video }, Clip)).Select(f => f!.Value).ToList();
            if (found.Count == 0) return false;
            long from = found.Min(f => f.Clip.Start), to = found.Max(f => f.Clip.End);
            var comp = new Sequence
            {
                Name = name ?? $"Precomp {Root.Compositions.Count + 1}", Width = seq.Width, Height = seq.Height, Rate = seq.Rate,
                Background = seq.Background, Magnetic = false,
            };
            var order = seq.Tracks.Where(t => found.Any(f => f.Track == t)).ToList(); // bottom → top, like the timeline
            foreach (var tr in order)
            {
                var nt = new Track { Kind = TrackKind.Video, Name = tr.Name };
                foreach (var (t, c) in found.Where(f => f.Track == tr).OrderBy(f => f.Clip.Start))
                {
                    var moved = c.Clone();
                    moved.Start -= from;
                    if (moved.ParentId is Guid p && !found.Any(f => f.Clip.Id == p)) moved.ParentId = null; // parent stayed outside
                    nt.Clips.Add(moved);
                    t.Clips.Remove(c);
                }
                comp.Tracks.Add(nt);
            }
            Root.Compositions.Add(comp);
            var host = order[0];
            made = new Clip { Kind = ClipKind.Precomp, CompId = comp.Id, Name = comp.Name, Start = from, Duration = to - from };
            return ed.Insert(host, made, ripple: false);
        });
        if (made != null) Select(made.Id);
        return made;
    }

    /// <summary>Opens a composition in the timeline (double-click a precomp).</summary>
    public bool OpenComp(Guid compId)
    {
        if (Root.FindComp(compId) == null) return false;
        ActiveCompId = compId;
        SelectedClipId = null;
        Playhead = 0;
        Raise(SessionChange.All);
        return true;
    }

    /// <summary>Back to the main sequence.</summary>
    public void CloseComp()
    {
        if (ActiveCompId == null) return;
        ActiveCompId = null;
        SelectedClipId = null;
        Playhead = 0;
        Raise(SessionChange.All);
    }

    // ------------------------------------------------------------------ batch tools (Phase 3)

    /// <summary>Adds caption text clips on one new track as a single undo step.</summary>
    public int AddCaptions(IReadOnlyList<(string Text, long Start, long End)> caps, Action<Clip, int> style)
    {
        if (caps.Count == 0) return 0;
        int n = 0;
        Execute("Add captions", (ed, seq) =>
        {
            long lo = caps.Min(c => c.Start), hi = caps.Max(c => c.End);
            var track = ed.FindOrCreateFreeTrack(TrackKind.Video, Math.Max(0, lo), hi, skipMain: true);
            foreach (var (idx, (text, s0, e0)) in caps.Select((c, i) => (i, c)).OrderBy(x => x.c.Start))
            {
                long s = seq.Rate.Snap(Math.Max(0, s0)), e = seq.Rate.Snap(e0);
                if (track.Clips.LastOrDefault() is { } prev && prev.End > s) s = prev.End;
                if (e - s < seq.Rate.FrameDuration) continue;
                var c = new Clip { Kind = ClipKind.Text, Start = s, Duration = e - s, Name = text.Length > 24 ? text[..24] + "…" : text, Text = new TextLayer { Text = text } };
                style(c, idx);
                if (ed.Insert(track, c, ripple: false)) n++;
            }
            return n > 0;
        });
        return n;
    }

    /// <summary>Splits every unlocked video clip at the given times (beat sync, scene cuts) as one undo step.</summary>
    public int SplitAtTimes(IEnumerable<long> times, Guid? onlyClip = null)
    {
        int n = 0;
        var list = times.Distinct().OrderBy(t => t).ToList();
        Execute(onlyClip == null ? "Cut to the beat" : "Split at scenes", (ed, seq) =>
        {
            foreach (var t in list)
            {
                long ts = seq.Rate.Snap(t);
                foreach (var tr in seq.Tracks.Where(tr => !tr.Locked && tr.Kind == TrackKind.Video))
                    foreach (var c in tr.Clips.Where(c => c.Start < ts && ts < c.End && (onlyClip == null ? tr == seq.MainTrack : c.Id == onlyClip || c.MediaId == onlyClip)).ToList())
                        if (ed.Split(tr, c, ts) is { } r) { n++; if (onlyClip != null) onlyClip = r.Id; }
            }
            return n > 0;
        });
        return n;
    }
}

/// <summary>Immutable-by-convention copy of what renderers need.</summary>
public sealed record RenderSnapshot(Sequence Sequence, IReadOnlyDictionary<Guid, MediaAsset> Media)
{
    public MediaAsset? FindMedia(Guid id) => Media.TryGetValue(id, out var m) ? m : null;
    /// <summary>Nested compositions, for precomp layers.</summary>
    public IReadOnlyDictionary<Guid, Sequence> Comps { get; init; } = new Dictionary<Guid, Sequence>();
    public Sequence? FindComp(Guid id) => Comps.TryGetValue(id, out var c) ? c : null;
}
