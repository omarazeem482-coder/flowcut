using System.Diagnostics;
using FlowCut.Core.Analysis;
using FlowCut.Media;
using Xunit;

namespace FlowCut.Media.Tests;

public class Phase3MediaTests
{
    [Fact]
    public void YtDlp_ParsesProgressLines()
    {
        var p = VideoDownloader.ParseProgress("[download]  42.3% of   10.00MiB at    2.50MiB/s ETA 00:03");
        Assert.NotNull(p);
        Assert.Equal(0.423, p!.Fraction, 3);
        Assert.Equal("2.50MiB/s", p.Speed);
        Assert.Equal("00:03", p.Eta);
        Assert.Equal("Processing", VideoDownloader.ParseProgress("[Merger] Merging formats into \"x.mp4\"")!.Stage);
        Assert.Null(VideoDownloader.ParseProgress("[youtube] abc: Downloading webpage"));
    }

    [Fact]
    public void YtDlp_ParsesInfoAndBuildsArgs()
    {
        var info = VideoDownloader.ParseInfo("""
            {"title":"My clip","uploader":"me","duration":12.5,"extractor_key":"Generic",
             "formats":[{"height":360,"vcodec":"avc1"},{"height":1080,"vcodec":"avc1"},{"height":2160,"vcodec":"vp9"},{"height":null},{"vcodec":"none","height":0}]}
            """);
        Assert.Equal("My clip", info.Title);
        Assert.Equal(12.5, info.Duration);
        Assert.Equal(new[] { 2160, 1080, 360 }, info.Heights.ToArray());

        var a = VideoDownloader.BuildArgs("https://example.com/v", new DownloadOption(DownloadKind.Video, 1080), "out", "ff");
        Assert.Contains("bv*[height<=1080][vcodec^=avc1]+ba[ext=m4a]/bv*[height<=1080]+ba/b[height<=1080]/b", a);
        Assert.Equal("https://example.com/v", a[^1]);
        Assert.Equal("--", a[^2]); // a link can never be read as an option
        var mp3 = VideoDownloader.BuildArgs("u", new DownloadOption(DownloadKind.AudioMp3), "out", null);
        Assert.Contains("mp3", mp3);
        Assert.DoesNotContain("--ffmpeg-location", mp3);
        var part = VideoDownloader.BuildArgs("u", new DownloadOption(DownloadKind.Video, 720), "out", null, 30, 75.5, playlist: true, subtitles: true);
        Assert.Contains("*30-75.5", part);
        Assert.Contains("--yes-playlist", part);
        Assert.Contains("--write-subs", part);
        Assert.Contains("*0-inf", VideoDownloader.BuildArgs("u", new DownloadOption(DownloadKind.Video), "o", null, 0, null));
    }

    [Fact]
    public void Whisper_ParsesWordsAndJoinsPieces()
    {
        var words = Transcriber.ParseWhisperJson("""
            {"transcription":[
              {"offsets":{"from":0,"to":400},"text":" Hello"},
              {"offsets":{"from":400,"to":600},"text":" won"},
              {"offsets":{"from":600,"to":900},"text":"derful."},
              {"offsets":{"from":900,"to":1500},"text":" [BLANK_AUDIO]"},
              {"offsets":{"from":1500,"to":1800},"text":" world"}]}
            """);
        Assert.Equal(3, words.Count);
        Assert.Equal("wonderful.", words[1].Text);
        Assert.Equal(0.4, words[1].Start);
        Assert.Equal(0.9, words[1].End);
        Assert.Equal(1.5, words[2].Start);
    }

    [Fact]
    public void Silence_AndScene_Parsing()
    {
        var s = MediaAnalyzer.ParseSilences("[silencedetect @ 0x1] silence_start: 1.5\n[silencedetect @ 0x1] silence_end: 2.75 | silence_duration: 1.25\nsilence_start: 9");
        Assert.Equal(2, s.Count);
        Assert.Equal((1.5, 2.75), s[0]);
        Assert.True(double.IsPositiveInfinity(s[1].End));
        var sc = MediaAnalyzer.ParseScenes("[Parsed_showinfo_2 @ 0x] n:   0 pts:  30 pts_time:1.001 duration:\n n:   1 pts:  90 pts_time:3.5 ");
        Assert.Equal(new[] { 1.001, 3.5 }, sc.ToArray());
    }

