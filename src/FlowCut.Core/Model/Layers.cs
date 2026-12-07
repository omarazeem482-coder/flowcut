using System.Text.Json.Serialization;
using FlowCut.Core.Time;

namespace FlowCut.Core.Model;

/// <summary>A value at a clip-local time. Its easing shapes the curve to the NEXT keyframe.</summary>
public sealed class Keyframe
{
    public long Time { get; set; }
    public double Value { get; set; }
    public EasingKind Easing { get; set; } = EasingKind.EaseInOut;
    /// <summary>Cubic-bezier handles (CSS-style) used when <see cref="Easing"/> is Bezier.</summary>
    public double X1 { get; set; } = 0.42;
    public double Y1 { get; set; }
    public double X2 { get; set; } = 0.58;
    public double Y2 { get; set; } = 1;
    public Keyframe Clone() => (Keyframe)MemberwiseClone();
}

/// <summary>Names of animatable properties. Effect parameters use "fx.{effectId:N}.{param}".</summary>
public static class Prop
{
    public const string X = "x", Y = "y", Scale = "scale", Rotation = "rotation", Opacity = "opacity",
        AnchorX = "anchorX", AnchorY = "anchorY", Volume = "volume", Speed = "speed",
        TrimStart = "shape.trimStart", TrimEnd = "shape.trimEnd",
        // 3D layers and cameras
        Z = "z", RotationX = "rotationX", RotationY = "rotationY", Zoom = "zoom", Focus = "focus", Aperture = "aperture";

    /// <summary>Corner pin: canvas pixel position of corner i (0 = top-left, 1 = top-right, 2 = bottom-right, 3 = bottom-left).</summary>
    public static string PinX(int i) => $"pin.x{i}";
    public static string PinY(int i) => $"pin.y{i}";

    /// <summary>Properties stored in <see cref="Clip.Values"/> (0 when unset; for zoom/focus 0 means automatic).</summary>
    public static readonly string[] Extra = { Z, RotationX, RotationY, Zoom, Focus, Aperture };

    public static readonly string[] Transform = { X, Y, Scale, Rotation, Opacity, AnchorX, AnchorY };

    public static string Effect(Guid effectId, string param) => $"fx.{effectId:N}.{param}";

    public static string Label(string prop) => prop switch
    {
        X => "Position X", Y => "Position Y", Scale => "Scale", Rotation => "Rotation", Opacity => "Opacity",
        AnchorX => "Anchor X", AnchorY => "Anchor Y", Volume => "Volume", Speed => "Speed",
        TrimStart => "Trim start", TrimEnd => "Trim end",
        _ when prop.StartsWith("pin.") => $"Pin {(prop[5] - '0') switch { 0 => "top-left", 1 => "top-right", 2 => "bottom-right", _ => "bottom-left" }} {prop[4]}",
        Z => "Position Z", RotationX => "X rotation", RotationY => "Y rotation", Zoom => "Zoom", Focus => "Focus distance", Aperture => "Depth of field",
        _ when prop.StartsWith("fx.") => prop[(prop.LastIndexOf('.') + 1)..],
        _ => prop,
    };
}

/// <summary>Keyframe evaluation, easing curves and speed-ramp time remapping.</summary>
public static class Animation
{
    public static double Ease(EasingKind k, double u, Keyframe? kf = null)
    {
        u = Math.Clamp(u, 0, 1);
        switch (k)
        {
            case EasingKind.Linear: return u;
            case EasingKind.EaseIn: return u * u * u;
            case EasingKind.EaseOut: return 1 - Math.Pow(1 - u, 3);
            case EasingKind.EaseInOut: return u < 0.5 ? 4 * u * u * u : 1 - Math.Pow(-2 * u + 2, 3) / 2;
            case EasingKind.Hold: return u >= 1 ? 1 : 0;
            case EasingKind.Overshoot:
            {
                const double c1 = 1.70158, c3 = c1 + 1;
                return 1 + c3 * Math.Pow(u - 1, 3) + c1 * Math.Pow(u - 1, 2);
            }
            case EasingKind.Bounce: return BounceOut(u);
            case EasingKind.Elastic:
                if (u is 0 or 1) return u;
                return Math.Pow(2, -10 * u) * Math.Sin((u * 10 - 0.75) * (2 * Math.PI / 3)) + 1;
            case EasingKind.Bezier:
                return kf == null ? u : CubicBezier(kf.X1, kf.Y1, kf.X2, kf.Y2, u);
            default: return u;
        }
    }

    private static double BounceOut(double u)
    {
        const double n1 = 7.5625, d1 = 2.75;
        if (u < 1 / d1) return n1 * u * u;
        if (u < 2 / d1) { u -= 1.5 / d1; return n1 * u * u + 0.75; }
        if (u < 2.5 / d1) { u -= 2.25 / d1; return n1 * u * u + 0.9375; }
        u -= 2.625 / d1; return n1 * u * u + 0.984375;
    }

