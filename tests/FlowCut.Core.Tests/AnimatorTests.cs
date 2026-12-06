using FlowCut.Core.Model;
using Xunit;

namespace FlowCut.Core.Tests;

public class AnimatorTests
{
    static Clip Clip() => new() { Duration = TestUtil.S(5), X = 0, Y = 0, Scale = 1, Rotation = 0, Opacity = 1 };

    static Animator With(AnimatorType t, params (string, double)[] p)
    {
        var a = Animator.Create(t);
        foreach (var (k, v) in p) a.Params[k] = v;
        return a;
    }

    [Fact]
    public void No_animators_means_no_offset()
    {
        var off = Animators.Evaluate(Clip(), 1.2);
        Assert.Equal(AnimatorOffset.None, off);
    }

    [Fact]
    public void Create_fills_default_params()
    {
        var a = Animator.Create(AnimatorType.HeadBob);
        Assert.Equal(30, a.Params["height"]);
        Assert.Equal(5, a.Params["tilt"]);
        Assert.True(a.Params.ContainsKey("speed"));
    }

    [Fact]
    public void Bob_moves_vertically_only_and_stays_in_range()
    {
        var c = Clip();
        c.Animators.Add(With(AnimatorType.Bob, ("height", 50), ("speed", 1), ("phase", 0)));
        double maxY = 0;
        for (double t = 0; t <= 2; t += 0.01)
        {
            var o = Animators.Evaluate(c, t);
            Assert.Equal(0, o.Dx, 6);
            Assert.Equal(1, o.ScaleMul, 6);
            maxY = Math.Max(maxY, Math.Abs(o.Dy));
        }
        Assert.InRange(maxY, 49, 50.001); // reaches ~height
    }

    [Fact]
    public void Head_bob_adds_tilt()
    {
        var c = Clip();
        c.Animators.Add(With(AnimatorType.HeadBob, ("height", 30), ("tilt", 8), ("speed", 1)));
        double maxRot = 0;
        for (double t = 0; t <= 2; t += 0.01) maxRot = Math.Max(maxRot, Math.Abs(Animators.Evaluate(c, t).Drot));
        Assert.InRange(maxRot, 7.9, 8.001);
    }

    [Fact]
    public void Disabled_animator_contributes_nothing()
    {
        var c = Clip();
        var a = With(AnimatorType.Pulse, ("amount", 20), ("speed", 2));
        a.Enabled = false;
        c.Animators.Add(a);
        Assert.Equal(AnimatorOffset.None, Animators.Evaluate(c, 0.3));
    }

    [Fact]
    public void Pulse_scales_within_amount()
    {
        var c = Clip();
        c.Animators.Add(With(AnimatorType.Pulse, ("amount", 10), ("speed", 1), ("phase", 0)));
        double min = 2, max = 0;
        for (double t = 0; t <= 2; t += 0.005) { var s = Animators.Evaluate(c, t).ScaleMul; min = Math.Min(min, s); max = Math.Max(max, s); }
        Assert.InRange(max, 1.09, 1.1001);
        Assert.InRange(min, 0.9, 0.9101);
    }

    [Fact]
    public void Spin_is_continuous_and_grows_with_time()
    {
        var c = Clip();
        c.Animators.Add(With(AnimatorType.Spin, ("speed", 90))); // 90 deg/s
        Assert.Equal(90, Animators.Evaluate(c, 1).Drot, 3);
        Assert.Equal(180, Animators.Evaluate(c, 2).Drot, 3);
    }

    [Fact]
    public void Phase_offsets_two_clips()
    {
        var c1 = Clip(); c1.Animators.Add(With(AnimatorType.Bob, ("height", 40), ("speed", 1), ("phase", 0)));
        var c2 = Clip(); c2.Animators.Add(With(AnimatorType.Bob, ("height", 40), ("speed", 1), ("phase", 0.5)));
        var a = Animators.Evaluate(c1, 0.25).Dy;
        var b = Animators.Evaluate(c2, 0.25).Dy;
        Assert.True(Math.Abs(a - b) > 1); // half-cycle apart → different
    }

