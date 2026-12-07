using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FlowCut.Core.Analysis;
using FlowCut.Core.Rendering;

namespace FlowCut.Media;

/// <summary>
/// Finds and installs optional helper tools (yt-dlp, whisper.cpp) in %LOCALAPPDATA%\FlowCut\tools.
/// The app ships without them; they are fetched on first use from their official GitHub releases.
/// </summary>
public static partial class ToolLocator
{
    private static readonly string Exe = OperatingSystem.IsWindows() ? ".exe" : "";
    public static string ToolsDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FlowCut", "tools");
    public static string ModelsDir => Path.Combine(ToolsDir, "models");

    public static string? Find(string name)
    {
        // A copy updated by the user (yt-dlp -U writes next to itself) wins over the bundled one.
        var dirs = new List<string?> { ToolsDir, Path.Combine(ToolsDir, name), Path.Combine(AppContext.BaseDirectory, "tools"), AppContext.BaseDirectory };
        dirs.AddRange((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator));
        foreach (var d in dirs)
        {
            if (string.IsNullOrWhiteSpace(d)) continue;
            var p = Path.Combine(d, name + Exe);
            if (File.Exists(p)) return p;
        }
        return null;
    }

    public static string? YtDlp => Find("yt-dlp");
    public static string? Whisper => Find("whisper-cli");

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(30) };
    static ToolLocator() => Http.DefaultRequestHeaders.UserAgent.ParseAdd("FlowCut/1.0");

    /// <summary>Downloads a URL to a file with progress (0..1). Writes to a temp file first.</summary>
    public static async Task DownloadFileAsync(string url, string dest, IProgress<double>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        using var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();
        long? total = resp.Content.Headers.ContentLength;
        var tmp = dest + ".part";
        await using (var src = await resp.Content.ReadAsStreamAsync(ct))
        await using (var fs = File.Create(tmp))
        {
            var buf = new byte[1 << 16]; long done = 0; int n;
            while ((n = await src.ReadAsync(buf, ct)) > 0)
            {
                await fs.WriteAsync(buf.AsMemory(0, n), ct);
                done += n;
                if (total > 0) progress?.Report((double)done / total.Value);
            }
        }
        File.Move(tmp, dest, true);
    }

    /// <summary>Installs yt-dlp (Windows build) if it isn't already present. Returns its path.</summary>
    public static async Task<string> EnsureYtDlpAsync(IProgress<double>? progress, CancellationToken ct)
    {
        if (YtDlp is { } p) return p;
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Install yt-dlp and put it on PATH.");
        var dest = Path.Combine(ToolsDir, "yt-dlp.exe");
        await DownloadFileAsync("https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe", dest, progress, ct);
        return dest;
    }

    /// <summary>Installs the whisper.cpp command-line tool (x64 Windows build) if missing.</summary>
    public static async Task<string> EnsureWhisperAsync(IProgress<double>? progress, CancellationToken ct)
    {
        if (Whisper is { } p) return p;
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Install whisper.cpp (whisper-cli) and put it on PATH.");
        var dir = Path.Combine(ToolsDir, "whisper");
        var zip = Path.Combine(ToolsDir, "whisper.zip");
        await DownloadFileAsync(await FindWhisperZipAsync(ct), zip, progress, ct);
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
        ZipFile.ExtractToDirectory(zip, dir);
        File.Delete(zip);
        // The zip nests binaries in a Release folder; flatten so Find() sees them.
        foreach (var f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(ToolsDir, Path.GetFileName(f));
            File.Copy(f, target, true);
        }
        return Whisper ?? throw new FileNotFoundException("whisper-cli.exe was not found in the downloaded package.");
    }

    /// <summary>
    /// whisper.cpp publishes its Windows builds as pre-releases, which GitHub's "latest" link skips,
    /// so look through recent releases for the newest whisper-bin-x64.zip (x64 also runs on Windows on ARM).
    /// </summary>
    public static async Task<string> FindWhisperZipAsync(CancellationToken ct)
    {
        var json = await Http.GetStringAsync("https://api.github.com/repos/ggml-org/whisper.cpp/releases?per_page=20", ct);
        return FindAsset(json, "whisper-bin-x64.zip") ?? throw new InvalidOperationException("Couldn't find the speech engine download. Try again later.");
    }

    /// <summary>The download URL of the first asset with this name in a GitHub releases list (newest first).</summary>
    public static string? FindAsset(string releasesJson, string name)
    {
        using var doc = JsonDocument.Parse(releasesJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;
        foreach (var rel in doc.RootElement.EnumerateArray())
            if (rel.TryGetProperty("assets", out var assets))
                foreach (var a in assets.EnumerateArray())
                    if (a.TryGetProperty("name", out var n) && n.GetString() == name && a.TryGetProperty("browser_download_url", out var u))
                        return u.GetString();
        return null;
    }

    /// <summary>Speech model files, smallest first.</summary>
    public static readonly (string Name, string File, int SizeMb)[] WhisperModels =
    {
        ("Tiny (fast)", "ggml-tiny.bin", 75),
        ("Base (balanced)", "ggml-base.bin", 142),
        ("Small (accurate)", "ggml-small.bin", 466),
    };

    public static async Task<string> EnsureModelAsync(string file, IProgress<double>? progress, CancellationToken ct)
    {
        var dest = Path.Combine(ModelsDir, file);
        if (File.Exists(dest)) return dest;
        await DownloadFileAsync($"https://huggingface.co/ggerganov/whisper.cpp/resolve/main/{file}", dest, progress, ct);
        return dest;
    }
}

