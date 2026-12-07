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

    public BgraFrame Copy() => new(Width, Height, (byte[])Data.Clone()) { IsOpaque = IsOpaque, Time = Time };
}

/// <summary>Per-frame settings for compositing.</summary>
public sealed record CompositeContext(int SeqWidth, int SeqHeight, double TimeSeconds = 0, bool Transparent = false);

public interface ICompositor
{
    /// <summary>Draws <paramref name="layers"/> bottom-to-top onto <paramref name="target"/>.</summary>
    void Composite(BgraFrame target, IReadOnlyList<Layer> layers, Func<Layer, BgraFrame?> frameFor, uint backgroundArgb, CompositeContext ctx);
}

/// <summary>
/// Software compositor: affine transforms with bilinear sampling, feathered masks, effects,
/// adjustment layers, blend modes, transition reveals and correct alpha. It is the reference
/// implementation the Direct3D compositor is tested against, and the no-GPU fallback.
/// </summary>
public sealed class CpuCompositor : ICompositor
{
    /// <summary>Simple form used by tests: the canvas is the target size.</summary>
    public void Composite(BgraFrame target, IReadOnlyList<Layer> layers, Func<Layer, BgraFrame?> frameFor, uint backgroundArgb) =>
        Composite(target, layers, frameFor, backgroundArgb, new CompositeContext(target.Width, target.Height));

    public void Composite(BgraFrame target, IReadOnlyList<Layer> layers, Func<Layer, BgraFrame?> frameFor, uint backgroundArgb, CompositeContext ctx)
    {
        target.Fill(ctx.Transparent ? 0x00000000u : backgroundArgb);
        double k = target.Width / (double)ctx.SeqWidth;
        foreach (var l in layers)
        {
            if (l.Opacity <= 0.0005) continue;
            if (l.MatteLayer != null && l.Matte != MatteMode.None)
            {
                DrawMatted(target, l, frameFor, ctx, k);
                continue;
            }
            if (l.Kind == LayerKind.Adjustment)
            {
                if (l.Effects.Count == 0) continue;
                var adjusted = EffectEngine.Apply(target.Copy(), l.Effects, 1 / k, l, ctx);
                var al = l with { ContentW = ctx.SeqWidth, ContentH = ctx.SeqHeight, Transform = Affine.Identity, Effects = Array.Empty<ResolvedEffect>() };
                DrawFrame(target, adjusted, al, k, ctx, adjusted.Width / (double)ctx.SeqWidth);
                continue;
            }
            BgraFrame? src;
            if (l.Kind == LayerKind.Solid && l.Clip == null && l.Masks.Count == 0 && l.Effects.Count == 0 && l.Dissolve == null && l.RevealCircle == null)
            {
                DrawSolidFast(target, l);
                continue;
            }
            src = l.Kind == LayerKind.Solid ? SolidFrame(l.SolidArgb) : frameFor(l);
            if (src == null) continue;
            var lay = ResolveLayout(l, src, ctx);
            // How many source pixels make up one canvas (sequence) pixel: effect sizes are given in canvas pixels.
            double srcPerSeqPx = src.Width / (lay.ContentW * Math.Max(1e-6, lay.Transform.ScaleFactor));
            if (lay.Effects.Count > 0) src = EffectEngine.Apply(src.Copy(), lay.Effects, srcPerSeqPx, lay, ctx);
            if (lay.Shadow != null) DrawShadow(target, src, lay, k, ctx, srcPerSeqPx);
            DrawFrame(target, src, lay, k, ctx, srcPerSeqPx);
        }
    }

