using FlowCut.Core.Editing;
using FlowCut.Core.Model;
using FlowCut.Core.Time;
using static FlowCut.Core.Tests.TestUtil;

namespace FlowCut.Core.Tests;

public class EditingTests
{
    private static long F => FrameRate.Fps30.FrameDuration;

    [Fact]
    public void AddToTimeline_AppendsVideoToMainTrackBackToBack()
    {
        var a = Video(4); var b = Video(6);
        var s = Session(a, b);
        s.AddToTimeline(a.Id);
        s.AddToTimeline(b.Id);
        var main = s.Sequence.MainTrack!;
        Assert.Equal(2, main.Clips.Count);
        Assert.Equal(0, main.Clips[0].Start);
        Assert.Equal(S(4), main.Clips[1].Start);
        Assert.Equal(S(10), s.Sequence.Duration);
    }

    [Fact]
    public void AddToTimeline_PutsAudioOnAudioTrackAtPlayhead()
    {
        var v = Video(10); var m = Song(30);
        var s = Session(v, m);
        s.AddToTimeline(v.Id);
        s.SetPlayhead(S(2));
        var c = s.AddToTimeline(m.Id)!;
        var (track, _) = s.Sequence.Find(c.Id)!.Value;
        Assert.Equal(TrackKind.Audio, track.Kind);
        Assert.Equal(S(2), c.Start);
    }

    [Fact]
    public void AddToTimeline_OverlayGoesToFreeTrackWhenSpotTaken()
    {
        var v = Video(10); var pic = Image();
        var s = Session(v, pic);
        s.AddToTimeline(v.Id);
        var v2 = s.Sequence.VideoTracks.ElementAt(1);
        var c1 = s.AddToTimeline(pic.Id, S(1), v2.Id)!;
        var c2 = s.AddToTimeline(pic.Id, S(2), v2.Id)!; // overlaps c1
        Assert.NotEqual(s.Sequence.Find(c1.Id)!.Value.Track.Id, s.Sequence.Find(c2.Id)!.Value.Track.Id);
        Assert.Equal(3, s.Sequence.VideoTracks.Count());
    }

    [Fact]
    public void Split_KeepsSourceContinuityAndTotalLength()
    {
        var a = Video(10);
        var s = Session(a);
        var c = s.AddToTimeline(a.Id)!;
        s.SetPlayhead(S(4));
        Assert.True(s.SplitAtPlayhead());
        var clips = s.Sequence.MainTrack!.Clips;
        Assert.Equal(2, clips.Count);
        Assert.Equal(S(4), clips[0].Duration);
        Assert.Equal(S(4), clips[1].Start);
        Assert.Equal(clips[0].SourceOut, clips[1].SourceIn);
        Assert.Equal(S(10), s.Sequence.Duration);
    }

    [Fact]
    public void Split_RefusesWithinOneFrameOfAnEdge()
    {
        var a = Video(10);
        var s = Session(a);
        s.AddToTimeline(a.Id);
        var ed = s.Editor;
        var tr = s.Sequence.MainTrack!;
        Assert.Null(ed.Split(tr, tr.Clips[0], F / 3));
    }

    [Fact]
    public void Split_MovesTransitionAndFadesToTheRightSides()
    {
        var a = Video(10);
        var s = Session(a);
        var c = s.AddToTimeline(a.Id)!;
        s.UpdateClip(c.Id, "fades", x => { x.FadeIn = S(1); x.FadeOut = S(1); });
        s.SetPlayhead(S(5));
        s.SplitAtPlayhead();
        var clips = s.Sequence.MainTrack!.Clips;
        Assert.Equal(S(1), clips[0].FadeIn);
        Assert.Equal(0, clips[0].FadeOut);
        Assert.Equal(0, clips[1].FadeIn);
        Assert.Equal(S(1), clips[1].FadeOut);
    }

    [Fact]
    public void SplitAll_CutsEveryTrackUnderThePlayhead()
    {
        var v = Video(10); var m = Song(10);
        var s = Session(v, m);
        s.AddToTimeline(v.Id);
        s.AddToTimeline(m.Id, 0);
        s.SetPlayhead(S(3));
        s.Select(null);
        Assert.True(s.SplitAtPlayhead());
        Assert.Equal(2, s.Sequence.MainTrack!.Clips.Count);
        Assert.Equal(2, s.Sequence.AudioTracks.First().Clips.Count);
    }

