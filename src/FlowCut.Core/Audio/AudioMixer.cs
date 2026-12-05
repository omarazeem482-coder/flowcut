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
        bool solo = seq.Tracks.Any(tr => tr.Solo);
        foreach (var t in seq.Tracks)
        {
            if (t.Muted || (solo && !t.Solo)) continue;
            foreach (var c in t.Clips)
            {
                if (c.IsGenerated) continue;
                var m = media(c.MediaId);
                if (m == null || !m.HasAudio || (c.Volume <= 0 && !Animation.IsDynamic(c, Prop.Volume)) || c.Speed <= 0) continue;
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
                int k0 = (int)Math.Max(0, CeilDiv(c.Start - t0, ps));
                int k1 = (int)Math.Min(frames, CeilDiv(c.End - t0, ps));
                int n = k1 - k0;
                if (n <= 0) continue;
                long tStart = t0 + k0 * ps;
                var buf = tmp.AsSpan(0, n * Channels);
                int got = ReadClip(c, m, source, tStart, buf, n);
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

    /// <summary>
    /// Reads <paramref name="n"/> stereo frames of a clip's sound as heard on the timeline from <paramref name="tStart"/>,
    /// with speed, speed ramps and reverse applied (tape-style: pitch follows speed). Returns frames written.
    /// </summary>
    public static int ReadClip(Clip c, MediaAsset m, IAudioSource source, long tStart, Span<float> buf, int n)
    {
        buf[..(n * Channels)].Clear();
        if (!c.Reverse && !Animation.IsAnimated(c, Prop.Speed))
        {
            if (Math.Abs(c.Speed - 1) < 1e-6) return source.Read(m, c.Id, c.SourceTimeAt(tStart), buf, n);
            // Constant speed: read speed×n samples and resample.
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
                return n;
            }
            finally { ArrayPool<float>.Shared.Return(raw); }
        }
        return VariableRate.For(source).Read(c, m, source, tStart, buf, n);
    }

    /// <summary>
    /// Sound for clips whose source position isn't a straight line in time (speed ramps, reverse).
    /// Keeps a decoded window of source audio per clip so the decoder reads forwards in big steps,
    /// then samples it at the exact source position of every output sample.
    /// </summary>
    private sealed class VariableRate
    {
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IAudioSource, VariableRate> All = new();
        public static VariableRate For(IAudioSource s) => All.GetValue(s, _ => new VariableRate());

        private sealed class Window { public long Start; public float[] Buf = Array.Empty<float>(); public int Len; public long Used; }
        private readonly Dictionary<Guid, Window> _w = new();
        private long _tick;
        private const int Step = 32;

        public int Read(Clip c, MediaAsset m, IAudioSource source, long tStart, Span<float> buf, int n)
        {
            long ps = FlicksPerSample;
            // Source sample position of each output sample (exact every Step samples, linear in between).
            var pos = ArrayPool<double>.Shared.Rent(n + 1);
            try
            {
                long last = c.Start + c.Duration - 1;
                for (int k = 0; k <= n; k += Step) pos[k] = Flicks.ToSeconds(c.SourceTimeAt(Math.Min(last, tStart + k * ps))) * SampleRate;
                pos[n] = Flicks.ToSeconds(c.SourceTimeAt(Math.Min(last, tStart + n * ps))) * SampleRate;
                for (int k = 0; k < n; k++)
                {
                    if (k % Step == 0) continue;
                    int a = k - k % Step, b = Math.Min(n, a + Step);
                    pos[k] = pos[a] + (pos[b] - pos[a]) * (k - a) / (b - a);
                }
                double lo = double.MaxValue, hi = double.MinValue;
                for (int k = 0; k <= n; k++) { lo = Math.Min(lo, pos[k]); hi = Math.Max(hi, pos[k]); }
                long need0 = Math.Max(0, (long)Math.Floor(lo)), need1 = (long)Math.Ceiling(hi) + 2;
                if (m.Duration > 0)
                {
                    long total = Flicks.TimeToSample(m.Duration, SampleRate);
                    if (need0 >= total) return n; // past the end of the source: silence
                    need1 = Math.Min(need1, total);
                }
                var w = Ensure(c, m, source, need0, need1);
                for (int k = 0; k < n; k++)
                {
                    double p = pos[k] - w.Start;
                    int i0 = (int)Math.Floor(p); double f = p - i0;
                    if (i0 < 0 || i0 >= w.Len) continue;
                    int i1 = Math.Min(i0 + 1, w.Len - 1);
                    buf[k * 2] = (float)(w.Buf[i0 * 2] * (1 - f) + w.Buf[i1 * 2] * f);
                    buf[k * 2 + 1] = (float)(w.Buf[i0 * 2 + 1] * (1 - f) + w.Buf[i1 * 2 + 1] * f);
                }
                return n;
            }
            finally { ArrayPool<double>.Shared.Return(pos); }
        }

        private Window Ensure(Clip c, MediaAsset m, IAudioSource source, long lo, long hi)
        {
            lock (_w)
            {
                _tick++;
                if (!_w.TryGetValue(c.Id, out var w)) _w[c.Id] = w = new Window();
                w.Used = _tick;
                // Forget windows of clips that haven't played for a while.
                if (_tick % 256 == 0)
                    foreach (var k in _w.Where(kv => _tick - kv.Value.Used > 512).Select(kv => kv.Key).ToList()) _w.Remove(k);

                long end = w.Start + w.Len;
                if (w.Len > 0 && lo >= w.Start && hi <= end) return w;
                if (w.Len > 0 && lo >= w.Start && lo <= end && !c.Reverse)
                {
                    // Continue forwards: drop what's behind, append the next chunk (sequential read, no seek).
                    int drop = (int)(lo - w.Start);
                    Array.Copy(w.Buf, drop * 2, w.Buf, 0, (w.Len - drop) * 2);
                    w.Start = lo; w.Len -= drop;
                    int more = (int)Math.Max(hi - end, SampleRate / 2);
                    Grow(w, w.Len + more);
                    w.Len += source.Read(m, c.Id, Flicks.SampleToTime(end, SampleRate), w.Buf.AsSpan(w.Len * 2, more * 2), more);
                    return w;
                }
                // Fresh window: reversed clips read one second behind the position; others read ahead.
                long start = c.Reverse ? Math.Max(0, Math.Min(lo, hi - SampleRate)) : lo;
                int len = (int)Math.Max(hi - start, c.Reverse ? 0 : SampleRate / 2);
                Grow(w, len);
                w.Start = start;
                w.Len = source.Read(m, c.Id, Flicks.SampleToTime(start, SampleRate), w.Buf.AsSpan(0, len * 2), len);
                return w;
            }
        }

        private static void Grow(Window w, int frames)
        {
            if (w.Buf.Length >= frames * 2) return;
            var nb = new float[Math.Max(frames * 2, w.Buf.Length * 2)];
            Array.Copy(w.Buf, nb, w.Len * 2);
            w.Buf = nb;
        }
    }

    /// <summary>Writes a clip's timeline-rate sound (speed, ramps and reverse applied; no gain) to a 48 kHz float WAV.</summary>
    public static void RenderClipToWav(Clip c, MediaAsset m, IAudioSource source, string path, CancellationToken ct = default)
    {
        long ps = FlicksPerSample;
        long frames = c.Duration / ps;
        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs);
        long dataBytes = frames * Channels * 4;
        bw.Write("RIFF"u8); bw.Write((uint)Math.Min(uint.MaxValue, 36 + dataBytes)); bw.Write("WAVE"u8);
        bw.Write("fmt "u8); bw.Write(16); bw.Write((short)3); bw.Write((short)Channels); bw.Write(SampleRate);
        bw.Write(SampleRate * Channels * 4); bw.Write((short)(Channels * 4)); bw.Write((short)32);
        bw.Write("data"u8); bw.Write((uint)Math.Min(uint.MaxValue, dataBytes));
        var buf = new float[4800 * Channels];
        for (long f = 0; f < frames; f += 4800)
        {
            ct.ThrowIfCancellationRequested();
            int n = (int)Math.Min(4800, frames - f);
            ReadClip(c, m, source, c.Start + f * ps, buf, n);
            for (int i = 0; i < n * Channels; i++) bw.Write(buf[i]);
        }
    }

    private static long CeilDiv(long a, long b) => a >= 0 ? (a + b - 1) / b : -((-a) / b);
}