    /// <summary>CSS cubic-bezier(x1,y1,x2,y2): solve x(t)=u for t, return y(t).</summary>
    public static double CubicBezier(double x1, double y1, double x2, double y2, double u)
    {
        x1 = Math.Clamp(x1, 0, 1); x2 = Math.Clamp(x2, 0, 1);
        static double B(double a, double b, double t) => 3 * a * t * (1 - t) * (1 - t) + 3 * b * t * t * (1 - t) + t * t * t;
        static double dB(double a, double b, double t) => 3 * a * (1 - t) * (1 - t) + 6 * (b - a) * t * (1 - t) + 3 * (1 - b) * t * t;
        double t = u;
        for (int i = 0; i < 8; i++)
        {
            double x = B(x1, x2, t) - u, d = dB(x1, x2, t);
            if (Math.Abs(x) < 1e-7) break;
            if (Math.Abs(d) < 1e-6) break;
            t = Math.Clamp(t - x / d, 0, 1);
        }
        // Bisection fallback for flat regions
        if (Math.Abs(B(x1, x2, t) - u) > 1e-5)
        {
            double lo = 0, hi = 1;
            for (int i = 0; i < 40; i++) { t = (lo + hi) / 2; if (B(x1, x2, t) < u) lo = t; else hi = t; }
        }
        return B(y1, y2, t);
    }

    public static bool IsAnimated(Clip c, string prop) => c.Keyframes.TryGetValue(prop, out var k) && k.Count > 0;

    /// <summary>Changes over time: keyframed, or driven by an expression.</summary>
    public static bool IsDynamic(Clip c, string prop) => IsAnimated(c, prop) || (c.Expressions.TryGetValue(prop, out var e) && !string.IsNullOrWhiteSpace(e));

    /// <summary>Value of a property at clip-local time <paramref name="lt"/> (keyframes, then any expression).</summary>
    public static double Value(Clip c, string prop, long lt)
    {
        if (c.Expressions.Count > 0 && prop != Prop.Speed && c.Expressions.TryGetValue(prop, out var ex) && !string.IsNullOrWhiteSpace(ex))
            return Expressions.Evaluate(c, prop, ex, lt);
        return KeyedValue(c, prop, lt);
    }

    /// <summary>The keyframed (or static) value, ignoring expressions.</summary>
    public static double KeyedValue(Clip c, string prop, long lt)
    {
        if (!c.Keyframes.TryGetValue(prop, out var keys) || keys.Count == 0) return GetBase(c, prop);
        if (lt <= keys[0].Time) return keys[0].Value;
        var last = keys[^1];
        if (lt >= last.Time) return last.Value;
        for (int i = 0; i < keys.Count - 1; i++)
        {
            var a = keys[i]; var b = keys[i + 1];
            if (lt >= a.Time && lt < b.Time)
            {
                double u = (lt - a.Time) / (double)(b.Time - a.Time);
                return a.Value + (b.Value - a.Value) * Ease(a.Easing, u, a);
            }
        }
        return last.Value;
    }

    /// <summary>Source time consumed after <paramref name="lt"/> of a speed-ramped clip (∫ speed dt).</summary>
    public static long SourceOffset(Clip c, long lt)
    {
        if (lt <= 0) return 0;
        if (!IsAnimated(c, Prop.Speed)) return (long)Math.Round(lt * c.Speed);
        // Trapezoid integration with ≤ 1/240 s steps (accurate to well under a frame).
        long step = Math.Max(Flicks.PerSecond / 240, lt / 4000);
        double acc = 0;
        long t = 0;
        double prev = Math.Max(0, Value(c, Prop.Speed, 0));
        while (t < lt)
        {
            long nt = Math.Min(lt, t + step);
            double v = Math.Max(0, Value(c, Prop.Speed, nt));
            acc += (prev + v) / 2 * (nt - t);
            prev = v; t = nt;
        }
        return (long)Math.Round(acc);
    }

    // ------------------------------------------------------------------ base (non-animated) values

    public static double GetBase(Clip c, string prop)
    {
        switch (prop)
        {
            case Prop.X: return c.X;
            case Prop.Y: return c.Y;
            case Prop.Scale: return c.Scale;
            case Prop.Rotation: return c.Rotation;
            case Prop.Opacity: return c.Opacity;
            case Prop.AnchorX: return c.AnchorX;
            case Prop.AnchorY: return c.AnchorY;
            case Prop.Volume: return c.Volume;
            case Prop.Speed: return c.Speed;
            case Prop.TrimStart: return c.Shape?.TrimStart ?? 0;
            case Prop.TrimEnd: return c.Shape?.TrimEnd ?? 1;
        }
        if (TryEffectParam(c, prop, out var fx, out var name))
            return fx.Params.TryGetValue(name, out var v) ? v : EffectCatalog.Get(fx.Type).Default(name);
        return c.Values.TryGetValue(prop, out var ev) ? ev : 0;
    }

