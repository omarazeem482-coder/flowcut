using System.Collections.Concurrent;
using System.Globalization;
using FlowCut.Core.Model;

namespace FlowCut.Core.Rendering;

/// <summary>
/// CPU implementations of every effect. Each works on a straight-alpha BGRA frame in place
/// (or returns a new frame) and is parallel by row. Sizes are given in canvas pixels and
/// converted with <c>srcPerSeqPx</c> so results look the same at any preview resolution.
/// </summary>
public static partial class EffectEngine
{
    private static void ApplyLut8(BgraFrame f, byte[] lut)
    {
        var d = f.Data;
        Parallel.For(0, f.Height, y =>
        {
            for (int i = y * f.Stride, e = i + f.Stride; i < e; i += 4) { d[i] = lut[d[i]]; d[i + 1] = lut[d[i + 1]]; d[i + 2] = lut[d[i + 2]]; }
        });
    }

    public static void Levels(BgraFrame f, double inB, double inW, double gamma, double outB, double outW)
    {
        var lut = new byte[256];
        double range = Math.Max(1, inW - inB), ig = 1 / Math.Max(0.01, gamma);
        for (int i = 0; i < 256; i++)
        {
            double u = Math.Clamp((i - inB) / range, 0, 1);
            lut[i] = (byte)Math.Clamp(Math.Round(outB + Math.Pow(u, ig) * (outW - outB)), 0, 255);
        }
        ApplyLut8(f, lut);
    }

    private static void Gradient(BgraFrame f, ResolvedEffect e)
    {
        double a = e["angle"] * Math.PI / 180, dx = Math.Sin(a), dy = -Math.Cos(a); // 90° = left → right
        double half = (Math.Abs(dx) * f.Width + Math.Abs(dy) * f.Height) / 2;
        double cx = f.Width / 2.0, cy = f.Height / 2.0, amt = e["amount"];
        double r1 = e["r1"], g1 = e["g1"], b1 = e["b1"], r2 = e["r2"], g2 = e["g2"], b2 = e["b2"];
        var d = f.Data;
        Parallel.For(0, f.Height, y =>
        {
            for (int x = 0; x < f.Width; x++)
            {
                double u = Math.Clamp(((x + 0.5 - cx) * dx + (y + 0.5 - cy) * dy) / (2 * half) + 0.5, 0, 1);
                int i = y * f.Stride + x * 4;
                d[i] = (byte)(d[i] + ((b1 + (b2 - b1) * u) - d[i]) * amt);
                d[i + 1] = (byte)(d[i + 1] + ((g1 + (g2 - g1) * u) - d[i + 1]) * amt);
                d[i + 2] = (byte)(d[i + 2] + ((r1 + (r2 - r1) * u) - d[i + 2]) * amt);
            }
        });
    }

    /// <summary>Smooth 2D value noise in −1..1.</summary>
    public static double Noise2(double x, double y, int seed)
    {
        int ix = (int)Math.Floor(x), iy = (int)Math.Floor(y);
        double fx = x - ix, fy = y - iy;
        fx = fx * fx * (3 - 2 * fx); fy = fy * fy * (3 - 2 * fy);
        double a = Noise.Hash2(ix, iy, seed), b = Noise.Hash2(ix + 1, iy, seed), c = Noise.Hash2(ix, iy + 1, seed), d = Noise.Hash2(ix + 1, iy + 1, seed);
        return a + (b - a) * fx + (c - a) * fy + (a - b - c + d) * fx * fy;
    }

    private static double Fbm(double x, double y, int octaves, double evo)
    {
        double sum = 0, amp = 1, norm = 0;
        for (int o = 0; o < octaves; o++)
        {
            // Evolution blends between two noise fields so it flows instead of jumping.
            double e = evo * (1 + o * 0.5), ef = e - Math.Floor(e);
            int s0 = (int)Math.Floor(e) * 7 + o * 131;
            double n = Noise2(x, y, s0) * (1 - ef) + Noise2(x, y, s0 + 7) * ef;
            sum += n * amp; norm += amp; amp *= 0.5; x *= 2.03; y *= 2.03;
        }
        return sum / norm;
    }

    private static void FractalNoise(BgraFrame f, double scale, int octaves, double contrast, double evo, double amount)
    {
        var d = f.Data;
        scale = Math.Max(1, scale);
        Parallel.For(0, f.Height, y =>
        {
            for (int x = 0; x < f.Width; x++)
            {
                double v = Math.Clamp(Fbm(x / scale, y / scale, Math.Clamp(octaves, 1, 8), evo) * contrast * 1.4 * 0.5 + 0.5, 0, 1) * 255;
                int i = y * f.Stride + x * 4;
                d[i] = (byte)(d[i] + (v - d[i]) * amount); d[i + 1] = (byte)(d[i + 1] + (v - d[i + 1]) * amount); d[i + 2] = (byte)(d[i + 2] + (v - d[i + 2]) * amount);
            }
        });
    }

