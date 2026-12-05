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

public class PathMaskAndMatteTests
{
    private static Mask Square(double x0, double y0, double x1, double y1, double feather = 0, double grow = 0) => new()
    {
        Shape = MaskShape.Path, Feather = feather, Expansion = grow,
        Points = { new() { X = x0, Y = y0 }, new() { X = x1, Y = y0 }, new() { X = x1, Y = y1 }, new() { X = x0, Y = y1 } },
    };

    [Fact]
    public void PathMask_FillsExactlyLikeARectangle()
    {
        var map = MaskRaster.Coverage(Square(0.25, 0.25, 0.75, 0.75), 40, 40, 1);
        Assert.Equal(1, map[20 * 40 + 20], 3);
        Assert.Equal(0, map[5 * 40 + 5], 3);
        Assert.Equal(1, map[10 * 40 + 10], 3);   // first pixel inside (10..30)
        Assert.Equal(0, map[9 * 40 + 9], 3);
        Assert.Equal(400, map.Sum(), 1);          // 20 × 20 pixels
        var half = MaskRaster.Coverage(Square(0.2625, 0.25, 0.75, 0.75), 40, 40, 1);
        Assert.Equal(0.5, half[20 * 40 + 10], 2); // edge through the middle of a pixel → half covered
    }

    [Fact]
    public void PathMask_CurvesGrowAndFeather()
    {
        // A circle drawn with 4 bezier points (handle length 0.5523 × radius).
        double r = 0.3, k = 0.5523 * r;
        var circle = new Mask
        {
            Shape = MaskShape.Path, Feather = 0,
            Points =
            {
                new() { X = 0.5, Y = 0.2, InX = -k, OutX = k }, new() { X = 0.8, Y = 0.5, InY = -k, OutY = k },
                new() { X = 0.5, Y = 0.8, InX = k, OutX = -k }, new() { X = 0.2, Y = 0.5, InY = k, OutY = -k },
            },
        };
        var map = MaskRaster.Coverage(circle, 100, 100, 1);
        Assert.InRange(map.Sum(), Math.PI * 30 * 30 * 0.98, Math.PI * 30 * 30 * 1.02);
        Assert.Equal(0, map[22 * 100 + 22], 3); // corner of the bounding box is outside a circle

        var grown = MaskRaster.Coverage(Square(0.25, 0.25, 0.75, 0.75, grow: 2), 40, 40, 1);
        Assert.InRange(grown.Sum(), 23.5 * 23.5, 24.5 * 24.5);
        var soft = MaskRaster.Coverage(Square(0.25, 0.25, 0.75, 0.75, feather: 6), 40, 40, 1);
        Assert.InRange(soft[20 * 40 + 10], 0.3, 0.7);  // edge is soft
        Assert.InRange(soft.Sum(), 390, 410);           // blur keeps the area
    }

    [Fact]
    public void PathMask_RendersThroughCompositor()
    {
        var s = new FlowCut.Core.Editing.EditorSession();
        s.SetCanvas(40, 40);
        s.AddGenerated(ClipKind.Solid, 0, c => { c.SolidColor = "#FFFFFF"; c.Masks.Add(Square(0.5, 0, 1, 1)); }, S(1));
        var f = new FrameRenderer(new SolidFrameSource(_ => 0), new CpuCompositor()).Render(s.Snapshot(), 0, 40, 40);
        Assert.Equal(0u, f.GetPixel(10, 20) & 0xFF);
        Assert.Equal(255u, f.GetPixel(30, 20) & 0xFF);
    }

    [Fact]
    public void TrackMatte_ShowsFillOnlyThroughTheLayerAbove()
    {
        var s = new FlowCut.Core.Editing.EditorSession();
        s.SetCanvas(40, 40);
        var fill = s.AddGenerated(ClipKind.Solid, 0, c => c.SolidColor = "#FF0000", S(1))!;           // main track
        s.AddGenerated(ClipKind.Shape, 0, c => { c.Shape!.Type = ShapeType.Rectangle; c.Shape.Width = 20; c.Shape.Height = 40; c.Shape.Fill = "#FFFFFF"; c.X = -10; }, S(1)); // left half, track above
        var r = new FrameRenderer(new SolidFrameSource(_ => 0), new CpuCompositor());

        s.UpdateClip(fill.Id, "matte", c => c.Matte = MatteMode.Alpha);
        var f = r.Render(s.Snapshot(), 0, 40, 40);
        Assert.Equal(0xFFFF0000u, f.GetPixel(5, 20));   // red shows through the shape
        Assert.Equal(0xFF000000u, f.GetPixel(35, 20));  // nothing elsewhere, and the white shape itself is hidden

        s.UpdateClip(fill.Id, "matte", c => c.Matte = MatteMode.AlphaInverted);
        f = r.Render(s.Snapshot(), 0, 40, 40);
        Assert.Equal(0xFF000000u, f.GetPixel(5, 20));
        Assert.Equal(0xFFFF0000u, f.GetPixel(35, 20));

        s.UpdateClip(fill.Id, "matte", c => c.Matte = MatteMode.Luma);
        f = r.Render(s.Snapshot(), 0, 40, 40);
        Assert.Equal(0xFFFF0000u, f.GetPixel(5, 20));   // white = full
    }
}

