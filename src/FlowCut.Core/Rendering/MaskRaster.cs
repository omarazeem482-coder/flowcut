using System.Collections.Concurrent;
using FlowCut.Core.Model;

namespace FlowCut.Core.Rendering;

/// <summary>
/// Rasterises pen-tool (bezier path) masks into a coverage map at the layer's source size:
/// anti-aliased scanline fill, expansion by offsetting the outline, feather by Gaussian blur.
/// Maps are cached by content, so a still mask costs nothing per frame.
/// </summary>
public static class MaskRaster
{
    private static readonly ConcurrentDictionary<string, float[]> Cache = new();
    private static readonly ConcurrentQueue<string> Order = new();

    /// <summary>The outline as a polygon in layer fractions (each bezier segment flattened).</summary>
    public static List<(double X, double Y)> Flatten(IReadOnlyList<MaskPoint> pts, int steps = 16)
    {
        var poly = new List<(double, double)>();
        for (int i = 0; i < pts.Count; i++)
        {
            var a = pts[i]; var b = pts[(i + 1) % pts.Count];
            double x0 = a.X, y0 = a.Y, x1 = a.X + a.OutX, y1 = a.Y + a.OutY, x2 = b.X + b.InX, y2 = b.Y + b.InY, x3 = b.X, y3 = b.Y;
            bool straight = a.OutX == 0 && a.OutY == 0 && b.InX == 0 && b.InY == 0;
            int n = straight ? 1 : steps;
            for (int k = 0; k < n; k++)
            {
                double t = k / (double)n, u = 1 - t;
                poly.Add((u * u * u * x0 + 3 * u * u * t * x1 + 3 * u * t * t * x2 + t * t * t * x3,
                          u * u * u * y0 + 3 * u * u * t * y1 + 3 * u * t * t * y2 + t * t * t * y3));
            }
        }
        return poly;
    }

    public static float[] Coverage(Mask m, int sw, int sh, double pxToSrc)
    {
        string key = $"{sw}x{sh}|{m.Feather * pxToSrc:0.##}|{m.Expansion * pxToSrc:0.##}|" + string.Join(";", m.Points.Select(p => $"{p.X:0.#####},{p.Y:0.#####},{p.InX:0.#####},{p.InY:0.#####},{p.OutX:0.#####},{p.OutY:0.#####}"));
        if (Cache.TryGetValue(key, out var hit)) return hit;
        var map = Build(m, sw, sh, pxToSrc);
        Cache[key] = map;
        Order.Enqueue(key);
        while (Order.Count > 32 && Order.TryDequeue(out var old)) Cache.TryRemove(old, out _);
        return map;
    }

    private static float[] Build(Mask m, int sw, int sh, double pxToSrc)
    {
        var map = new float[sw * sh];
        if (m.Points.Count < 3) return map;
        var poly = Flatten(m.Points).Select(p => (X: p.X * sw, Y: p.Y * sh)).ToList();
        double grow = m.Expansion * pxToSrc;
        if (Math.Abs(grow) > 0.01) poly = Offset(poly, grow);
        Fill(poly, map, sw, sh);
        double sigma = m.Feather * pxToSrc / 2.5;
        if (sigma >= 0.4) Blur(map, sw, sh, sigma);
        return map;
    }

