using System.Diagnostics;
using FlowCut.Core.Audio;
using FlowCut.Core.Editing;
using FlowCut.Core.Export;
using FlowCut.Core.Model;
using FlowCut.Core.Rendering;
using FlowCut.Core.Time;

namespace FlowCut.Media.Tests;

/// <summary>A [Fact] that is skipped when ffmpeg isn't installed.</summary>
public sealed class FfmpegFactAttribute : FactAttribute
{
    public override string? Skip
    {
        get => FfmpegLocator.Available ? null : "ffmpeg/ffprobe not found (set FLOWCUT_FFMPEG_DIR or add to PATH)";
        set { }
    }
}

/// <summary>Generates small test files once per run.</summary>
internal static class Fixtures
{
    private static readonly Lazy<string> DirLazy = new(() =>
    {
        var d = Path.Combine(Path.GetTempPath(), "flowcut-media-tests");
        Directory.CreateDirectory(d);
        // Frame N has luma N*8, so a decoded pixel tells us exactly which frame we got.
        Make("counter.mp4", "-f", "lavfi", "-i", "color=c=black:s=64x64:r=10:d=3,format=gray,geq=lum='N*8'",
             "-c:v", "libx264", "-qp", "0", "-g", "10", "-pix_fmt", "yuv420p");
        Make("red.mp4", "-f", "lavfi", "-i", "color=c=red:s=160x90:r=30:d=2", "-f", "lavfi", "-i", "sine=frequency=220:sample_rate=48000:duration=2",
             "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", "-shortest");
        Make("blue.mp4", "-f", "lavfi", "-i", "color=c=blue:s=160x90:r=30:d=2", "-c:v", "libx264", "-pix_fmt", "yuv420p");
        Make("tone.wav", "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=1");
        Make("still.png", "-f", "lavfi", "-i", "color=c=green:s=40x30", "-frames:v", "1");
        return d;

        void Make(string name, params string[] args)
        {
            var path = Path.Combine(d, name);
            if (File.Exists(path)) return;
            var psi = new ProcessStartInfo(FfmpegLocator.Ffmpeg) { RedirectStandardError = true, UseShellExecute = false };
            foreach (var a in new[] { "-hide_banner", "-loglevel", "error", "-y" }.Concat(args)) psi.ArgumentList.Add(a);
            psi.ArgumentList.Add(path);
            using var p = Process.Start(psi)!;
            var err = p.StandardError.ReadToEnd();
            p.WaitForExit();
            if (p.ExitCode != 0) throw new Exception($"fixture {name}: {err}");
        }
    });

    public static string Path_(string name) => Path.Combine(DirLazy.Value, name);

    /// <summary>Windows can hold a file for a moment after the last reader exits.</summary>
    public static void Delete(string path)
    {
        for (int i = 0; i < 30; i++) { try { File.Delete(path); return; } catch (IOException) { Thread.Sleep(100); } }
    }
    public static Task<MediaAsset> Probe(string name) => new FfprobeMediaProbe().ProbeAsync(Path_(name));

    /// <summary>Expected 8-bit value for frame n of counter.mp4 (gray source is full range, so luma maps straight through).</summary>
    public static int Counter(int n) => n * 8;
}

public class ProbeTests
{
    [FfmpegFact]
    public async Task Probe_ReadsVideoAndAudio()
    {
        var m = await Fixtures.Probe("red.mp4");
        Assert.Equal(MediaKind.Video, m.Kind);
        Assert.Equal(160, m.Width);
        Assert.Equal(90, m.Height);
        Assert.True(m.HasAudio);
        Assert.Equal(FrameRate.Fps30, m.FrameRate!.Value);
        Assert.InRange(Flicks.ToSeconds(m.Duration), 1.9, 2.1);
    }

    [FfmpegFact]
    public async Task Probe_RecognisesImagesAndAudio()
    {
        var img = await Fixtures.Probe("still.png");
        Assert.Equal(MediaKind.Image, img.Kind);
        Assert.Equal(0, img.Duration);
        var wav = await Fixtures.Probe("tone.wav");
        Assert.Equal(MediaKind.Audio, wav.Kind);
        Assert.Equal(48000, wav.SampleRate);
    }

