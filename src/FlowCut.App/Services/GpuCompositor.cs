using System.Numerics;
using System.Runtime.InteropServices.WindowsRuntime;
using FlowCut.Core.Model;
using FlowCut.Core.Rendering;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using Windows.Foundation;
using Windows.UI;

namespace FlowCut.App.Services;

/// <summary>
/// The graphics device used by background rendering (preview, export text, shaders). It is separate from the
/// one the window's own canvases use, so heavy frames never make the timeline or overlay wait.
/// </summary>
public static class RenderDevice
{
    private static CanvasDevice? _device;
    private static readonly object Gate = new();
    public static CanvasDevice Get()
    {
        lock (Gate)
        {
            if (_device == null) { _device = new CanvasDevice(); _device.DeviceLost += (_, _) => { lock (Gate) _device = null; }; }
            return _device;
        }
    }
}

/// <summary>
/// Preview compositor on the graphics card (Direct2D through Win2D). Layer preparation (decode, effects,
/// masks) is shared with <see cref="CpuCompositor"/>; transforms, scaling, opacity, blend modes, blur and
/// transition reveals run on the GPU. Frames it can't reproduce exactly (adjustment layers, ink/iris
/// transitions, transparent output) go to the CPU compositor, and any GPU failure switches to CPU for good.
/// Export always uses the CPU compositor, so exported files are pixel-exact.
/// </summary>
public sealed class GpuCompositor : ICompositor, IDisposable
{
    private readonly CpuCompositor _cpu = new();
    private CanvasDevice? _device;
    private CanvasRenderTarget? _accum, _scratch;
    private byte[]? _readback;
    private bool _failed;
    // Static images (text, shapes, stills) are uploaded once and reused while the same frame object comes back.
    private readonly Dictionary<BgraFrame, CanvasBitmap> _cache = new(ReferenceEqualityComparer.Instance);
    private readonly Queue<BgraFrame> _cacheOrder = new();

    public bool Enabled { get; set; } = true;
    /// <summary>True when the last frame was drawn on the GPU.</summary>
    public bool LastWasGpu { get; private set; }

    public void Composite(BgraFrame target, IReadOnlyList<Layer> layers, Func<Layer, BgraFrame?> frameFor, uint backgroundArgb, CompositeContext ctx)
    {
        if (!Enabled || _failed || ctx.Transparent || layers.Any(NeedsCpu))
        {
            LastWasGpu = false;
            _cpu.Composite(target, layers, frameFor, backgroundArgb, ctx);
            return;
        }
        try
        {
            DrawGpu(target, layers, frameFor, backgroundArgb, ctx);
            LastWasGpu = true;
        }
        catch (Exception e)
        {
            AppLog.Write("GPU preview failed, using CPU from now on: " + e.Message);
            _failed = true;
            LastWasGpu = false;
            ResetResources();
            _cpu.Composite(target, layers, frameFor, backgroundArgb, ctx);
        }
    }

    private static bool NeedsCpu(Layer l) => l.Kind == LayerKind.Adjustment || l.Dissolve != null || l.RevealCircle != null || l.MatteLayer != null || l.Shadow != null || l.Wipe != null
        || (l.Projection != null && l.Kind == LayerKind.Solid)
        || (l.Kind == LayerKind.Solid && (l.Masks.Count > 0 || l.Effects.Count > 0)); // solids are 4×4 swatches: masks need full-size sampling