    /// <summary>Moves every vertex outward (+) or inward (−) along its averaged normal.</summary>
    private static List<(double X, double Y)> Offset(List<(double X, double Y)> p, double d)
    {
        double area = 0;
        for (int i = 0; i < p.Count; i++) { var a = p[i]; var b = p[(i + 1) % p.Count]; area += a.X * b.Y - b.X * a.Y; }
        double sign = area > 0 ? -1 : 1; // y points down: clockwise on screen has positive area
        var res = new List<(double, double)>(p.Count);
        for (int i = 0; i < p.Count; i++)
        {
            var prev = p[(i - 1 + p.Count) % p.Count]; var cur = p[i]; var next = p[(i + 1) % p.Count];
            (double x, double y) N((double X, double Y) a, (double X, double Y) b)
            {
                double dx = b.X - a.X, dy = b.Y - a.Y, l = Math.Sqrt(dx * dx + dy * dy);
                return l < 1e-9 ? (0, 0) : (dy / l, -dx / l);
            }
            var n1 = N(prev, cur); var n2 = N(cur, next);
            double nx = n1.x + n2.x, ny = n1.y + n2.y, nl = Math.Sqrt(nx * nx + ny * ny);
            if (nl < 1e-9) { res.Add(cur); continue; }
            nx /= nl; ny /= nl;
            double cos = Math.Max(0.3, nx * n1.x + ny * n1.y); // limit spikes at sharp corners
            res.Add((cur.X - sign * nx * d / cos, cur.Y - sign * ny * d / cos));
        }
        return res;
    }

    /// <summary>Even-odd scanline fill with 4 sub-rows and exact horizontal coverage.</summary>
    private static void Fill(List<(double X, double Y)> poly, float[] map, int w, int h)
    {
        const int Sub = 4;
        var xs = new List<double>();
        for (int y = 0; y < h; y++)
            for (int s = 0; s < Sub; s++)
            {
                double sy = y + (s + 0.5) / Sub;
                xs.Clear();
                for (int i = 0; i < poly.Count; i++)
                {
                    var a = poly[i]; var b = poly[(i + 1) % poly.Count];
                    if ((a.Y <= sy && b.Y > sy) || (b.Y <= sy && a.Y > sy))
                        xs.Add(a.X + (sy - a.Y) / (b.Y - a.Y) * (b.X - a.X));
                }
                xs.Sort();
                for (int k = 0; k + 1 < xs.Count; k += 2)
                {
                    double x0 = Math.Clamp(xs[k], 0, w), x1 = Math.Clamp(xs[k + 1], 0, w);
                    if (x1 <= x0) continue;
                    int i0 = (int)x0, i1 = Math.Min(w - 1, (int)x1);
                    int row = y * w;
                    if (i0 == i1) { map[row + i0] += (float)((x1 - x0) / Sub); continue; }
                    map[row + i0] += (float)((i0 + 1 - x0) / Sub);
                    for (int x = i0 + 1; x < i1; x++) map[row + x] += 1f / Sub;
                    if (i1 < w) map[row + i1] += (float)((x1 - i1) / Sub);
                }
            }
        for (int i = 0; i < map.Length; i++) map[i] = Math.Min(1, map[i]);
    }

    /// <summary>Three box blurs ≈ Gaussian.</summary>
    private static void Blur(float[] m, int w, int h, double sigma)
    {
        int r = Math.Max(1, (int)Math.Round(Math.Sqrt(12 * sigma * sigma / 3 + 1) / 2));
        var tmp = new float[m.Length];
        for (int pass = 0; pass < 3; pass++)
        {
            Parallel.For(0, h, y =>
            {
                int row = y * w; float acc = 0;
                for (int x = -r; x <= r; x++) acc += m[row + Math.Clamp(x, 0, w - 1)];
                for (int x = 0; x < w; x++)
                {
                    tmp[row + x] = acc / (2 * r + 1);
                    acc += m[row + Math.Min(w - 1, x + r + 1)] - m[row + Math.Max(0, x - r)];
                }
            });
            Parallel.For(0, w, x =>
            {
                float acc = 0;
                for (int y = -r; y <= r; y++) acc += tmp[Math.Clamp(y, 0, h - 1) * w + x];
                for (int y = 0; y < h; y++)
                {
                    m[y * w + x] = acc / (2 * r + 1);
                    acc += tmp[Math.Min(h - 1, y + r + 1) * w + x] - tmp[Math.Max(0, y - r) * w + x];
                }
            });
        }
    }
}
