namespace FlowCut.Core.Model;

/// <summary>
/// One-click text styles (like CapCut's text templates): font, size, colour, outline, shadow, a background
/// bar and an animator, all set together. The clip's actual words are kept.
/// </summary>
public static class TitlePresets
{
    public sealed record Title(string Id, string Name, string Hint, Action<TextLayer> Apply);

    public static readonly Title[] All =
    {
        new("clean", "Clean", "White, bold, soft shadow", t =>
        { t.Font = "Segoe UI"; t.Bold = true; t.Italic = false; t.Color = "#FFFFFF"; t.OutlineWidth = 0; t.Shadow = true; t.Background = null; t.Curve = 0; t.Tracking = 0; }),
        new("outline", "Outlined", "White with a black outline", t =>
        { t.Font = "Segoe UI"; t.Bold = true; t.Color = "#FFFFFF"; t.OutlineWidth = 6; t.OutlineColor = "#000000"; t.Shadow = false; t.Background = null; }),
        new("impact", "Meme", "Big Impact caps, thick outline", t =>
        { t.Font = "Impact"; t.Bold = true; t.Color = "#FFFFFF"; t.OutlineWidth = 8; t.OutlineColor = "#000000"; t.Shadow = false; t.Size = 120; t.Background = null; }),
        new("headline", "Headline", "Huge bold statement", t =>
        { t.Font = "Segoe UI"; t.Bold = true; t.Color = "#FFFFFF"; t.Size = 150; t.OutlineWidth = 0; t.Shadow = true; t.Tracking = -2; t.Background = null; }),
        new("subtitle", "Subtitle", "Readable caption on a dark bar", t =>
        { t.Font = "Segoe UI"; t.Bold = true; t.Color = "#FFFFFF"; t.Size = 64; t.OutlineWidth = 0; t.Shadow = false; t.Background = "#99000000"; }),
        new("boxed", "Boxed", "Text on a solid colour block", t =>
        { t.Font = "Segoe UI"; t.Bold = true; t.Color = "#111111"; t.Background = "#FFE14D"; t.OutlineWidth = 0; t.Shadow = false; }),
        new("neon", "Neon", "Bright glow colour", t =>
        { t.Font = "Segoe UI"; t.Bold = true; t.Color = "#39FF14"; t.OutlineWidth = 2; t.OutlineColor = "#0A3D0A"; t.Shadow = true; t.Background = null; }),
        new("elegant", "Elegant", "Light italic serif", t =>
        { t.Font = "Georgia"; t.Bold = false; t.Italic = true; t.Color = "#FFFFFF"; t.OutlineWidth = 0; t.Shadow = true; t.Tracking = 2; t.Background = null; }),
        new("pop", "Pop", "Yellow with letters that pop in", t =>
        { t.Font = "Segoe UI"; t.Bold = true; t.Color = "#FFD400"; t.OutlineWidth = 5; t.OutlineColor = "#1A1A1A"; t.Shadow = false; t.Animator = TextAnimator.PopLetters; t.Background = null; }),
        new("typewriter", "Typewriter", "Types itself out", t =>
        { t.Font = "Consolas"; t.Bold = false; t.Color = "#FFFFFF"; t.OutlineWidth = 0; t.Shadow = true; t.Animator = TextAnimator.Typewriter; t.Background = "#80000000"; }),
        new("wave", "Wave", "Letters bob in a wave", t =>
        { t.Font = "Segoe UI"; t.Bold = true; t.Color = "#FFFFFF"; t.OutlineWidth = 4; t.OutlineColor = "#000000"; t.Shadow = false; t.Animator = TextAnimator.WaveLoop; t.Background = null; }),
        new("curved", "Curved", "Bends text into a smile", t =>
        { t.Font = "Segoe UI"; t.Bold = true; t.Color = "#FFFFFF"; t.OutlineWidth = 4; t.OutlineColor = "#000000"; t.Shadow = false; t.Curve = 45; t.Background = null; }),
    };

    public static Title? Find(string id) => All.FirstOrDefault(x => x.Id == id);

    /// <summary>Applies a style to a text layer, keeping its words.</summary>
    public static void Apply(TextLayer text, string id)
    {
        if (Find(id) is { } title) title.Apply(text);
    }
}
