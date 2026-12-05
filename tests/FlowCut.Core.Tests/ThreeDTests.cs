using FlowCut.Core.Editing;
using FlowCut.Core.Model;
using FlowCut.Core.Rendering;
using Xunit;
using static FlowCut.Core.Tests.TestUtil;

namespace FlowCut.Core.Tests;

public class ThreeDTests
{
    private static (EditorSession s, Clip box) Box(Action<Clip>? init = null)
    {
        var s = new EditorSession();
        s.SetCanvas(200, 100);
        var box = s.AddGenerated(ClipKind.Shape, 0, c =>
        {
            c.Shape!.Type = ShapeType.Rectangle; c.Shape.Width = 40; c.Shape.Height = 40; c.Shape.Fill = "#FFFFFF";
            c.Is3D = true; init?.Invoke(c);
        }, S(2))!;
        return (s, box);
    }

    private static BgraFrame Render(EditorSession s, long t = 0) => new FrameRenderer(new SolidFrameSource(_ => 0), new CpuCompositor()).Render(s.Snapshot(), t, 200, 100);
    private static int WhiteWidth(BgraFrame f, int y) => Enumerable.Range(0, f.Width).Count(x => (f.GetPixel(x, y) & 0xFF) > 127);

    [Fact]
    public void AtZeroDepth_LooksExactlyLike2D()
    {
        var (s, box) = Box();
        var three = Render(s);
        s.UpdateClip(box.Id, "2d", c => c.Is3D = false);
        var two = Render(s);
        for (int i = 0; i < two.Data.Length; i++) Assert.InRange(three.Data[i] - two.Data[i], -2, 2);
        Assert.Equal(40, WhiteWidth(three, 50));
    }

    [Fact]
    public void FartherIsSmaller_AndYRotationForeshortens()
    {
        double zoom = Math.Round(200 * 1.3889, 1);
        var (s, _) = Box(c => c.Values[Prop.Z] = zoom); // twice as far from the camera
        Assert.InRange(WhiteWidth(Render(s), 50), 19, 21);

        var (s2, _) = Box(c => c.Values[Prop.RotationY] = 60);
        Assert.InRange(WhiteWidth(Render(s2), 50), 18, 22); // cos 60° ≈ 0.5, a little perspective
        var (s3, _) = Box(c => c.Values[Prop.RotationY] = 90);
        Assert.InRange(WhiteWidth(Render(s3), 50), 0, 2);   // edge-on
    }

    [Fact]
    public void Camera_MovesZoomsAndCanBeBehind()
    {
        var (s, _) = Box();
        var cam = s.AddGenerated(ClipKind.Camera, 0, c => c.X = 50, S(2))!;
        var f = Render(s);
        Assert.Equal(0u, f.GetPixel(100, 50) & 0xFF);   // the box moved left by 50…
        Assert.Equal(255u, f.GetPixel(50, 50) & 0xFF);
        s.UpdateClip(cam.Id, "zoom", c => { c.X = 0; c.Values[Prop.Zoom] = Math.Round(200 * 1.3889, 1) * 2; c.Values[Prop.Z] = 0; }); // zoom also sets the default distance
        Assert.InRange(WhiteWidth(Render(s), 50), 38, 42); // longer lens from further back: same size
        s.UpdateClip(cam.Id, "behind", c => { c.Values[Prop.Zoom] = 0; c.Values[Prop.Z] = 2000; });
        Assert.Equal(0, WhiteWidth(Render(s), 50));        // camera passed the layer
    }

    [Fact]
    public void NearerLayersCoverFarther_AndDepthOfFieldBlurs()
    {
        var s = new EditorSession();
        s.SetCanvas(200, 100);
        s.AddGenerated(ClipKind.Shape, 0, c => { c.Shape!.Type = ShapeType.Rectangle; c.Shape.Width = 60; c.Shape.Height = 60; c.Shape.Fill = "#FF0000"; c.Is3D = true; c.Values[Prop.Z] = -50; }, S(2));
        s.AddGenerated(ClipKind.Shape, 0, c => { c.Shape!.Type = ShapeType.Rectangle; c.Shape.Width = 60; c.Shape.Height = 60; c.Shape.Fill = "#0000FF"; c.Is3D = true; c.Values[Prop.Z] = 50; }, S(2));
        // The blue one is on the higher track but farther away: red (nearer) must cover it.
        Assert.Equal(0xFFFF0000u, Render(s).GetPixel(100, 50));
        var layers = FrameEvaluator.Evaluate(s.Sequence, _ => null, 0);
        Assert.True(layers[0].Depth > layers[1].Depth);

        s.AddGenerated(ClipKind.Camera, 0, c => { c.Values[Prop.Aperture] = 20; }, S(2));
        layers = FrameEvaluator.Evaluate(s.Sequence, _ => null, 0);
        Assert.All(layers, l => Assert.Contains(l.Effects, e => e.Type == EffectType.GaussianBlur));
    }
}

