using FlowCut.Core.Audio;
using FlowCut.Core.Model;
using FlowCut.Core.Persistence;
using FlowCut.Core.Rendering;
using FlowCut.Core.Time;
using static FlowCut.Core.Tests.TestUtil;

namespace FlowCut.Core.Tests;

public class EasingAndKeyframeTests
{
    [Theory]
    [InlineData(EasingKind.Linear)]
    [InlineData(EasingKind.EaseIn)]
    [InlineData(EasingKind.EaseOut)]
    [InlineData(EasingKind.EaseInOut)]
    [InlineData(EasingKind.Overshoot)]
    [InlineData(EasingKind.Bounce)]
    [InlineData(EasingKind.Elastic)]
    [InlineData(EasingKind.Bezier)]
    public void EveryEasing_StartsAt0_EndsAt1(EasingKind k)
    {
        var kf = new Keyframe();
        Assert.Equal(0, Animation.Ease(k, 0, kf), 6);
        Assert.Equal(1, Animation.Ease(k, 1, kf), 6);
    }

    [Fact]
    public void Overshoot_GoesPastTheTarget_Hold_Jumps()
    {
        Assert.True(Enumerable.Range(1, 99).Any(i => Animation.Ease(EasingKind.Overshoot, i / 100.0) > 1.05));
        Assert.Equal(0, Animation.Ease(EasingKind.Hold, 0.99));
    }

    [Fact]
    public void CubicBezier_MatchesCss()
    {
        Assert.Equal(0.5, Animation.CubicBezier(0.42, 0, 0.58, 1, 0.5), 3); // ease-in-out is symmetric
        Assert.Equal(0.3, Animation.CubicBezier(0, 0, 1, 1, 0.3), 3);       // linear handles
        Assert.InRange(Animation.CubicBezier(0.25, 0.1, 0.25, 1, 0.5), 0.78, 0.81); // CSS "ease" ≈ 0.802 at 50%
    }

    [Fact]
    public void Keyframes_Interpolate_WithEasing()
    {
        var c = new Clip { Duration = S(4) };
        Animation.SetKey(c, Prop.X, 0, 0, 0).Easing = EasingKind.Linear;
        Animation.SetKey(c, Prop.X, S(2), 100, 0);
        Assert.Equal(50, Animation.Value(c, Prop.X, S(1)), 6);
        Assert.Equal(0, Animation.Value(c, Prop.X, -5), 6);
        Assert.Equal(100, Animation.Value(c, Prop.X, S(3)), 6); // holds after the last key
    }

    [Fact]
    public void SetProperty_KeyframesWhenAnimated_ElseSetsBase()
    {
        var a = Video(10);
        var s = Session(a);
        var c = s.AddToTimeline(a.Id)!;
        s.SetProperty(c.Id, Prop.Scale, 0.5);
        Assert.Equal(0.5, s.Selected!.Value.Clip.Scale);
        s.ToggleAnimation(c.Id, Prop.Scale);           // stopwatch on: key at 0 with 0.5
        s.SetPlayhead(S(2));
        s.SetProperty(c.Id, Prop.Scale, 1.5);          // new key at 2 s
        var clip = s.Selected!.Value.Clip;
        Assert.Equal(2, clip.Keyframes[Prop.Scale].Count);
        Assert.Equal(1.0, Animation.Value(clip, Prop.Scale, S(1)), 3); // ease-in-out midpoint
        s.ToggleAnimation(c.Id, Prop.Scale);           // stopwatch off keeps the current value
        clip = s.Selected!.Value.Clip;
        Assert.False(Animation.IsAnimated(clip, Prop.Scale));
        Assert.Equal(1.5, clip.Scale, 6);
    }

