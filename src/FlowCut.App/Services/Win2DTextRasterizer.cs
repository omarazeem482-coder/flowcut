using System.Numerics;
using FlowCut.Core.Model;
using FlowCut.Core.Rendering;
using FlowCut.Core.Time;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.Text;
using Windows.UI;

namespace FlowCut.App.Services;

/// <summary>
/// Renders text layers with DirectWrite through Win2D: any installed font, outline,
/// shadow, background box and per-character/word/line animators. Works on any thread
/// (preview worker and export) using the shared GPU device.
/// </summary>
public sealed class Win2DTextRasterizer : ITextRasterizer
{
    private readonly object _gate = new();
    private string? _lastKey;
    private BgraFrame? _last;

    public BgraFrame? Render(TextLayer t, int width, int height, double scale, long localTime)
    {
        double progress = t.Animator == TextAnimator.None ? 1 : Math.Clamp(localTime / (double)Math.Max(1, t.AnimatorDuration), 0, 1);
        // Static text is rendered once and reused until something changes.
        string key = $"{t.Text}|{t.Font}|{t.Size}|{t.Color}|{t.Bold}|{t.Italic}|{t.Align}|{t.OutlineWidth}|{t.OutlineColor}|{t.Shadow}|{t.Background}|{t.Animator}|{t.HighlightStart}:{t.HighlightLength}:{t.HighlightColor}|{(progress >= 1 ? 1 : Math.Round(progress, 3))}|{width}x{height}|{scale:0.###}";
        lock (_gate)
        {
            if (key == _lastKey && _last != null) return _last;
            try
            {
                var frame = Draw(t, width, height, (float)scale, progress);
                _lastKey = key; _last = frame;
                return frame;
            }
            catch (Exception e)
            {
                AppLog.Write("Text render: " + e.Message);
                return null;
            }
        }
    }