    /// <summary>Draws a layer through its track matte: both are drawn alone, the stencil is multiplied in, then the result goes on top.</summary>
    private void DrawMatted(BgraFrame target, Layer l, Func<Layer, BgraFrame?> frameFor, CompositeContext ctx, double k)
    {
        var solo = ctx with { Transparent = true };
        var fill = new BgraFrame(target.Width, target.Height);
        Composite(fill, new[] { l with { MatteLayer = null, Matte = MatteMode.None, Blend = BlendMode.Normal } }, frameFor, 0, solo);
        var stencil = new BgraFrame(target.Width, target.Height);
        Composite(stencil, new[] { l.MatteLayer! with { Blend = BlendMode.Normal } }, frameFor, 0, solo);
        var mode = l.Matte;
        Parallel.For(0, target.Height, y =>
        {
            int row = y * target.Stride;
            for (int i = row; i < row + target.Stride; i += 4)
            {
                double a = stencil.Data[i + 3] / 255.0;
                double m = mode switch
                {
                    MatteMode.Alpha => a,
                    MatteMode.AlphaInverted => 1 - a,
                    MatteMode.Luma => a * (0.2126 * stencil.Data[i + 2] + 0.7152 * stencil.Data[i + 1] + 0.0722 * stencil.Data[i]) / 255.0,
                    _ => 1 - a * (0.2126 * stencil.Data[i + 2] + 0.7152 * stencil.Data[i + 1] + 0.0722 * stencil.Data[i]) / 255.0,
                };
                fill.Data[i + 3] = (byte)Math.Round(fill.Data[i + 3] * m);
            }
        });
        var full = new Layer
        {
            Kind = LayerKind.Media, ContentW = ctx.SeqWidth, ContentH = ctx.SeqHeight, Transform = Affine.Identity, Blend = l.Blend, Opacity = 1,
        };
        DrawFrame(target, fill, full, k, ctx, fill.Width / (double)ctx.SeqWidth);
    }

    /// <summary>The layer's silhouette, blurred and offset, under the layer.</summary>
    private static void DrawShadow(BgraFrame target, BgraFrame src, Layer lay, double k, CompositeContext ctx, double srcPerSeqPx)
    {
        var sh = lay.Shadow!;
        double a = sh["angle"] * Math.PI / 180, dist = sh["distance"];
        // Direction like After Effects: 0° = up, 90° = right, 135° = down-right.
        double dx = Math.Sin(a) * dist, dy = -Math.Cos(a) * dist;
        // Pad the silhouette so the blur isn't cut off at the layer edge.
        int pad = (int)Math.Ceiling(sh["softness"] * srcPerSeqPx * 2.5) + 1;
        var sil = new BgraFrame(src.Width + 2 * pad, src.Height + 2 * pad);
        float op = (float)Math.Clamp(sh["opacity"], 0, 1);
        for (int y = 0; y < src.Height; y++)
        {
            int si = y * src.Stride, di = (y + pad) * sil.Stride + pad * 4;
            for (int x = 0; x < src.Width; x++, si += 4, di += 4) sil.Data[di + 3] = (byte)(src.Data[si + 3] * op);
        }
        if (sh["softness"] > 0) EffectEngine.GaussianBlur(sil, sh["softness"] * srcPerSeqPx);
        double ux = lay.ContentW / src.Width, uy = lay.ContentH / src.Height;
        var shadowLayer = lay with
        {
            Shadow = null, Effects = Array.Empty<ResolvedEffect>(), Masks = Array.Empty<Mask>(), Kind = LayerKind.Media,
            ContentW = sil.Width * ux, ContentH = sil.Height * uy,
            Transform = Affine.Translate(dx, dy).Then(lay.Transform).Then(Affine.Translate(-pad * ux, -pad * uy)),
            Projection = lay.Projection is Homography p
                ? Shift(new Homography(p.M00 + dx * p.M20, p.M01 + dx * p.M21, p.M02 + dx * p.M22, p.M10 + dy * p.M20, p.M11 + dy * p.M21, p.M12 + dy * p.M22, p.M20, p.M21, p.M22), -pad * ux, -pad * uy)
                : null,
            Blend = BlendMode.Normal,
        };
        DrawFrame(target, sil, shadowLayer, k, ctx, srcPerSeqPx);
    }

    /// <summary>Homography applied after moving the input by (tx, ty).</summary>
    private static Homography Shift(Homography h, double tx, double ty) =>
        new(h.M00, h.M01, h.M00 * tx + h.M01 * ty + h.M02, h.M10, h.M11, h.M10 * tx + h.M11 * ty + h.M12, h.M20, h.M21, h.M20 * tx + h.M21 * ty + h.M22);

    /// <summary>Layers without a layout (legacy/simple) are contain-fitted, then offset/scaled as fractions of the canvas.</summary>
    public static Layer ResolveLayout(Layer l, BgraFrame src, CompositeContext ctx)
    {
        if (l.ContentW > 0) return l;
        double fit = Math.Min(ctx.SeqWidth / (double)src.Width, ctx.SeqHeight / (double)src.Height) * l.Scale;
        return l with
        {
            ContentW = src.Width, ContentH = src.Height,
            Transform = Affine.Translate((ctx.SeqWidth - src.Width * fit) / 2 + l.OffsetX * ctx.SeqWidth, (ctx.SeqHeight - src.Height * fit) / 2 + l.OffsetY * ctx.SeqHeight)
                .Then(Affine.ScaleBy(fit, fit)),
        };
    }

