using FlowCut.Core.Time;

namespace FlowCut.Core.Tests;

public class TimeTests
{
    [Theory]
    [InlineData(24000, 1001)]
    [InlineData(24, 1)]
    [InlineData(25, 1)]
    [InlineData(30000, 1001)]
    [InlineData(30, 1)]
    [InlineData(50, 1)]
    [InlineData(60000, 1001)]
    [InlineData(60, 1)]
    public void FrameTimes_RoundTrip_Exactly(int num, int den)
    {
        var r = new FrameRate(num, den);
        // One frame is an exact whole number of flicks for every standard rate.
        Assert.Equal(0, Flicks.PerSecond * (long)den % num);
        foreach (long f in new long[] { 0, 1, 2, 29, 1799, 107_892, 10_000_000 })
        {
            long t = r.FrameToTime(f);
            Assert.Equal(f, r.TimeToFrame(t));
            Assert.Equal(f, r.TimeToFrame(t + r.FrameDuration - 1));
            Assert.Equal(r.FrameDuration * f, t);
        }
    }

    [Fact]
    public void NoDrift_After24Hours_At2997()
    {
        var r = FrameRate.Fps2997;
        long frames = (long)Math.Round(24 * 3600 * r.Value);
        Assert.Equal(frames, r.TimeToFrame(r.FrameToTime(frames)));
    }

    [Fact]
    public void Snap_RoundsToNearestFrame()
    {
        var r = FrameRate.Fps30;
        long f = r.FrameDuration;
        Assert.Equal(f * 3, r.Snap(f * 3 + f / 3));
        Assert.Equal(f * 4, r.Snap(f * 3 + f * 2 / 3));
        Assert.Equal(0, r.Snap(-1));
    }

    [Fact]
    public void TimeToFrame_FloorsNegativeTimes()
    {
        Assert.Equal(-1, FrameRate.Fps30.TimeToFrame(-1));
    }

    [Fact]
    public void FrameCount_CoversPartialLastFrame()
    {
        var r = FrameRate.Fps30;
        Assert.Equal(30, r.FrameCount(Flicks.PerSecond));
        Assert.Equal(31, r.FrameCount(Flicks.PerSecond + 1));
        Assert.Equal(0, r.FrameCount(0));
    }

    [Theory]
    [InlineData(44100)]
    [InlineData(48000)]
    [InlineData(96000)]
    public void AudioSamples_AreExactFlicks(int rate)
    {
        Assert.Equal(0, Flicks.PerSecond % rate);
        Assert.Equal(rate, Flicks.TimeToSample(Flicks.PerSecond, rate));
        Assert.Equal(Flicks.PerSecond, Flicks.SampleToTime(rate, rate));
    }

    [Fact]
    public void FromDouble_RecognisesNtsc()
    {
        Assert.Equal(FrameRate.Fps2997, FrameRate.FromDouble(29.97002997));
        Assert.Equal(FrameRate.Fps23976, FrameRate.FromDouble(23.976));
        Assert.Equal(new FrameRate(12500, 1000), FrameRate.FromDouble(12.5));
    }

    [Fact]
    public void Timecode_Formats()
    {
        var r = FrameRate.Fps30;
        Assert.Equal("00:01:02:15", Timecode.Format(r.FrameToTime(62 * 30 + 15), r));
    }
}