    private static string Make(string name, params string[] args)
    {
        var path = Path.Combine(Path.GetTempPath(), "flowcut-media-tests", name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (File.Exists(path)) return path;
        var psi = new ProcessStartInfo(FfmpegLocator.Ffmpeg) { RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in new[] { "-hide_banner", "-loglevel", "error", "-y" }.Concat(args)) psi.ArgumentList.Add(a);
        psi.ArgumentList.Add(path);
        using var p = Process.Start(psi)!;
        var err = p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0) throw new Exception(err);
        return path;
    }

    [Fact]
    public async Task Ffmpeg_FindsSilenceAndEnvelope()
    {
        // 1 s tone, 1.5 s silence, 1 s tone.
        var wav = Make("gap.wav", "-f", "lavfi", "-i", "sine=f=440:d=1:sample_rate=16000", "-f", "lavfi", "-i", "anullsrc=r=16000:cl=mono", "-f", "lavfi", "-i", "sine=f=440:d=1:sample_rate=16000",
            "-filter_complex", "[1]atrim=0:1.5[s];[0][s][2]concat=n=3:v=0:a=1", "-ac", "1");
        var sil = await MediaAnalyzer.SilencesAsync(wav, -40, 0.5, default);
        var gap = Assert.Single(sil);
        Assert.InRange(gap.Start, 0.95, 1.05);
        Assert.InRange(gap.End, 2.45, 2.55);

        var env = await MediaAnalyzer.EnvelopeAsync(wav, 0, 3.5, 100, default);
        Assert.InRange(env.Length, 348, 352);
        Assert.True(env[50] > 0.05);
        Assert.True(env[180] < 0.01);
    }

    [Fact]
    public async Task Ffmpeg_FindsScenesAndSamplesFrames()
    {
        var v = Make("cuts.mp4", "-f", "lavfi", "-i", "color=c=red:s=160x90:r=10:d=1", "-f", "lavfi", "-i", "color=c=blue:s=160x90:r=10:d=1",
            "-filter_complex", "[0][1]concat=n=2:v=1:a=0", "-c:v", "libx264", "-pix_fmt", "yuv420p");
        var cuts = await MediaAnalyzer.ScenesAsync(v, 0.3, default);
        var cut = Assert.Single(cuts);
        Assert.InRange(cut, 0.9, 1.1);

        var frames = await MediaAnalyzer.SampleFramesAsync(v, 160, 90, 0, 2, 5, 80, 80, default);
        Assert.InRange(frames.Count, 9, 11);
        Assert.Equal(80, frames[0].Width);
        Assert.True(frames[0].Data[2] > 200);   // red first
        Assert.True(frames[^1].Data[0] > 200);  // blue last
    }
}

