using System.Diagnostics;
using System.Globalization;
using System.Text;
using FlowCut.Core.Export;
using FlowCut.Core.Media;
using FlowCut.Core.Model;
using FlowCut.Core.Rendering;
using FlowCut.Core.Time;

namespace FlowCut.Media;

public enum GpuVendor { None, Nvidia, Amd, Intel, MediaFoundation }

public sealed record EncoderInfo(string Name, VideoCodec Codec, GpuVendor Vendor)
{
    public bool IsHardware => Vendor != GpuVendor.None;
    public string Label => Vendor switch
    {
        GpuVendor.Nvidia => "NVIDIA NVENC",
        GpuVendor.Amd => "AMD AMF",
        GpuVendor.Intel => "Intel Quick Sync",
        GpuVendor.MediaFoundation => "Windows Media Foundation (GPU)",
        _ => "Software (CPU)",
    };
}

/// <summary>
/// Finds which encoders really work on this PC. Listing isn't enough: an NVENC build
/// on a PC without an NVIDIA card lists h264_nvenc but fails to open it, so every
/// candidate gets a tiny test encode. Results are cached for the session.
/// </summary>
public static class HardwareEncoderDetector
{
    // Preference order within each codec: NVIDIA, AMD, Intel, Media Foundation, software.
    internal static readonly (string Name, VideoCodec Codec, GpuVendor Vendor)[] Candidates =
    {
        ("h264_nvenc", VideoCodec.H264, GpuVendor.Nvidia), ("h264_amf", VideoCodec.H264, GpuVendor.Amd), ("h264_qsv", VideoCodec.H264, GpuVendor.Intel),
        ("h264_mf", VideoCodec.H264, GpuVendor.MediaFoundation), ("libx264", VideoCodec.H264, GpuVendor.None),
        ("hevc_nvenc", VideoCodec.HEVC, GpuVendor.Nvidia), ("hevc_amf", VideoCodec.HEVC, GpuVendor.Amd), ("hevc_qsv", VideoCodec.HEVC, GpuVendor.Intel),
        ("hevc_mf", VideoCodec.HEVC, GpuVendor.MediaFoundation), ("libx265", VideoCodec.HEVC, GpuVendor.None),
        ("av1_nvenc", VideoCodec.AV1, GpuVendor.Nvidia), ("av1_amf", VideoCodec.AV1, GpuVendor.Amd), ("av1_qsv", VideoCodec.AV1, GpuVendor.Intel),
        ("libsvtav1", VideoCodec.AV1, GpuVendor.None), ("libaom-av1", VideoCodec.AV1, GpuVendor.None),
        ("prores_ks", VideoCodec.ProRes422HQ, GpuVendor.None), ("prores_ks", VideoCodec.ProRes4444, GpuVendor.None),
        ("libvpx-vp9", VideoCodec.WebmVp9Alpha, GpuVendor.None), ("gif", VideoCodec.Gif, GpuVendor.None), ("png", VideoCodec.PngSequence, GpuVendor.None),
    };

    private static Task<IReadOnlyList<EncoderInfo>>? _cached;

    public static Task<IReadOnlyList<EncoderInfo>> DetectAsync(CancellationToken ct = default) => _cached ??= DetectCoreAsync(ct);

    private static async Task<IReadOnlyList<EncoderInfo>> DetectCoreAsync(CancellationToken ct)
    {
        var (_, list, _) = await ProcessRunner.RunAsync(FfmpegLocator.Ffmpeg, new[] { "-hide_banner", "-encoders" }, ct);
        var present = list.Split('\n').Select(l => l.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Where(p => p.Length >= 2).Select(p => p[1]).ToHashSet();
        var found = Candidates.Where(c => present.Contains(c.Name)).ToList();
        // Test-encode in parallel; software encoders are trusted without a test.
        var tests = found.Select(async c => (c, ok: c.Vendor == GpuVendor.None || await TestAsync(c.Name, ct)));
        var results = await Task.WhenAll(tests);
        return results.Where(r => r.ok).Select(r => new EncoderInfo(r.c.Name, r.c.Codec, r.c.Vendor)).ToList();
    }

    private static async Task<bool> TestAsync(string encoder, CancellationToken ct)
    {
        var pix = encoder.EndsWith("_qsv") || encoder.EndsWith("_mf") ? "nv12" : "yuv420p";
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            var (exit, _, _) = await ProcessRunner.RunAsync(FfmpegLocator.Ffmpeg, new[]
            {
                "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "color=black:s=256x256:r=30:d=0.2",
                "-frames:v", "3", "-pix_fmt", pix, "-c:v", encoder, "-f", "null", "-",
            }, timeout.Token);
            return exit == 0;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return false; }
    }