public class DropShadowTests
{
    [Fact]
    public void Shadow_FallsDownRightUnderTheLayer()
    {
        var s = new EditorSession();
        s.SetCanvas(100, 100);
        s.SetBackground("#FFFFFF");
        var box = s.AddGenerated(ClipKind.Shape, 0, c => { c.Shape!.Type = ShapeType.Rectangle; c.Shape.Width = 30; c.Shape.Height = 30; c.Shape.Fill = "#FF0000"; }, S(1))!;
        var fx = s.AddEffect(box.Id, EffectType.DropShadow)!;
        s.UpdateEffect(box.Id, fx.Id, "shadow", e => { e.Params["distance"] = 10; e.Params["softness"] = 0; e.Params["opacity"] = 1; e.Params["angle"] = 135; });
        var f = new FrameRenderer(new SolidFrameSource(_ => 0), new CpuCompositor()).Render(s.Snapshot(), 0, 100, 100);
        Assert.Equal(0xFFFF0000u, f.GetPixel(50, 50));          // the box itself
        Assert.True((f.GetPixel(70, 70) & 0xFF) < 40);          // shadow below-right of the box
        Assert.Equal(0xFFFFFFFFu, f.GetPixel(30, 30));          // nothing up-left
        Assert.Empty(FrameEvaluator.Evaluate(s.Sequence, _ => null, 0)[0].Effects); // not a pixel effect on the layer
    }
}

public class CornerPinTests
{
    [Fact]
    public void FromQuad_MapsCornersExactly()
    {
        var h = Homography.FromQuad(100, 50, (10, 20), (200, 5), (220, 180), (0, 150));
        void Near((double X, double Y) a, (double X, double Y) b) { Assert.Equal(b.X, a.X, 6); Assert.Equal(b.Y, a.Y, 6); }
        Near(h.Apply(0, 0), (10, 20)); Near(h.Apply(100, 0), (200, 5)); Near(h.Apply(100, 50), (220, 180)); Near(h.Apply(0, 50), (0, 150));
        var sq = Homography.FromQuad(10, 10, (0, 0), (20, 0), (20, 20), (0, 20)); // parallelogram case
        Near(sq.Apply(5, 5), (10, 10));
    }

    [Fact]
    public void CornerPin_StartsInPlace_ThenStretchesToThePins()
    {
        var s = new EditorSession();
        s.SetCanvas(100, 100);
        var box = s.AddGenerated(ClipKind.Shape, 0, c => { c.Shape!.Type = ShapeType.Rectangle; c.Shape.Width = 40; c.Shape.Height = 40; c.Shape.Fill = "#FFFFFF"; }, S(1))!;
        var r = new FrameRenderer(new SolidFrameSource(_ => 0), new CpuCompositor());
        var before = r.Render(s.Snapshot(), 0, 100, 100);
        Assert.True(s.SetCornerPin(box.Id, true));
        var same = r.Render(s.Snapshot(), 0, 100, 100);
        for (int i = 0; i < before.Data.Length; i++) Assert.InRange(same.Data[i] - before.Data[i], -3, 3);
        // Pull the whole canvas-sized shape layer's pins into a small square at the top-left.
        s.UpdateClip(box.Id, "pins", c =>
        {
            Animation.SetBase(c, Prop.PinX(0), 0); Animation.SetBase(c, Prop.PinY(0), 0);
            Animation.SetBase(c, Prop.PinX(1), 50); Animation.SetBase(c, Prop.PinY(1), 0);
            Animation.SetBase(c, Prop.PinX(2), 50); Animation.SetBase(c, Prop.PinY(2), 50);
            Animation.SetBase(c, Prop.PinX(3), 0); Animation.SetBase(c, Prop.PinY(3), 50);
        });
        var f = r.Render(s.Snapshot(), 0, 100, 100);
        Assert.Equal(255u, f.GetPixel(25, 25) & 0xFF); // the box (centre of the layer) lands in the middle of the pinned square
        Assert.Equal(0u, f.GetPixel(50, 50) & 0xFF);
    }
}

