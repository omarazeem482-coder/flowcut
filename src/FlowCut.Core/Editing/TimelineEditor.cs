using FlowCut.Core.Model;
using FlowCut.Core.Time;

namespace FlowCut.Core.Editing;

/// <summary>
/// Pure edit operations on a <see cref="Sequence"/>. Every method validates against
/// source handles, neighbours and the one-frame minimum, and returns false (changing
/// nothing) when an edit is impossible. Undo and the magnetic main track are handled
/// one level up in <see cref="EditorSession"/>.
/// </summary>
public sealed class TimelineEditor
{
    private readonly Sequence _seq;
    private readonly Func<Guid, MediaAsset?> _media;

    public TimelineEditor(Sequence sequence, Func<Guid, MediaAsset?> mediaLookup)
    {
        _seq = sequence;
        _media = mediaLookup;
    }

    public long MinDuration => _seq.Rate.FrameDuration;
    public static readonly long DefaultStillDuration = 5 * Flicks.PerSecond;

    // ------------------------------------------------------------------ bounds

    /// <summary>Source length available for the clip's media (long.MaxValue for stills).</summary>
    private long MediaLength(Clip c)
    {
        if (c.IsGenerated || c.Speed <= 0 || Animation.IsAnimated(c, Prop.Speed)) return long.MaxValue; // freeze frames and ramps can run any length
        var m = _media(c.MediaId);
        return m == null || m.IsStill || m.Duration <= 0 ? long.MaxValue : m.Duration;
    }

    /// <summary>Longest timeline duration the clip can have from its current SourceIn.</summary>
    public long MaxDuration(Clip c)
    {
        long len = MediaLength(c);
        if (len == long.MaxValue) return long.MaxValue;
        // Reversed clips grow towards the start of the source; forward clips towards the end.
        long room = c.Reverse ? c.SourceIn + c.SourceLength : len - c.SourceIn;
        return (long)Math.Floor(room / c.Speed);
    }

    // ------------------------------------------------------------------ create

    public static bool KindFits(TrackKind track, MediaAsset m) =>
        track == TrackKind.Audio ? m.Kind == MediaKind.Audio : m.Kind != MediaKind.Audio;

    public Clip CreateClip(MediaAsset m, long start)
    {
        long dur = m.IsStill || m.Duration <= 0 ? DefaultStillDuration : m.Duration;
        return new Clip { MediaId = m.Id, Start = _seq.Rate.Snap(Math.Max(0, start)), Duration = Math.Max(MinDuration, dur) };
    }

    /// <summary>Places a clip on a track. With <paramref name="ripple"/>, later clips move right to make room.</summary>
    public bool Insert(Track track, Clip clip, bool ripple)
    {
        if (track.Locked) return false;
        if (ripple)
        {
            // If we land inside a clip, insert at that clip's start instead of splitting it.
            var hit = track.Clips.FirstOrDefault(c => c.Start < clip.Start && clip.Start < c.End);
            if (hit != null) clip.Start = hit.Start;
            foreach (var c in track.Clips.Where(c => c.Start >= clip.Start)) c.Start += clip.Duration;
        }
        else if (track.Overlaps(clip.Start, clip.End)) return false;
        track.Clips.Add(clip);
        track.Sort();
        return true;
    }

    /// <summary>First track of the right kind that has room, creating one if needed.</summary>
    public Track FindOrCreateFreeTrack(TrackKind kind, long start, long end, bool skipMain)
    {
        var main = _seq.MainTrack;
        foreach (var t in _seq.Tracks.Where(t => t.Kind == kind && !t.Locked))
        {
            if (skipMain && t == main) continue;
            if (!t.Overlaps(start, end)) return t;
        }
        return AddTrack(kind);
    }

    public Track AddTrack(TrackKind kind)
    {
        int n = _seq.Tracks.Count(t => t.Kind == kind) + 1;
        var t = new Track { Kind = kind, Name = kind == TrackKind.Video ? $"Video {n}" : $"Audio {n}" };
        if (kind == TrackKind.Video)
        {
            int i = _seq.Tracks.FindLastIndex(x => x.Kind == TrackKind.Video);
            _seq.Tracks.Insert(i + 1, t);
        }
        else _seq.Tracks.Add(t);
        return t;
    }