    /// <summary>Best working encoder for a codec, honouring the user's GPU/CPU preference.</summary>
    public static EncoderInfo? Pick(IEnumerable<EncoderInfo> available, VideoCodec codec, EncoderPreference pref)
    {
        var list = available.Where(e => e.Codec == codec).ToList(); // already in preference order
        return pref switch
        {
            EncoderPreference.Software => list.FirstOrDefault(e => !e.IsHardware) ?? list.FirstOrDefault(),
            EncoderPreference.Hardware => list.FirstOrDefault(e => e.IsHardware) ?? list.FirstOrDefault(),
            _ => list.FirstOrDefault(),
        };
    }

    internal static void ResetCache() => _cached = null;
}

/// <summary>Builds ffmpeg argument lists. Kept separate so it can be unit-tested without running ffmpeg.</summary>
public static class FfmpegArgs
{
    private static string F(double v) => v.ToString("0.######", CultureInfo.InvariantCulture);

    public static bool IsMov(VideoCodec c) => c is VideoCodec.ProRes422HQ or VideoCodec.ProRes4444;

    /// <summary>Video encoder options for a given encoder name.</summary>
    public static List<string> Video(string encoder, ExportSettings s)
    {
        long br = (long)(s.VideoMbps * 1_000_000);
        string b = br.ToString(CultureInfo.InvariantCulture), max = (br * 3 / 2).ToString(CultureInfo.InvariantCulture), buf = (br * 2).ToString(CultureInfo.InvariantCulture);
        bool nv12 = encoder.EndsWith("_qsv") || encoder.EndsWith("_mf");
        string pix = s.Codec switch
        {
            VideoCodec.ProRes4444 => "yuva444p10le",
            VideoCodec.ProRes422HQ => "yuv422p10le",
            VideoCodec.WebmVp9Alpha => "yuva420p",
            _ => nv12 ? "nv12" : "yuv420p",
        };
        if (s.Codec == VideoCodec.PngSequence) return new List<string> { "-c:v", "png", "-pix_fmt", "rgba" };
        if (s.Codec == VideoCodec.Gif)
            // Two-pass palette in one graph: good colours, small files.
            return new List<string> { "-vf", "split[a][b];[a]palettegen=stats_mode=diff[p];[b][p]paletteuse=dither=bayer:bayer_scale=4", "-c:v", "gif", "-loop", "0" };
        // RGB→YUV with BT.709 matrix (swscale defaults to BT.601, which shifts colours in HD/4K).
        var a = new List<string> { "-vf", $"scale=out_color_matrix=bt709:out_range=tv,format={pix}", "-c:v", encoder };
        switch (encoder)
        {
            case "prores_ks":
                a.AddRange(new[] { "-profile:v", s.Codec == VideoCodec.ProRes4444 ? "4" : "3", "-vendor", "apl0" });
                break;
            case "libvpx-vp9":
                a.AddRange(new[] { "-b:v", b, "-deadline", "good", "-cpu-used", "2", "-row-mt", "1" });
                break;
            case var e when e.EndsWith("_nvenc"):
                a.AddRange(new[] { "-preset", "p5", "-tune", "hq", "-rc", "vbr", "-b:v", b, "-maxrate", max, "-bufsize", buf, "-spatial-aq", "1" });
                break;
            case var e when e.EndsWith("_amf"):
                a.AddRange(new[] { "-quality", "quality", "-rc", "vbr_peak", "-b:v", b, "-maxrate", max, "-bufsize", buf });
                break;
            case var e when e.EndsWith("_qsv"):
                a.AddRange(new[] { "-preset", "slower", "-b:v", b, "-maxrate", max, "-bufsize", buf });
                break;
            case var e when e.EndsWith("_mf"):
                a.AddRange(new[] { "-rate_control", "quality", "-b:v", b, "-hw_encoding", "1" });
                break;
            case "libx264":
                a.AddRange(new[] { "-preset", "medium", "-b:v", b, "-maxrate", max, "-bufsize", buf, "-profile:v", "high" });
                break;
            case "libx265":
                a.AddRange(new[] { "-preset", "medium", "-b:v", b, "-maxrate", max, "-bufsize", buf });
                break;
            case "libsvtav1":
                a.AddRange(new[] { "-preset", "8", "-b:v", b });
                break;
            default:
                a.AddRange(new[] { "-b:v", b });
                break;
        }
        if (s.Codec == VideoCodec.HEVC) a.AddRange(new[] { "-tag:v", "hvc1" }); // plays in Windows Photos, QuickTime, phones
        if (CodecInfo.HasAlpha(s.Codec)) { a.AddRange(new[] { "-g", ((int)Math.Round(s.Rate.Value * 2)).ToString() }); return a; }
        a.AddRange(new[] { "-g", ((int)Math.Round(s.Rate.Value * 2)).ToString(), "-colorspace", "bt709", "-color_primaries", "bt709", "-color_trc", "bt709", "-color_range", "tv" });
        return a;
    }

