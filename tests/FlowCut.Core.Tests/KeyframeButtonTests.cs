using FlowCut.Core.Model;
using Xunit;
using static FlowCut.Core.Tests.TestUtil;

namespace FlowCut.Core.Tests;

public class KeyframeButtonTests
{
    [Fact]
    public void Add_keyframe_captures_the_transform_at_the_playhead()
    {
        var s = Session(Image());
        var clip = s.AddToTimeline(s.Project.Media[0].Id)!;
        s.UpdateClip(clip.Id, "move", c => { c.X = 120; c.Scale = 1.5; });
        s.SetPlayhead(clip.Start + S(1));
        Assert.True(s.AddKeyframeAtPlayhead(clip.Id));
        var c2 = s.Sequence.Find(clip.Id)!.Value.Clip;
        Assert.Contains(Prop.X, c2.Keyframes.Keys);
        Assert.Equal(120, c2.Keyframes[Prop.X][0].Value, 3);
        Assert.Equal(1.5, c2.Keyframes[Prop.Scale][0].Value, 3);
    }

    [Fact]
    public void Two_presses_at_different_times_make_an_animation()
    {
        var s = Session(Image());
        var clip = s.AddToTimeline(s.Project.Media[0].Id)!;
        s.SetPlayhead(clip.Start);
        s.AddKeyframeAtPlayhead(clip.Id);                       // keyframe 1 at start (scale 1)
        s.SetPlayhead(clip.Start + S(2));
        s.SetProperty(clip.Id, Prop.Scale, 1.4); // the app auto-keyframes when the prop is animated
        s.AddKeyframeAtPlayhead(clip.Id);                       // keyframe 2 later (scale 1.4)
        var ks = s.Sequence.Find(clip.Id)!.Value.Clip.Keyframes[Prop.Scale];
        Assert.Equal(2, ks.Count);
        // Value animates between them.
        double mid = Animation.Value(s.Sequence.Find(clip.Id)!.Value.Clip, Prop.Scale, S(1));
        Assert.InRange(mid, 1.01, 1.39);
    }

    [Fact]
    public void Has_and_remove_keyframe_at_playhead()
    {
        var s = Session(Image());
        var clip = s.AddToTimeline(s.Project.Media[0].Id)!;
        s.SetPlayhead(clip.Start + S(1));
        Assert.False(s.HasKeyframeAtPlayhead(clip.Id));
        s.AddKeyframeAtPlayhead(clip.Id);
        Assert.True(s.HasKeyframeAtPlayhead(clip.Id));
        Assert.True(s.RemoveKeyframeAtPlayhead(clip.Id));
        Assert.False(s.HasKeyframeAtPlayhead(clip.Id));
    }
}
