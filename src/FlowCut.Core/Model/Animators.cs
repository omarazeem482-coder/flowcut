namespace FlowCut.Core.Model;

/// <summary>
/// Stand-alone, parametric motion behaviours (a "head bob", a pulse, a sway…) that you add from the
/// Animate button and tune with sliders. Unlike keyframes or one-click presets, an animator is a live
/// formula evaluated every frame on top of the clip's own transform, so several can be stacked and each
/// stays editable afterwards. Works on any clip — video, photo, text, shape or sticker.
/// </summary>
public enum AnimatorType
{
    Bob, HeadBob, Sway, Float, Bounce,
    Pulse, Breathe, Heartbeat, Wobble,
    Rock, Pendulum, Spin, Orbit,
    Shake, Wiggle, Jitter,
    Flicker, Blink,
    Slide, Drift, Zoom, Shimmer, Pan, Swing,
}

public sealed class Animator
{
    public AnimatorType Type { get; set; }
    public bool Enabled { get; set; } = true;
    /// <summary>When true, the motion pumps with the clip's audio loudness (beat-reactive).</summary>
    public bool Reactive { get; set; }
    /// <summary>How strongly audio drives the motion when <see cref="Reactive"/> (1 = normal).</summary>
    public double Sensitivity { get; set; } = 1.5;
    /// <summary>Tunable values (px, degrees, %, cycles per second…), keyed by the catalog param name.</summary>
    public Dictionary<string, double> Params { get; set; } = new();

    public Animator Clone()
    {
        var a = (Animator)MemberwiseClone();
        a.Params = new Dictionary<string, double>(Params);
        return a;
    }

    public static Animator Create(AnimatorType type)
    {
        var a = new Animator { Type = type };
        foreach (var p in AnimatorCatalog.Params(type)) a.Params[p.Name] = p.Default;
        return a;
    }
}

public readonly record struct AnimatorParam(string Name, string Label, double Min, double Max, double Default, string Unit, double Step);

public static class AnimatorCatalog
{
    public static string DisplayName(AnimatorType t) => t switch
    {
        AnimatorType.Bob => "Bob", AnimatorType.HeadBob => "Head bob", AnimatorType.Sway => "Sway",
        AnimatorType.Float => "Float", AnimatorType.Bounce => "Bounce", AnimatorType.Pulse => "Pulse",
        AnimatorType.Breathe => "Breathe", AnimatorType.Heartbeat => "Heartbeat", AnimatorType.Wobble => "Wobble",
        AnimatorType.Rock => "Rock", AnimatorType.Pendulum => "Pendulum", AnimatorType.Spin => "Spin",
        AnimatorType.Orbit => "Orbit", AnimatorType.Shake => "Shake", AnimatorType.Wiggle => "Wiggle",
        AnimatorType.Jitter => "Jitter", AnimatorType.Flicker => "Flicker", AnimatorType.Blink => "Blink",
        AnimatorType.Slide => "Slide", AnimatorType.Drift => "Drift", AnimatorType.Zoom => "Zoom (Ken Burns)",
        AnimatorType.Shimmer => "Shimmer", AnimatorType.Pan => "Pan", AnimatorType.Swing => "Swing",
        _ => t.ToString(),
    };

    public static string Hint(AnimatorType t) => t switch
    {
        AnimatorType.Bob => "Up-and-down head-bob motion.",
        AnimatorType.HeadBob => "Up-and-down bob with a little tilt — a natural head bop.",
        AnimatorType.Sway => "Rocks side to side.",
        AnimatorType.Float => "Gentle drifting float.",
        AnimatorType.Bounce => "Springy bouncing hops.",
        AnimatorType.Pulse => "Scales bigger and smaller.",
        AnimatorType.Breathe => "Slow, soft scaling like breathing.",
        AnimatorType.Heartbeat => "Double-thump scale, like a heartbeat.",
        AnimatorType.Wobble => "Scales and tilts together.",
        AnimatorType.Rock => "Tilts back and forth.",
        AnimatorType.Pendulum => "Swings like a pendulum.",
        AnimatorType.Spin => "Spins continuously.",
        AnimatorType.Orbit => "Travels in a circle.",
        AnimatorType.Shake => "Fast random camera shake.",
        AnimatorType.Wiggle => "Smooth wandering drift.",
        AnimatorType.Jitter => "Tiny nervous shiver.",
        AnimatorType.Flicker => "Random opacity flicker.",
        AnimatorType.Blink => "Blinks fully on and off.",
        AnimatorType.Slide => "Glides out and back along a direction you choose.",
        AnimatorType.Drift => "Slowly drifts one way — great for parallax backgrounds.",
        AnimatorType.Zoom => "Slow continuous zoom in or out, like the Ken Burns effect on photos.",
        AnimatorType.Shimmer => "Smoothly fades brighter and dimmer.",
        AnimatorType.Pan => "Slides left and right in a steady sweep.",
        AnimatorType.Swing => "Swings from a pivot like something hanging.",
        _ => "",
    };