    [Fact]
    public void RippleDelete_PullsLaterClipsLeft()
    {
        var a = Video(3); var b = Video(4); var c = Video(5);
        var s = Session(a, b, c);
        s.SetMagnetic(false);
        s.AddToTimeline(a.Id); var cb = s.AddToTimeline(b.Id)!; s.AddToTimeline(c.Id);
        s.Select(cb.Id);
        Assert.True(s.DeleteSelected(ripple: true));
        var clips = s.Sequence.MainTrack!.Clips;
        Assert.Equal(2, clips.Count);
        Assert.Equal(S(3), clips[1].Start);
    }

    [Fact]
    public void Lift_LeavesGap_WhenNotMagnetic_AndCloseGapRemovesIt()
    {
        var a = Video(3); var b = Video(4); var c = Video(5);
        var s = Session(a, b, c);
        s.SetMagnetic(false);
        s.AddToTimeline(a.Id); var cb = s.AddToTimeline(b.Id)!; s.AddToTimeline(c.Id);
        s.Select(cb.Id);
        s.DeleteSelected(ripple: false);
        Assert.Equal(S(7), s.Sequence.MainTrack!.Clips[1].Start);
        s.SetPlayhead(S(4));
        Assert.True(s.CloseGapAtPlayhead());
        Assert.Equal(S(3), s.Sequence.MainTrack!.Clips[1].Start);
    }

    [Fact]
    public void MagneticMainTrack_NeverHasGaps()
    {
        var a = Video(3); var b = Video(4); var c = Video(5);
        var s = Session(a, b, c);
        s.AddToTimeline(a.Id); var cb = s.AddToTimeline(b.Id)!; s.AddToTimeline(c.Id);
        s.Select(cb.Id);
        s.DeleteSelected(ripple: false); // lift, but magnetic closes the gap anyway
        var clips = s.Sequence.MainTrack!.Clips;
        Assert.Equal(S(3), clips[1].Start);
        Assert.Equal(S(8), s.Sequence.Duration);
    }

    [Fact]
    public void TrimStart_CannotExtendBeforeSourceStart()
    {
        var a = Video(10);
        var s = Session(a);
        s.SetMagnetic(false);
        var c = s.AddToTimeline(a.Id, S(5), s.Sequence.VideoTracks.ElementAt(1).Id)!;
        Assert.False(s.TrimStart(c.Id, S(2))); // source already starts at 0: no handle to reveal
        Assert.True(s.TrimStart(c.Id, S(6)));
        c = s.Sequence.Find(c.Id)!.Value.Clip;
        Assert.Equal(S(6), c.Start);
        Assert.Equal(S(1), c.SourceIn);
        Assert.Equal(S(9), c.Duration);
        Assert.True(s.TrimStart(c.Id, S(1)));
        c = s.Sequence.Find(c.Id)!.Value.Clip;
        Assert.Equal(S(5), c.Start); // clamped back to source start
        Assert.Equal(0, c.SourceIn);
    }

    [Fact]
    public void TrimEnd_ClampsToMediaLengthAndNextClip()
    {
        var a = Video(10); var b = Video(5);
        var s = Session(a, b);
        s.SetMagnetic(false);
        var ca = s.AddToTimeline(a.Id)!;
        s.TrimEnd(ca.Id, S(6));
        s.AddToTimeline(b.Id, S(8), s.Sequence.MainTrack!.Id);
        s.TrimEnd(ca.Id, S(20));
        Assert.Equal(S(8), s.Sequence.Find(ca.Id)!.Value.Clip.End); // stopped by the next clip
        s.SetMagnetic(true); // ripple on main
        s.TrimEnd(ca.Id, S(20));
        Assert.Equal(S(10), s.Sequence.Find(ca.Id)!.Value.Clip.End); // stopped by media length
    }

    [Fact]
    public void RippleTrimEnd_ShiftsFollowingClips()
    {
        var a = Video(10); var b = Video(5);
        var s = Session(a, b);
        var ca = s.AddToTimeline(a.Id)!; var cb = s.AddToTimeline(b.Id)!;
        s.TrimEnd(ca.Id, S(7), ripple: true);
        Assert.Equal(S(7), s.Sequence.Find(cb.Id)!.Value.Clip.Start);
    }

    [Fact]
    public void Roll_MovesCut_KeepsTotalLength()
    {
        var a = Video(10); var b = Video(10);
        var s = Session(a, b);
        var ca = s.AddToTimeline(a.Id)!; var cb = s.AddToTimeline(b.Id)!;
        s.TrimEnd(ca.Id, S(6), ripple: true);
        long total = s.Sequence.Duration;
        Assert.True(s.Roll(ca.Id, S(8)));
        var l = s.Sequence.Find(ca.Id)!.Value.Clip; var r = s.Sequence.Find(cb.Id)!.Value.Clip;
        Assert.Equal(S(8), l.End);
        Assert.Equal(S(8), r.Start);
        Assert.Equal(S(2), r.SourceIn);
        Assert.Equal(total, s.Sequence.Duration);
        // Left clip has 10 s of media: the cut can't go past 10 s.
        s.Roll(ca.Id, S(15));
        Assert.Equal(S(10), s.Sequence.Find(ca.Id)!.Value.Clip.End);
    }