    public static void SetBase(Clip c, string prop, double v)
    {
        switch (prop)
        {
            case Prop.X: c.X = v; return;
            case Prop.Y: c.Y = v; return;
            case Prop.Scale: c.Scale = v; return;
            case Prop.Rotation: c.Rotation = v; return;
            case Prop.Opacity: c.Opacity = Math.Clamp(v, 0, 1); return;
            case Prop.AnchorX: c.AnchorX = v; return;
            case Prop.AnchorY: c.AnchorY = v; return;
            case Prop.Volume: c.Volume = Math.Clamp(v, 0, 4); return;
            case Prop.Speed: c.Speed = Math.Clamp(v, 0, 16); return;
            case Prop.TrimStart: if (c.Shape != null) c.Shape.TrimStart = Math.Clamp(v, 0, 1); return;
            case Prop.TrimEnd: if (c.Shape != null) c.Shape.TrimEnd = Math.Clamp(v, 0, 1); return;
        }
        if (TryEffectParam(c, prop, out var fx, out var name)) fx.Params[name] = v;
        else if (Prop.Extra.Contains(prop) || prop.StartsWith("pin.")) c.Values[prop] = v;
    }

    public static bool TryEffectParam(Clip c, string prop, out Effect fx, out string param)
    {
        fx = null!; param = "";
        if (!prop.StartsWith("fx.")) return false;
        var parts = prop.Split('.');
        if (parts.Length != 3 || !Guid.TryParse(parts[1], out var id)) return false;
        var e = c.Effects.FirstOrDefault(x => x.Id == id);
        if (e == null) return false;
        fx = e; param = parts[2];
        return true;
    }

    /// <summary>Adds or updates a keyframe at clip-local time lt (snapped keys within half a frame are merged).</summary>
    public static Keyframe SetKey(Clip c, string prop, long lt, double value, long mergeWindow)
    {
        if (!c.Keyframes.TryGetValue(prop, out var keys)) c.Keyframes[prop] = keys = new List<Keyframe>();
        var k = keys.FirstOrDefault(x => Math.Abs(x.Time - lt) <= mergeWindow);
        if (k == null)
        {
            var prev = keys.LastOrDefault(x => x.Time < lt);
            k = new Keyframe { Time = lt, Easing = prev?.Easing ?? EasingKind.EaseInOut };
            keys.Add(k);
            keys.Sort((a, b) => a.Time.CompareTo(b.Time));
        }
        k.Value = value;
        return k;
    }

    /// <summary>Moves all keyframes by <paramref name="delta"/> (used when the in-point moves).</summary>
    public static void ShiftKeys(Clip c, long delta)
    {
        foreach (var keys in c.Keyframes.Values) foreach (var k in keys) k.Time += delta;
    }

    /// <summary>Drops keys outside [0, duration] but first pins the boundary values so motion is unchanged.</summary>
    public static void CropKeys(Clip c)
    {
        foreach (var prop in c.Keyframes.Keys.ToList())
        {
            var keys = c.Keyframes[prop];
            if (keys.Count == 0) { c.Keyframes.Remove(prop); continue; }
            double v0 = Value(c, prop, 0), v1 = Value(c, prop, c.Duration);
            bool cutStart = keys.Any(k => k.Time < 0), cutEnd = keys.Any(k => k.Time > c.Duration);
            var easeAtStart = keys.LastOrDefault(k => k.Time <= 0)?.Easing ?? EasingKind.EaseInOut;
            keys.RemoveAll(k => k.Time < 0 || k.Time > c.Duration);
            if (cutStart && !keys.Any(k => k.Time == 0)) keys.Insert(0, new Keyframe { Time = 0, Value = v0, Easing = easeAtStart });
            if (cutEnd && !keys.Any(k => k.Time == c.Duration)) keys.Add(new Keyframe { Time = c.Duration, Value = v1 });
            keys.Sort((a, b) => a.Time.CompareTo(b.Time));
        }
    }
}

// ====================================================================== effects

public enum EffectType
{
    GaussianBlur, DirectionalBlur, RadialBlur, Glow, Sharpen, ChromaticAberration, Vhs, FilmGrain, Shake,
    WaveWarp, Vignette, LensFlare, ColorCorrect, ColorWheels, Curves, HslSecondary, Lut, ChromaKey, LumaKey, Invert, Mosaic,
    DropShadow, CustomShader,
    Levels, Exposure, BlackWhite, Tint, Fill, GradientRamp, FractalNoise, TurbulentDisplace, PosterizeTime,
    Bulge, Twirl, Ripple, Spherize, Mirror, Kaleidoscope, MotionTile, Offset,
    RadialWipe, LinearWipe, VenetianBlinds,
    HueSaturation, ChannelMixer, Vibrance, PhotoFilter, Posterize, Threshold,
    FindEdges, Emboss, Stroke, Strobe, LightRays, LightSweep,
    SpillSuppressor, MatteChoker, FourColorGradient, Checkerboard, Grid, Echo,
    SmoothSkin,
}

public sealed class Effect
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public EffectType Type { get; set; }
    public bool Enabled { get; set; } = true;
    public Dictionary<string, double> Params { get; set; } = new();
    /// <summary>.cube file for the LUT effect.</summary>
    public string? LutPath { get; set; }
    /// <summary>Which one-click preset added this effect (e.g. "filter:cinematic"), so it can be replaced as a group.</summary>
    public string? Preset { get; set; }
    /// <summary>Pixel shader code for the custom shader effect (HLSL; GLSL-style names also work).</summary>
    public string? Shader { get; set; }
    public Effect Clone() { var e = (Effect)MemberwiseClone(); e.Params = new(Params); return e; }

    public static Effect Create(EffectType t)
    {
        var e = new Effect { Type = t };
        foreach (var p in EffectCatalog.Get(t).Params) e.Params[p.Name] = p.Default;
        return e;
    }
}