    /// <summary>atempo only accepts 0.5–2.0 per stage, so larger changes are chained.</summary>
    public static IEnumerable<string> Atempo(double speed)
    {
        double x = speed;
        while (x > 2.0) { yield return "atempo=2.0"; x /= 2.0; }
        while (x < 0.5) { yield return "atempo=0.5"; x /= 0.5; }
        if (Math.Abs(x - 1) > 1e-6) yield return "atempo=" + F(x);
    }

    /// <summary>
    /// Input arguments and the filter graph that mixes the plan, with the same gains and fades
    /// as the preview mixer. Inputs start at <paramref name="firstInput"/>. Output label: [aout].
    /// </summary>
    public static (List<string> Inputs, string? Graph) Audio(AudioMixPlan plan, int firstInput)
    {
        var inputs = new List<string>();
        var parts = new List<string>();
        int i = 0;
        foreach (var e in plan.Entries)
        {
            inputs.AddRange(new[] { "-ss", F(Flicks.ToSeconds(e.SourceIn)), "-t", F(Flicks.ToSeconds(e.SourceLength)), "-i", e.Path });
            var f = new List<string> { "aresample=48000", "aformat=sample_fmts=fltp:channel_layouts=stereo" };
            if (e.Reverse) f.Add("areverse");
            f.AddRange(Atempo(e.Speed));
            f.Add(e.VolumeCurve is { Count: > 1 } curve ? $"volume='{VolumeExpr(curve)}':eval=frame" : "volume=" + F(e.Volume));
            double dur = Flicks.ToSeconds(e.Duration);
            if (e.FadeIn > 0) f.Add($"afade=t=in:st=0:d={F(Flicks.ToSeconds(e.FadeIn))}");
            if (e.FadeOut > 0) f.Add($"afade=t=out:st={F(Math.Max(0, dur - Flicks.ToSeconds(e.FadeOut)))}:d={F(Flicks.ToSeconds(e.FadeOut))}");
            long ms = (long)Math.Round(Flicks.ToSeconds(e.TimelineStart) * 1000);
            if (ms > 0) f.Add($"adelay={ms}:all=1");
            parts.Add($"[{firstInput + i}:a]{string.Join(",", f)}[a{i}]");
            i++;
        }
        if (i == 0) return (inputs, null);
        var labels = string.Concat(Enumerable.Range(0, i).Select(k => $"[a{k}]"));
        parts.Add($"{labels}amix=inputs={i}:duration=longest:dropout_transition=0:normalize=0,apad[aout]");
        return (inputs, string.Join(";", parts));
    }

