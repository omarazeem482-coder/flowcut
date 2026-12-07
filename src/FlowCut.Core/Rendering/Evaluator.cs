using FlowCut.Core.Model;
using FlowCut.Core.Time;

namespace FlowCut.Core.Rendering;

public static class Easing
{
    public static double Apply(EasingKind k, double u) => Animation.Ease(k, u);
}

public enum LayerKind { Media, Solid, Text, Shape, Particles, Adjustment, Precomp }

/// <summary>Normalised rectangle (0..1 of the canvas).</summary>
public readonly record struct NRect(double X, double Y, double W, double H)
{
    public static readonly NRect Full = new(0, 0, 1, 1);
}

/// <summary>2D affine transform: x' = A·x + C·y + Tx, y' = B·x + D·y + Ty.</summary>
public readonly record struct Affine(double A, double B, double C, double D, double Tx, double Ty)
{
    public static readonly Affine Identity = new(1, 0, 0, 1, 0, 0);
    public static Affine Translate(double x, double y) => new(1, 0, 0, 1, x, y);
    public static Affine ScaleBy(double sx, double sy) => new(sx, 0, 0, sy, 0, 0);
    public static Affine Rotate(double degrees)
    {
        double r = degrees * Math.PI / 180, c = Math.Cos(r), s = Math.Sin(r);
        return new(c, s, -s, c, 0, 0);
    }
    /// <summary>this ∘ o: apply <paramref name="o"/> first, then this.</summary>
    public Affine Then(Affine o) => new(A * o.A + C * o.B, B * o.A + D * o.B, A * o.C + C * o.D, B * o.C + D * o.D, A * o.Tx + C * o.Ty + Tx, B * o.Tx + D * o.Ty + Ty);
    public (double X, double Y) Apply(double x, double y) => (A * x + C * y + Tx, B * x + D * y + Ty);
    public double Det => A * D - B * C;
    public Affine Invert()
    {
        double det = Det;
        if (Math.Abs(det) < 1e-12) return new(0, 0, 0, 0, 0, 0);
        double ia = D / det, ib = -B / det, ic = -C / det, id = A / det;
        return new(ia, ib, ic, id, -(ia * Tx + ic * Ty), -(ib * Tx + id * Ty));
    }
    /// <summary>Average linear scale factor.</summary>
    public double ScaleFactor => Math.Sqrt(Math.Abs(Det));
    public bool IsAxisAligned => Math.Abs(B) < 1e-9 && Math.Abs(C) < 1e-9;
}

/// <summary>An effect with its parameter values resolved at the current time.</summary>
public sealed record ResolvedEffect(EffectType Type, IReadOnlyDictionary<string, double> P, string? LutPath)
{
    public string? Shader { get; init; }
    public double this[string name] => P.TryGetValue(name, out var v) ? v : EffectCatalog.Get(Type).Default(name);
}

/// <summary>One thing to draw for a frame, bottom to top. Geometry is in sequence (canvas) pixels.</summary>
public sealed record Layer
{
    public LayerKind Kind { get; init; }
    public Clip? Clip { get; init; }
    public MediaAsset? Media { get; init; }
    /// <summary>Source time to decode (already clamped into the media).</summary>
    public long SourceTime { get; init; }
    /// <summary>Time since the clip started (for text animators, particles, noise effects).</summary>
    public long LocalTime { get; init; }
    public double Opacity { get; init; } = 1;
    public BlendMode Blend { get; init; } = BlendMode.Normal;
    /// <summary>Content size in its own pixels (media size, or the canvas for generated layers).</summary>
    public double ContentW { get; init; }
    public double ContentH { get; init; }
    /// <summary>Maps content pixels to canvas pixels.</summary>
    public Affine Transform { get; init; } = Affine.Identity;
    /// <summary>Only pixels inside this canvas rectangle are drawn (wipe).</summary>
    public NRect Reveal { get; init; } = NRect.Full;
    /// <summary>Reveal is a centred ellipse of this radius (fraction of the canvas diagonal) instead (iris).</summary>
    public double? RevealCircle { get; init; }
    /// <summary>Noise-dissolve threshold 0..1 (ink transition); null = off.</summary>
    public double? Dissolve { get; init; }
    public uint SolidArgb { get; init; }
    public IReadOnlyList<ResolvedEffect> Effects { get; init; } = Array.Empty<ResolvedEffect>();
    public IReadOnlyList<Mask> Masks { get; init; } = Array.Empty<Mask>();
    public int TrackIndex { get; init; }
    /// <summary>Shape-wipe transition: which pixels of this layer are already revealed.</summary>
    public WipePattern? Wipe { get; init; }
    /// <summary>Drop shadow drawn under the layer (distance, angle, softness, opacity).</summary>
    public ResolvedEffect? Shadow { get; init; }
    /// <summary>3D layers: content units → canvas pixels through the camera (null for 2D layers).</summary>
    public Homography? Projection { get; init; }
    /// <summary>3D layers: distance from the camera (for sorting and depth of field).</summary>
    public double Depth { get; init; }
    /// <summary>Track matte: the stencil layer (from the track above) and how to read it.</summary>
    public Layer? MatteLayer { get; init; }
    public MatteMode Matte { get; init; }

