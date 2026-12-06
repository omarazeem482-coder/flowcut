using System.Linq;
using FlowCut.Core.Model;
using Xunit;

namespace FlowCut.Core.Tests;

public class TitlePresetTests
{
    [Fact]
    public void Every_preset_applies_without_error_and_changes_the_layer()
    {
        foreach (var t in TitlePresets.All)
        {
            var layer = new TextLayer { Text = "Hello" };
            t.Apply(layer);
            Assert.Equal("Hello", layer.Text); // words are kept
            Assert.False(string.IsNullOrEmpty(layer.Font));
        }
    }

    [Fact]
    public void Apply_keeps_the_words()
    {
        var s = TestUtil.Session();
        var clip = s.AddTitle("outline", "My Title")!;
        Assert.Equal("My Title", clip.Text!.Text);
        Assert.True(clip.Text.OutlineWidth > 0);
    }

    [Fact]
    public void ApplyTitlePreset_restyles_existing_text_but_keeps_words()
    {
        var s = TestUtil.Session();
        var clip = s.AddGenerated(ClipKind.Text, init: c => c.Text!.Text = "Keep me")!;
        Assert.True(s.ApplyTitlePreset(clip.Id, "impact"));
        var t = s.Sequence.Find(clip.Id)!.Value.Clip.Text!;
        Assert.Equal("Keep me", t.Text);
        Assert.Equal("Impact", t.Font);
    }

    [Fact]
    public void ApplyTitlePreset_fails_on_non_text_clip()
    {
        var s = TestUtil.Session(TestUtil.Image());
        var clip = s.AddToTimeline(s.Project.Media[0].Id)!;
        Assert.False(s.ApplyTitlePreset(clip.Id, "clean"));
    }

    [Fact]
    public void Animated_presets_set_an_animator()
    {
        var layer = new TextLayer();
        TitlePresets.Apply(layer, "typewriter");
        Assert.Equal(TextAnimator.Typewriter, layer.Animator);
    }
}
