using System.Diagnostics;
using System.Threading.Channels;
using FlowCut.Core.Audio;
using FlowCut.Core.Editing;
using FlowCut.Core.Media;
using FlowCut.Core.Model;
using FlowCut.Core.Rendering;
using FlowCut.Core.Time;

namespace FlowCut.Core.Export;

public enum VideoCodec { H264, HEVC, AV1, ProRes422HQ }
public enum EncoderPreference { Auto, Hardware, Software }

public sealed record ExportPreset(string Id, string Name, int Width, int Height, VideoCodec Codec, double VideoMbps, int AudioKbps, string Container, FrameRate? Rate = null)
{
    public double Aspect => Width / (double)Height;
}

public static class ExportPresets
{
    public static IReadOnlyList<ExportPreset> All { get; } = new ExportPreset[]
    {
        new("yt4k", "YouTube 4K", 3840, 2160, VideoCodec.H264, 45, 384, "mp4"),
        new("yt1080", "YouTube 1080p", 1920, 1080, VideoCodec.H264, 12, 320, "mp4"),
        new("tiktok", "TikTok / Reels / Shorts", 1080, 1920, VideoCodec.H264, 10, 256, "mp4"),
        new("igsq", "Instagram square", 1080, 1080, VideoCodec.H264, 8, 256, "mp4"),
        new("ig45", "Instagram 4:5", 1080, 1350, VideoCodec.H264, 8, 256, "mp4"),
        new("hevc4k", "4K HEVC (smaller files)", 3840, 2160, VideoCodec.HEVC, 25, 320, "mp4"),
        new("prores", "ProRes 422 HQ master", 1920, 1080, VideoCodec.ProRes422HQ, 0, 1536, "mov"),
    };

    public static ExportPreset? Find(string id) => All.FirstOrDefault(p => p.Id == id);
}

public sealed class ExportSettings
{
    public int Width { get; set; } = 1920;
    public int Height { get; set; } = 1080;
    public FrameRate Rate { get; set; } = FrameRate.Fps30;
    public VideoCodec Codec { get; set; } = VideoCodec.H264;
    public double VideoMbps { get; set; } = 12;
    public int AudioKbps { get; set; } = 320;
    public string OutputPath { get; set; } = "";
    public EncoderPreference Encoder { get; set; } = EncoderPreference.Auto;
    /// <summary>Set when the preset's shape doesn't match the canvas.</summary>
    public string? Warning { get; set; }

    /// <summary>
    /// Applies a preset. If the preset's aspect ratio differs from the canvas, the canvas
    /// aspect is kept (no stretching) at the preset's short-edge size, and a warning explains why.
    /// </summary>
    public static ExportSettings FromPreset(ExportPreset p, Sequence seq, string outputPath)
    {
        var s = new ExportSettings
        {
            Codec = p.Codec, VideoMbps = p.VideoMbps, AudioKbps = p.AudioKbps,
            Rate = p.Rate ?? seq.Rate, OutputPath = outputPath,
        };
        double seqAspect = seq.Width / (double)seq.Height;
        if (Math.Abs(seqAspect - p.Aspect) / p.Aspect < 0.01)
        {
            s.Width = p.Width; s.Height = p.Height;
        }
        else
        {
            int shortEdge = Math.Min(p.Width, p.Height);
            double k = shortEdge / (double)Math.Min(seq.Width, seq.Height);
            s.Width = Even(seq.Width * k); s.Height = Even(seq.Height * k);
            s.Warning = $"Your canvas is {seq.Width}×{seq.Height}, but {p.Name} expects {p.Width}×{p.Height}. " +
                        $"Exporting at {s.Width}×{s.Height} to avoid stretching. Change the canvas format to fill the screen.";
        }
        if (p.VideoMbps > 0 && (s.Width * s.Height) != (p.Width * p.Height))
            s.VideoMbps = Math.Round(p.VideoMbps * s.Width * s.Height / (p.Width * (double)p.Height), 1);
        return s;
    }