/// <summary>What a link points to, from yt-dlp's JSON.</summary>
public sealed record RemoteInfo(string Title, string? Uploader, double Duration, string? Thumbnail, IReadOnlyList<int> Heights, string Extractor);

public enum DownloadKind { Video, AudioMp3, AudioM4a }

public sealed record DownloadOption(DownloadKind Kind, int MaxHeight = 0)
{
    public string Label => Kind switch
    {
        DownloadKind.AudioMp3 => "Audio (MP3)",
        DownloadKind.AudioM4a => "Audio (M4A)",
        _ => MaxHeight > 0 ? $"Video {MaxHeight}p" : "Video (best)",
    };
}

/// <summary>Progress line from yt-dlp.</summary>
public sealed record DownloadProgress(double Fraction, string Speed, string Eta, string Stage);

/// <summary>
/// Downloads videos with yt-dlp. Only for content the user owns or has permission to use;
/// the UI shows that notice before every download.
/// </summary>
public sealed partial class VideoDownloader
{
    public const string RightsNotice = "Only download content you own or have permission to use, and respect each platform's Terms of Service.";

    public async Task<RemoteInfo> ProbeAsync(string url, CancellationToken ct)
    {
        var exe = await ToolLocator.EnsureYtDlpAsync(null, ct);
        var (exit, o, e) = await ProcessRunner.RunAsync(exe, new[] { "-J", "--no-playlist", "--no-warnings", url }, ct);
        if (exit != 0) throw new InvalidOperationException(FirstError(e) ?? "This link couldn't be read.");
        return ParseInfo(o);
    }

    public static RemoteInfo ParseInfo(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        string S(string k) => r.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
        double dur = r.TryGetProperty("duration", out var d) && d.ValueKind == JsonValueKind.Number ? d.GetDouble() : 0;
        var heights = new SortedSet<int>();
        if (r.TryGetProperty("formats", out var fm) && fm.ValueKind == JsonValueKind.Array)
            foreach (var f in fm.EnumerateArray())
                if (f.TryGetProperty("height", out var h) && h.ValueKind == JsonValueKind.Number && h.GetInt32() >= 144 &&
                    (!f.TryGetProperty("vcodec", out var vc) || vc.GetString() != "none"))
                    heights.Add(h.GetInt32());
        return new RemoteInfo(S("title") is { Length: > 0 } t ? t : "Untitled", S("uploader"), dur, S("thumbnail") is { Length: > 0 } th ? th : null,
            heights.Reverse().ToList(), S("extractor_key"));
    }

    /// <summary>yt-dlp arguments for an option. Video is merged to MP4 (H.264/AAC preferred so it edits smoothly).</summary>
    public static List<string> BuildArgs(string url, DownloadOption opt, string outDir, string? ffmpegDir, double? from = null, double? to = null, bool playlist = false, bool subtitles = false)
    {
        var a = new List<string> { playlist ? "--yes-playlist" : "--no-playlist", "--newline", "--no-warnings", "--restrict-filenames", "-P", outDir,
            "-o", playlist ? "%(playlist_title).40s/%(playlist_index)03d %(title).70s [%(id)s].%(ext)s" : "%(title).80s [%(id)s].%(ext)s", "--print", "after_move:filepath" };
        if (ffmpegDir != null) { a.Add("--ffmpeg-location"); a.Add(ffmpegDir); }
        if (from != null || to != null)
        {
            // Just a part of the video; cutting at exact times needs a re-encode at the cut points.
            string F(double? v) => v == null ? "inf" : v.Value.ToString("0.###", CultureInfo.InvariantCulture);
            a.AddRange(new[] { "--download-sections", $"*{(from == null ? "0" : F(from))}-{F(to)}", "--force-keyframes-at-cuts" });
        }
        if (subtitles && opt.Kind == DownloadKind.Video) a.AddRange(new[] { "--write-subs", "--sub-langs", "en.*,orig", "--convert-subs", "srt" });
        switch (opt.Kind)
        {
            case DownloadKind.AudioMp3: a.AddRange(new[] { "-f", "ba/b", "-x", "--audio-format", "mp3", "--audio-quality", "0" }); break;
            case DownloadKind.AudioM4a: a.AddRange(new[] { "-f", "ba[ext=m4a]/ba/b", "-x", "--audio-format", "m4a" }); break;
            default:
                string h = opt.MaxHeight > 0 ? $"[height<={opt.MaxHeight}]" : "";
                a.AddRange(new[] { "-f", $"bv*{h}[vcodec^=avc1]+ba[ext=m4a]/bv*{h}+ba/b{h}/b", "--merge-output-format", "mp4" });
                break;
        }
        a.Add("--");
        a.Add(url);
        return a;
    }

