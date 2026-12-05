using System.Text.Json.Serialization;
using FlowCut.Core.Time;

namespace FlowCut.Core.Model;

public enum TrackKind { Video, Audio }
public enum MediaKind { Video, Audio, Image }
public enum BlendMode { Normal, Add, Multiply, Screen, Overlay, Darken, Lighten }
public enum TransitionType { CrossDissolve, DipToBlack, DipToWhite, Wipe, Slide, Push }
public enum TransitionDirection { Left, Right, Up, Down }
public enum EasingKind { Linear, EaseIn, EaseOut, EaseInOut }

/// <summary>A file the project references. Times are flicks.</summary>
public sealed class MediaAsset
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Path { get; set; } = "";
    public string Name { get; set; } = "";
    public MediaKind Kind { get; set; }
    /// <summary>Source length. 0 for still images (unbounded).</summary>
    public long Duration { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public FrameRate? FrameRate { get; set; }
    public bool HasVideo { get; set; }
    public bool HasAudio { get; set; }
    public int SampleRate { get; set; }
    public int Channels { get; set; }
    public string? VideoCodec { get; set; }
    public int Rotation { get; set; }
    public bool NeedsProxy { get; set; }
    public string? ProxyPath { get; set; }

    [JsonIgnore] public bool IsStill => Kind == MediaKind.Image;
    /// <summary>The file decoders should read: the proxy when one exists.</summary>
    [JsonIgnore] public string DecodePath => !string.IsNullOrEmpty(ProxyPath) && File.Exists(ProxyPath) ? ProxyPath! : Path;

    public MediaAsset Clone() => (MediaAsset)MemberwiseClone();
}

/// <summary>A transition centred on the cut at the start of the clip that owns it.</summary>
public sealed class Transition
{
    public TransitionType Type { get; set; } = TransitionType.CrossDissolve;
    public long Duration { get; set; } = Flicks.PerSecond / 2;
    public EasingKind Easing { get; set; } = EasingKind.EaseInOut;
    public TransitionDirection Direction { get; set; } = TransitionDirection.Left;
    public Transition Clone() => (Transition)MemberwiseClone();
}

public sealed class Clip
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid MediaId { get; set; }
    /// <summary>Timeline position of the clip's first frame.</summary>
    public long Start { get; set; }
    /// <summary>Length on the timeline.</summary>
    public long Duration { get; set; }
    /// <summary>Source time shown at <see cref="Start"/>.</summary>
    public long SourceIn { get; set; }
    /// <summary>Playback speed (1 = normal). Speed ramps arrive in Phase 2.</summary>
    public double Speed { get; set; } = 1;
    public double Opacity { get; set; } = 1;
    public BlendMode Blend { get; set; } = BlendMode.Normal;
    public double Volume { get; set; } = 1;
    public long FadeIn { get; set; }
    public long FadeOut { get; set; }
    public Transition? TransitionIn { get; set; }

    [JsonIgnore] public long End => Start + Duration;
    /// <summary>Source length consumed by the clip.</summary>
    [JsonIgnore] public long SourceLength => (long)Math.Round(Duration * Speed);
    [JsonIgnore] public long SourceOut => SourceIn + SourceLength;
    [JsonIgnore] public TimeRange Range => new(Start, Duration);

    /// <summary>Source time for timeline time t (not clamped).</summary>
    public long SourceTimeAt(long t) => SourceIn + (long)Math.Round((t - Start) * Speed);

    public Clip Clone()
    {
        var c = (Clip)MemberwiseClone();
        c.TransitionIn = TransitionIn?.Clone();
        return c;
    }
}