    /// <summary>Source pixel → target pixel for a layer drawn onto a target that is <paramref name="k"/>× the canvas.</summary>
    public static Affine PixelTransform(Layer lay, BgraFrame s, double k) =>
        Affine.ScaleBy(k, k).Then(lay.Transform).Then(Affine.ScaleBy(lay.ContentW / s.Width, lay.ContentH / s.Height));

    /// <summary>Source pixels per canvas pixel (effect and feather sizes are in canvas pixels).</summary>
    public static double SourcePerCanvasPixel(Layer lay, BgraFrame s) => s.Width / (lay.ContentW * Math.Max(1e-6, lay.Transform.ScaleFactor));

    /// <summary>Multiplies the layer's masks into the source's alpha (same result as masking while drawing).</summary>
    public static void BakeMasks(BgraFrame src, Layer lay, double srcPerSeqPx)
    {
        if (lay.Masks.Count == 0) return;
        var masks = lay.Masks;
        var maps = PathMaps(masks, src.Width, src.Height, srcPerSeqPx);
        Parallel.For(0, src.Height, y =>
        {
            for (int x = 0; x < src.Width; x++)
            {
                float cov = MaskCoverage(masks, (x + 0.5) / src.Width, (y + 0.5) / src.Height, src.Width, src.Height, srcPerSeqPx, maps);
                int i = y * src.Stride + x * 4 + 3;
                src.Data[i] = (byte)(src.Data[i] * cov + 0.5f);
            }
        });
        src.IsOpaque = false;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<uint, BgraFrame> Solids = new();
    private static BgraFrame SolidFrame(uint argb) => Solids.GetOrAdd(argb, c => { var f = new BgraFrame(4, 4); f.Fill(c); f.IsOpaque = c >> 24 == 255; return f; });

    private static void DrawSolidFast(BgraFrame t, Layer l)
    {
        var (x0, y0, x1, y1) = RevealPixels(t, l.Reveal);
        x0 = Math.Max(0, x0); y0 = Math.Max(0, y0); x1 = Math.Min(t.Width, x1); y1 = Math.Min(t.Height, y1);
        float sb = (byte)l.SolidArgb, sg = (byte)(l.SolidArgb >> 8), sr = (byte)(l.SolidArgb >> 16);
        float a = (float)(l.Opacity * ((l.SolidArgb >> 24) / 255.0));
        var mode = l.Blend;
        Parallel.For(y0, y1, y =>
        {
            var row = t.Data.AsSpan(y * t.Stride, t.Stride);
            for (int x = x0; x < x1; x++) Put(row, x * 4, sb, sg, sr, a, mode);
        });
    }

    private static (int x0, int y0, int x1, int y1) RevealPixels(BgraFrame t, NRect r) =>
        ((int)Math.Round(r.X * t.Width), (int)Math.Round(r.Y * t.Height),
         (int)Math.Round((r.X + r.W) * t.Width), (int)Math.Round((r.Y + r.H) * t.Height));

    /// <summary>Draws <paramref name="s"/> through the layer's transform, masks and reveals.</summary>
    private static void DrawFrame(BgraFrame t, BgraFrame s, Layer l, double k, CompositeContext ctx, double srcPerSeqPx)
    {
        if (l.Projection is Homography proj) { DrawProjected(t, s, l, proj, k, srcPerSeqPx); return; }
        int W = t.Width, H = t.Height;
        // Source pixel → target pixel
        var M = Affine.ScaleBy(k, k).Then(l.Transform).Then(Affine.ScaleBy(l.ContentW / s.Width, l.ContentH / s.Height));
        if (Math.Abs(M.Det) < 1e-9) return;
        var inv = M.Invert();
        // Bounding box of the transformed source
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        foreach (var (cx, cy) in new[] { (0.0, 0.0), (s.Width, 0.0), (0.0, s.Height), ((double)s.Width, (double)s.Height) })
        {
            var (px, py) = M.Apply(cx, cy);
            minX = Math.Min(minX, px); maxX = Math.Max(maxX, px); minY = Math.Min(minY, py); maxY = Math.Max(maxY, py);
        }
        var (rx0, ry0, rx1, ry1) = RevealPixels(t, l.Reveal);
        int x0 = Math.Max(Math.Max(0, rx0), (int)Math.Floor(minX)), y0 = Math.Max(Math.Max(0, ry0), (int)Math.Floor(minY));
        int x1 = Math.Min(Math.Min(W, rx1), (int)Math.Ceiling(maxX)), y1 = Math.Min(Math.Min(H, ry1), (int)Math.Ceiling(maxY));
        if (x0 >= x1 || y0 >= y1) return;

        float op = (float)l.Opacity;
        var mode = l.Blend;
        bool plain = l.Masks.Count == 0 && l.RevealCircle == null && l.Dissolve == null && l.Wipe == null;

        // Fast path: an opaque, unscaled, axis-aligned layer is a straight copy.
        if (plain && s.IsOpaque && op >= 0.9995f && mode == BlendMode.Normal && !ctx.Transparent
            && Math.Abs(M.A - 1) < 1e-9 && Math.Abs(M.D - 1) < 1e-9 && M.IsAxisAligned
            && Math.Abs(M.Tx - Math.Round(M.Tx)) < 1e-9 && Math.Abs(M.Ty - Math.Round(M.Ty)) < 1e-9)
        {
            int ox = (int)Math.Round(M.Tx), oy = (int)Math.Round(M.Ty);
            int bytes = (x1 - x0) * 4;
            Parallel.For(y0, y1, y => Buffer.BlockCopy(s.Data, (y - oy) * s.Stride + (x0 - ox) * 4, t.Data, y * t.Stride + x0 * 4, bytes));
            return;
        }

        var masks = l.Masks;
        // Feather/expansion come in canvas pixels; convert to source pixels once.
        double maskPxToSrc = srcPerSeqPx;
        var maps = PathMaps(masks, s.Width, s.Height, maskPxToSrc);
        double diag = Math.Sqrt(W * (double)W + H * (double)H);
        double cxC = W / 2.0, cyC = H / 2.0;
        double? circleR = l.RevealCircle * diag;
        double dissolve = l.Dissolve ?? -1;
        // Solid colours are tiny swatches: use the colour directly and anti-alias the edges in target pixels.
        bool solid = l.Kind == LayerKind.Solid;
        double pxScale = Math.Max(1e-6, M.ScaleFactor);
        float sb0 = s.Data[0], sg0 = s.Data[1], sr0 = s.Data[2], sa0 = s.Data[3] / 255f;

        Parallel.For(y0, y1, y =>
        {
            var dst = t.Data.AsSpan(y * t.Stride, t.Stride);
            for (int x = x0; x < x1; x++)
            {
                var (sx, sy) = inv.Apply(x + 0.5, y + 0.5);
                sx -= 0.5; sy -= 0.5;
                if (sx < -1 || sy < -1 || sx > s.Width || sy > s.Height) continue;
                float b, g, r, a;
                if (solid)
                {
                    double ex = Math.Min(sx + 0.5, s.Width - (sx + 0.5)) * pxScale + 0.5, ey = Math.Min(sy + 0.5, s.Height - (sy + 0.5)) * pxScale + 0.5;
                    b = sb0; g = sg0; r = sr0; a = sa0 * (float)(Math.Clamp(ex, 0, 1) * Math.Clamp(ey, 0, 1));
                }
                else Sample(s, sx, sy, out b, out g, out r, out a);
                if (a <= 0.0005f) continue;
                float cov = 1;
                if (masks.Count > 0) cov *= MaskCoverage(masks, (sx + 0.5) / s.Width, (sy + 0.5) / s.Height, s.Width, s.Height, maskPxToSrc, maps);
                if (circleR is double cr)
                {
                    double d = Math.Sqrt((x + 0.5 - cxC) * (x + 0.5 - cxC) + (y + 0.5 - cyC) * (y + 0.5 - cyC));
                    cov *= (float)Math.Clamp(cr - d + 0.5, 0, 1);
                }
                if (dissolve >= 0)
                {
                    // Ink: low-frequency noise threshold sweeps across the frame.
                    double n = (Noise.Smooth(x / 47.0 + Noise.Smooth(y / 53.0, 7) * 3, 3) + 1) / 2 * 0.7 + (Noise.Hash2(x / 3, y / 3, 5) + 1) / 2 * 0.3;
                    cov *= (float)Math.Clamp((dissolve * 1.2 - n) / 0.08 + 0.5, 0, 1);
                }
                if (l.Wipe is { } wipe) cov *= (float)wipe.Coverage((x + 0.5) / W, (y + 0.5) / H, W / (double)H);
                float alpha = op * a * cov;
                if (alpha <= 0.0005f) continue;
                Put(dst, x * 4, b, g, r, alpha, mode);
            }
        });
    }

    /// <summary>3D layers: perspective (homography) sampling with masks, reveals and opacity.</summary>
    private static void DrawProjected(BgraFrame t, BgraFrame s, Layer l, Homography proj, double k, double srcPerSeqPx)
    {
        var hp = proj.Scaled(k, l.ContentW / s.Width, l.ContentH / s.Height);
        var inv = hp.Invert();
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        foreach (var (cx, cy) in new[] { (0.0, 0.0), (s.Width, 0.0), (0.0, s.Height), ((double)s.Width, (double)s.Height) })
        {
            var (px, py) = hp.Apply(cx, cy);
            minX = Math.Min(minX, px); maxX = Math.Max(maxX, px); minY = Math.Min(minY, py); maxY = Math.Max(maxY, py);
        }
        var (rx0, ry0, rx1, ry1) = RevealPixels(t, l.Reveal);
        int x0 = Math.Max(Math.Max(0, rx0), (int)Math.Floor(Math.Max(-1e6, minX))), y0 = Math.Max(Math.Max(0, ry0), (int)Math.Floor(Math.Max(-1e6, minY)));
        int x1 = Math.Min(Math.Min(t.Width, rx1), (int)Math.Ceiling(Math.Min(1e6, maxX))), y1 = Math.Min(Math.Min(t.Height, ry1), (int)Math.Ceiling(Math.Min(1e6, maxY)));
        if (x0 >= x1 || y0 >= y1) return;
        float op = (float)l.Opacity;
        var mode = l.Blend;
        var masks = l.Masks;
        var maps = PathMaps(masks, s.Width, s.Height, srcPerSeqPx);
        bool solid = l.Kind == LayerKind.Solid;
        float sb0 = s.Data[0], sg0 = s.Data[1], sr0 = s.Data[2], sa0 = s.Data[3] / 255f;
        Parallel.For(y0, y1, y =>
        {
            var dst = t.Data.AsSpan(y * t.Stride, t.Stride);
            for (int x = x0; x < x1; x++)
            {
                var (sx, sy) = inv.Apply(x + 0.5, y + 0.5);
                sx -= 0.5; sy -= 0.5;
                if (sx < -1 || sy < -1 || sx > s.Width || sy > s.Height) continue;
                float b, g, r, a;
                if (solid)
                {
                    // Edge anti-aliasing from the local scale (target pixels per source pixel) at this point.
                    var (ax2, ay2) = hp.Apply(sx + 1.5, sy + 0.5); var (bx2, by2) = hp.Apply(sx + 0.5, sy + 0.5);
                    double ps = Math.Max(1e-6, Math.Sqrt((ax2 - bx2) * (ax2 - bx2) + (ay2 - by2) * (ay2 - by2)));
                    double ex = Math.Min(sx + 0.5, s.Width - (sx + 0.5)) * ps + 0.5, ey = Math.Min(sy + 0.5, s.Height - (sy + 0.5)) * ps + 0.5;
                    b = sb0; g = sg0; r = sr0; a = sa0 * (float)(Math.Clamp(ex, 0, 1) * Math.Clamp(ey, 0, 1));
                }
                else Sample(s, sx, sy, out b, out g, out r, out a);
                if (a <= 0.0005f) continue;
                float cov = masks.Count > 0 ? MaskCoverage(masks, (sx + 0.5) / s.Width, (sy + 0.5) / s.Height, s.Width, s.Height, srcPerSeqPx, maps) : 1;
                float alpha = op * a * cov;
                if (alpha <= 0.0005f) continue;
                Put(dst, x * 4, b, g, r, alpha, mode);
            }
        });
    }

    /// <summary>Bilinear sample with transparent outside the image (gives anti-aliased edges).</summary>
    private static void Sample(BgraFrame s, double sx, double sy, out float b, out float g, out float r, out float a)
    {
        int ix = (int)Math.Floor(sx), iy = (int)Math.Floor(sy);
        float fx = (float)(sx - ix), fy = (float)(sy - iy);
        float wb = 0, wg = 0, wr = 0, wa = 0;
        Tap(s, ix, iy, (1 - fx) * (1 - fy), ref wb, ref wg, ref wr, ref wa);
        Tap(s, ix + 1, iy, fx * (1 - fy), ref wb, ref wg, ref wr, ref wa);
        Tap(s, ix, iy + 1, (1 - fx) * fy, ref wb, ref wg, ref wr, ref wa);
        Tap(s, ix + 1, iy + 1, fx * fy, ref wb, ref wg, ref wr, ref wa);
        if (wa <= 1e-6f) { b = g = r = a = 0; return; }
        // Colours were accumulated premultiplied; return straight colour.
        b = wb / wa; g = wg / wa; r = wr / wa; a = wa;
    }

    private static void Tap(BgraFrame s, int x, int y, float w, ref float b, ref float g, ref float r, ref float a)
    {
        if (w <= 0 || x < 0 || y < 0 || x >= s.Width || y >= s.Height) return;
        int i = y * s.Stride + x * 4;
        float pa = s.Data[i + 3] / 255f * w;
        b += s.Data[i] * pa; g += s.Data[i + 1] * pa; r += s.Data[i + 2] * pa; a += pa;
    }

    /// <summary>Union of masks with feathering, in layer-normalised coordinates.</summary>
    private static float[]?[]? PathMaps(IReadOnlyList<Mask> masks, int sw, int sh, double pxToSrc)
    {
        if (!masks.Any(m => m.Shape == MaskShape.Path)) return null;
        return masks.Select(m => m.Shape == MaskShape.Path ? MaskRaster.Coverage(m, sw, sh, pxToSrc) : null).ToArray();
    }

    private static float MaskCoverage(IReadOnlyList<Mask> masks, double u, double v, int sw, int sh, double pxToSrc, float[]?[]? maps = null)
    {
        float any = 0;
        bool anyAdd = false;
        float inv = 1;
        for (int mi = 0; mi < masks.Count; mi++)
        {
            var m = masks[mi];
            if (maps?[mi] is { } map)
            {
                int ix = Math.Clamp((int)(u * sw), 0, sw - 1), iy = Math.Clamp((int)(v * sh), 0, sh - 1);
                float pc = map[iy * sw + ix] * (float)m.Opacity;
                if (m.Invert) inv *= 1 - pc; else { any = Math.Max(any, pc); anyAdd = true; }
                continue;
            }
            double feather = Math.Max(0.5, m.Feather * pxToSrc), grow = m.Expansion * pxToSrc;
            // Signed distance (in source pixels) from the mask edge; negative = inside.
            double px = u * sw, py = v * sh;
            double mx = m.X * sw - grow, my = m.Y * sh - grow, mw = m.W * sw + 2 * grow, mh = m.H * sh + 2 * grow;
            double rx = Math.Max(1e-6, mw / 2), ry = Math.Max(1e-6, mh / 2);
            double cx = mx + rx, cy = my + ry;
            double nx = (px - cx) / rx, ny = (py - cy) / ry;   // -1..1 across the mask box
            double scale = Math.Min(rx, ry);
            double d;
            switch (m.Shape)
            {
                case MaskShape.Ellipse:
                    d = (Math.Sqrt(nx * nx + ny * ny) - 1) * scale;
                    break;
                case MaskShape.Diamond:
                    d = (Math.Abs(nx) + Math.Abs(ny) - 1) * scale * 0.70710678;
                    break;
                case MaskShape.Triangle:
                {
                    double dh = Math.Abs(nx) - (ny + 1) / 2; // slanted sides, apex at the top
                    d = Math.Max(dh, ny - 1) * scale;
                    break;
                }
                case MaskShape.Heart:
                {
                    double X = nx * 1.15, Y = -ny * 1.15 + 0.35;
                    double f = Math.Pow(X * X + Y * Y - 1, 3) - X * X * Y * Y * Y;
                    d = f * scale * 0.5; // implicit heart; sign is what matters, feather softens it
                    break;
                }
                case MaskShape.Star:
                {
                    double ang = Math.Atan2(ny, nx);
                    double r = Math.Sqrt(nx * nx + ny * ny);
                    double a = Math.PI * 2 / 5;
                    double seg = Math.Abs(((ang % a) + a) % a - a / 2);
                    double rstar = 1.0 + (0.45 - 1.0) * (seg / (a / 2)); // 5-point star radius
                    d = (r - rstar) * scale;
                    break;
                }
                default: // Rectangle (and the Path fallback, though paths use rasterised maps above)
                {
                    double qx = Math.Abs(px - cx) - mw / 2, qy = Math.Abs(py - cy) - mh / 2;
                    d = Math.Sqrt(Math.Max(qx, 0) * Math.Max(qx, 0) + Math.Max(qy, 0) * Math.Max(qy, 0)) + Math.Min(Math.Max(qx, qy), 0);
                    break;
                }
            }
            float c = (float)Math.Clamp(0.5 - d / feather, 0, 1) * (float)m.Opacity;
            if (m.Invert) inv *= 1 - c;
            else { any = Math.Max(any, c); anyAdd = true; }
        }
        return (anyAdd ? any : 1) * inv;
    }

    /// <summary>Blends straight colour (b,g,r) with coverage a over the destination pixel, keeping alpha correct.</summary>
    private static void Put(Span<byte> dst, int i, float b, float g, float r, float a, BlendMode mode)
    {
        float da = dst[i + 3] / 255f;
        if (da >= 0.999f)
        {
            dst[i] = Blend(mode, b, dst[i], a);
            dst[i + 1] = Blend(mode, g, dst[i + 1], a);
            dst[i + 2] = Blend(mode, r, dst[i + 2], a);
            dst[i + 3] = 255;
            return;
        }
        // Transparent destination (alpha export): Porter-Duff "over" with the blend result.
        float oa = a + da * (1 - a);
        if (oa <= 1e-6f) return;
        // Blend modes only apply where something is underneath, weighted by how opaque it is.
        float Mix(float s, byte d) { float m = s + (BlendValue(mode, s, d) - s) * da; return (m * a + d * da * (1 - a)) / oa; }
        dst[i] = (byte)Math.Clamp((int)(Mix(b, dst[i]) + 0.5f), 0, 255);
        dst[i + 1] = (byte)Math.Clamp((int)(Mix(g, dst[i + 1]) + 0.5f), 0, 255);
        dst[i + 2] = (byte)Math.Clamp((int)(Mix(r, dst[i + 2]) + 0.5f), 0, 255);
        dst[i + 3] = (byte)Math.Clamp((int)(oa * 255 + 0.5f), 0, 255);
    }

    private static float BlendValue(BlendMode mode, float s, float d) => mode switch
    {
        BlendMode.Add => Math.Min(255f, s + d),
        BlendMode.Multiply => s * d / 255f,
        BlendMode.Screen => 255f - (255f - s) * (255f - d) / 255f,
        BlendMode.Overlay => d < 128 ? 2 * s * d / 255f : 255f - 2 * (255f - s) * (255f - d) / 255f,
        BlendMode.Darken => Math.Min(s, d),
        BlendMode.Lighten => Math.Max(s, d),
        BlendMode.SoftLight => SoftLight(s / 255f, d / 255f) * 255f,
        BlendMode.Difference => Math.Abs(s - d),
        BlendMode.HardLight => s < 128 ? 2 * s * d / 255f : 255f - 2 * (255f - s) * (255f - d) / 255f,
        BlendMode.ColorDodge => s >= 255f ? 255f : Math.Min(255f, d * 255f / (255f - s)),
        BlendMode.ColorBurn => s <= 0f ? 0f : 255f - Math.Min(255f, (255f - d) * 255f / s),
        BlendMode.Exclusion => s + d - 2 * s * d / 255f,
        BlendMode.LinearBurn => Math.Max(0f, s + d - 255f),
        BlendMode.Subtract => Math.Max(0f, d - s),
        _ => s,
    };

    private static float SoftLight(float s, float d) =>
        s <= 0.5f ? d - (1 - 2 * s) * d * (1 - d) : d + (2 * s - 1) * ((d <= 0.25f ? ((16 * d - 12) * d + 4) * d : MathF.Sqrt(d)) - d);

    /// <summary>Blends source value <paramref name="s"/> over destination <paramref name="dByte"/> (0..255) with coverage <paramref name="a"/>.</summary>
    internal static byte Blend(BlendMode mode, float s, byte dByte, float a)
    {
        float d = dByte;
        float m = BlendValue(mode, s, d);
        float v = d + (m - d) * a;
        return (byte)Math.Clamp((int)(v + 0.5f), 0, 255);
    }
}