    private static BgraFrame Turbulent(BgraFrame s, double amount, double size, double evo)
    {
        if (amount < 0.1) return s;
        var o = new BgraFrame(s.Width, s.Height) { IsOpaque = s.IsOpaque };
        size = Math.Max(1, size);
        Parallel.For(0, s.Height, y =>
        {
            for (int x = 0; x < s.Width; x++)
            {
                double ox = Fbm(x / size, y / size, 3, evo) * amount, oy = Fbm(x / size + 31.7, y / size + 17.3, 3, evo) * amount;
                int sx = Math.Clamp((int)Math.Round(x + ox), 0, s.Width - 1), sy = Math.Clamp((int)Math.Round(y + oy), 0, s.Height - 1);
                Buffer.BlockCopy(s.Data, sy * s.Stride + sx * 4, o.Data, y * o.Stride + x * 4, 4);
            }
        });
        return o;
    }

    /// <summary>
    /// Runs a custom pixel shader on a frame (set by the app, which compiles HLSL for the graphics card).
    /// Arguments: frame, shader code, time (s), amount, param1, param2. Null result = leave the frame as is.
    /// </summary>
    public static Func<BgraFrame, string, double, double, double, double, BgraFrame?>? ShaderHost { get; set; }

    public static BgraFrame Apply(BgraFrame f, IReadOnlyList<ResolvedEffect> effects, double srcPerSeqPx, Layer layer, CompositeContext ctx)
    {
        double t = ctx.TimeSeconds;
        foreach (var e in effects)
        {
            f.IsOpaque &= e.Type is not (EffectType.ChromaKey or EffectType.LumaKey);
            switch (e.Type)
            {
                case EffectType.GaussianBlur: GaussianBlur(f, e["radius"] * srcPerSeqPx); break;
                case EffectType.DirectionalBlur: f = DirectionalBlur(f, e["angle"], e["length"] * srcPerSeqPx); break;
                case EffectType.RadialBlur: f = RadialBlur(f, e["amount"], e["centerX"], e["centerY"]); break;
                case EffectType.Glow: Glow(f, e["threshold"], e["radius"] * srcPerSeqPx, e["intensity"]); break;
                case EffectType.Sharpen: Sharpen(f, e["amount"]); break;
                case EffectType.ChromaticAberration: f = Chromatic(f, e["amount"] * srcPerSeqPx, e["angle"]); break;
                case EffectType.Vhs: f = Vhs(f, e["amount"], t, srcPerSeqPx); break;
                case EffectType.FilmGrain: Grain(f, e["amount"], Math.Max(1, e["size"] * srcPerSeqPx), t); break;
                case EffectType.WaveWarp: f = Wave(f, e["amplitude"] * srcPerSeqPx, e["wavelength"] * srcPerSeqPx, e["speed"], t); break;
                case EffectType.Vignette: Vignette(f, e["amount"], e["size"], e["softness"]); break;
                case EffectType.LensFlare: LensFlare(f, e["x"], e["y"], e["intensity"], e["size"]); break;
                case EffectType.ColorCorrect: ColorCorrect(f, e); break;
                case EffectType.ColorWheels: Wheels(f, e); break;
                case EffectType.Curves: Curves(f, e); break;
                case EffectType.HslSecondary: Hsl(f, e["hue"], e["range"], e["hueShift"], e["saturation"], e["lightness"]); break;
                case EffectType.Levels: Levels(f, e["inBlack"], e["inWhite"], e["gamma"], e["outBlack"], e["outWhite"]); break;
                case EffectType.Exposure:
                {
                    double gain = Math.Pow(2, e["stops"]), off = e["offset"], ig = 1 / Math.Max(0.05, e["gamma"]);
                    var exp = new byte[256];
                    for (int i = 0; i < 256; i++)
                    {
                        double lin = Math.Pow(i / 255.0, 2.2) * gain + off; // work in (approximately) linear light
                        exp[i] = (byte)Math.Clamp(Math.Round(Math.Pow(Math.Max(0, lin), 1 / 2.2 * ig) * 255), 0, 255);
                    }
                    ApplyLut8(f, exp);
                    break;
                }
                case EffectType.BlackWhite:
                {
                    float a = (float)e["amount"], k = (float)e["contrast"];
                    PerPixel(f, (ref float r, ref float g, ref float b) =>
                    {
                        float l = Math.Clamp((0.2126f * r + 0.7152f * g + 0.0722f * b - 128) * k + 128, 0, 255);
                        r += (l - r) * a; g += (l - g) * a; b += (l - b) * a;
                    });
                    break;
                }
                case EffectType.Tint:
                {
                    float tr = (float)e["r"], tg = (float)e["g"], tb = (float)e["b"], a = (float)e["amount"];
                    PerPixel(f, (ref float r, ref float g, ref float b) =>
                    {
                        float l = (0.2126f * r + 0.7152f * g + 0.0722f * b) / 255f; // black stays black, white becomes the tint
                        r += (tr * l - r) * a; g += (tg * l - g) * a; b += (tb * l - b) * a;
                    });
                    break;
                }
                case EffectType.Fill:
                {
                    float fr = (float)e["r"], fg = (float)e["g"], fb = (float)e["b"], a = (float)e["amount"];
                    PerPixel(f, (ref float r, ref float g, ref float b) => { r += (fr - r) * a; g += (fg - g) * a; b += (fb - b) * a; });
                    break;
                }
                case EffectType.GradientRamp: Gradient(f, e); break;
                case EffectType.FractalNoise: FractalNoise(f, e["scale"] * srcPerSeqPx, (int)e["complexity"], e["contrast"], t * e["evolution"], e["amount"]); break;
                case EffectType.TurbulentDisplace: f = Turbulent(f, e["amount"] * srcPerSeqPx, e["size"] * srcPerSeqPx, t * e["speed"]); break;
                case EffectType.PosterizeTime: break; // handled by the evaluator (it holds the layer's time)
                case EffectType.CustomShader:
                    if (!string.IsNullOrWhiteSpace(e.Shader) && ShaderHost?.Invoke(f, e.Shader!, t, e["amount"], e["param1"], e["param2"]) is { } shaded) f = shaded;
                    break;
                case EffectType.Lut: if (e.LutPath != null && CubeLut.Load(e.LutPath) is { } lut) ApplyLut(f, lut, e["intensity"]); break;
                case EffectType.ChromaKey: ChromaKey(f, e["keyR"], e["keyG"], e["keyB"], e["tolerance"], e["softness"], e["spill"]); break;
                case EffectType.LumaKey: LumaKey(f, e["threshold"], e["softness"], e["invert"] >= 0.5); break;
                case EffectType.Invert: PerPixel(f, (ref float r, ref float g, ref float b) => { float a = (float)e["amount"]; r += (255 - 2 * r) * a; g += (255 - 2 * g) * a; b += (255 - 2 * b) * a; }); break;
                case EffectType.Mosaic: Mosaic(f, Math.Max(1, (int)Math.Round(e["size"] * srcPerSeqPx))); break;
                default: f = More(f, e, srcPerSeqPx, t); break;
            }
        }
        return f;
    }