public sealed record EffectParam(string Name, string Label, double Min, double Max, double Default, double Step = 0.01);

public sealed record EffectInfo(EffectType Type, string Name, string Category, EffectParam[] Params)
{
    public double Default(string name) => Params.FirstOrDefault(p => p.Name == name)?.Default ?? 0;
}

/// <summary>Every effect's display name and parameters (ranges drive the inspector sliders).</summary>
public static class EffectCatalog
{
    private static EffectParam P(string n, string l, double min, double max, double d, double step = 0.01) => new(n, l, min, max, d, step);

    public static readonly IReadOnlyList<EffectInfo> All = new EffectInfo[]
    {
        new(EffectType.GaussianBlur, "Gaussian blur", "Blur", new[] { P("radius", "Radius (px)", 0, 200, 12, 0.5) }),
        new(EffectType.DirectionalBlur, "Directional blur", "Blur", new[] { P("angle", "Angle (°)", -180, 180, 0, 1), P("length", "Length (px)", 0, 300, 30, 1) }),
        new(EffectType.RadialBlur, "Radial (zoom) blur", "Blur", new[] { P("amount", "Amount", 0, 1, 0.2), P("centerX", "Centre X", 0, 1, 0.5), P("centerY", "Centre Y", 0, 1, 0.5) }),
        new(EffectType.Glow, "Glow", "Light", new[] { P("threshold", "Threshold", 0, 1, 0.6), P("radius", "Radius (px)", 0, 150, 24, 0.5), P("intensity", "Intensity", 0, 4, 1.2) }),
        new(EffectType.LensFlare, "Lens flare", "Light", new[] { P("x", "Position X", 0, 1, 0.75), P("y", "Position Y", 0, 1, 0.25), P("intensity", "Intensity", 0, 2, 0.8), P("size", "Size", 0.05, 1, 0.3) }),
        new(EffectType.Vignette, "Vignette", "Light", new[] { P("amount", "Amount", 0, 1, 0.5), P("size", "Size", 0.1, 1.5, 0.75), P("softness", "Softness", 0.01, 1, 0.5) }),
        new(EffectType.Sharpen, "Sharpen", "Detail", new[] { P("amount", "Amount", 0, 3, 0.6) }),
        new(EffectType.FilmGrain, "Film grain", "Stylize", new[] { P("amount", "Amount", 0, 1, 0.15), P("size", "Grain size", 1, 6, 1.5, 0.1) }),
        new(EffectType.Vhs, "VHS", "Stylize", new[] { P("amount", "Amount", 0, 1, 0.6) }),
        new(EffectType.ChromaticAberration, "Chromatic aberration", "Stylize", new[] { P("amount", "Amount (px)", 0, 40, 6, 0.5), P("angle", "Angle (°)", -180, 180, 0, 1) }),
        new(EffectType.Mosaic, "Mosaic", "Stylize", new[] { P("size", "Block size (px)", 2, 120, 16, 1) }),
        new(EffectType.Invert, "Invert", "Stylize", new[] { P("amount", "Amount", 0, 1, 1) }),
        new(EffectType.Levels, "Levels", "Color", new[] { P("inBlack", "Input black", 0, 254, 0, 1), P("inWhite", "Input white", 1, 255, 255, 1), P("gamma", "Gamma", 0.1, 5, 1, 0.01), P("outBlack", "Output black", 0, 255, 0, 1), P("outWhite", "Output white", 0, 255, 255, 1) }),
        new(EffectType.Exposure, "Exposure", "Color", new[] { P("stops", "Exposure (stops)", -5, 5, 0, 0.05), P("offset", "Offset", -0.5, 0.5, 0, 0.01), P("gamma", "Gamma", 0.2, 3, 1, 0.01) }),
        new(EffectType.BlackWhite, "Black & white", "Color", new[] { P("amount", "Amount", 0, 1, 1, 0.01), P("contrast", "Contrast", 0, 2, 1, 0.01) }),
        new(EffectType.Tint, "Tint", "Color", new[] { P("r", "Tint red", 0, 255, 255, 1), P("g", "Tint green", 0, 255, 180, 1), P("b", "Tint blue", 0, 255, 90, 1), P("amount", "Amount", 0, 1, 0.6, 0.01) }),
        new(EffectType.Fill, "Fill", "Generate", new[] { P("r", "Red", 0, 255, 255, 1), P("g", "Green", 0, 255, 255, 1), P("b", "Blue", 0, 255, 255, 1), P("amount", "Amount", 0, 1, 1, 0.01) }),
        new(EffectType.GradientRamp, "Gradient ramp", "Generate", new[] { P("angle", "Angle (°)", 0, 360, 90, 1), P("r1", "Start red", 0, 255, 255, 1), P("g1", "Start green", 0, 255, 90, 1), P("b1", "Start blue", 0, 255, 60, 1), P("r2", "End red", 0, 255, 60, 1), P("g2", "End green", 0, 255, 80, 1), P("b2", "End blue", 0, 255, 255, 1), P("amount", "Blend", 0, 1, 1, 0.01) }),
        new(EffectType.FractalNoise, "Fractal noise", "Generate", new[] { P("scale", "Scale (px)", 4, 800, 120, 1), P("complexity", "Complexity", 1, 8, 4, 1), P("contrast", "Contrast", 0.2, 4, 1.2, 0.01), P("evolution", "Evolution speed", 0, 5, 0.5, 0.01), P("amount", "Blend", 0, 1, 1, 0.01) }),
        new(EffectType.TurbulentDisplace, "Turbulent displace", "Distort", new[] { P("amount", "Amount (px)", 0, 200, 25, 0.5), P("size", "Size (px)", 4, 600, 80, 1), P("speed", "Evolution speed", 0, 5, 0.5, 0.01) }),
        new(EffectType.PosterizeTime, "Posterize time", "Time", new[] { P("fps", "Frame rate", 1, 60, 8, 1) }),
        // ---- Distort
        new(EffectType.Bulge, "Bulge", "Distort", new[] { P("centerX", "Centre X", 0, 1, 0.5), P("centerY", "Centre Y", 0, 1, 0.5), P("radius", "Radius", 0.02, 1, 0.3), P("amount", "Amount", -1, 1, 0.5) }),
        new(EffectType.Twirl, "Twirl", "Distort", new[] { P("centerX", "Centre X", 0, 1, 0.5), P("centerY", "Centre Y", 0, 1, 0.5), P("radius", "Radius", 0.02, 1, 0.4), P("angle", "Angle (°)", -720, 720, 180, 1) }),
        new(EffectType.Ripple, "Ripple", "Distort", new[] { P("centerX", "Centre X", 0, 1, 0.5), P("centerY", "Centre Y", 0, 1, 0.5), P("wavelength", "Wavelength (px)", 10, 400, 60, 1), P("amplitude", "Amplitude (px)", 0, 60, 8, 0.5), P("speed", "Speed", 0, 10, 2, 0.1) }),
        new(EffectType.Spherize, "Spherize", "Distort", new[] { P("centerX", "Centre X", 0, 1, 0.5), P("centerY", "Centre Y", 0, 1, 0.5), P("radius", "Radius", 0.02, 1, 0.4), P("amount", "Amount", 0, 1, 0.8) }),
        new(EffectType.Mirror, "Mirror", "Distort", new[] { P("centerX", "Line X", 0, 1, 0.5), P("centerY", "Line Y", 0, 1, 0.5), P("angle", "Angle (°)", 0, 360, 0, 1) }),
        new(EffectType.Kaleidoscope, "Kaleidoscope", "Distort", new[] { P("segments", "Segments", 2, 16, 6, 1), P("rotation", "Rotation (°)", 0, 360, 0, 1), P("centerX", "Centre X", 0, 1, 0.5), P("centerY", "Centre Y", 0, 1, 0.5) }),
        new(EffectType.MotionTile, "Motion tile", "Distort", new[] { P("tilesX", "Tiles across", 1, 10, 2, 1), P("tilesY", "Tiles down", 1, 10, 2, 1), P("mirror", "Mirror edges", 0, 1, 1, 1) }),
        new(EffectType.Offset, "Offset", "Distort", new[] { P("shiftX", "Shift X", -1, 1, 0.25), P("shiftY", "Shift Y", -1, 1, 0) }),
        // ---- Transition effects (animate Completion)
        new(EffectType.RadialWipe, "Radial wipe", "Transition", new[] { P("completion", "Completion", 0, 1, 0.5), P("start", "Start angle (°)", 0, 360, 0, 1), P("feather", "Feather (px)", 0, 200, 0, 1) }),
        new(EffectType.LinearWipe, "Linear wipe", "Transition", new[] { P("completion", "Completion", 0, 1, 0.5), P("angle", "Angle (°)", 0, 360, 90, 1), P("feather", "Feather (px)", 0, 400, 0, 1) }),
        new(EffectType.VenetianBlinds, "Venetian blinds", "Transition", new[] { P("completion", "Completion", 0, 1, 0.5), P("angle", "Direction (°)", 0, 360, 0, 1), P("width", "Width (px)", 4, 400, 40, 1), P("feather", "Feather (px)", 0, 50, 0, 0.5) }),
        // ---- Colour
        new(EffectType.HueSaturation, "Hue/Saturation", "Color", new[] { P("hue", "Hue (°)", -180, 180, 0, 1), P("saturation", "Saturation", -1, 1, 0), P("lightness", "Lightness", -1, 1, 0) }),
        new(EffectType.ChannelMixer, "Channel mixer", "Color", new[] { P("rr", "Red from red", -2, 2, 1), P("rg", "Red from green", -2, 2, 0), P("rb", "Red from blue", -2, 2, 0), P("gr", "Green from red", -2, 2, 0), P("gg", "Green from green", -2, 2, 1), P("gb", "Green from blue", -2, 2, 0), P("br", "Blue from red", -2, 2, 0), P("bg", "Blue from green", -2, 2, 0), P("bb", "Blue from blue", -2, 2, 1) }),
        new(EffectType.Vibrance, "Vibrance", "Color", new[] { P("amount", "Vibrance", -1, 1, 0.4) }),
        new(EffectType.PhotoFilter, "Photo filter", "Color", new[] { P("r", "Red", 0, 255, 236, 1), P("g", "Green", 0, 255, 138, 1), P("b", "Blue", 0, 255, 0, 1), P("density", "Density", 0, 1, 0.25), P("preserve", "Keep brightness", 0, 1, 1, 1) }),
        new(EffectType.Posterize, "Posterize", "Color", new[] { P("levels", "Levels", 2, 32, 6, 1) }),
        new(EffectType.Threshold, "Threshold", "Color", new[] { P("level", "Level", 0, 255, 128, 1) }),
        // ---- Stylize / light
        new(EffectType.FindEdges, "Find edges", "Stylize", new[] { P("amount", "Blend", 0, 1, 1), P("invert", "Light background", 0, 1, 1, 1) }),
        new(EffectType.Emboss, "Emboss", "Stylize", new[] { P("angle", "Angle (°)", 0, 360, 135, 1), P("relief", "Relief", 0, 10, 2, 0.1), P("amount", "Blend", 0, 1, 1) }),
        new(EffectType.Stroke, "Stroke (outline)", "Stylize", new[] { P("width", "Width (px)", 0, 60, 6, 0.5), P("r", "Red", 0, 255, 255, 1), P("g", "Green", 0, 255, 255, 1), P("b", "Blue", 0, 255, 255, 1), P("opacity", "Opacity", 0, 1, 1) }),
        new(EffectType.Strobe, "Strobe light", "Stylize", new[] { P("frequency", "Flashes per second", 0.1, 30, 4, 0.1), P("duty", "Flash length", 0.05, 1, 0.3), P("r", "Red", 0, 255, 255, 1), P("g", "Green", 0, 255, 255, 1), P("b", "Blue", 0, 255, 255, 1), P("amount", "Amount", 0, 1, 1) }),
        new(EffectType.LightRays, "Light rays (shine)", "Light", new[] { P("centerX", "Source X", 0, 1, 0.5), P("centerY", "Source Y", 0, 1, 0.3), P("threshold", "Threshold", 0, 1, 0.6), P("length", "Ray length", 0, 1, 0.5), P("intensity", "Intensity", 0, 3, 1) }),
        new(EffectType.LightSweep, "Light sweep", "Light", new[] { P("speed", "Sweeps per second", 0, 3, 0.6, 0.01), P("position", "Position (speed 0)", -0.5, 1.5, 0.5), P("width", "Width", 0.01, 0.5, 0.08), P("angle", "Angle (°)", 0, 360, 60, 1), P("intensity", "Intensity", 0, 2, 0.8) }),
        // ---- Keying
        new(EffectType.SpillSuppressor, "Spill suppressor", "Keying", new[] { P("green", "Green screen (1) / blue (0)", 0, 1, 1, 1), P("amount", "Amount", 0, 1, 1) }),
        new(EffectType.MatteChoker, "Matte choker", "Keying", new[] { P("choke", "Choke (px)", -30, 30, 2, 0.5), P("softness", "Softness (px)", 0, 30, 1, 0.5) }),
        // ---- Generate
        new(EffectType.FourColorGradient, "4-colour gradient", "Generate", new[] { P("r1", "Top-left R", 0, 255, 255, 1), P("g1", "Top-left G", 0, 255, 80, 1), P("b1", "Top-left B", 0, 255, 120, 1), P("r2", "Top-right R", 0, 255, 80, 1), P("g2", "Top-right G", 0, 255, 160, 1), P("b2", "Top-right B", 0, 255, 255, 1), P("r3", "Bottom-right R", 0, 255, 60, 1), P("g3", "Bottom-right G", 0, 255, 230, 1), P("b3", "Bottom-right B", 0, 255, 160, 1), P("r4", "Bottom-left R", 0, 255, 255, 1), P("g4", "Bottom-left G", 0, 255, 220, 1), P("b4", "Bottom-left B", 0, 255, 60, 1), P("amount", "Blend", 0, 1, 1) }),
        new(EffectType.Checkerboard, "Checkerboard", "Generate", new[] { P("size", "Square size (px)", 4, 400, 60, 1), P("amount", "Blend", 0, 1, 1) }),
        new(EffectType.Grid, "Grid", "Generate", new[] { P("size", "Cell size (px)", 4, 400, 80, 1), P("width", "Line width (px)", 1, 20, 2, 0.5), P("r", "Red", 0, 255, 255, 1), P("g", "Green", 0, 255, 255, 1), P("b", "Blue", 0, 255, 255, 1), P("amount", "Opacity", 0, 1, 1) }),
        new(EffectType.SmoothSkin, "Smooth skin (retouch)", "Color", new[] { P("amount", "Smoothing", 0, 1, 0.6), P("radius", "Radius (px)", 1, 30, 8, 0.5), P("detail", "Keep detail", 0, 1, 0.35) }),
        new(EffectType.Echo, "Echo", "Time", new[] { P("delay", "Echo time (s)", 0.01, 2, 0.1, 0.01), P("count", "Echoes", 1, 12, 4, 1), P("decay", "Decay", 0, 1, 0.6) }),
        new(EffectType.CustomShader, "Custom shader", "Stylize", new[] { P("amount", "Amount", 0, 1, 1, 0.01), P("param1", "Param 1", -10, 10, 1, 0.01), P("param2", "Param 2", -10, 10, 0, 0.01) }),
        new(EffectType.DropShadow, "Drop shadow", "Stylize", new[] { P("distance", "Distance (px)", 0, 300, 14, 1), P("angle", "Angle (°)", 0, 360, 135, 1), P("softness", "Softness (px)", 0, 120, 12, 0.5), P("opacity", "Opacity", 0, 1, 0.6, 0.01) }),
        new(EffectType.Shake, "Camera shake", "Distort", new[] { P("amount", "Amount (px)", 0, 200, 20, 1), P("frequency", "Frequency (Hz)", 0.1, 30, 6, 0.1), P("rotation", "Rotation (°)", 0, 20, 1.5, 0.1) }),
        new(EffectType.WaveWarp, "Wave warp", "Distort", new[] { P("amplitude", "Amplitude (px)", 0, 100, 10, 0.5), P("wavelength", "Wavelength (px)", 5, 800, 120, 1), P("speed", "Speed", 0, 10, 1, 0.1) }),
        new(EffectType.ColorCorrect, "Basic correction", "Colour", new[]
        {
            P("exposure", "Exposure (stops)", -4, 4, 0), P("contrast", "Contrast", -1, 1, 0), P("saturation", "Saturation", -1, 1, 0),
            P("temperature", "Temperature", -1, 1, 0), P("tint", "Tint", -1, 1, 0), P("highlights", "Highlights", -1, 1, 0), P("shadows", "Shadows", -1, 1, 0),
        }),
        new(EffectType.ColorWheels, "Colour wheels", "Colour", new[]
        {
            P("liftR", "Lift R", -0.5, 0.5, 0), P("liftG", "Lift G", -0.5, 0.5, 0), P("liftB", "Lift B", -0.5, 0.5, 0),
            P("gammaR", "Gamma R", 0.2, 3, 1), P("gammaG", "Gamma G", 0.2, 3, 1), P("gammaB", "Gamma B", 0.2, 3, 1),
            P("gainR", "Gain R", 0, 2, 1), P("gainG", "Gain G", 0, 2, 1), P("gainB", "Gain B", 0, 2, 1),
        }),
        new(EffectType.Curves, "Curves", "Colour", new[]
        {
            P("p0", "Blacks", 0, 1, 0), P("p1", "Shadows", 0, 1, 0.25), P("p2", "Midtones", 0, 1, 0.5), P("p3", "Highlights", 0, 1, 0.75), P("p4", "Whites", 0, 1, 1),
            P("red", "Red midtone", -0.3, 0.3, 0), P("green", "Green midtone", -0.3, 0.3, 0), P("blue", "Blue midtone", -0.3, 0.3, 0),
        }),
        new(EffectType.HslSecondary, "HSL adjust", "Colour", new[]
        {
            P("hue", "Target hue (°)", 0, 360, 120, 1), P("range", "Range (°)", 5, 180, 40, 1),
            P("hueShift", "Hue shift (°)", -180, 180, 0, 1), P("saturation", "Saturation", -1, 1, 0), P("lightness", "Lightness", -1, 1, 0),
        }),
        new(EffectType.Lut, "LUT (.cube)", "Colour", new[] { P("intensity", "Intensity", 0, 1, 1) }),
        new(EffectType.ChromaKey, "Chroma key (green screen)", "Keying", new[]
        {
            P("keyR", "Key red", 0, 1, 0), P("keyG", "Key green", 0, 1, 1), P("keyB", "Key blue", 0, 1, 0),
            P("tolerance", "Tolerance", 0, 1, 0.3), P("softness", "Softness", 0, 1, 0.1), P("spill", "Spill suppression", 0, 1, 0.5),
        }),
        new(EffectType.LumaKey, "Luma key", "Keying", new[] { P("threshold", "Threshold", 0, 1, 0.1), P("softness", "Softness", 0, 1, 0.05), P("invert", "Key out brights (0/1)", 0, 1, 0, 1) }),
    };

