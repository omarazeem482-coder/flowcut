using FlowCut.Core.Model;

namespace FlowCut.Core.Rendering;

public static class Easing
{
    public static double Apply(EasingKind k, double u)
    {
        u = Math.Clamp(u, 0, 1);
        return k switch
        {
            EasingKind.Linear => u,
            EasingKind.EaseIn => u * u * u,
            EasingKind.EaseOut => 1 - Math.Pow(1 - u, 3),
            _ => u < 0.5 ? 4 * u * u * u : 1 - Math.Pow(-2 * u + 2, 3) / 2,
        };
    }
}

public enum LayerKind { Media, Solid }

/// <summary>Normalised rectangle (0..1 of the canvas).</summary>
public readonly record struct NRect(double X, double Y, double W, double H)
{
    public static readonly NRect Full = new(0, 0, 1, 1);
}

/// <summary>One thing to draw for a frame, bottom to top. Geometry is relative to the canvas.</summary>
public sealed record Layer
{
    public LayerKind Kind { get; init; }
    public Clip? Clip { get; init; }
    public MediaAsset? Media { get; init; }
    /// <summary>Source time to decode (already clamped into the media).</summary>
    public long SourceTime { get; init; }
    public double Opacity { get; init; } = 1;
    public BlendMode Blend { get; init; } = BlendMode.Normal;
    /// <summary>Offset as a fraction of canvas width/height (push and slide).</summary>
    public double OffsetX { get; init; }
    public double OffsetY { get; init; }
    public double Scale { get; init; } = 1;
    /// <summary>Only pixels inside this canvas rectangle are drawn (wipe).</summary>
    public NRect Reveal { get; init; } = NRect.Full;
    public uint SolidArgb { get; init; }
    public int TrackIndex { get; init; }
}

/// <summary>
/// Turns (sequence, time) into a list of layers. This is the single source of truth
/// for "what is on screen at time t", shared by preview, export and tests.
/// </summary>
public static class FrameEvaluator
{
    public static List<Layer> Evaluate(Sequence seq, Func<Guid, MediaAsset?> media, long t)
    {
        var layers = new List<Layer>();
        int ti = 0;
        foreach (var track in seq.VideoTracks)
        {
            int index = ti++;
            if (track.Hidden) continue;
            EvaluateTrack(seq, track, index, media, t, layers);
        }
        return layers;
    }

    private static void EvaluateTrack(Sequence seq, Track track, int index, Func<Guid, MediaAsset?> media, long t, List<Layer> layers)
    {
        // A transition window [cut - d/2, cut + d/2) overrides normal clip display.
        foreach (var b in track.Clips)
        {
            var tr = b.TransitionIn;
            if (tr == null || tr.Duration <= 0) continue;
            long w0 = b.Start - tr.Duration / 2, w1 = w0 + tr.Duration;
            if (t < w0 || t >= w1) continue;
            var a = track.AdjacentBefore(b);
            double p = Easing.Apply(tr.Easing, (t - w0) / (double)tr.Duration);
            AddTransition(tr, a, b, p, t, seq, index, media, layers);
            return;
        }
        var c = track.ClipAt(t);
        if (c == null) return;
        var l = MediaLayer(c, t, index, media);
        if (l != null) layers.Add(l);
    }

    private static Layer? MediaLayer(Clip c, long t, int index, Func<Guid, MediaAsset?> media)
    {
        var m = media(c.MediaId);
        if (m == null || m.Kind == MediaKind.Audio) return null;
        long src = 0;
        if (!m.IsStill)
        {
            src = c.SourceTimeAt(t);
            long last = m.Duration > 0 ? Math.Max(0, m.Duration - 1) : long.MaxValue;
            src = Math.Clamp(src, 0, last); // hold the edge frame when a transition runs past the handles
        }
        return new Layer { Kind = LayerKind.Media, Clip = c, Media = m, SourceTime = src, Opacity = c.Opacity, Blend = c.Blend, TrackIndex = index };
    }

    private static void AddTransition(Transition tr, Clip? a, Clip b, double p, long t, Sequence seq, int index, Func<Guid, MediaAsset?> media, List<Layer> layers)
    {
        var la = a == null ? null : MediaLayer(a, t, index, media);
        var lb = MediaLayer(b, t, index, media);
        double dx = 0, dy = 0;
        switch (tr.Direction)
        {
            case TransitionDirection.Left: dx = 1; break;   // incoming content travels leftwards, from the right edge
            case TransitionDirection.Right: dx = -1; break;
            case TransitionDirection.Up: dy = 1; break;
            case TransitionDirection.Down: dy = -1; break;
        }
        switch (tr.Type)
        {
            case TransitionType.CrossDissolve:
                if (la != null) layers.Add(la);
                if (lb != null) layers.Add(lb with { Opacity = lb.Opacity * p });
                break;

            case TransitionType.DipToBlack:
            case TransitionType.DipToWhite:
            {
                uint col = tr.Type == TransitionType.DipToBlack ? 0xFF000000u : 0xFFFFFFFFu;
                if (p < 0.5) { if (la != null) layers.Add(la); }
                else if (lb != null) layers.Add(lb);
                double o = p < 0.5 ? p * 2 : (1 - p) * 2;
                layers.Add(new Layer { Kind = LayerKind.Solid, SolidArgb = col, Opacity = o, TrackIndex = index });
                break;
            }

            case TransitionType.Wipe:
            {
                if (la != null) layers.Add(la);
                NRect r = tr.Direction switch
                {
                    TransitionDirection.Left => new(1 - p, 0, p, 1),
                    TransitionDirection.Right => new(0, 0, p, 1),
                    TransitionDirection.Up => new(0, 1 - p, 1, p),
                    _ => new(0, 0, 1, p),
                };
                if (lb != null) layers.Add(lb with { Reveal = r });
                break;
            }

            case TransitionType.Slide:
                if (la != null) layers.Add(la);
                if (lb != null) layers.Add(lb with { OffsetX = dx * (1 - p), OffsetY = dy * (1 - p) });
                break;

            case TransitionType.Push:
                if (la != null) layers.Add(la with { OffsetX = -dx * p, OffsetY = -dy * p });
                if (lb != null) layers.Add(lb with { OffsetX = dx * (1 - p), OffsetY = dy * (1 - p) });
                break;
        }
    }
}