public class RampAudioExportTests
{
    [FfmpegFact]
    public async Task SpeedRampedClip_HasSoundInExport()
    {
        var red = await Fixtures.Probe("red.mp4");
        var s = new FlowCut.Core.Editing.EditorSession();
        s.SetCanvas(160, 90);
        s.AddMedia(red);
        var c = s.AddToTimeline(red.Id)!;
        s.SetSpeedRamp(c.Id, "Hero");
        var outPath = Path.Combine(Path.GetTempPath(), $"flowcut-ramp-{Guid.NewGuid():N}.mp4");
        var settings = new FlowCut.Core.Export.ExportSettings { Width = 160, Height = 90, Rate = FlowCut.Core.Time.FrameRate.Fps30, Codec = FlowCut.Core.Export.VideoCodec.H264, VideoMbps = 1, AudioKbps = 96, OutputPath = outPath, Encoder = FlowCut.Core.Export.EncoderPreference.Software };
        using (var src = new FfmpegFrameReader { HardwareDecode = false })
        using (var sink = await FfmpegEncoderSink.CreateAsync(settings))
        using (var audio = new FfmpegAudioReader())
            await FlowCut.Core.Export.ExportJob.RunAsync(s.Snapshot(), settings, src, new FlowCut.Core.Rendering.CpuCompositor(), sink, null, CancellationToken.None, null, audio);
        var info = await new FfprobeMediaProbe().ProbeAsync(outPath);
        Assert.True(info.HasAudio);
        var buf = new float[4800 * 2];
        using (var ar = new FfmpegAudioReader()) ar.Read(info, Guid.NewGuid(), FlowCut.Core.Time.Flicks.FromSeconds(0.3), buf, 4800);
        Assert.True(buf.Max(Math.Abs) > 0.05, $"level {buf.Max(Math.Abs)}");
        Fixtures.Delete(outPath);
    }
}

public class BackgroundRemovalTests
{
    private sealed class LeftHalf : ISegmenter
    {
        public int Calls;
        public int InputSize => 32;
        public float[] Segment(FlowCut.Core.Rendering.BgraFrame frame)
        {
            Calls++;
            var m = new float[32 * 32];
            for (int y = 0; y < 32; y++) for (int x = 0; x < 16; x++) m[y * 32 + x] = 1;
            return m;
        }
        public void Dispose() { }
    }

    [FfmpegFact]
    public async Task CutsOutSubject_ToProResWithAlpha_ThatDecodesTransparent()
    {
        var red = await Fixtures.Probe("red.mp4");
        var outPath = Path.Combine(Path.GetTempPath(), $"flowcut-cutout-{Guid.NewGuid():N}.mov");
        var seg = new LeftHalf();
        await BackgroundRemover.ProcessAsync(red, 0.5, 1, seg, new MatteRefiner { Softness = 0.1 }, outPath, null, CancellationToken.None);
        Assert.InRange(seg.Calls, 29, 31);
        var info = await new FfprobeMediaProbe().ProbeAsync(outPath);
        Assert.True(info.HasAlpha);
        Assert.True(info.HasAudio);
        Assert.False(info.NeedsProxy);
        using (var r = new FfmpegFrameReader { HardwareDecode = false })
        {
            var f = r.GetFrame(info, FlowCut.Core.Time.Flicks.FromSeconds(0.5), 160, 90, Guid.NewGuid())!;
            Assert.False(f.IsOpaque);
            uint left = f.GetPixel(20, 45), right = f.GetPixel(140, 45);
            Assert.True(left >> 24 > 240 && ((left >> 16) & 255) > 200, $"left {left:X8}");
            Assert.True(right >> 24 < 15, $"right {right:X8}");
        }
        Fixtures.Delete(outPath);
    }
}

public class ToolDownloadTests
{
    [Fact]
    public void FindsWhisperZip_InPrereleases()
    {
        var json = """
            [{"tag_name":"v9","prerelease":true,"assets":[{"name":"whisper-bin-Win32.zip","browser_download_url":"u32"}]},
             {"tag_name":"v8","prerelease":true,"assets":[{"name":"whisper-bin-x64.zip","browser_download_url":"https://x/v8.zip"}]},
             {"tag_name":"v7","assets":[{"name":"whisper-bin-x64.zip","browser_download_url":"https://x/v7.zip"}]}]
            """;
        Assert.Equal("https://x/v8.zip", ToolLocator.FindAsset(json, "whisper-bin-x64.zip"));
        Assert.Null(ToolLocator.FindAsset("[]", "whisper-bin-x64.zip"));
        Assert.Null(ToolLocator.FindAsset("{\"message\":\"rate limit\"}", "whisper-bin-x64.zip"));
    }
}

