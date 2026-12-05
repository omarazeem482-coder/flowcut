using FlowCut.Core.Editing;
using FlowCut.Core.Media;

namespace FlowCut.Core.Rendering;

/// <summary>Evaluates and composites one frame. Used by the preview player and by export.</summary>
public sealed class FrameRenderer
{
    private readonly IFrameSource _source;
    private readonly ICompositor _compositor;

    public FrameRenderer(IFrameSource source, ICompositor compositor)
    {
        _source = source;
        _compositor = compositor;
    }

    /// <summary>
    /// Renders time <paramref name="t"/> at <paramref name="width"/>×<paramref name="height"/>
    /// (the canvas size times the preview scale). Pass <paramref name="reuse"/> to avoid allocations.
    /// </summary>
    public BgraFrame Render(RenderSnapshot snap, long t, int width, int height, BgraFrame? reuse = null)
    {
        var canvas = reuse != null && reuse.Width == width && reuse.Height == height ? reuse : new BgraFrame(width, height);
        var layers = FrameEvaluator.Evaluate(snap.Sequence, snap.FindMedia, t);
        _compositor.Composite(canvas, layers, l => l.Media == null || l.Clip == null ? null :
            _source.GetFrame(l.Media, l.SourceTime, width, height, l.Clip.Id), snap.Sequence.BackgroundArgb());
        canvas.Time = t;
        return canvas;
    }

    /// <summary>Stream keys (clip ids) that will be needed around time t; lets the source free idle decoders.</summary>
    public static IReadOnlyCollection<Guid> ActiveStreams(RenderSnapshot snap, long t, long lookaround)
    {
        var set = new HashSet<Guid>();
        foreach (var tr in snap.Sequence.Tracks)
            foreach (var c in tr.Clips)
                if (c.Start - lookaround <= t && t < c.End + lookaround) set.Add(c.Id);
        return set;
    }
}