    [Fact]
    public void ProxyPolicy_FlagsHeavyFootage()
    {
        Assert.True(FfprobeMediaProbe.NeedsProxy("hevc", 5760, 3240, "yuv420p10le"));
        Assert.True(FfprobeMediaProbe.NeedsProxy("hevc", 3840, 2160, "yuv420p10le"));
        Assert.True(FfprobeMediaProbe.NeedsProxy("h264", 6144, 3456, "yuv420p"));
        Assert.False(FfprobeMediaProbe.NeedsProxy("h264", 3840, 2160, "yuv420p"));
        Assert.False(FfprobeMediaProbe.NeedsProxy("hevc", 1920, 1080, "yuv420p10le"));
    }

    [Fact]
    public void Parse_SwapsSizeForRotatedPhoneVideo()
    {
        const string json = """
        {"streams":[{"codec_type":"video","codec_name":"h264","width":1920,"height":1080,"avg_frame_rate":"30/1","pix_fmt":"yuv420p",
          "side_data_list":[{"rotation":-90}]}],"format":{"duration":"3.0"}}
        """;
        var m = FfprobeMediaProbe.Parse("/x/phone.mov", json);
        Assert.Equal(1080, m.Width);
        Assert.Equal(1920, m.Height);
        Assert.Equal(-90, m.Rotation);
    }
}

public class FrameReaderTests
{
    private static int Luma(BgraFrame f) => (int)(f.GetPixel(f.Width / 2, f.Height / 2) & 0xFF);

    [FfmpegFact]
    public async Task Sequential_And_RandomAccess_AreFrameAccurate()
    {
        var m = await Fixtures.Probe("counter.mp4");
        using var r = new FfmpegFrameReader { HardwareDecode = false };
        var key = Guid.NewGuid();
        var rate = m.FrameRate!.Value;
        // Sequential: every frame, one decoder.
        for (int n = 0; n < 30; n++)
        {
            var f = r.GetFrame(m, rate.FrameToTime(n), 64, 64, key)!;
            Assert.InRange(Luma(f), Fixtures.Counter(n) - 3, Fixtures.Counter(n) + 3);
        }
        Assert.Equal(1, r.Restarts);
        // Random access, including backwards jumps and mid-GOP targets.
        foreach (int n in new[] { 27, 3, 14, 15, 9, 22 })
        {
            var f = r.GetFrame(m, rate.FrameToTime(n) + rate.FrameDuration / 2, 64, 64, key)!;
            Assert.InRange(Luma(f), Fixtures.Counter(n) - 3, Fixtures.Counter(n) + 3);
        }
    }

    [FfmpegFact]
    public async Task PastTheEnd_HoldsLastFrame()
    {
        var m = await Fixtures.Probe("counter.mp4");
        using var r = new FfmpegFrameReader { HardwareDecode = false };
        var f = r.GetFrame(m, Flicks.FromSeconds(10), 64, 64, Guid.NewGuid());
        Assert.NotNull(f);
        Assert.InRange(Luma(f!), Fixtures.Counter(29) - 3, 255);
    }

    [FfmpegFact]
    public async Task Output_IsFittedNotStretched()
    {
        var m = await Fixtures.Probe("red.mp4");
        using var r = new FfmpegFrameReader { HardwareDecode = false };
        var f = r.GetFrame(m, 0, 80, 80, Guid.NewGuid())!;
        Assert.Equal(80, f.Width);
        Assert.Equal(46, f.Height); // 160×90 scaled into 80×80 → 80×45, rounded to even
        var still = r.GetFrame(await Fixtures.Probe("still.png"), 0, 400, 400, Guid.NewGuid())!;
        Assert.Equal(40, still.Width); // never upscaled
    }

    [Fact]
    public void FitSize_KeepsAspectAndEvenSizes()
    {
        Assert.Equal((960, 540), FfmpegFrameReader.FitSize(1920, 1080, 960, 960));
        Assert.Equal((608, 1080), FfmpegFrameReader.FitSize(1080, 1920, 1920, 1080));
    }
}

