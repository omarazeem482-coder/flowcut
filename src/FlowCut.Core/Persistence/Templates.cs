using System.Text.Json;
using FlowCut.Core.Model;

namespace FlowCut.Core.Persistence;

/// <summary>A reusable group of clips (titles, lower thirds, intros…) saved by the user, like Essential Graphics.</summary>
public sealed class ClipTemplate
{
    public string Name { get; set; } = "Template";
    /// <summary>Clips with start times relative to the first one, and Row = which of the template's tracks (0 = lowest).</summary>
    public List<TemplateClip> Clips { get; set; } = new();
    /// <summary>Media the clips use (found again by path when inserted).</summary>
    public List<MediaAsset> Media { get; set; } = new();

    public string ToJson() => JsonSerializer.Serialize(this, ProjectSerializer.Options);
    public static ClipTemplate FromJson(string json) => JsonSerializer.Deserialize<ClipTemplate>(json, ProjectSerializer.Options) ?? throw new InvalidDataException("Not a FlowCut template.");
    public const string Extension = ".flowtemplate";
}

public sealed class TemplateClip
{
    public int Row { get; set; }
    public Clip Clip { get; set; } = new();
}
