namespace FlowCut.Core.Model;

public enum AnimPhase { In, Out, Loop }

/// <summary>
/// CapCut-style one-click animations. In/Out presets write ordinary keyframes (so they can be tweaked in the
/// graph editor); Loop presets write expressions that repeat for the whole clip.
/// </summary>
public static class AnimationPresets
{
    public sealed record Preset(string Id, string Name, AnimPhase Phase);

    public static readonly Preset[] All =
    {
        new("fade", "Fade", AnimPhase.In), new("zoom", "Zoom in", AnimPhase.In), new("zoomout", "Zoom out", AnimPhase.In),
        new("left", "Slide right", AnimPhase.In), new("right", "Slide left", AnimPhase.In), new("up", "Slide up", AnimPhase.In), new("down", "Slide down", AnimPhase.In),
        new("pop", "Pop", AnimPhase.In), new("bounce", "Bounce", AnimPhase.In), new("drop", "Drop", AnimPhase.In),
        new("spin", "Spin", AnimPhase.In), new("blur", "Blur", AnimPhase.In), new("rise", "Rise", AnimPhase.In), new("swing", "Swing", AnimPhase.In),

        new("fade", "Fade", AnimPhase.Out), new("zoom", "Zoom out", AnimPhase.Out), new("zoomout", "Zoom in", AnimPhase.Out),
        new("left", "Slide left", AnimPhase.Out), new("right", "Slide right", AnimPhase.Out), new("up", "Slide up", AnimPhase.Out), new("down", "Slide down", AnimPhase.Out),
        new("pop", "Shrink", AnimPhase.Out), new("spin", "Spin", AnimPhase.Out), new("blur", "Blur", AnimPhase.Out), new("rise", "Sink", AnimPhase.Out),

        new("pulse", "Pulse", AnimPhase.Loop), new("float", "Float", AnimPhase.Loop), new("shake", "Shake", AnimPhase.Loop),
        new("rock", "Rock", AnimPhase.Loop), new("spinloop", "Spin", AnimPhase.Loop), new("wobble", "Wobble", AnimPhase.Loop), new("flicker", "Flicker", AnimPhase.Loop),
    };

    private static readonly string[] Touched = { Prop.X, Prop.Y, Prop.Scale, Prop.Rotation, Prop.Opacity };

    /// <summary>Removes what a phase added: keyframes inside its time span (In/Out) or loop expressions.</summary>
    public static void Clear(Clip c, AnimPhase phase, long span)
    {
        if (phase == AnimPhase.Loop)
        {
            foreach (var p in Touched) if (c.Expressions.TryGetValue(p, out var e) && e.Contains("/*loop*/")) c.Expressions.Remove(p);
            return;
        }
        long a = phase == AnimPhase.In ? 0 : c.Duration - span, b = phase == AnimPhase.In ? span : c.Duration;
        foreach (var p in Touched.Concat(c.Effects.Where(e => e.Type == EffectType.GaussianBlur).Select(e => Prop.Effect(e.Id, "radius"))))
            if (c.Keyframes.TryGetValue(p, out var keys))
            {
                keys.RemoveAll(k => k.Time >= a && k.Time <= b);
                if (keys.Count == 0) c.Keyframes.Remove(p);
            }
    }

