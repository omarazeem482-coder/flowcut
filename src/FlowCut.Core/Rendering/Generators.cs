using FlowCut.Core.Model;
using FlowCut.Core.Time;

namespace FlowCut.Core.Rendering;

/// <summary>
/// Draws text layers. Text shaping needs the platform's font engine, so the app supplies
/// a DirectWrite/Win2D implementation; the engine only knows this interface.
/// </summary>
public interface ITextRasterizer
{
    /// <summary>
    /// Renders <paramref name="text"/> centred on a transparent frame of the given size.
    /// <paramref name="scale"/> converts canvas pixels to output pixels; <paramref name="localTime"/>
    /// drives the text animator.
    /// </summary>
    BgraFrame? Render(TextLayer text, int width, int height, double scale, long localTime);
}

/// <summary>Anti-aliased rectangles, rounded rectangles and ellipses with stroke, trim paths and repeater.</summary>
public static class ShapeRasterizer
{
    public static BgraFrame Render(ShapeLayer s, int width, int height, double scale, double trimStart, double trimEnd)
    {
        var f = new BgraFrame(width, height);
        uint fill = s.Fill == null ? 0 : FrameEvaluator.ParseColor(s.Fill);
        uint stroke = FrameEvaluator.ParseColor(s.StrokeColor);
        int copies = Math.Clamp(s.Copies, 1, 64);
        for (int i = 0; i < copies; i++)
        {
            // Copy i: offset, rotation and scale accumulate like After Effects' repeater (centred on the canvas).
            double ox = (i - (copies - 1) / 2.0) * s.CopyOffsetX * scale, oy = (i - (copies - 1) / 2.0) * s.CopyOffsetY * scale;
            double rot = i * s.CopyRotation * Math.PI / 180, sc = Math.Pow(s.CopyScale, i) * scale;
            DrawOne(f, s, fill, stroke, width / 2.0 + ox, height / 2.0 + oy, rot, sc, trimStart, trimEnd);
        }
        return f;
    }

