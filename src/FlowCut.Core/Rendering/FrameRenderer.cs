using FlowCut.Core.Editing;
using FlowCut.Core.Media;
using FlowCut.Core.Model;
using FlowCut.Core.Time;

namespace FlowCut.Core.Rendering;

/// <summary>Evaluates and composites one frame. Used by the preview player and by export.</summary>
public sealed class FrameRenderer
{
    private readonly IFrameSource _source;
    private readonly ICompositor _compositor;
    private readonly ITextRasterizer? _text;

    public FrameRenderer(IFrameSource source, ICompositor compositor, ITextRasterizer? text = null)
    {
        _source = source;
        _compositor = compositor;
        _text = text;
    }

    /// <summary>When true, the background is transparent (alpha export).</summary>
    public bool Transparent { get; set; }

    /// <summary>
    /// Renders time <paramref name="t"/> at <paramref name="width"/>×<paramref name="height"/>
    /// (the canvas size times the preview scale). Pass <paramref name="reuse"/> to avoid allocations.
    /// </summary>
    public BgraFrame Render(RenderSnapshot snap, long t, int width, int height, BgraFrame? reuse = null)
    {
        var seq = snap.Sequence;
        var canvas = reuse != null && reuse.Width == width && reuse.Height == height ? reuse : new BgraFrame(width, height);
        var layers = FrameEvaluator.Evaluate(seq, snap.FindMedia, t);
        var samples = MotionBlurSamples(snap, layers, t);
        if (samples == null) Draw(canvas, snap, layers, t);
        else Blend(canvas, snap, samples);
        canvas.Time = t;
        canvas.IsOpaque = !Transparent;
        return canvas;
    }

    /// <summary>Sub-frames per frame for motion blur (preview can use fewer than export).</summary>
    public int MotionBlurQuality { get; set; } = 10;
    /// <summary>Shutter angle in degrees (180 = half the frame, the film look).</summary>
    public double ShutterAngle { get; set; } = 180;

    private void Draw(BgraFrame canvas, RenderSnapshot snap, IReadOnlyList<Layer> layers, long t)
    {
        var seq = snap.Sequence;
        double k = canvas.Width / (double)seq.Width;
        var ctx = new CompositeContext(seq.Width, seq.Height, Flicks.ToSeconds(t), Transparent);
        _compositor.Composite(canvas, layers, l => FrameFor(l, canvas.Width, canvas.Height, k, snap), seq.BackgroundArgb(), ctx);
    }

    /// <summary>
    /// When a layer with motion blur moves during the shutter, returns the layer lists for each sub-frame.
    /// Only motion-blurred layers move between sub-frames; everything else (and every video's source frame) stays
    /// at the frame's own time, so footage isn't re-decoded and unblurred layers stay sharp.
    /// </summary>
    private List<(long T, List<Layer> Layers)>? MotionBlurSamples(RenderSnapshot snap, List<Layer> center, long t)
    {
        if (!center.Any(l => l.Clip?.MotionBlur == true) || MotionBlurQuality < 2) return null;
        var seq = snap.Sequence;
        long shutter = (long)(seq.Rate.FrameDuration * Math.Clamp(ShutterAngle, 1, 720) / 360);
        var byClip = center.Where(l => l.Clip != null).GroupBy(l => l.Clip!.Id).ToDictionary(g => g.Key, g => g.First());
        var res = new List<(long, List<Layer>)>();
        bool moved = false;
        for (int i = 0; i < MotionBlurQuality; i++)
        {
            long ts = t - shutter / 2 + shutter * (2 * i + 1) / (2L * MotionBlurQuality);
            var sub = FrameEvaluator.Evaluate(seq, snap.FindMedia, Math.Max(0, ts));
            var list = new List<Layer>(sub.Count);
            foreach (var l in sub)
            {
                if (l.Clip == null || !byClip.TryGetValue(l.Clip.Id, out var c0)) continue; // only what is on screen at the frame itself
                if (l.Clip.MotionBlur)
                {
                    var keep = l with { SourceTime = c0.SourceTime, LocalTime = c0.LocalTime };
                    if (!moved && (keep.Transform != c0.Transform || keep.Projection != c0.Projection || Math.Abs(keep.Opacity - c0.Opacity) > 1e-6)) moved = true;
                    list.Add(keep);
                }
                else list.Add(c0);
            }
            // Layers without a clip (none today) and layers that vanished keep their centre version.
            foreach (var c0 in center) if (c0.Clip == null || !list.Any(x => x.Clip?.Id == c0.Clip.Id)) list.Insert(Math.Min(list.Count, center.IndexOf(c0)), c0);
            res.Add((ts, list));
        }
        return moved ? res : null;
    }