    /// <summary>Convenience for tests and simple transitions: offset as a fraction of the canvas.</summary>
    public double OffsetX { get; init; }
    public double OffsetY { get; init; }
    public double Scale { get; init; } = 1;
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
        var prevSeq = Expressions.CurrentSequence;
        Expressions.CurrentSequence = seq; // for layer("Name") links in expressions
        try
        {
            bool solo = seq.Tracks.Any(tr => tr.Solo);
            foreach (var track in seq.VideoTracks)
            {
                int index = ti++;
                if (track.Hidden || (solo && !track.Solo)) continue;
                EvaluateTrack(seq, track, index, media, t, layers);
            }
        }
        finally { Expressions.CurrentSequence = prevSeq; }
        return SortDepth(ApplyMattes(layers));
    }

    /// <summary>Neighbouring 3D layers are drawn far-to-near, so nearer ones cover farther ones (like After Effects).</summary>
    private static List<Layer> SortDepth(List<Layer> layers)
    {
        for (int i = 0; i < layers.Count; i++)
        {
            if (layers[i].Projection == null) continue;
            int j = i;
            while (j < layers.Count && layers[j].Projection != null) j++;
            if (j - i > 1)
            {
                var run = layers.GetRange(i, j - i).Select((l, n) => (l, n)).OrderByDescending(x => x.l.Depth).ThenBy(x => x.n).Select(x => x.l).ToList();
                for (int n = 0; n < run.Count; n++) layers[i + n] = run[n];
            }
            i = j;
        }
        return layers;
    }

    /// <summary>A layer with a track matte takes the layer on the next track up as its stencil; that layer isn't drawn itself.</summary>
    private static List<Layer> ApplyMattes(List<Layer> layers)
    {
        if (!layers.Any(l => l.Clip?.Matte is not (null or MatteMode.None))) return layers;
        var res = new List<Layer>();
        var used = new HashSet<Layer>(ReferenceEqualityComparer.Instance);
        for (int i = 0; i < layers.Count; i++)
        {
            var l = layers[i];
            if (used.Contains(l)) continue;
            if (l.Clip?.Matte is MatteMode mm && mm != MatteMode.None)
            {
                var above = layers.Skip(i + 1).FirstOrDefault(x => x.TrackIndex == l.TrackIndex + 1);
                if (above != null)
                {
                    used.Add(above);
                    res.Add(l with { MatteLayer = above, Matte = mm });
                    continue;
                }
            }
            res.Add(l);
        }
        return res;
    }

    private static void EvaluateTrack(Sequence seq, Track track, int index, Func<Guid, MediaAsset?> media, long t, List<Layer> layers)
    {
        foreach (var b in track.Clips)
        {
            var tr = b.TransitionIn;
            if (tr == null || tr.Duration <= 0) continue;
            long w0 = b.Start - tr.Duration / 2, w1 = w0 + tr.Duration;
            if (t < w0 || t >= w1) continue;
            var a = track.AdjacentBefore(b);
            double raw = (t - w0) / (double)tr.Duration;
            AddTransition(tr, a, b, Animation.Ease(tr.Easing, raw), raw, t, seq, index, media, layers);
            return;
        }
        var c = track.ClipAt(t);
        if (c == null) return;
        // Echo: fading copies of the layer from a moment ago, drawn underneath it.
        if (c.Effects.FirstOrDefault(e => e.Enabled && e.Type == EffectType.Echo) is { } echo)
        {
            double delay = echo.Params.GetValueOrDefault("delay", 0.1), decay = echo.Params.GetValueOrDefault("decay", 0.6);
            int count = (int)Math.Clamp(echo.Params.GetValueOrDefault("count", 4), 1, 12);
            for (int i = count; i >= 1; i--)
            {
                long te = t - Flicks.FromSeconds(delay * i);
                if (te < c.Start) continue;
                if (ClipLayer(seq, c, te, index, media) is { } ghost) layers.Add(With(ghost, Math.Pow(decay, i)));
            }
        }
        var l = ClipLayer(seq, c, t, index, media);
        if (l != null && c.Background != BackgroundFill.None) layers.Add(BackgroundLayer(seq, c, l));
        if (l != null) layers.Add(l);
    }

    /// <summary>Builds the layer for clip <paramref name="c"/> at timeline time t (keyframes, effects, masks applied).</summary>
    public static Layer? ClipLayer(Sequence seq, Clip c, long t, int index, Func<Guid, MediaAsset?> media,
        double offX = 0, double offY = 0, double extraScale = 1, double extraRot = 0, double scaleXOnly = 1)
    {
        // Posterize time: the layer only updates N times a second (stop-motion / anime look).
        if (c.Effects.FirstOrDefault(e => e.Enabled && e.Type == EffectType.PosterizeTime) is { } pt)
        {
            double fps = Math.Clamp(pt.Params.TryGetValue("fps", out var pv) ? pv : 8, 1, 120);
            long step = (long)(Flicks.PerSecond / fps);
            t = c.Start + (t - c.Start) / step * step;
        }
        long lt = Math.Clamp(t - c.Start, 0, Math.Max(0, c.Duration - 1));
        double W = seq.Width, H = seq.Height;
        MediaAsset? m = null;
        double cw, ch;
        long src = 0;
        LayerKind kind;
        switch (c.Kind)
        {
            case ClipKind.Media:
                m = media(c.MediaId);
                if (m == null || m.Kind == MediaKind.Audio) return null;
                kind = LayerKind.Media;
                cw = Math.Max(1, m.Width); ch = Math.Max(1, m.Height);
                if (!m.IsStill)
                {
                    src = c.SourceTimeAt(t);
                    long last = m.Duration > 0 ? Math.Max(0, m.Duration - 1) : long.MaxValue;
                    src = Math.Clamp(src, 0, last); // hold the edge frame when a transition runs past the handles
                }
                break;
            case ClipKind.Text: kind = LayerKind.Text; cw = W; ch = H; break;
            case ClipKind.Shape: kind = LayerKind.Shape; cw = W; ch = H; break;
            case ClipKind.Particles: kind = LayerKind.Particles; cw = W; ch = H; break;
            case ClipKind.Adjustment: kind = LayerKind.Adjustment; cw = W; ch = H; break;
            case ClipKind.Null: return null; // invisible: only moves its children
            case ClipKind.Camera: return null; // a viewpoint for 3D layers, not a picture
            case ClipKind.Precomp:
                if (c.CompId == null) return null;
                kind = LayerKind.Precomp; cw = W; ch = H; // compositions share the canvas size
                src = Math.Max(0, c.SourceTimeAt(t));
                break;
            default: kind = LayerKind.Solid; cw = W; ch = H; break;
        }

        double x = Animation.Value(c, Prop.X, lt), y = Animation.Value(c, Prop.Y, lt);
        double scale = Animation.Value(c, Prop.Scale, lt) * extraScale;
        double rot = Animation.Value(c, Prop.Rotation, lt) + extraRot;
        double opacity = Math.Clamp(Animation.Value(c, Prop.Opacity, lt), 0, 1);
        double ax = Animation.Value(c, Prop.AnchorX, lt), ay = Animation.Value(c, Prop.AnchorY, lt);
        if (c.Animators.Count > 0)
        {
            double secs = lt / (double)Flicks.PerSecond;
            var off = Animators.Evaluate(c, secs, Animators.SampleLevel(c.Id, secs));
            x += off.Dx; y += off.Dy; rot += off.Drot; scale *= off.ScaleMul; opacity = Math.Clamp(opacity * off.OpacityMul, 0, 1);
        }
        if (c.AutoOrient)
        {
            // Face the direction of travel: the angle of the motion path at this moment.
            long h = Flicks.PerSecond / 60;
            long a0 = Math.Max(0, lt - h), a1 = Math.Min(Math.Max(0, c.Duration - 1), lt + h);
            double vx = Animation.Value(c, Prop.X, a1) - Animation.Value(c, Prop.X, a0), vy = Animation.Value(c, Prop.Y, a1) - Animation.Value(c, Prop.Y, a0);
            if (vx * vx + vy * vy > 1e-6) rot += Math.Atan2(vy, vx) * 180 / Math.PI;
        }

        var effects = new List<ResolvedEffect>();
        ResolvedEffect? shadow = null;
        foreach (var fx in c.Effects)
        {
            if (!fx.Enabled) continue;
            var info = EffectCatalog.Get(fx.Type);
            var vals = new Dictionary<string, double>();
            foreach (var p in info.Params) vals[p.Name] = Animation.Value(c, Prop.Effect(fx.Id, p.Name), lt);
            var r = new ResolvedEffect(fx.Type, vals, fx.LutPath) { Shader = fx.Shader };
            if (fx.Type == EffectType.Shake)
            {
                // Camera shake moves the layer instead of filtering pixels.
                double ts = Flicks.ToSeconds(t), f = r["frequency"];
                x += r["amount"] * Noise.Smooth(ts * f, 11);
                y += r["amount"] * Noise.Smooth(ts * f, 23);
                rot += r["rotation"] * Noise.Smooth(ts * f, 37);
                continue;
            }
            if (fx.Type == EffectType.DropShadow) { shadow = r; continue; } // drawn by the compositor under the layer
            effects.Add(r);
        }

        double fit = kind == LayerKind.Media ? Math.Min(W / cw, H / ch) : 1;
        var M = Affine.Translate(W / 2 + x + offX * W, H / 2 + y + offY * H)
            .Then(Affine.Rotate(rot))
            .Then(Affine.ScaleBy(fit * scale * scaleXOnly * (c.FlipH ? -1 : 1), fit * scale * (c.FlipV ? -1 : 1)))
            .Then(Affine.Translate(-ax * cw, -ay * ch));
        var parent = c.ParentId != null ? ParentDelta(seq, c, t, 0) : Affine.Identity;
        if (c.ParentId != null) M = parent.Then(M);

        Homography? projection = null;
        double depth = 0;
        if (c.Is3D && kind != LayerKind.Adjustment)
        {
            double z = Animation.Value(c, Prop.Z, lt), rx = Animation.Value(c, Prop.RotationX, lt), ry = Animation.Value(c, Prop.RotationY, lt);
            var world = Mat.Mul(Mat.Translate(W / 2 + x + offX * W, H / 2 + y + offY * H, z),
                Mat.Mul(Mat.RotY(ry), Mat.Mul(Mat.RotX(rx), Mat.Mul(Mat.RotZ(rot),
                Mat.Mul(Mat.Scale(fit * scale * scaleXOnly * (c.FlipH ? -1 : 1), fit * scale * (c.FlipV ? -1 : 1), 1), Mat.Translate(-ax * cw, -ay * ch, 0))))));
            if (c.ParentId != null)
                world = Mat.Mul(new double[] { parent.A, parent.C, 0, parent.Tx, parent.B, parent.D, 0, parent.Ty, 0, 0, 1, 0, 0, 0, 0, 1 }, world);
            var cam = CameraState.For(seq, t);
            if (cam.Project(seq, world, cw, ch, ax * cw, ay * ch) is not (Homography hp, double d)) return null; // behind the camera
            projection = hp; depth = d;
            if (cam.Aperture > 0)
            {
                // Depth of field: the further from the focus distance, the softer.
                double blur = cam.Aperture * Math.Abs(d - cam.Focus) / Math.Max(1, cam.Focus);
                if (blur >= 0.3) effects.Add(new ResolvedEffect(EffectType.GaussianBlur, new Dictionary<string, double> { ["radius"] = Math.Min(blur, 150) }, null));
            }
            // Scene light: shade the layer by how much it faces the light.
            if (seq.Light.Enabled)
            {
                double stops = Lighting.ShadeStops(rx, ry, seq.Light);
                if (Math.Abs(stops) > 0.002)
                    effects.Add(new ResolvedEffect(EffectType.Exposure, new Dictionary<string, double> { ["stops"] = stops, ["offset"] = 0, ["gamma"] = 1 }, null));
                if (c.CastShadow)
                {
                    var (sa, sd) = Lighting.Shadow(seq.Light, depth);
                    shadow = new ResolvedEffect(EffectType.DropShadow, new Dictionary<string, double>
                        { ["distance"] = sd, ["angle"] = sa, ["softness"] = 16, ["opacity"] = Math.Clamp(0.4 + seq.Light.Intensity * 0.3, 0, 0.85) }, null);
                }
            }
        }

        if (c.CornerPin && kind != LayerKind.Adjustment)
        {
            (double, double) Pin(int i) => (Animation.Value(c, Prop.PinX(i), lt), Animation.Value(c, Prop.PinY(i), lt));
            projection = Homography.FromQuad(cw, ch, Pin(0), Pin(1), Pin(2), Pin(3));
            depth = 0;
        }

        uint solid = 0xFF000000;
        if (kind == LayerKind.Solid) solid = ParseColor(c.SolidColor ?? "#000000");

        return new Layer
        {
            Kind = kind, Clip = c, Media = m, SourceTime = src, LocalTime = lt, Opacity = opacity, Blend = c.Blend,
            ContentW = cw, ContentH = ch, Transform = M, SolidArgb = solid, Effects = effects, Masks = c.Masks, TrackIndex = index,
            Projection = projection, Depth = depth, Shadow = shadow,
        };
    }

    /// <summary>The canvas behind a clip: a blurred copy scaled to fill the frame, or a solid colour.</summary>
    private static Layer BackgroundLayer(Sequence seq, Clip c, Layer l)
    {
        if (c.Background == BackgroundFill.Color || l.Kind != LayerKind.Media)
            return new Layer { Kind = LayerKind.Solid, SolidArgb = ParseColor(c.BackgroundColor), ContentW = seq.Width, ContentH = seq.Height, TrackIndex = l.TrackIndex, Opacity = l.Opacity };
        double fill = Math.Max(seq.Width / l.ContentW, seq.Height / l.ContentH) * 1.08;
        var M = Affine.Translate(seq.Width / 2.0, seq.Height / 2.0).Then(Affine.ScaleBy(fill, fill)).Then(Affine.Translate(-l.ContentW / 2, -l.ContentH / 2));
        var blur = new ResolvedEffect(EffectType.GaussianBlur, new Dictionary<string, double> { ["radius"] = 45 }, null);
        var dim = new ResolvedEffect(EffectType.ColorCorrect, new Dictionary<string, double> { ["exposure"] = -0.35 }, null);
        return l with { Transform = M, Projection = null, Masks = Array.Empty<Mask>(), Effects = new[] { blur, dim }, Shadow = null, Wipe = null, Opacity = l.Opacity, Blend = BlendMode.Normal };
    }

    /// <summary>
    /// How a child's parent chain has moved since the link was made: parent pose now ∘ parent pose at link time⁻¹,
    /// composed up the chain (a null can have its own parent).
    /// </summary>
    public static Affine ParentDelta(Sequence seq, Clip child, long t, int depth)
    {
        if (child.ParentId is not Guid pid || depth > 16 || seq.Find(pid) is not (Track, Clip p)) return Affine.Identity;
        long lt = Math.Clamp(t - p.Start, 0, Math.Max(0, p.Duration - 1));
        Affine Pose(double x, double y, double rot, double scale) =>
            Affine.Translate(seq.Width / 2.0 + x, seq.Height / 2.0 + y).Then(Affine.Rotate(rot)).Then(Affine.ScaleBy(scale, scale));
        var now = Pose(Animation.Value(p, Prop.X, lt), Animation.Value(p, Prop.Y, lt), Animation.Value(p, Prop.Rotation, lt), Animation.Value(p, Prop.Scale, lt));
        var rest = Pose(child.ParentRestX, child.ParentRestY, child.ParentRestRotation, child.ParentRestScale);
        return ParentDelta(seq, p, t, depth + 1).Then(now).Then(rest.Invert());
    }

    public static uint ParseColor(string hex)
    {
        var s = hex.TrimStart('#');
        if (s.Length == 6 && uint.TryParse(s, System.Globalization.NumberStyles.HexNumber, null, out var rgb)) return 0xFF000000u | rgb;
        if (s.Length == 8 && uint.TryParse(s, System.Globalization.NumberStyles.HexNumber, null, out var argb)) return argb;
        return 0xFF000000u;
    }

    private static Layer With(Layer l, double opacityMul = 1, IEnumerable<ResolvedEffect>? extra = null) =>
        l with { Opacity = l.Opacity * opacityMul, Effects = extra == null ? l.Effects : l.Effects.Concat(extra).ToList() };

    private static ResolvedEffect Fx(EffectType t, params (string, double)[] p) => new(t, p.ToDictionary(x => x.Item1, x => x.Item2), null);

    private static void AddTransition(Transition tr, Clip? a, Clip b, double p, double raw, long t, Sequence seq, int index,
        Func<Guid, MediaAsset?> media, List<Layer> layers)
    {
        double dx = 0, dy = 0;
        switch (tr.Direction)
        {
            case TransitionDirection.Left: dx = 1; break;   // incoming content travels leftwards, from the right edge
            case TransitionDirection.Right: dx = -1; break;
            case TransitionDirection.Up: dy = 1; break;
            case TransitionDirection.Down: dy = -1; break;
        }
        Layer? A(double ox = 0, double oy = 0, double s = 1, double r = 0, double sx = 1) => a == null ? null : ClipLayer(seq, a, t, index, media, ox, oy, s, r, sx);
        Layer? B(double ox = 0, double oy = 0, double s = 1, double r = 0, double sx = 1) => ClipLayer(seq, b, t, index, media, ox, oy, s, r, sx);
        void Add(Layer? l) { if (l != null) layers.Add(l); }
        Layer Solid(uint argb, double o, BlendMode blend = BlendMode.Normal) => new()
        {
            Kind = LayerKind.Solid, SolidArgb = argb, Opacity = o, Blend = blend, ContentW = seq.Width, ContentH = seq.Height, TrackIndex = index,
        };
        double bump = Math.Sin(Math.PI * Math.Clamp(raw, 0, 1)); // 0 → 1 → 0 across the transition

        switch (tr.Type)
        {
            case TransitionType.CrossDissolve:
                Add(A());
                if (B() is { } lb) layers.Add(With(lb, p));
                break;
            case TransitionType.DipToBlack:
            case TransitionType.DipToWhite:
                Add(p < 0.5 ? A() : B());
                layers.Add(Solid(tr.Type == TransitionType.DipToBlack ? 0xFF000000u : 0xFFFFFFFFu, p < 0.5 ? p * 2 : (1 - p) * 2));
                break;
            case TransitionType.Wipe:
            {
                Add(A());
                NRect r = tr.Direction switch
                {
                    TransitionDirection.Left => new(1 - p, 0, p, 1),
                    TransitionDirection.Right => new(0, 0, p, 1),
                    TransitionDirection.Up => new(0, 1 - p, 1, p),
                    _ => new(0, 0, 1, p),
                };
                if (B() is { } wbl) layers.Add(wbl with { Reveal = r });
                break;
            }
            case TransitionType.Slide:
                Add(A());
                Add(B(dx * (1 - p), dy * (1 - p)));
                break;
            case TransitionType.Push:
                Add(A(-dx * p, -dy * p));
                Add(B(dx * (1 - p), dy * (1 - p)));
                break;
            case TransitionType.ZoomIn:
                // Outgoing zooms towards the viewer and fades; incoming settles from slightly large.
                if (A(s: 1 + p * 0.8) is { } za) layers.Add(With(za, 1, new[] { Fx(EffectType.RadialBlur, ("amount", 0.25 * bump), ("centerX", 0.5), ("centerY", 0.5)) }));
                if (B(s: 1.25 - 0.25 * p) is { } zb) layers.Add(With(zb, p, new[] { Fx(EffectType.RadialBlur, ("amount", 0.25 * bump), ("centerX", 0.5), ("centerY", 0.5)) }));
                break;
            case TransitionType.ZoomOut:
                Add(A(s: 1 - p * 0.5));
                if (B(s: 1.6 - 0.6 * p) is { } zo) layers.Add(With(zo, p));
                break;
            case TransitionType.Spin:
                if (p < 0.5) Add(A(s: 1 + p, r: p * 180));
                else Add(B(s: 2 - p, r: (p - 1) * 180));
                break;
            case TransitionType.WhipPan:
            {
                var blur = new[] { Fx(EffectType.DirectionalBlur, ("angle", dy != 0 ? 90 : 0), ("length", 260 * bump)) };
                if (A(-dx * p, -dy * p) is { } wa) layers.Add(With(wa, 1, blur));
                if (B(dx * (1 - p), dy * (1 - p)) is { } wb) layers.Add(With(wb, 1, blur));
                break;
            }
            case TransitionType.Shake:
            {
                double ts = Flicks.ToSeconds(t), amt = 0.04 * bump;
                var l = p < 0.5 ? A(Noise.Smooth(ts * 18, 3) * amt, Noise.Smooth(ts * 18, 9) * amt, 1 + 0.08 * bump, Noise.Smooth(ts * 14, 5) * 4 * bump)
                                : B(Noise.Smooth(ts * 18, 3) * amt, Noise.Smooth(ts * 18, 9) * amt, 1 + 0.08 * bump, Noise.Smooth(ts * 14, 5) * 4 * bump);
                if (l != null) layers.Add(With(l, 1, new[] { Fx(EffectType.DirectionalBlur, ("angle", 30), ("length", 40 * bump)) }));
                break;
            }
            case TransitionType.Glitch:
            case TransitionType.RgbSplit:
            {
                bool glitch = tr.Type == TransitionType.Glitch;
                var fx = new List<ResolvedEffect> { Fx(EffectType.ChromaticAberration, ("amount", 30 * bump), ("angle", 0)) };
                if (glitch) fx.Add(Fx(EffectType.Vhs, ("amount", bump)));
                var l = p < 0.5 ? A() : B();
                if (l != null) layers.Add(With(l, 1, fx));
                break;
            }
            case TransitionType.LightLeak:
                Add(A());
                if (B() is { } ll) layers.Add(With(ll, p));
                layers.Add(Solid(0xFFFFB060u, 0.85 * bump, BlendMode.Screen));
                layers.Add(Solid(0xFFFF5A2Au, 0.35 * bump, BlendMode.Add));
                break;
            case TransitionType.FilmBurn:
                Add(p < 0.5 ? A() : B());
                if (layers.Count > 0 && layers[^1].Clip != null) layers[^1] = With(layers[^1], 1, new[] { Fx(EffectType.Glow, ("threshold", 0.3), ("radius", 40), ("intensity", 2 * bump)) });
                layers.Add(Solid(0xFFFF8C1Au, bump, BlendMode.Add));
                layers.Add(Solid(0xFFFFF2D0u, Math.Pow(bump, 4), BlendMode.Screen));
                break;
            case TransitionType.Ink:
                Add(A());
                if (B() is { } ib) layers.Add(ib with { Dissolve = p });
                break;
            case TransitionType.Flip:
            {
                // A card flip: squeeze horizontally to an edge, swap, expand.
                double sx = Math.Max(0.001, Math.Abs(Math.Cos(Math.PI * p)));
                Add(p < 0.5 ? A(sx: sx) : B(sx: sx));
                break;
            }
            case TransitionType.BlurDissolve:
            {
                var blur = new[] { Fx(EffectType.GaussianBlur, ("radius", 40 * bump)) };
                if (A() is { } ba) layers.Add(With(ba, 1, blur));
                if (B() is { } bb) layers.Add(With(bb, p, blur));
                break;
            }
            case TransitionType.IrisRound:
                Add(A());
                if (B() is { } ir) layers.Add(ir with { RevealCircle = p * 0.75 });
                break;

            // ---- 3D transitions: the 2D layers are turned in space and seen through the default camera.
            case TransitionType.Cube:
            {
                // The two shots are neighbouring faces of a cube turning about its centre (half a canvas deep).
                double W = seq.Width, half = W / 2, sgn = dy != 0 ? 0 : (dx >= 0 ? 1 : -1);
                bool vertical = dy != 0;
                double ang = 90 * p, dir = vertical ? (dy > 0 ? 1 : -1) : sgn;
                double[] Turn(double deg) => vertical
                    ? Mat.Mul(Mat.Translate(0, seq.Height / 2.0, seq.Height / 2.0), Mat.Mul(Mat.RotX(deg), Mat.Translate(0, -seq.Height / 2.0, -seq.Height / 2.0)))
                    : Mat.Mul(Mat.Translate(half, 0, half), Mat.Mul(Mat.RotY(deg), Mat.Translate(-half, 0, -half)));
                var fa = Spatial(A(), Turn(-ang * dir), seq);
                var fb = Spatial(B(), Turn((90 - ang) * dir), seq);
                foreach (var l in new[] { fa, fb }.Where(x => x != null).OrderByDescending(x => x!.Depth)) layers.Add(With(l!, 1 - 0.25 * bump));
                break;
            }
            case TransitionType.Door:
            {
                // The outgoing shot swings open like a door on its left edge, revealing the next one.
                Add(B());
                double side = dx >= 0 ? 0 : seq.Width;
                var swing = Mat.Mul(Mat.Translate(side, 0, 0), Mat.Mul(Mat.RotY((dx >= 0 ? -1 : 1) * 100 * Animation.Ease(EasingKind.EaseIn, p)), Mat.Translate(-side, 0, 0)));
                if (Spatial(A(), swing, seq) is { } door) layers.Add(With(door, 1 - p * 0.3));
                break;
            }
            case TransitionType.CardSwap:
            {
                // The outgoing card slides back and away; the next one comes forward from behind.
                double e = Animation.Ease(EasingKind.EaseInOut, p), W = seq.Width;
                var back = Mat.Mul(Mat.Translate(-dx * W * 0.55 * bump, 0, 900 * e), Mat.Identity());
                var front = Mat.Mul(Mat.Translate(dx * W * 0.55 * bump, 0, 900 * (1 - e)), Mat.Identity());
                var ca = Spatial(A(), back, seq); var cb = Spatial(B(), front, seq);
                foreach (var l in new[] { ca, cb }.Where(x => x != null).OrderByDescending(x => x!.Depth)) layers.Add(l!);
                break;
            }

            // ---- punchy 2D transitions
            case TransitionType.Squeeze:
            {
                double e = Animation.Ease(EasingKind.EaseInOut, p), s = dx >= 0 ? 1 : -1;
                Add(A(-s * e / 2, 0, 1, 0, Math.Max(0.001, 1 - e)));
                Add(B(s * (1 - e) / 2, 0, 1, 0, Math.Max(0.001, e)));
                break;
            }
            case TransitionType.Flash:
                Add(p < 0.5 ? A(s: 1 + 0.06 * bump) : B(s: 1 + 0.06 * bump));
                layers.Add(Solid(0xFFFFFFFFu, Math.Pow(bump, 2.2), BlendMode.Add));
                break;
            case TransitionType.Morph:
            {
                var blur = new[] { Fx(EffectType.GaussianBlur, ("radius", 14 * bump)) };
                if (A(s: 1 + 0.12 * p) is { } ma) layers.Add(With(ma, 1, blur));
                if (B(s: 0.9 + 0.1 * p) is { } mb) layers.Add(With(mb, Animation.Ease(EasingKind.EaseInOut, p), blur));
                break;
            }
            case TransitionType.SpinBlur:
            {
                double s = dx >= 0 ? 1 : -1;
                var blur = new[] { Fx(EffectType.RadialBlur, ("amount", 0.35 * bump), ("centerX", 0.5), ("centerY", 0.5)), Fx(EffectType.GaussianBlur, ("radius", 10 * bump)) };
                if (A(s: 1 + 0.3 * p, r: s * 120 * Animation.Ease(EasingKind.EaseIn, p)) is { } sa) layers.Add(With(sa, 1, blur));
                if (B(s: 1.3 - 0.3 * p, r: -s * 120 * (1 - Animation.Ease(EasingKind.EaseOut, p))) is { } sb) layers.Add(With(sb, Math.Clamp(p * 2 - 0.3, 0, 1), blur));
                break;
            }
            case >= TransitionType.DiamondWipe and <= TransitionType.LinesWipe:
                Add(A());
                if (B() is { } wl) layers.Add(wl with { Wipe = new WipePattern(tr.Type, Animation.Ease(EasingKind.EaseInOut, raw), dx >= 0 && dy >= 0 ? 1 : -1) });
                break;
            case TransitionType.Pixelate:
            {
                // Blocks grow, the shots swap at the middle, blocks shrink again.
                double size = 2 + 90 * bump * bump;
                Add(With((p < 0.5 ? A() : B())!, 1, new[] { Fx(EffectType.Mosaic, ("size", size)) }));
                break;
            }
            case TransitionType.Blink:
            {
                // Eyelids: black closes from top and bottom, then opens on the next shot.
                Add(p < 0.5 ? A() : B());
                double lid = Animation.Ease(EasingKind.EaseInOut, bump);
                layers.Add(Solid(0xFF000000u, 1) with { Reveal = new NRect(0, 0, 1, lid / 2) });
                layers.Add(Solid(0xFF000000u, 1) with { Reveal = new NRect(0, 1 - lid / 2, 1, lid / 2) });
                break;
            }
            case TransitionType.Stretch:
            {
                double e = Animation.Ease(EasingKind.EaseIn, Math.Min(1, p * 2)), f2 = Animation.Ease(EasingKind.EaseOut, Math.Max(0, p * 2 - 1));
                if (p < 0.5) { if (A(-dx * e * 0.3, 0, 1, 0, 1 + 3 * e) is { } sa) layers.Add(With(sa, 1 - e * 0.5)); }
                else if (B(dx * (1 - f2) * 0.3, 0, 1, 0, 1 + 3 * (1 - f2)) is { } sb) layers.Add(With(sb, 0.5 + f2 * 0.5));
                break;
            }
            case TransitionType.BounceIn:
                Add(A(s: 1 - 0.1 * p));
                Add(B(0, -(1 - Animation.Ease(EasingKind.Bounce, p)) * (dy != 0 ? dy : 1)));
                break;
            case TransitionType.RotateZoom:
            {
                double s2 = dx >= 0 ? 1 : -1;
                if (p < 0.5) Add(A(s: 1 + p * 1.2, r: s2 * 90 * Animation.Ease(EasingKind.EaseIn, p * 2)));
                else Add(B(s: 1.6 - 0.6 * Animation.Ease(EasingKind.EaseOut, p * 2 - 1), r: -s2 * 90 * (1 - Animation.Ease(EasingKind.EaseOut, p * 2 - 1))));
                break;
            }
            case TransitionType.ZoomPunch:
            {
                // Fast punch into the outgoing shot, then the next one lands with a little overshoot.
                if (p < 0.5) { if (A(s: 1 + Animation.Ease(EasingKind.EaseIn, p * 2) * 0.6) is { } pa) layers.Add(With(pa, 1, new[] { Fx(EffectType.RadialBlur, ("amount", 0.3 * p * 2), ("centerX", 0.5), ("centerY", 0.5)) })); }
                else if (B(s: 0.75 + 0.25 * Animation.Ease(EasingKind.Overshoot, (p - 0.5) * 2)) is { } pb) layers.Add(With(pb, 1, new[] { Fx(EffectType.RadialBlur, ("amount", 0.3 * (1 - p) * 2), ("centerX", 0.5), ("centerY", 0.5)) }));
                break;
            }
        }
    }

    /// <summary>
    /// Puts a 2D layer into 3D: <paramref name="extra"/> moves/turns it in world space (pixels; Z away from the camera),
    /// then it is projected through the default camera. Returns null when it ends up behind the camera.
    /// </summary>
    private static Layer? Spatial(Layer? l, double[] extra, Sequence seq)
    {
        if (l == null) return null;
        var m = l.Transform;
        var world = Mat.Mul(extra, new double[] { m.A, m.C, 0, m.Tx, m.B, m.D, 0, m.Ty, 0, 0, 1, 0, 0, 0, 0, 1 });
        var cam = CameraState.For(new Sequence { Width = seq.Width, Height = seq.Height }, 0); // default camera: Z = 0 looks exactly 2D
        if (cam.Project(seq, world, l.ContentW, l.ContentH, l.ContentW / 2, l.ContentH / 2) is not (Homography h, double d)) return null;
        return l with { Projection = h, Depth = d };
    }
}

