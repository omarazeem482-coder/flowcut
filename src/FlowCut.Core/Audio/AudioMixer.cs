using System.Buffers;
using FlowCut.Core.Editing;
using FlowCut.Core.Media;
using FlowCut.Core.Model;
using FlowCut.Core.Time;

namespace FlowCut.Core.Audio;

/// <summary>
/// Mixes every audible clip into interleaved float stereo for preview playback.
/// The export path builds the same gains and fades into an FFmpeg filter graph
/// (see <see cref="Export.AudioMixPlan"/>), so preview and export sound alike.
/// </summary>
public static class AudioMixer
{
    public const int SampleRate = 48000;
    public const int Channels = 2;
    public static long FlicksPerSample => Flicks.PerSample(SampleRate);

    /// <summary>Clips that contribute sound: audio clips, plus video clips whose media has audio.</summary>
    public static IEnumerable<(Track Track, Clip Clip, MediaAsset Media)> AudibleClips(Sequence seq, Func<Guid, MediaAsset?> media)
    {
        foreach (var t in seq.Tracks)
        {
            if (t.Muted) continue;
            foreach (var c in t.Clips)
            {
                if (c.IsGenerated) continue;
                var m = media(c.MediaId);
                if (m == null || !m.HasAudio || (c.Volume <= 0 && !Animation.IsAnimated(c, Prop.Volume)) || c.Speed <= 0) continue;
                yield return (t, c, m);
            }
        }
    }

    /// <summary>Linear gain for a clip at local time <paramref name="lt"/> (volume × fades).</summary>
    public static double GainAt(Clip c, long lt)
    {
        double g = Animation.Value(c, Prop.Volume, Math.Clamp(lt, 0, c.Duration));
        if (c.FadeIn > 0 && lt < c.FadeIn) g *= Math.Max(0, lt) / (double)c.FadeIn;
        long rem = c.Duration - lt;
        if (c.FadeOut > 0 && rem < c.FadeOut) g *= Math.Max(0, rem) / (double)c.FadeOut;
        return g;
    }

    /// <summary>Mixes <paramref name="frames"/> stereo frames starting at timeline time <paramref name="t0"/>.</summary>
    public static void Mix(RenderSnapshot snap, long t0, Span<float> output, int frames, IAudioSource source)
    {
        output[..(frames * Channels)].Clear();
        long ps = FlicksPerSample;
        long t1 = t0 + frames * ps;
        float[] tmp = ArrayPool<float>.Shared.Rent(frames * Channels);
        try
        {
            foreach (var (_, c, m) in AudibleClips(snap.Sequence, snap.FindMedia))
            {
                if (c.End <= t0 || c.Start >= t1) continue;
                // Preview limitation: reversed and speed-ramped clips are silent (export handles reverse).
                if (c.Reverse || Animation.IsAnimated(c, Prop.Speed)) continue;
                int k0 = (int)Math.Max(0, CeilDiv(c.Start - t0, ps));
                int k1 = (int)Math.Min(frames, CeilDiv(c.End - t0, ps));
                int n = k1 - k0;
                if (n <= 0) continue;
                long tStart = t0 + k0 * ps;
                var buf = tmp.AsSpan(0, n * Channels);
                buf.Clear();
                int got;
                if (Math.Abs(c.Speed - 1) < 1e-6) got = source.Read(m, c.Id, c.SourceTimeAt(tStart), buf, n);
                else
                {
                    // Constant speed change: read speed×n samples and resample (tape-style; export keeps pitch).
                    int need = (int)Math.Ceiling(n * c.Speed) + 2;
                    var raw = ArrayPool<float>.Shared.Rent(need * Channels);
                    try
                    {
                        int rg = source.Read(m, c.Id, c.SourceTimeAt(tStart), raw.AsSpan(0, need * Channels), need);
                        for (int k = 0; k < n; k++)
                        {
                            double pos = k * c.Speed; int i0 = (int)pos; double f = pos - i0;
                            int a = Math.Min(i0, Math.Max(0, rg - 1)), b = Math.Min(i0 + 1, Math.Max(0, rg - 1));
                            buf[k * 2] = (float)(raw[a * 2] * (1 - f) + raw[b * 2] * f);
                            buf[k * 2 + 1] = (float)(raw[a * 2 + 1] * (1 - f) + raw[b * 2 + 1] * f);
                        }
                        got = n;
                    }
                    finally { ArrayPool<float>.Shared.Return(raw); }
                }
                for (int k = 0; k < got; k++)
                {
                    float g = (float)GainAt(c, tStart + k * ps - c.Start);
                    int o = (k0 + k) * Channels, i = k * Channels;
                    output[o] += buf[i] * g;
                    output[o + 1] += buf[i + 1] * g;
                }
            }
        }
        finally { ArrayPool<float>.Shared.Return(tmp); }
        // Phase 1 uses a hard clip; Phase 2 adds a look-ahead limiter on the master bus.
        for (int i = 0; i < frames * Channels; i++) output[i] = Math.Clamp(output[i], -1f, 1f);
    }

    private static long CeilDiv(long a, long b) => a >= 0 ? (a + b - 1) / b : -((-a) / b);
}
