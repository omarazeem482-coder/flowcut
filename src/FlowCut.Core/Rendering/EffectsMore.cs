using FlowCut.Core.Model;

namespace FlowCut.Core.Rendering;

/// <summary>After Effects-style distort, wipe, colour, stylize, light, keying and generate effects.</summary>
public static partial class EffectEngine
{
    private static BgraFrame More(BgraFrame f, ResolvedEffect e, double px, double t)
    {
        double W = f.Width, H = f.Height, diag = Math.Sqrt(W * W + H * H);
        double cx = e.P.ContainsKey("centerX") ? e["centerX"] * W : W / 2, cy = e.P.ContainsKey("centerY") ? e["centerY"] * H : H / 2;
        switch (e.Type)
        {
            // ---------------- distort: each output pixel reads from a moved source position
            case EffectType.Bulge:
            {
                double r = e["radius"] * Math.Min(W, H), a = e["amount"];
                return Warp(f, (x, y) =>
                {
                    double dx = x - cx, dy = y - cy, d = Math.Sqrt(dx * dx + dy * dy);
                    if (d >= r || d < 1e-9) return (x, y);
                    double u = d / r, k = Math.Pow(u, 1 + a * 0.9) / u; // a > 0 bulges out, a < 0 pinches
                    return (cx + dx * k, cy + dy * k);
                });
            }
            case EffectType.Twirl:
            {
                double r = e["radius"] * Math.Min(W, H), ang = e["angle"] * Math.PI / 180;
                return Warp(f, (x, y) =>
                {
                    double dx = x - cx, dy = y - cy, d = Math.Sqrt(dx * dx + dy * dy);
                    if (d >= r) return (x, y);
                    double u = 1 - d / r, th = ang * u * u, c = Math.Cos(th), s = Math.Sin(th);
                    return (cx + dx * c - dy * s, cy + dx * s + dy * c);
                });
            }
            case EffectType.Ripple:
            {
                double wl = Math.Max(1, e["wavelength"] * px), amp = e["amplitude"] * px, ph = t * e["speed"] * 2 * Math.PI;
                return Warp(f, (x, y) =>
                {
                    double dx = x - cx, dy = y - cy, d = Math.Sqrt(dx * dx + dy * dy);
                    if (d < 1e-9) return (x, y);
                    double off = Math.Sin(d / wl * 2 * Math.PI - ph) * amp;
                    return (x + dx / d * off, y + dy / d * off);
                });
            }
            case EffectType.Spherize:
            {
                double r = e["radius"] * Math.Min(W, H), a = e["amount"];
                return Warp(f, (x, y) =>
                {
                    double dx = x - cx, dy = y - cy, d = Math.Sqrt(dx * dx + dy * dy);
                    if (d >= r || d < 1e-9) return (x, y);
                    double u = d / r, sph = Math.Asin(Math.Min(1, u)) / (Math.PI / 2); // reads as if wrapped on a ball
                    double k = (u * (1 - a) + sph * a) / u;
                    return (cx + dx * k, cy + dy * k);
                });
            }
            case EffectType.Mirror:
            {
                double ang = e["angle"] * Math.PI / 180, nx = Math.Cos(ang), ny = Math.Sin(ang);
                return Warp(f, (x, y) =>
                {
                    double d = (x - cx) * nx + (y - cy) * ny;
                    return d > 0 ? (x - 2 * d * nx, y - 2 * d * ny) : (x, y); // the far side shows the near side reflected
                });
            }
            case EffectType.Kaleidoscope:
            {
                int n = Math.Max(2, (int)e["segments"]);
                double seg = 2 * Math.PI / n, rot = e["rotation"] * Math.PI / 180;
                return Warp(f, (x, y) =>
                {
                    double dx = x - cx, dy = y - cy, r = Math.Sqrt(dx * dx + dy * dy), a = Math.Atan2(dy, dx) - rot;
                    a = ((a % seg) + seg) % seg;
                    if (a > seg / 2) a = seg - a;
                    a += rot;
                    return (cx + r * Math.Cos(a), cy + r * Math.Sin(a));
                });
            }
            case EffectType.MotionTile:
            {
                double tx = Math.Max(1, e["tilesX"]), ty = Math.Max(1, e["tilesY"]);
                bool mirror = e["mirror"] >= 0.5;
                return Warp(f, (x, y) =>
                {
                    double u = x / W * tx, v = y / H * ty;
                    int iu = (int)Math.Floor(u), iv = (int)Math.Floor(v);
                    double fu = u - iu, fv = v - iv;
                    if (mirror && (iu & 1) == 1) fu = 1 - fu;
                    if (mirror && (iv & 1) == 1) fv = 1 - fv;
                    return (fu * W, fv * H);
                }, wrap: true);
            }
            case EffectType.Offset:
            {
                double ox = e["shiftX"] * W, oy = e["shiftY"] * H;
                return Warp(f, (x, y) => (((x - ox) % W + W) % W, ((y - oy) % H + H) % H), wrap: true);
            }

            // ---------------- wipes: they cut the layer's alpha
            case EffectType.RadialWipe:
            {
                double c = e["completion"], start = e["start"] * Math.PI / 180, fe = Math.Max(0.5, e["feather"] * px);
                AlphaBy(f, (x, y) =>
                {
                    double a = Math.Atan2(x - cx, -(y - cy)) - start; // clockwise from 12 o'clock
                    a = ((a % (2 * Math.PI)) + 2 * Math.PI) % (2 * Math.PI);
                    double edge = c * 2 * Math.PI, r = Math.Sqrt((x - cx) * (x - cx) + (y - cy) * (y - cy));
                    return Math.Clamp((a - edge) * Math.Max(1, r) / fe + 0.5, 0, 1);
                });
                return f;
            }
            case EffectType.LinearWipe:
            {
                double ang = e["angle"] * Math.PI / 180, dx = Math.Sin(ang), dy = -Math.Cos(ang), fe = Math.Max(0.5, e["feather"] * px);
                double half = (Math.Abs(dx) * W + Math.Abs(dy) * H) / 2, c = e["completion"];
                AlphaBy(f, (x, y) =>
                {
                    double d = (x - W / 2) * dx + (y - H / 2) * dy; // −half … +half across the frame
                    double edge = -half - fe + c * (2 * half + 2 * fe);
                    return Math.Clamp((d - edge) / fe + 0.5, 0, 1);
                });
                return f;
            }
            case EffectType.VenetianBlinds:
            {
                double ang = e["angle"] * Math.PI / 180, dx = Math.Cos(ang), dy = Math.Sin(ang);
                double w = Math.Max(1, e["width"] * px), c = e["completion"], fe = Math.Max(0.5, e["feather"] * px);
                AlphaBy(f, (x, y) =>
                {
                    double d = x * dx + y * dy, ph = ((d % w) + w) % w;
                    return Math.Clamp((ph - c * w) / fe + 0.5, 0, 1);
                });
                return f;
            }

            // ---------------- colour
            case EffectType.HueSaturation:
            {
                double dh = e["hue"], ds = e["saturation"], dl = e["lightness"];
                PerPixel(f, (ref float r, ref float g, ref float b) =>
                {
                    var (h, s, l) = ToHsl(r / 255.0, g / 255.0, b / 255.0);
                    h = (h + dh / 360 + 1) % 1;
                    s = Math.Clamp(ds >= 0 ? s + (1 - s) * ds * s : s * (1 + ds), 0, 1);
                    l = Math.Clamp(dl >= 0 ? l + (1 - l) * dl : l * (1 + dl), 0, 1);
                    var (rr, gg, bb) = FromHsl(h, s, l);
                    r = (float)(rr * 255); g = (float)(gg * 255); b = (float)(bb * 255);
                });
                return f;
            }
            case EffectType.ChannelMixer:
            {
                float rr = (float)e["rr"], rg = (float)e["rg"], rb = (float)e["rb"], gr = (float)e["gr"], gg = (float)e["gg"], gb = (float)e["gb"], br = (float)e["br"], bg = (float)e["bg"], bb = (float)e["bb"];
                PerPixel(f, (ref float r, ref float g, ref float b) =>
                {
                    float r0 = r, g0 = g, b0 = b;
                    r = r0 * rr + g0 * rg + b0 * rb; g = r0 * gr + g0 * gg + b0 * gb; b = r0 * br + g0 * bg + b0 * bb;
                });
                return f;
            }
            case EffectType.Vibrance:
            {
                float v = (float)e["amount"];
                PerPixel(f, (ref float r, ref float g, ref float b) =>
                {
                    float mx = Math.Max(r, Math.Max(g, b)), avg = (r + g + b) / 3, sat = (mx - Math.Min(r, Math.Min(g, b))) / 255f;
                    float k = v * (1 - sat); // boosts dull colours most, leaves vivid ones (and skin) alone
                    r += (r - avg) * k; g += (g - avg) * k; b += (b - avg) * k;
                });
                return f;
            }
            case EffectType.PhotoFilter:
            {
                float fr = (float)e["r"], fg = (float)e["g"], fb = (float)e["b"], dn = (float)e["density"];
                bool keep = e["preserve"] >= 0.5;
                PerPixel(f, (ref float r, ref float g, ref float b) =>
                {
                    float l0 = Luma(r, g, b);
                    r = r * (1 - dn) + r * fr / 255f * dn * 2; g = g * (1 - dn) + g * fg / 255f * dn * 2; b = b * (1 - dn) + b * fb / 255f * dn * 2;
                    if (keep) { float l1 = Math.Max(1, Luma(r, g, b)); r *= l0 / l1; g *= l0 / l1; b *= l0 / l1; }
                });
                return f;
            }
            case EffectType.Posterize:
            {
                float n = Math.Max(2, (float)Math.Round(e["levels"])) - 1;
                PerPixel(f, (ref float r, ref float g, ref float b) => { r = MathF.Round(r / 255 * n) / n * 255; g = MathF.Round(g / 255 * n) / n * 255; b = MathF.Round(b / 255 * n) / n * 255; });
                return f;
            }
            case EffectType.Threshold:
            {
                float lv = (float)e["level"];
                PerPixel(f, (ref float r, ref float g, ref float b) => { float v = Luma(r, g, b) >= lv ? 255 : 0; r = g = b = v; });
                return f;
            }

            // ---------------- stylize
            case EffectType.FindEdges:
            case EffectType.Emboss:
            {
                var s = f.Copy();
                var o = f;
                bool emboss = e.Type == EffectType.Emboss;
                double ang = emboss ? e["angle"] * Math.PI / 180 : 0, relief = emboss ? e["relief"] : 1;
                int ox = (int)Math.Round(Math.Cos(ang)), oy = (int)Math.Round(-Math.Sin(ang));
                float amt = (float)e["amount"];
                bool light = !emboss && e["invert"] >= 0.5;
                Parallel.For(0, f.Height, y =>
                {
                    for (int x = 0; x < f.Width; x++)
                    {
                        float L(int xx, int yy) { xx = Math.Clamp(xx, 0, f.Width - 1); yy = Math.Clamp(yy, 0, f.Height - 1); int k = yy * s.Stride + xx * 4; return Luma(s.Data[k + 2], s.Data[k + 1], s.Data[k]); }
                        float v;
                        if (emboss) v = 128 + (L(x + ox, y + oy) - L(x - ox, y - oy)) * (float)relief;
                        else
                        {
                            float gx = -L(x - 1, y - 1) - 2 * L(x - 1, y) - L(x - 1, y + 1) + L(x + 1, y - 1) + 2 * L(x + 1, y) + L(x + 1, y + 1);
                            float gy = -L(x - 1, y - 1) - 2 * L(x, y - 1) - L(x + 1, y - 1) + L(x - 1, y + 1) + 2 * L(x, y + 1) + L(x + 1, y + 1);
                            v = Math.Min(255, MathF.Sqrt(gx * gx + gy * gy) * 0.5f);
                            if (light) v = 255 - v;
                        }
                        int i = y * o.Stride + x * 4;
                        for (int ch = 0; ch < 3; ch++) o.Data[i + ch] = C(s.Data[i + ch] + (v - s.Data[i + ch]) * amt);
                    }
                });
                return o;
            }
            case EffectType.Stroke:
            {
                // An outline around the layer's shape: grow the alpha, keep the original on top.
                int w = (int)Math.Round(e["width"] * px);
                if (w < 1) return f;
                var grown = DilateAlpha(f, w);
                byte sr = (byte)e["r"], sg = (byte)e["g"], sb = (byte)e["b"];
                float op = (float)e["opacity"];
                var o = new BgraFrame(f.Width, f.Height);
                for (int i = 0; i < o.Data.Length; i += 4)
                {
                    float sa = grown[i / 4] / 255f * op, fa = f.Data[i + 3] / 255f, oa = fa + sa * (1 - fa);
                    if (oa <= 0) continue;
                    o.Data[i] = C((f.Data[i] * fa + sb * sa * (1 - fa)) / oa);
                    o.Data[i + 1] = C((f.Data[i + 1] * fa + sg * sa * (1 - fa)) / oa);
                    o.Data[i + 2] = C((f.Data[i + 2] * fa + sr * sa * (1 - fa)) / oa);
                    o.Data[i + 3] = C(oa * 255);
                }
                return o;
            }
            case EffectType.Strobe:
            {
                double ph = t * e["frequency"]; ph -= Math.Floor(ph);
                if (ph >= e["duty"]) return f;
                float fr = (float)e["r"], fg = (float)e["g"], fb = (float)e["b"], a = (float)e["amount"];
                PerPixel(f, (ref float r, ref float g, ref float b) => { r += (fr - r) * a; g += (fg - g) * a; b += (fb - b) * a; });
                return f;
            }
            case EffectType.LightRays:
            {
                // Bright parts are smeared away from the source point and added back (like Shine / CC Light Rays).
                float th = (float)(e["threshold"] * 255), inten = (float)e["intensity"];
                var bright = new BgraFrame(f.Width, f.Height);
                for (int i = 0; i < f.Data.Length; i += 4)
                {
                    float l = Luma(f.Data[i + 2], f.Data[i + 1], f.Data[i]) * f.Data[i + 3] / 255f;
                    float k = l > th ? (l - th) / Math.Max(1, 255 - th) : 0;
                    bright.Data[i] = C(f.Data[i] * k); bright.Data[i + 1] = C(f.Data[i + 1] * k); bright.Data[i + 2] = C(f.Data[i + 2] * k); bright.Data[i + 3] = 255;
                }
                bright.IsOpaque = true;
                var rays = RadialBlur(bright, Math.Clamp(e["length"], 0, 1), e["centerX"], e["centerY"]);
                for (int i = 0; i < f.Data.Length; i += 4)
                {
                    for (int ch = 0; ch < 3; ch++) f.Data[i + ch] = C(f.Data[i + ch] + rays.Data[i + ch] * inten);
                    f.Data[i + 3] = (byte)Math.Max(f.Data[i + 3], Math.Min(255, (int)(Math.Max(rays.Data[i + 2], Math.Max(rays.Data[i + 1], rays.Data[i])) * inten)));
                }
                return f;
            }
            case EffectType.LightSweep:
            {
                double pos = e["speed"] > 0 ? (t * e["speed"]) % 1 * 2 - 0.5 : e["position"];
                double ang = e["angle"] * Math.PI / 180, dx = Math.Cos(ang), dy = Math.Sin(ang), w = Math.Max(0.005, e["width"]);
                float inten = (float)e["intensity"];
                double span = Math.Abs(dx) * W + Math.Abs(dy) * H;
                Parallel.For(0, f.Height, y =>
                {
                    for (int x = 0; x < f.Width; x++)
                    {
                        double u = ((x - W / 2) * dx + (y - H / 2) * dy) / span + 0.5;
                        double k = Math.Exp(-Math.Pow((u - pos) / w, 2)) * inten * 255;
                        int i = y * f.Stride + x * 4;
                        if (f.Data[i + 3] == 0 || k < 0.5) continue;
                        for (int ch = 0; ch < 3; ch++) f.Data[i + ch] = C(f.Data[i + ch] + k);
                    }
                });
                return f;
            }

            // ---------------- keying
            case EffectType.SpillSuppressor:
            {
                bool green = e["green"] >= 0.5;
                float a = (float)e["amount"];
                PerPixel(f, (ref float r, ref float g, ref float b) =>
                {
                    if (green) { float lim = Math.Max(r, b); if (g > lim) g -= (g - lim) * a; }
                    else { float lim = Math.Max(r, g); if (b > lim) b -= (b - lim) * a; }
                });
                return f;
            }
            case EffectType.MatteChoker:
            {
                int ch = (int)Math.Round(Math.Abs(e["choke"]) * px);
                byte[] alpha = new byte[f.Width * f.Height];
                for (int i = 0; i < alpha.Length; i++) alpha[i] = f.Data[i * 4 + 3];
                if (ch > 0) alpha = e["choke"] > 0 ? Morph(alpha, f.Width, f.Height, ch, erode: true) : Morph(alpha, f.Width, f.Height, ch, erode: false);
                var tmp = new BgraFrame(f.Width, f.Height);
                for (int i = 0; i < alpha.Length; i++) { tmp.Data[i * 4 + 3] = alpha[i]; }
                if (e["softness"] > 0.2) GaussianBlur(tmp, e["softness"] * px);
                for (int i = 0; i < alpha.Length; i++) f.Data[i * 4 + 3] = tmp.Data[i * 4 + 3];
                f.IsOpaque = false;
                return f;
            }

            // ---------------- generate
            case EffectType.FourColorGradient:
            {
                double amt = e["amount"];
                (double R, double G, double B) Col(int n) => (e["r" + n], e["g" + n], e["b" + n]);
                var c1 = Col(1); var c2 = Col(2); var c3 = Col(3); var c4 = Col(4);
                Parallel.For(0, f.Height, y =>
                {
                    double v = (y + 0.5) / H;
                    for (int x = 0; x < f.Width; x++)
                    {
                        double u = (x + 0.5) / W;
                        double Mix(double a, double b, double c, double d) => (a * (1 - u) + b * u) * (1 - v) + (d * (1 - u) + c * u) * v;
                        int i = y * f.Stride + x * 4;
                        f.Data[i + 2] = C(f.Data[i + 2] + (Mix(c1.R, c2.R, c3.R, c4.R) - f.Data[i + 2]) * amt);
                        f.Data[i + 1] = C(f.Data[i + 1] + (Mix(c1.G, c2.G, c3.G, c4.G) - f.Data[i + 1]) * amt);
                        f.Data[i] = C(f.Data[i] + (Mix(c1.B, c2.B, c3.B, c4.B) - f.Data[i]) * amt);
                    }
                });
                return f;
            }
            case EffectType.Checkerboard:
            {
                double size = Math.Max(1, e["size"] * px), amt = e["amount"];
                Parallel.For(0, f.Height, y =>
                {
                    for (int x = 0; x < f.Width; x++)
                    {
                        double v = (((int)(x / size) + (int)(y / size)) & 1) == 0 ? 255 : 0;
                        int i = y * f.Stride + x * 4;
                        for (int ch = 0; ch < 3; ch++) f.Data[i + ch] = C(f.Data[i + ch] + (v - f.Data[i + ch]) * amt);
                    }
                });
                return f;
            }
            case EffectType.Grid:
            {
                double size = Math.Max(2, e["size"] * px), lw = Math.Max(0.5, e["width"] * px), amt = e["amount"];
                byte gr = (byte)e["r"], gg = (byte)e["g"], gb = (byte)e["b"];
                Parallel.For(0, f.Height, y =>
                {
                    for (int x = 0; x < f.Width; x++)
                    {
                        double mx = Math.Min(x % size, size - x % size), my = Math.Min(y % size, size - y % size);
                        double k = Math.Clamp(lw / 2 + 0.5 - Math.Min(mx, my), 0, 1) * amt;
                        if (k <= 0) continue;
                        int i = y * f.Stride + x * 4;
                        f.Data[i] = C(f.Data[i] + (gb - f.Data[i]) * k); f.Data[i + 1] = C(f.Data[i + 1] + (gg - f.Data[i + 1]) * k); f.Data[i + 2] = C(f.Data[i + 2] + (gr - f.Data[i + 2]) * k);
                        f.Data[i + 3] = (byte)Math.Max(f.Data[i + 3], (int)(k * 255));
                    }
                });
                return f;
            }
            case EffectType.Echo: return f; // handled by the evaluator (it draws the layer at earlier times)
            case EffectType.SmoothSkin:
            {
                // Edge-preserving blur: smooth where neighbours are similar (skin), keep real edges (eyes, hair).
                var blur = f.Copy();
                GaussianBlur(blur, Math.Max(0.5, e["radius"] * px));
                double amt = e["amount"], thr = 6 + (1 - e["detail"]) * 40;
                var d = f.Data; var bd = blur.Data;
                Parallel.For(0, f.Height, y =>
                {
                    for (int i = y * f.Stride, end = i + f.Stride; i < end; i += 4)
                    {
                        double diff = (Math.Abs(bd[i] - d[i]) + Math.Abs(bd[i + 1] - d[i + 1]) + Math.Abs(bd[i + 2] - d[i + 2])) / 3.0;
                        double w = amt * Math.Exp(-(diff * diff) / (thr * thr));
                        for (int ch = 0; ch < 3; ch++) d[i + ch] = C(d[i + ch] + (bd[i + ch] - d[i + ch]) * w);
                    }
                });
                return f;
            }
        }
        return f;
    }

