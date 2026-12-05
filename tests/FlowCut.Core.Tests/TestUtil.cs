using FlowCut.Core.Editing;
using FlowCut.Core.Media;
using FlowCut.Core.Model;
using FlowCut.Core.Rendering;
using FlowCut.Core.Time;

namespace FlowCut.Core.Tests;

internal static class TestUtil
{
    public static long S(double seconds) => Flicks.FromSeconds(seconds);

    public static MediaAsset Video(double seconds, string name = "clip.mp4", bool audio = true) => new()
    {
        Path = "/media/" + name + Guid.NewGuid().ToString("N")[..6], Name = name, Kind = MediaKind.Video, Duration = S(seconds),
        Width = 1920, Height = 1080, FrameRate = FrameRate.Fps30, HasVideo = true, HasAudio = audio, SampleRate = 48000, Channels = 2,
    };

    public static MediaAsset Song(double seconds) => new()
    {
        Path = "/media/song" + Guid.NewGuid().ToString("N")[..6] + ".mp3", Name = "song.mp3", Kind = MediaKind.Audio,
        Duration = S(seconds), HasAudio = true, SampleRate = 48000, Channels = 2,
    };

    public static MediaAsset Image() => new()
    {
        Path = "/media/pic" + Guid.NewGuid().ToString("N")[..6] + ".png", Name = "pic.png", Kind = MediaKind.Image, Width = 800, Height = 600, HasVideo = true,
    };

    /// <summary>Session with the given media already imported.</summary>
    public static EditorSession Session(params MediaAsset[] media)
    {
        var s = new EditorSession();
        foreach (var m in media) s.AddMedia(m);
        return s;
    }
}

/// <summary>Frame source that returns a solid frame whose colour encodes the clip.</summary>
internal sealed class SolidFrameSource : IFrameSource
{
    private readonly Func<MediaAsset, uint> _color;
    public int Requests;
    public SolidFrameSource(Func<MediaAsset, uint> color) => _color = color;
    public BgraFrame? GetFrame(MediaAsset media, long sourceTime, int maxWidth, int maxHeight, Guid streamKey)
    {
        Interlocked.Increment(ref Requests);
        var f = new BgraFrame(Math.Max(1, media.Width / 100), Math.Max(1, media.Height / 100));
        f.Fill(_color(media));
        return f;
    }
    public void Trim(IReadOnlyCollection<Guid> active) { }
    public void Dispose() { }
}

/// <summary>Audio source that returns a constant sample value.</summary>
internal sealed class ConstAudioSource : IAudioSource
{
    private readonly float _v;
    public ConstAudioSource(float v) => _v = v;
    public int Read(MediaAsset media, Guid streamKey, long sourceTime, Span<float> dest, int frames)
    {
        dest[..(frames * 2)].Fill(_v);
        return frames;
    }
    public void Dispose() { }
}
