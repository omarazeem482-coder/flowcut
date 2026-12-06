using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Microsoft.Graphics.Canvas.Effects;
using Windows.UI;

namespace FlowCut.App.Services;

/// <summary>Renders designed backgrounds (gradients, glows, patterns) to a PNG for use behind a cut-out.</summary>
public static class BackgroundMaker
{
    public enum Style { LinearGradient, RadialGlow, Aurora, Bokeh, Dots, Grid, Stripes, Vignette }

    public static readonly (Style Id, string Name)[] Styles =
    {
        (Style.LinearGradient, "Gradient"), (Style.RadialGlow, "Radial glow"), (Style.Aurora, "Aurora"),
        (Style.Bokeh, "Bokeh"), (Style.Dots, "Dots"), (Style.Grid, "Grid"), (Style.Stripes, "Stripes"), (Style.Vignette, "Vignette"),
    };

    public static Color Parse(string? hex, byte alpha = 255)
    {
        hex = (hex ?? "#000000").TrimStart('#');
        if (hex.Length == 8) { alpha = Convert.ToByte(hex.Substring(0, 2), 16); hex = hex.Substring(2); }
        if (hex.Length != 6) hex = "000000";
        return Color.FromArgb(alpha, Convert.ToByte(hex.Substring(0, 2), 16), Convert.ToByte(hex.Substring(2, 2), 16), Convert.ToByte(hex.Substring(4, 2), 16));
    }

    /// <summary>A quick two-colour palette guessed from words (not AI — just a handy shortcut).</summary>
    public static (string A, string B, Style Style) Palette(string words)
    {
        var w = (words ?? "").ToLowerInvariant();
        (string, string, Style) P(string a, string b, Style s = Style.Aurora) => (a, b, s);
        if (w.Contains("sunset") || w.Contains("dusk")) return P("#ff7e5f", "#feb47b");
        if (w.Contains("ocean") || w.Contains("sea") || w.Contains("water")) return P("#2193b0", "#6dd5ed");
        if (w.Contains("forest") || w.Contains("green") || w.Contains("nature")) return P("#134e5e", "#71b280");
        if (w.Contains("night") || w.Contains("space") || w.Contains("dark")) return P("#0f2027", "#2c5364", Style.Bokeh);
        if (w.Contains("pink") || w.Contains("rose")) return P("#ee9ca7", "#ffdde1");
        if (w.Contains("purple") || w.Contains("violet")) return P("#654ea3", "#eaafc8");
        if (w.Contains("fire") || w.Contains("red") || w.Contains("lava")) return P("#f00000", "#dc281e");
        if (w.Contains("gold") || w.Contains("sun") || w.Contains("warm")) return P("#f7971e", "#ffd200");
        if (w.Contains("mint") || w.Contains("fresh")) return P("#00b09b", "#96c93d");
        if (w.Contains("studio") || w.Contains("clean") || w.Contains("grey") || w.Contains("gray")) return P("#2b2b2e", "#4a4a52", Style.RadialGlow);
        return P("#1e3c72", "#2a5298");
    }

    public static async Task<string> RenderAsync(Style style, string hexA, string hexB, int w, int h, string path)
    {
        var device = RenderDevice.Get();
        Color a = Parse(hexA), b = Parse(hexB);
        using var rt = new CanvasRenderTarget(device, w, h, 96);
        using (var ds = rt.CreateDrawingSession())
        {
            ds.Clear(a);
            var rnd = new Random(1234);
            switch (style)
            {
                case Style.LinearGradient:
                    using (var br = new CanvasLinearGradientBrush(device, a, b) { StartPoint = new(0, 0), EndPoint = new(w, h) })
                        ds.FillRectangle(0, 0, w, h, br);
                    break;
                case Style.RadialGlow:
                    using (var br = new CanvasRadialGradientBrush(device, b, a) { Center = new(w / 2f, h / 2f), RadiusX = w * 0.75f, RadiusY = h * 0.75f })
                        ds.FillRectangle(0, 0, w, h, br);
                    break;
                case Style.Vignette:
                    using (var br = new CanvasRadialGradientBrush(device, a, b) { Center = new(w / 2f, h / 2f), RadiusX = w * 0.8f, RadiusY = h * 0.8f })
                        ds.FillRectangle(0, 0, w, h, br);
                    break;
                case Style.Aurora:
                    using (var cl = new CanvasCommandList(device))
                    {
                        using (var cds = cl.CreateDrawingSession())
                        {
                            cds.Clear(a);
                            for (int i = 0; i < 6; i++)
                            {
                                var c = i % 2 == 0 ? b : Mix(a, b, 0.5f);
                                float cx = (float)rnd.NextDouble() * w, cy = (float)rnd.NextDouble() * h, r = w * (0.25f + (float)rnd.NextDouble() * 0.3f);
                                using var blob = new CanvasRadialGradientBrush(device, Color.FromArgb(220, c.R, c.G, c.B), Color.FromArgb(0, c.R, c.G, c.B)) { Center = new(cx, cy), RadiusX = r, RadiusY = r };
                                cds.FillRectangle(0, 0, w, h, blob);
                            }
                        }
                        var blur = new GaussianBlurEffect { Source = cl, BlurAmount = w * 0.06f };
                        ds.DrawImage(blur);
                    }
                    break;
                case Style.Bokeh:
                    for (int i = 0; i < 60; i++)
                    {
                        float r = w * (0.01f + (float)rnd.NextDouble() * 0.06f);
                        var c = Mix(a, b, (float)rnd.NextDouble());
                        ds.FillCircle((float)rnd.NextDouble() * w, (float)rnd.NextDouble() * h, r, Color.FromArgb((byte)(40 + rnd.Next(120)), c.R, c.G, c.B));
                    }
                    break;
                case Style.Dots:
                    float gap = w / 28f;
                    for (float y = gap; y < h; y += gap)
                        for (float x = gap; x < w; x += gap)
                            ds.FillCircle(x, y, gap * 0.16f, b);
                    break;
                case Style.Grid:
                    float g = w / 24f;
                    for (float x = 0; x <= w; x += g) ds.DrawLine(x, 0, x, h, b, 2);
                    for (float y = 0; y <= h; y += g) ds.DrawLine(0, y, w, y, b, 2);
                    break;
                case Style.Stripes:
                    float sw = w / 16f;
                    for (float x = -h; x < w; x += sw * 2)
                        using (var geo = Microsoft.Graphics.Canvas.Geometry.CanvasGeometry.CreatePolygon(device, new System.Numerics.Vector2[] { new(x, 0), new(x + sw, 0), new(x + sw + h, h), new(x + h, h) }))
                            ds.FillGeometry(geo, b);
                    break;
            }
        }
        await rt.SaveAsync(path, CanvasBitmapFileFormat.Png);
        return path;
    }

    static Color Mix(Color a, Color b, float t) => Color.FromArgb(255,
        (byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));
}