    [GeneratedRegex(@"\[download\]\s+(?<p>[\d.]+)%(?:.*?at\s+(?<s>\S+))?(?:.*?ETA\s+(?<e>\S+))?")]
    private static partial Regex ProgressRx();

    public static DownloadProgress? ParseProgress(string line)
    {
        var m = ProgressRx().Match(line);
        if (m.Success && double.TryParse(m.Groups["p"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var p))
            return new DownloadProgress(p / 100, m.Groups["s"].Value, m.Groups["e"].Value, "Downloading");
        if (line.StartsWith("[Merger]") || line.StartsWith("[ExtractAudio]") || line.StartsWith("[VideoConvertor]")) return new DownloadProgress(1, "", "", "Processing");
        return null;
    }

    /// <summary>Downloads and returns the final file path.</summary>
    public async Task<string> DownloadAsync(string url, DownloadOption opt, string outDir, IProgress<DownloadProgress>? progress, CancellationToken ct) =>
        (await DownloadAllAsync(url, opt, outDir, progress, ct)).Last();

    /// <summary>Downloads (a part of) a video or a whole playlist; returns every file made.</summary>
    public async Task<List<string>> DownloadAllAsync(string url, DownloadOption opt, string outDir, IProgress<DownloadProgress>? progress, CancellationToken ct,
        double? from = null, double? to = null, bool playlist = false, bool subtitles = false)
    {
        var exe = await ToolLocator.EnsureYtDlpAsync(null, ct);
        Directory.CreateDirectory(outDir);
        var ff = FfmpegLocator.FfmpegPath is { } f ? Path.GetDirectoryName(f) : null;
        var psi = ProcessRunner.Info(exe, BuildArgs(url, opt, outDir, ff, from, to, playlist, subtitles));
        psi.StandardOutputEncoding = Encoding.UTF8; psi.StandardErrorEncoding = Encoding.UTF8;
        using var p = Process.Start(psi)!;
        var err = new StringBuilder();
        var errTask = Task.Run(async () => { string? l; while ((l = await p.StandardError.ReadLineAsync()) != null) lock (err) err.AppendLine(l); });
        var files = new List<string>();
        using (ct.Register(() => ProcessRunner.TryKill(p)))
        {
            string? line;
            while ((line = await p.StandardOutput.ReadLineAsync()) != null)
            {
                if (ParseProgress(line) is { } pr) progress?.Report(pr);
                else if (!line.StartsWith('[') && line.Trim().Length > 0 && File.Exists(line.Trim())) files.Add(line.Trim());
            }
            await p.WaitForExitAsync(CancellationToken.None);
        }
        await errTask;
        ct.ThrowIfCancellationRequested();
        // A playlist can finish with some items failing; keep what worked.
        if (files.Count == 0) throw new InvalidOperationException(FirstError(err.ToString()) ?? "Download failed.");
        return files;
    }

    /// <summary>Updates yt-dlp to the latest release (sites change often).</summary>
    public async Task<string> UpdateAsync(CancellationToken ct)
    {
        var exe = await ToolLocator.EnsureYtDlpAsync(null, ct);
        // The app's own folder can be read-only (Microsoft Store installs), so update a per-user copy.
        if (!Path.GetFullPath(exe).StartsWith(Path.GetFullPath(ToolLocator.ToolsDir), StringComparison.OrdinalIgnoreCase))
        {
            var copy = Path.Combine(Directory.CreateDirectory(ToolLocator.ToolsDir).FullName, Path.GetFileName(exe));
            File.Copy(exe, copy, overwrite: true);
            exe = copy;
        }
        var (_, o, e) = await ProcessRunner.RunAsync(exe, new[] { "-U" }, ct);
        return (o + e).Trim().Split('\n').LastOrDefault()?.Trim() ?? "";
    }

    private static string? FirstError(string err) =>
        err.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("ERROR:"))?.Replace("ERROR:", "").Trim();
}