    public static EffectInfo Get(EffectType t) => All.First(e => e.Type == t);
}

// ====================================================================== masks

public enum MaskShape { Rectangle, Ellipse, Path, Triangle, Diamond, Heart, Star }

/// <summary>A pen-tool point (layer fractions); In/Out are bezier handle offsets from the point.</summary>
public sealed class MaskPoint
{
    public double X { get; set; }
    public double Y { get; set; }
    public double InX { get; set; }
    public double InY { get; set; }
    public double OutX { get; set; }
    public double OutY { get; set; }
    public MaskPoint Clone() => (MaskPoint)MemberwiseClone();
}

/// <summary>Shows only part of a layer. Geometry is a fraction of the layer (top-left origin).</summary>
public sealed class Mask
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public MaskShape Shape { get; set; } = MaskShape.Ellipse;
    public double X { get; set; } = 0.25;
    public double Y { get; set; } = 0.25;
    public double W { get; set; } = 0.5;
    public double H { get; set; } = 0.5;
    /// <summary>Soft edge width in canvas pixels.</summary>
    public double Feather { get; set; } = 20;
    /// <summary>Grows (+) or shrinks (−) the mask, in canvas pixels.</summary>
    public double Expansion { get; set; }
    public bool Invert { get; set; }
    public double Opacity { get; set; } = 1;
    /// <summary>The clip's crop (set by the Crop controls, shown separately from user masks).</summary>
    public bool IsCrop { get; set; }
    /// <summary>For <see cref="MaskShape.Path"/>: the closed bezier outline.</summary>
    public List<MaskPoint> Points { get; set; } = new();
    public Mask Clone() { var m = (Mask)MemberwiseClone(); m.Points = Points.Select(p => p.Clone()).ToList(); return m; }
}