public class MotionBlurTests
{
    [Fact]
    public void MovingLayer_Smears_StillLayer_StaysSharp()
    {
        var s = new EditorSession();
        s.SetCanvas(200, 50);
        var box = s.AddGenerated(ClipKind.Shape, 0, c =>
        {
            c.Shape!.Type = ShapeType.Rectangle; c.Shape.Width = 20; c.Shape.Height = 50; c.Shape.Fill = "#FFFFFF";
            Animation.SetKey(c, Prop.X, 0, -60, 0).Easing = EasingKind.Linear;
            Animation.SetKey(c, Prop.X, S(1), 60 * 29, 0); // 60 px per frame at 30 fps
        }, S(1))!;
        var r = new FrameRenderer(new SolidFrameSource(_ => 0), new CpuCompositor());
        long t = s.Sequence.Rate.FrameToTime(1);
        var sharp = r.Render(s.Snapshot(), t, 200, 50);
        int Grey(BgraFrame f) => Enumerable.Range(0, 200).Count(x => (f.GetPixel(x, 25) & 0xFF) is > 20 and < 235);
        Assert.InRange(Grey(sharp), 0, 2);

        s.UpdateClip(box.Id, "mb", c => c.MotionBlur = true);
        var blurred = r.Render(s.Snapshot(), t, 200, 50);
        Assert.InRange(Grey(blurred), 40, 80);            // ~half a frame of travel (180° shutter) is smeared on each side
        long white = Enumerable.Range(0, 200).Sum(x => (long)(blurred.GetPixel(x, 25) & 0xFF));
        Assert.InRange(white, 20 * 255 * 0.9, 20 * 255 * 1.1); // same total brightness: it's spread, not added

        s.UpdateClip(box.Id, "still", c => c.Keyframes.Clear());
        var still = r.Render(s.Snapshot(), t, 200, 50);
        Assert.InRange(Grey(still), 0, 2);                 // switch on but not moving: no blur and no extra work
    }
}

public class MoreEffectTests
{
    private static ResolvedEffect E(EffectType t, params (string, double)[] p)
    {
        var d = EffectCatalog.Get(t).Params.ToDictionary(x => x.Name, x => x.Default);
        foreach (var (k, v) in p) d[k] = v;
        return new ResolvedEffect(t, d, null);
    }
    private static BgraFrame Run(BgraFrame f, params ResolvedEffect[] e) => EffectEngine.Apply(f, e, 1, new Layer(), new CompositeContext(f.Width, f.Height, 1.0));
    private static BgraFrame Solid(uint c, int w = 40, int h = 20) { var f = new BgraFrame(w, h) { IsOpaque = true }; f.Fill(c); return f; }

    [Fact]
    public void ColourEffects_DoWhatTheySay()
    {
        Assert.Equal(0xFF808080u, Run(Solid(0xFF808080), E(EffectType.Levels)).GetPixel(0, 0) | 0xFF000000); // defaults change nothing
        Assert.Equal(255u, Run(Solid(0xFF808080), E(EffectType.Levels, ("inWhite", 128))).GetPixel(0, 0) & 0xFF);
        var bw = Run(Solid(0xFFFF0000), E(EffectType.BlackWhite)).GetPixel(0, 0);
        Assert.Equal((bw >> 16) & 0xFF, bw & 0xFF);                       // grey
        Assert.True((Run(Solid(0xFF606060), E(EffectType.Exposure, ("stops", 1))).GetPixel(0, 0) & 0xFF) > 0x80);
        Assert.Equal(0xFF000000u, Run(Solid(0xFF000000), E(EffectType.Tint)).GetPixel(0, 0)); // black stays black
        Assert.Equal(0xFF0000FFu, Run(Solid(0xFFFF0000), E(EffectType.Fill, ("r", 0), ("g", 0), ("b", 255))).GetPixel(5, 5));
    }