/// <summary>Speech to text with whisper.cpp; returns word timings.</summary>
public sealed class Transcriber
{
    public async Task<List<Word>> TranscribeAsync(string mediaPath, double startSeconds, double lengthSeconds, string modelFile, string language,
        IProgress<(string Stage, double Fraction)>? progress, CancellationToken ct)
    {
        progress?.Report(("Getting speech engine", 0));
        var exe = await ToolLocator.EnsureWhisperAsync(new Progress<double>(f => progress?.Report(("Getting speech engine", f))), ct);
        var model = await ToolLocator.EnsureModelAsync(modelFile, new Progress<double>(f => progress?.Report(("Getting speech model", f))), ct);
        var tmp = Path.Combine(Path.GetTempPath(), "flowcut-asr-" + Guid.NewGuid().ToString("N"));
        var wav = tmp + ".wav";
        try
        {
            progress?.Report(("Preparing audio", 0));
            var (exit, _, e) = await ProcessRunner.RunAsync(FfmpegLocator.Ffmpeg, new[]
            {
                "-hide_banner", "-y", "-ss", ProcessRunner.F(startSeconds), "-t", ProcessRunner.F(lengthSeconds), "-i", mediaPath,
                "-vn", "-ac", "1", "-ar", "16000", "-c:a", "pcm_s16le", wav,
            }, ct);
            if (exit != 0) throw new InvalidOperationException("Couldn't read audio: " + e.Split('\n').LastOrDefault(l => l.Trim().Length > 0));
            progress?.Report(("Listening", 0));
            var args = new List<string> { "-m", model, "-f", wav, "-ml", "1", "-sow", "-oj", "-of", tmp, "-pp", "-t", Math.Max(2, Environment.ProcessorCount - 1).ToString() };
            if (!string.IsNullOrEmpty(language)) { args.Add("-l"); args.Add(language); }
            var psi = ProcessRunner.Info(exe, args);
            using var p = Process.Start(psi)!;
            var outTask = p.StandardOutput.ReadToEndAsync(ct);
            using (ct.Register(() => ProcessRunner.TryKill(p)))
            {
                string? line;
                while ((line = await p.StandardError.ReadLineAsync()) != null)
                {
                    var m = Regex.Match(line, @"progress\s*=\s*(\d+)%");
                    if (m.Success) progress?.Report(("Listening", int.Parse(m.Groups[1].Value) / 100.0));
                }
                await p.WaitForExitAsync(CancellationToken.None);
            }
            ct.ThrowIfCancellationRequested();
            if (!File.Exists(tmp + ".json")) throw new InvalidOperationException("Speech recognition failed.");
            var words = ParseWhisperJson(await File.ReadAllTextAsync(tmp + ".json", ct));
            return words.Select(w => w with { Start = w.Start + startSeconds, End = w.End + startSeconds }).ToList();
        }
        finally
        {
            foreach (var f in new[] { wav, tmp + ".json" }) try { File.Delete(f); } catch (IOException) { }
        }
    }

    /// <summary>Parses whisper.cpp -oj output (one word per segment with -ml 1) into words.</summary>
    public static List<Word> ParseWhisperJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var res = new List<Word>();
        if (!doc.RootElement.TryGetProperty("transcription", out var tr)) return res;
        // Non-speech labels come through as [Music], [Applause], (music)... and, with word-level tokens (-ml 1),
        // get split into "[", "Music", "]". Track bracket depth so every piece of a bracketed tag is dropped,
        // not just the one starting with "[".
        int depth = 0;
        foreach (var seg in tr.EnumerateArray())
        {
            var text = seg.GetProperty("text").GetString() ?? "";
            var trimmed = text.Trim();
            if (trimmed.Length == 0) continue;

            bool hadBracket = trimmed.IndexOfAny(new[] { '[', ']', '(', ')' }) >= 0;
            foreach (var c in trimmed)
            {
                if (c is '[' or '(') depth++;
                else if (c is ']' or ')') depth = Math.Max(0, depth - 1);
            }
            if (depth > 0 || hadBracket) continue; // inside or part of a [Music]/(applause) tag

            // Strip the musical-note glyphs whisper wraps singing in, keeping the lyrics between them.
            var clean = trimmed.Trim('\u266a', '\u266b', '\u2669', '\u266c', '\u2668').Trim();
            if (clean.Length == 0) continue;

            var off = seg.GetProperty("offsets");
            double s = off.GetProperty("from").GetDouble() / 1000, e = off.GetProperty("to").GetDouble() / 1000;
            // whisper splits some words into pieces without a leading space; join them back.
            if (res.Count > 0 && !text.StartsWith(' '))
                res[^1] = res[^1] with { Text = res[^1].Text + clean, End = e };
            else res.Add(new Word(clean, s, e));
        }
        return res;
    }
}

/// <summary>FFmpeg-based analysis: loudness envelopes, silence, scene cuts, frame sampling.</summary>
public static class MediaAnalyzer
{
    /// <summary>Loudness envelope (RMS, <paramref name="rate"/> values per second) of a range of a file.</summary>
    public static async Task<float[]> EnvelopeAsync(string path, double start, double length, int rate, CancellationToken ct)
    {
        const int sr = 8000;
        var psi = ProcessRunner.Info(FfmpegLocator.Ffmpeg, new[]
        {
            "-hide_banner", "-nostdin", "-ss", ProcessRunner.F(start), "-t", ProcessRunner.F(length), "-i", path,
            "-vn", "-ac", "1", "-ar", sr.ToString(), "-f", "f32le", "pipe:1",
        });
        using var p = Process.Start(psi)!;
        ProcessRunner.DrainStderr(p);
        using var ms = new MemoryStream();
        using (ct.Register(() => ProcessRunner.TryKill(p)))
        {
            await p.StandardOutput.BaseStream.CopyToAsync(ms, ct);
            await p.WaitForExitAsync(CancellationToken.None);
        }
        return ToEnvelope(ms.GetBuffer(), (int)ms.Length, sr / rate);
    }