    static readonly AnimatorParam Speed = new("speed", "Speed", 0.1, 10, 1.5, "/s", 0.1);
    static readonly AnimatorParam Phase = new("phase", "Offset", 0, 1, 0, "", 0.05);

    public static AnimatorParam[] Params(AnimatorType t) => t switch
    {
        AnimatorType.Bob => new[] { new AnimatorParam("height", "Height", 2, 400, 40, "px", 1), Speed, Phase },
        AnimatorType.HeadBob => new[] { new AnimatorParam("height", "Height", 2, 400, 30, "px", 1), new AnimatorParam("tilt", "Tilt", 0, 45, 5, "°", 0.5), Speed, Phase },
        AnimatorType.Sway => new[] { new AnimatorParam("distance", "Distance", 2, 600, 50, "px", 1), Speed, Phase },
        AnimatorType.Float => new[] { new AnimatorParam("distance", "Distance", 2, 300, 25, "px", 1), new AnimatorParam("speed", "Speed", 0.1, 5, 0.6, "/s", 0.1), Phase },
        AnimatorType.Bounce => new[] { new AnimatorParam("height", "Height", 2, 500, 60, "px", 1), new AnimatorParam("speed", "Speed", 0.1, 8, 1.2, "/s", 0.1), Phase },
        AnimatorType.Pulse => new[] { new AnimatorParam("amount", "Amount", 1, 80, 8, "%", 0.5), Speed, Phase },
        AnimatorType.Breathe => new[] { new AnimatorParam("amount", "Amount", 1, 50, 5, "%", 0.5), new AnimatorParam("speed", "Speed", 0.1, 3, 0.5, "/s", 0.1), Phase },
        AnimatorType.Heartbeat => new[] { new AnimatorParam("amount", "Amount", 1, 60, 12, "%", 0.5), new AnimatorParam("speed", "Speed", 0.1, 4, 1, "/s", 0.1), Phase },
        AnimatorType.Wobble => new[] { new AnimatorParam("amount", "Amount", 1, 60, 8, "%", 0.5), Speed, Phase },
        AnimatorType.Rock => new[] { new AnimatorParam("angle", "Angle", 1, 90, 10, "°", 0.5), Speed, Phase },
        AnimatorType.Pendulum => new[] { new AnimatorParam("angle", "Angle", 1, 120, 30, "°", 0.5), new AnimatorParam("speed", "Speed", 0.1, 5, 0.8, "/s", 0.1), Phase },
        AnimatorType.Spin => new[] { new AnimatorParam("speed", "Speed", -720, 720, 120, "°/s", 5), new AnimatorParam("phase", "Start angle", 0, 1, 0, "", 0.05) },
        AnimatorType.Orbit => new[] { new AnimatorParam("radius", "Radius", 2, 500, 60, "px", 1), Speed, Phase },
        AnimatorType.Shake => new[] { new AnimatorParam("amount", "Amount", 1, 200, 20, "px", 1), new AnimatorParam("speed", "Speed", 1, 30, 12, "/s", 1) },
        AnimatorType.Wiggle => new[] { new AnimatorParam("amount", "Amount", 1, 400, 40, "px", 1), new AnimatorParam("speed", "Speed", 0.1, 10, 2, "/s", 0.1) },
        AnimatorType.Jitter => new[] { new AnimatorParam("amount", "Amount", 1, 60, 6, "px", 0.5), new AnimatorParam("speed", "Speed", 2, 40, 20, "/s", 1) },
        AnimatorType.Flicker => new[] { new AnimatorParam("amount", "Dip", 5, 100, 70, "%", 1), new AnimatorParam("speed", "Speed", 1, 30, 10, "/s", 1) },
        AnimatorType.Blink => new[] { new AnimatorParam("speed", "Speed", 0.2, 20, 2, "/s", 0.2), new AnimatorParam("amount", "Off level", 0, 90, 0, "%", 1) },
        AnimatorType.Slide => new[] { new AnimatorParam("distance", "Distance", 2, 800, 80, "px", 1), new AnimatorParam("angle", "Direction", 0, 360, 0, "°", 5), new AnimatorParam("speed", "Speed", 0.1, 8, 0.8, "/s", 0.1), Phase },
        AnimatorType.Drift => new[] { new AnimatorParam("speed", "Speed", 1, 300, 30, "px/s", 1), new AnimatorParam("angle", "Direction", 0, 360, 0, "°", 5) },
        AnimatorType.Zoom => new[] { new AnimatorParam("rate", "Zoom rate", -20, 20, 4, "%/s", 0.5) },
        AnimatorType.Shimmer => new[] { new AnimatorParam("amount", "Amount", 5, 100, 40, "%", 1), new AnimatorParam("speed", "Speed", 0.1, 10, 1.5, "/s", 0.1), Phase },
        AnimatorType.Pan => new[] { new AnimatorParam("distance", "Distance", 2, 800, 100, "px", 1), new AnimatorParam("speed", "Speed", 0.1, 8, 0.6, "/s", 0.1), Phase },
        AnimatorType.Swing => new[] { new AnimatorParam("angle", "Angle", 1, 120, 20, "°", 0.5), new AnimatorParam("speed", "Speed", 0.1, 5, 0.9, "/s", 0.1), Phase },
        _ => System.Array.Empty<AnimatorParam>(),
    };
}

