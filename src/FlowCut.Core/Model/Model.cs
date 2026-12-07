using System.Text.Json.Serialization;
using FlowCut.Core.Time;

namespace FlowCut.Core.Model;

public enum TrackKind { Video, Audio }
public enum MediaKind { Video, Audio, Image }
public enum BlendMode { Normal, Add, Multiply, Screen, Overlay, Darken, Lighten, SoftLight, Difference, HardLight, ColorDodge, ColorBurn, Exclusion, LinearBurn, Subtract }
public enum TransitionType
{
    CrossDissolve, DipToBlack, DipToWhite, Wipe, Slide, Push,
    // Phase 2 "dynamic" transitions
    ZoomIn, ZoomOut, Spin, WhipPan, Shake, Glitch, RgbSplit, LightLeak, FilmBurn, Ink, Flip, BlurDissolve, IrisRound,
    // Phase 5
    Cube, Door, CardSwap, Squeeze, Flash, Morph, SpinBlur, ZoomPunch,
    // Shape wipes (CapCut "Wipe" / "MG" style)
    DiamondWipe, StarWipe, HeartWipe, CrossWipe, ClockWipe, BarnDoors, BarnDoorsVertical, SplitDiagonal,
    BlindsHorizontal, BlindsVertical, CheckerWipe, DotsWipe, ZigZagWipe, SpiralWipe, PixelDissolve, BoxIn, BoxOut,
    WaveWipe, DiagonalWipe, TriangleWipe, HexagonWipe, RaysWipe, SquaresWipe,
    CircleWipe, RippleWipe, WindmillWipe, FanWipe, DiamondGridWipe, ChevronWipe,
    RadialBarsWipe, BoxGridWipe, PlusGridWipe, SwirlWipe, CrossHatchWipe, LinesWipe,
    // More camera / basic moves
    Pixelate, Blink, Stretch, BounceIn, RotateZoom,
}
public enum TransitionDirection { Left, Right, Up, Down }
/// <summary>Curve used from a keyframe (or across a transition) to the next.</summary>
public enum EasingKind { Linear, EaseIn, EaseOut, EaseInOut, Hold, Overshoot, Bounce, Elastic, Bezier }

/// <summary>What a clip shows. Media clips reference a file; the others are generated.</summary>
/// <summary>Track matte: use the layer directly above as a stencil (AE style); the matte layer itself is hidden.</summary>
public enum MatteMode { None, Alpha, AlphaInverted, Luma, LumaInverted }

/// <summary>What fills the empty canvas around a clip that doesn't cover it (CapCut "Canvas").</summary>
public enum BackgroundFill { None, Blur, Color }