    private static Color ToColor(uint argb) => Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);

    private void DrawGpu(BgraFrame target, IReadOnlyList<Layer> layers, Func<Layer, BgraFrame?> frameFor, uint bg, CompositeContext ctx)
    {
        _device ??= RenderDevice.Get();
        int W = target.Width, H = target.Height;
        if (_accum == null || _accum.SizeInPixels.Width != W || _accum.SizeInPixels.Height != H)
        {
            _accum?.Dispose(); _scratch?.Dispose();
            _accum = new CanvasRenderTarget(_device, W, H, 96);
            _scratch = new CanvasRenderTarget(_device, W, H, 96);
        }
        double k = W / (double)ctx.SeqWidth;
        using (var ds = _accum.CreateDrawingSession()) ds.Clear(ToColor(bg | 0xFF000000));

        var seen = new HashSet<BgraFrame>(ReferenceEqualityComparer.Instance);
        foreach (var l in layers)
        {
            if (l.Opacity <= 0.0005) continue;
            var clip = new Rect(l.Reveal.X * W, l.Reveal.Y * H, l.Reveal.W * W, l.Reveal.H * H);

            if (l.Kind == LayerKind.Solid && l.Clip == null && l.Masks.Count == 0 && l.Effects.Count == 0)
            {
                DrawLayer(ds2 => ds2.FillRectangle(clip, ToColor(l.SolidArgb)), l, clip, blur: 0);
                continue;
            }
            var src = l.Kind == LayerKind.Solid ? SolidFrame(l.SolidArgb) : frameFor(l);
            if (src == null) continue;
            var lay = CpuCompositor.ResolveLayout(l, src, ctx);
            double perPx = CpuCompositor.SourcePerCanvasPixel(lay, src);
            // Blur runs on the GPU; every other effect and the masks are prepared on the CPU at source size.
            double blur = 0;
            var cpuEffects = new List<ResolvedEffect>();
            foreach (var e in lay.Effects)
            {
                if (e.Type == EffectType.GaussianBlur && cpuEffects.Count == 0) blur = Math.Sqrt(blur * blur + e["radius"] * e["radius"]);
                else cpuEffects.Add(e);
            }
            if (cpuEffects.Count > 0 && blur > 0) { cpuEffects = lay.Effects.ToList(); blur = 0; } // keep effect order exact
            bool prepared = cpuEffects.Count > 0 || lay.Masks.Count > 0;
            if (cpuEffects.Count > 0) src = EffectEngine.Apply(src.Copy(), cpuEffects, perPx, lay, ctx);
            if (lay.Masks.Count > 0) { if (!prepared || cpuEffects.Count == 0) src = src.Copy(); CpuCompositor.BakeMasks(src, lay, perPx); }

            var m = CpuCompositor.PixelTransform(lay, src, k);
            var mat = new Matrix3x2((float)m.A, (float)m.B, (float)m.C, (float)m.D, (float)m.Tx, (float)m.Ty);
            if (l.Kind == LayerKind.Solid && !prepared)
            {
                // A colour solid is a filled rectangle with crisp, anti-aliased edges.
                var col = ToColor(l.SolidArgb); var sw0 = src.Width; var sh0 = src.Height;
                DrawLayer(ds2 => { ds2.Transform = mat; ds2.FillRectangle(0, 0, sw0, sh0, col); ds2.Transform = Matrix3x2.Identity; }, lay, clip, blur * k);
                continue;
            }
            var bmp = Upload(src, cacheable: !prepared && l.Kind != LayerKind.Media);
            seen.Add(src);
            if (lay.Projection is FlowCut.Core.Rendering.Homography proj)
            {
                // 3D layer: Direct2D's 3D transform does the perspective divide (row-vector 4×4 from the homography).
                var h = proj.Scaled(k, lay.ContentW / src.Width, lay.ContentH / src.Height);
                var m4 = new Matrix4x4(
                    (float)h.M00, (float)h.M10, 0, (float)h.M20,
                    (float)h.M01, (float)h.M11, 0, (float)h.M21,
                    0, 0, 1, 0,
                    (float)h.M02, (float)h.M12, 0, (float)h.M22);
                var b3 = bmp;
                DrawLayer(ds2 => ds2.DrawImage(new Transform3DEffect { Source = b3, TransformMatrix = m4, InterpolationMode = CanvasImageInterpolation.Linear }), lay, clip, blur * k);
                if (!(l.Kind != LayerKind.Media && !prepared)) bmp.Dispose();
                continue;
            }
            bool smooth = Math.Abs(m.ScaleFactor - 1) > 1e-3 || !m.IsAxisAligned;
            DrawLayer(ds2 =>
            {
                ds2.Transform = mat;
                ds2.DrawImage(bmp, new Rect(0, 0, src.Width, src.Height), new Rect(0, 0, src.Width, src.Height), 1f,
                    smooth ? CanvasImageInterpolation.Linear : CanvasImageInterpolation.NearestNeighbor);
                ds2.Transform = Matrix3x2.Identity;
            }, lay, clip, blur * k);
            if (!(l.Kind != LayerKind.Media && !prepared)) bmp.Dispose();
        }
        TrimCache(seen);

        _readback ??= new byte[W * H * 4];
        if (_readback.Length != W * H * 4) _readback = new byte[W * H * 4];
        _accum.GetPixelBytes(_readback.AsBuffer());
        Buffer.BlockCopy(_readback, 0, target.Data, 0, W * H * 4); // background is opaque, so premultiplied == straight
    }

    /// <summary>Draws one layer with its opacity, reveal clip, optional blur and blend mode onto the accumulator.</summary>
    private void DrawLayer(Action<CanvasDrawingSession> draw, Layer l, Rect clip, double blur)
    {
        float op = (float)Math.Clamp(l.Opacity, 0, 1);
        if (l.Blend == BlendMode.Normal && blur < 0.3)
        {
            using var ds = _accum!.CreateDrawingSession();
            using (ds.CreateLayer(op, clip)) draw(ds);
            return;
        }
        // Draw into scratch, then blur/blend it onto the accumulator.
        using (var ds = _scratch!.CreateDrawingSession())
        {
            ds.Clear(Color.FromArgb(0, 0, 0, 0));
            using (ds.CreateLayer(1f, clip)) draw(ds);
        }
        ICanvasImage layer = blur >= 0.3 ? new GaussianBlurEffect { Source = _scratch, BlurAmount = (float)blur, BorderMode = EffectBorderMode.Soft, Optimization = EffectOptimization.Balanced } : _scratch;
        if (op < 0.9995f) layer = new OpacityEffect { Source = layer, Opacity = op };
        if (l.Blend == BlendMode.Normal)
        {
            using var ds = _accum!.CreateDrawingSession();
            ds.DrawImage(layer);
            return;
        }
        if (l.Blend == BlendMode.Add)
        {
            using var ds = _accum!.CreateDrawingSession();
            ds.Blend = CanvasBlend.Add;
            ds.DrawImage(layer);
            return;
        }
        // Blend modes read the current picture, so blend into a copy and swap.
        using var copy = new CanvasRenderTarget(_device!, _accum!.SizeInPixels.Width, _accum.SizeInPixels.Height, 96);
        using (var ds = copy.CreateDrawingSession()) ds.DrawImage(_accum);
        var blend = new BlendEffect
        {
            Background = copy, Foreground = layer,
            Mode = l.Blend switch
            {
                BlendMode.Multiply => BlendEffectMode.Multiply,
                BlendMode.Screen => BlendEffectMode.Screen,
                BlendMode.Overlay => BlendEffectMode.Overlay,
                BlendMode.Darken => BlendEffectMode.Darken,
                BlendMode.Lighten => BlendEffectMode.Lighten,
                BlendMode.SoftLight => BlendEffectMode.SoftLight,
                BlendMode.Difference => BlendEffectMode.Difference,
                _ => BlendEffectMode.Multiply,
            },
        };
        using (var ds = _accum.CreateDrawingSession()) { ds.Blend = CanvasBlend.Copy; ds.DrawImage(blend); }
    }

    private CanvasBitmap Upload(BgraFrame f, bool cacheable)
    {
        if (cacheable && _cache.TryGetValue(f, out var cached)) return cached;
        byte[] bytes = f.Data;
        if (!f.IsOpaque)
        {
            // Direct2D wants premultiplied alpha; the engine keeps straight alpha.
            bytes = new byte[f.Data.Length];
            var s = f.Data;
            Parallel.For(0, f.Height, y =>
            {
                int o = y * f.Stride;
                for (int i = o; i < o + f.Stride; i += 4)
                {
                    int a = s[i + 3];
                    bytes[i] = (byte)((s[i] * a + 127) / 255); bytes[i + 1] = (byte)((s[i + 1] * a + 127) / 255);
                    bytes[i + 2] = (byte)((s[i + 2] * a + 127) / 255); bytes[i + 3] = (byte)a;
                }
            });
        }
        var bmp = CanvasBitmap.CreateFromBytes(_device!, bytes, f.Width, f.Height, Windows.Graphics.DirectX.DirectXPixelFormat.B8G8R8A8UIntNormalized, 96,
            f.IsOpaque ? CanvasAlphaMode.Ignore : CanvasAlphaMode.Premultiplied);
        if (cacheable)
        {
            _cache[f] = bmp;
            _cacheOrder.Enqueue(f);
        }
        return bmp;
    }

    private void TrimCache(HashSet<BgraFrame> inUse)
    {
        while (_cacheOrder.Count > 24)
        {
            var old = _cacheOrder.Dequeue();
            if (inUse.Contains(old)) { _cacheOrder.Enqueue(old); break; }
            if (_cache.Remove(old, out var b)) b.Dispose();
        }
    }

    private static readonly Dictionary<uint, BgraFrame> Solids = new();
    private static BgraFrame SolidFrame(uint argb)
    {
        lock (Solids)
        {
            if (!Solids.TryGetValue(argb, out var f)) { f = new BgraFrame(4, 4); f.Fill(argb); f.IsOpaque = argb >> 24 == 255; Solids[argb] = f; }
            return f;
        }
    }

    private void ResetResources()
    {
        foreach (var b in _cache.Values) b.Dispose();
        _cache.Clear(); _cacheOrder.Clear();
        _accum?.Dispose(); _scratch?.Dispose(); _accum = _scratch = null;
    }

    public void Dispose() => ResetResources();
}
