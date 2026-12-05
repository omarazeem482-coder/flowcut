using FlowCut.Core.Audio;
using FlowCut.Core.Export;
using FlowCut.Core.Media;
using FlowCut.Core.Model;
using FlowCut.Core.Persistence;
using FlowCut.Core.Rendering;
using FlowCut.Core.Time;
using static FlowCut.Core.Tests.TestUtil;

namespace FlowCut.Core.Tests;

public class AudioMixerTests
{
    [Fact]
    public void Volume_ScalesSamples()
    {
        var m = Song(5);
        var s = Session(m);
        var c = s.AddToTimeline(m.Id, 0)!;
        s.UpdateClip(c.Id, "Volume", x => x.Volume = 0.5);
        var buf = new float[200];
        AudioMixer.Mix(s.Snapshot(), S(1), buf, 100, new ConstAudioSource(0.5f));
        Assert.All(buf, v => Assert.Equal(0.25f, v, 4));
    }

    [Fact]
    public void ClipBoundaries_AreSampleExact()
    {
        var m = Song(5);
        var s = Session(m);
        s.AddToTimeline(m.Id, S(1));
        var buf = new float[200];
        long t0 = S(1) - 10 * AudioMixer.FlicksPerSample;
        AudioMixer.Mix(s.Snapshot(), t0, buf, 100, new ConstAudioSource(0.5f));
        Assert.Equal(0f, buf[19]);   // sample 9, right channel: before the clip
        Assert.Equal(0.5f, buf[20]); // sample 10: first sample of the clip
    }

    [Fact]
    public void FadeIn_RampsLinearly()
    {
        var m = Song(5);
        var s = Session(m);
        var c = s.AddToTimeline(m.Id, 0)!;
        s.UpdateClip(c.Id, "Fade", x => x.FadeIn = S(1));
        Assert.Equal(0.5, AudioMixer.GainAt(s.Sequence.Find(c.Id)!.Value.Clip, S(0.5)), 6);
        Assert.Equal(1.0, AudioMixer.GainAt(s.Sequence.Find(c.Id)!.Value.Clip, S(2)), 6);
    }

    [Fact]
    public void MutedTracks_AndSilentVideo_AreSkipped()
    {
        var m = Song(5); var silent = Video(5, audio: false);
        var s = Session(m, silent);
        s.AddToTimeline(silent.Id);
        var c = s.AddToTimeline(m.Id, 0)!;
        s.UpdateTrack(s.Sequence.Find(c.Id)!.Value.Track.Id, "Mute", t => t.Muted = true);
        Assert.Empty(AudioMixer.AudibleClips(s.Sequence, s.Project.FindMedia));
    }

    [Fact]
    public void Mix_ClipsToUnitRange()
    {
        var m = Song(5);
        var s = Session(m);
        var c = s.AddToTimeline(m.Id, 0)!;
        s.UpdateClip(c.Id, "Volume", x => x.Volume = 4);
        var buf = new float[20];
        AudioMixer.Mix(s.Snapshot(), 0, buf, 10, new ConstAudioSource(0.9f));
        Assert.All(buf, v => Assert.Equal(1f, v));
    }
}

public class ExportTests
{
    private sealed class CountingSink : IFrameSink
    {
        public int Frames; public bool Completed, Aborted; public AudioMixPlan? Plan; public ExportSettings? Settings;
        public void Begin(ExportSettings s, AudioMixPlan audio) { Settings = s; Plan = audio; }
        public void WriteFrame(BgraFrame frame) { Frames++; Assert.Equal(Settings!.Width, frame.Width); }
        public Task CompleteAsync(CancellationToken ct) { Completed = true; return Task.CompletedTask; }
        public void Abort() => Aborted = true;
        public void Dispose() { }
    }

    [Fact]
    public async Task Export_WritesEveryFrameOnce()
    {
        var a = Video(2); var m = Song(1);
        var s = Session(a, m);
        s.AddToTimeline(a.Id);
        s.AddToTimeline(m.Id, 0);
        var settings = new ExportSettings { Width = 32, Height = 18, Rate = FrameRate.Fps30 };
        var sink = new CountingSink();
        await ExportJob.RunAsync(s.Snapshot(), settings, new SolidFrameSource(_ => 0xFFFFFFFF), new CpuCompositor(), sink, null, CancellationToken.None);
        Assert.Equal(60, sink.Frames);
        Assert.True(sink.Completed);
        Assert.Equal(2, sink.Plan!.Entries.Count); // video's own audio + music
    }

