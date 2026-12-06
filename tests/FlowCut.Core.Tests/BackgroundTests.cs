using System.Linq;
using FlowCut.Core.Editing;
using FlowCut.Core.Model;
using FlowCut.Core.Rendering;
using Xunit;

namespace FlowCut.Core.Tests;

public class BackgroundTests
{
    [Fact]
    public void Color_background_goes_on_a_new_track_behind_the_clip()
    {
        var s = TestUtil.Session(TestUtil.Image());
        var clip = s.AddToTimeline(s.Project.Media[0].Id)!;
        var refTrack = s.Sequence.Tracks.First(t => t.Clips.Contains(clip));
        int refIndex = s.Sequence.Tracks.IndexOf(refTrack);

        var bg = s.AddColorBackgroundBehind(clip.Id, "#1188ff")!;
        var bgTrack = s.Sequence.Tracks.First(t => t.Clips.Contains(bg));

        Assert.Equal(ClipKind.Solid, bg.Kind);
        Assert.Equal("#1188ff", bg.SolidColor);
        Assert.Equal(clip.Start, bg.Start);
        Assert.Equal(clip.Duration, bg.Duration);
        // Drawn behind: the background track comes earlier in the list (bottom-to-top compositing).
        Assert.True(s.Sequence.Tracks.IndexOf(bgTrack) <= refIndex);
        Assert.True(s.Sequence.Tracks.IndexOf(bgTrack) < s.Sequence.Tracks.IndexOf(s.Sequence.Tracks.First(t => t.Clips.Contains(clip))));
    }

    [Fact]
    public void Image_background_references_the_media()
    {
        var s = TestUtil.Session(TestUtil.Image(), TestUtil.Image());
        var subject = s.AddToTimeline(s.Project.Media[0].Id)!;
        var bgMedia = s.Project.Media[1];
        var bg = s.AddImageBackgroundBehind(subject.Id, bgMedia.Id)!;
        Assert.Equal(ClipKind.Media, bg.Kind);
        Assert.Equal(bgMedia.Id, bg.MediaId);
    }

    [Fact]
    public void Background_renders_under_the_subject()
    {
        var s = TestUtil.Session(TestUtil.Image());
        var clip = s.AddToTimeline(s.Project.Media[0].Id)!;
        s.AddColorBackgroundBehind(clip.Id, "#ff0000");
        var layers = FrameEvaluator.Evaluate(s.Sequence, s.Project.FindMedia, clip.Start + 1);
        // bottom-to-top: the solid background must appear before the subject layer.
        int bgPos = layers.FindIndex(l => l.Kind == LayerKind.Solid);
        int subjPos = layers.FindIndex(l => l.Clip?.Id == clip.Id);
        Assert.True(bgPos >= 0 && subjPos >= 0 && bgPos < subjPos);
    }

    [Fact]
    public void Undo_removes_the_background_and_its_track()
    {
        var s = TestUtil.Session(TestUtil.Image());
        var clip = s.AddToTimeline(s.Project.Media[0].Id)!;
        int before = s.Sequence.Tracks.Count;
        s.AddColorBackgroundBehind(clip.Id, "#000000");
        Assert.Equal(before + 1, s.Sequence.Tracks.Count);
        s.Undo();
        Assert.Equal(before, s.Sequence.Tracks.Count);
    }
}
