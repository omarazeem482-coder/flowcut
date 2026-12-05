using FlowCut.Core.Analysis;
using FlowCut.Core.Model;
using FlowCut.Core.Rendering;
using Xunit;
using static FlowCut.Core.Tests.TestUtil;

namespace FlowCut.Core.Tests;

public class Phase3Tests
{
    private static float[] Clicks(double bpm, double seconds, int rate)
    {
        var env = new float[(int)(seconds * rate)];
        for (int i = 0; i < env.Length; i++) env[i] = 0.01f;
        double period = 60.0 / bpm;
        for (double t = 0.25; t < seconds; t += period)
        {
            int i = (int)Math.Round(t * rate);
            for (int k = 0; k < 6 && i + k < env.Length; k++) env[i + k] = (float)(0.8 * Math.Exp(-k * 0.6));
        }
        return env;
    }

    [Fact]
    public void Beats_FindsTempoAndPositions()
    {
        var (beats, bpm) = BeatDetector.Detect(Clicks(120, 10, 100), 100);
        Assert.InRange(bpm, 116, 124);
        Assert.InRange(beats.Count, 18, 20);
        for (int i = 1; i < beats.Count; i++) Assert.InRange(beats[i] - beats[i - 1], 0.45, 0.55);
        Assert.InRange(beats[0], 0.22, 0.28);
    }

    [Fact]
    public void Rms_OfConstantSignal()
    {
        var x = Enumerable.Repeat(0.5f, 200).ToArray();
        var env = Envelope.Rms(x, 2, 10);
        Assert.Equal(10, env.Length);
        Assert.All(env, v => Assert.InRange(v, 0.499, 0.501));
    }

    [Fact]
    public void Ducking_LowersUnderSpeechOnly()
    {
        var env = new float[1000]; // 10 s at 100/s
        for (int i = 300; i < 500; i++) env[i] = 0.3f; // speech 3–5 s
        var keys = AutoDucking.Keyframes(env, 100, S(1), duckGain: 0.2, hold: 0);
        Assert.Equal(1, keys[0].Gain);
        var low = keys.Where(k => k.Gain < 1).ToList();
        Assert.Equal(2, low.Count);
        Assert.Equal(S(4), low[0].Time);   // 1 s offset + 3 s
        Assert.Equal(S(6), low[1].Time);
        Assert.Equal(1, keys[^1].Gain);
        for (int i = 1; i < keys.Count; i++) Assert.True(keys[i].Time > keys[i - 1].Time);

        var s = Session(Song(20));
        var music = s.AddToTimeline(s.Project.Media[0].Id)!;
        AutoDucking.Apply(music, keys);
        Assert.Equal(0.2, Animation.Value(music, Prop.Volume, S(4.5) - music.Start), 3);
        Assert.Equal(1, Animation.Value(music, Prop.Volume, S(8) - music.Start), 3);
    }

    [Fact]
    public void AudioSync_FindsOffset()
    {
        var rnd = new Random(3);
        var a = new float[3000];
        for (int i = 0; i < a.Length; i++) a[i] = (float)rnd.NextDouble();
        var b = a.Skip(250).Take(2000).ToArray(); // B started 2.5 s into A
        var (off, conf) = AudioSync.FindOffset(a, b, 100, 10);
        Assert.Equal(2.5, off, 2);
        Assert.True(conf > 0.9);
    }

    private static BgraFrame Square(int x, int y)
    {
        var f = new BgraFrame(160, 120);
        var rnd = new Random(1);
        for (int i = 0; i < f.Data.Length; i += 4) { byte v = (byte)rnd.Next(40, 60); f.Data[i] = f.Data[i + 1] = f.Data[i + 2] = v; f.Data[i + 3] = 255; }
        for (int yy = -6; yy <= 6; yy++)
            for (int xx = -6; xx <= 6; xx++)
            {
                int i = (y + yy) * f.Stride + (x + xx) * 4;
                byte v = (byte)(xx < 0 ^ yy < 0 ? 230 : 120);
                f.Data[i] = f.Data[i + 1] = f.Data[i + 2] = v;
            }
        return f;
    }