    /// <summary>Averages the sub-frames (premultiplied, so transparent edges blend correctly).</summary>
    private void Blend(BgraFrame canvas, RenderSnapshot snap, List<(long T, List<Layer> Layers)> samples)
    {
        int n = canvas.Data.Length;
        var acc = new int[n];
        var tmp = new BgraFrame(canvas.Width, canvas.Height);
        foreach (var (ts, layers) in samples)
        {
            Draw(tmp, snap, layers, ts);
            var d = tmp.Data;
            Parallel.For(0, canvas.Height, y =>
            {
                for (int i = y * canvas.Stride, e = i + canvas.Stride; i < e; i += 4)
                {
                    int a = d[i + 3];
                    acc[i] += d[i] * a; acc[i + 1] += d[i + 1] * a; acc[i + 2] += d[i + 2] * a; acc[i + 3] += a;
                }
            });
        }
        int count = samples.Count;
        var o = canvas.Data;
        Parallel.For(0, canvas.Height, y =>
        {
            for (int i = y * canvas.Stride, e = i + canvas.Stride; i < e; i += 4)
            {
                int asum = acc[i + 3];
                if (asum == 0) { o[i] = o[i + 1] = o[i + 2] = o[i + 3] = 0; continue; }
                o[i] = (byte)Math.Min(255, (acc[i] + asum / 2) / asum);
                o[i + 1] = (byte)Math.Min(255, (acc[i + 1] + asum / 2) / asum);
                o[i + 2] = (byte)Math.Min(255, (acc[i + 2] + asum / 2) / asum);
                o[i + 3] = (byte)Math.Min(255, (asum + count / 2) / count);
            }
        });
    }

    [ThreadStatic] private static int _nesting;

    private BgraFrame? FrameFor(Layer l, int width, int height, double k, RenderSnapshot snap)
    {
        var c = l.Clip;
        switch (l.Kind)
        {
            case LayerKind.Precomp:
                // A nested composition renders like its own little timeline, on a transparent canvas.
                if (c?.CompId is not Guid id || snap.FindComp(id) is not { } comp || _nesting > 8) return null;
                _nesting++;
                try
                {
                    var inner = new FrameRenderer(_source, _compositor, _text) { Transparent = true };
                    var sub = snap with { Sequence = comp };
                    var f = inner.Render(sub, Math.Min(l.SourceTime, Math.Max(0, comp.Duration - 1)), width, height);
                    f.IsOpaque = false;
                    return f;
                }
                finally { _nesting--; }
            case LayerKind.Media:
                // Decode at roughly the size it will be shown, so ½ and ¼ previews decode less.
                double shown = Math.Max(0.05, l.Transform.ScaleFactor * k);
                int mw = (int)Math.Ceiling(l.ContentW * Math.Min(1, shown) + 2), mh = (int)Math.Ceiling(l.ContentH * Math.Min(1, shown) + 2);
                return l.Media == null || c == null ? null : _source.GetFrame(l.Media, l.SourceTime, Math.Max(mw, 16), Math.Max(mh, 16), c.Id);
            case LayerKind.Text:
                return c?.Text == null || _text == null ? null : _text.Render(c.Text, width, height, k, l.LocalTime);
            case LayerKind.Shape:
                return c?.Shape == null ? null : ShapeRasterizer.Render(c.Shape, width, height, k,
                    Animation.Value(c, Prop.TrimStart, l.LocalTime), Animation.Value(c, Prop.TrimEnd, l.LocalTime));
            case LayerKind.Particles:
                return c?.Particles == null ? null : ParticleRenderer.Render(c.Particles, width, height, k, l.LocalTime);
            default:
                return null;
        }
    }

    /// <summary>Stream keys (clip ids) that will be needed around time t; lets the source free idle decoders.</summary>
    public static IReadOnlyCollection<Guid> ActiveStreams(RenderSnapshot snap, long t, long lookaround)
    {
        var set = new HashSet<Guid>();
        foreach (var tr in snap.Sequence.Tracks)
            foreach (var c in tr.Clips)
                if (c.Start - lookaround <= t && t < c.End + lookaround) set.Add(c.Id);
        // Clips inside compositions keep their decoders while any precomp could show them.
        if (set.Count > 0)
            foreach (var comp in snap.Comps.Values)
                foreach (var tr in comp.Tracks)
                    foreach (var c in tr.Clips) set.Add(c.Id);
        return set;
    }
}