    // ------------------------------------------------------------------ split

    /// <summary>Cuts a clip at timeline time t. Returns the new right-hand clip.</summary>
    public Clip? Split(Track track, Clip clip, long t)
    {
        if (track.Locked) return null;
        t = _seq.Rate.Snap(t);
        if (t - clip.Start < MinDuration || clip.End - t < MinDuration) return null;
        long lt = t - clip.Start;
        var right = clip.Clone();
        right.Id = Guid.NewGuid();
        right.Start = t;
        right.Duration = clip.End - t;
        right.TransitionIn = null;
        right.FadeIn = 0;
        Animation.ShiftKeys(right, -lt);
        if (clip.Reverse)
        {
            // Reversed: the left part plays the END of the source range.
            right.SourceIn = clip.SourceIn;
            clip.Duration = lt;
            clip.SourceIn = right.SourceIn + right.SourceLength;
        }
        else
        {
            right.SourceIn = clip.SourceTimeAt(t);
            clip.Duration = lt;
        }
        clip.FadeOut = 0;
        track.Clips.Add(right);
        track.Sort();
        return right;
    }

    /// <summary>Cuts every unlocked track at t (the C / blade tool across all tracks).</summary>
    public int SplitAll(long t)
    {
        int n = 0;
        foreach (var tr in _seq.Tracks.Where(x => !x.Locked))
        {
            var c = tr.ClipAt(t);
            if (c != null && Split(tr, c, t) != null) n++;
        }
        return n;
    }

    // ------------------------------------------------------------------ delete

    public bool Lift(Track track, Clip clip)
    {
        if (track.Locked) return false;
        bool removed = track.Clips.Remove(clip);
        var next = removed ? track.Clips.FirstOrDefault(c => c.Start == clip.End) : null;
        if (next?.TransitionIn != null) next.TransitionIn = null;
        return removed;
    }

    /// <summary>Removes the clip and pulls everything after it on the same track left.</summary>
    public bool RippleDelete(Track track, Clip clip)
    {
        if (!Lift(track, clip)) return false;
        foreach (var c in track.Clips.Where(c => c.Start >= clip.End)) c.Start -= clip.Duration;
        return true;
    }

    /// <summary>Packs all clips on the track together, starting at zero.</summary>
    public void CloseGaps(Track track)
    {
        track.Sort();
        long t = 0;
        foreach (var c in track.Clips) { c.Start = t; t += c.Duration; }
    }

    /// <summary>Closes only the gap that contains time t.</summary>
    public bool CloseGapAt(Track track, long t)
    {
        track.Sort();
        long prevEnd = 0;
        foreach (var c in track.Clips)
        {
            if (c.Start > t)
            {
                if (t < prevEnd) return false;
                long gap = c.Start - prevEnd;
                if (gap <= 0) return false;
                foreach (var x in track.Clips.Where(x => x.Start >= c.Start)) x.Start -= gap;
                return true;
            }
            prevEnd = Math.Max(prevEnd, c.End);
        }
        return false;
    }

    // ------------------------------------------------------------------ trim

    /// <summary>Moves the clip's in-point to timeline time <paramref name="newStart"/>. Content stays put.</summary>
    public bool TrimStart(Track track, Clip clip, long newStart)
    {
        if (track.Locked) return false;
        newStart = _seq.Rate.Snap(newStart);
        long prevEnd = track.Clips.Where(c => c.Id != clip.Id && c.End <= clip.Start).Select(c => c.End).DefaultIfEmpty(0).Max();
        long earliestBySource = MediaLength(clip) == long.MaxValue ? long.MinValue : clip.Start - (long)Math.Floor(clip.SourceIn / clip.Speed);
        long lo = Math.Max(prevEnd, Math.Max(0, earliestBySource));
        long hi = clip.End - MinDuration;
        newStart = Math.Clamp(newStart, lo, hi);
        long d = newStart - clip.Start;
        if (d == 0) return false;
        if (!clip.Reverse) clip.SourceIn += (long)Math.Round(d * clip.Speed);
        clip.Start = newStart;
        clip.Duration -= d;
        Animation.ShiftKeys(clip, -d);
        ClampTransition(track, clip);
        return true;
    }

