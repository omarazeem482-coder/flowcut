using FlowCut.Core.Model;
using FlowCut.Core.Rendering;
using Xunit;
using static FlowCut.Core.Tests.TestUtil;

namespace FlowCut.Core.Tests;

public class ExpressionTests
{
    private static Clip Clip(string prop, string expr, double baseValue = 0)
    {
        var c = new Clip { Kind = ClipKind.Shape, Duration = S(10), Name = "Me" };
        Animation.SetBase(c, prop, baseValue);
        c.Expressions[prop] = expr;
        return c;
    }

    [Fact]
    public void Arithmetic_Time_Value_AndMath()
    {
        Assert.Equal(190, Animation.Value(Clip(Prop.Rotation, "value + time * 90", 10), Prop.Rotation, S(2)), 6);
        Assert.Equal(1, Animation.Value(Clip(Prop.X, "Math.sin(PI / 2)"), Prop.X, 0), 6);
        Assert.Equal(7, Animation.Value(Clip(Prop.X, "time > 1 ? 7 : 3"), Prop.X, S(1.5)), 6);
        Assert.Equal(3, Animation.Value(Clip(Prop.X, "time > 1 ? 7 : 3"), Prop.X, S(0.5)), 6);
        Assert.Equal(50, Animation.Value(Clip(Prop.X, "linear(time, 0, 2, 0, 100)"), Prop.X, S(1)), 6);
        Assert.Equal(100, Animation.Value(Clip(Prop.X, "clamp(250, 0, 100)"), Prop.X, 0), 6);
        Assert.Equal(-4, Animation.Value(Clip(Prop.X, "-(2 + 2) % 5"), Prop.X, 0), 6);
    }

    [Fact]
    public void Errors_FallBackToKeyedValueAndAreReported()
    {
        var c = Clip(Prop.X, "value + nope", 42);
        Assert.Equal(42, Animation.Value(c, Prop.X, 0));
        Assert.Contains("nope", Expressions.ErrorFor(c.Id, Prop.X)!);
        c.Expressions[Prop.X] = "value + 1";
        Assert.Equal(43, Animation.Value(c, Prop.X, 0));
        Assert.Null(Expressions.ErrorFor(c.Id, Prop.X));
        Assert.NotNull(Expressions.Validate("sin(")); Assert.NotNull(Expressions.Validate("foo(1)"));
        Assert.Null(Expressions.Validate("wiggle(2, 30) + loopOut(\"cycle\")"));
        Assert.Equal(5, Animation.Value(Clip(Prop.X, "1 / 0", 5), Prop.X, 0)); // infinity → keyed value
    }

    [Fact]
    public void Wiggle_IsSmoothBoundedAndRepeatable()
    {
        var c = Clip(Prop.X, "wiggle(3, 40)", 100);
        var vals = Enumerable.Range(0, 300).Select(i => Animation.Value(c, Prop.X, S(i / 30.0))).ToList();
        Assert.All(vals, v => Assert.InRange(v, 60, 140));
        Assert.True(vals.Max() - vals.Min() > 20); // it actually moves
        for (int i = 1; i < vals.Count; i++) Assert.InRange(Math.Abs(vals[i] - vals[i - 1]), 0, 15); // no jumps
        Assert.Equal(vals[17], Animation.Value(c, Prop.X, S(17 / 30.0))); // same every render
        var other = Clip(Prop.Y, "wiggle(3, 40)", 100);
        Assert.NotEqual(vals[50], Animation.Value(other, Prop.Y, S(50 / 30.0))); // different layers wiggle differently
    }

    [Fact]
    public void Loops_RepeatTheKeyframes()
    {
        var c = new Clip { Kind = ClipKind.Shape, Duration = S(10) };
        Animation.SetKey(c, Prop.X, 0, 0, 0).Easing = EasingKind.Linear;
        Animation.SetKey(c, Prop.X, S(1), 100, 0).Easing = EasingKind.Linear;
        c.Expressions[Prop.X] = "loopOut(\"cycle\")";
        Assert.Equal(50, Animation.Value(c, Prop.X, S(0.5)), 3);
        Assert.Equal(25, Animation.Value(c, Prop.X, S(2.25)), 3);
        c.Expressions[Prop.X] = "loopOut(\"pingpong\")";
        Assert.Equal(75, Animation.Value(c, Prop.X, S(1.25)), 3);
        Assert.Equal(25, Animation.Value(c, Prop.X, S(2.25)), 3);
        c.Expressions[Prop.X] = "loopOut(\"offset\")";
        Assert.Equal(125, Animation.Value(c, Prop.X, S(1.25)), 3);
        Assert.Equal(225, Animation.Value(c, Prop.X, S(2.25)), 3);
        c.Expressions[Prop.X] = "loopOut(\"continue\")";
        Assert.Equal(200, Animation.Value(c, Prop.X, S(2)), 1);
    }

    [Fact]
    public void LayerLinks_FollowAnotherClipDuringRender()
    {
        var s = Session();
        var logo = s.AddGenerated(ClipKind.Shape, 0, c => { c.Name = "Logo"; c.X = 300; })!;
        var tag = s.AddGenerated(ClipKind.Text, 0, c => c.Expressions[Prop.X] = "layer(\"Logo\").x + 50")!;
        var layers = FrameEvaluator.Evaluate(s.Sequence, s.Project.FindMedia, 0);
        var textLayer = layers.Single(l => l.Kind == LayerKind.Text);
        Assert.Equal(960 + 350, textLayer.Transform.Apply(960, 540).X, 3);
        Assert.Equal(0, Animation.Value(s.Sequence.Find(tag.Id)!.Value.Clip, Prop.X, 0)); // outside a render: falls back
        Assert.Null(Expressions.ErrorFor(tag.Id, Prop.X));                                  // …without reporting an error
    }

    [Fact]
    public void VolumeExpression_ReachesTheExportMix()
    {
        var s = Session(Song(4));
        var c = s.AddToTimeline(s.Project.Media[0].Id)!;
        s.SetExpression(c.Id, Prop.Volume, "linear(time, 0, 4, 1, 0)");
        var plan = FlowCut.Core.Export.AudioMixPlan.Build(s.Snapshot());
        var e = Assert.Single(plan.Entries);
        Assert.NotNull(e.VolumeCurve);
        Assert.Equal(0.5, e.VolumeCurve!.First(p => Math.Abs(p.T - 2) < 0.01).V, 2);
    }
}