    /// <summary>Applies a preset over <paramref name="seconds"/> (In: from the start, Out: until the end).</summary>
    public static void Apply(Clip c, string id, AnimPhase phase, long span, double canvasW, double canvasH)
    {
        span = Math.Clamp(span, 1, Math.Max(1, c.Duration));
        Clear(c, phase, span);
        if (phase == AnimPhase.Loop) { Loop(c, id); return; }
        bool isIn = phase == AnimPhase.In;
        long t0 = isIn ? 0 : c.Duration - span, t1 = isIn ? span : c.Duration;
        double V(string p) => Animation.Value(c, p, isIn ? t1 : t0); // the clip's own pose at the inside edge

        // "from" = the off-screen/invisible pose; the animation always moves between it and the clip's own pose.
        void Key(string p, double from, EasingKind ease)
        {
            double at = V(p);
            Animation.SetKey(c, p, isIn ? t0 : t1, from, 0).Easing = EasingKind.Linear;
            Animation.SetKey(c, p, isIn ? t1 : t0, at, 0);
            // Easing belongs to the first key of a segment.
            var first = c.Keyframes[p].First(k => k.Time == t0);
            first.Easing = ease;
            if (!isIn) first.Easing = Reverse(ease);
        }

        double sx = V(Prop.Scale), x = V(Prop.X), y = V(Prop.Y), r = V(Prop.Rotation);
        switch (id)
        {
            case "fade": Key(Prop.Opacity, 0, EasingKind.EaseInOut); break;
            case "zoom": Key(Prop.Scale, sx * 0.4, EasingKind.EaseOut); Key(Prop.Opacity, 0, EasingKind.EaseOut); break;
            case "zoomout": Key(Prop.Scale, sx * 1.5, EasingKind.EaseOut); Key(Prop.Opacity, 0, EasingKind.EaseOut); break;
            case "left": Key(Prop.X, x - canvasW, EasingKind.EaseOut); break;
            case "right": Key(Prop.X, x + canvasW, EasingKind.EaseOut); break;
            case "up": Key(Prop.Y, y + canvasH, EasingKind.EaseOut); break;
            case "down": Key(Prop.Y, y - canvasH, EasingKind.EaseOut); break;
            case "pop": Key(Prop.Scale, 0.01, EasingKind.Overshoot); Key(Prop.Opacity, 0, EasingKind.EaseOut); break;
            case "bounce": Key(Prop.Scale, 0.01, EasingKind.Elastic); break;
            case "drop": Key(Prop.Y, y - canvasH * 0.6, EasingKind.Bounce); Key(Prop.Opacity, 0, EasingKind.EaseOut); break;
            case "spin": Key(Prop.Rotation, r - 360, EasingKind.EaseOut); Key(Prop.Scale, 0.01, EasingKind.EaseOut); break;
            case "rise": Key(Prop.Y, y + 120, EasingKind.EaseOut); Key(Prop.Opacity, 0, EasingKind.EaseOut); break;
            case "swing": Key(Prop.Rotation, r - 25, EasingKind.Elastic); Key(Prop.Opacity, 0, EasingKind.EaseOut); break;
            case "blur":
            {
                var fx = c.Effects.FirstOrDefault(e => e.Type == EffectType.GaussianBlur);
                if (fx == null) { fx = Effect.Create(EffectType.GaussianBlur); fx.Params["radius"] = 0; c.Effects.Add(fx); }
                Key(Prop.Effect(fx.Id, "radius"), 60, EasingKind.EaseOut);
                Key(Prop.Opacity, 0, EasingKind.EaseOut);
                break;
            }
            default: throw new ArgumentException("Unknown animation " + id);
        }
    }

    private static EasingKind Reverse(EasingKind e) => e switch
    {
        EasingKind.EaseOut => EasingKind.EaseIn,
        EasingKind.EaseIn => EasingKind.EaseOut,
        EasingKind.Overshoot or EasingKind.Elastic or EasingKind.Bounce => EasingKind.EaseIn, // these only read well arriving
        _ => e,
    };

    private static void Loop(Clip c, string id)
    {
        void E(string p, string expr) => c.Expressions[p] = "/*loop*/ " + expr;
        switch (id)
        {
            case "pulse": E(Prop.Scale, "value * (1 + 0.06 * Math.sin(time * 6.283 * 1.2))"); break;
            case "float": E(Prop.Y, "value + 18 * Math.sin(time * 6.283 * 0.5)"); break;
            case "shake": E(Prop.X, "wiggle(9, 10)"); E(Prop.Y, "wiggle(9, 10)"); break;
            case "rock": E(Prop.Rotation, "value + 6 * Math.sin(time * 6.283 * 0.8)"); break;
            case "spinloop": E(Prop.Rotation, "value + time * 120"); break;
            case "wobble": E(Prop.Scale, "value * (1 + 0.04 * Math.sin(time * 9))"); E(Prop.Rotation, "value + 3 * Math.sin(time * 7)"); break;
            case "flicker": E(Prop.Opacity, "random(Math.floor(time * 12)) > 0.15 ? value : value * 0.3"); break;
            default: throw new ArgumentException("Unknown loop " + id);
        }
    }
}