    private static float[] ToEnvelope(byte[] buf, int len, int hop)
    {
        var samples = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(buf.AsSpan(0, len / 4 * 4));
        return Envelope.Rms(samples, 1, hop);
    }

    /// <summary>Silent ranges (seconds, relative to the file) using ffmpeg's silencedetect.</summary>
    public static async Task<List<(double Start, double End)>> SilencesAsync(string path, double thresholdDb, double minSeconds, CancellationToken ct)
    {
        var (_, _, e) = await ProcessRunner.RunAsync(FfmpegLocator.Ffmpeg, new[]
        {
            "-hide_banner", "-nostdin", "-i", path, "-vn", "-af", $"silencedetect=noise={ProcessRunner.F(thresholdDb)}dB:d={ProcessRunner.F(minSeconds)}", "-f", "null", "-",
        }, ct);
        return ParseSilences(e);
    }

    public static List<(double Start, double End)> ParseSilences(string stderr)
    {
        var res = new List<(double, double)>();
        double? s = null;
        foreach (Match m in Regex.Matches(stderr, @"silence_(start|end):\s*(-?[\d.]+)"))
        {
            double v = double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            if (m.Groups[1].Value == "start") s = Math.Max(0, v);
            else if (s != null) { res.Add((s.Value, v)); s = null; }
        }
        if (s != null) res.Add((s.Value, double.PositiveInfinity));
        return res;
    }

    /// <summary>Scene-cut times (seconds) using ffmpeg's scene score.</summary>
    public static async Task<List<double>> ScenesAsync(string path, double threshold, CancellationToken ct)
    {
        var (_, _, e) = await ProcessRunner.RunAsync(FfmpegLocator.Ffmpeg, new[]
        {
            "-hide_banner", "-nostdin", "-i", path, "-an", "-vf", $"scale=320:-2,select='gt(scene\\,{ProcessRunner.F(threshold)})',showinfo", "-f", "null", "-",
        }, ct);
        return ParseScenes(e);
    }

    public static List<double> ParseScenes(string stderr) =>
        Regex.Matches(stderr, @"pts_time:\s*([\d.]+)").Select(m => double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).ToList();

    /// <summary>Decodes frames at <paramref name="fps"/> from a range, scaled to fit <paramref name="maxW"/>×<paramref name="maxH"/>.</summary>
    public static async Task<List<BgraFrame>> SampleFramesAsync(string path, int srcW, int srcH, double start, double length, double fps, int maxW, int maxH, CancellationToken ct)
    {
        var (w, h) = FfmpegFrameReader.FitSize(srcW, srcH, maxW, maxH);
        var psi = ProcessRunner.Info(FfmpegLocator.Ffmpeg, new[]
        {
            "-hide_banner", "-nostdin", "-ss", ProcessRunner.F(start), "-t", ProcessRunner.F(length), "-i", path,
            "-an", "-vf", $"fps={ProcessRunner.F(fps)},scale={w}:{h}:flags=bilinear", "-pix_fmt", "bgra", "-f", "rawvideo", "pipe:1",
        });
        using var p = Process.Start(psi)!;
        ProcessRunner.DrainStderr(p);
        var frames = new List<BgraFrame>();
        var s = p.StandardOutput.BaseStream;
        using (ct.Register(() => ProcessRunner.TryKill(p)))
        {
            while (true)
            {
                var f = new BgraFrame(w, h);
                int read = 0;
                while (read < f.Data.Length)
                {
                    int n = await s.ReadAsync(f.Data.AsMemory(read), ct);
                    if (n == 0) break;
                    read += n;
                }
                if (read < f.Data.Length) break;
                frames.Add(f);
            }
            await p.WaitForExitAsync(CancellationToken.None);
        }
        return frames;
    }

    /// <summary>Smooth slow motion by motion-interpolating to <paramref name="factor"/>× the frame rate (new file).</summary>
    public static Task<(int Exit, string Out, string Err)> InterpolateAsync(string input, string output, double targetFps, CancellationToken ct) =>
        ProcessRunner.RunAsync(FfmpegLocator.Ffmpeg, new[]
        {
            "-hide_banner", "-y", "-i", input, "-vf", $"minterpolate=fps={ProcessRunner.F(targetFps)}:mi_mode=mci:mc_mode=aobmc:vsbmc=1",
            "-c:v", "libx264", "-crf", "16", "-preset", "medium", "-c:a", "copy", output,
        }, ct);