    private static void DrawOne(BgraFrame f, ShapeLayer s, uint fill, uint stroke, double cx, double cy, double rot, double sc, double t0, double t1)
    {
        double hw = s.Width * sc / 2, hh = s.Height * sc / 2, sw = s.StrokeWidth * sc;
        double rad = s.Type switch { ShapeType.RoundedRectangle => Math.Min(s.CornerRadius * sc, Math.Min(hw, hh)), _ => 0 };
        double reach = Math.Sqrt(hw * hw + hh * hh) + sw + 2;
        int x0 = Math.Max(0, (int)(cx - reach)), x1 = Math.Min(f.Width, (int)(cx + reach) + 1);
        int y0 = Math.Max(0, (int)(cy - reach)), y1 = Math.Min(f.Height, (int)(cy + reach) + 1);
        double cr = Math.Cos(-rot), sr = Math.Sin(-rot);
        bool trimmed = t0 > 0.0001 || t1 < 0.9999;
        // Polygons and stars: outline points on the shape's ellipse, starting at 12 o'clock.
        (double X, double Y)[]? poly = null;
        if (s.Type is ShapeType.Polygon or ShapeType.Star)
        {
            int n = Math.Clamp(s.Points, 3, 64), m = s.Type == ShapeType.Star ? n * 2 : n;
            poly = new (double, double)[m];
            for (int i = 0; i < m; i++)
            {
                double a = i * 2 * Math.PI / m, k = s.Type == ShapeType.Star && (i & 1) == 1 ? Math.Clamp(s.InnerRatio, 0.05, 1) : 1;
                poly[i] = (Math.Sin(a) * hw * k, -Math.Cos(a) * hh * k);
            }
        }
        else if (s.Type == ShapeType.Heart)
        {
            const int n = 72;
            poly = new (double, double)[n];
            for (int i = 0; i < n; i++)
            {
                double a = i * 2 * Math.PI / n;
                double hx = 16 * Math.Pow(Math.Sin(a), 3);
                double hy = 13 * Math.Cos(a) - 5 * Math.Cos(2 * a) - 2 * Math.Cos(3 * a) - Math.Cos(4 * a);
                poly[i] = (hx / 16 * hw, -hy / 17 * hh); // +Y is down; point of the heart at the bottom
            }
        }
        else if (s.Type == ShapeType.Arrow)
        {
            (double, double)[] unit = { (-1, -0.33), (0.2, -0.33), (0.2, -0.66), (1, 0), (0.2, 0.66), (0.2, 0.33), (-1, 0.33) };
            poly = unit.Select(pt => (pt.Item1 * hw, pt.Item2 * hh)).ToArray();
        }
        // Gradient fill colours.
        uint fill2 = s.Fill2 is { Length: > 0 } f2 ? FrameEvaluator.ParseColor(f2) : fill;
        bool grad = fill2 != fill;
        double ga = s.GradientAngle * Math.PI / 180, gdx = Math.Sin(ga), gdy = -Math.Cos(ga), gspan = Math.Max(1, Math.Abs(gdx) * hw * 2 + Math.Abs(gdy) * hh * 2);
        Parallel.For(y0, y1, y =>
        {
            var row = f.Data.AsSpan(y * f.Stride, f.Stride);
            for (int x = x0; x < x1; x++)
            {
                double dx = x + 0.5 - cx, dy = y + 0.5 - cy;
                double px = dx * cr - dy * sr, py = dx * sr + dy * cr;
                double d = poly != null ? PolyDist(px, py, poly) : s.Type == ShapeType.Ellipse ? EllipseDist(px, py, hw, hh) : RoundRectDist(px, py, hw, hh, rad);
                if ((fill >> 24 != 0 || fill2 >> 24 != 0) && !trimmed)
                {
                    float a = (float)Math.Clamp(0.5 - d, 0, 1);
                    if (a > 0) Over(row, x * 4, grad ? Lerp(fill, fill2, Math.Clamp((px * gdx + py * gdy) / gspan + 0.5, 0, 1)) : fill, a);
                }
                if (sw > 0)
                {
                    float a = (float)Math.Clamp(sw / 2 + 0.5 - Math.Abs(d), 0, 1);
                    if (a > 0 && trimmed)
                    {
                        double u = s.Type is ShapeType.Ellipse or ShapeType.Polygon or ShapeType.Star or ShapeType.Heart or ShapeType.Arrow ? EllipseParam(px, py) : RectParam(px, py, hw, hh);
                        if (u < t0 || u > t1) a = 0;
                    }
                    if (a > 0) Over(row, x * 4, stroke, a);
                }
            }
        });
    }

    /// <summary>Signed distance to a closed polygon (negative inside).</summary>
    private static double PolyDist(double x, double y, (double X, double Y)[] v)
    {
        double d = double.MaxValue; bool inside = false;
        for (int i = 0, j = v.Length - 1; i < v.Length; j = i++)
        {
            double ex = v[i].X - v[j].X, ey = v[i].Y - v[j].Y, wx = x - v[j].X, wy = y - v[j].Y;
            double t = Math.Clamp((wx * ex + wy * ey) / Math.Max(1e-12, ex * ex + ey * ey), 0, 1);
            double bx = wx - ex * t, by = wy - ey * t;
            d = Math.Min(d, bx * bx + by * by);
            if ((v[i].Y > y) != (v[j].Y > y) && x < (v[j].X - v[i].X) * (y - v[i].Y) / (v[j].Y - v[i].Y) + v[i].X) inside = !inside;
        }
        return inside ? -Math.Sqrt(d) : Math.Sqrt(d);
    }

    private static uint Lerp(uint a, uint b, double t)
    {
        uint Ch(int sh) => (uint)Math.Round(((a >> sh) & 0xFF) * (1 - t) + ((b >> sh) & 0xFF) * t) << sh;
        return Ch(24) | Ch(16) | Ch(8) | Ch(0);
    }