    // ------------------------------------------------------------------ helpers

    private delegate void Px(ref float r, ref float g, ref float b);

    private static void PerPixel(BgraFrame f, Px fn)
    {
        Parallel.For(0, f.Height, y =>
        {
            var row = f.Data.AsSpan(y * f.Stride, f.Stride);
            for (int i = 0; i < row.Length; i += 4)
            {
                float b = row[i], g = row[i + 1], r = row[i + 2];
                fn(ref r, ref g, ref b);
                row[i] = C(b); row[i + 1] = C(g); row[i + 2] = C(r);
            }
        });
    }

    private static byte C(float v) => (byte)Math.Clamp((int)(v + 0.5f), 0, 255);
    private static float Luma(float r, float g, float b) => 0.2126f * r + 0.7152f * g + 0.0722f * b;

    private static void BilinearAt(BgraFrame s, double x, double y, out float b, out float g, out float r, out float a)
    {
        x = Math.Clamp(x, 0, s.Width - 1); y = Math.Clamp(y, 0, s.Height - 1);
        int x0 = (int)x, y0 = (int)y, x1 = Math.Min(x0 + 1, s.Width - 1), y1 = Math.Min(y0 + 1, s.Height - 1);
        float fx = (float)(x - x0), fy = (float)(y - y0);
        int i00 = y0 * s.Stride + x0 * 4, i10 = y0 * s.Stride + x1 * 4, i01 = y1 * s.Stride + x0 * 4, i11 = y1 * s.Stride + x1 * 4;
        float L(int o) => (s.Data[i00 + o] * (1 - fx) + s.Data[i10 + o] * fx) * (1 - fy) + (s.Data[i01 + o] * (1 - fx) + s.Data[i11 + o] * fx) * fy;
        b = L(0); g = L(1); r = L(2); a = L(3);
    }

    // ------------------------------------------------------------------ blurs

    /// <summary>Gaussian approximated by three box blurs (accurate to a few percent).</summary>
    public static void GaussianBlur(BgraFrame f, double sigmaPx)
    {
        if (sigmaPx < 0.3) return;
        var boxes = BoxesForGauss(sigmaPx, 3);
        var tmp = new byte[f.Data.Length];
        foreach (var r in boxes)
        {
            BoxH(f.Data, tmp, f.Width, f.Height, f.Stride, (r - 1) / 2);
            BoxV(tmp, f.Data, f.Width, f.Height, f.Stride, (r - 1) / 2);
        }
    }

    private static int[] BoxesForGauss(double sigma, int n)
    {
        double wIdeal = Math.Sqrt(12 * sigma * sigma / n + 1);
        int wl = (int)Math.Floor(wIdeal); if (wl % 2 == 0) wl--;
        int wu = wl + 2;
        double mIdeal = (12 * sigma * sigma - n * wl * wl - 4 * n * wl - 3 * n) / (-4 * wl - 4);
        int m = (int)Math.Round(mIdeal);
        return Enumerable.Range(0, n).Select(i => i < m ? wl : wu).ToArray();
    }

    private static void BoxH(byte[] src, byte[] dst, int w, int h, int stride, int r)
    {
        if (r <= 0) { Buffer.BlockCopy(src, 0, dst, 0, h * stride); return; }
        float inv = 1f / (2 * r + 1);
        Parallel.For(0, h, y =>
        {
            int row = y * stride;
            Span<float> acc = stackalloc float[4];
            for (int c = 0; c < 4; c++)
            {
                float sum = 0;
                for (int x = -r - 1; x < r; x++) sum += src[row + Math.Clamp(x, 0, w - 1) * 4 + c];
                for (int x = 0; x < w; x++)
                {
                    sum += src[row + Math.Min(x + r, w - 1) * 4 + c] - src[row + Math.Max(x - r - 1, 0) * 4 + c];
                    dst[row + x * 4 + c] = (byte)(sum * inv + 0.5f);
                }
            }
        });
    }