    [Fact]
    public void Split_KeepsAnimationContinuous()
    {
        var a = Video(10);
        var s = Session(a);
        var c = s.AddToTimeline(a.Id)!;
        s.UpdateClip(c.Id, "anim", x => { Animation.SetKey(x, Prop.X, 0, 0, 0).Easing = EasingKind.Linear; Animation.SetKey(x, Prop.X, S(10), 1000, 0); });
        double before = Animation.Value(s.Selected!.Value.Clip, Prop.X, S(4));
        s.SetPlayhead(S(4));
        s.SplitAtPlayhead();
        var clips = s.Sequence.MainTrack!.Clips;
        Assert.Equal(before, Animation.Value(clips[0], Prop.X, S(4)), 3);
        Assert.Equal(before, Animation.Value(clips[1], Prop.X, 0), 3);
        Assert.Equal(1000, Animation.Value(clips[1], Prop.X, S(6)), 3);
    }

    [Fact]
    public void TrimStart_KeepsKeysOnTheSameContent()
    {
        var a = Video(10);
        var s = Session(a);
        s.SetMagnetic(false);
        var c = s.AddToTimeline(a.Id, 0, s.Sequence.VideoTracks.ElementAt(1).Id)!;
        s.UpdateClip(c.Id, "anim", x => { Animation.SetKey(x, Prop.Opacity, S(2), 0.2, 0); Animation.SetKey(x, Prop.Opacity, S(6), 0.8, 0); });
        double at5 = Animation.Value(s.Selected!.Value.Clip, Prop.Opacity, S(5));
        s.TrimStart(c.Id, S(3));
        var clip = s.Selected!.Value.Clip;
        Assert.Equal(at5, Animation.Value(clip, Prop.Opacity, S(5) - clip.Start), 3);
    }
}

public class SpeedTests
{
    [Fact]
    public void ConstantSpeed_KeepsSourceRange()
    {
        var a = Video(10);
        var s = Session(a);
        var c = s.AddToTimeline(a.Id)!;
        s.SetSpeed(c.Id, 2);
        var clip = s.Selected!.Value.Clip;
        Assert.Equal(S(5), clip.Duration);
        Assert.Equal(S(10), clip.SourceLength);
        Assert.Equal(S(4), clip.SourceTimeAt(S(2)));
    }

    [Fact]
    public void SpeedRamp_IntegratesSpeedCurve()
    {
        var c = new Clip { Duration = S(4) };
        Animation.SetKey(c, Prop.Speed, 0, 1, 0).Easing = EasingKind.Linear;
        Animation.SetKey(c, Prop.Speed, S(4), 3, 0);
        // Average speed 2 over 4 s → 8 s of source.
        Assert.InRange(Flicks.ToSeconds(c.SourceLength), 7.99, 8.01);
        Assert.InRange(Flicks.ToSeconds(Animation.SourceOffset(c, S(2))), 2.99, 3.01); // ∫0..2 (1 + t/2) dt = 3
    }

    [Fact]
    public void Reverse_PlaysSourceBackwards()
    {
        var c = new Clip { Start = 0, Duration = S(4), SourceIn = S(1), Reverse = true };
        Assert.Equal(S(5) - 1, c.SourceTimeAt(0));
        Assert.Equal(S(1) + S(1) - 1, c.SourceTimeAt(S(3)));
    }

    [Fact]
    public void FreezeFrame_InsertsHeldFrameAndPushesTheRest()
    {
        var a = Video(10);
        var s = Session(a);
        var c = s.AddToTimeline(a.Id)!;
        s.SetPlayhead(S(3));
        Assert.True(s.FreezeFrame(c.Id, S(2)));
        var clips = s.Sequence.MainTrack!.Clips;
        Assert.Equal(3, clips.Count);
        var freeze = clips[1];
        Assert.Equal(0, freeze.Speed);
        Assert.Equal(S(3), freeze.SourceTimeAt(freeze.Start + S(1)));
        Assert.Equal(S(5), clips[2].Start);
        Assert.Equal(S(12), s.Sequence.Duration);
    }
}

public class LayerRenderingTests
{
    private static Clip Generated(ClipKind kind) => new() { Kind = kind, Duration = S(5) };

    private static BgraFrame Draw(IReadOnlyList<Layer> layers, Func<Layer, BgraFrame?> src, int w = 40, int h = 40, bool transparent = false)
    {
        var t = new BgraFrame(w, h);
        new CpuCompositor().Composite(t, layers, src, 0xFF000000, new CompositeContext(w, h, 0, transparent));
        return t;
    }

