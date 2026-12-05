namespace FlowCut.Core.Model;

/// <summary>
/// CapCut-style one-click looks. Each is a small stack of ordinary effects (so every value stays editable),
/// tagged so a new filter replaces the previous one instead of piling up.
/// </summary>
public static class FilterPresets
{
    public sealed record Filter(string Id, string Name, string Hint, Func<List<Effect>> Build);

    private static Effect E(EffectType t, params (string, double)[] p)
    {
        var e = Effect.Create(t);
        foreach (var (k, v) in p) e.Params[k] = v;
        return e;
    }

    public static readonly Filter[] All =
    {
        new("cinematic", "Cinematic", "Teal shadows, warm skin", () => new()
        {
            E(EffectType.ColorWheels, ("liftR", -0.03), ("liftG", 0.01), ("liftB", 0.05), ("gainR", 1.08), ("gainG", 1.0), ("gainB", 0.9)),
            E(EffectType.ColorCorrect, ("contrast", 0.15), ("saturation", -0.05)),
            E(EffectType.Vignette, ("amount", 0.35)),
        }),
        new("vintage", "Vintage", "Washed, warm, grainy", () => new()
        {
            E(EffectType.ColorCorrect, ("saturation", -0.35), ("temperature", 0.25), ("contrast", -0.1)),
            E(EffectType.Levels, ("outBlack", 25)),
            E(EffectType.FilmGrain, ("amount", 0.2)),
            E(EffectType.Vignette, ("amount", 0.45)),
        }),
        new("warm", "Warm", "Golden hour", () => new() { E(EffectType.ColorCorrect, ("temperature", 0.35), ("saturation", 0.1)) }),
        new("cool", "Cool", "Crisp blue", () => new() { E(EffectType.ColorCorrect, ("temperature", -0.35), ("tint", 0.05), ("contrast", 0.05)) }),
        new("vivid", "Vivid", "Punchy colour", () => new() { E(EffectType.ColorCorrect, ("saturation", 0.45), ("contrast", 0.15)) }),
        new("faded", "Faded", "Soft matte blacks", () => new()
        {
            E(EffectType.Levels, ("outBlack", 40), ("outWhite", 235)),
            E(EffectType.ColorCorrect, ("saturation", -0.2)),
        }),
        new("noir", "Noir", "High-contrast black & white", () => new()
        {
            E(EffectType.BlackWhite, ("contrast", 1.4)),
            E(EffectType.Vignette, ("amount", 0.55)),
            E(EffectType.FilmGrain, ("amount", 0.12)),
        }),
        new("moody", "Moody", "Dark and muted", () => new()
        {
            E(EffectType.ColorCorrect, ("exposure", -0.3), ("contrast", 0.25), ("saturation", -0.25), ("shadows", -0.2)),
            E(EffectType.Vignette, ("amount", 0.4)),
        }),
        new("dreamy", "Dreamy", "Soft glow", () => new()
        {
            E(EffectType.Glow, ("threshold", 0.5), ("radius", 30), ("intensity", 0.8)),
            E(EffectType.ColorCorrect, ("saturation", -0.1), ("exposure", 0.15)),
        }),
        new("vhs", "VHS", "Old tape", () => new() { E(EffectType.Vhs, ("amount", 0.6)), E(EffectType.ChromaticAberration, ("amount", 4)) }),
        new("sunset", "Sunset", "Orange glow", () => new()
        {
            E(EffectType.Tint, ("r", 255), ("g", 150), ("b", 80), ("amount", 0.25)),
            E(EffectType.ColorCorrect, ("temperature", 0.2), ("contrast", 0.1)),
        }),
        new("matte", "Matte film", "Lifted blacks, fine grain", () => new()
        {
            E(EffectType.Levels, ("outBlack", 30)),
            E(EffectType.ColorWheels, ("liftG", 0.02)),
            E(EffectType.ColorCorrect, ("contrast", 0.1)),
            E(EffectType.FilmGrain, ("amount", 0.1)),
        }),
    };

    public const string Tag = "filter:";

    /// <summary>Replaces the clip's current filter (if any) with this one; null removes it.</summary>
    public static void Apply(Clip c, string? id)
    {
        c.Effects.RemoveAll(e => e.Preset?.StartsWith(Tag) == true);
        if (id == null) return;
        var f = All.First(x => x.Id == id);
        var stack = f.Build();
        foreach (var e in stack) e.Preset = Tag + id;
        c.Effects.InsertRange(0, stack); // looks go first; the user's own effects stay after them
    }
}