public enum ClipKind { Media, Text, Shape, Solid, Adjustment, Particles, Null, Precomp, Camera }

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
    /// <summary>The video carries transparency (e.g. ProRes 4444, VP9 alpha, PNG).</summary>
    public bool HasAlpha { get; set; }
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

    // ---- Phase 2: layers, transforms, animation, effects
    public ClipKind Kind { get; set; } = ClipKind.Media;
    /// <summary>Display name for generated clips (text, shapes…).</summary>
    public string? Name { get; set; }
    /// <summary>Position offset from the canvas centre, in canvas pixels.</summary>
    public double X { get; set; }
    public double Y { get; set; }
    /// <summary>1 = fitted to the canvas.</summary>
    public double Scale { get; set; } = 1;
    /// <summary>Degrees, clockwise.</summary>
    public double Rotation { get; set; }
    /// <summary>Rotation/scale pivot as a fraction of the layer (0.5, 0.5 = centre).</summary>
    public double AnchorX { get; set; } = 0.5;
    public double AnchorY { get; set; } = 0.5;
    /// <summary>Plays the source backwards.</summary>
    public bool Reverse { get; set; }
    /// <summary>Animated properties: property name → keyframes (times are clip-local flicks).</summary>
    public Dictionary<string, List<Keyframe>> Keyframes { get; set; } = new();
    public List<Effect> Effects { get; set; } = new();
    public List<Mask> Masks { get; set; } = new();
    public TextLayer? Text { get; set; }
    public ShapeLayer? Shape { get; set; }
    public string? SolidColor { get; set; }
    public ParticleLayer? Particles { get; set; }

    // ---- Compositing: parenting and precomps
    /// <summary>Parent layer (often a null object): this clip follows the parent's move, turn and scale.</summary>
    public Guid? ParentId { get; set; }
    /// <summary>The parent's position, rotation and scale when the link was made; only changes since then move the child.</summary>
    public double ParentRestX { get; set; }
    public double ParentRestY { get; set; }
    public double ParentRestRotation { get; set; }
    public double ParentRestScale { get; set; } = 1;
    /// <summary>For <see cref="ClipKind.Precomp"/>: the nested composition this clip shows.</summary>
    public Guid? CompId { get; set; }
    /// <summary>Property → expression (e.g. "wiggle(2, 30)"), evaluated on top of the keyframed value.</summary>
    public Dictionary<string, string> Expressions { get; set; } = new();
    /// <summary>Show this clip only through the layer on the track directly above it.</summary>
    public MatteMode Matte { get; set; }
    /// <summary>Place the layer in 3D space (Z position, X/Y rotation, seen through the camera).</summary>
    public bool Is3D { get; set; }
    public bool FlipH { get; set; }
    /// <summary>3D layer casts a shadow (direction from the scene light).</summary>
    public bool CastShadow { get; set; }
    public bool FlipV { get; set; }
    /// <summary>Fill the canvas behind the clip with a blurred, zoomed copy of itself or a colour (vertical video from landscape).</summary>
    public BackgroundFill Background { get; set; }
    public string BackgroundColor { get; set; } = "#000000";
    /// <summary>Auto-orient: the layer turns to face the direction it is moving (like a car along a path).</summary>
    public bool AutoOrient { get; set; }
    /// <summary>Motion blur: the layer smears along its movement (like After Effects' switch).</summary>
    public bool MotionBlur { get; set; }
    /// <summary>Stretch the layer's four corners to the pin points (screens, signs, walls — set by planar tracking).</summary>
    public bool CornerPin { get; set; }
    /// <summary>Extra animatable values (3D position/rotation, camera zoom, focus, depth of field).</summary>
    public Dictionary<string, double> Values { get; set; } = new();
    /// <summary>Stand-alone motion animators (head bob, pulse, sway…) layered on top of the transform.</summary>
    public List<Animator> Animators { get; set; } = new();

    [JsonIgnore] public bool IsGenerated => Kind != ClipKind.Media;
    [JsonIgnore] public long End => Start + Duration;
    /// <summary>Source length consumed by the clip (with a speed ramp: the integral of speed).</summary>
    [JsonIgnore] public long SourceLength => Keyframes.ContainsKey(Prop.Speed) ? Animation.SourceOffset(this, Duration) : (long)Math.Round(Duration * Speed);
    [JsonIgnore] public long SourceOut => SourceIn + SourceLength;
    [JsonIgnore] public TimeRange Range => new(Start, Duration);

    /// <summary>Source time for timeline time t (not clamped). Honours reverse and speed ramps.</summary>
    public long SourceTimeAt(long t)
    {
        long lt = t - Start;
        long offset = Keyframes.ContainsKey(Prop.Speed) ? Animation.SourceOffset(this, lt) : (long)Math.Round(lt * Speed);
        return Reverse ? SourceIn + SourceLength - 1 - offset : SourceIn + offset;
    }

    public Clip Clone()
    {
        var c = (Clip)MemberwiseClone();
        c.TransitionIn = TransitionIn?.Clone();
        c.Keyframes = Keyframes.ToDictionary(k => k.Key, k => k.Value.Select(f => f.Clone()).ToList());
        c.Effects = Effects.Select(e => e.Clone()).ToList();
        c.Masks = Masks.Select(m => m.Clone()).ToList();
        c.Expressions = new Dictionary<string, string>(Expressions);
        c.Values = new Dictionary<string, double>(Values);
        c.Animators = Animators.Select(a => a.Clone()).ToList();
        c.Text = Text?.Clone();
        c.Shape = Shape?.Clone();
        c.Particles = Particles?.Clone();
        return c;
    }
}

public sealed class Track
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public TrackKind Kind { get; set; }
    public string Name { get; set; } = "";
    public bool Muted { get; set; }
    /// <summary>Solo: while any track is soloed, only soloed tracks are seen and heard.</summary>
    public bool Solo { get; set; }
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

/// <summary>A point on the timeline: a note, or a beat from beat detection.</summary>
public sealed record Marker(long Time, string Label = "", string Color = "#FFC83D")
{
    public Guid Id { get; init; } = Guid.NewGuid();
}

public sealed class Sequence
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "Main";
    public int Width { get; set; } = 1920;
    public int Height { get; set; } = 1080;
    public FrameRate Rate { get; set; } = FrameRate.Fps30;
    /// <summary>Canvas colour as #RRGGBB.</summary>
    public string Background { get; set; } = "#000000";
    /// <summary>When on, the main video track never holds gaps (CapCut behaviour).</summary>
    public bool Magnetic { get; set; } = true;
    /// <summary>Scene light for 3D layers (shading and cast-shadow direction).</summary>
    public SceneLight Light { get; set; } = new();
    public List<Track> Tracks { get; set; } = new();
    /// <summary>Timeline markers (notes, beats). Clips snap to them.</summary>
    public List<Marker> Markers { get; set; } = new();
    /// <summary>Nested compositions (precomps). Kept in the main sequence only, as a flat list.</summary>
    public List<Sequence> Compositions { get; set; } = new();

    public Sequence? FindComp(Guid id) => Compositions.FirstOrDefault(c => c.Id == id);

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
        s.Compositions = Compositions.Select(c => c.Clone()).ToList();
        s.Markers = Markers.Select(m => m with { }).ToList();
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