    private static BgraFrame White(int w, int h) { var f = new BgraFrame(w, h) { IsOpaque = true }; f.Fill(0xFFFFFFFF); return f; }

    private static Layer FullLayer(Clip c, int w = 40, int h = 40) =>
        FrameEvaluator.ClipLayer(new Sequence { Width = w, Height = h }, c, 0, 0, _ => null)!;

    [Fact]
    public void Scale_Position_Rotation_AreApplied()
    {
        var c = Generated(ClipKind.Shape);
        c.Scale = 0.5;
        var f = Draw(new[] { FullLayer(c) }, _ => White(40, 40));
        Assert.Equal(255, (int)(f.GetPixel(20, 20) & 0xFF));
        Assert.Equal(0, (int)(f.GetPixel(2, 2) & 0xFF));
        c.Scale = 1; c.X = 30;
        f = Draw(new[] { FullLayer(c) }, _ => White(40, 40));
        Assert.Equal(0, (int)(f.GetPixel(10, 20) & 0xFF));
        Assert.Equal(255, (int)(f.GetPixel(35, 20) & 0xFF));
        // A 40×10 bar rotated 90° becomes vertical.
        c.X = 0; c.Rotation = 90;
        f = Draw(new[] { FullLayer(c) with { ContentW = 40, ContentH = 10, Transform = Affine.Translate(20, 20).Then(Affine.Rotate(90)).Then(Affine.Translate(-20, -5)) } }, _ => White(40, 10));
        Assert.Equal(255, (int)(f.GetPixel(20, 5) & 0xFF));
        Assert.Equal(0, (int)(f.GetPixel(5, 20) & 0xFF));
    }

    [Fact]
    public void EllipseMask_ShowsCentre_Inverted_ShowsCorners()
    {
        var c = Generated(ClipKind.Shape);
        c.Masks.Add(new Mask { Shape = MaskShape.Ellipse, X = 0.25, Y = 0.25, W = 0.5, H = 0.5, Feather = 1 });
        var f = Draw(new[] { FullLayer(c) }, _ => White(40, 40));
        Assert.Equal(255, (int)(f.GetPixel(20, 20) & 0xFF));
        Assert.Equal(0, (int)(f.GetPixel(1, 1) & 0xFF));
        c.Masks[0].Invert = true;
        f = Draw(new[] { FullLayer(c) }, _ => White(40, 40));
        Assert.Equal(0, (int)(f.GetPixel(20, 20) & 0xFF));
        Assert.Equal(255, (int)(f.GetPixel(1, 1) & 0xFF));
    }

    [Fact]
    public void BakedMasks_MatchMaskingWhileDrawing()
    {
        // The GPU preview bakes masks into the layer first; the picture must match the CPU path.
        var c = Generated(ClipKind.Shape);
        c.Masks.Add(new Mask { Shape = MaskShape.Ellipse, X = 0.2, Y = 0.3, W = 0.5, H = 0.4, Feather = 3 });
        c.Masks.Add(new Mask { Shape = MaskShape.Rectangle, X = 0.4, Y = 0.4, W = 0.2, H = 0.2, Invert = true });
        var layer = FullLayer(c) with { Transform = Affine.Translate(20, 20).Then(Affine.Rotate(20)).Then(Affine.ScaleBy(0.8, 0.8)).Then(Affine.Translate(-20, -20)) };
        var direct = Draw(new[] { layer }, _ => White(40, 40));
        var src = White(40, 40);
        CpuCompositor.BakeMasks(src, layer, CpuCompositor.SourcePerCanvasPixel(layer, src));
        var baked = Draw(new[] { layer with { Masks = Array.Empty<Mask>() } }, _ => src);
        int worst = 0; double sum = 0;
        for (int i = 0; i < direct.Data.Length; i++) { int d = Math.Abs(direct.Data[i] - baked.Data[i]); worst = Math.Max(worst, d); sum += d; }
        Assert.True(worst <= 40, $"worst {worst}");
        Assert.True(sum / direct.Data.Length < 1.5, $"mean {sum / direct.Data.Length}");
    }