public class AudioReaderTests
{
    [FfmpegFact]
    public async Task Decodes_SineAtExpectedLevel_AndReadsSequentially()
    {
        var m = await Fixtures.Probe("tone.wav");
        using var r = new FfmpegAudioReader();
        var key = Guid.NewGuid();
        var buf = new float[4800 * 2];
        int got = r.Read(m, key, Flicks.FromSeconds(0.25), buf, 4800);
        Assert.Equal(4800, got);
        double rms = Math.Sqrt(buf.Select(v => (double)v * v).Average());
        // ffmpeg's sine source has amplitude 1/8 (RMS 0.088). Mono is spread to stereo at -3 dB
        // (standard pan law, same in preview and export), so each channel has RMS 0.0625.
        Assert.InRange(rms, 0.058, 0.067);
        // Continue where we left off, then read past the end (zero-padded).
        Assert.Equal(4800, r.Read(m, key, Flicks.FromSeconds(0.35), buf, 4800));
        int tail = r.Read(m, key, Flicks.FromSeconds(0.95), buf, 4800);
        Assert.InRange(tail, 2300, 2500);
        Assert.Equal(0f, buf[^1]);
    }
}

public class EncoderTests
{
    [FfmpegFact]
    public async Task Detection_FindsAWorkingH264Encoder()
    {
        var list = await HardwareEncoderDetector.DetectAsync();
        var pick = HardwareEncoderDetector.Pick(list, VideoCodec.H264, EncoderPreference.Auto);
        Assert.NotNull(pick);
        var sw = HardwareEncoderDetector.Pick(list, VideoCodec.H264, EncoderPreference.Software);
        Assert.False(sw!.IsHardware);
    }

    [Fact]
    public void Pick_PrefersGpuThenFallsBack()
    {
        var list = new[]
        {
            new EncoderInfo("h264_nvenc", VideoCodec.H264, GpuVendor.Nvidia),
            new EncoderInfo("libx264", VideoCodec.H264, GpuVendor.None),
        };
        Assert.Equal("h264_nvenc", HardwareEncoderDetector.Pick(list, VideoCodec.H264, EncoderPreference.Auto)!.Name);
        Assert.Equal("libx264", HardwareEncoderDetector.Pick(list, VideoCodec.H264, EncoderPreference.Software)!.Name);
        Assert.Equal("libx264", HardwareEncoderDetector.Pick(list.Skip(1), VideoCodec.H264, EncoderPreference.Hardware)!.Name);
        Assert.Null(HardwareEncoderDetector.Pick(list, VideoCodec.AV1, EncoderPreference.Auto));
    }

    [Fact]
    public void Atempo_ChainsLargeChanges()
    {
        Assert.Equal(new[] { "atempo=2.0", "atempo=2" }, FfmpegArgs.Atempo(4).ToArray());
        Assert.Equal(new[] { "atempo=0.5", "atempo=0.5" }, FfmpegArgs.Atempo(0.25).ToArray());
        Assert.Empty(FfmpegArgs.Atempo(1));
    }

    [Fact]
    public void AudioGraph_MatchesPreviewGainsAndTiming()
    {
        var plan = new AudioMixPlan { Duration = Flicks.FromSeconds(10) };
        plan.Entries.Add(new AudioMixEntry("a.mp3", Flicks.FromSeconds(2), Flicks.FromSeconds(4), Flicks.FromSeconds(1.5), Flicks.FromSeconds(4), 1, 0.5, Flicks.FromSeconds(1), Flicks.FromSeconds(0.5)));
        var (inputs, graph) = FfmpegArgs.Audio(plan, 1);
        Assert.Equal(new[] { "-ss", "2", "-t", "4", "-i", "a.mp3" }, inputs.ToArray());
        Assert.Contains("[1:a]", graph);
        Assert.Contains("volume=0.5", graph);
        Assert.Contains("afade=t=in:st=0:d=1", graph);
        Assert.Contains("afade=t=out:st=3.5:d=0.5", graph);
        Assert.Contains("adelay=1500:all=1", graph);
        Assert.Contains("amix=inputs=1", graph);
    }

    [Fact]
    public void VideoArgs_UseBt709_AndRightPixelFormats()
    {
        var s = new ExportSettings { VideoMbps = 10, Codec = VideoCodec.H264 };
        var nv = string.Join(" ", FfmpegArgs.Video("h264_nvenc", s));
        Assert.Contains("out_color_matrix=bt709", nv);
        Assert.Contains("format=yuv420p", nv);
        Assert.Contains("-b:v 10000000", nv);
        Assert.Contains("format=nv12", string.Join(" ", FfmpegArgs.Video("h264_qsv", s)));
        s.Codec = VideoCodec.HEVC;
        Assert.Contains("-tag:v hvc1", string.Join(" ", FfmpegArgs.Video("hevc_amf", s)));
    }
}