/// <summary>What a stack of animators adds to a clip's transform at one moment.</summary>
public readonly record struct AnimatorOffset(double Dx, double Dy, double Drot, double ScaleMul, double OpacityMul)
{
    public static readonly AnimatorOffset None = new(0, 0, 0, 1, 1);
}

public static class Animators
{
    const double Tau = Math.PI * 2;

    /// <summary>
    /// Ambient audio-loudness source for beat-reactive animators, set by the player/export before a frame is
    /// evaluated: (clipId, clip-local seconds) → level 0..1. Null means "no audio data", treated as full level.
    /// </summary>
    public static Func<Guid, double, double>? AudioProvider;

    public static double SampleLevel(Guid clipId, double seconds) => AudioProvider?.Invoke(clipId, seconds) ?? 1.0;

    static double Hash(long n)
    {
        unchecked
        {
            ulong x = (ulong)(n * 2654435761L + 1013904223L);
            x ^= x >> 13; x *= 0xff51afd7ed558ccdUL; x ^= x >> 17;
            return (x & 0xFFFFFF) / (double)0xFFFFFF * 2 - 1;
        }
    }

    static double Stepped(double t, int seed) => Hash((long)Math.Floor(t) + seed * 9973L);

    static double Noise(double t, int seed)
    {
        long i = (long)Math.Floor(t);
        double f = t - i, u = f * f * (3 - 2 * f);
        double a = Hash(i + seed * 9973L), b = Hash(i + 1 + seed * 9973L);
        return a + (b - a) * u;
    }

