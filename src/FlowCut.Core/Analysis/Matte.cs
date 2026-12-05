using FlowCut.Core.Rendering;

namespace FlowCut.Core.Analysis;

/// <summary>
/// An AI model that separates the subject from the background. Implementations (ONNX Runtime + DirectML)
/// live in the app; the engine only needs a soft mask per frame.
/// </summary>
public interface ISegmenter : IDisposable
{
    /// <summary>Model input size (square), e.g. 320 or 1024.</summary>
    int InputSize { get; }
    /// <summary>Returns a mask of InputSize×InputSize values in 0..1 (1 = subject) for the frame.</summary>
    float[] Segment(BgraFrame frame);
}

/// <summary>Turns raw model masks into clean, steady alpha.</summary>
public sealed class MatteRefiner
{
    private float[]? _prev;

    /// <summary>0 = no smoothing between frames, 0.6 = calm. Reduces edge flicker.</summary>
    public double Temporal { get; set; } = 0.35;
    /// <summary>Softness of the cut-off around 0.5 (0 = hard edge).</summary>
    public double Softness { get; set; } = 0.25;
    /// <summary>Grows (+) or shrinks (−) the subject, in mask pixels.</summary>
    public int Shift { get; set; }

    /// <summary>
    /// Model preprocessing shared by U²-Net-style models: resize to size×size (bilinear), scale by the
    /// frame's max value, then (x − mean) / std per RGB channel, as NCHW floats.
    /// </summary>
    public static float[] ToTensor(BgraFrame f, int size, (float R, float G, float B) mean, (float R, float G, float B) std)
    {
        var t = new float[3 * size * size];
        int plane = size * size;
        float max = 1;
        for (int i = 0; i < f.Data.Length; i += 4) max = Math.Max(max, Math.Max(f.Data[i], Math.Max(f.Data[i + 1], f.Data[i + 2])));
        for (int y = 0; y < size; y++)
        {
            double sy = (y + 0.5) * f.Height / size - 0.5;
            int y0 = Math.Clamp((int)Math.Floor(sy), 0, f.Height - 1), y1 = Math.Min(y0 + 1, f.Height - 1);
            double fy = Math.Clamp(sy - y0, 0, 1);
            for (int x = 0; x < size; x++)
            {
                double sx = (x + 0.5) * f.Width / size - 0.5;
                int x0 = Math.Clamp((int)Math.Floor(sx), 0, f.Width - 1), x1 = Math.Min(x0 + 1, f.Width - 1);
                double fx = Math.Clamp(sx - x0, 0, 1);
                for (int c = 0; c < 3; c++)
                {
                    int ch = 2 - c; // BGRA → R,G,B
                    double v = (f.Data[y0 * f.Stride + x0 * 4 + ch] * (1 - fx) + f.Data[y0 * f.Stride + x1 * 4 + ch] * fx) * (1 - fy)
                             + (f.Data[y1 * f.Stride + x0 * 4 + ch] * (1 - fx) + f.Data[y1 * f.Stride + x1 * 4 + ch] * fx) * fy;
                    float m = c == 0 ? mean.R : c == 1 ? mean.G : mean.B, s = c == 0 ? std.R : c == 1 ? std.G : std.B;
                    t[c * plane + y * size + x] = (float)((v / max - m) / s);
                }
            }
        }
        return t;
    }

    /// <summary>Stretches raw model output to 0..1 (U²-Net outputs aren't calibrated).</summary>
    public static void Normalize(float[] m)
    {
        float lo = float.MaxValue, hi = float.MinValue;
        foreach (var v in m) { lo = Math.Min(lo, v); hi = Math.Max(hi, v); }
        float r = hi - lo;
        if (r < 1e-6f) { Array.Fill(m, hi > 0.5f ? 1f : 0f); return; }
        for (int i = 0; i < m.Length; i++) m[i] = (m[i] - lo) / r;
    }

    /// <summary>Smooths over time, applies shift and soft threshold, and writes the result into the frame's alpha.</summary>
    public void Apply(BgraFrame frame, float[] mask, int size)
    {
        if (_prev != null && _prev.Length == mask.Length && Temporal > 0)
            for (int i = 0; i < mask.Length; i++) mask[i] = (float)(mask[i] * (1 - Temporal) + _prev[i] * Temporal);
        _prev = (float[])mask.Clone();
        var m = Shift == 0 ? mask : Morph(mask, size, Shift);
        double lo = 0.5 - Softness / 2, hi = 0.5 + Softness / 2;
        for (int y = 0; y < frame.Height; y++)
        {
            double sy = (y + 0.5) * size / frame.Height - 0.5;
            int y0 = Math.Clamp((int)Math.Floor(sy), 0, size - 1), y1 = Math.Min(y0 + 1, size - 1);
            double fy = Math.Clamp(sy - y0, 0, 1);
            for (int x = 0; x < frame.Width; x++)
            {
                double sx = (x + 0.5) * size / frame.Width - 0.5;
                int x0 = Math.Clamp((int)Math.Floor(sx), 0, size - 1), x1 = Math.Min(x0 + 1, size - 1);
                double fx = Math.Clamp(sx - x0, 0, 1);
                double v = (m[y0 * size + x0] * (1 - fx) + m[y0 * size + x1] * fx) * (1 - fy) + (m[y1 * size + x0] * (1 - fx) + m[y1 * size + x1] * fx) * fy;
                double a = Softness <= 0 ? (v >= 0.5 ? 1 : 0) : Math.Clamp((v - lo) / (hi - lo), 0, 1);
                a = a * a * (3 - 2 * a); // smoothstep
                int i = y * frame.Stride + x * 4 + 3;
                frame.Data[i] = (byte)Math.Round(frame.Data[i] * a);
            }
        }
        frame.IsOpaque = false;
    }

    /// <summary>Max (grow) or min (shrink) filter with radius |r|.</summary>
    private static float[] Morph(float[] m, int size, int r)
    {
        bool grow = r > 0; r = Math.Abs(r);
        var tmp = new float[m.Length]; var res = new float[m.Length];
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                float v = m[y * size + x];
                for (int k = -r; k <= r; k++) { int xx = Math.Clamp(x + k, 0, size - 1); v = grow ? Math.Max(v, m[y * size + xx]) : Math.Min(v, m[y * size + xx]); }
                tmp[y * size + x] = v;
            }
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                float v = tmp[y * size + x];
                for (int k = -r; k <= r; k++) { int yy = Math.Clamp(y + k, 0, size - 1); v = grow ? Math.Max(v, tmp[yy * size + x]) : Math.Min(v, tmp[yy * size + x]); }
                res[y * size + x] = v;
            }
        return res;
    }
}