/// <summary>A shape wipe: each pixel has a "reveal time" from its pattern; pixels whose time has passed show the new shot.</summary>
public sealed record WipePattern(TransitionType Shape, double Progress, int Direction)
{
    private const double Feather = 0.035;

    /// <summary>Coverage (0..1) of the incoming shot at a pixel, given its position as fractions of the frame.</summary>
    public double Coverage(double u, double v, double aspect)
    {
        double f = Field(u, v, aspect);
        double edge = Progress * (1 + 2 * Feather) - Feather;
        return Math.Clamp((edge - f) / Feather + 0.5, 0, 1);
    }

    /// <summary>When (0..1) the pixel at (u, v) is revealed.</summary>
    public double Field(double u, double v, double aspect)
    {
        if (Direction < 0) u = 1 - u;
        double dx = (u - 0.5) * aspect, dy = v - 0.5, r = Math.Sqrt(dx * dx + dy * dy), rmax = Math.Sqrt(aspect * aspect + 1) / 2;
        double th = Math.Atan2(dx, -dy); // clockwise from 12 o'clock
        double Frac(double x) => x - Math.Floor(x);
        double Poly(int n)
        {
            double best = 0;
            for (int k = 0; k < n; k++) { double a = k * 2 * Math.PI / n; best = Math.Max(best, dx * Math.Sin(a) - dy * Math.Cos(a)); }
            return best;
        }
        double h = Noise.Hash2((int)(u * 24), (int)(v * 24 / aspect), 77);
        double res = Shape switch
        {
            TransitionType.DiamondWipe => (Math.Abs(dx) + Math.Abs(dy)) / (aspect / 2 + 0.5),
            TransitionType.StarWipe => r / (0.62 + 0.38 * Math.Cos(5 * th)) / (rmax * 1.6),
            TransitionType.HeartWipe => HeartField(dx * 1.1, dy * 1.1) / (rmax * 2.6),
            TransitionType.CrossWipe => Math.Min(Math.Abs(dx), Math.Abs(dy)) * 2 / Math.Min(aspect, 1),
            TransitionType.ClockWipe => (th / (2 * Math.PI) + 1) % 1,
            TransitionType.BarnDoors => Math.Abs(u - 0.5) * 2,
            TransitionType.BarnDoorsVertical => Math.Abs(v - 0.5) * 2,
            TransitionType.SplitDiagonal => Math.Abs((u - 0.5) + (v - 0.5)),
            TransitionType.BlindsHorizontal => Frac(v * 8),
            TransitionType.BlindsVertical => Frac(u * 10),
            TransitionType.CheckerWipe => ((((int)(u * 8) + (int)(v * 8 / aspect * 1.0)) & 1) * 0.5) + Frac(u * 8) * 0.5,
            TransitionType.DotsWipe => Math.Sqrt(Math.Pow(Frac(u * 12) - 0.5, 2) + Math.Pow(Frac(v * 12 / aspect) - 0.5, 2)) * 1.414 * 0.75 + u * 0.25,
            TransitionType.ZigZagWipe => u * 0.85 + Math.Abs(Frac(v * 7) - 0.5) * 0.3,
            TransitionType.SpiralWipe => Frac(th / (2 * Math.PI) + 1 - r / rmax * 1.5) * 0.35 + r / rmax * 0.65,
            TransitionType.PixelDissolve => (h + 1) / 2,
            TransitionType.BoxIn => 1 - Math.Max(Math.Abs(u - 0.5), Math.Abs(v - 0.5)) * 2,
            TransitionType.BoxOut => Math.Max(Math.Abs(u - 0.5), Math.Abs(v - 0.5)) * 2,
            TransitionType.WaveWipe => u * 0.85 + (Math.Sin(v * Math.PI * 6) + 1) * 0.075,
            TransitionType.DiagonalWipe => (u + v) / 2,
            TransitionType.TriangleWipe => Poly(3) / rmax,
            TransitionType.HexagonWipe => Poly(6) / (rmax * 1.16),
            TransitionType.RaysWipe => Frac((th / (2 * Math.PI) + 1) * 12) * 0.7 + r / rmax * 0.3,
            TransitionType.SquaresWipe => Math.Max(Math.Abs(Frac(u * 10) - 0.5), Math.Abs(Frac(v * 10 / aspect) - 0.5)) * 2 * 0.7 + v * 0.3,
            TransitionType.CircleWipe => r / rmax,
            TransitionType.RippleWipe => Frac(r / rmax * 5) * 0.35 + r / rmax * 0.65,
            TransitionType.WindmillWipe => Frac((th / (2 * Math.PI) + 1) * 4) * 0.75 + r / rmax * 0.25,
            TransitionType.FanWipe => Math.Abs(th) / Math.PI,
            TransitionType.DiamondGridWipe => (Math.Abs(Frac(u * 8) - 0.5) + Math.Abs(Frac(v * 8 / aspect) - 0.5)) * 1.3 * 0.7 + u * 0.3,
            TransitionType.ChevronWipe => u * 0.7 + Math.Abs(Frac(v * 6) - 0.5) * 0.6,
            TransitionType.RadialBarsWipe => Frac((th / (2 * Math.PI) + 1) * 6),
            TransitionType.BoxGridWipe => Math.Max(Math.Abs(Frac(u * 5) - 0.5), Math.Abs(Frac(v * 5 / aspect) - 0.5)) * 2,
            TransitionType.PlusGridWipe => Math.Min(Math.Abs(Frac(u * 6) - 0.5), Math.Abs(Frac(v * 6 / aspect) - 0.5)) * 2,
            TransitionType.SwirlWipe => Frac(th / (2 * Math.PI) + 1 - r / rmax * 2.5) * 0.4 + r / rmax * 0.6,
            TransitionType.CrossHatchWipe => Math.Min(Frac(u * 10), Frac(v * 10 / aspect)),
            TransitionType.LinesWipe => u * 0.6 + (Noise.Hash2(0, (int)(v * 30), 5) + 1) / 2 * 0.4,
            _ => u,
        };
        return Math.Clamp(res, 0, 1);
    }