    private static double EllipseDist(double x, double y, double a, double b)
    {
        // Good approximation of the signed distance to an ellipse (exact for circles).
        double k0 = Math.Sqrt(x * x / (a * a) + y * y / (b * b));
        double k1 = Math.Sqrt(x * x / (a * a * a * a) + y * y / (b * b * b * b));
        return k1 < 1e-9 ? -Math.Min(a, b) : k0 * (k0 - 1) / k1;
    }

    private static double RoundRectDist(double x, double y, double hw, double hh, double r)
    {
        double qx = Math.Abs(x) - (hw - r), qy = Math.Abs(y) - (hh - r);
        return Math.Sqrt(Math.Max(qx, 0) * Math.Max(qx, 0) + Math.Max(qy, 0) * Math.Max(qy, 0)) + Math.Min(Math.Max(qx, qy), 0) - r;
    }

    /// <summary>0..1 position around the outline, clockwise from 12 o'clock.</summary>
    private static double EllipseParam(double x, double y) => ((Math.Atan2(x, -y) / (2 * Math.PI)) + 1) % 1;

    /// <summary>0..1 position around a rectangle's outline, clockwise from the top centre.</summary>
    private static double RectParam(double x, double y, double hw, double hh)
    {
        double per = 4 * hw + 4 * hh, s;
        if (Math.Abs(y) / hh >= Math.Abs(x) / hw)
            s = y < 0 ? (x >= 0 ? x : per + x)          // top edge (right half, then left half)
                      : hw + 2 * hh + (hw - x);          // bottom edge
        else
            s = x > 0 ? hw + (y + hh)                    // right edge
                      : 3 * hw + 2 * hh + (hh - y);      // left edge
        return (s / per % 1 + 1) % 1;
    }

    private static void Over(Span<byte> row, int i, uint argb, float cov)
    {
        float a = cov * (argb >> 24) / 255f;
        float da = row[i + 3] / 255f, oa = a + da * (1 - a);
        if (oa <= 0) return;
        float Mix(byte s, byte d) => (s * a + d * da * (1 - a)) / oa;
        row[i] = (byte)Math.Clamp(Mix((byte)argb, row[i]) + 0.5f, 0, 255);
        row[i + 1] = (byte)Math.Clamp(Mix((byte)(argb >> 8), row[i + 1]) + 0.5f, 0, 255);
        row[i + 2] = (byte)Math.Clamp(Mix((byte)(argb >> 16), row[i + 2]) + 0.5f, 0, 255);
        row[i + 3] = (byte)Math.Clamp(oa * 255 + 0.5f, 0, 255);
    }

    internal static void Splat(BgraFrame f, double cx, double cy, double radius, uint argb, double opacity, bool square = false, double rot = 0)
    {
        if (radius < 0.3 || opacity <= 0.001) return;
        double reach = radius * 1.5 + 1;
        int x0 = Math.Max(0, (int)(cx - reach)), x1 = Math.Min(f.Width, (int)(cx + reach) + 1);
        int y0 = Math.Max(0, (int)(cy - reach)), y1 = Math.Min(f.Height, (int)(cy + reach) + 1);
        double cr = Math.Cos(rot), sr = Math.Sin(rot);
        for (int y = y0; y < y1; y++)
        {
            var row = f.Data.AsSpan(y * f.Stride, f.Stride);
            for (int x = x0; x < x1; x++)
            {
                double dx = x + 0.5 - cx, dy = y + 0.5 - cy;
                double cov;
                if (square)
                {
                    double px = Math.Abs(dx * cr + dy * sr), py = Math.Abs(-dx * sr + dy * cr);
                    cov = Math.Clamp(radius - px + 0.5, 0, 1) * Math.Clamp(radius * 0.55 - py + 0.5, 0, 1);
                }
                else
                {
                    double d = Math.Sqrt(dx * dx + dy * dy) / radius;
                    cov = d >= 1 ? 0 : (1 - d) * (1 - d) * 1.6; // soft round particle
                }
                if (cov > 0) Over(row, x * 4, argb, (float)Math.Min(1, cov * opacity));
            }
        }
    }
}