    private static void BoxV(byte[] src, byte[] dst, int w, int h, int stride, int r)
    {
        if (r <= 0) { Buffer.BlockCopy(src, 0, dst, 0, h * stride); return; }
        float inv = 1f / (2 * r + 1);
        Parallel.For(0, w, x =>
        {
            for (int c = 0; c < 4; c++)
            {
                int col = x * 4 + c;
                float sum = 0;
                for (int y = -r - 1; y < r; y++) sum += src[Math.Clamp(y, 0, h - 1) * stride + col];
                for (int y = 0; y < h; y++)
                {
                    sum += src[Math.Min(y + r, h - 1) * stride + col] - src[Math.Max(y - r - 1, 0) * stride + col];
                    dst[y * stride + col] = (byte)(sum * inv + 0.5f);
                }
            }
        });
    }

    public static BgraFrame DirectionalBlur(BgraFrame s, double angleDeg, double lengthPx)
    {
        if (lengthPx < 1) return s;
        var d = new BgraFrame(s.Width, s.Height) { IsOpaque = s.IsOpaque };
        double ang = angleDeg * Math.PI / 180, dx = Math.Cos(ang), dy = Math.Sin(ang);
        int n = Math.Clamp((int)Math.Ceiling(lengthPx), 2, 64);
        Parallel.For(0, s.Height, y =>
        {
            for (int x = 0; x < s.Width; x++)
            {
                float sb = 0, sg = 0, sr = 0, sa = 0;
                for (int k = 0; k < n; k++)
                {
                    double o = (k / (double)(n - 1) - 0.5) * lengthPx;
                    BilinearAt(s, x + dx * o, y + dy * o, out float b, out float g, out float r, out float a);
                    sb += b; sg += g; sr += r; sa += a;
                }
                int i = y * d.Stride + x * 4;
                d.Data[i] = C(sb / n); d.Data[i + 1] = C(sg / n); d.Data[i + 2] = C(sr / n); d.Data[i + 3] = C(sa / n);
            }
        });
        return d;
    }

    public static BgraFrame RadialBlur(BgraFrame s, double amount, double cx, double cy)
    {
        if (amount <= 0.001) return s;
        var d = new BgraFrame(s.Width, s.Height) { IsOpaque = s.IsOpaque };
        double ox = cx * s.Width, oy = cy * s.Height;
        const int n = 24;
        Parallel.For(0, s.Height, y =>
        {
            for (int x = 0; x < s.Width; x++)
            {
                float sb = 0, sg = 0, sr = 0, sa = 0;
                for (int k = 0; k < n; k++)
                {
                    double sc = 1 - amount * k / n;
                    BilinearAt(s, ox + (x - ox) * sc, oy + (y - oy) * sc, out float b, out float g, out float r, out float a);
                    sb += b; sg += g; sr += r; sa += a;
                }
                int i = y * d.Stride + x * 4;
                d.Data[i] = C(sb / n); d.Data[i + 1] = C(sg / n); d.Data[i + 2] = C(sr / n); d.Data[i + 3] = C(sa / n);
            }
        });
        return d;
    }

    // ------------------------------------------------------------------ light and detail

    public static void Glow(BgraFrame f, double threshold, double radiusPx, double intensity)
    {
        var bright = new BgraFrame(f.Width, f.Height);
        float th = (float)threshold * 255;
        Parallel.For(0, f.Height, y =>
        {
            for (int i = y * f.Stride; i < (y + 1) * f.Stride; i += 4)
            {
                float l = Luma(f.Data[i + 2], f.Data[i + 1], f.Data[i]);
                float k = l <= th ? 0 : (l - th) / Math.Max(1, 255 - th);
                bright.Data[i] = (byte)(f.Data[i] * k); bright.Data[i + 1] = (byte)(f.Data[i + 1] * k); bright.Data[i + 2] = (byte)(f.Data[i + 2] * k); bright.Data[i + 3] = 255;
            }
        });
        GaussianBlur(bright, Math.Max(0.5, radiusPx / 2));
        float it = (float)intensity;
        Parallel.For(0, f.Height, y =>
        {
            for (int i = y * f.Stride; i < (y + 1) * f.Stride; i += 4)
                for (int c = 0; c < 3; c++) f.Data[i + c] = C(f.Data[i + c] + bright.Data[i + c] * it);
        });
    }

    public static void Sharpen(BgraFrame f, double amount)
    {
        if (amount <= 0) return;
        var blur = f.Copy();
        GaussianBlur(blur, 1.2);
        float a = (float)amount;
        Parallel.For(0, f.Height, y =>
        {
            for (int i = y * f.Stride; i < (y + 1) * f.Stride; i += 4)
                for (int c = 0; c < 3; c++) f.Data[i + c] = C(f.Data[i + c] + (f.Data[i + c] - blur.Data[i + c]) * a);
        });
    }