    /// <summary>
    /// Steadies shaky footage (new file). Uses FFmpeg's two-pass vid.stab when this FFmpeg has it
    /// (smooth camera path, crops the wobbling edges), otherwise its one-pass deshake filter.
    /// </summary>
    public static async Task<(int Exit, string Err)> StabilizeAsync(string input, string output, int smoothing, CancellationToken ct)
    {
        var (_, filters, _) = await ProcessRunner.RunAsync(FfmpegLocator.Ffmpeg, new[] { "-hide_banner", "-filters" }, ct);
        var enc = new[] { "-c:v", "libx264", "-crf", "16", "-preset", "medium", "-pix_fmt", "yuv420p", "-c:a", "copy", output };
        if (filters.Contains("vidstabdetect"))
        {
            var trf = Path.Combine(Path.GetTempPath(), $"flowcut-stab-{Guid.NewGuid():N}.trf");
            try
            {
                // Paths inside filter options need escaped colons and forward slashes.
                string f = trf.Replace('\\', '/').Replace(":", "\\:");
                var (e1, _, err1) = await ProcessRunner.RunAsync(FfmpegLocator.Ffmpeg, new[] { "-hide_banner", "-y", "-i", input, "-vf", $"vidstabdetect=shakiness=6:accuracy=12:result='{f}'", "-f", "null", "-" }, ct);
                if (e1 != 0) return (e1, err1);
                var args = new List<string> { "-hide_banner", "-y", "-i", input, "-vf", $"vidstabtransform=input='{f}':smoothing={Math.Clamp(smoothing, 1, 100)}:zoom=0:optzoom=1,unsharp=5:5:0.4" };
                args.AddRange(enc);
                var (e2, _, err2) = await ProcessRunner.RunAsync(FfmpegLocator.Ffmpeg, args, ct);
                return (e2, err2);
            }
            finally { try { File.Delete(trf); } catch (IOException) { } }
        }
        var a = new List<string> { "-hide_banner", "-y", "-i", input, "-vf", "deshake=rx=64:ry=64:edge=mirror" };
        a.AddRange(enc);
        var (e, _, err) = await ProcessRunner.RunAsync(FfmpegLocator.Ffmpeg, a, ct);
        return (e, err);
    }

    /// <summary>Voice changer presets (name, FFmpeg audio filter). Pitch changes keep the speed the same.</summary>
    public static readonly (string Id, string Name, string Filter)[] VoiceEffects =
    {
        ("chipmunk", "Chipmunk", "asetrate=48000*1.5,aresample=48000,atempo=0.6667"),
        ("high", "Higher", "asetrate=48000*1.22,aresample=48000,atempo=0.82"),
        ("deep", "Deep", "asetrate=48000*0.78,aresample=48000,atempo=1.282"),
        ("monster", "Monster", "asetrate=48000*0.62,aresample=48000,atempo=1.613,aecho=0.6:0.5:40:0.3"),
        ("robot", "Robot", "afftfilt=real='hypot(re,im)*sin(0)':imag='hypot(re,im)*cos(0)':win_size=512:overlap=0.75,volume=1.6"),
        ("echo", "Echo", "aecho=0.8:0.88:280:0.4"),
        ("cave", "Cave", "aecho=0.8:0.9:500|900:0.35|0.22"),
        ("radio", "Radio", "highpass=f=400,lowpass=f=3200,acompressor=threshold=0.1:ratio=6,volume=1.5"),
        ("phone", "Phone call", "highpass=f=600,lowpass=f=2600,acrusher=bits=10:mode=log:aa=1,volume=1.4"),
        ("megaphone", "Megaphone", "highpass=f=700,lowpass=f=2800,acompressor=threshold=0.05:ratio=10,volume=2.2,alimiter=limit=0.95"),
        ("underwater", "Underwater", "lowpass=f=500,aecho=0.6:0.7:60:0.3,volume=1.3"),
        ("alien", "Alien", "vibrato=f=8:d=0.6,asetrate=48000*1.15,aresample=48000,atempo=0.87"),
    };

    /// <summary>Writes a voice-changed copy of a file's sound (WAV).</summary>
    public static Task<(int Exit, string Out, string Err)> VoiceEffectAsync(string input, string output, string effectId, CancellationToken ct)
    {
        var fx = VoiceEffects.First(v => v.Id == effectId);
        return ProcessRunner.RunAsync(FfmpegLocator.Ffmpeg, new[] { "-hide_banner", "-y", "-i", input, "-vn", "-ac", "2", "-ar", "48000", "-af", "aresample=48000," + fx.Filter, "-c:a", "pcm_s16le", output }, ct);
    }

    /// <summary>High-quality upscale (Lanczos + light sharpening) to the given height (new file).</summary>
    public static Task<(int Exit, string Out, string Err)> UpscaleAsync(string input, string output, int height, CancellationToken ct) =>
        ProcessRunner.RunAsync(FfmpegLocator.Ffmpeg, new[]
        {
            "-hide_banner", "-y", "-i", input, "-vf", $"scale=-2:{height}:flags=lanczos,unsharp=5:5:0.6",
            "-c:v", "libx264", "-crf", "16", "-preset", "medium", "-c:a", "copy", output,
        }, ct);