/// <summary>
/// Stateless particle systems: each particle's position is a pure function of its seed and age,
/// so any frame can be rendered directly (scrubbing and export give identical results).
/// </summary>
public static class ParticleRenderer
{
    private static readonly uint[] ConfettiColors = { 0xFFFF4D6D, 0xFFFFC83D, 0xFF4CC2FF, 0xFF5BD69B, 0xFFB05CF0, 0xFFFFFFFF };
    private static readonly uint[] LeafColors = { 0xFFC2581E, 0xFFE08A2A, 0xFFB7892A, 0xFF8A6D1E, 0xFF6E8B3D };

    public static BgraFrame Render(ParticleLayer p, int width, int height, double scale, long localTime)
    {
        var f = new BgraFrame(width, height);
        double t = Flicks.ToSeconds(localTime);
        double rate = Math.Clamp(p.Rate, 0, 2000);
        if (rate <= 0) return f;
        double life = p.Preset switch { ParticlePreset.Sparks => 1.6, ParticlePreset.Dust => 8, ParticlePreset.Bubbles => 6, ParticlePreset.Rain => 1.2, ParticlePreset.Fire => 1.5, ParticlePreset.Smoke => 5, ParticlePreset.Stars => 3, ParticlePreset.Leaves => 9, ParticlePreset.Embers => 4, _ => 7 } / Math.Max(0.1, p.Speed);
        long first = (long)Math.Floor((t - life) * rate), last = (long)Math.Floor(t * rate);
        double W = width, H = height, S = scale * p.Size;
        for (long i = Math.Max(first, -(long)(life * rate)); i <= last; i++)
        {
            double born = i / rate, age = t - born;
            if (age < 0 || age > life) continue;
            double r1 = (Noise.Hash(i * 31 + p.Seed) + 1) / 2, r2 = (Noise.Hash(i * 57 + p.Seed * 7) + 1) / 2;
            double r3 = (Noise.Hash(i * 91 + p.Seed * 13) + 1) / 2, r4 = (Noise.Hash(i * 13 + p.Seed * 29) + 1) / 2;
            double u = age / life, sp = p.Speed;
            switch (p.Preset)
            {
                case ParticlePreset.Snow:
                {
                    double x = r1 * W + Math.Sin(age * (0.8 + r3) + r2 * 6.28) * 30 * S;
                    double y = -20 * S + age * (60 + r2 * 80) * sp * scale;
                    if (y > H + 20) continue;
                    ShapeRasterizer.Splat(f, x, y, (2 + r3 * 4) * S, 0xFFFFFFFF, 0.9 * Fade(u));
                    break;
                }
                case ParticlePreset.Sparks:
                {
                    double ang = -Math.PI / 2 + (r1 - 0.5) * 1.6, v = (250 + r2 * 450) * sp * scale;
                    double x = W / 2 + Math.Cos(ang) * v * age, y = H * 0.85 + Math.Sin(ang) * v * age + 0.5 * 600 * scale * age * age;
                    uint col = r3 < 0.5 ? 0xFFFFB347u : 0xFFFFE08Au;
                    ShapeRasterizer.Splat(f, x, y, (1.5 + r4 * 2.5) * S, col, 1 - u);
                    break;
                }
                case ParticlePreset.Dust:
                {
                    double x = r1 * W + Math.Sin(age * 0.3 + r3 * 9) * 60 * S, y = r2 * H + Math.Cos(age * 0.25 + r4 * 9) * 40 * S;
                    ShapeRasterizer.Splat(f, x, y, (1 + r3 * 2) * S, 0xFFFFF4D6, 0.35 * Fade(u));
                    break;
                }
                case ParticlePreset.Confetti:
                {
                    double x = r1 * W + Math.Sin(age * 2 + r2 * 6) * 40 * S, y = -20 * S + age * (120 + r2 * 120) * sp * scale;
                    if (y > H + 20) continue;
                    var col = ConfettiColors[(int)(r3 * ConfettiColors.Length) % ConfettiColors.Length];
                    ShapeRasterizer.Splat(f, x, y, (5 + r4 * 5) * S, col, Fade(u), square: true, rot: age * (3 + r4 * 6));
                    break;
                }
                case ParticlePreset.Bubbles:
                {
                    double x = r1 * W + Math.Sin(age * 1.5 + r2 * 6) * 25 * S, y = H + 30 * S - age * (50 + r2 * 60) * sp * scale;
                    ShapeRasterizer.Splat(f, x, y, (6 + r3 * 14) * S, 0xFFBFE8FF, 0.45 * Fade(u));
                    break;
                }
                case ParticlePreset.Rain:
                {
                    double x = r1 * W + age * 20 * S, y = -20 * S + age * (700 + r2 * 300) * sp * scale;
                    if (y > H + 20) continue;
                    ShapeRasterizer.Splat(f, x, y, (1 + r3) * S, 0xFFBFD8FF, 0.5 * Fade(u), square: true, rot: 1.5);
                    break;
                }
                case ParticlePreset.Fire:
                {
                    double x = r1 * W + Math.Sin(age * 8 + r2 * 6) * 10 * S, y = H + 10 * S - age * (110 + r2 * 130) * sp * scale;
                    uint col = u < 0.3 ? 0xFFFFE08Au : u < 0.6 ? 0xFFFF7A1Au : 0xFFD23C1Au;
                    ShapeRasterizer.Splat(f, x, y, (5 + r3 * 6) * S * (1 - u * 0.6), col, Fade(u));
                    break;
                }
                case ParticlePreset.Smoke:
                {
                    double x = r1 * W + Math.Sin(age * 0.6 + r2 * 6) * 30 * S, y = H + 10 * S - age * (40 + r2 * 40) * sp * scale;
                    ShapeRasterizer.Splat(f, x, y, (4 + age * 12) * S, 0xFF9A9AA2, 0.28 * Fade(u));
                    break;
                }
                case ParticlePreset.Stars:
                {
                    double x = r1 * W, y = r2 * H;
                    double tw = 0.25 + 0.75 * Math.Abs(Math.Sin(age * 3 + r3 * 6.28));
                    ShapeRasterizer.Splat(f, x, y, (1 + r3 * 2.5) * S, r4 < 0.5 ? 0xFFFFFFFFu : 0xFFFFF2B0u, tw * Fade(u));
                    break;
                }
                case ParticlePreset.Leaves:
                {
                    double x = r1 * W + Math.Sin(age * 1.2 + r2 * 6) * 60 * S, y = -20 * S + age * (55 + r2 * 55) * sp * scale;
                    if (y > H + 20) continue;
                    var col = LeafColors[(int)(r3 * LeafColors.Length) % LeafColors.Length];
                    ShapeRasterizer.Splat(f, x, y, (5 + r4 * 5) * S, col, Fade(u), square: true, rot: age * (2 + r4 * 4));
                    break;
                }
                case ParticlePreset.Embers:
                {
                    double x = r1 * W + Math.Sin(age * 2 + r2 * 6) * 20 * S, y = H + 10 * S - age * (60 + r2 * 90) * sp * scale;
                    double flick = 0.6 + 0.4 * Math.Abs(Math.Sin(age * 10 + r3 * 6));
                    ShapeRasterizer.Splat(f, x, y, (1.5 + r4 * 2) * S, r3 < 0.5 ? 0xFFFF7A1Au : 0xFFFFB347u, flick * Fade(u));
                    break;
                }
            }
        }
        return f;
    }

    private static double Fade(double u) => Math.Clamp(Math.Min(u * 8, (1 - u) * 4), 0, 1);
}