    /// <summary>Distance-like field that grows from a heart shape at the centre.</summary>
    private static double HeartField(double x, double y)
    {
        // Scale the heart curve x² + (y − ∛x²)² = 1 (y up) until it reaches the point.
        y = -y + 0.08;
        double lo = 0.0, hi = 4;
        for (int i = 0; i < 24; i++)
        {
            double s = (lo + hi) / 2, X = x / s, Y = y / s;
            double k = X * X + Math.Pow(Y - Math.Cbrt(X * X), 2) - 0.25;
            if (k <= 0) hi = s; else lo = s;
        }
        return hi;
    }
}

/// <summary>Deterministic smooth value noise in [-1, 1] (shake, grain, particles).</summary>
public static class Noise
{
    public static double Hash(long n)
    {
        unchecked
        {
            ulong x = (ulong)n * 0x9E3779B97F4A7C15UL;
            x ^= x >> 30; x *= 0xBF58476D1CE4E5B9UL; x ^= x >> 27; x *= 0x94D049BB133111EBUL; x ^= x >> 31;
            return (x >> 11) * (1.0 / (1UL << 53)) * 2 - 1;
        }
    }

    public static double Hash2(int x, int y, int seed) => Hash(((long)x * 73856093) ^ ((long)y * 19349663) ^ ((long)seed * 83492791));

    public static double Smooth(double t, int seed)
    {
        long i = (long)Math.Floor(t);
        double f = t - i, u = f * f * (3 - 2 * f);
        double a = Hash(i * 7919 + seed), b = Hash((i + 1) * 7919 + seed);
        return a + (b - a) * u;
    }
}