    [Fact]
    public void Generators_GradientNoiseAndDisplace()
    {
        var g = Run(Solid(0xFF000000, 100, 10), E(EffectType.GradientRamp));
        Assert.True(((g.GetPixel(2, 5) >> 16) & 0xFF) > 230 && (g.GetPixel(97, 5) & 0xFF) > 230); // start colour left, end colour right
        var n = Run(Solid(0xFF000000, 100, 100), E(EffectType.FractalNoise, ("scale", 20)));
        var vals = Enumerable.Range(0, 100).Select(i => n.GetPixel(i, i) & 0xFF).ToList();
        Assert.True(vals.Max() - vals.Min() > 60);
        Assert.Equal(n.Data, Run(Solid(0xFF000000, 100, 100), E(EffectType.FractalNoise, ("scale", 20))).Data); // deterministic
        var stripes = new BgraFrame(100, 100) { IsOpaque = true };
        for (int y = 0; y < 100; y++) for (int x = 0; x < 100; x++) { int i = y * stripes.Stride + x * 4; stripes.Data[i] = stripes.Data[i + 1] = stripes.Data[i + 2] = (byte)(x % 20 < 10 ? 255 : 0); stripes.Data[i + 3] = 255; }
        var moved = Run(stripes.Copy(), E(EffectType.TurbulentDisplace, ("amount", 15)));
        Assert.NotEqual(stripes.Data, moved.Data);
    }

    [Fact]
    public void PosterizeTime_HoldsTheLayer()
    {
        var s = new FlowCut.Core.Editing.EditorSession();
        var c = s.AddGenerated(ClipKind.Shape, 0, x => { Animation.SetKey(x, Prop.X, 0, 0, 0).Easing = EasingKind.Linear; Animation.SetKey(x, Prop.X, S(1), 100, 0); }, S(2))!;
        s.AddEffect(c.Id, EffectType.PosterizeTime); // 8 fps
        double X(double sec) => FrameEvaluator.ClipLayer(s.Sequence, s.Sequence.Find(c.Id)!.Value.Clip, S(sec), 0, _ => null)!.Transform.Tx;
        Assert.Equal(X(0.13), X(0.2), 6);   // same 1/8 s step
        Assert.NotEqual(X(0.2), X(0.26));   // next step
    }
}

public class TransitionEndpointTests
{
    [Fact]
    public void EveryTransition_StartsOnTheFirstShot_AndEndsOnTheSecond()
    {
        foreach (var type in Enum.GetValues<TransitionType>())
        {
            var ma = Video(4, "a.mp4"); var mb = Video(4, "b.mp4");
            var s = Session(ma, mb);
            s.SetCanvas(64, 36);
            s.AddToTimeline(ma.Id);
            var b = s.AddToTimeline(mb.Id)!;
            s.SetTransition(b.Id, new Transition { Type = type, Duration = S(1) });
            b = s.Sequence.Find(b.Id)!.Value.Clip;
            var src = new SolidFrameSource(m => m.Id == ma.Id ? 0xFFFF0000u : 0xFF0000FFu);
            var r = new FrameRenderer(src, new CpuCompositor());
            long w0 = b.Start - S(0.5);
            uint early = r.Render(s.Snapshot(), w0 + S(0.01), 64, 36).GetPixel(32, 18);
            uint late = r.Render(s.Snapshot(), w0 + S(0.99), 64, 36).GetPixel(32, 18);
            byte R(uint px) => (byte)(px >> 16); byte B(uint px) => (byte)px;
            Assert.True(R(early) > B(early) + 60, $"{type} start {early:X8}");
            Assert.True(B(late) > R(late) + 60, $"{type} end {late:X8}");
        }
    }
}

public class FilterPresetTests
{
    [Fact]
    public void Filters_ReplaceEachOther_KeepUserEffects_AndRender()
    {
        var s = new FlowCut.Core.Editing.EditorSession();
        s.SetCanvas(40, 20);
        var c = s.AddGenerated(ClipKind.Solid, 0, x => x.SolidColor = "#808080", S(1))!;
        s.AddEffect(c.Id, EffectType.Invert);
        var r = new FrameRenderer(new SolidFrameSource(_ => 0), new CpuCompositor());
        foreach (var f in FilterPresets.All)
        {
            Assert.True(s.ApplyFilter(c.Id, f.Id));
            var effects = s.Sequence.Find(c.Id)!.Value.Clip.Effects;
            Assert.Equal(f.Build().Count + 1, effects.Count);       // the previous filter is gone, Invert stays
            Assert.Equal(EffectType.Invert, effects[^1].Type);
            r.Render(s.Snapshot(), 0, 40, 20);                      // every look renders
        }
        Assert.True(s.ApplyFilter(c.Id, null));
        Assert.Single(s.Sequence.Find(c.Id)!.Value.Clip.Effects);
    }
}

