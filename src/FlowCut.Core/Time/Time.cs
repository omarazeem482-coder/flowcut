namespace FlowCut.Core.Time;

/// <summary>
/// Timeline time unit. One flick is 1/705,600,000 of a second. Every common video
/// frame rate (23.976, 24, 25, 29.97, 30, 48, 50, 59.94, 60, 120) and audio rate
/// (44.1k, 48k, 96k) divides it evenly, so frame and sample positions are exact integers.
/// </summary>
public static class Flicks
{
    public const long PerSecond = 705_600_000;

    public static long FromSeconds(double seconds) => (long)Math.Round(seconds * PerSecond);
    public static double ToSeconds(long flicks) => flicks / (double)PerSecond;
    public static long FromMilliseconds(double ms) => FromSeconds(ms / 1000.0);

    /// <summary>Flicks per audio sample at the given sample rate (exact for 44.1k/48k/96k).</summary>
    public static long PerSample(int sampleRate) => PerSecond / sampleRate;

    public static long SampleToTime(long sample, int sampleRate) => (long)((Int128)sample * PerSecond / sampleRate);

    /// <summary>Floor division so negative times map to the earlier sample.</summary>
    public static long TimeToSample(long t, int sampleRate)
    {
        Int128 n = (Int128)t * sampleRate;
        Int128 q = n / PerSecond;
        if (n < 0 && q * PerSecond != n) q -= 1;
        return (long)q;
    }
}

/// <summary>A rational frame rate such as 30000/1001 (29.97).</summary>
public readonly record struct FrameRate(int Numerator, int Denominator)
{
    public static readonly FrameRate Fps23976 = new(24000, 1001);
    public static readonly FrameRate Fps24 = new(24, 1);
    public static readonly FrameRate Fps25 = new(25, 1);
    public static readonly FrameRate Fps2997 = new(30000, 1001);
    public static readonly FrameRate Fps30 = new(30, 1);
    public static readonly FrameRate Fps50 = new(50, 1);
    public static readonly FrameRate Fps5994 = new(60000, 1001);
    public static readonly FrameRate Fps60 = new(60, 1);

    public static IReadOnlyList<FrameRate> Standard { get; } = new[] { Fps23976, Fps24, Fps25, Fps2997, Fps30, Fps50, Fps5994, Fps60 };

    public double Value => (double)Numerator / Denominator;

    /// <summary>Exact time of the start of frame <paramref name="frame"/>.</summary>
    public long FrameToTime(long frame) => (long)((Int128)frame * Flicks.PerSecond * Denominator / Numerator);

    /// <summary>Index of the frame that is showing at time <paramref name="t"/> (floor).</summary>
    public long TimeToFrame(long t)
    {
        Int128 n = (Int128)t * Numerator;
        Int128 d = (Int128)Flicks.PerSecond * Denominator;
        Int128 q = n / d;
        if (n < 0 && q * d != n) q -= 1;
        return (long)q;
    }

    /// <summary>Rounds a time to the nearest frame boundary.</summary>
    public long Snap(long t)
    {
        long f = TimeToFrame(t);
        long a = FrameToTime(f), b = FrameToTime(f + 1);
        return (t - a) <= (b - t) ? a : b;
    }

    /// <summary>Duration of one frame, rounded down to whole flicks (exact for standard rates).</summary>
    public long FrameDuration => FrameToTime(1);

    public long FrameCount(long duration) => duration <= 0 ? 0 : TimeToFrame(duration - 1) + 1;

    /// <summary>Maps a measured rate (e.g. 29.97002997) to the nearest standard rate when close.</summary>
    public static FrameRate FromDouble(double fps)
    {
        if (fps <= 0 || double.IsNaN(fps)) return Fps30;
        foreach (var r in Standard)
            if (Math.Abs(r.Value - fps) < 0.01) return r;
        return new FrameRate((int)Math.Round(fps * 1000), 1000);
    }

    public override string ToString() => Denominator == 1 ? Numerator.ToString() : Value.ToString("0.###");
}

/// <summary>Half-open interval [Start, Start + Duration).</summary>
public readonly record struct TimeRange(long Start, long Duration)
{
    public long End => Start + Duration;
    public bool Contains(long t) => t >= Start && t < End;
    public bool Overlaps(TimeRange o) => Start < o.End && o.Start < End;
}

public static class Timecode
{
    /// <summary>Non-drop-frame HH:MM:SS:FF.</summary>
    public static string Format(long t, FrameRate rate)
    {
        if (t < 0) t = 0;
        long frame = rate.TimeToFrame(t);
        int nominal = (int)Math.Round(rate.Value);
        long ff = frame % nominal;
        long totalSeconds = frame / nominal;
        return $"{totalSeconds / 3600:00}:{totalSeconds / 60 % 60:00}:{totalSeconds % 60:00}:{ff:00}";
    }

    public static string Short(long t)
    {
        var s = Math.Max(0, Flicks.ToSeconds(t));
        var ts = TimeSpan.FromSeconds(s);
        return ts.TotalHours >= 1 ? ts.ToString(@"h\:mm\:ss") : ts.ToString(@"m\:ss");
    }
}
