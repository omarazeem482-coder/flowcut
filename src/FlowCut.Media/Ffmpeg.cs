using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using FlowCut.Core.Media;
using FlowCut.Core.Model;
using FlowCut.Core.Time;

namespace FlowCut.Media;

/// <summary>Finds ffmpeg and ffprobe: FLOWCUT_FFMPEG_DIR, then the app's ffmpeg\ folder, then PATH.</summary>
public static class FfmpegLocator
{
    private static readonly string Exe = OperatingSystem.IsWindows() ? ".exe" : "";
    private static string? _ffmpeg, _ffprobe;

    public static string? FfmpegPath => _ffmpeg ??= Find("ffmpeg");
    public static string? FfprobePath => _ffprobe ??= Find("ffprobe");
    public static bool Available => FfmpegPath != null && FfprobePath != null;

    public static string Ffmpeg => FfmpegPath ?? throw new FileNotFoundException("FFmpeg was not found. Put ffmpeg.exe and ffprobe.exe in the app's ffmpeg folder.");
    public static string Ffprobe => FfprobePath ?? throw new FileNotFoundException("ffprobe was not found.");

    /// <summary>Forget cached paths (after the user installs FFmpeg).</summary>
    public static void Reset() { _ffmpeg = null; _ffprobe = null; }

    private static string? Find(string name)
    {
        var dirs = new List<string?>
        {
            Environment.GetEnvironmentVariable("FLOWCUT_FFMPEG_DIR"),
            Path.Combine(AppContext.BaseDirectory, "ffmpeg"),
            AppContext.BaseDirectory,
        };
        dirs.AddRange((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator));
        foreach (var d in dirs)
        {
            if (string.IsNullOrWhiteSpace(d)) continue;
            var p = Path.Combine(d, name + Exe);
            if (File.Exists(p)) return p;
        }
        return null;
    }
}

internal static class ProcessRunner
{
    public static ProcessStartInfo Info(string exe, IEnumerable<string> args, bool stdin = false)
    {
        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = stdin,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = null,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        return psi;
    }

    public static async Task<(int Exit, string Out, string Err)> RunAsync(string exe, IEnumerable<string> args, CancellationToken ct = default)
    {
        var psi = Info(exe, args);
        psi.StandardOutputEncoding = Encoding.UTF8;
        psi.StandardErrorEncoding = Encoding.UTF8;
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEndAsync(ct);
        var e = p.StandardError.ReadToEndAsync(ct);
        try { await p.WaitForExitAsync(ct); }
        catch (OperationCanceledException) { TryKill(p); throw; }
        return (p.ExitCode, await o, await e);
    }

    public static void TryKill(Process p)
    {
        try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { }
    }

    /// <summary>Drains stderr in the background so a chatty ffmpeg never blocks; keeps the tail for error messages.</summary>
    public static StringBuilder DrainStderr(Process p)
    {
        var sb = new StringBuilder();
        _ = Task.Run(async () =>
        {
            try
            {
                var buf = new char[4096];
                int n;
                while ((n = await p.StandardError.ReadAsync(buf, 0, buf.Length)) > 0)
                    lock (sb) { sb.Append(buf, 0, n); if (sb.Length > 16000) sb.Remove(0, sb.Length - 8000); }
            }
            catch (Exception) { }
        });
        return sb;
    }

    public static string F(double v) => v.ToString("0.######", CultureInfo.InvariantCulture);
}

/// <summary>Reads file metadata with ffprobe.</summary>
public sealed class FfprobeMediaProbe : IMediaProbe
{
    private static readonly HashSet<string> ImageExt = new(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg", ".bmp", ".webp", ".gif", ".tif", ".tiff", ".heic" };

    public async Task<MediaAsset> ProbeAsync(string path, CancellationToken ct = default)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("File not found", path);
        var (exit, json, err) = await ProcessRunner.RunAsync(FfmpegLocator.Ffprobe,
            new[] { "-v", "error", "-print_format", "json", "-show_format", "-show_streams", path }, ct);
        if (exit != 0) throw new InvalidDataException($"Can't read {Path.GetFileName(path)}: {err.Trim()}");
        return Parse(path, json);
    }

