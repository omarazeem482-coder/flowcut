using FlowCut.Core.Model;
using FlowCut.Core.Rendering;
using static FlowCut.Core.Tests.TestUtil;

namespace FlowCut.Core.Tests;

public class EvaluatorTests
{
    private static (Editing.EditorSession s, Clip a, Clip b) TwoClips(TransitionType type, EasingKind ease = EasingKind.Linear, TransitionDirection dir = TransitionDirection.Left)
    {
        var ma = Video(10, "a"); var mb = Video(10, "b");
        var s = Session(ma, mb);
        var a = s.AddToTimeline(ma.Id)!;
        var b = s.AddToTimeline(mb.Id)!;
        s.SetTransition(b.Id, new Transition { Type = type, Duration = S(2), Easing = ease, Direction = dir });
        return (s, a, b);
    }

    private static List<Layer> At(Editing.EditorSession s, double sec) => FrameEvaluator.Evaluate(s.Sequence, s.Project.FindMedia, S(sec));

    [Fact]
    public void OutsideTransition_ShowsOneClip()
    {
        var (s, a, _) = TwoClips(TransitionType.CrossDissolve);
        var l = At(s, 5);
        Assert.Single(l);
        Assert.Equal(a.Id, l[0].Clip!.Id);
        Assert.Equal(S(5), l[0].SourceTime);
    }

    [Fact]
    public void CrossDissolve_IsCentredOnTheCut()
    {
        var (s, a, b) = TwoClips(TransitionType.CrossDissolve);
        var mid = At(s, 10);
        Assert.Equal(2, mid.Count);
        Assert.Equal(a.Id, mid[0].Clip!.Id);
        Assert.Equal(b.Id, mid[1].Clip!.Id);
        Assert.Equal(0.5, mid[1].Opacity, 3);
        var start = At(s, 9);
        Assert.Equal(0.0, start[1].Opacity, 3);
        // Incoming clip has no handle before its in-point: the first frame is held.
        Assert.Equal(0, start[1].SourceTime);
        // Outgoing clip has no handle past its out-point: the last frame is held.
        var late = At(s, 10.9);
        Assert.Equal(S(10) - 1, late[0].SourceTime);
        Assert.Single(At(s, 11));
    }

    [Fact]
    public void DipToBlack_IsFullyBlackAtTheCut()
    {
        var (s, a, b) = TwoClips(TransitionType.DipToBlack);
        var l = At(s, 10);
        var solid = l.Single(x => x.Kind == LayerKind.Solid);
        Assert.Equal(1.0, solid.Opacity, 3);
        Assert.Equal(0xFF000000u, solid.SolidArgb);
        Assert.Equal(a.Id, At(s, 9.5).First().Clip!.Id);
        Assert.Equal(b.Id, At(s, 10.5).First().Clip!.Id);
    }

    [Fact]
    public void Push_MovesBothClips()
    {
        var (s, _, _) = TwoClips(TransitionType.Push);
        var l = At(s, 10);
        // Halfway through, A has moved half a canvas left and B is half a canvas right of centre.
        Assert.Equal(-960, l[0].Transform.Tx, 3);
        Assert.Equal(960, l[1].Transform.Tx, 3);
    }

    [Fact]
    public void Wipe_RevealsFromTheRightWhenMovingLeft()
    {
        var (s, _, _) = TwoClips(TransitionType.Wipe);
        var r = At(s, 10.5)[1].Reveal;
        Assert.Equal(0.25, r.X, 3);
        Assert.Equal(0.75, r.W, 3);
    }

    [Fact]
    public void Easing_ShapesProgress()
    {
        var (s, _, _) = TwoClips(TransitionType.CrossDissolve, EasingKind.EaseIn);
        Assert.True(At(s, 9.5)[1].Opacity < 0.25);
        Assert.Equal(0.5, Easing.Apply(EasingKind.EaseInOut, 0.5), 6);
    }

    [Fact]
    public void Tracks_StackBottomToTop_AndHiddenTracksAreSkipped()
    {
        var v = Video(10); var p = Image();
        var s = Session(v, p);
        s.AddToTimeline(v.Id);
        var t2 = s.Sequence.VideoTracks.ElementAt(1);
        s.AddToTimeline(p.Id, 0, t2.Id);
        var l = At(s, 1);
        Assert.Equal(2, l.Count);
        Assert.Equal(MediaKind.Video, l[0].Media!.Kind);
        Assert.Equal(MediaKind.Image, l[1].Media!.Kind);
        s.UpdateTrack(t2.Id, "Hide", t => t.Hidden = true);
        Assert.Single(At(s, 1));
    }

    [Fact]
    public void AudioOnlyClips_ProduceNoVideoLayers()
    {
        var m = Song(5);
        var s = Session(m);
        s.AddToTimeline(m.Id, 0);
        Assert.Empty(At(s, 1));
    }
}

public class CompositorTests
{
    private static BgraFrame Solid(int w, int h, uint argb) { var f = new BgraFrame(w, h); f.Fill(argb); return f; }
    private static (byte r, byte g, byte b) Px(BgraFrame f, int x, int y) { uint p = f.GetPixel(x, y); return ((byte)(p >> 16), (byte)(p >> 8), (byte)p); }