    [Fact]
    public void PixelTransform_MapsCorners()
    {
        var l = new Layer { ContentW = 100, ContentH = 50, Transform = Affine.Translate(10, 20) };
        var m = CpuCompositor.PixelTransform(l, new BgraFrame(50, 25), 0.5);
        Assert.Equal((5.0, 10.0), m.Apply(0, 0));
        Assert.Equal((55.0, 35.0), m.Apply(50, 25));
    }

    [Fact]
    public void Transparent_Background_KeepsAlpha()
    {
        var c = Generated(ClipKind.Shape);
        c.Scale = 0.5;
        var f = Draw(new[] { FullLayer(c) }, _ => White(40, 40), transparent: true);
        Assert.Equal(0u, f.GetPixel(1, 1) >> 24);
        Assert.Equal(255u, f.GetPixel(20, 20) >> 24);
    }

    [Fact]
    public void AdjustmentLayer_AffectsLayersBelow()
    {
        var seq = new Sequence { Width = 20, Height = 20 };
        var adj = Generated(ClipKind.Adjustment);
        adj.Effects.Add(Effect.Create(EffectType.Invert));
        var below = new Layer { Kind = LayerKind.Solid, SolidArgb = 0xFF204060, ContentW = 20, ContentH = 20 };
        var f = new BgraFrame(20, 20);
        new CpuCompositor().Composite(f, new[] { below, FrameEvaluator.ClipLayer(seq, adj, 0, 1, _ => null)! }, _ => null, 0xFF000000, new CompositeContext(20, 20));
        uint p = f.GetPixel(5, 5);
        Assert.Equal(255 - 0x20, (int)((p >> 16) & 0xFF));
        Assert.Equal(255 - 0x60, (int)(p & 0xFF));
    }

    [Fact]
    public void SolidClip_FillsWithItsColour()
    {
        var c = Generated(ClipKind.Solid);
        c.SolidColor = "#336699";
        var l = FullLayer(c);
        var f = Draw(new[] { l }, _ => null);
        Assert.Equal(0xFF336699u, f.GetPixel(10, 10));
    }

    [Fact]
    public void EveryTransition_RendersAtItsMidpoint()
    {
        foreach (var type in Enum.GetValues<TransitionType>())
        {
            var ma = Video(4); var mb = Video(4);
            var s = Session(ma, mb);
            s.AddToTimeline(ma.Id);
            var b = s.AddToTimeline(mb.Id)!;
            s.SetTransition(b.Id, new Transition { Type = type, Duration = S(1) });
            var layers = FrameEvaluator.Evaluate(s.Sequence, s.Project.FindMedia, S(4));
            Assert.True(layers.Count >= 1, $"{type} produced no layers");
            var f = new BgraFrame(64, 36);
            new CpuCompositor().Composite(f, layers, _ => White(32, 18), 0xFF000000, new CompositeContext(1920, 1080, 4));
        }
    }

    [Fact]
    public void Shake_MovesTheLayerOverTime()
    {
        var c = Generated(ClipKind.Shape);
        c.Effects.Add(Effect.Create(EffectType.Shake));
        var seq = new Sequence { Width = 100, Height = 100 };
        var a = FrameEvaluator.ClipLayer(seq, c, S(0.13), 0, _ => null)!.Transform;
        var b = FrameEvaluator.ClipLayer(seq, c, S(0.71), 0, _ => null)!.Transform;
        Assert.NotEqual(a.Tx, b.Tx);
        Assert.Empty(FrameEvaluator.ClipLayer(seq, c, 0, 0, _ => null)!.Effects); // shake isn't a pixel effect
    }
}