    /// <summary>Moves the out-point. With ripple, later clips on the track shift by the same amount.</summary>
    public bool TrimEnd(Track track, Clip clip, long newEnd, bool ripple = false)
    {
        if (track.Locked) return false;
        newEnd = _seq.Rate.Snap(newEnd);
        long nextStart = ripple ? long.MaxValue : track.Clips.Where(c => c.Id != clip.Id && c.Start >= clip.End).Select(c => c.Start).DefaultIfEmpty(long.MaxValue).Min();
        long max = MaxDuration(clip);
        long hiEnd = max == long.MaxValue ? nextStart : Math.Min(nextStart, clip.Start + max);
        newEnd = Math.Clamp(newEnd, clip.Start + MinDuration, hiEnd);
        long d = newEnd - clip.End;
        if (d == 0) return false;
        long oldEnd = clip.End;
        clip.Duration += d;
        if (clip.Reverse) clip.SourceIn = Math.Max(0, clip.SourceIn - (long)Math.Round(d * clip.Speed));
        if (ripple)
            foreach (var c in track.Clips.Where(c => c.Id != clip.Id && c.Start >= oldEnd)) c.Start += d;
        var next = track.Clips.FirstOrDefault(c => c.Start == clip.End);
        if (next != null) ClampTransition(track, next);
        return true;
    }

    // ------------------------------------------------------------------ roll / slip / slide

    /// <summary>Moves the cut between two adjacent clips; total length is unchanged.</summary>
    public bool Roll(Track track, Clip left, Clip right, long newCut)
    {
        if (track.Locked || left.End != right.Start) return false;
        newCut = _seq.Rate.Snap(newCut);
        long lo = Math.Max(left.Start + MinDuration, right.Start - (long)Math.Floor(right.SourceIn / right.Speed));
        long leftMax = MaxDuration(left);
        long hi = Math.Min(right.End - MinDuration, leftMax == long.MaxValue ? long.MaxValue : left.Start + leftMax);
        if (MediaLength(right) == long.MaxValue) lo = left.Start + MinDuration;
        newCut = Math.Clamp(newCut, lo, hi);
        long d = newCut - left.End;
        if (d == 0) return false;
        left.Duration += d;
        right.Start += d;
        right.SourceIn += (long)Math.Round(d * right.Speed);
        right.Duration -= d;
        ClampTransition(track, right);
        return true;
    }

    /// <summary>Changes which part of the source plays without moving the clip.</summary>
    public bool Slip(Clip clip, long delta)
    {
        long len = MediaLength(clip);
        if (len == long.MaxValue) return false;
        long newIn = Math.Clamp(clip.SourceIn + delta, 0, Math.Max(0, len - clip.SourceLength));
        if (newIn == clip.SourceIn) return false;
        clip.SourceIn = newIn;
        return true;
    }

    /// <summary>Moves a clip between its neighbours: the previous clip gets longer and the next one shorter, or the reverse.</summary>
    public bool Slide(Track track, Clip clip, long delta)
    {
        if (track.Locked) return false;
        var prev = track.AdjacentBefore(clip);
        var next = track.AdjacentAfter(clip);
        if (prev == null || next == null) return false;
        long prevMax = MaxDuration(prev);
        long hiByPrev = prevMax == long.MaxValue ? long.MaxValue : prevMax - prev.Duration;
        long hi = Math.Min(next.Duration - MinDuration, hiByPrev);
        long loByNext = MediaLength(next) == long.MaxValue ? long.MinValue : -(long)Math.Floor(next.SourceIn / next.Speed);
        long lo = Math.Max(-(prev.Duration - MinDuration), loByNext);
        delta = Math.Clamp(_seq.Rate.Snap(delta), lo, hi);
        if (delta == 0) return false;
        prev.Duration += delta;
        clip.Start += delta;
        next.Start += delta;
        next.SourceIn += (long)Math.Round(delta * next.Speed);
        next.Duration -= delta;
        ClampTransition(track, clip);
        ClampTransition(track, next);
        return true;
    }