public class CropTests
{
    [Fact]
    public void Crop_HidesTheEdges_AndReplacesItself()
    {
        var s = new FlowCut.Core.Editing.EditorSession();
        s.SetCanvas(100, 100);
        var c = s.AddGenerated(ClipKind.Solid, 0, x => x.SolidColor = "#FFFFFF", S(1))!;
        Assert.True(s.SetCrop(c.Id, 0.25, 0, 0, 0.5));
        Assert.True(s.SetCrop(c.Id, 0.2, 0, 0, 0.5));
        Assert.Single(s.Sequence.Find(c.Id)!.Value.Clip.Masks);
        var f = new FrameRenderer(new SolidFrameSource(_ => 0), new CpuCompositor()).Render(s.Snapshot(), 0, 100, 100);
        Assert.Equal(0u, f.GetPixel(10, 20) & 0xFF);   // cropped from the left
        Assert.Equal(255u, f.GetPixel(30, 20) & 0xFF);
        Assert.Equal(0u, f.GetPixel(50, 80) & 0xFF);   // cropped from the bottom
        Assert.True(s.SetCrop(c.Id, 0, 0, 0, 0));
        Assert.Empty(s.Sequence.Find(c.Id)!.Value.Clip.Masks);
    }
}

public class AeEffectTests
{
    private static ResolvedEffect E(EffectType t, params (string, double)[] p)
    {
        var d = EffectCatalog.Get(t).Params.ToDictionary(x => x.Name, x => x.Default);
        foreach (var (k, v) in p) d[k] = v;
        return new ResolvedEffect(t, d, null);
    }
    private static BgraFrame Run(BgraFrame f, params ResolvedEffect[] e) => EffectEngine.Apply(f, e, 1, new Layer(), new CompositeContext(f.Width, f.Height, 0.3));
    private static BgraFrame Pattern()
    {
        var f = new BgraFrame(64, 48) { IsOpaque = true };
        for (int y = 0; y < 48; y++) for (int x = 0; x < 64; x++) { int i = y * f.Stride + x * 4; f.Data[i] = (byte)(x * 4); f.Data[i + 1] = (byte)(y * 5); f.Data[i + 2] = (byte)((x + y) * 2); f.Data[i + 3] = 255; }
        return f;
    }

    [Fact]
    public void EveryEffect_RunsAndKeepsTheFrameSize()
    {
        foreach (var info in EffectCatalog.All.Where(i => i.Type is not (EffectType.Lut or EffectType.CustomShader)))
        {
            var o = Run(Pattern(), E(info.Type));
            Assert.Equal(64, o.Width); Assert.Equal(48, o.Height);
        }
    }

    [Fact]
    public void Effects_DoWhatTheirNamesSay()
    {
        var th = Run(Pattern(), E(EffectType.Threshold));
        Assert.All(Enumerable.Range(0, 64), x => Assert.Contains(th.GetPixel(x, 20) & 0xFF, new uint[] { 0, 255 }));
        var po = Run(Pattern(), E(EffectType.Posterize, ("levels", 2)));
        Assert.True(Enumerable.Range(0, 64).Select(x => po.GetPixel(x, 20) & 0xFF).Distinct().Count() <= 2);
        var off = Run(Pattern(), E(EffectType.Offset, ("shiftX", 0.5), ("shiftY", 0)));
        Assert.Equal(Pattern().GetPixel(5, 10), off.GetPixel(37, 10));                // moved half way, wrapped
        Assert.Equal(255, Run(Pattern(), E(EffectType.LinearWipe, ("completion", 0))).Data[3]);
        Assert.Equal(0, Run(Pattern(), E(EffectType.LinearWipe, ("completion", 1))).Data[20 * 256 + 100 + 3]);
        var hue = Run(Pattern(), E(EffectType.HueSaturation, ("saturation", -1)));
        uint hp = hue.GetPixel(30, 30);
        Assert.InRange((int)((hp >> 16) & 0xFF) - (int)(hp & 0xFF), -2, 2);           // fully desaturated

        var dot = new BgraFrame(40, 40);
        for (int y = 15; y < 25; y++) for (int x = 15; x < 25; x++) { int i = y * dot.Stride + x * 4; dot.Data[i + 2] = 255; dot.Data[i + 3] = 255; }
        var stroked = Run(dot, E(EffectType.Stroke, ("width", 4)));
        Assert.Equal(0xFFFFFFFFu, stroked.GetPixel(12, 20));                         // white outline outside the dot
        Assert.Equal(0xFFFF0000u, stroked.GetPixel(20, 20));                         // the dot itself on top
        var choked = Run(dot.Copy(), E(EffectType.MatteChoker, ("choke", 3), ("softness", 0)));
        Assert.Equal(0, choked.Data[16 * choked.Stride + 16 * 4 + 3]);               // edge eaten away
    }