    /// <summary>Resamples the frame: each output pixel reads the source at map(x, y) (bilinear; outside = transparent).</summary>
    private static BgraFrame Warp(BgraFrame s, Func<double, double, (double X, double Y)> map, bool wrap = false)
    {
        var o = new BgraFrame(s.Width, s.Height) { IsOpaque = s.IsOpaque && wrap };
        Parallel.For(0, s.Height, y =>
        {
            for (int x = 0; x < s.Width; x++)
            {
                var (sx, sy) = map(x + 0.5, y + 0.5);
                sx -= 0.5; sy -= 0.5;
                if (wrap) { sx = Math.Clamp(sx, 0, s.Width - 1); sy = Math.Clamp(sy, 0, s.Height - 1); }
                int x0 = (int)Math.Floor(sx), y0 = (int)Math.Floor(sy);
                double fx = sx - x0, fy = sy - y0;
                double acc0 = 0, acc1 = 0, acc2 = 0, acc3 = 0;
                for (int k = 0; k < 4; k++)
                {
                    int xx = x0 + (k & 1), yy = y0 + (k >> 1);
                    double w = ((k & 1) == 1 ? fx : 1 - fx) * ((k >> 1) == 1 ? fy : 1 - fy);
                    if (xx < 0 || yy < 0 || xx >= s.Width || yy >= s.Height || w <= 0) continue;
                    int i = yy * s.Stride + xx * 4;
                    double a = s.Data[i + 3] * w;
                    acc0 += s.Data[i] * a; acc1 += s.Data[i + 1] * a; acc2 += s.Data[i + 2] * a; acc3 += a;
                }
                int j = y * o.Stride + x * 4;
                if (acc3 <= 1e-6) continue;
                o.Data[j] = C((float)(acc0 / acc3)); o.Data[j + 1] = C((float)(acc1 / acc3)); o.Data[j + 2] = C((float)(acc2 / acc3)); o.Data[j + 3] = C((float)acc3);
            }
        });
        return o;
    }

