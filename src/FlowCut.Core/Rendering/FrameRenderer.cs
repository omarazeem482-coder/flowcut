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
        double k = width / (double)seq.Width;
        var ctx = new CompositeContext(seq.Width, seq.Height, Flicks.ToSeconds(t), Transparent);
        _compositor.Composite(canvas, layers, l => FrameFor(l, width, height, k, snap), seq.BackgroundArgb(), ctx);
        canvas.Time = t;
        canvas.IsOpaque = !Transparent;
        return canvas;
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