public sealed class Track
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public TrackKind Kind { get; set; }
    public string Name { get; set; } = "";
    public bool Muted { get; set; }
    public bool Hidden { get; set; }
    public bool Locked { get; set; }
    public List<Clip> Clips { get; set; } = new();

    public void Sort() => Clips.Sort((a, b) => a.Start.CompareTo(b.Start));

    public Clip? ClipAt(long t) => Clips.FirstOrDefault(c => c.Start <= t && t < c.End);

    /// <summary>The clip that ends exactly where <paramref name="c"/> starts.</summary>
    public Clip? AdjacentBefore(Clip c) => Clips.FirstOrDefault(x => x.Id != c.Id && x.End == c.Start);
    public Clip? AdjacentAfter(Clip c) => Clips.FirstOrDefault(x => x.Id != c.Id && x.Start == c.End);

    public bool Overlaps(long start, long end, Guid? except = null) =>
        Clips.Any(x => x.Id != except && start < x.End && x.Start < end);

    public long End => Clips.Count == 0 ? 0 : Clips.Max(c => c.End);

    public Track Clone()
    {
        var t = (Track)MemberwiseClone();
        t.Clips = Clips.Select(c => c.Clone()).ToList();
        return t;
    }
}

public sealed class Sequence
{
    public int Width { get; set; } = 1920;
    public int Height { get; set; } = 1080;
    public FrameRate Rate { get; set; } = FrameRate.Fps30;
    /// <summary>Canvas colour as #RRGGBB.</summary>
    public string Background { get; set; } = "#000000";
    /// <summary>When on, the main video track never holds gaps (CapCut behaviour).</summary>
    public bool Magnetic { get; set; } = true;
    public List<Track> Tracks { get; set; } = new();

    [JsonIgnore] public IEnumerable<Track> VideoTracks => Tracks.Where(t => t.Kind == TrackKind.Video);
    [JsonIgnore] public IEnumerable<Track> AudioTracks => Tracks.Where(t => t.Kind == TrackKind.Audio);
    [JsonIgnore] public Track? MainTrack => Tracks.FirstOrDefault(t => t.Kind == TrackKind.Video);
    [JsonIgnore] public long Duration => Tracks.Count == 0 ? 0 : Tracks.Max(t => t.End);

    public (Track Track, Clip Clip)? Find(Guid clipId)
    {
        foreach (var t in Tracks)
            foreach (var c in t.Clips)
                if (c.Id == clipId) return (t, c);
        return null;
    }

    public Track? FindTrack(Guid id) => Tracks.FirstOrDefault(t => t.Id == id);

    public uint BackgroundArgb()
    {
        var s = Background.TrimStart('#');
        return s.Length == 6 && uint.TryParse(s, System.Globalization.NumberStyles.HexNumber, null, out var v) ? 0xFF000000u | v : 0xFF000000u;
    }

    public Sequence Clone()
    {
        var s = (Sequence)MemberwiseClone();
        s.Tracks = Tracks.Select(t => t.Clone()).ToList();
        return s;
    }

    public static Sequence CreateDefault(int width = 1920, int height = 1080, FrameRate? rate = null) => new()
    {
        Width = width,
        Height = height,
        Rate = rate ?? FrameRate.Fps30,
        Tracks =
        {
            new Track { Kind = TrackKind.Video, Name = "Main" },
            new Track { Kind = TrackKind.Video, Name = "Video 2" },
            new Track { Kind = TrackKind.Audio, Name = "Audio 1" },
        },
    };
}

public sealed class Project
{
    public int FormatVersion { get; set; } = Persistence.ProjectSerializer.CurrentFormatVersion;
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "Untitled";
    public DateTime Created { get; set; } = DateTime.UtcNow;
    public DateTime Modified { get; set; } = DateTime.UtcNow;
    public List<MediaAsset> Media { get; set; } = new();
    public Sequence Sequence { get; set; } = Sequence.CreateDefault();

    public MediaAsset? FindMedia(Guid id) => Media.FirstOrDefault(m => m.Id == id);
}

/// <summary>Common canvas formats.</summary>
public sealed record AspectPreset(string Id, string Label, int Width, int Height)
{
    public static IReadOnlyList<AspectPreset> All { get; } = new AspectPreset[]
    {
        new("16:9", "16:9 Landscape (YouTube)", 1920, 1080),
        new("9:16", "9:16 Vertical (TikTok, Shorts, Reels)", 1080, 1920),
        new("1:1", "1:1 Square", 1080, 1080),
        new("4:5", "4:5 Portrait (Instagram feed)", 1080, 1350),
    };
}