    private static byte C(double v) => (byte)Math.Clamp((int)(v + 0.5), 0, 255);

    private static void AlphaBy(BgraFrame f, Func<double, double, double> keep)
    {
        Parallel.For(0, f.Height, y =>
        {
            for (int x = 0; x < f.Width; x++)
            {
                int i = y * f.Stride + x * 4 + 3;
                f.Data[i] = (byte)Math.Round(f.Data[i] * keep(x + 0.5, y + 0.5));
            }
        });
        f.IsOpaque = false;
    }

    private static byte[] DilateAlpha(BgraFrame f, int r)
    {
        var a = new byte[f.Width * f.Height];
        for (int i = 0; i < a.Length; i++) a[i] = f.Data[i * 4 + 3];
        return Morph(a, f.Width, f.Height, r, erode: false);
    }

    /// <summary>Square min (erode) or max (dilate) filter, done as two 1D passes.</summary>
    private static byte[] Morph(byte[] a, int w, int h, int r, bool erode)
    {
        var tmp = new byte[a.Length]; var o = new byte[a.Length];
        Parallel.For(0, h, y =>
        {
            for (int x = 0; x < w; x++)
            {
                byte v = erode ? (byte)255 : (byte)0;
                for (int k = Math.Max(0, x - r); k <= Math.Min(w - 1, x + r); k++) v = erode ? Math.Min(v, a[y * w + k]) : Math.Max(v, a[y * w + k]);
                tmp[y * w + x] = v;
            }
        });
        Parallel.For(0, w, x =>
        {
            for (int y = 0; y < h; y++)
            {
                byte v = erode ? (byte)255 : (byte)0;
                for (int k = Math.Max(0, y - r); k <= Math.Min(h - 1, y + r); k++) v = erode ? Math.Min(v, tmp[k * w + x]) : Math.Max(v, tmp[k * w + x]);
                o[y * w + x] = v;
            }
        });
        return o;
    }

    private static (double H, double S, double L) ToHsl(double r, double g, double b)
    {
        double mx = Math.Max(r, Math.Max(g, b)), mn = Math.Min(r, Math.Min(g, b)), l = (mx + mn) / 2, d = mx - mn;
        if (d < 1e-9) return (0, 0, l);
        double s = l > 0.5 ? d / (2 - mx - mn) : d / (mx + mn);
        double h = mx == r ? (g - b) / d + (g < b ? 6 : 0) : mx == g ? (b - r) / d + 2 : (r - g) / d + 4;
        return (h / 6, s, l);
    }

    private static (double R, double G, double B) FromHsl(double h, double s, double l)
    {
        if (s < 1e-9) return (l, l, l);
        double q = l < 0.5 ? l * (1 + s) : l + s - l * s, p = 2 * l - q;
        double Hue(double t) { t = (t % 1 + 1) % 1; return t < 1 / 6.0 ? p + (q - p) * 6 * t : t < 0.5 ? q : t < 2 / 3.0 ? p + (q - p) * (2 / 3.0 - t) * 6 : p; }
        return (Hue(h + 1 / 3.0), Hue(h), Hue(h - 1 / 3.0));
    }
}