    // ------------------------------------------------------------------ move

    /// <summary>Moves a clip to a track and time. Fails if the spot is taken.</summary>
    public bool Move(Track from, Clip clip, Track to, long newStart)
    {
        if (from.Locked || to.Locked || from.Kind != to.Kind) return false;
        newStart = Math.Max(0, _seq.Rate.Snap(newStart));
        if (to.Overlaps(newStart, newStart + clip.Duration, clip.Id)) return false;
        from.Clips.Remove(clip);
        clip.Start = newStart;
        to.Clips.Add(clip);
        to.Sort();
        if (from != to || clip.TransitionIn != null) ClampTransition(to, clip);
        return true;
    }

    /// <summary>
    /// Magnetic move: lifts the clip and drops it at the nearest cut on the target track,
    /// pushing later clips right (used on the magnetic main track).
    /// </summary>
    public bool MoveRipple(Track from, Clip clip, Track to, long dropTime)
    {
        if (from.Locked || to.Locked || from.Kind != to.Kind) return false;
        from.Clips.Remove(clip);
        if (from == to) CloseGaps(from);
        to.Sort();
        long insertAt = 0;
        foreach (var c in to.Clips)
        {
            if (dropTime < c.Start + c.Duration / 2) { insertAt = c.Start; break; }
            insertAt = c.End;
        }
        clip.Start = insertAt;
        clip.TransitionIn = null;
        return Insert(to, clip, ripple: true);
    }

    // ------------------------------------------------------------------ transitions

    public void SetTransition(Track track, Clip clip, Transition? tr)
    {
        clip.TransitionIn = tr?.Clone();
        ClampTransition(track, clip);
    }

    /// <summary>A transition can't be longer than either clip it touches.</summary>
    public void ClampTransition(Track track, Clip clip)
    {
        var tr = clip.TransitionIn;
        if (tr == null) return;
        long max = clip.Duration;
        var prev = track.AdjacentBefore(clip);
        if (prev != null) max = Math.Min(max, prev.Duration);
        tr.Duration = Math.Clamp(tr.Duration, MinDuration, Math.Max(MinDuration, max));
    }

    // ------------------------------------------------------------------ snapping

    /// <summary>Times a dragged clip edge can snap to: zero, the playhead and every clip edge.</summary>
    public IEnumerable<long> SnapPoints(long playhead, Guid? excludeClip)
    {
        yield return 0;
        yield return playhead;
        foreach (var m in _seq.Markers) yield return m.Time;
        foreach (var t in _seq.Tracks)
            foreach (var c in t.Clips)
            {
                if (c.Id == excludeClip) continue;
                yield return c.Start;
                yield return c.End;
            }
    }
}

public static class Snapper
{
    /// <summary>Nearest point within <paramref name="threshold"/>, or null.</summary>
    public static long? Snap(long t, IEnumerable<long> points, long threshold)
    {
        long? best = null;
        long bestD = threshold + 1;
        foreach (var p in points)
        {
            long d = Math.Abs(p - t);
            if (d < bestD) { bestD = d; best = p; }
        }
        return best;
    }

    /// <summary>Snaps a dragged clip by whichever of its edges lands closer to a point.</summary>
    public static long SnapClip(long start, long duration, IEnumerable<long> points, long threshold, out long? snappedTo)
    {
        var pts = points as IList<long> ?? points.ToList();
        var a = Snap(start, pts, threshold);
        var b = Snap(start + duration, pts, threshold);
        if (a != null && (b == null || Math.Abs(a.Value - start) <= Math.Abs(b.Value - start - duration)))
        { snappedTo = a; return a.Value; }
        if (b != null) { snappedTo = b; return b.Value - duration; }
        snappedTo = null;
        return start;
    }
}