public class MarkerTests
{
    [Fact]
    public void Markers_AddSnapJumpUndoAndSave()
    {
        var s = Session(Video(10));
        s.AddToTimeline(s.Project.Media[0].Id);
        s.SetPlayhead(S(2));
        Assert.NotNull(s.AddMarker());
        Assert.Null(s.AddMarker()); // one per time
        Assert.Equal(3, s.AddMarkers(new[] { S(4), S(6), S(8), S(2) }, "Beat", "#FF4D8D"));
        Assert.Equal(4, s.Sequence.Markers.Count);
        Assert.Contains(S(6), s.Editor.SnapPoints(0, null));
        s.SetPlayhead(S(4.5));
        Assert.True(s.JumpToMarker(1)); Assert.Equal(S(6), s.Playhead);
        Assert.True(s.JumpToMarker(-1)); Assert.Equal(S(4), s.Playhead);
        var back = Persistence.ProjectSerializer.Deserialize(Persistence.ProjectSerializer.Serialize(s.Project));
        Assert.Equal(4, back.Sequence.Markers.Count);
        Assert.Equal("Beat", back.Sequence.Markers[1].Label);
        s.Undo();
        Assert.Single(s.Sequence.Markers);
    }
}

public class TimelineKeyframeTests
{
    [Fact]
    public void Keys_MoveEaseCopyPasteDeleteAndJump()
    {
        var s = new EditorSession();
        var a = s.AddGenerated(ClipKind.Shape, 0, null, S(4))!;
        s.UpdateClip(a.Id, "keys", c =>
        {
            Animation.SetKey(c, Prop.X, 0, 0, 0); Animation.SetKey(c, Prop.X, S(2), 100, 0);
            Animation.SetKey(c, Prop.Opacity, S(2), 0.5, 0);
        });
        Assert.Equal(new[] { 0L, S(2) }, EditorSession.KeyTimes(s.Sequence.Find(a.Id)!.Value.Clip).ToArray());
        Assert.True(s.MoveKeyTime(a.Id, S(2), S(3), "drag"));
        Assert.True(s.MoveKeyTime(a.Id, S(3), S(3.5), "drag"));      // one drag = one undo step
        var c = s.Sequence.Find(a.Id)!.Value.Clip;
        Assert.Equal(S(3.5), c.Keyframes[Prop.X][1].Time);
        Assert.Equal(S(3.5), c.Keyframes[Prop.Opacity][0].Time);
        Assert.True(s.SetEasingAt(a.Id, 0, EasingKind.Bounce));
        Assert.Equal(EasingKind.Bounce, s.Sequence.Find(a.Id)!.Value.Clip.Keyframes[Prop.X][0].Easing);

        Assert.Equal(2, s.CopyKeysAt(a.Id, S(3.5)));
        s.SetPlayhead(S(1));
        Assert.True(s.PasteKeys(a.Id));
        Assert.Equal(100, Animation.Value(s.Sequence.Find(a.Id)!.Value.Clip, Prop.X, S(1)), 6);

        s.Select(a.Id); s.SetPlayhead(S(0.5));
        Assert.True(s.JumpToKeyframe(1)); Assert.Equal(S(1), s.Playhead);
        Assert.True(s.JumpToKeyframe(1)); Assert.Equal(S(3.5), s.Playhead);
        Assert.True(s.DeleteKeysAt(a.Id, S(3.5)));
        Assert.False(s.Sequence.Find(a.Id)!.Value.Clip.Keyframes.ContainsKey(Prop.Opacity) && s.Sequence.Find(a.Id)!.Value.Clip.Keyframes[Prop.Opacity].Any(k => k.Time == S(3.5)));
        s.Undo();
        Assert.Contains(S(3.5), EditorSession.KeyTimes(s.Sequence.Find(a.Id)!.Value.Clip));
    }
}