public class EndToEndExportTests
{
    [FfmpegFact]
    public async Task TwoClipsWithCrossDissolveAndMusic_ExportCorrectly()
    {
        var probe = new FfprobeMediaProbe();
        var red = await Fixtures.Probe("red.mp4");
        var blue = await Fixtures.Probe("blue.mp4");
        var tone = await Fixtures.Probe("tone.wav");
        var s = new EditorSession();
        s.SetCanvas(320, 180);
        foreach (var m in new[] { red, blue, tone }) s.AddMedia(m);
        s.AddToTimeline(red.Id);
        var b = s.AddToTimeline(blue.Id)!;
        s.SetTransition(b.Id, new Transition { Type = TransitionType.CrossDissolve, Duration = Flicks.FromSeconds(1), Easing = EasingKind.Linear });
        s.AddToTimeline(tone.Id, Flicks.FromSeconds(1));

        var outPath = Path.Combine(Path.GetTempPath(), $"flowcut-e2e-{Guid.NewGuid():N}.mp4");
        var settings = new ExportSettings { Width = 320, Height = 180, Rate = FrameRate.Fps30, Codec = VideoCodec.H264, VideoMbps = 2, AudioKbps = 128, OutputPath = outPath, Encoder = EncoderPreference.Software };
        using var src = new FfmpegFrameReader { HardwareDecode = false };
        using var sink = await FfmpegEncoderSink.CreateAsync(settings);
        ExportProgress last = default;
        await ExportJob.RunAsync(s.Snapshot(), settings, src, new CpuCompositor(), sink, new Progress<ExportProgress>(p => last = p), CancellationToken.None);
        try
        {
            var outInfo = await probe.ProbeAsync(outPath);
            Assert.Equal(320, outInfo.Width);
            Assert.Equal(180, outInfo.Height);
            Assert.True(outInfo.HasAudio);
            Assert.InRange(Flicks.ToSeconds(outInfo.Duration), 3.9, 4.15);

            // Mid-transition (t = 2 s) is a red/blue mix; well before and after are pure.
            using var check = new FfmpegFrameReader { HardwareDecode = false };
            var key = Guid.NewGuid();
            uint Px(double sec) => check.GetFrame(outInfo, Flicks.FromSeconds(sec), 320, 180, key)!.GetPixel(160, 90);
            var early = Px(0.5); var mid = Px(2.0); var late = Px(3.5);
            byte R(uint p) => (byte)(p >> 16); byte B(uint p) => (byte)p;
            Assert.True(R(early) > 200 && B(early) < 50, $"early {early:X}");
            Assert.InRange(R(mid), 90, 170);
            Assert.InRange(B(mid), 90, 170);
            Assert.True(B(late) > 200 && R(late) < 50, $"late {late:X}");

            // Music starts at 1 s: silence before it, tone after.
            using var ar = new FfmpegAudioReader();
            var buf = new float[2400 * 2];
            ar.Read(outInfo, Guid.NewGuid(), Flicks.FromSeconds(0.2), buf, 2400);
            double before = buf.Max(Math.Abs);
            using var ar2 = new FfmpegAudioReader();
            ar2.Read(outInfo, Guid.NewGuid(), Flicks.FromSeconds(1.5), buf, 2400);
            double during = buf.Max(Math.Abs);
            Assert.True(during > 0.05, $"tone level {during}");
            Assert.True(during > before * 1.5, $"before {before}, during {during}"); // red.mp4's own 220 Hz tone is under it
        }
        finally
        {
            // Windows can hold the file for a moment after the last reader exits.
            for (int i = 0; i < 20; i++) { try { File.Delete(outPath); break; } catch (IOException) { Thread.Sleep(100); } }
        }
    }
}