    /// <summary>Piecewise-linear gain over clip time t, as an ffmpeg expression.</summary>
    internal static string VolumeExpr(IReadOnlyList<(double T, double V)> pts)
    {
        string expr = F(pts[^1].V);
        for (int i = pts.Count - 2; i >= 0; i--)
        {
            var (t0, v0) = pts[i]; var (t1, v1) = pts[i + 1];
            double span = Math.Max(1e-6, t1 - t0);
            // Commas are safe: the whole expression is single-quoted in the filter graph.
            expr = $"if(lt(t,{F(t1)}),{F(v0)}+({F(v1 - v0)})*(t-{F(t0)})/{F(span)},{expr})";
        }
        return expr;
    }

    /// <summary>The complete export command line, minus the executable.</summary>
    public static List<string> Export(ExportSettings s, AudioMixPlan plan, string encoder)
    {
        var a = new List<string> { "-hide_banner", "-loglevel", "error", "-y",
            "-f", "rawvideo", "-pix_fmt", "bgra", "-s", $"{s.Width}x{s.Height}", "-framerate", $"{s.Rate.Numerator}/{s.Rate.Denominator}", "-i", "pipe:0" };
        var (inputs, graph) = CodecInfo.HasAudio(s.Codec) ? Audio(plan, 1) : (new List<string>(), null);
        a.AddRange(inputs);
        if (graph != null) a.AddRange(new[] { "-filter_complex", graph, "-map", "0:v", "-map", "[aout]" });
        else a.AddRange(new[] { "-map", "0:v" });
        a.AddRange(Video(encoder, s));
        if (graph != null)
        {
            if (IsMov(s.Codec)) a.AddRange(new[] { "-c:a", "pcm_s16le" });
            else if (s.Codec == VideoCodec.WebmVp9Alpha) a.AddRange(new[] { "-c:a", "libopus", "-b:a", Math.Min(510, s.AudioKbps) + "k" });
            else a.AddRange(new[] { "-c:a", "aac", "-b:a", s.AudioKbps + "k" });
        }
        long frames = s.Rate.FrameCount(plan.Duration);
        a.AddRange(new[] { "-t", F(Flicks.ToSeconds(s.Rate.FrameToTime(frames))) });
        if (Path.GetExtension(s.OutputPath).Equals(".mp4", StringComparison.OrdinalIgnoreCase)) a.AddRange(new[] { "-movflags", "+faststart" });
        // PNG sequences are numbered files next to the chosen name: name_00001.png, name_00002.png…
        a.Add(s.Codec == VideoCodec.PngSequence ? Path.Combine(Path.GetDirectoryName(s.OutputPath) ?? "", Path.GetFileNameWithoutExtension(s.OutputPath) + "_%05d.png") : s.OutputPath);
        return a;
    }
}

/// <summary>Encodes rendered frames by piping raw BGRA into ffmpeg, which also mixes the audio.</summary>
public sealed class FfmpegEncoderSink : IFrameSink
{
    private readonly string _encoder;
    private Process? _p;
    private Stream? _in;
    private StringBuilder? _err;
    private string _out = "";

    public FfmpegEncoderSink(string encoderName) => _encoder = encoderName;

    public static async Task<FfmpegEncoderSink> CreateAsync(ExportSettings s, CancellationToken ct = default)
    {
        var all = await HardwareEncoderDetector.DetectAsync(ct);
        var pick = HardwareEncoderDetector.Pick(all, s.Codec, s.Encoder)
            ?? throw new NotSupportedException($"No {s.Codec} encoder is available in this FFmpeg build.");
        return new FfmpegEncoderSink(pick.Name);
    }

    public string EncoderName => _encoder;