    private static Color ParseColor(string hex, byte alpha = 255)
    {
        uint argb = FrameEvaluator.ParseColor(hex);
        byte a = hex.TrimStart('#').Length == 8 ? (byte)(argb >> 24) : alpha;
        return Color.FromArgb(a, (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);
    }

    private static BgraFrame Draw(TextLayer t, int width, int height, float scale, double progress)
    {
        var device = CanvasDevice.GetSharedDevice();
        using var target = new CanvasRenderTarget(device, width, height, 96);
        using (var ds = target.CreateDrawingSession())
        {
            ds.Clear(Color.FromArgb(0, 0, 0, 0));
            ds.Antialiasing = CanvasAntialiasing.Antialiased;
            ds.TextAntialiasing = CanvasTextAntialiasing.Grayscale;
            using var format = new CanvasTextFormat
            {
                FontFamily = t.Font,
                FontSize = (float)Math.Max(1, t.Size * scale),
                FontWeight = t.Bold ? Microsoft.UI.Text.FontWeights.Bold : Microsoft.UI.Text.FontWeights.Normal,
                FontStyle = t.Italic ? Windows.UI.Text.FontStyle.Italic : Windows.UI.Text.FontStyle.Normal,
                HorizontalAlignment = t.Align switch { TextAlign.Left => CanvasHorizontalAlignment.Left, TextAlign.Right => CanvasHorizontalAlignment.Right, _ => CanvasHorizontalAlignment.Center },
                WordWrapping = CanvasWordWrapping.Wrap,
            };
            float maxW = width * 0.9f;
            var fill = ParseColor(t.Color);
            var lines = t.Text.Replace("\r", "").Split('\n');
            using var full = new CanvasTextLayout(ds, t.Text.Replace("\r", ""), format, maxW, height);
            var bounds = full.LayoutBounds;
            float ox = (width - maxW) / 2f, oy = (float)((height - bounds.Height) / 2);

            // Background box
            if (!string.IsNullOrEmpty(t.Background))
            {
                float pad = (float)(t.Size * scale * 0.3);
                var box = full.DrawBounds;
                ds.FillRoundedRectangle((float)(ox + box.X - pad), (float)(oy + box.Y - pad / 2), (float)(box.Width + pad * 2), (float)(box.Height + pad), pad / 2, pad / 2, ParseColor(t.Background, 160));
            }

            if (t.Animator == TextAnimator.SlideUpByLine)
            {
                // Each line rises and fades in, one after another.
                float lineH = (float)(bounds.Height / Math.Max(1, lines.Length));
                for (int i = 0; i < lines.Length; i++)
                {
                    double u = Math.Clamp(progress * lines.Length - i, 0, 1);
                    double e = Animation.Ease(EasingKind.EaseOut, u);
                    if (u <= 0) continue;
                    using var lt = new CanvasTextLayout(ds, lines[i], format, maxW, lineH * 2);
                    DrawLayout(ds, lt, t, scale, new Vector2(ox, oy + i * lineH + (float)((1 - e) * lineH * 0.6)), fill, (float)e);
                }
            }
            else
            {
                bool revealing = t.Animator != TextAnimator.None && progress < 1;
                if (revealing) ApplyRevealColors(full, t, fill, progress);
                int len = full.LineMetrics.Sum(l => l.CharacterCount);
                if (t.HighlightLength > 0 && t.HighlightStart >= 0 && t.HighlightStart < len)
                    full.SetColor(t.HighlightStart, Math.Min(t.HighlightLength, len - t.HighlightStart), ParseColor(t.HighlightColor));
                // Outline and shadow are drawn from the whole text's outline, so they wait until the reveal finishes.
                var style = revealing ? new TextLayer { Shadow = false, OutlineWidth = 0, Size = t.Size } : t;
                DrawLayout(ds, full, style, scale, new Vector2(ox, oy), fill, 1);
            }
        }
        // Win2D gives premultiplied BGRA; the engine uses straight alpha.
        var bytes = target.GetPixelBytes();
        for (int i = 0; i < bytes.Length; i += 4)
        {
            int a = bytes[i + 3];
            if (a is 0 or 255) continue;
            bytes[i] = (byte)Math.Min(255, bytes[i] * 255 / a);
            bytes[i + 1] = (byte)Math.Min(255, bytes[i + 1] * 255 / a);
            bytes[i + 2] = (byte)Math.Min(255, bytes[i + 2] * 255 / a);
        }
        return new BgraFrame(width, height, bytes);
    }

    /// <summary>Typewriter / fade by character / fade by word: per-character colours on the layout.</summary>
    private static void ApplyRevealColors(CanvasTextLayout layout, TextLayer t, Color fill, double progress)
    {
        string text = t.Text.Replace("\r", "");
        int n = text.Length;
        if (n == 0) return;
        if (t.Animator == TextAnimator.FadeByWord)
        {
            var words = System.Text.RegularExpressions.Regex.Matches(text, @"\S+");
            for (int w = 0; w < words.Count; w++)
            {
                double u = Math.Clamp(progress * words.Count - w, 0, 1);
                layout.SetColor(words[w].Index, words[w].Length, Color.FromArgb((byte)(fill.A * u), fill.R, fill.G, fill.B));
            }
            return;
        }
        for (int i = 0; i < n; i++)
        {
            double u = t.Animator == TextAnimator.Typewriter
                ? (i < progress * n ? 1 : 0)
                : Math.Clamp(progress * (n + 4) - i, 0, 4) / 4; // soft fade front
            layout.SetColor(i, 1, Color.FromArgb((byte)(fill.A * u), fill.R, fill.G, fill.B));
        }
    }

    private static void DrawLayout(CanvasDrawingSession ds, CanvasTextLayout layout, TextLayer t, float scale, Vector2 at, Color fill, float opacity)
    {
        using var geo = CanvasGeometry.CreateText(layout);
        if (t.Shadow)
        {
            using var shadowSrc = new CanvasCommandList(ds);
            using (var sds = shadowSrc.CreateDrawingSession()) sds.FillGeometry(geo, at, Color.FromArgb((byte)(160 * opacity), 0, 0, 0));
            using var blur = new GaussianBlurEffect { Source = shadowSrc, BlurAmount = (float)(t.Size * scale * 0.06) };
            ds.DrawImage(blur, new Vector2(0, (float)(t.Size * scale * 0.05)));
        }
        if (t.OutlineWidth > 0)
        {
            var oc = ParseColor(t.OutlineColor);
            using var stroke = new CanvasStrokeStyle { LineJoin = CanvasLineJoin.Round };
            ds.DrawGeometry(geo, at, Color.FromArgb((byte)(oc.A * opacity), oc.R, oc.G, oc.B), (float)(t.OutlineWidth * 2 * scale), stroke);
        }
        if (opacity >= 0.999f) ds.DrawTextLayout(layout, at, fill);
        else ds.DrawTextLayout(layout, at, Color.FromArgb((byte)(fill.A * opacity), fill.R, fill.G, fill.B));
    }
}