    internal static MediaAsset Parse(string path, string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var m = new MediaAsset { Path = path, Name = Path.GetFileName(path) };
        JsonElement? v = null, a = null;
        if (root.TryGetProperty("streams", out var streams))
            foreach (var s in streams.EnumerateArray())
            {
                var type = s.GetProperty("codec_type").GetString();
                bool attachedPic = s.TryGetProperty("disposition", out var d) && d.TryGetProperty("attached_pic", out var ap) && ap.GetInt32() == 1;
                if (type == "video" && v == null && !attachedPic) v = s;
                if (type == "audio" && a == null) a = s;
            }
        double dur = 0;
        if (root.TryGetProperty("format", out var fmt) && fmt.TryGetProperty("duration", out var fd))
            double.TryParse(fd.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out dur);

        bool isImage = ImageExt.Contains(Path.GetExtension(path)) && a == null && Path.GetExtension(path).ToLowerInvariant() != ".gif";
        if (v is JsonElement vs)
        {
            m.HasVideo = true;
            m.Width = vs.GetProperty("width").GetInt32();
            m.Height = vs.GetProperty("height").GetInt32();
            m.VideoCodec = vs.TryGetProperty("codec_name", out var cn) ? cn.GetString() : null;
            m.FrameRate = ParseRate(vs, "avg_frame_rate") ?? ParseRate(vs, "r_frame_rate");
            m.Rotation = ReadRotation(vs);
            if (Math.Abs(m.Rotation) % 180 == 90) (m.Width, m.Height) = (m.Height, m.Width); // ffmpeg auto-rotates on decode
            string pix = vs.TryGetProperty("pix_fmt", out var pf) ? pf.GetString() ?? "" : "";
            m.HasAlpha = HasAlphaFormat(pix) || (vs.TryGetProperty("tags", out var vt) && vt.TryGetProperty("alpha_mode", out var am) && am.GetString() == "1");
            m.NeedsProxy = !m.HasAlpha && NeedsProxy(m.VideoCodec, m.Width, m.Height, pix);
        }
        if (a is JsonElement au)
        {
            m.HasAudio = true;
            m.SampleRate = au.TryGetProperty("sample_rate", out var sr) && int.TryParse(sr.GetString(), out var r) ? r : 48000;
            m.Channels = au.TryGetProperty("channels", out var ch) ? ch.GetInt32() : 2;
        }
        m.Kind = isImage ? MediaKind.Image : m.HasVideo ? MediaKind.Video : m.HasAudio ? MediaKind.Audio
            : throw new InvalidDataException($"{m.Name} has no video or audio.");
        m.Duration = m.Kind == MediaKind.Image ? 0 : Flicks.FromSeconds(dur);
        if (m.Kind == MediaKind.Video && m.FrameRate == null) m.FrameRate = FrameRate.Fps30;
        return m;
    }

    public static bool HasAlphaFormat(string pix) =>
        pix.StartsWith("yuva") || pix.StartsWith("gbrap") || pix.StartsWith("ya") || pix is "rgba" or "bgra" or "argb" or "abgr" or "rgba64le" or "rgba64be" or "bgra64le" or "pal8";

    /// <summary>Footage that is too heavy to scrub smoothly gets an edit-friendly proxy.</summary>
    public static bool NeedsProxy(string? codec, int w, int h, string pixFmt)
    {
        long px = (long)w * h;
        if (px > 4096L * 2304) return true;                                   // 6K and up
        if (codec is "hevc" or "av1" && px > 3840L * 2160) return true;
        if (codec is "hevc" && pixFmt.Contains("10") && px > 1920L * 1080) return true; // 10-bit HEVC phone footage
        if (codec is "prores_raw" or "braw" or "cfhd") return true;
        return false;
    }

    private static FrameRate? ParseRate(JsonElement s, string prop)
    {
        if (!s.TryGetProperty(prop, out var r)) return null;
        var parts = (r.GetString() ?? "").Split('/');
        if (parts.Length != 2 || !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ||
            !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var d) || d == 0 || n == 0) return null;
        return FrameRate.FromDouble(n / d);
    }

    private static int ReadRotation(JsonElement s)
    {
        if (s.TryGetProperty("side_data_list", out var sdl))
            foreach (var sd in sdl.EnumerateArray())
                if (sd.TryGetProperty("rotation", out var rot) && rot.TryGetDouble(out var deg)) return (int)Math.Round(deg);
        if (s.TryGetProperty("tags", out var tags) && tags.TryGetProperty("rotate", out var rt) && int.TryParse(rt.GetString(), out var r2)) return r2;
        return 0;
    }
}