public class AnimationPresetTests
{
    [Fact]
    public void InOutLoop_PresetsAnimateAroundTheClipsOwnPose()
    {
        var s = new EditorSession();
        s.SetCanvas(1000, 500);
        var a = s.AddGenerated(ClipKind.Text, 0, c => { c.X = 50; c.Scale = 2; }, S(4))!;
        Assert.True(s.ApplyAnimation(a.Id, "zoom", AnimPhase.In, 0.5));
        Clip C() => s.Sequence.Find(a.Id)!.Value.Clip;
        Assert.Equal(0.8, Animation.Value(C(), Prop.Scale, 0), 6);
        Assert.Equal(2, Animation.Value(C(), Prop.Scale, S(0.5)), 6);
        Assert.Equal(2, Animation.Value(C(), Prop.Scale, S(2)), 6);
        Assert.Equal(0, Animation.Value(C(), Prop.Opacity, 0), 6);

        Assert.True(s.ApplyAnimation(a.Id, "left", AnimPhase.Out, 1));
        Assert.Equal(50, Animation.Value(C(), Prop.X, S(3)), 6);
        Assert.Equal(-950, Animation.Value(C(), Prop.X, S(4)), 6);
        Assert.Equal(2, Animation.Value(C(), Prop.Scale, S(3.5)), 6); // the In animation is untouched

        Assert.True(s.ApplyAnimation(a.Id, "fade", AnimPhase.In, 0.5)); // replaces the zoom-in
        Assert.Equal(2, Animation.Value(C(), Prop.Scale, 0), 6);

        Assert.True(s.ApplyAnimation(a.Id, "pulse", AnimPhase.Loop, 1));
        Assert.NotEqual(2, Animation.Value(C(), Prop.Scale, S(1.2)));
        Assert.True(s.ClearAnimation(a.Id, AnimPhase.Loop, 1));
        Assert.Equal(2, Animation.Value(C(), Prop.Scale, S(1.2)), 6);

        foreach (var p in AnimationPresets.All) // every preset applies cleanly
            Assert.True(s.ApplyAnimation(a.Id, p.Id, p.Phase, 0.6), p.Name);
    }
}

public class TemplateTests
{
    [Fact]
    public void Template_SaveAndInsert_KeepsLayoutParentsAndMedia()
    {
        var pic = Image();
        var s = Session(pic);
        var nul = s.AddGenerated(ClipKind.Null, S(1), null, S(3))!;
        var title = s.AddGenerated(ClipKind.Text, S(1.5), c => c.Text!.Text = "Lower third", S(2))!;
        s.SetParent(title.Id, nul.Id);
        var logo = s.AddToTimeline(pic.Id, S(1))!;
        var t = s.MakeTemplate(new[] { nul.Id, title.Id, logo.Id }, "My lower third");
        long first = new[] { nul.Id, title.Id, logo.Id }.Min(id => s.Sequence.Find(id)!.Value.Clip.Start);
        long titleOffset = s.Sequence.Find(title.Id)!.Value.Clip.Start - first;
        var json = t.ToJson();

        var s2 = new EditorSession();
        s2.SetPlayhead(0);
        s2.AddGenerated(ClipKind.Solid, 0, null, S(10));
        s2.SetPlayhead(S(5));
        var made = s2.InsertTemplate(FlowCut.Core.Persistence.ClipTemplate.FromJson(json));
        Assert.Equal(3, made.Count);
        var mt = made.Single(c => c.Kind == ClipKind.Text);
        var mn = made.Single(c => c.Kind == ClipKind.Null);
        Assert.Equal(S(5) + titleOffset, mt.Start);     // same spacing, at the playhead
        Assert.Equal(mn.Id, mt.ParentId);               // parent link points at the new null
        Assert.Single(s2.Project.Media);                // the picture came along
        Assert.Equal(s2.Project.Media[0].Id, made.Single(c => c.Kind == ClipKind.Media).MediaId);
        s2.InsertTemplate(FlowCut.Core.Persistence.ClipTemplate.FromJson(json));
        Assert.Single(s2.Project.Media);                // inserting again reuses the same media
    }
}