    public static void Vignette(BgraFrame f, double amount, double size, double softness)
    {
        double cx = f.Width / 2.0, cy = f.Height / 2.0, rmax = Math.Sqrt(cx * cx + cy * cy);
        Parallel.For(0, f.Height, y =>
        {
            for (int x = 0; x < f.Width; x++)
            {
                double d = Math.Sqrt((x - cx) * (x - cx) + (y - cy) * (y - cy)) / rmax;
                double v = Math.Clamp((d - size * 0.7) / Math.Max(0.01, softness), 0, 1);
                float k = (float)(1 - amount * v * v);
                int i = y * f.Stride + x * 4;
                f.Data[i] = C(f.Data[i] * k); f.Data[i + 1] = C(f.Data[i + 1] * k); f.Data[i + 2] = C(f.Data[i + 2] * k);
            }
        });
    }

    public static void LensFlare(BgraFrame f, double fxN, double fyN, double intensity, double size)
    {
        double lx = fxN * f.Width, ly = fyN * f.Height, cx = f.Width / 2.0, cy = f.Height / 2.0;
        double R = size * Math.Max(f.Width, f.Height);
        // Main bloom plus three "ghosts" mirrored through the centre.
        var spots = new (double x, double y, double r, float cr, float cg, float cb, double k)[]
        {
            (lx, ly, R, 255, 240, 210, 1.0),
            (cx + (cx - lx) * 0.4, cy + (cy - ly) * 0.4, R * 0.25, 120, 200, 255, 0.35),
            (cx + (cx - lx) * 0.8, cy + (cy - ly) * 0.8, R * 0.15, 255, 150, 230, 0.3),
            (cx + (cx - lx) * 1.2, cy + (cy - ly) * 1.2, R * 0.35, 160, 255, 190, 0.2),
        };
        Parallel.For(0, f.Height, y =>
        {
            for (int x = 0; x < f.Width; x++)
            {
                float ab = 0, ag = 0, ar = 0;
                foreach (var s in spots)
                {
                    double d = Math.Sqrt((x - s.x) * (x - s.x) + (y - s.y) * (y - s.y)) / s.r;
                    if (d >= 1) continue;
                    float w = (float)(Math.Pow(1 - d, 2.2) * s.k * intensity);
                    ab += s.cb * w; ag += s.cg * w; ar += s.cr * w;
                }
                if (ab + ag + ar <= 0) continue;
                int i = y * f.Stride + x * 4;
                f.Data[i] = C(f.Data[i] + ab); f.Data[i + 1] = C(f.Data[i + 1] + ag); f.Data[i + 2] = C(f.Data[i + 2] + ar);
            }
        });
    }

    // ------------------------------------------------------------------ stylize and distort

    public static BgraFrame Chromatic(BgraFrame s, double px, double angleDeg)
    {
        if (px < 0.25) return s;
        var d = new BgraFrame(s.Width, s.Height) { IsOpaque = s.IsOpaque };
        double ang = angleDeg * Math.PI / 180, ox = Math.Cos(ang) * px, oy = Math.Sin(ang) * px;
        Parallel.For(0, s.Height, y =>
        {
            for (int x = 0; x < s.Width; x++)
            {
                BilinearAt(s, x + ox, y + oy, out _, out _, out float r, out float ar);
                BilinearAt(s, x, y, out _, out float g, out _, out float ag);
                BilinearAt(s, x - ox, y - oy, out float b, out _, out _, out float ab);
                int i = y * d.Stride + x * 4;
                d.Data[i] = C(b); d.Data[i + 1] = C(g); d.Data[i + 2] = C(r); d.Data[i + 3] = C(Math.Max(ar, Math.Max(ag, ab)));
            }
        });
        return d;
    }

    public static BgraFrame Vhs(BgraFrame s, double amount, double t, double scale)
    {
        if (amount <= 0.001) return s;
        var d = Chromatic(s, 4 * amount * scale, 0);
        if (ReferenceEquals(d, s)) d = s.Copy();
        int frame = (int)(t * 30);
        var src = d.Copy();
        Parallel.For(0, d.Height, y =>
        {
            // Horizontal tracking jitter, stronger in a rolling band.
            double band = Math.Exp(-Math.Pow(((y / (double)d.Height) - ((t * 0.3) % 1.2 - 0.1)) * 12, 2));
            double shift = (Noise.Hash2(y / 2, frame, 1) * 2 + band * 18) * amount * scale;
            float scan = y % 2 == 0 ? 1f : 1f - 0.12f * (float)amount;
            for (int x = 0; x < d.Width; x++)
            {
                BilinearAt(src, x + shift, y, out float b, out float g, out float r, out float a);
                float n = (float)(Noise.Hash2(x, y + frame * 7919, 9) * 18 * amount);
                int i = y * d.Stride + x * 4;
                d.Data[i] = C((b + n) * scan); d.Data[i + 1] = C((g + n) * scan); d.Data[i + 2] = C((r + n) * scan); d.Data[i + 3] = C(a);
            }
        });
        return d;
    }

    public static void Grain(BgraFrame f, double amount, double size, double t)
    {
        if (amount <= 0) return;
        int frame = (int)(t * 24), cell = Math.Max(1, (int)Math.Round(size));
        float a = (float)(amount * 70);
        Parallel.For(0, f.Height, y =>
        {
            for (int x = 0; x < f.Width; x++)
            {
                float n = (float)Noise.Hash2(x / cell, y / cell, frame) * a;
                int i = y * f.Stride + x * 4;
                float l = Luma(f.Data[i + 2], f.Data[i + 1], f.Data[i]) / 255f;
                float k = n * (1 - Math.Abs(l - 0.5f)); // grain is strongest in the midtones, like film
                f.Data[i] = C(f.Data[i] + k); f.Data[i + 1] = C(f.Data[i + 1] + k); f.Data[i + 2] = C(f.Data[i + 2] + k);
            }
        });
    }