public class EffectTests
{
    private static BgraFrame Solid(int w, int h, uint argb) { var f = new BgraFrame(w, h); f.Fill(argb); return f; }
    private static ResolvedEffect Fx(EffectType t, params (string, double)[] p)
    {
        var d = EffectCatalog.Get(t).Params.ToDictionary(x => x.Name, x => x.Default);
        foreach (var (k, v) in p) d[k] = v;
        return new ResolvedEffect(t, d, null);
    }
    private static BgraFrame Run(BgraFrame f, ResolvedEffect e) =>
        EffectEngine.Apply(f, new[] { e }, 1, new Layer(), new CompositeContext(f.Width, f.Height, 1.0));
    private static (int r, int g, int b, int a) Px(BgraFrame f, int x, int y) { uint p = f.GetPixel(x, y); return ((int)(p >> 16 & 255), (int)(p >> 8 & 255), (int)(p & 255), (int)(p >> 24)); }

    [Fact]
    public void Catalog_CoversEveryEffectType()
    {
        foreach (var t in Enum.GetValues<EffectType>()) Assert.NotNull(EffectCatalog.Get(t));
    }

    [Fact]
    public void EveryEffect_RunsWithDefaults()
    {
        foreach (var info in EffectCatalog.All)
        {
            var f = Solid(32, 24, 0xFF4080C0);
            var r = Run(f, Fx(info.Type));
            Assert.Equal(32, r.Width);
        }
    }

    [Fact]
    public void GaussianBlur_SoftensAnEdge()
    {
        var f = new BgraFrame(40, 4);
        for (int y = 0; y < 4; y++) for (int x = 0; x < 40; x++) { int i = y * f.Stride + x * 4; byte v = (byte)(x < 20 ? 0 : 255); f.Data[i] = f.Data[i + 1] = f.Data[i + 2] = v; f.Data[i + 3] = 255; }
        Run(f, Fx(EffectType.GaussianBlur, ("radius", 4)));
        Assert.InRange(Px(f, 19, 1).r, 60, 195);
        Assert.InRange(Px(f, 2, 1).r, 0, 5);
        Assert.InRange(Px(f, 37, 1).r, 250, 255);
    }

    [Fact]
    public void Exposure_PlusOneStop_Doubles()
    {
        var f = Run(Solid(4, 4, 0xFF404040), Fx(EffectType.ColorCorrect, ("exposure", 1)));
        Assert.InRange(Px(f, 1, 1).r, 127, 129);
    }

    [Fact]
    public void ChromaKey_RemovesGreen_KeepsRed()
    {
        var g = Run(Solid(4, 4, 0xFF00FF00), Fx(EffectType.ChromaKey));
        Assert.Equal(0, Px(g, 1, 1).a);
        var r = Run(Solid(4, 4, 0xFFFF2020), Fx(EffectType.ChromaKey));
        Assert.Equal(255, Px(r, 1, 1).a);
    }

    [Fact]
    public void LumaKey_RemovesDark()
    {
        Assert.Equal(0, Px(Run(Solid(2, 2, 0xFF050505), Fx(EffectType.LumaKey, ("threshold", 0.2))), 0, 0).a);
        Assert.Equal(255, Px(Run(Solid(2, 2, 0xFFF0F0F0), Fx(EffectType.LumaKey, ("threshold", 0.2))), 0, 0).a);
    }

    [Fact]
    public void Curves_IdentityByDefault_AndMonotone()
    {
        var f = Run(Solid(2, 2, 0xFF336699), Fx(EffectType.Curves));
        Assert.Equal((0x33, 0x66, 0x99, 255), Px(f, 0, 0));
        double[] xs = { 0, 0.25, 0.5, 0.75, 1 }, ys = { 0, 0.1, 0.5, 0.9, 1 };
        double prev = -1;
        for (int i = 0; i <= 100; i++) { double v = EffectEngine.MonotoneCubic(xs, ys, i / 100.0); Assert.True(v >= prev - 1e-9); prev = v; }
    }

    [Fact]
    public void Wheels_GainBrightensOneChannel()
    {
        var f = Run(Solid(2, 2, 0xFF808080), Fx(EffectType.ColorWheels, ("gainR", 1.5)));
        var p = Px(f, 0, 0);
        Assert.True(p.r > 180 && Math.Abs(p.g - 128) <= 1);
    }