    [Fact]
    public void Flicker_keeps_opacity_in_zero_to_one()
    {
        var c = Clip();
        c.Animators.Add(With(AnimatorType.Flicker, ("amount", 80), ("speed", 10)));
        for (double t = 0; t <= 3; t += 0.013)
        {
            var o = Animators.Evaluate(c, t).OpacityMul;
            Assert.InRange(o, 0, 1);
        }
    }

    [Fact]
    public void Stacked_animators_combine()
    {
        var c = Clip();
        c.Animators.Add(With(AnimatorType.Bob, ("height", 30), ("speed", 1)));
        c.Animators.Add(With(AnimatorType.Pulse, ("amount", 10), ("speed", 1)));
        var o = Animators.Evaluate(c, 0.3);
        Assert.NotEqual(0, o.Dy);
        Assert.NotEqual(1, o.ScaleMul);
    }

    [Fact]
    public void Clone_is_independent()
    {
        var c = Clip();
        c.Animators.Add(With(AnimatorType.Bob, ("height", 30)));
        var d = c.Clone();
        d.Animators[0].Params["height"] = 99;
        Assert.Equal(30, c.Animators[0].Params["height"]);
    }

    [Fact]
    public void Every_animator_type_has_params_and_evaluates()
    {
        foreach (AnimatorType t in Enum.GetValues<AnimatorType>())
        {
            Assert.NotEmpty(AnimatorCatalog.Params(t));
            var c = Clip();
            c.Animators.Add(Animator.Create(t));
            var o = Animators.Evaluate(c, 0.37); // must not throw
            Assert.InRange(o.OpacityMul, 0, 1);
        }
    }
}

public class AnimatorPersistenceTests
{
    [Fact]
    public void Animators_survive_save_and_load()
    {
        var s = TestUtil.Session(TestUtil.Video(4));
        var clip = s.AddToTimeline(s.Project.Media[0].Id)!;
        s.AddAnimator(clip.Id, AnimatorType.HeadBob);
        s.SetAnimatorParam(clip.Id, 0, "height", 77);

        var q = FlowCut.Core.Persistence.ProjectSerializer.Deserialize(FlowCut.Core.Persistence.ProjectSerializer.Serialize(s.Project));
        var loaded = q.Sequence.Tracks.SelectMany(t => t.Clips).First(c => c.Animators.Count > 0);
        Assert.Equal(AnimatorType.HeadBob, loaded.Animators[0].Type);
        Assert.Equal(77, loaded.Animators[0].Params["height"]);
    }
}

public class AnimatorMoreTests
{
    static Clip Clip() => new() { Duration = TestUtil.S(5), Scale = 1, Opacity = 1 };
    static Animator With(AnimatorType t, params (string, double)[] p)
    { var a = Animator.Create(t); foreach (var (k, v) in p) a.Params[k] = v; return a; }

    [Fact]
    public void Slide_moves_along_its_angle()
    {
        var c = Clip();
        c.Animators.Add(With(AnimatorType.Slide, ("distance", 100), ("angle", 0), ("speed", 1), ("phase", 0)));
        double maxX = 0, maxY = 0;
        for (double t = 0; t <= 2; t += 0.005) { var o = Animators.Evaluate(c, t); maxX = Math.Max(maxX, Math.Abs(o.Dx)); maxY = Math.Max(maxY, Math.Abs(o.Dy)); }
        Assert.InRange(maxX, 99, 100.01);
        Assert.Equal(0, maxY, 3); // angle 0 = pure horizontal
    }

    [Fact]
    public void Drift_is_continuous()
    {
        var c = Clip();
        c.Animators.Add(With(AnimatorType.Drift, ("speed", 50), ("angle", 0)));
        Assert.Equal(50, Animators.Evaluate(c, 1).Dx, 3);
        Assert.Equal(100, Animators.Evaluate(c, 2).Dx, 3);
    }

    [Fact]
    public void Zoom_grows_over_time_and_can_reverse()
    {
        var c = Clip();
        c.Animators.Add(With(AnimatorType.Zoom, ("rate", 10)));
        Assert.True(Animators.Evaluate(c, 2).ScaleMul > Animators.Evaluate(c, 1).ScaleMul);
        var d = Clip(); d.Animators.Add(With(AnimatorType.Zoom, ("rate", -10)));
        Assert.True(Animators.Evaluate(d, 2).ScaleMul < 1);
        Assert.True(Animators.Evaluate(d, 2).ScaleMul > 0); // clamped positive
    }
}