    [Fact]
    public void Slip_StaysInsideSource()
    {
        var a = Video(10);
        var s = Session(a);
        var c = s.AddToTimeline(a.Id)!;
        s.TrimEnd(c.Id, S(4), ripple: true);
        Assert.True(s.Slip(c.Id, S(3)));
        Assert.Equal(S(3), s.Sequence.Find(c.Id)!.Value.Clip.SourceIn);
        s.Slip(c.Id, S(100));
        Assert.Equal(S(6), s.Sequence.Find(c.Id)!.Value.Clip.SourceIn);
        Assert.Equal(S(4), s.Sequence.Find(c.Id)!.Value.Clip.Duration);
    }

    [Fact]
    public void Slide_AdjustsNeighbours()
    {
        var a = Video(10); var b = Video(10); var c = Video(10);
        var s = Session(a, b, c);
        var ca = s.AddToTimeline(a.Id)!; var cb = s.AddToTimeline(b.Id)!; var cc = s.AddToTimeline(c.Id)!;
        s.TrimEnd(ca.Id, S(5), ripple: true);
        s.TrimEnd(cb.Id, S(8), ripple: true);
        Assert.True(s.Slide(cb.Id, S(2)));
        var A = s.Sequence.Find(ca.Id)!.Value.Clip; var B = s.Sequence.Find(cb.Id)!.Value.Clip; var C = s.Sequence.Find(cc.Id)!.Value.Clip;
        Assert.Equal(S(7), A.End);
        Assert.Equal(S(7), B.Start);
        Assert.Equal(S(3), B.Duration);
        Assert.Equal(S(10), C.Start);
        Assert.Equal(S(2), C.SourceIn);
    }

    [Fact]
    public void Move_OntoOccupiedOverlaySpot_UsesAnotherTrack()
    {
        var v = Video(10); var p1 = Image(); var p2 = Image();
        var s = Session(v, p1, p2);
        s.AddToTimeline(v.Id);
        var t2 = s.Sequence.VideoTracks.ElementAt(1);
        var c1 = s.AddToTimeline(p1.Id, 0, t2.Id)!;
        var c2 = s.AddToTimeline(p2.Id, S(6), t2.Id)!;
        Assert.True(s.MoveClip(c2.Id, t2.Id, S(1)));
        Assert.NotEqual(t2.Id, s.Sequence.Find(c2.Id)!.Value.Track.Id);
        Assert.Equal(S(1), s.Sequence.Find(c2.Id)!.Value.Clip.Start);
    }

    [Fact]
    public void Move_OnMagneticMainTrack_ReordersClips()
    {
        var a = Video(2, "a"); var b = Video(3, "b"); var c = Video(4, "c");
        var s = Session(a, b, c);
        var ca = s.AddToTimeline(a.Id)!; s.AddToTimeline(b.Id); s.AddToTimeline(c.Id);
        var main = s.Sequence.MainTrack!;
        Assert.True(s.MoveClip(ca.Id, main.Id, S(8.5))); // drop near the end
        var order = s.Sequence.MainTrack!.Clips.Select(x => x.MediaId).ToList();
        Assert.Equal(new[] { b.Id, c.Id, a.Id }, order);
        Assert.Equal(S(9), s.Sequence.Duration);
    }

    [Fact]
    public void Transition_IsClampedToClipLengths()
    {
        var a = Video(1); var b = Video(10);
        var s = Session(a, b);
        s.AddToTimeline(a.Id); var cb = s.AddToTimeline(b.Id)!;
        s.SetTransition(cb.Id, new Transition { Duration = S(5) });
        Assert.Equal(S(1), s.Sequence.Find(cb.Id)!.Value.Clip.TransitionIn!.Duration);
    }

    [Fact]
    public void Undo_Redo_RestoreExactState_AndTrackDirty()
    {
        var a = Video(10);
        var s = Session(a);
        s.MarkSaved();
        s.AddToTimeline(a.Id);
        s.SetPlayhead(S(5));
        s.SplitAtPlayhead();
        Assert.True(s.IsDirty);
        Assert.Equal(2, s.Sequence.MainTrack!.Clips.Count);
        s.Undo();
        Assert.Single(s.Sequence.MainTrack!.Clips);
        s.Undo();
        Assert.Empty(s.Sequence.MainTrack!.Clips);
        Assert.False(s.History.CanUndo);
        s.Redo(); s.Redo();
        Assert.Equal(2, s.Sequence.MainTrack!.Clips.Count);
        s.MarkSaved();
        Assert.False(s.IsDirty);
        s.Undo();
        Assert.True(s.IsDirty);
    }