    [Fact]
    public void HslSecondary_ShiftsOnlyTargetHue()
    {
        var red = Run(Solid(2, 2, 0xFFFF0000), Fx(EffectType.HslSecondary, ("hue", 0), ("range", 30), ("hueShift", 120)));
        Assert.True(Px(red, 0, 0).g > 200, "red should become green");
        var blue = Run(Solid(2, 2, 0xFF0000FF), Fx(EffectType.HslSecondary, ("hue", 0), ("range", 30), ("hueShift", 120)));
        Assert.Equal((0, 0, 255, 255), Px(blue, 0, 0));
    }

    [Fact]
    public void CubeLut_IdentityAndSwap()
    {
        string identity = "LUT_3D_SIZE 2\n0 0 0\n1 0 0\n0 1 0\n1 1 0\n0 0 1\n1 0 1\n0 1 1\n1 1 1\n";
        var lut = CubeLut.Parse(identity);
        lut.Sample(0.2f, 0.4f, 0.6f, out var r, out var g, out var b);
        Assert.Equal(0.2f, r, 4); Assert.Equal(0.4f, g, 4); Assert.Equal(0.6f, b, 4);
        // A LUT that swaps red and blue.
        string swap = "TITLE \"swap\"\nLUT_3D_SIZE 2\n0 0 0\n0 0 1\n0 1 0\n0 1 1\n1 0 0\n1 0 1\n1 1 0\n1 1 1\n";
        var f = Solid(2, 2, 0xFFFF0000);
        EffectEngine.ApplyLut(f, CubeLut.Parse(swap), 1);
        Assert.Equal((0, 0, 255, 255), Px(f, 0, 0));
        Assert.Throws<InvalidDataException>(() => CubeLut.Parse("LUT_3D_SIZE 3\n0 0 0\n"));
    }

    [Fact]
    public void Vignette_DarkensCornersNotCentre()
    {
        var f = Run(Solid(40, 40, 0xFFC0C0C0), Fx(EffectType.Vignette, ("amount", 1)));
        Assert.True(Px(f, 0, 0).r < 150);
        Assert.Equal(0xC0, Px(f, 20, 20).r);
    }

    [Fact]
    public void Mosaic_AveragesBlocks()
    {
        var f = new BgraFrame(4, 4);
        for (int i = 0; i < f.Data.Length; i += 4) { byte v = (byte)(i / 4 % 2 == 0 ? 0 : 200); f.Data[i] = f.Data[i + 1] = f.Data[i + 2] = v; f.Data[i + 3] = 255; }
        Run(f, Fx(EffectType.Mosaic, ("size", 4)));
        Assert.Equal(100, Px(f, 0, 0).r);
        Assert.Equal(100, Px(f, 3, 3).r);
    }
}

public class GeneratorTests
{
    [Fact]
    public void Ellipse_FilledInsideEmptyOutside()
    {
        var s = new ShapeLayer { Type = ShapeType.Ellipse, Width = 20, Height = 20, Fill = "#FF0000" };
        var f = ShapeRasterizer.Render(s, 40, 40, 1, 0, 1);
        Assert.Equal(0xFFFF0000u, f.GetPixel(20, 20));
        Assert.Equal(0u, f.GetPixel(2, 2) >> 24);
    }

    [Fact]
    public void TrimPaths_DrawPartOfTheStroke()
    {
        var s = new ShapeLayer { Type = ShapeType.Ellipse, Width = 30, Height = 30, Fill = null, StrokeWidth = 3, StrokeColor = "#FFFFFF" };
        var full = ShapeRasterizer.Render(s, 40, 40, 1, 0, 1);
        var half = ShapeRasterizer.Render(s, 40, 40, 1, 0, 0.5);
        Assert.True(full.GetPixel(5, 20) >> 24 > 200, "left side drawn when untrimmed");
        Assert.True(half.GetPixel(35, 20) >> 24 > 200, "right side (first half, clockwise from top) drawn");
        Assert.True(half.GetPixel(5, 20) >> 24 < 10, "left side trimmed away");
    }