    [Fact]
    public void Tracker_FollowsMovingPatch()
    {
        var frames = Enumerable.Range(0, 10).Select(i => Square(40 + i * 5, 50 + i * 3)).ToList();
        var track = PointTracker.Track(frames, 40, 50, 8, 12);
        Assert.Equal(10, track.Count);
        for (int i = 0; i < 10; i++)
        {
            Assert.Equal(40 + i * 5, track[i].X, 0);
            Assert.Equal(50 + i * 3, track[i].Y, 0);
        }

        var s = Session(Video(5));
        var title = s.AddGenerated(ClipKind.Text)!;
        PointTracker.ApplyAsKeyframes(title, track.Select((p, i) => (S(i * 0.1), p.X, p.Y)).ToList(), 12, 1920, 1080, 160, 120);
        Assert.Equal((40 - 80) * 12, Animation.Value(title, Prop.X, 0), 1);
        Assert.Equal((50 + 27 - 60) * 12, Animation.Value(title, Prop.Y, S(0.9)), 1);
    }

    [Fact]
    public void Reframe_PansTowardsAction()
    {
        var still = new BgraFrame(100, 50);
        var frames = new List<BgraFrame> { still };
        for (int k = 0; k < 8; k++)
        {
            var f = new BgraFrame(100, 50);
            for (int y = 0; y < 50; y++) for (int x = 80; x < 95; x++) f.Data[y * f.Stride + x * 4 + 1] = (byte)((k % 2) * 255);
            frames.Add(f);
        }
        var c = AutoReframe.Centres(frames);
        Assert.True(c[^1] > 0.6);

        var s = Session(Video(5));
        var clip = s.AddToTimeline(s.Project.Media[0].Id)!;
        AutoReframe.Apply(clip, new[] { (0L, 0.5), (S(1), 1.0) }, 1920, 1080, 1080, 1920);
        Assert.Equal(1920.0 / 1080 * (1920.0 / 1080), clip.Scale, 3); // fill / fit
        Assert.Equal(0, Animation.Value(clip, Prop.X, 0), 0);
        Assert.True(Animation.Value(clip, Prop.X, S(1)) < -600); // pans left to show the right side
    }

    [Fact]
    public void Captions_ChunkDropFillersAndSrt()
    {
        var words = new List<Word>
        {
            new("Hello", 0, 0.3), new("um", 0.35, 0.5), new("world.", 0.55, 0.9),
            new("This", 2.0, 2.2), new("is", 2.25, 2.35), new("a", 2.4, 2.45), new("test", 2.5, 2.9),
        };
        var caps = Captions.Chunk(words);
        Assert.Equal(2, caps.Count);
        Assert.Equal("Hello world.", caps[0].Text);
        Assert.Equal("This is a test", caps[1].Text);
        Assert.Equal(2.0, caps[1].Start);
        var fill = Assert.Single(Captions.FillerRanges(words));
        Assert.Equal(0.32, fill.Start, 3);
        var srt = Captions.ToSrt(caps);
        Assert.Contains("00:00:02,000 --> 00:00:02,900", srt);
        Assert.True(srt.StartsWith("1\n00:00:00,000 --> 00:00:00,900\nHello world."));
    }

    [Fact]
    public void Captions_SplitLongRuns()
    {
        var words = Enumerable.Range(0, 20).Select(i => new Word("word" + i, i * 0.3, i * 0.3 + 0.25)).ToList();
        var caps = Captions.Chunk(words, maxChars: 20);
        Assert.True(caps.Count >= 5);
        Assert.All(caps, c => Assert.True(c.Text.Length <= 20));
    }

    [Fact]
    public void RangeCutter_RemovesSilencesAndRipples()
    {
        var s = Session(Video(10));
        var clip = s.AddToTimeline(s.Project.Media[0].Id)!;
        var track = s.Sequence.MainTrack!;
        int n = 0;
        s.Execute("Remove silences", (ed, seq) =>
        {
            n = RangeCutter.RemoveSourceRanges(ed, track, clip, new[] { (S(2), S(3)), (S(6), S(8)), (S(9), S(9.01)) }, S(0.1));
            return n > 0;
        });
        Assert.Equal(2, n);
        Assert.Equal(3, track.Clips.Count);
        Assert.Equal(S(7), track.End);
        Assert.Equal(S(3), track.Clips[1].SourceIn);
        Assert.Equal(S(8), track.Clips[2].SourceIn);
        s.Undo();
        Assert.Single(s.Sequence.MainTrack!.Clips);
    }

    [Fact]
    public void Session_AddCaptions_IsOneUndoStep()
    {
        var s = Session(Video(10));
        s.AddToTimeline(s.Project.Media[0].Id);
        int n = s.AddCaptions(new[] { ("One", S(0), S(1.2)), ("Two", S(1.0), S(2)), ("Three", S(3), S(4)) }, (c, _) => c.Y = 400);
        Assert.Equal(3, n);
        var track = s.Sequence.Tracks.Single(t => t.Clips.Any(c => c.Kind == ClipKind.Text));
        Assert.Equal(3, track.Clips.Count);
        Assert.Equal(S(1.2), track.Clips[1].Start); // overlap trimmed
        Assert.All(track.Clips, c => Assert.Equal(400, c.Y));
        s.Undo();
        Assert.False(s.Sequence.Tracks.Any(t => t.Clips.Any(c => c.Kind == ClipKind.Text)));
    }