    /// <summary>Evaluates every enabled animator at clip-local <paramref name="seconds"/>. <paramref name="audioLevel"/>
    /// (0..1) drives any animator with <see cref="Animator.Reactive"/> set.</summary>
    public static AnimatorOffset Evaluate(Clip c, double seconds, double audioLevel = 1)
    {
        if (c.Animators.Count == 0) return AnimatorOffset.None;
        double dx = 0, dy = 0, drot = 0, sMul = 1, oMul = 1;
        int idx = 0;
        foreach (var a in c.Animators)
        {
            idx++;
            if (!a.Enabled) continue;
            double P(string name)
            {
                if (a.Params.TryGetValue(name, out var v)) return v;
                foreach (var spec in AnimatorCatalog.Params(a.Type)) if (spec.Name == name) return spec.Default;
                return 0;
            }
            double t = seconds;
            double sp = P("speed"), ph = P("phase") * Tau;
            double w = Tau * sp;
            double ldx = 0, ldy = 0, ldrot = 0, lsMul = 1, loMul = 1;
            switch (a.Type)
            {
                case AnimatorType.Bob: ldy = -P("height") * Math.Sin(w * t + ph); break;
                case AnimatorType.HeadBob:
                    ldy = -P("height") * Math.Sin(w * t + ph);
                    ldrot = P("tilt") * Math.Sin(w * t + ph);
                    break;
                case AnimatorType.Sway: ldx = P("distance") * Math.Sin(w * t + ph); break;
                case AnimatorType.Float:
                    ldy = -P("distance") * Math.Sin(w * t + ph);
                    ldx = P("distance") * 0.4 * Math.Sin(w * 0.7 * t + ph);
                    break;
                case AnimatorType.Bounce: ldy = -P("height") * Math.Abs(Math.Sin(w * t * 0.5 + ph)); break;
                case AnimatorType.Pulse: lsMul = 1 + P("amount") / 100 * Math.Sin(w * t + ph); break;
                case AnimatorType.Breathe: lsMul = 1 + P("amount") / 100 * Math.Sin(w * t + ph); break;
                case AnimatorType.Heartbeat:
                {
                    double x = w * t + ph;
                    double beat = Math.Pow(Math.Max(0, Math.Sin(x)), 16) + 0.6 * Math.Pow(Math.Max(0, Math.Sin(x - 0.6)), 16);
                    lsMul = 1 + P("amount") / 100 * beat;
                    break;
                }
                case AnimatorType.Wobble:
                    lsMul = 1 + P("amount") / 100 * Math.Sin(w * t + ph);
                    ldrot = P("amount") * 0.35 * Math.Sin(w * 1.3 * t + ph);
                    break;
                case AnimatorType.Rock: ldrot = P("angle") * Math.Sin(w * t + ph); break;
                case AnimatorType.Pendulum: ldrot = P("angle") * Math.Sin(w * t + ph); break;
                case AnimatorType.Spin: ldrot = P("speed") * t + P("phase") * 360; break;
                case AnimatorType.Orbit:
                    ldx = P("radius") * Math.Cos(w * t + ph);
                    ldy = P("radius") * Math.Sin(w * t + ph);
                    break;
                case AnimatorType.Shake:
                    ldx = P("amount") * Stepped(t * P("speed"), idx * 2);
                    ldy = P("amount") * Stepped(t * P("speed"), idx * 2 + 1);
                    break;
                case AnimatorType.Wiggle:
                    ldx = P("amount") * Noise(t * P("speed"), idx * 2);
                    ldy = P("amount") * Noise(t * P("speed"), idx * 2 + 1);
                    break;
                case AnimatorType.Jitter:
                    ldx = P("amount") * Stepped(t * P("speed"), idx * 2);
                    ldy = P("amount") * Stepped(t * P("speed"), idx * 2 + 1);
                    lsMul = 1 + P("amount") / 600 * Stepped(t * P("speed"), idx * 3);
                    break;
                case AnimatorType.Flicker:
                    loMul = Stepped(t * P("speed"), idx) > 0.1 ? 1 : 1 - P("amount") / 100;
                    break;
                case AnimatorType.Blink:
                    loMul = Math.Sin(w * t) >= 0 ? 1 : P("amount") / 100;
                    break;
                case AnimatorType.Slide:
                case AnimatorType.Pan:
                {
                    double ang = (a.Type == AnimatorType.Pan ? 0 : P("angle")) * Math.PI / 180;
                    double d = P("distance") * Math.Sin(w * t + ph);
                    ldx = d * Math.Cos(ang); ldy = d * Math.Sin(ang);
                    break;
                }
                case AnimatorType.Drift:
                {
                    double ang = P("angle") * Math.PI / 180, d = P("speed") * t;
                    ldx = d * Math.Cos(ang); ldy = d * Math.Sin(ang);
                    break;
                }
                case AnimatorType.Zoom: lsMul = Math.Max(0.01, 1 + P("rate") / 100 * t); break;
                case AnimatorType.Shimmer: loMul = 1 - P("amount") / 100 * (0.5 - 0.5 * Math.Cos(w * t + ph)); break;
                case AnimatorType.Swing: ldrot = P("angle") * Math.Sin(w * t + ph); break;
            }

            // Beat reactivity: scale this animator's deviation-from-neutral by the current loudness.
            if (a.Reactive)
            {
                double k = Math.Clamp(audioLevel * a.Sensitivity, 0, 4);
                ldx *= k; ldy *= k; ldrot *= k;
                lsMul = 1 + (lsMul - 1) * k;
                loMul = 1 - (1 - loMul) * k;
            }

            dx += ldx; dy += ldy; drot += ldrot; sMul *= lsMul; oMul *= loMul;
        }
        return new AnimatorOffset(dx, dy, drot, sMul, Math.Clamp(oMul, 0, 1));
    }
}

/// <summary>One-click "looks" — tasteful stacks of animators (several motions tuned to go together).</summary>
public static class AnimatorCombos
{
    public sealed record Part(AnimatorType Type, (string, double)[] Params, bool Reactive = false);
    public sealed record Combo(string Id, string Name, string Hint, Part[] Parts);