    public void Begin(ExportSettings s, AudioMixPlan audio)
    {
        _out = s.OutputPath;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(s.OutputPath))!);
        _p = Process.Start(ProcessRunner.Info(FfmpegLocator.Ffmpeg, FfmpegArgs.Export(s, audio, _encoder), stdin: true))!;
        _err = ProcessRunner.DrainStderr(_p);
        _ = _p.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
        _in = _p.StandardInput.BaseStream;
    }

    public void WriteFrame(BgraFrame f)
    {
        try { _in!.Write(f.Data, 0, f.Stride * f.Height); }
        catch (IOException) { throw new IOException("The encoder stopped: " + Tail()); }
    }

    public async Task CompleteAsync(CancellationToken ct)
    {
        _in!.Close();
        await _p!.WaitForExitAsync(ct);
        if (_p.ExitCode != 0) throw new IOException($"Export failed ({_encoder}): {Tail()}");
    }

    public void Abort()
    {
        if (_p != null) ProcessRunner.TryKill(_p);
        try { _p?.WaitForExit(2000); if (File.Exists(_out)) File.Delete(_out); } catch (IOException) { }
    }

    private string Tail()
    {
        if (_err == null) return "";
        Thread.Sleep(100);
        lock (_err) return string.Join(" ", _err.ToString().Split('\n').Where(l => l.Trim().Length > 0).TakeLast(3));
    }

    public void Dispose()
    {
        if (_p == null) return;
        ProcessRunner.TryKill(_p);
        try { _p.WaitForExit(2000); } catch (InvalidOperationException) { }
        _p.Dispose();
    }
}

/// <summary>Small preview images for the media bin and timeline clips.</summary>
public sealed class ThumbnailService : IDisposable
{
    private readonly FfmpegFrameReader _reader = new() { HardwareDecode = false };
    private readonly SemaphoreSlim _gate = new(2);

    /// <summary>Thumbnail taken 10% into the clip (or the image itself), fitted inside width×height.</summary>
    public async Task<BgraFrame?> GetAsync(MediaAsset m, int width = 192, int height = 108, CancellationToken ct = default)
    {
        if (!m.HasVideo) return null;
        await _gate.WaitAsync(ct);
        try
        {
            long t = m.IsStill ? 0 : Math.Min(Flicks.PerSecond, m.Duration / 10);
            return await Task.Run(() => _reader.GetFrame(m, t, width, height, Guid.NewGuid()), ct);
        }
        finally { _gate.Release(); }
    }

    public void Dispose() => _reader.Dispose();
}

/// <summary>Creates light, edit-friendly copies of heavy footage (H.265 4K+, 6K, RAW).</summary>
public static class ProxyService
{
    /// <summary>
    /// Writes a 1080p (or smaller) H.264 proxy with a short GOP for fast scrubbing.
    /// Timing is preserved, so clips switch between proxy and original seamlessly.
    /// </summary>
    public static async Task<string> GenerateAsync(MediaAsset m, string proxyDir, IProgress<double>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(proxyDir);
        var outPath = Path.Combine(proxyDir, $"{m.Id:N}_proxy.mp4");
        var encoders = await HardwareEncoderDetector.DetectAsync(ct);
        var enc = HardwareEncoderDetector.Pick(encoders, VideoCodec.H264, EncoderPreference.Hardware)?.Name ?? "libx264";
        var pix = enc.EndsWith("_qsv") || enc.EndsWith("_mf") ? "nv12" : "yuv420p";
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-nostdin", "-y", "-progress", "pipe:1" };
        if (OperatingSystem.IsWindows()) args.AddRange(new[] { "-hwaccel", "auto" });
        args.AddRange(new[] { "-i", m.Path, "-map", "0:v:0", "-map", "0:a?", "-vf", $"scale=-2:'min(1080,ih)',format={pix}",
            "-fps_mode", "passthrough", "-c:v", enc, "-g", "15", "-b:v", "12M", "-c:a", "aac", "-b:a", "160k", outPath + ".part.mp4" });
        var p = Process.Start(ProcessRunner.Info(FfmpegLocator.Ffmpeg, args))!;
        var err = ProcessRunner.DrainStderr(p);
        double total = Flicks.ToSeconds(m.Duration);
        using var reg = ct.Register(() => ProcessRunner.TryKill(p));
        string? line;
        while ((line = await p.StandardOutput.ReadLineAsync(ct)) != null)
            if (line.StartsWith("out_time_us=") && long.TryParse(line[12..], out var us) && total > 0)
                progress?.Report(Math.Min(1, us / 1e6 / total));
        await p.WaitForExitAsync(ct);
        if (p.ExitCode != 0) { lock (err) throw new IOException("Proxy failed: " + err.ToString().Trim()); }
        File.Move(outPath + ".part.mp4", outPath, overwrite: true);
        return outPath;
    }
}
