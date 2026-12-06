using System.Linq;
using FlowCut.Core.Editing;
using FlowCut.Core.Model;
using Xunit;
using static FlowCut.Core.Tests.TestUtil;

namespace FlowCut.Core.Tests;

public class CutoutTests
{
    static (EditorSession s, Clip clip) WithMaskedClip()
    {
        var s = Session(Image());
        var clip = s.AddToTimeline(s.Project.Media[0].Id)!;
        s.AddMask(clip.Id, MaskShape.Ellipse); // the "head" region
        return (s, s.Sequence.Find(clip.Id)!.Value.Clip);
    }

    [Fact]
    public void Cutout_needs_a_mask()
    {
        var s = Session(Image());
        var clip = s.AddToTimeline(s.Project.Media[0].Id)!;
        Assert.Null(s.CutOutToNewLayer(clip.Id)); // no mask drawn yet
    }

    [Fact]
    public void Cutout_makes_a_separate_layer_above_and_keeps_the_original_full()
    {
        var (s, clip) = WithMaskedClip();
        var refTrack = s.Sequence.Tracks.First(t => t.Clips.Any(c => c.Id == clip.Id));
        int refIndex = s.Sequence.Tracks.IndexOf(refTrack);

        var cut = s.CutOutToNewLayer(clip.Id)!;
        var cutTrack = s.Sequence.Tracks.First(t => t.Clips.Contains(cut));

        Assert.True(s.Sequence.Tracks.IndexOf(cutTrack) > refIndex);        // drawn on top
        Assert.Single(cut.Masks.Where(m => !m.IsCrop));                     // cutout keeps the region
        Assert.Equal(clip.Start, cut.Start);
        Assert.Empty(s.Sequence.Find(clip.Id)!.Value.Clip.Masks.Where(m => !m.IsCrop)); // original restored to full
    }

    [Fact]
    public void Hide_on_original_inverts_the_region_so_it_detaches()
    {
        var (s, clip) = WithMaskedClip();
        var cut = s.CutOutToNewLayer(clip.Id, hideOnOriginal: true)!;
        Assert.True(s.Sequence.Find(clip.Id)!.Value.Clip.Masks.First(m => !m.IsCrop).Invert); // base now hides the region
        Assert.False(cut.Masks.First(m => !m.IsCrop).Invert);                                  // cutout still shows it
    }

    [Fact]
    public void Can_pull_out_two_parts()
    {
        var (s, clip) = WithMaskedClip();
        var head = s.CutOutToNewLayer(clip.Id)!;
        s.AddMask(clip.Id, MaskShape.Rectangle);   // a second region on the original
        var body = s.CutOutToNewLayer(clip.Id)!;
        Assert.NotEqual(head.Id, body.Id);
        Assert.Equal(2, s.Sequence.Tracks.Count(t => t.Clips.Any(c => c.Name == "Cutout")));
    }

    [Fact]
    public void Undo_removes_the_cutout_layer()
    {
        var (s, clip) = WithMaskedClip();
        int before = s.Sequence.Tracks.Count;
        s.CutOutToNewLayer(clip.Id);
        Assert.Equal(before + 1, s.Sequence.Tracks.Count);
        s.Undo();
        Assert.Equal(before, s.Sequence.Tracks.Count);
    }
}