    public static readonly Combo[] All =
    {
        new("lively", "Lively", "A natural head bob with a soft breath.", new[]
        {
            new Part(AnimatorType.HeadBob, new[] { ("height", 22.0), ("tilt", 4.0), ("speed", 1.6) }),
            new Part(AnimatorType.Breathe, new[] { ("amount", 4.0), ("speed", 0.6) }),
        }),
        new("dreamy", "Dreamy", "Gentle float with a slow shimmer.", new[]
        {
            new Part(AnimatorType.Float, new[] { ("distance", 20.0), ("speed", 0.5) }),
            new Part(AnimatorType.Shimmer, new[] { ("amount", 25.0), ("speed", 0.8) }),
        }),
        new("hype", "Hype (beat)", "Pulses and shakes with the music.", new[]
        {
            new Part(AnimatorType.Pulse, new[] { ("amount", 14.0), ("speed", 2.0) }, Reactive: true),
            new Part(AnimatorType.Shake, new[] { ("amount", 10.0), ("speed", 14.0) }, Reactive: true),
        }),
        new("floaty", "Floaty", "Drifts up and down with a light rock.", new[]
        {
            new Part(AnimatorType.Float, new[] { ("distance", 28.0), ("speed", 0.4) }),
            new Part(AnimatorType.Rock, new[] { ("angle", 4.0), ("speed", 0.5) }),
        }),
        new("kenburns", "Ken Burns", "Slow zoom with a gentle drift — great for photos.", new[]
        {
            new Part(AnimatorType.Zoom, new[] { ("rate", 3.0) }),
            new Part(AnimatorType.Drift, new[] { ("speed", 12.0), ("angle", 20.0) }),
        }),
        new("heartbeatpop", "Heartbeat (beat)", "Thumps to the beat.", new[]
        {
            new Part(AnimatorType.Heartbeat, new[] { ("amount", 16.0), ("speed", 1.0) }, Reactive: true),
        }),
        new("wobblefun", "Wobble", "Playful wobble and sway.", new[]
        {
            new Part(AnimatorType.Wobble, new[] { ("amount", 8.0), ("speed", 1.5) }),
            new Part(AnimatorType.Sway, new[] { ("distance", 18.0), ("speed", 1.0) }),
        }),
        new("spinglow", "Spin & shimmer", "Steady spin with a shimmer.", new[]
        {
            new Part(AnimatorType.Spin, new[] { ("speed", 60.0) }),
            new Part(AnimatorType.Shimmer, new[] { ("amount", 20.0), ("speed", 1.2) }),
        }),
        new("earthquake", "Earthquake (beat)", "Violent shake on the beat.", new[]
        {
            new Part(AnimatorType.Shake, new[] { ("amount", 24.0), ("speed", 18.0) }, Reactive: true),
        }),
        new("jelly", "Jelly", "Wobbles and sways like jelly.", new[]
        {
            new Part(AnimatorType.Wobble, new[] { ("amount", 12.0), ("speed", 2.4) }),
            new Part(AnimatorType.Pendulum, new[] { ("angle", 6.0), ("speed", 2.0) }),
        }),
        new("ghost", "Ghost", "Fades in and out while drifting up.", new[]
        {
            new Part(AnimatorType.Shimmer, new[] { ("amount", 60.0), ("speed", 0.8) }),
            new Part(AnimatorType.Float, new[] { ("distance", 18.0), ("speed", 0.4) }),
        }),
        new("vinyl", "Vinyl", "Steady record spin.", new[]
        {
            new Part(AnimatorType.Spin, new[] { ("speed", 33.0) }),
        }),
        new("nervous", "Nervous", "Tiny constant jitter.", new[]
        {
            new Part(AnimatorType.Jitter, new[] { ("amount", 5.0), ("speed", 22.0) }),
        }),
        new("stickerpop", "Sticker pop (beat)", "Pops bigger on every beat.", new[]
        {
            new Part(AnimatorType.Pulse, new[] { ("amount", 22.0), ("speed", 2.0) }, Reactive: true),
        }),
        new("boat", "Boat", "Gentle rocking, like on water.", new[]
        {
            new Part(AnimatorType.Rock, new[] { ("angle", 6.0), ("speed", 0.5) }),
            new Part(AnimatorType.Bob, new[] { ("height", 10.0), ("speed", 0.5) }),
        }),
    };

    public static Combo? Find(string id) => All.FirstOrDefault(c => c.Id == id);

    /// <summary>Builds the animators for a combo (ready to add to a clip).</summary>
    public static List<Animator> Build(Combo combo)
    {
        var list = new List<Animator>();
        foreach (var part in combo.Parts)
        {
            var a = Animator.Create(part.Type);
            foreach (var (k, v) in part.Params) a.Params[k] = v;
            a.Reactive = part.Reactive;
            list.Add(a);
        }
        return list;
    }
}