    public static BgraFrame Wave(BgraFrame s, double amp, double wavelength, double speed, double t)
    {
        if (amp < 0.1) return s;
        var d = new BgraFrame(s.Width, s.Height) { IsOpaque = s.IsOpaque };
        Parallel.For(0, s.Height, y =>
        {
            double off = amp * Math.Sin(2 * Math.PI * (y / Math.Max(1, wavelength) + t * speed));
            for (int x = 0; x < s.Width; x++)
            {
                BilinearAt(s, x + off, y, out float b, out float g, out float r, out float a);
                int i = y * d.Stride + x * 4;
                d.Data[i] = C(b); d.Data[i + 1] = C(g); d.Data[i + 2] = C(r); d.Data[i + 3] = C(a);
            }
        });
        return d;
    }

    public static void Mosaic(BgraFrame f, int block)
    {
        if (block <= 1) return;
        int bw = (f.Width + block - 1) / block;
        Parallel.For(0, (f.Height + block - 1) / block, by =>
        {
            for (int bx = 0; bx < bw; bx++)
            {
                int x0 = bx * block, y0 = by * block, x1 = Math.Min(f.Width, x0 + block), y1 = Math.Min(f.Height, y0 + block);
                long sb = 0, sg = 0, sr = 0, sa = 0, n = 0;
                for (int y = y0; y < y1; y++) for (int x = x0; x < x1; x++) { int i = y * f.Stride + x * 4; sb += f.Data[i]; sg += f.Data[i + 1]; sr += f.Data[i + 2]; sa += f.Data[i + 3]; n++; }
                for (int y = y0; y < y1; y++) for (int x = x0; x < x1; x++) { int i = y * f.Stride + x * 4; f.Data[i] = (byte)(sb / n); f.Data[i + 1] = (byte)(sg / n); f.Data[i + 2] = (byte)(sr / n); f.Data[i + 3] = (byte)(sa / n); }
            }
        });
    }

    // ------------------------------------------------------------------ colour

    public static void ColorCorrect(BgraFrame f, ResolvedEffect e)
    {
        float exp = (float)Math.Pow(2, e["exposure"]), con = (float)(1 + e["contrast"]), sat = (float)(1 + e["saturation"]);
        float temp = (float)e["temperature"], tint = (float)e["tint"], hi = (float)e["highlights"], sh = (float)e["shadows"];
        PerPixel(f, (ref float r, ref float g, ref float b) =>
        {
            r *= exp; g *= exp; b *= exp;
            r *= 1 + 0.2f * temp; b *= 1 - 0.2f * temp; g *= 1 + 0.15f * tint;
            float l = Luma(r, g, b) / 255f;
            float lift = sh * 60 * (1 - l) * (1 - l) + hi * 60 * l * l;
            r += lift; g += lift; b += lift;
            r = (r - 128) * con + 128; g = (g - 128) * con + 128; b = (b - 128) * con + 128;
            float y = Luma(r, g, b);
            r = y + (r - y) * sat; g = y + (g - y) * sat; b = y + (b - y) * sat;
        });
    }

    /// <summary>Lift/gamma/gain per channel (ASC CDL-like).</summary>
    public static void Wheels(BgraFrame f, ResolvedEffect e)
    {
        var lut = new byte[3][];
        string[] ch = { "R", "G", "B" };
        for (int c = 0; c < 3; c++)
        {
            lut[c] = new byte[256];
            double lift = e["lift" + ch[c]], gamma = Math.Max(0.05, e["gamma" + ch[c]]), gain = e["gain" + ch[c]];
            for (int v = 0; v < 256; v++)
            {
                double x = v / 255.0;
                double y = gain * (x + lift * (1 - x));
                y = Math.Pow(Math.Clamp(y, 0, 1), 1 / gamma);
                lut[c][v] = C((float)(y * 255));
            }
        }
        ApplyChannelLuts(f, lut[0], lut[1], lut[2]);
    }

    /// <summary>Five-point master curve (monotone cubic) plus per-channel midtone shifts.</summary>
    public static void Curves(BgraFrame f, ResolvedEffect e)
    {
        double[] xs = { 0, 0.25, 0.5, 0.75, 1 };
        double[] ys = { e["p0"], e["p1"], e["p2"], e["p3"], e["p4"] };
        var master = new byte[256];
        for (int v = 0; v < 256; v++) master[v] = C((float)(MonotoneCubic(xs, ys, v / 255.0) * 255));
        byte[] Ch(double mid)
        {
            var l = new byte[256];
            double g = Math.Pow(2, -mid * 3); // positive shift brightens the channel's midtones
            for (int v = 0; v < 256; v++) l[v] = C((float)(Math.Pow(master[v] / 255.0, g) * 255));
            return l;
        }
        ApplyChannelLuts(f, Ch(e["red"]), Ch(e["green"]), Ch(e["blue"]));
    }

