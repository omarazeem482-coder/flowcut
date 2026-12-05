using FlowCut.Core.Audio;
using FlowCut.Core.Editing;
using FlowCut.Core.Export;
using FlowCut.Core.Media;
using FlowCut.Core.Model;
using FlowCut.Core.Time;
using Xunit;
using static FlowCut.Core.Tests.TestUtil;

namespace FlowCut.Core.Tests;

/// <summary>Audio source whose sample value is its own position (in units of 1e-6 samples), so tests can see where sound came from.</summary>
internal sealed class PositionAudioSource : IAudioSource
{
    public int Reads, Seeks;
    public List<string> Log = new();
    private readonly Dictionary<Guid, long> _next = new();
    public int Read(MediaAsset media, Guid key, long sourceTime, Span<float> dest, int frames)
    {
        Reads++;
        long s = Flicks.TimeToSample(sourceTime, AudioMixer.SampleRate);
        if (!_next.TryGetValue(key, out var n) || n != s) { Seeks++; Log.Add($"seek to {s} (next {n}, frames {frames})"); }
        long total = Flicks.TimeToSample(media.Duration, AudioMixer.SampleRate);
        int got = (int)Math.Clamp(total - s, 0, frames);
        for (int k = 0; k < got; k++) dest[k * 2] = dest[k * 2 + 1] = (s + k) * 1e-6f;
        dest[(got * 2)..(frames * 2)].Clear();
        _next[key] = s + got;
        return got;
    }
    public void Dispose() { }
}

public class RampAudioTests
{
    private static double PosAt(float v) => v / 1e-6;

    [Fact]
    public void Reverse_PlaysSourceBackwards()
    {
        var s = Session(Video(10));
        var c = s.AddToTimeline(s.Project.Media[0].Id)!;
        s.SetReverse(c.Id, true);
        c = s.Sequence.Find(c.Id)!.Value.Clip;
        var src = new PositionAudioSource();
        var buf = new float[960 * 2];
        int seeks = 0;
        for (int block = 0; block < 100; block++) // 2 s of playback in 20 ms blocks
        {
            long t = c.Start + block * 960 * AudioMixer.FlicksPerSample;
            Assert.Equal(960, AudioMixer.ReadClip(c, s.Project.Media[0], src, t, buf, 960));
            double expect = Math.Min(Flicks.ToSeconds(c.SourceTimeAt(t)) * 48000, 10 * 48000 - 1);
            Assert.InRange(PosAt(buf[0]), expect - 2, expect + 2);
            Assert.True(buf[40] < buf[0]); // going backwards
            seeks = src.Seeks;
        }
        Assert.InRange(seeks, 1, 4); // one decoder restart per second, not per block
    }

    [Fact]
    public void Ramp_FollowsTheCurveAndReadsSequentially()
    {
        var s = Session(Video(20));
        var c = s.AddToTimeline(s.Project.Media[0].Id)!;
        s.SetSpeedRamp(c.Id, "Montage");
        c = s.Sequence.Find(c.Id)!.Value.Clip;
        Assert.True(Animation.IsAnimated(c, Prop.Speed));
        var src = new PositionAudioSource();
        var buf = new float[1024 * 2];
        double prev = -1;
        for (long t = c.Start; t + 1024 * AudioMixer.FlicksPerSample < c.End; t += 1024 * AudioMixer.FlicksPerSample)
        {
            AudioMixer.ReadClip(c, s.Project.Media[0], src, t, buf, 1024);
            double expect = Flicks.ToSeconds(c.SourceTimeAt(t)) * 48000;
            if (expect >= 20 * 48000 - 2) break; // past the end of the media: silence
            Assert.InRange(PosAt(buf[0]), expect - 3, expect + 3);
            Assert.True(PosAt(buf[0]) >= prev);
            prev = PosAt(buf[0]);
        }
        Assert.True(src.Seeks == 1, string.Join("; ", src.Log));
    }

    [Fact]
    public void Export_BakesRampedClips()
    {
        var s = Session(Video(10));
        var c = s.AddToTimeline(s.Project.Media[0].Id)!;
        s.SetSpeedRamp(c.Id, "Hero");
        var snap = s.Snapshot();
        Assert.Empty(AudioMixPlan.Build(snap).Entries);
        var path = Path.Combine(Path.GetTempPath(), "ramp-test-" + Guid.NewGuid().ToString("N") + ".wav");
        try
        {
            var plan = AudioMixPlan.Build(snap, (cl, m) => { AudioMixer.RenderClipToWav(cl, m, new PositionAudioSource(), path); return path; });
            var e = Assert.Single(plan.Entries);
            Assert.Equal(path, e.Path);
            Assert.Equal(1, e.Speed);
            Assert.Equal(0, e.SourceIn);
            var clip = s.Sequence.MainTrack!.Clips[0];
            long frames = clip.Duration / AudioMixer.FlicksPerSample;
            Assert.Equal(44 + frames * 8, new FileInfo(path).Length);
        }
        finally { File.Delete(path); }
    }
}