    [Fact]
    public void Echo_AutoOrient_AndSolo()
    {
        var s = new FlowCut.Core.Editing.EditorSession();
        var c = s.AddGenerated(ClipKind.Shape, 0, x =>
        {
            Animation.SetKey(x, Prop.X, 0, 0, 0).Easing = EasingKind.Linear;
            Animation.SetKey(x, Prop.Y, 0, 0, 0).Easing = EasingKind.Linear;
            Animation.SetKey(x, Prop.X, S(2), 0, 0); Animation.SetKey(x, Prop.Y, S(2), 400, 0); // straight down
        }, S(2))!;
        s.AddEffect(c.Id, EffectType.Echo);
        var layers = FrameEvaluator.Evaluate(s.Sequence, _ => null, S(1));
        Assert.Equal(5, layers.Count);                                // 4 echoes + the layer
        Assert.True(layers[0].Opacity < layers[3].Opacity);           // older echoes are fainter
        s.UpdateClip(c.Id, "orient", x => x.AutoOrient = true);
        var m = FrameEvaluator.ClipLayer(s.Sequence, s.Sequence.Find(c.Id)!.Value.Clip, S(1), 0, _ => null)!.Transform;
        Assert.Equal(0, m.A, 6); Assert.Equal(1, m.B, 6);             // rotated 90°: facing down the path
        var other = s.AddGenerated(ClipKind.Text, 0, null, S(2))!;
        var otherTrack = s.Sequence.Find(other.Id)!.Value.Track;
        s.UpdateTrack(otherTrack.Id, "solo", t => t.Solo = true);
        Assert.All(FrameEvaluator.Evaluate(s.Sequence, _ => null, S(1)), l => Assert.Equal(other.Id, l.Clip!.Id));
    }
}

public class StarShapeTests
{
    [Fact]
    public void Star_HasPointsAndHollows_GradientFills()
    {
        var star = new ShapeLayer { Type = ShapeType.Star, Width = 80, Height = 80, Points = 5, InnerRatio = 0.4, Fill = "#FFFFFF" };
        var f = ShapeRasterizer.Render(star, 100, 100, 1, 0, 1);
        Assert.True(f.GetPixel(50, 50) >> 24 > 200);      // centre
        Assert.True(f.GetPixel(50, 13) >> 24 > 200);      // top point
        Assert.True(f.GetPixel(64, 20) >> 24 < 30);       // hollow between the top and the next point
        var poly = ShapeRasterizer.Render(new ShapeLayer { Type = ShapeType.Polygon, Points = 6, Width = 80, Height = 80, Fill = "#FF0000", Fill2 = "#0000FF", GradientAngle = 90 }, 100, 100, 1, 0, 1);
        Assert.True(((poly.GetPixel(20, 50) >> 16) & 0xFF) > (poly.GetPixel(20, 50) & 0xFF));  // red on the left
        Assert.True((poly.GetPixel(80, 50) & 0xFF) > ((poly.GetPixel(80, 50) >> 16) & 0xFF));  // blue on the right
    }
}

public class WipePatternTests
{
    [Fact]
    public void EveryShapeWipe_IsPartwayAtItsMidpoint()
    {
        for (var t = TransitionType.DiamondWipe; t <= TransitionType.LinesWipe; t++)
        {
            var w = new WipePattern(t, 0.5, 1);
            int shown = 0, n = 0;
            for (int y = 0; y < 36; y++) for (int x = 0; x < 64; x++) { n++; if (w.Coverage((x + 0.5) / 64, (y + 0.5) / 36, 16 / 9.0) > 0.5) shown++; }
            if (shown / (double)n is < 0.08 or > 0.92) throw new Exception($"{t}: {shown / (double)n:P0} shown at the midpoint");
            Assert.Equal(0, new WipePattern(t, 0, 1).Coverage(0.5, 0.5, 1.78), 3);
            Assert.Equal(1, new WipePattern(t, 1, 1).Coverage(0.3, 0.7, 1.78), 3);
        }
    }
}