    public static double MonotoneCubic(double[] xs, double[] ys, double x)
    {
        int n = xs.Length;
        if (x <= xs[0]) return ys[0];
        if (x >= xs[n - 1]) return ys[n - 1];
        var d = new double[n - 1];
        var m = new double[n];
        for (int i = 0; i < n - 1; i++) d[i] = (ys[i + 1] - ys[i]) / (xs[i + 1] - xs[i]);
        m[0] = d[0]; m[n - 1] = d[n - 2];
        for (int i = 1; i < n - 1; i++) m[i] = d[i - 1] * d[i] <= 0 ? 0 : (d[i - 1] + d[i]) / 2;
        for (int i = 0; i < n - 1; i++)
        {
            if (d[i] == 0) { m[i] = m[i + 1] = 0; continue; }
            double a = m[i] / d[i], b = m[i + 1] / d[i], s = a * a + b * b;
            if (s > 9) { double t = 3 / Math.Sqrt(s); m[i] = t * a * d[i]; m[i + 1] = t * b * d[i]; }
        }
        int k = 0;
        while (x > xs[k + 1]) k++;
        double h = xs[k + 1] - xs[k], u = (x - xs[k]) / h;
        double h00 = (1 + 2 * u) * (1 - u) * (1 - u), h10 = u * (1 - u) * (1 - u), h01 = u * u * (3 - 2 * u), h11 = u * u * (u - 1);
        return Math.Clamp(h00 * ys[k] + h10 * h * m[k] + h01 * ys[k + 1] + h11 * h * m[k + 1], 0, 1);
    }

    private static void ApplyChannelLuts(BgraFrame f, byte[] r, byte[] g, byte[] b)
    {
        Parallel.For(0, f.Height, y =>
        {
            var row = f.Data.AsSpan(y * f.Stride, f.Stride);
            for (int i = 0; i < row.Length; i += 4) { row[i] = b[row[i]]; row[i + 1] = g[row[i + 1]]; row[i + 2] = r[row[i + 2]]; }
        });
    }

    public static void RgbToHsl(float r, float g, float b, out float h, out float s, out float l)
    {
        float max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
        l = (max + min) / 2;
        if (max - min < 1e-6f) { h = 0; s = 0; return; }
        float d = max - min;
        s = l > 0.5f ? d / (2 - max - min) : d / (max + min);
        h = max == r ? (g - b) / d + (g < b ? 6 : 0) : max == g ? (b - r) / d + 2 : (r - g) / d + 4;
        h *= 60;
    }

    public static void HslToRgb(float h, float s, float l, out float r, out float g, out float b)
    {
        if (s <= 1e-6f) { r = g = b = l; return; }
        float q = l < 0.5f ? l * (1 + s) : l + s - l * s, p = 2 * l - q;
        float Hue(float t) { t = ((t % 1) + 1) % 1; return t < 1f / 6 ? p + (q - p) * 6 * t : t < 0.5f ? q : t < 2f / 3 ? p + (q - p) * (2f / 3 - t) * 6 : p; }
        float hh = h / 360f;
        r = Hue(hh + 1f / 3); g = Hue(hh); b = Hue(hh - 1f / 3);
    }

    /// <summary>Adjusts only colours near a target hue (HSL secondary).</summary>
    public static void Hsl(BgraFrame f, double hue, double range, double shift, double sat, double light)
    {
        PerPixel(f, (ref float r, ref float g, ref float b) =>
        {
            RgbToHsl(r / 255f, g / 255f, b / 255f, out float h, out float s, out float l);
            double dist = Math.Abs(((h - hue) % 360 + 540) % 360 - 180);
            float w = (float)Math.Clamp(1 - dist / Math.Max(1, range), 0, 1) * Math.Min(1, s * 4);
            if (w <= 0) return;
            w = w * w * (3 - 2 * w);
            h += (float)shift * w;
            s = Math.Clamp(s * (1 + (float)sat * w), 0, 1);
            l = Math.Clamp(l + (float)light * 0.5f * w, 0, 1);
            HslToRgb(h, s, l, out float nr, out float ng, out float nb);
            r = nr * 255; g = ng * 255; b = nb * 255;
        });
    }

    public static void ApplyLut(BgraFrame f, CubeLut lut, double intensity)
    {
        float k = (float)Math.Clamp(intensity, 0, 1);
        PerPixel(f, (ref float r, ref float g, ref float b) =>
        {
            lut.Sample(r / 255f, g / 255f, b / 255f, out float lr, out float lg, out float lb);
            r += (lr * 255 - r) * k; g += (lg * 255 - g) * k; b += (lb * 255 - b) * k;
        });
    }

    // ------------------------------------------------------------------ keying

