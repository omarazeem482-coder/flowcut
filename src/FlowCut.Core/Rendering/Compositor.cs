using FlowCut.Core.Model;

namespace FlowCut.Core.Rendering;

/// <summary>32-bit BGRA frame in system memory (straight alpha).</summary>
public sealed class BgraFrame
{
    public BgraFrame(int width, int height)
    {
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        Width = width; Height = height; Stride = width * 4;
        Data = new byte[Stride * height];
    }
    public BgraFrame(int width, int height, byte[] data)
    {
        Width = width; Height = height; Stride = width * 4;
        if (data.Length < Stride * height) throw new ArgumentException("Buffer too small", nameof(data));
        Data = data;
    }
    public int Width { get; }
    public int Height { get; }
    public int Stride { get; }
    public byte[] Data { get; }
    /// <summary>Optional presentation time in flicks (set by decoders).</summary>
    public long Time { get; set; }
    /// <summary>True when every pixel has alpha 255 (decoded video). Enables copy fast paths.</summary>
    public bool IsOpaque { get; set; }

    public void Fill(uint argb)
    {
        byte b = (byte)argb, g = (byte)(argb >> 8), r = (byte)(argb >> 16), a = (byte)(argb >> 24);
        var span = Data.AsSpan(0, Stride * Height);
        for (int i = 0; i < span.Length; i += 4) { span[i] = b; span[i + 1] = g; span[i + 2] = r; span[i + 3] = a; }
    }

    public uint GetPixel(int x, int y)
    {
        int i = y * Stride + x * 4;
        return (uint)(Data[i + 3] << 24 | Data[i + 2] << 16 | Data[i + 1] << 8 | Data[i]);
    }
}

public interface ICompositor
{
    /// <summary>Draws <paramref name="layers"/> bottom-to-top onto <paramref name="target"/>.</summary>
    void Composite(BgraFrame target, IReadOnlyList<Layer> layers, Func<Layer, BgraFrame?> frameFor, uint backgroundArgb);
}

/// <summary>
/// Software compositor: contain-fit bilinear scaling, opacity, blend modes and
/// transition geometry, parallel by row. It is the reference implementation the
/// Phase 2 Direct3D 11 compositor is tested against, and the no-GPU fallback.
/// </summary>
public sealed class CpuCompositor : ICompositor
{
    public void Composite(BgraFrame target, IReadOnlyList<Layer> layers, Func<Layer, BgraFrame?> frameFor, uint backgroundArgb)
    {
        target.Fill(backgroundArgb);
        foreach (var l in layers)
        {
            if (l.Opacity <= 0.0005) continue;
            if (l.Kind == LayerKind.Solid) DrawSolid(target, l);
            else
            {
                var src = frameFor(l);
                if (src != null) DrawFrame(target, src, l);
            }
        }
    }

    private static (int x0, int y0, int x1, int y1) RevealPixels(BgraFrame t, NRect r) =>
        ((int)Math.Round(r.X * t.Width), (int)Math.Round(r.Y * t.Height),
         (int)Math.Round((r.X + r.W) * t.Width), (int)Math.Round((r.Y + r.H) * t.Height));

    private static void DrawSolid(BgraFrame t, Layer l)
    {
        var (x0, y0, x1, y1) = RevealPixels(t, l.Reveal);
        x0 = Math.Max(0, x0); y0 = Math.Max(0, y0); x1 = Math.Min(t.Width, x1); y1 = Math.Min(t.Height, y1);
        float sb = (byte)l.SolidArgb, sg = (byte)(l.SolidArgb >> 8), sr = (byte)(l.SolidArgb >> 16);
        float a = (float)(l.Opacity * ((l.SolidArgb >> 24) / 255.0));
        var mode = l.Blend;
        Parallel.For(y0, y1, y =>
        {
            var row = t.Data.AsSpan(y * t.Stride, t.Stride);
            for (int x = x0; x < x1; x++)
            {
                int i = x * 4;
                row[i] = Blend(mode, sb, row[i], a);
                row[i + 1] = Blend(mode, sg, row[i + 1], a);
                row[i + 2] = Blend(mode, sr, row[i + 2], a);
                row[i + 3] = 255;
            }
        });
    }