    [Fact]
    public void History_JumpTo_AndNewEditDropsRedo()
    {
        var a = Video(10);
        var s = Session(a);
        s.AddToTimeline(a.Id);
        s.AddToTimeline(a.Id);
        s.AddToTimeline(a.Id);
        Assert.Equal(3, s.History.Entries.Count);
        s.JumpTo(1);
        Assert.Single(s.Sequence.MainTrack!.Clips);
        s.SetMagnetic(false);
        Assert.Equal(2, s.History.Entries.Count);
        Assert.False(s.History.CanRedo);
    }

    [Fact]
    public void SliderDrags_MergeIntoOneUndoStep()
    {
        var a = Video(10);
        var s = Session(a);
        var c = s.AddToTimeline(a.Id)!;
        for (int i = 0; i < 20; i++) s.UpdateClip(c.Id, "Opacity", x => x.Opacity = i / 20.0);
        Assert.Equal(2, s.History.Entries.Count);
        s.Undo();
        Assert.Equal(1, s.Sequence.Find(c.Id)!.Value.Clip.Opacity);
    }

    [Fact]
    public void FailedEdit_LeavesNoHistoryAndNoChange()
    {
        var a = Video(10);
        var s = Session(a);
        var c = s.AddToTimeline(a.Id)!;
        int n = s.History.Entries.Count;
        Assert.False(s.Slip(c.Id, S(1))); // clip uses the whole source: nothing to slip
        Assert.Equal(n, s.History.Entries.Count);
    }

    [Fact]
    public void Snapper_PicksNearestWithinThreshold()
    {
        Assert.Equal(100, Snapper.Snap(104, new long[] { 0, 100, 200 }, 5));
        Assert.Null(Snapper.Snap(150, new long[] { 0, 100, 200 }, 5));
        long start = Snapper.SnapClip(96, 50, new long[] { 148 }, 5, out var to);
        Assert.Equal(98, start); // end edge snapped to 148
        Assert.Equal(148, to);
    }

    [Fact]
    public void LockedTrack_RejectsEdits()
    {
        var a = Video(10);
        var s = Session(a);
        var c = s.AddToTimeline(a.Id)!;
        s.UpdateTrack(s.Sequence.MainTrack!.Id, "Lock", t => t.Locked = true);
        s.SetPlayhead(S(5));
        Assert.False(s.SplitAtPlayhead());
        s.Select(c.Id);
        Assert.False(s.DeleteSelected(true));
    }

    [Fact]
    public void SetFrameRate_SnapsClipsToNewFrames()
    {
        var a = Video(10);
        var s = Session(a);
        var c = s.AddToTimeline(a.Id)!;
        s.SetFrameRate(FrameRate.Fps2997);
        var clip = s.Sequence.Find(c.Id)!.Value.Clip;
        var r = FrameRate.Fps2997;
        Assert.Equal(clip.Duration, r.Snap(clip.Duration));
    }

    [Fact]
    public void SplitAt_CutsOneClipAndSelectsRightPart()
    {
        var a = Video(10); var m = Song(10);
        var s = Session(a, m);
        var c = s.AddToTimeline(a.Id)!;
        s.AddToTimeline(m.Id, 0);
        Assert.True(s.SplitAt(c.Id, S(3)));
        Assert.Equal(2, s.Sequence.MainTrack!.Clips.Count);
        Assert.Single(s.Sequence.AudioTracks.First().Clips); // other tracks untouched
        Assert.Equal(S(3), s.Selected!.Value.Clip.Start);
    }

    [Fact]
    public void Background_ColourDrag_IsOneUndoStep()
    {
        var s = Session();
        foreach (var hex in new[] { "#101010", "#202020", "#303030" }) s.SetBackground(hex);
        Assert.Single(s.History.Entries);
        Assert.Equal(0xFF303030u, s.Sequence.BackgroundArgb());
        s.Undo();
        Assert.Equal("#000000", s.Sequence.Background);
    }

    [Fact]
    public void MarkDirty_FlagsUnsavedWorkUntilSaved()
    {
        var s = Session();
        Assert.False(s.IsDirty);
        s.MarkDirty();
        Assert.True(s.IsDirty);
        s.MarkSaved();
        Assert.False(s.IsDirty);
    }
}