// ====================================================================== text, shapes, particles

public enum TextAlign { Left, Center, Right }
public enum TextAnimator
{
    None, Typewriter, FadeByCharacter, FadeByWord, SlideUpByLine,
    // Per-letter animators (After Effects text animator style): each letter animates in after the previous one.
    BounceLetters, PopLetters, RotateLetters, BlurLetters, DropLetters,
    /// <summary>Letters bob up and down in a wave for the whole clip.</summary>
    WaveLoop,
    // More per-letter intros.
    ZoomLetters, SlideLetters,
    // More loops (play for the whole clip).
    FloatLoop, SwayLoop, PulseLoop,
}

public sealed class TextLayer
{
    public string Text { get; set; } = "Your text";
    public string Font { get; set; } = "Segoe UI";
    public double Size { get; set; } = 96;
    public string Color { get; set; } = "#FFFFFF";
    public bool Bold { get; set; } = true;
    public bool Italic { get; set; }
    public TextAlign Align { get; set; } = TextAlign.Center;
    public double OutlineWidth { get; set; }
    public string OutlineColor { get; set; } = "#000000";
    public bool Shadow { get; set; } = true;
    /// <summary>Box behind the text, e.g. "#99000000". Null = none.</summary>
    public string? Background { get; set; }
    public TextAnimator Animator { get; set; } = TextAnimator.None;
    /// <summary>How long the animator takes to reveal the whole text.</summary>
    public long AnimatorDuration { get; set; } = Flicks.PerSecond;
    /// <summary>Bends the text along an arc: −100…100 (100 = a half circle, positive = smile, negative = frown).</summary>
    public double Curve { get; set; }
    /// <summary>Extra space between letters, in % of the size.</summary>
    public double Tracking { get; set; }
    /// <summary>Characters drawn in <see cref="HighlightColor"/> (karaoke captions). Length 0 = none.</summary>
    public int HighlightStart { get; set; }
    public int HighlightLength { get; set; }
    public string HighlightColor { get; set; } = "#FFE14D";
    public TextLayer Clone() => (TextLayer)MemberwiseClone();
}