    public static void ChromaKey(BgraFrame f, double kr, double kg, double kb, double tolerance, double softness, double spill)
    {
        // Distance in chroma (Cb/Cr) space ignores brightness, so shadows on the screen still key out.
        static (double cb, double cr) Chroma(double r, double g, double b) => (-0.1146 * r - 0.3854 * g + 0.5 * b, 0.5 * r - 0.4542 * g - 0.0458 * b);
        var (kcb, kcr) = Chroma(kr, kg, kb);
        double tol = tolerance * 0.5, soft = Math.Max(1e-4, softness * 0.5);
        bool greenKey = kg >= kr && kg >= kb;
        Parallel.For(0, f.Height, y =>
        {
            var row = f.Data.AsSpan(y * f.Stride, f.Stride);
            for (int i = 0; i < row.Length; i += 4)
            {
                double b = row[i] / 255.0, g = row[i + 1] / 255.0, r = row[i + 2] / 255.0;
                var (cb, cr) = Chroma(r, g, b);
                double d = Math.Sqrt((cb - kcb) * (cb - kcb) + (cr - kcr) * (cr - kcr));
                double a = Math.Clamp((d - tol) / soft, 0, 1);
                row[i + 3] = (byte)(row[i + 3] * a);
                if (spill > 0)
                {
                    // Pull the key colour's dominant channel down to its neighbours' average (removes green fringes).
                    if (greenKey) { double lim = (r + b) / 2; if (g > lim) g -= (g - lim) * spill; }
                    else { double lim = (r + g) / 2; if (b > lim) b -= (b - lim) * spill; }
                    row[i] = C((float)(b * 255)); row[i + 1] = C((float)(g * 255));
                }
            }
        });
    }

    public static void LumaKey(BgraFrame f, double threshold, double softness, bool invert)
    {
        double soft = Math.Max(1e-4, softness);
        Parallel.For(0, f.Height, y =>
        {
            var row = f.Data.AsSpan(y * f.Stride, f.Stride);
            for (int i = 0; i < row.Length; i += 4)
            {
                double l = Luma(row[i + 2], row[i + 1], row[i]) / 255.0;
                double a = invert ? Math.Clamp((1 - threshold - l) / soft, 0, 1) : Math.Clamp((l - threshold) / soft, 0, 1);
                row[i + 3] = (byte)(row[i + 3] * a);
            }
        });
    }
}

/// <summary>A 3D colour lookup table from a .cube file (Resolve/Premiere/LUT packs).</summary>
public sealed class CubeLut
{
    private static readonly ConcurrentDictionary<string, CubeLut?> Cache = new(StringComparer.OrdinalIgnoreCase);

    public int Size { get; private init; }
    public float[] Data { get; private init; } = Array.Empty<float>(); // r fastest, then g, then b; 3 floats each
    public float[] DomainMin { get; private init; } = { 0, 0, 0 };
    public float[] DomainMax { get; private init; } = { 1, 1, 1 };

    public static CubeLut? Load(string path) => Cache.GetOrAdd(path, p =>
    {
        try { return Parse(File.ReadAllText(p)); } catch (Exception) { return null; }
    });

    public static CubeLut Parse(string text)
    {
        int size = 0;
        float[] min = { 0, 0, 0 }, max = { 1, 1, 1 };
        var vals = new List<float>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            switch (parts[0].ToUpperInvariant())
            {
                case "LUT_3D_SIZE": size = int.Parse(parts[1], CultureInfo.InvariantCulture); continue;
                case "DOMAIN_MIN": min = parts.Skip(1).Select(p => float.Parse(p, CultureInfo.InvariantCulture)).ToArray(); continue;
                case "DOMAIN_MAX": max = parts.Skip(1).Select(p => float.Parse(p, CultureInfo.InvariantCulture)).ToArray(); continue;
                case "TITLE": case "LUT_1D_SIZE": case "LUT_3D_INPUT_RANGE": continue;
            }
            if (parts.Length == 3 && float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var r))
            {
                vals.Add(r);
                vals.Add(float.Parse(parts[1], CultureInfo.InvariantCulture));
                vals.Add(float.Parse(parts[2], CultureInfo.InvariantCulture));
            }
        }
        if (size < 2 || vals.Count != size * size * size * 3) throw new InvalidDataException($"Not a valid 3D .cube LUT (size {size}, {vals.Count / 3} entries).");
        return new CubeLut { Size = size, Data = vals.ToArray(), DomainMin = min, DomainMax = max };
    }

    /// <summary>Trilinear lookup; inputs and outputs 0..1.</summary>
    public void Sample(float r, float g, float b, out float or, out float og, out float ob)
    {
        float N = Size - 1;
        float fr = Math.Clamp((r - DomainMin[0]) / (DomainMax[0] - DomainMin[0]), 0, 1) * N;
        float fg = Math.Clamp((g - DomainMin[1]) / (DomainMax[1] - DomainMin[1]), 0, 1) * N;
        float fb = Math.Clamp((b - DomainMin[2]) / (DomainMax[2] - DomainMin[2]), 0, 1) * N;
        int r0 = Math.Min((int)fr, Size - 2), g0 = Math.Min((int)fg, Size - 2), b0 = Math.Min((int)fb, Size - 2);
        float dr = fr - r0, dg = fg - g0, db = fb - b0;
        or = og = ob = 0;
        for (int k = 0; k < 8; k++)
        {
            int ir = r0 + (k & 1), ig = g0 + ((k >> 1) & 1), ib = b0 + ((k >> 2) & 1);
            float w = ((k & 1) == 1 ? dr : 1 - dr) * (((k >> 1) & 1) == 1 ? dg : 1 - dg) * (((k >> 2) & 1) == 1 ? db : 1 - db);
            int idx = ((ib * Size + ig) * Size + ir) * 3;
            or += Data[idx] * w; og += Data[idx + 1] * w; ob += Data[idx + 2] * w;
        }
    }
}