    private static BgraFrame Run(IReadOnlyList<Layer> layers, Func<Layer, BgraFrame?> src, uint bg = 0xFF000000, int w = 8, int h = 8)
    {
        var t = new BgraFrame(w, h);
        new CpuCompositor().Composite(t, layers, src, bg);
        return t;
    }

    private static Layer MediaLayer(double opacity = 1, BlendMode blend = BlendMode.Normal) =>
        new() { Kind = LayerKind.Media, Media = new MediaAsset(), Clip = new Clip(), Opacity = opacity, Blend = blend };

    [Fact]
    public void Background_FillsCanvas()
    {
        var f = Run(Array.Empty<Layer>(), _ => null, 0xFF112233);
        Assert.Equal(((byte)0x11, (byte)0x22, (byte)0x33), Px(f, 3, 3));
    }

    [Fact]
    public void HalfOpacity_BlendsEvenly()
    {
        var f = Run(new[] { MediaLayer(0.5) }, _ => Solid(8, 8, 0xFFC8C8C8));
        Assert.Equal(((byte)100, (byte)100, (byte)100), Px(f, 4, 4));
    }

    [Theory]
    [InlineData(BlendMode.Add, 100, 50, 150)]
    [InlineData(BlendMode.Multiply, 128, 128, 64)]
    [InlineData(BlendMode.Screen, 128, 128, 192)]
    [InlineData(BlendMode.Darken, 200, 50, 50)]
    [InlineData(BlendMode.Lighten, 200, 50, 200)]
    [InlineData(BlendMode.Overlay, 200, 50, 78)]
    public void BlendModes_MatchFormulas(BlendMode mode, int src, int dst, int expected)
    {
        Assert.InRange(CpuCompositor.Blend(mode, src, (byte)dst, 1f), expected - 1, expected + 1);
    }

    [Fact]
    public void WideSource_IsLetterboxedNotStretched()
    {
        // 16×4 white source into an 8×8 canvas: fits 8×2 in the middle rows.
        var f = Run(new[] { MediaLayer() }, _ => Solid(16, 4, 0xFFFFFFFF));
        Assert.Equal(((byte)0, (byte)0, (byte)0), Px(f, 4, 0));
        Assert.Equal(((byte)255, (byte)255, (byte)255), Px(f, 4, 3));
        Assert.Equal(((byte)255, (byte)255, (byte)255), Px(f, 4, 4));
        Assert.Equal(((byte)0, (byte)0, (byte)0), Px(f, 4, 7));
    }

    [Fact]
    public void Reveal_LimitsDrawingToRect()
    {
        var l = MediaLayer() with { Reveal = new NRect(0.5, 0, 0.5, 1) };
        var f = Run(new[] { l }, _ => Solid(8, 8, 0xFFFFFFFF));
        Assert.Equal((byte)0, Px(f, 1, 4).r);
        Assert.Equal((byte)255, Px(f, 6, 4).r);
    }

    [Fact]
    public void Offset_ShiftsLayerOffCanvas()
    {
        var l = MediaLayer() with { OffsetX = 0.5 };
        var f = Run(new[] { l }, _ => Solid(8, 8, 0xFFFFFFFF));
        Assert.Equal((byte)0, Px(f, 2, 4).r);
        Assert.Equal((byte)255, Px(f, 5, 4).r);
    }

    [Fact]
    public void SolidLayer_DipsToColour()
    {
        var l = new Layer { Kind = LayerKind.Solid, SolidArgb = 0xFFFFFFFF, Opacity = 0.5 };
        var f = Run(new[] { l }, _ => null);
        Assert.InRange(Px(f, 0, 0).r, 127, 128);
    }

    [Fact]
    public void OpaqueFastPath_CopiesPixelsExactly()
    {
        var src = new BgraFrame(8, 8) { IsOpaque = true };
        for (int i = 0; i < src.Data.Length; i++) src.Data[i] = (byte)(i % 4 == 3 ? 255 : i * 7);
        var f = Run(new[] { MediaLayer() }, _ => src);
        Assert.Equal(src.Data, f.Data);
        // Same result as the general path.
        src.IsOpaque = false;
        Assert.Equal(f.Data, Run(new[] { MediaLayer() }, _ => src).Data);
    }

    [Fact]
    public void UpscaledSource_IsSmooth()
    {
        var src = new BgraFrame(2, 1);
        src.Data[0] = src.Data[1] = src.Data[2] = 0; src.Data[3] = 255;
        src.Data[4] = src.Data[5] = src.Data[6] = 255; src.Data[7] = 255;
        var f = Run(new[] { MediaLayer() }, _ => src, w: 8, h: 4);
        var mid = Px(f, 3, 2).r;
        Assert.InRange(mid, 60, 200); // interpolated, not a hard edge
    }
}

public class FrameRendererTests
{
    [Fact]
    public void Render_UsesSnapshotAndPerClipStreams()
    {
        var a = Video(5);
        var s = Session(a);
        var c = s.AddToTimeline(a.Id)!;
        var src = new SolidFrameSource(_ => 0xFFFF0000);
        var r = new FrameRenderer(src, new CpuCompositor());
        var f = r.Render(s.Snapshot(), S(1), 64, 36);
        Assert.Equal(0xFFFF0000u, f.GetPixel(32, 18));
        Assert.Equal(1, src.Requests);
        Assert.Contains(c.Id, FrameRenderer.ActiveStreams(s.Snapshot(), S(1), 0));
    }
}