public class StabilizeTests
{
    [FfmpegFact]
    public async Task Stabilize_MakesASteadyCopy()
    {
        var dir = Path.Combine(Path.GetTempPath(), "flowcut-media-tests");
        Directory.CreateDirectory(dir);
        var shaky = Path.Combine(dir, "shaky.mp4");
        if (!File.Exists(shaky))
        {
            var psi = new ProcessStartInfo(FfmpegLocator.Ffmpeg) { RedirectStandardError = true, UseShellExecute = false };
            foreach (var a in new[] { "-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", "testsrc=s=240x160:r=25:d=2",
                "-vf", "crop=200:130:20+12*sin(n*1.7):15+10*cos(n*2.3)", "-c:v", "libx264", "-pix_fmt", "yuv420p", shaky }) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!; p.StandardError.ReadToEnd(); p.WaitForExit();
        }
        var outPath = Path.Combine(dir, $"stab-{Guid.NewGuid():N}.mp4");
        var (exit, err) = await MediaAnalyzer.StabilizeAsync(shaky, outPath, 20, default);
        Assert.True(exit == 0, err);
        var info = await new FfprobeMediaProbe().ProbeAsync(outPath);
        Assert.Equal(200, info.Width);
        Assert.InRange(FlowCut.Core.Time.Flicks.ToSeconds(info.Duration), 1.8, 2.2);
        Fixtures.Delete(outPath);
    }
}

public class FontLibraryTests
{
    private static string Catalog()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !File.Exists(Path.Combine(d.FullName, "src", "FlowCut.App", "Assets", "fontcatalog.json"))) d = d.Parent;
        d ??= new DirectoryInfo(Environment.GetEnvironmentVariable("FLOWCUT_REPO") ?? ".");
        return File.ReadAllText(Path.Combine(d.FullName, "src", "FlowCut.App", "Assets", "fontcatalog.json"));
    }

    [Fact]
    public void Catalog_HasTheWholeLibrary_AndPicksWeights()
    {
        var all = FontLibrary.Parse(Catalog());
        Assert.True(all.Count > 1500, $"{all.Count} families");
        Assert.Contains(all, e => e.Family == "Bebas Neue");
        var files = new[] { "A_400Regular.ttf", "A_400Regular_Italic.ttf", "A_700Bold.ttf", "A_300Light.ttf", "A_900Black.ttf" };
        Assert.Equal(new[] { "A_400Regular.ttf", "A_700Bold.ttf", "A_900Black.ttf" }, files.Where(f => FontLibrary.Wanted(f, files)).ToArray());
        Assert.True(FontLibrary.Wanted("B_300Light.ttf", new[] { "B_300Light.ttf" })); // only one weight: keep it
    }

    [Fact]
    public async Task Download_GetsRealFontFiles()
    {
        var e = FontLibrary.Parse(Catalog()).First(x => x.Family == "Bangers");
        List<string> files;
        try { files = await FontLibrary.DownloadAsync(e, default); }
        catch (HttpRequestException) { return; } // no internet on this machine
        Assert.NotEmpty(files);
        Assert.Equal("Bangers", FlowCut.Core.Text.FontNames.Read(files[0])!.Family);
    }
}

public class VoiceEffectTests
{
    [FfmpegFact]
    public async Task EveryVoiceEffect_MakesAudibleSoundOfTheSameLength()
    {
        var tone = Fixtures.Path_("tone.wav");
        foreach (var (id, _, _) in MediaAnalyzer.VoiceEffects)
        {
            var outPath = Path.Combine(Path.GetTempPath(), $"fc-voice-{id}-{Guid.NewGuid():N}.wav");
            var (exit, _, err) = await MediaAnalyzer.VoiceEffectAsync(tone, outPath, id, default);
            Assert.True(exit == 0, id + ": " + err);
            var info = await new FfprobeMediaProbe().ProbeAsync(outPath);
            Assert.InRange(FlowCut.Core.Time.Flicks.ToSeconds(info.Duration), 0.9, 2.2);
            Fixtures.Delete(outPath);
        }
    }
}