public class CapCutToolTests
{
    [Fact]
    public void Flip_BackgroundBlur_ExtractAudio_SplitScreen()
    {
        var a = Video(5, "a.mp4"); var b = Video(5, "b.mp4");
        var s = Session(a, b);
        s.SetCanvas(64, 36);
        var ca = s.AddToTimeline(a.Id)!;
        var src = new SolidFrameSource(m => m.Id == a.Id ? 0xFFFF0000u : 0xFF0000FFu);
        var r = new FrameRenderer(src, new CpuCompositor());

        // Flip: the layer's own matrix mirrors.
        s.UpdateClip(ca.Id, "flip", c => c.FlipH = true);
        Assert.True(FrameEvaluator.ClipLayer(s.Sequence, s.Sequence.Find(ca.Id)!.Value.Clip, 0, 0, s.Project.FindMedia)!.Transform.A < 0);

        // Blurred background: shrink the clip; the edges are filled (not black).
        s.UpdateClip(ca.Id, "small", c => { c.FlipH = false; c.Scale = 0.5; c.Background = BackgroundFill.Blur; });
        var f = r.Render(s.Snapshot(), S(1), 64, 36);
        Assert.True(((f.GetPixel(2, 2) >> 16) & 0xFF) > 60, $"{f.GetPixel(2, 2):X8}");
        s.UpdateClip(ca.Id, "color", c => { c.Background = BackgroundFill.Color; c.BackgroundColor = "#00FF00"; });
        Assert.Equal(0xFF00FF00u, r.Render(s.Snapshot(), S(1), 64, 36).GetPixel(2, 2));

        // Extract audio
        var audio = s.ExtractAudio(ca.Id)!;
        Assert.Equal(TrackKind.Audio, s.Sequence.Find(audio.Id)!.Value.Track.Kind);
        Assert.Equal(0, s.Sequence.Find(ca.Id)!.Value.Clip.Volume);

        // Split screen: two clips stacked on tracks → left/right halves.
        s.UpdateClip(ca.Id, "reset", c => { c.Scale = 1; c.Background = BackgroundFill.None; });
        s.AddToTimeline(b.Id, 0, s.Sequence.Tracks[1].Id);
        Assert.Equal(2, s.ApplySplitScreen(FlowCut.Core.Editing.EditorSession.SplitLayout.SideBySide));
        f = r.Render(s.Snapshot(), S(1), 64, 36);
        Assert.Equal(0xFFFF0000u, f.GetPixel(10, 18));
        Assert.Equal(0xFF0000FFu, f.GetPixel(54, 18));
    }

    [Fact]
    public void SmoothSkin_SoftensNoise_KeepsEdges()
    {
        var f = new BgraFrame(60, 30) { IsOpaque = true };
        var rnd = new Random(2);
        for (int y = 0; y < 30; y++) for (int x = 0; x < 60; x++)
        {
            int i = y * f.Stride + x * 4; byte v = (byte)((x < 30 ? 120 : 240) + rnd.Next(-6, 7));
            f.Data[i] = f.Data[i + 1] = f.Data[i + 2] = v; f.Data[i + 3] = 255;
        }
        double Var(BgraFrame g) { var vals = Enumerable.Range(2, 20).Select(x => (double)(g.GetPixel(x, 15) & 0xFF)).ToList(); double m = vals.Average(); return vals.Sum(v => (v - m) * (v - m)); }
        var eff = new ResolvedEffect(EffectType.SmoothSkin, new Dictionary<string, double> { ["amount"] = 1, ["radius"] = 3, ["detail"] = 0.35 }, null);
        var o = EffectEngine.Apply(f.Copy(), new[] { eff }, 1, new Layer(), new CompositeContext(60, 30));
        Assert.True(Var(o) < Var(f) * 0.5);
        Assert.True((o.GetPixel(27, 15) & 0xFF) < 160 && (o.GetPixel(33, 15) & 0xFF) > 200); // the big step stays sharp
    }
}