    /// <summary>Denoises speech (FFT denoiser + high-pass) into a new audio file.</summary>
    public static Task<(int Exit, string Out, string Err)> CleanVoiceAsync(string input, string output, CancellationToken ct) =>
        ProcessRunner.RunAsync(FfmpegLocator.Ffmpeg, new[]
        {
            "-hide_banner", "-y", "-i", input, "-vn", "-af", "highpass=f=80,afftdn=nf=-25,loudnorm=I=-16:TP=-1.5:LRA=11", "-c:a", "pcm_s16le", output,
        }, ct);
}

/// <summary>
/// One-click background removal: decodes a range of a video, cuts out the subject on every frame with an
/// <see cref="ISegmenter"/>, and writes a ProRes 4444 .mov with transparency (plus the original sound).
/// </summary>
public static class BackgroundRemover
{
    public static async Task ProcessAsync(FlowCut.Core.Model.MediaAsset m, double start, double length, ISegmenter seg, MatteRefiner refiner,
        string outPath, IProgress<double>? progress, CancellationToken ct, int maxSize = 1920)
    {
        var (w, h) = FfmpegFrameReader.FitSize(m.Width, m.Height, maxSize, maxSize);
        var rate = m.FrameRate ?? FlowCut.Core.Time.FrameRate.Fps30;
        string r = $"{rate.Numerator}/{rate.Denominator}";
        long total = Math.Max(1, (long)Math.Round(length * rate.Value));
        var dec = Process.Start(ProcessRunner.Info(FfmpegLocator.Ffmpeg, new[]
        {
            "-hide_banner", "-loglevel", "error", "-nostdin", "-ss", ProcessRunner.F(start), "-t", ProcessRunner.F(length), "-i", m.DecodePath,
            "-an", "-sn", "-fps_mode", "cfr", "-r", r, "-vf", $"scale={w}:{h}:flags=bicubic,format=bgra", "-f", "rawvideo", "pipe:1",
        }))!;
        ProcessRunner.DrainStderr(dec);
        var encArgs = new List<string>
        {
            "-hide_banner", "-loglevel", "error", "-y", "-f", "rawvideo", "-pix_fmt", "bgra", "-s", $"{w}x{h}", "-r", r, "-i", "pipe:0",
        };
        if (m.HasAudio) encArgs.AddRange(new[] { "-ss", ProcessRunner.F(start), "-t", ProcessRunner.F(length), "-i", m.Path, "-map", "0:v", "-map", "1:a?", "-c:a", "pcm_s16le" });
        encArgs.AddRange(new[] { "-c:v", "prores_ks", "-profile:v", "4444", "-pix_fmt", "yuva444p10le", "-alpha_bits", "16", "-vendor", "apl0", "-shortest", outPath });
        var enc = Process.Start(ProcessRunner.Info(FfmpegLocator.Ffmpeg, encArgs, stdin: true))!;
        var encErr = ProcessRunner.DrainStderr(enc);
        try
        {
            using (ct.Register(() => { ProcessRunner.TryKill(dec); ProcessRunner.TryKill(enc); }))
            {
                var input = dec.StandardOutput.BaseStream;
                var output = enc.StandardInput.BaseStream;
                long n = 0;
                while (true)
                {
                    var f = new BgraFrame(w, h);
                    int read = 0;
                    while (read < f.Data.Length)
                    {
                        int k = await input.ReadAsync(f.Data.AsMemory(read), ct);
                        if (k == 0) break;
                        read += k;
                    }
                    if (read < f.Data.Length) break;
                    var mask = await Task.Run(() => seg.Segment(f), ct);
                    refiner.Apply(f, mask, seg.InputSize);
                    await output.WriteAsync(f.Data, ct);
                    progress?.Report(Math.Min(1, ++n / (double)total));
                }
                output.Close();
                await enc.WaitForExitAsync(CancellationToken.None);
            }
            ct.ThrowIfCancellationRequested();
            if (enc.ExitCode != 0) throw new InvalidOperationException("FFmpeg couldn't write the cut-out video: " + encErr.ToString().Trim().Split('\n').LastOrDefault());
        }
        finally
        {
            ProcessRunner.TryKill(dec); ProcessRunner.TryKill(enc);
            try { dec.WaitForExit(2000); enc.WaitForExit(2000); } catch (InvalidOperationException) { }
            dec.Dispose(); enc.Dispose();
        }
    }
}

public static class StillCutout
{
    /// <summary>Saves a rendered frame as a PNG (keeps transparency).</summary>
    public static async Task SavePngAsync(BgraFrame f, string path, CancellationToken ct = default)
    {
        var psi = ProcessRunner.Info(FfmpegLocator.Ffmpeg, new[] { "-hide_banner", "-loglevel", "error", "-y", "-f", "rawvideo", "-pix_fmt", "bgra", "-s", $"{f.Width}x{f.Height}", "-i", "pipe:0", "-frames:v", "1", path }, stdin: true);
        using var p = Process.Start(psi)!;
        var err = ProcessRunner.DrainStderr(p);
        await p.StandardInput.BaseStream.WriteAsync(f.Data, ct);
        p.StandardInput.Close();
        await p.WaitForExitAsync(ct);
        if (p.ExitCode != 0) throw new InvalidOperationException("Couldn't save the picture: " + err);
    }