    [Fact]
    public async Task Export_Cancel_AbortsSink()
    {
        var a = Video(30);
        var s = Session(a);
        s.AddToTimeline(a.Id);
        var sink = new CountingSink();
        using var cts = new CancellationTokenSource();
        var progress = new Progress<ExportProgress>(_ => { try { cts.Cancel(); } catch (ObjectDisposedException) { } }); // late reports can arrive after the test ends
        cts.CancelAfter(50);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ExportJob.RunAsync(s.Snapshot(), new ExportSettings { Width = 64, Height = 36 }, new SolidFrameSource(_ => 0), new CpuCompositor(), sink, progress, cts.Token));
        Assert.True(sink.Aborted);
        Assert.False(sink.Completed);
    }

    [Fact]
    public void Preset_MatchingAspect_UsesPresetSize()
    {
        var seq = Sequence.CreateDefault(1920, 1080);
        var e = ExportSettings.FromPreset(ExportPresets.Find("yt4k")!, seq, "x.mp4");
        Assert.Equal(3840, e.Width);
        Assert.Null(e.Warning);
    }

    [Fact]
    public void Preset_DifferentAspect_KeepsCanvasShapeAndWarns()
    {
        var seq = Sequence.CreateDefault(1920, 1080);
        var e = ExportSettings.FromPreset(ExportPresets.Find("tiktok")!, seq, "x.mp4");
        Assert.Equal(1920, e.Width);
        Assert.Equal(1080, e.Height);
        Assert.NotNull(e.Warning);
    }
}

public class PersistenceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "flowcut-tests-" + Guid.NewGuid().ToString("N"));
    public PersistenceTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private static Project Sample()
    {
        var a = Video(10); var b = Video(4);
        var s = Session(a, b);
        s.AddToTimeline(a.Id);
        var cb = s.AddToTimeline(b.Id)!;
        s.SetTransition(cb.Id, new Transition { Type = TransitionType.Wipe, Direction = TransitionDirection.Up, Duration = S(1) });
        s.UpdateClip(cb.Id, "Blend", c => { c.Blend = BlendMode.Screen; c.Opacity = 0.7; });
        s.SetFrameRate(FrameRate.Fps2997);
        s.Project.Name = "Trip";
        return s.Project;
    }

    [Fact]
    public void RoundTrip_PreservesEverything()
    {
        var p = Sample();
        var json = ProjectSerializer.Serialize(p);
        Assert.Contains("\"formatVersion\": 1", json);
        Assert.Contains("\"wipe\"", json);
        var q = ProjectSerializer.Deserialize(json);
        Assert.Equal(ProjectSerializer.Serialize(p), ProjectSerializer.Serialize(q));
        Assert.Equal(FrameRate.Fps2997, q.Sequence.Rate);
        var clip = q.Sequence.MainTrack!.Clips[1];
        Assert.Equal(BlendMode.Screen, clip.Blend);
        Assert.Equal(TransitionDirection.Up, clip.TransitionIn!.Direction);
    }

    [Fact]
    public void NewerFormat_IsRejectedWithClearMessage()
    {
        var json = ProjectSerializer.Serialize(Sample()).Replace("\"formatVersion\": 1", "\"formatVersion\": 99");
        var ex = Assert.Throws<UnsupportedProjectVersionException>(() => ProjectSerializer.Deserialize(json));
        Assert.Equal(99, ex.Version);
    }

    [Fact]
    public void Load_DropsClipsWhoseMediaIsGone()
    {
        var p = Sample();
        p.Media.RemoveAt(1);
        var q = ProjectSerializer.Deserialize(ProjectSerializer.Serialize(p));
        Assert.Single(q.Sequence.MainTrack!.Clips);
    }

    [Fact]
    public void NotAProject_Throws()
    {
        Assert.Throws<InvalidDataException>(() => ProjectSerializer.Deserialize("{\"hello\":1}"));
    }

    [Fact]
    public async Task Save_IsAtomic_AndOverwrites()
    {
        var path = Path.Combine(_dir, "trip.flow");
        var p = Sample();
        await ProjectSerializer.SaveAsync(p, path);
        p.Name = "Trip v2";
        await ProjectSerializer.SaveAsync(p, path);
        Assert.False(File.Exists(path + ".tmp"));
        Assert.Equal("Trip v2", (await ProjectSerializer.LoadAsync(path)).Name);
    }

    [Fact]
    public void CrashRecovery_DetectsCrashAndOffersNewerAutosave()
    {
        var rm = new RecoveryManager(_dir);
        Assert.False(rm.BeginSession());
        var p = Sample();
        var path = Path.Combine(_dir, "trip.flow");
        File.WriteAllText(path, ProjectSerializer.Serialize(p));
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-5));
        rm.WriteAutosave(p, path);
        // Simulate a crash: no EndSession, then a new start-up.
        var rm2 = new RecoveryManager(_dir);
        Assert.True(rm2.BeginSession());
        var c = Assert.Single(rm2.FindRecoverable());
        Assert.Equal("Trip", c.ProjectName);
        Assert.Equal(p.Id, rm2.Recover(c).Id);
        rm2.EndSession();
        Assert.False(new RecoveryManager(_dir).BeginSession());
    }

    [Fact]
    public void Autosave_OlderThanProjectFile_IsNotOffered()
    {
        var rm = new RecoveryManager(_dir);
        var p = Sample();
        var path = Path.Combine(_dir, "trip.flow");
        rm.WriteAutosave(p, path);
        File.WriteAllText(path, ProjectSerializer.Serialize(p));
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(5));
        Assert.Empty(rm.FindRecoverable());
        rm.Discard(p.Id);
        Assert.False(File.Exists(rm.AutosavePathFor(p.Id)));
    }
}