public class Phase2ExportTests
{
    private static async Task<(EditorSession s, MediaAsset red)> Project()
    {
        var red = await Fixtures.Probe("red.mp4");
        var s = new EditorSession();
        s.SetCanvas(160, 90);
        s.AddMedia(red);
        var c = s.AddToTimeline(red.Id)!;
        // Fade the audio out with keyframes, and play the clip backwards.
        s.UpdateClip(c.Id, "anim", x =>
        {
            Animation.SetKey(x, Prop.Volume, 0, 1, 0).Easing = EasingKind.Linear;
            Animation.SetKey(x, Prop.Volume, Flicks.FromSeconds(2), 0, 0);
            Animation.SetKey(x, Prop.Scale, 0, 0.5, 0);
            Animation.SetKey(x, Prop.Scale, Flicks.FromSeconds(2), 1, 0);
            x.Reverse = true;
        });
        var shape = s.AddGenerated(ClipKind.Shape, 0, c => c.Shape!.Fill = "#00FF00", Flicks.FromSeconds(2))!;
        s.AddEffect(shape.Id, EffectType.GaussianBlur);
        return (s, red);
    }

    private static async Task<string> Export(EditorSession s, VideoCodec codec, string ext)
    {
        var outPath = Path.Combine(Path.GetTempPath(), $"flowcut-p2-{Guid.NewGuid():N}{ext}");
        var settings = new ExportSettings { Width = 160, Height = 90, Rate = FrameRate.Fps30, Codec = codec, VideoMbps = 1, AudioKbps = 96, OutputPath = outPath, Encoder = EncoderPreference.Software };
        using var src = new FfmpegFrameReader { HardwareDecode = false };
        using var sink = await FfmpegEncoderSink.CreateAsync(settings);
        await ExportJob.RunAsync(s.Snapshot(), settings, src, new CpuCompositor(), sink, null, CancellationToken.None);
        return outPath;
    }

    [FfmpegFact]
    public async Task VolumeKeyframes_Reverse_Shapes_Effects_ExportToMp4()
    {
        var (s, _) = await Project();
        var path = await Export(s, VideoCodec.H264, ".mp4");
        var info = await new FfprobeMediaProbe().ProbeAsync(path);
        Assert.True(info.HasAudio);
        Assert.InRange(Flicks.ToSeconds(info.Duration), 1.9, 2.15);
        // The volume envelope reaches silence by the end.
        var buf = new float[2400 * 2];
        double start, end;
        using (var ar = new FfmpegAudioReader()) { ar.Read(info, Guid.NewGuid(), Flicks.FromSeconds(0.1), buf, 2400); start = buf.Max(Math.Abs); }
        using (var ar2 = new FfmpegAudioReader()) { ar2.Read(info, Guid.NewGuid(), Flicks.FromSeconds(1.9), buf, 2400); end = buf.Max(Math.Abs); }
        Assert.True(start > 0.05 && end < start * 0.25, $"start {start}, end {end}");
        Fixtures.Delete(path);
    }

    [FfmpegFact]
    public async Task Gif_And_PngSequence_And_AlphaFormats_Export()
    {
        var (s, _) = await Project();
        var gif = await Export(s, VideoCodec.Gif, ".gif");
        Assert.True(new FileInfo(gif).Length > 1000);
        Fixtures.Delete(gif);

        var png = await Export(s, VideoCodec.PngSequence, ".png");
        var dir = Path.GetDirectoryName(png)!;
        var frames = Directory.GetFiles(dir, Path.GetFileNameWithoutExtension(png) + "_*.png");
        Assert.InRange(frames.Length, 59, 61);
        foreach (var f in frames) Fixtures.Delete(f);

        var mov = await Export(s, VideoCodec.ProRes4444, ".mov");
        var (_, json, _) = await ProcessRunner.RunAsync(FfmpegLocator.Ffprobe, new[] { "-v", "error", "-show_entries", "stream=pix_fmt", "-of", "csv=p=0", mov });
        Assert.Contains("yuva444p", json);
        Fixtures.Delete(mov);

        var webm = await Export(s, VideoCodec.WebmVp9Alpha, ".webm");
        Assert.True(new FileInfo(webm).Length > 1000);
        Fixtures.Delete(webm);
    }

    [Fact]
    public void VolumeExpression_IsPiecewiseLinear()
    {
        var e = FfmpegArgs.VolumeExpr(new[] { (0.0, 1.0), (2.0, 0.0) });
        Assert.Equal("if(lt(t,2),1+(-1)*(t-0)/2,0)", e);
    }
}