    /// <summary>Background removal for a picture: writes a PNG with transparency.</summary>
    public static async Task ProcessAsync(FlowCut.Core.Model.MediaAsset m, ISegmenter seg, MatteRefiner refiner, string outPng, CancellationToken ct, int maxSize = 4096)
    {
        BgraFrame f;
        using (var r = new FfmpegFrameReader { HardwareDecode = false })
            f = (r.GetFrame(m, 0, maxSize, maxSize, Guid.NewGuid()) ?? throw new InvalidOperationException("Couldn't read the picture.")).Copy();
        var mask = await Task.Run(() => seg.Segment(f), ct);
        refiner.Temporal = 0;
        refiner.Apply(f, mask, seg.InputSize);
        var psi = ProcessRunner.Info(FfmpegLocator.Ffmpeg, new[] { "-hide_banner", "-loglevel", "error", "-y", "-f", "rawvideo", "-pix_fmt", "bgra", "-s", $"{f.Width}x{f.Height}", "-i", "pipe:0", "-frames:v", "1", outPng }, stdin: true);
        using var p = Process.Start(psi)!;
        var err = ProcessRunner.DrainStderr(p);
        await p.StandardInput.BaseStream.WriteAsync(f.Data, ct);
        p.StandardInput.Close();
        await p.WaitForExitAsync(ct);
        if (p.ExitCode != 0) throw new InvalidOperationException("Couldn't save the cut-out picture: " + err);
    }
}

/// <summary>
/// The Google Fonts library (about 1,900 families, OFL/Apache licensed), downloaded on demand from the npm registry
/// (the @expo-google-fonts packages carry the original .ttf files). Regular, Bold and Black weights are kept.
/// </summary>
public static class FontLibrary
{
    public sealed record Entry(string Package, string Family, string Version);

    public static IReadOnlyList<Entry> Parse(string catalogJson)
    {
        using var doc = JsonDocument.Parse(catalogJson);
        return doc.RootElement.EnumerateArray().Select(e => new Entry(e.GetProperty("p").GetString()!, e.GetProperty("f").GetString()!, e.TryGetProperty("v", out var v) ? v.GetString() ?? "" : "")).ToList();
    }

    public static string Folder => Directory.CreateDirectory(Path.Combine(ToolLocator.ToolsDir, "..", "Fonts")).FullName;

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(5) };

    /// <summary>Which files of a package to keep: upright Regular/Bold/Black (or the only weight there is).</summary>
    public static bool Wanted(string fileName, IReadOnlyCollection<string> all)
    {
        if (!fileName.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase) || fileName.Contains("Italic", StringComparison.OrdinalIgnoreCase)) return false;
        bool any = all.Any(f => f.Contains("_400Regular") || f.Contains("_700Bold") || f.Contains("_900Black"));
        return !any || fileName.Contains("_400Regular") || fileName.Contains("_700Bold") || fileName.Contains("_900Black");
    }

    /// <summary>Downloads a family's fonts into <see cref="Folder"/>; returns the .ttf paths (already there = no download).</summary>
    public static async Task<List<string>> DownloadAsync(Entry e, CancellationToken ct)
    {
        var dir = Directory.CreateDirectory(Path.Combine(Folder, e.Package)).FullName;
        var have = Directory.GetFiles(dir, "*.ttf").ToList();
        if (have.Count > 0) return have;
        Http.DefaultRequestHeaders.UserAgent.TryParseAdd("FlowCut/1.0");
        var meta = await Http.GetStringAsync($"https://registry.npmjs.org/@expo-google-fonts/{e.Package}/latest", ct);
        string tarball;
        using (var doc = JsonDocument.Parse(meta)) tarball = doc.RootElement.GetProperty("dist").GetProperty("tarball").GetString()!;
        var bytes = await Http.GetByteArrayAsync(tarball, ct);
        // .tgz → entries; collect the .ttf files first so we can pick weights.
        var files = new Dictionary<string, byte[]>();
        using (var gz = new GZipStream(new MemoryStream(bytes), CompressionMode.Decompress))
        using (var tar = new System.Formats.Tar.TarReader(gz))
        {
            System.Formats.Tar.TarEntry? te;
            while ((te = tar.GetNextEntry()) != null)
            {
                if (te.DataStream == null || !te.Name.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase)) continue;
                using var ms = new MemoryStream();
                te.DataStream.CopyTo(ms);
                files[Path.GetFileName(te.Name)] = ms.ToArray();
            }
        }
        var names = files.Keys.ToList();
        var res = new List<string>();
        foreach (var (name, data) in files.Where(f => Wanted(f.Key, names)))
        {
            var path = Path.Combine(dir, name);
            await File.WriteAllBytesAsync(path, data, ct);
            res.Add(path);
        }
        if (res.Count == 0) throw new InvalidOperationException($"{e.Family} has no usable font files.");
        return res;
    }
}