    [Fact]
    public void Session_SplitAtTimes_CutsMainTrack()
    {
        var s = Session(Video(10));
        var c = s.AddToTimeline(s.Project.Media[0].Id)!;
        Assert.Equal(3, s.SplitAtTimes(new[] { S(2), S(4), S(6), S(20) }));
        Assert.Equal(4, s.Sequence.MainTrack!.Clips.Count);
        s.Undo();
        Assert.Equal(2, s.SplitAtTimes(new[] { S(1), S(5) }, c.Id));
        Assert.Equal(3, s.Sequence.MainTrack!.Clips.Count);
    }
}

public class CaptionUpgradeTests
{
    [Fact]
    public void Srt_RoundTripsAndStripsTags()
    {
        var srt = "1\r\n00:00:01,500 --> 00:00:03,000\r\n<i>Hello</i> there\r\nsecond line\r\n\r\n2\n00:01:02.25 --> 00:01:04.000\nBye\n";
        var caps = Captions.ParseSrt(srt);
        Assert.Equal(2, caps.Count);
        Assert.Equal("Hello there\nsecond line", caps[0].Text);
        Assert.Equal(1.5, caps[0].Start);
        Assert.Equal(62.25, caps[1].Start, 3);
        var again = Captions.ParseSrt(Captions.ToSrt(caps));
        Assert.Equal(caps[1].End, again[1].End, 3);
    }

    [Fact]
    public void Karaoke_HighlightsEachWordInItsLine()
    {
        var words = new List<Word> { new("Hello", 0, 0.4), new("um", 0.45, 0.6), new("big", 0.7, 0.9), new("world.", 1.0, 1.5), new("Next", 3, 3.4) };
        var k = Captions.Karaoke(words);
        Assert.Equal(4, k.Count);
        Assert.Equal("Hello big world.", k[0].Text);
        Assert.Equal((0, 5), (k[0].HiStart, k[0].HiLength));
        Assert.Equal((6, 3), (k[1].HiStart, k[1].HiLength));
        Assert.Equal((10, 6), (k[2].HiStart, k[2].HiLength));
        Assert.Equal(0.7, k[0].End); // stays lit until the next word starts
        Assert.Equal(1.5, k[2].End);
        Assert.Equal("Next", k[3].Text);
    }
}

public class MatteTests
{
    [Fact]
    public void Tensor_NormalisesAndOrdersRgb()
    {
        var f = new BgraFrame(4, 4);
        f.Fill(0xFF_FF_80_00); // red 255, green 128, blue 0
        var t = MatteRefiner.ToTensor(f, 2, (0.5f, 0.5f, 0.5f), (0.5f, 0.5f, 0.5f));
        Assert.Equal(12, t.Length);
        Assert.Equal(1, t[0], 3);                 // R plane: (1 - .5)/.5
        Assert.Equal((128 / 255.0 - .5) / .5, t[4], 3);
        Assert.Equal(-1, t[8], 3);                // B plane
    }

    [Fact]
    public void Refiner_SoftEdgeTemporalAndShift()
    {
        var mask = new float[16 * 16];
        for (int y = 0; y < 16; y++) for (int x = 0; x < 8; x++) mask[y * 16 + x] = 1;
        var f = new BgraFrame(32, 32); f.Fill(0xFFFFFFFF);
        new MatteRefiner { Temporal = 0 }.Apply(f, (float[])mask.Clone(), 16);
        Assert.Equal(255, f.Data[16 * f.Stride + 2 * 4 + 3]);
        Assert.Equal(0, f.Data[16 * f.Stride + 29 * 4 + 3]);
        Assert.False(f.IsOpaque);

        var r = new MatteRefiner { Temporal = 0.5, Softness = 0 };
        var a = new BgraFrame(16, 16); a.Fill(0xFFFFFFFF);
        r.Apply(a, Enumerable.Repeat(1f, 256).ToArray(), 16);
        var b = new BgraFrame(16, 16); b.Fill(0xFFFFFFFF);
        r.Apply(b, new float[256], 16); // 0.5 blend → still at the threshold → kept
        Assert.Equal(255, b.Data[3]);

        var g = new BgraFrame(16, 16); g.Fill(0xFFFFFFFF);
        new MatteRefiner { Temporal = 0, Softness = 0, Shift = 2 }.Apply(g, (float[])mask.Clone(), 16);
        Assert.Equal(255, g.Data[5 * g.Stride + 9 * 4 + 3]); // grown past the original edge (x = 8)
    }

