using FlowCut.Core.Editing;
using FlowCut.Core.Model;
using FlowCut.Core.Rendering;
using Xunit;
using static FlowCut.Core.Tests.TestUtil;

namespace FlowCut.Core.Tests;

public class ParentingTests
{
    [Fact]
    public void Child_FollowsNullMoveRotateAndScale()
    {
        var s = new EditorSession();
        var nul = s.AddGenerated(ClipKind.Null, 0)!;
        var title = s.AddGenerated(ClipKind.Text, 0)!;
        s.UpdateClip(title.Id, "x", c => c.X = 100);
        Assert.Null(FrameEvaluator.ClipLayer(s.Sequence, s.Sequence.Find(nul.Id)!.Value.Clip, 0, 0, _ => null)); // nulls draw nothing
        var before = FrameEvaluator.ClipLayer(s.Sequence, s.Sequence.Find(title.Id)!.Value.Clip, 0, 0, _ => null)!.Transform;

        Assert.True(s.SetParent(title.Id, nul.Id));
        var same = FrameEvaluator.ClipLayer(s.Sequence, s.Sequence.Find(title.Id)!.Value.Clip, 0, 0, _ => null)!.Transform;
        Assert.Equal(before.Apply(0, 0), same.Apply(0, 0)); // linking doesn't jump

        s.UpdateClip(nul.Id, "move", c => { c.X = 50; c.Rotation = 90; c.Scale = 2; });
        var m = FrameEvaluator.ClipLayer(s.Sequence, s.Sequence.Find(title.Id)!.Value.Clip, 0, 0, _ => null)!.Transform;
        // The title's centre was 100 px right of the canvas centre: now it's turned 90° and doubled around the null (moved 50 px).
        var (x, y) = m.Apply(960, 540); // text layers are canvas-sized; their centre sits at the layer centre
        Assert.Equal(960 + 50, x, 3);
        Assert.Equal(540 + 200, y, 3);
    }

    [Fact]
    public void Parenting_RefusesLoopsAndChains()
    {
        var s = new EditorSession();
        var a = s.AddGenerated(ClipKind.Null, 0)!;
        var b = s.AddGenerated(ClipKind.Null, 0)!;
        var c = s.AddGenerated(ClipKind.Shape, 0)!;
        Assert.True(s.SetParent(b.Id, a.Id));
        Assert.True(s.SetParent(c.Id, b.Id));
        Assert.False(s.SetParent(a.Id, c.Id));
        Assert.False(s.SetParent(a.Id, a.Id));
        s.UpdateClip(a.Id, "move", x => x.X = 30);
        var m = FrameEvaluator.ClipLayer(s.Sequence, s.Sequence.Find(c.Id)!.Value.Clip, 0, 0, _ => null)!.Transform;
        Assert.Equal(960 + 30, m.Apply(960, 540).X, 3); // grandparent moves the grandchild
        Assert.True(s.SetParent(c.Id, null));
        Assert.Null(s.Sequence.Find(c.Id)!.Value.Clip.ParentId);
    }
}

public class PrecompTests
{
    [Fact]
    public void Precompose_MovesClipsAndRendersTheSame()
    {
        var s = new EditorSession();
        s.SetCanvas(40, 40);
        var red = s.AddGenerated(ClipKind.Solid, S(1), c => c.SolidColor = "#FF0000", S(2))!;
        var box = s.AddGenerated(ClipKind.Shape, S(1.5), c => { c.Shape!.Fill = "#00FF00"; c.Scale = 0.3; }, S(1))!;
        var r = new FrameRenderer(new SolidFrameSource(_ => 0), new CpuCompositor());
        var before = r.Render(s.Snapshot(), S(2), 40, 40);
        var a = s.Sequence.Find(red.Id)!.Value.Clip; var b = s.Sequence.Find(box.Id)!.Value.Clip;
        long from = Math.Min(a.Start, b.Start), to = Math.Max(a.End, b.End);

        var pre = s.Precompose(new[] { red.Id, box.Id }, "Intro")!;
        Assert.Equal(ClipKind.Precomp, pre.Kind);
        Assert.Equal(from, pre.Start);
        Assert.Equal(to - from, pre.Duration);
        var comp = s.Root.FindComp(pre.CompId!.Value)!;
        Assert.Equal(2, comp.Tracks.Count);
        Assert.Equal(0, comp.Tracks[0].Clips[0].Start);
        Assert.False(s.Sequence.Tracks.SelectMany(t => t.Clips).Any(c => c.Id == red.Id));

        var after = r.Render(s.Snapshot(), S(2), 40, 40);
        for (int i = 0; i < before.Data.Length; i++) Assert.InRange(after.Data[i] - before.Data[i], -3, 3);

        // Edit inside, then come back; undo restores everything.
        Assert.True(s.OpenComp(comp.Id));
        Assert.Equal(comp.Id, s.Sequence.Id);
        s.UpdateClip(comp.Tracks[0].Clips[0].Id, "colour", c => c.SolidColor = "#0000FF");
        s.CloseComp();
        var blue = r.Render(s.Snapshot(), from + S(0.2), 40, 40).GetPixel(2, 2);
        Assert.Equal(0xFF0000FFu, blue);
        s.Undo(); s.Undo();
        Assert.Empty(s.Root.Compositions);
        Assert.Contains(s.Sequence.Tracks.SelectMany(t => t.Clips), c => c.Id == red.Id);
    }

    [Fact]
    public void Precomp_SurvivesSaveAndLoad()
    {
        var s = new EditorSession();
        var t = s.AddGenerated(ClipKind.Text, 0)!;
        var n = s.AddGenerated(ClipKind.Null, 0)!;
        s.SetParent(t.Id, n.Id);
        s.Precompose(new[] { t.Id, n.Id });
        var json = Persistence.ProjectSerializer.Serialize(s.Project);
        var back = Persistence.ProjectSerializer.Deserialize(json);
        var comp = Assert.Single(back.Sequence.Compositions);
        Assert.Contains(comp.Tracks.SelectMany(x => x.Clips), c => c.ParentId == n.Id);
    }
}

public class SolidEdgeTests
{
    [Fact]
    public void ScaledSolid_HasCrispEdges()
    {
        var s = new EditorSession();
        s.SetCanvas(40, 40);
        s.AddGenerated(ClipKind.Solid, 0, c => { c.SolidColor = "#FFFFFF"; c.Scale = 0.5; }, S(1));
        var f = new FrameRenderer(new SolidFrameSource(_ => 0), new CpuCompositor()).Render(s.Snapshot(), 0, 40, 40);
        Assert.Equal(255u, f.GetPixel(10, 20) & 0xFF); // first pixel inside (square spans 10..30)
        Assert.Equal(0u, f.GetPixel(9, 20) & 0xFF);
        Assert.Equal(255u, f.GetPixel(29, 29) & 0xFF);
        Assert.Equal(0u, f.GetPixel(30, 30) & 0xFF);
    }
}