public class AnimatorReactiveTests
{
    static Clip Clip() => new() { Duration = TestUtil.S(5), Scale = 1, Opacity = 1 };
    static Animator Bob(bool reactive, double sens = 1)
    { var a = Animator.Create(AnimatorType.Bob); a.Params["height"] = 100; a.Params["speed"] = 1; a.Reactive = reactive; a.Sensitivity = sens; return a; }

    [Fact]
    public void Non_reactive_ignores_audio_level()
    {
        var c = Clip(); c.Animators.Add(Bob(false));
        Assert.Equal(Animators.Evaluate(c, 0.25, 0.0).Dy, Animators.Evaluate(c, 0.25, 1.0).Dy, 6);
    }

    [Fact]
    public void Reactive_scales_with_audio_level()
    {
        var c = Clip(); c.Animators.Add(Bob(true, 1));
        double quiet = Math.Abs(Animators.Evaluate(c, 0.25, 0.1).Dy);
        double loud = Math.Abs(Animators.Evaluate(c, 0.25, 1.0).Dy);
        Assert.True(loud > quiet * 2);
    }

    [Fact]
    public void Reactive_at_silence_is_still()
    {
        var c = Clip(); c.Animators.Add(Bob(true, 2));
        Assert.Equal(0, Animators.Evaluate(c, 0.25, 0.0).Dy, 6);
    }

    [Fact]
    public void Sensitivity_amplifies()
    {
        var c1 = Clip(); c1.Animators.Add(Bob(true, 1));
        var c2 = Clip(); c2.Animators.Add(Bob(true, 2));
        Assert.True(Math.Abs(Animators.Evaluate(c2, 0.25, 0.4).Dy) > Math.Abs(Animators.Evaluate(c1, 0.25, 0.4).Dy));
    }

    [Fact]
    public void Reactive_survives_save_load()
    {
        var s = TestUtil.Session(TestUtil.Video(4));
        var clip = s.AddToTimeline(s.Project.Media[0].Id)!;
        s.AddAnimator(clip.Id, AnimatorType.Pulse);
        s.SetAnimatorReactive(clip.Id, 0, true);
        s.SetAnimatorSensitivity(clip.Id, 0, 2.5);
        var q = FlowCut.Core.Persistence.ProjectSerializer.Deserialize(FlowCut.Core.Persistence.ProjectSerializer.Serialize(s.Project));
        var a = q.Sequence.Tracks.SelectMany(t => t.Clips).First(c => c.Animators.Count > 0).Animators[0];
        Assert.True(a.Reactive);
        Assert.Equal(2.5, a.Sensitivity);
    }
}

public class AnimatorComboTests
{
    [Fact]
    public void Every_combo_builds_valid_animators()
    {
        foreach (var combo in AnimatorCombos.All)
        {
            var built = AnimatorCombos.Build(combo);
            Assert.NotEmpty(built);
            var c = new Clip { Duration = TestUtil.S(5), Scale = 1, Opacity = 1 };
            c.Animators.AddRange(built);
            var o = Animators.Evaluate(c, 0.4, 0.7); // must not throw
            Assert.InRange(o.OpacityMul, 0, 1);
        }
    }

    [Fact]
    public void Combo_adds_its_parts_to_the_clip()
    {
        var s = TestUtil.Session(TestUtil.Image());
        var clip = s.AddToTimeline(s.Project.Media[0].Id)!;
        Assert.True(s.AddAnimatorCombo(clip.Id, "lively"));
        var c = s.Sequence.Tracks.SelectMany(t => t.Clips).First(x => x.Id == clip.Id);
        Assert.Equal(2, c.Animators.Count);
        Assert.Contains(c.Animators, a => a.Type == AnimatorType.HeadBob);
    }

    [Fact]
    public void Hype_combo_is_beat_reactive()
    {
        var built = AnimatorCombos.Build(AnimatorCombos.Find("hype")!);
        Assert.All(built, a => Assert.True(a.Reactive));
    }

    [Fact]
    public void Unknown_combo_does_nothing()
    {
        var s = TestUtil.Session(TestUtil.Image());
        var clip = s.AddToTimeline(s.Project.Media[0].Id)!;
        Assert.False(s.AddAnimatorCombo(clip.Id, "nope"));
    }
}