    [Fact]
    public void Repeater_DrawsCopies()
    {
        var s = new ShapeLayer { Type = ShapeType.Rectangle, Width = 6, Height = 6, Fill = "#FFFFFF", Copies = 3, CopyOffsetX = 12 };
        var f = ShapeRasterizer.Render(s, 40, 20, 1, 0, 1);
        Assert.True(f.GetPixel(8, 10) >> 24 > 200 && f.GetPixel(20, 10) >> 24 > 200 && f.GetPixel(32, 10) >> 24 > 200);
        Assert.True(f.GetPixel(14, 10) >> 24 < 10);
    }

    [Theory]
    [InlineData(ParticlePreset.Snow)]
    [InlineData(ParticlePreset.Sparks)]
    [InlineData(ParticlePreset.Dust)]
    [InlineData(ParticlePreset.Confetti)]
    [InlineData(ParticlePreset.Bubbles)]
    public void Particles_AreDeterministicAndVisible(ParticlePreset preset)
    {
        var p = new ParticleLayer { Preset = preset, Rate = 80 };
        var a = ParticleRenderer.Render(p, 160, 90, 0.2, S(2));
        var b = ParticleRenderer.Render(p, 160, 90, 0.2, S(2));
        Assert.Equal(a.Data, b.Data);
        int visible = 0;
        for (int i = 3; i < a.Data.Length; i += 4) if (a.Data[i] > 20) visible++;
        Assert.True(visible > 10, $"{preset}: {visible} visible pixels");
    }
}

public class Phase2PersistenceAndAudioTests
{
    [Fact]
    public void GeneratedClips_WithAnimationEffectsAndMasks_RoundTrip()
    {
        var a = Video(5);
        var s = Session(a);
        s.AddToTimeline(a.Id);
        var t = s.AddGenerated(ClipKind.Text, 0, c => c.Text!.Text = "Hello")!;
        s.SetPlayhead(S(1));
        s.ToggleAnimation(t.Id, Prop.Opacity);
        var fx = s.AddEffect(t.Id, EffectType.Glow)!;
        s.AddMask(t.Id, MaskShape.Rectangle);
        var json = ProjectSerializer.Serialize(s.Project);
        var p = ProjectSerializer.Deserialize(json);
        var clip = p.Sequence.Find(t.Id)!.Value.Clip;
        Assert.Equal(ClipKind.Text, clip.Kind);
        Assert.Equal("Hello", clip.Text!.Text);
        Assert.True(Animation.IsAnimated(clip, Prop.Opacity));
        Assert.Equal(EffectType.Glow, clip.Effects.Single().Type);
        Assert.Single(clip.Masks);
        Assert.NotEqual(s.Sequence.MainTrack!.Id, p.Sequence.Find(t.Id)!.Value.Track.Id); // text goes on an overlay track
    }

    [Fact]
    public void RemoveEffect_DropsItsKeyframes()
    {
        var s = Session();
        var c = s.AddGenerated(ClipKind.Shape)!;
        var fx = s.AddEffect(c.Id, EffectType.GaussianBlur)!;
        s.ToggleAnimation(c.Id, Prop.Effect(fx.Id, "radius"));
        Assert.Single(s.Selected!.Value.Clip.Keyframes);
        s.RemoveEffect(c.Id, fx.Id);
        Assert.Empty(s.Selected!.Value.Clip.Keyframes);
    }

    [Fact]
    public void VolumeKeyframes_DriveTheMixer()
    {
        var m = Song(4);
        var s = Session(m);
        var c = s.AddToTimeline(m.Id, 0)!;
        s.UpdateClip(c.Id, "duck", x => { Animation.SetKey(x, Prop.Volume, 0, 1, 0).Easing = EasingKind.Linear; Animation.SetKey(x, Prop.Volume, S(2), 0, 0); });
        var clip = s.Selected!.Value.Clip;
        Assert.Equal(0.5, AudioMixer.GainAt(clip, S(1)), 3);
        var buf = new float[20];
        AudioMixer.Mix(s.Snapshot(), S(3), buf, 10, new ConstAudioSource(0.5f));
        Assert.All(buf, v => Assert.Equal(0f, v, 4));
    }
}