public enum ShapeType { Rectangle, RoundedRectangle, Ellipse, Polygon, Star, Heart, Arrow }

public sealed class ShapeLayer
{
    public ShapeType Type { get; set; } = ShapeType.RoundedRectangle;
    public double Width { get; set; } = 600;
    public double Height { get; set; } = 340;
    public double CornerRadius { get; set; } = 40;
    public string? Fill { get; set; } = "#4C9AFF";
    /// <summary>Second fill colour: when set, the fill is a linear gradient from Fill to Fill2.</summary>
    public string? Fill2 { get; set; }
    /// <summary>Gradient direction in degrees (0 = top to bottom… 90 = left to right).</summary>
    public double GradientAngle { get; set; } = 90;
    /// <summary>Polygon sides or star points.</summary>
    public int Points { get; set; } = 5;
    /// <summary>Star inner radius as a fraction of the outer one.</summary>
    public double InnerRatio { get; set; } = 0.45;
    public double StrokeWidth { get; set; }
    public string StrokeColor { get; set; } = "#FFFFFF";
    /// <summary>Trim paths: only the stroke between these fractions of the outline is drawn.</summary>
    public double TrimStart { get; set; }
    public double TrimEnd { get; set; } = 1;
    /// <summary>Repeater: number of copies and the offset/rotation/scale step between them.</summary>
    public int Copies { get; set; } = 1;
    public double CopyOffsetX { get; set; } = 120;
    public double CopyOffsetY { get; set; }
    public double CopyRotation { get; set; }
    public double CopyScale { get; set; } = 1;
    public ShapeLayer Clone() => (ShapeLayer)MemberwiseClone();
}

public enum ParticlePreset { Snow, Sparks, Dust, Confetti, Bubbles, Rain, Fire, Smoke, Stars, Leaves, Embers }

public sealed class ParticleLayer
{
    public ParticlePreset Preset { get; set; } = ParticlePreset.Snow;
    /// <summary>Particles born per second.</summary>
    public double Rate { get; set; } = 60;
    /// <summary>Size multiplier.</summary>
    public double Size { get; set; } = 1;
    /// <summary>Speed multiplier.</summary>
    public double Speed { get; set; } = 1;
    public int Seed { get; set; } = 1;
    public ParticleLayer Clone() => (ParticleLayer)MemberwiseClone();
}