    [Fact]
    public void Normalize_StretchesRange()
    {
        var m = new[] { 0.2f, 0.4f, 0.6f };
        MatteRefiner.Normalize(m);
        Assert.Equal(new[] { 0f, 0.5f, 1f }, m.Select(v => (float)Math.Round(v, 3)).ToArray());
    }
}

public class FontTests
{
    private static string FontsDir()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !Directory.Exists(Path.Combine(d.FullName, "src", "FlowCut.App", "Fonts"))) d = d.Parent;
        if (d == null) d = new DirectoryInfo(Environment.GetEnvironmentVariable("FLOWCUT_REPO") ?? "."); // runners that build outside the repo
        return Path.Combine(d.FullName, "src", "FlowCut.App", "Fonts");
    }

    [Fact]
    public void BundledFonts_HaveReadableNames()
    {
        var files = Directory.GetFiles(FontsDir(), "*.ttf");
        Assert.True(files.Length >= 90, $"{files.Length} fonts");
        var anton = FlowCut.Core.Text.FontNames.Read(Path.Combine(FontsDir(), "Anton_400Regular.ttf"))!;
        Assert.Equal("Anton", anton.Family);
        var black = FlowCut.Core.Text.FontNames.Read(Path.Combine(FontsDir(), "Montserrat_900Black.ttf"))!;
        Assert.Equal("Montserrat Black", black.Family);
        var families = files.Select(FlowCut.Core.Text.FontNames.Read).ToList();
        Assert.All(families, f => Assert.NotNull(f));
        Assert.True(families.Select(f => f!.Family).Distinct().Count() >= 55);
        Assert.Null(FlowCut.Core.Text.FontNames.Parse(new byte[] { 1, 2, 3 }));
    }
}

public class SoundEffectTests
{
    [Fact]
    public void AllEffects_AreAudibleNormalisedAndDeterministic()
    {
        foreach (var (id, _, _) in FlowCut.Core.Audio.SoundEffects.All)
        {
            var a = FlowCut.Core.Audio.SoundEffects.Generate(id);
            Assert.True(a.Length > 1000, id);
            Assert.InRange(a.Max(Math.Abs), 0.85f, 0.9f);
            Assert.All(a, v => Assert.False(float.IsNaN(v)));
            Assert.Equal(a, FlowCut.Core.Audio.SoundEffects.Generate(id));
        }
        var dir = Path.Combine(Path.GetTempPath(), "fc-sfx-" + Guid.NewGuid().ToString("N"));
        var path = FlowCut.Core.Audio.SoundEffects.Ensure(dir, "pop");
        Assert.Equal(44 + FlowCut.Core.Audio.SoundEffects.Generate("pop").Length * 4, new FileInfo(path).Length);
        Directory.Delete(dir, true);
    }
}

public class AutoCutTests
{
    [Fact]
    public void AutoCut_CutsOnTheBeat_WithMusicUnder()
    {
        var v1 = Video(10, "a.mp4"); var v2 = Video(3, "b.mp4"); var pic = Image(); var song = Song(8);
        var s = Session(v1, v2, pic, song);
        var beats = Enumerable.Range(1, 15).Select(i => i * 0.5).ToList(); // 120 BPM
        int n = s.AutoCut(new[] { v1.Id, v2.Id, pic.Id }, song.Id, beats, 2, TransitionType.CrossDissolve);
        var main = s.Sequence.MainTrack!;
        Assert.Equal(8, n);                                   // 8 s of music, a cut every second
        Assert.Equal(8, main.Clips.Count);
        Assert.All(main.Clips, c => Assert.Equal(S(1), c.Duration));
        Assert.Equal(S(1) * 3, main.Clips[3].Start);           // cuts land on beats
        Assert.True(main.Clips.Select(c => c.MediaId).Distinct().Count() == 3);
        var v1Clips = main.Clips.Where(c => c.MediaId == v1.Id).ToList();
        Assert.True(v1Clips.Select(c => c.SourceIn).Distinct().Count() == v1Clips.Count); // different moments each time
        Assert.Contains(main.Clips, c => c.TransitionIn != null);
        var music = s.Sequence.AudioTracks.SelectMany(t => t.Clips).Single();
        Assert.Equal(song.Id, music.MediaId);
        Assert.Equal(S(8), music.Duration);
        s.Undo();
        Assert.Empty(s.Sequence.MainTrack!.Clips);
    }
}