    private static int Even(double v) => Math.Max(2, (int)Math.Round(v / 2) * 2);
}

/// <summary>One sound source in the export mix.</summary>
public sealed record AudioMixEntry(string Path, long SourceIn, long SourceLength, long TimelineStart, long Duration, double Speed, double Volume, long FadeIn, long FadeOut);

/// <summary>What the encoder must mix: the same clips, gains and fades as <see cref="AudioMixer"/>.</summary>
public sealed class AudioMixPlan
{
    public List<AudioMixEntry> Entries { get; } = new();
    public long Duration { get; init; }

    public static AudioMixPlan Build(RenderSnapshot snap)
    {
        var plan = new AudioMixPlan { Duration = snap.Sequence.Duration };
        foreach (var (_, c, m) in AudioMixer.AudibleClips(snap.Sequence, snap.FindMedia))
            plan.Entries.Add(new AudioMixEntry(m.Path, c.SourceIn, c.SourceLength, c.Start, c.Duration, c.Speed, c.Volume, c.FadeIn, c.FadeOut));
        return plan;
    }
}

public readonly record struct ExportProgress(long Frame, long TotalFrames, double FramesPerSecond, TimeSpan Elapsed, TimeSpan Remaining, string Stage)
{
    public double Fraction => TotalFrames == 0 ? 0 : Frame / (double)TotalFrames;
}

/// <summary>
/// Renders every frame of the sequence and streams it to an encoder. Rendering and
/// encoding overlap: a small pool of frame buffers moves between a render task and
/// a writer task, so the CPU compositor and the GPU encoder work at the same time.
/// </summary>
public static class ExportJob
{
    public static async Task RunAsync(RenderSnapshot snap, ExportSettings s, IFrameSource source, ICompositor compositor,
        IFrameSink sink, IProgress<ExportProgress>? progress, CancellationToken ct)
    {
        long dur = snap.Sequence.Duration;
        if (dur <= 0) throw new InvalidOperationException("The timeline is empty.");
        long total = s.Rate.FrameCount(dur);
        var renderer = new FrameRenderer(source, compositor);
        var pool = Channel.CreateBounded<BgraFrame>(4);
        for (int i = 0; i < 3; i++) pool.Writer.TryWrite(new BgraFrame(s.Width, s.Height));
        var ready = Channel.CreateBounded<BgraFrame>(3);
        var sw = Stopwatch.StartNew();

        sink.Begin(s, AudioMixPlan.Build(snap));
        try
        {
            var writer = Task.Run(async () =>
            {
                long written = 0;
                await foreach (var f in ready.Reader.ReadAllAsync(ct))
                {
                    sink.WriteFrame(f);
                    await pool.Writer.WriteAsync(f, ct);
                    written++;
                    if (written % 5 == 0 || written == total)
                    {
                        double fps = written / Math.Max(0.001, sw.Elapsed.TotalSeconds);
                        progress?.Report(new ExportProgress(written, total, fps, sw.Elapsed, TimeSpan.FromSeconds((total - written) / Math.Max(0.001, fps)), "Rendering"));
                    }
                }
            }, ct);

            try
            {
                for (long i = 0; i < total; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    long t = s.Rate.FrameToTime(i);
                    if (i % 30 == 0) source.Trim(FrameRenderer.ActiveStreams(snap, t, Flicks.PerSecond * 2));
                    var buf = await pool.Reader.ReadAsync(ct);
                    renderer.Render(snap, t, s.Width, s.Height, buf);
                    await ready.Writer.WriteAsync(buf, ct);
                }
            }
            finally { ready.Writer.TryComplete(); }
            await writer;
            progress?.Report(new ExportProgress(total, total, total / Math.Max(0.001, sw.Elapsed.TotalSeconds), sw.Elapsed, TimeSpan.Zero, "Finishing"));
            await sink.CompleteAsync(ct);
        }
        catch
        {
            sink.Abort();
            throw;
        }
    }
}
