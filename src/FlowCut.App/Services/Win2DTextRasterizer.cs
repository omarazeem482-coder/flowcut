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
        double progress = t.Animator == TextAnimator.None ? 1
            : t.Animator == TextAnimator.WaveLoop ? Math.Round(localTime / (double)FlowCut.Core.Time.Flicks.PerSecond, 3) // seconds: it never settles
            : Math.Clamp(localTime / (double)Math.Max(1, t.AnimatorDuration), 0, 1);
        // Static text is rendered once and reused until something changes.
        string key = $"{t.Text}|{t.Font}|{t.Size}|{t.Color}|{t.Bold}|{t.Italic}|{t.Align}|{t.OutlineWidth}|{t.OutlineColor}|{t.Shadow}|{t.Background}|{t.Animator}|{t.HighlightStart}:{t.HighlightLength}:{t.HighlightColor}|{t.Curve}|{t.Tracking}|{(progress >= 1 ? 1 : Math.Round(progress, 3))}|{width}x{height}|{scale:0.###}";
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
        var device = RenderDevice.Get();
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
            using var full = new CanvasTextLayout(ds, t.Text.Replace("\r", ""), format, maxW, height) { Options = CanvasDrawTextOptions.EnableColorFont }; // emoji in colour
            if (Math.Abs(t.Tracking) > 0.01)
                full.SetCharacterSpacing(0, Math.Max(1, t.Text.Replace("\r", "").Length), 0, (float)(t.Tracking / 100 * t.Size * scale), 0);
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
                    using var lt = new CanvasTextLayout(ds, lines[i], format, maxW, lineH * 2) { Options = CanvasDrawTextOptions.EnableColorFont };
                    DrawLayout(ds, lt, t, scale, new Vector2(ox, oy + i * lineH + (float)((1 - e) * lineH * 0.6)), fill, (float)e);
                }
            }
            else if ((PerLetter(t.Animator) && (IsLoop(t.Animator) || progress < 1)) || Math.Abs(t.Curve) > 0.5)
            {
                DrawLetters(ds, full, format, t, scale, new Vector2(ox, oy), fill, progress);
            }
            else
            {
                bool revealing = t.Animator != TextAnimator.None && !PerLetter(t.Animator) && progress < 1;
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

    private static bool PerLetter(TextAnimator a) => a is TextAnimator.BounceLetters or TextAnimator.PopLetters or TextAnimator.RotateLetters
        or TextAnimator.BlurLetters or TextAnimator.DropLetters or TextAnimator.WaveLoop
        or TextAnimator.ZoomLetters or TextAnimator.SlideLetters or TextAnimator.FloatLoop or TextAnimator.SwayLoop or TextAnimator.PulseLoop;

    private static bool IsLoop(TextAnimator a) => a is TextAnimator.WaveLoop or TextAnimator.FloatLoop or TextAnimator.SwayLoop or TextAnimator.PulseLoop;

    /// <summary>
    /// Per-letter animation: every letter (or word, for joined scripts like Arabic, whose letters must stay
    /// connected) is drawn on its own with its own offset, scale, rotation, blur and opacity.
    /// </summary>
    private static void DrawLetters(CanvasDrawingSession ds, CanvasTextLayout full, CanvasTextFormat format, TextLayer t, float scale, Vector2 origin, Color fill, double progress)
    {
        string text = t.Text.Replace("\r", "");
        bool joined = text.Any(ch => ch >= 0x0590 && ch <= 0x08FF); // Hebrew/Arabic ranges: animate whole words
        var units = joined
            ? System.Text.RegularExpressions.Regex.Matches(text, @"\S+").Select(m => (m.Index, m.Length)).ToList()
            : Enumerable.Range(0, text.Length).Where(i => !char.IsWhiteSpace(text[i]) && !char.IsLowSurrogate(text[i]))
                .Select(i => (i, char.IsHighSurrogate(text[i]) && i + 1 < text.Length ? 2 : 1)).ToList();
        if (units.Count == 0) return;
        using var unitFormat = new CanvasTextFormat
        {
            FontFamily = format.FontFamily, FontSize = format.FontSize, FontWeight = format.FontWeight, FontStyle = format.FontStyle,
            WordWrapping = CanvasWordWrapping.NoWrap, HorizontalAlignment = CanvasHorizontalAlignment.Left,
        };
        float size = (float)(t.Size * scale);
        int n = units.Count;
        // Curved text: each letter is moved onto an arc around the middle of its line and turned to follow it.
        double bend = Math.Clamp(t.Curve, -100, 100) / 100 * Math.PI;
        double textW = Math.Max(1, full.DrawBounds.Width), arcR = Math.Abs(bend) > 1e-3 ? textW / Math.Abs(bend) : 0;
        double midX = full.DrawBounds.X + full.DrawBounds.Width / 2;
        for (int i = 0; i < n; i++)
        {
            var (start, len) = units[i];
            var regions = full.GetCharacterRegions(start, len);
            if (regions.Length == 0) continue;
            double x0 = regions.Min(g => g.LayoutBounds.X), y0 = regions.Min(g => g.LayoutBounds.Y);
            double x1 = regions.Max(g => g.LayoutBounds.X + g.LayoutBounds.Width), y1 = regions.Max(g => g.LayoutBounds.Y + g.LayoutBounds.Height);
            var r = new Windows.Foundation.Rect(x0, y0, x1 - x0, y1 - y0);
            // Staggered: each unit takes 35% of the animation time, starting one after another.
            double startAt = n == 1 ? 0 : i / (double)(n - 1) * 0.65;
            double u = PerLetter(t.Animator) ? Math.Clamp((progress - startAt) / 0.35, 0, 1) : 1;
            float dy = 0, dx = 0, sc = 1, rot = 0, blur = 0, op = 1;
            switch (t.Animator)
            {
                case TextAnimator.BounceLetters: dy = (float)((1 - Animation.Ease(EasingKind.Bounce, u)) * -size * 0.9); op = (float)Math.Min(1, u * 4); break;
                case TextAnimator.PopLetters: sc = (float)Math.Max(0, Animation.Ease(EasingKind.Overshoot, u)); op = (float)Math.Min(1, u * 3); break;
                case TextAnimator.RotateLetters: { double e = Animation.Ease(EasingKind.EaseOut, u); rot = (float)((1 - e) * -100); sc = (float)(0.4 + 0.6 * e); op = (float)e; break; }
                case TextAnimator.BlurLetters: { double e = Animation.Ease(EasingKind.EaseOut, u); blur = (float)((1 - e) * size * 0.35); op = (float)e; sc = (float)(1.25 - 0.25 * e); break; }
                case TextAnimator.DropLetters: { double e = Animation.Ease(EasingKind.EaseOut, u); dy = (float)((1 - e) * -size * 1.6); op = (float)e; break; }
                case TextAnimator.WaveLoop: dy = (float)(Math.Sin(progress * 5 - i * 0.55) * size * 0.12); break;
                case TextAnimator.ZoomLetters: { double e = Animation.Ease(EasingKind.EaseOut, u); sc = (float)(1.9 - 0.9 * e); op = (float)Math.Min(1, u * 3); break; }
                case TextAnimator.SlideLetters: { double e = Animation.Ease(EasingKind.EaseOut, u); dx = (float)((1 - e) * size * 0.9); op = (float)e; break; }
                case TextAnimator.FloatLoop: dy = (float)(Math.Sin(progress * 3 - i * 0.4) * size * 0.1); break;
                case TextAnimator.SwayLoop: rot = (float)(Math.Sin(progress * 3 - i * 0.4) * 8); break;
                case TextAnimator.PulseLoop: sc = (float)(1 + Math.Sin(progress * 4 - i * 0.3) * 0.08); break;
            }
            if (op <= 0.003f || sc <= 0.003f) continue;
            using var unit = new CanvasTextLayout(ds, text.Substring(start, len), unitFormat, 100000, 100000) { Options = CanvasDrawTextOptions.EnableColorFont };
            var pos = new Vector2(origin.X + (float)r.X, origin.Y + (float)r.Y);
            var centre = pos + new Vector2((float)r.Width / 2, (float)r.Height / 2);
            var shift = new Vector2(dx, dy);
            if (arcR > 0)
            {
                double a = (r.X + r.Width / 2 - midX) / arcR, sgn = Math.Sign(bend);
                shift += new Vector2((float)(arcR * Math.Sin(a) - (r.X + r.Width / 2 - midX)), (float)(sgn * arcR * (1 - Math.Cos(a))));
                rot += (float)(sgn * a * 180 / Math.PI);
            }
            var old = ds.Transform;
            ds.Transform = Matrix3x2.CreateTranslation(-centre) * Matrix3x2.CreateScale(sc) * Matrix3x2.CreateRotation(rot * MathF.PI / 180) * Matrix3x2.CreateTranslation(centre + shift) * old;
            if (blur > 0.5f)
            {
                using var cl = new CanvasCommandList(ds);
                using (var cds = cl.CreateDrawingSession()) DrawLayout(cds, unit, t, scale, pos, fill, op);
                using var fx = new GaussianBlurEffect { Source = cl, BlurAmount = blur, BorderMode = EffectBorderMode.Soft };
                ds.DrawImage(fx);
            }
            else DrawLayout(ds, unit, t, scale, pos, fill, op);
            ds.Transform = old;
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