    private static void DrawFrame(BgraFrame t, BgraFrame s, Layer l)
    {
        int W = t.Width, H = t.Height;
        // Contain-fit into the canvas, then scale and offset.
        double fit = Math.Min(W / (double)s.Width, H / (double)s.Height) * l.Scale;
        if (fit <= 0) return;
        double dw = s.Width * fit, dh = s.Height * fit;
        double dx = (W - dw) / 2 + l.OffsetX * W;
        double dy = (H - dh) / 2 + l.OffsetY * H;
        var (rx0, ry0, rx1, ry1) = RevealPixels(t, l.Reveal);
        int x0 = Math.Max(Math.Max(0, rx0), (int)Math.Floor(dx));
        int y0 = Math.Max(Math.Max(0, ry0), (int)Math.Floor(dy));
        int x1 = Math.Min(Math.Min(W, rx1), (int)Math.Ceiling(dx + dw));
        int y1 = Math.Min(Math.Min(H, ry1), (int)Math.Ceiling(dy + dh));
        if (x0 >= x1 || y0 >= y1) return;

        float op = (float)l.Opacity;
        var mode = l.Blend;
        double inv = 1.0 / fit;
        bool identity = Math.Abs(fit - 1) < 1e-9 && Math.Abs(dx - Math.Round(dx)) < 1e-9 && Math.Abs(dy - Math.Round(dy)) < 1e-9;

        // Fast path (the common case): an opaque, unscaled, fully visible layer is a straight copy.
        if (identity && s.IsOpaque && op >= 0.9995f && mode == BlendMode.Normal)
        {
            int ox = (int)Math.Round(dx), oy = (int)Math.Round(dy);
            int bytes = (x1 - x0) * 4;
            Parallel.For(y0, y1, y =>
                Buffer.BlockCopy(s.Data, (y - oy) * s.Stride + (x0 - ox) * 4, t.Data, y * t.Stride + x0 * 4, bytes));
            return;
        }

        // Precompute horizontal sample positions once per frame.
        int n = x1 - x0;
        var sx0 = new int[n]; var sx1 = new int[n]; var fx = new float[n];
        for (int i = 0; i < n; i++)
        {
            double sx = (x0 + i + 0.5 - dx) * inv - 0.5;
            int a = (int)Math.Floor(sx);
            fx[i] = (float)(sx - a);
            sx0[i] = Math.Clamp(a, 0, s.Width - 1) * 4;
            sx1[i] = Math.Clamp(a + 1, 0, s.Width - 1) * 4;
        }

        Parallel.For(y0, y1, y =>
        {
            var dst = t.Data.AsSpan(y * t.Stride, t.Stride);
            double sy = (y + 0.5 - dy) * inv - 0.5;
            int ya = (int)Math.Floor(sy);
            float fy = identity ? 0 : (float)(sy - ya);
            var r0 = s.Data.AsSpan(Math.Clamp(ya, 0, s.Height - 1) * s.Stride, s.Stride);
            var r1 = s.Data.AsSpan(Math.Clamp(ya + 1, 0, s.Height - 1) * s.Stride, s.Stride);
            for (int i = 0; i < n; i++)
            {
                int di = (x0 + i) * 4;
                int a0 = sx0[i], a1 = sx1[i];
                float wx = identity ? 0 : fx[i];
                float w00 = (1 - wx) * (1 - fy), w10 = wx * (1 - fy), w01 = (1 - wx) * fy, w11 = wx * fy;
                float sa = (r0[a0 + 3] * w00 + r0[a1 + 3] * w10 + r1[a0 + 3] * w01 + r1[a1 + 3] * w11) / 255f;
                float alpha = op * sa;
                if (alpha <= 0.0005f) continue;
                for (int ch = 0; ch < 3; ch++)
                {
                    float sv = r0[a0 + ch] * w00 + r0[a1 + ch] * w10 + r1[a0 + ch] * w01 + r1[a1 + ch] * w11;
                    dst[di + ch] = Blend(mode, sv, dst[di + ch], alpha);
                }
                dst[di + 3] = 255;
            }
        });
    }

    /// <summary>Blends source value <paramref name="s"/> over destination <paramref name="d"/> (0..255) with coverage <paramref name="a"/>.</summary>
    internal static byte Blend(BlendMode mode, float s, byte dByte, float a)
    {
        float d = dByte;
        float m = mode switch
        {
            BlendMode.Add => Math.Min(255f, s + d),
            BlendMode.Multiply => s * d / 255f,
            BlendMode.Screen => 255f - (255f - s) * (255f - d) / 255f,
            BlendMode.Overlay => d < 128 ? 2 * s * d / 255f : 255f - 2 * (255f - s) * (255f - d) / 255f,
            BlendMode.Darken => Math.Min(s, d),
            BlendMode.Lighten => Math.Max(s, d),
            _ => s,
        };
        float v = d + (m - d) * a;
        return (byte)Math.Clamp((int)(v + 0.5f), 0, 255);
    }
}
