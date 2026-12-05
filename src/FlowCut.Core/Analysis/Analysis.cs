using FlowCut.Core.Editing;
using FlowCut.Core.Model;
using FlowCut.Core.Rendering;
using FlowCut.Core.Time;

namespace FlowCut.Core.Analysis;

/// <summary>Loudness envelope helpers. Envelopes are RMS values at a fixed hop (e.g. 100 per second).</summary>
public static class Envelope
{
    /// <summary>RMS of mono (or interleaved stereo, averaged) samples in windows of <paramref name="hop"/> frames.</summary>
    public static float[] Rms(ReadOnlySpan<float> interleaved, int channels, int hop)
    {
        int frames = interleaved.Length / channels;
        var env = new float[(frames + hop - 1) / hop];
        for (int w = 0; w < env.Length; w++)
        {
            double sum = 0; int n = 0;
            for (int f = w * hop; f < Math.Min(frames, (w + 1) * hop); f++)
            {
                double s = 0;
                for (int c = 0; c < channels; c++) s += interleaved[f * channels + c];
                s /= channels; sum += s * s; n++;
            }
            env[w] = n == 0 ? 0 : (float)Math.Sqrt(sum / n);
        }
        return env;
    }

    public static double ToDb(double rms) => 20 * Math.Log10(Math.Max(1e-9, rms));
}

/// <summary>Finds beats in music: spectral-flux-like onset strength on the envelope, then tempo-aware peak picking.</summary>
public static class BeatDetector
{
    /// <param name="env">Loudness envelope.</param>
    /// <param name="rate">Envelope values per second.</param>
    /// <returns>Beat times in seconds and the estimated tempo.</returns>
    public static (List<double> Beats, double Bpm) Detect(float[] env, double rate)
    {
        if (env.Length < 4) return (new(), 0);
        // Onset strength: positive change in log-loudness.
        var onset = new double[env.Length];
        for (int i = 1; i < env.Length; i++)
            onset[i] = Math.Max(0, Envelope.ToDb(env[i]) - Envelope.ToDb(env[i - 1]));
        // Tempo via autocorrelation between 60 and 180 BPM.
        double bestScore = 0, bestLag = rate / 2;
        for (int bpm = 60; bpm <= 180; bpm++)
        {
            double lag = rate * 60.0 / bpm;
            double score = 0;
            for (int i = 0; i + lag < onset.Length; i++) score += onset[i] * Interp(onset, i + lag);
            score *= 1 + 0.15 * Math.Exp(-Math.Pow((bpm - 120) / 40.0, 2)); // gentle prior towards common tempos
            if (score > bestScore) { bestScore = score; bestLag = lag; }
        }
        // Peaks: local maxima above an adaptive threshold, at least 70% of a beat apart.
        var beats = new List<double>();
        int win = (int)Math.Max(1, rate * 0.5);
        double minGap = bestLag * 0.7;
        double lastPeak = double.NegativeInfinity;
        for (int i = 1; i < onset.Length - 1; i++)
        {
            if (onset[i] <= onset[i - 1] || onset[i] < onset[i + 1]) continue;
            double mean = 0; int n = 0;
            for (int j = Math.Max(0, i - win); j < Math.Min(onset.Length, i + win); j++) { mean += onset[j]; n++; }
            mean /= Math.Max(1, n);
            if (onset[i] < Math.Max(1.5, mean * 1.5)) continue;
            if (i - lastPeak < minGap) continue;
            beats.Add(i / rate);
            lastPeak = i;
        }
        return (beats, 60 * rate / bestLag);
    }

    private static double Interp(double[] a, double x)
    {
        int i = (int)x; double f = x - i;
        return i + 1 < a.Length ? a[i] * (1 - f) + a[i + 1] * f : 0;
    }
}

/// <summary>Lowers music under speech: produces volume keyframes for the music clip.</summary>
public static class AutoDucking
{
    /// <param name="voiceEnv">Speech loudness envelope over timeline time (starting at <paramref name="startTime"/>).</param>
    /// <returns>(timeline time, gain) points; gain is 1 normally and <paramref name="duckGain"/> under speech.</returns>
    public static List<(long Time, double Gain)> Keyframes(float[] voiceEnv, double rate, long startTime,
        double thresholdDb = -35, double duckGain = 0.25, double attack = 0.15, double release = 0.5, double hold = 0.3)
    {
        // Speech regions with hold, merged when gaps are short.
        var active = new bool[voiceEnv.Length];
        int holdN = (int)(hold * rate);
        for (int i = 0; i < voiceEnv.Length; i++)
            if (Envelope.ToDb(voiceEnv[i]) > thresholdDb)
                for (int j = Math.Max(0, i - holdN); j <= Math.Min(voiceEnv.Length - 1, i + holdN); j++) active[j] = true;
        var keys = new List<(long, double)> { (startTime, 1) };
        long T(double sec) => startTime + Flicks.FromSeconds(sec);
        for (int i = 0; i < active.Length; i++)
        {
            if (!active[i] || (i > 0 && active[i - 1])) continue;
            int j = i;
            while (j < active.Length && active[j]) j++;
            double s = i / rate, e = j / rate;
            keys.Add((T(Math.Max(0, s - attack)), 1));
            keys.Add((T(s), duckGain));
            keys.Add((T(e), duckGain));
            keys.Add((T(e + release), 1));
            i = j;
        }
        // Remove points that would go backwards in time after overlapping attack/release.
        var clean = new List<(long, double)>();
        foreach (var k in keys.OrderBy(k => k.Item1))
            if (clean.Count == 0 || k.Item1 > clean[^1].Item1) clean.Add(k);
        return clean;
    }

    /// <summary>Applies the keyframes to a clip's volume (times converted to clip-local).</summary>
    public static void Apply(Clip music, IEnumerable<(long Time, double Gain)> keys)
    {
        music.Keyframes.Remove(Prop.Volume);
        foreach (var (t, g) in keys)
        {
            long lt = t - music.Start;
            if (lt < 0 || lt > music.Duration) continue;
            Animation.SetKey(music, Prop.Volume, lt, g * music.Volume, 0).Easing = EasingKind.EaseInOut;
        }
    }
}

/// <summary>Finds the time offset between two recordings of the same event (multicam sync).</summary>
public static class AudioSync
{
    /// <summary>
    /// Offset in seconds to add to <paramref name="b"/>'s position so it lines up with <paramref name="a"/>
    /// (positive = B starts later in the event than A). Uses normalised cross-correlation of envelope changes.
    /// </summary>
    public static (double OffsetSeconds, double Confidence) FindOffset(float[] a, float[] b, double rate, double maxShiftSeconds = 30)
    {
        var da = Diff(a); var db = Diff(b);
        int max = (int)(maxShiftSeconds * rate);
        double best = double.NegativeInfinity, second = double.NegativeInfinity; int bestLag = 0;
        for (int lag = -max; lag <= max; lag++)
        {
            double sum = 0, na = 0, nb = 0;
            for (int i = 0; i < db.Length; i++)
            {
                int j = i + lag;
                if (j < 0 || j >= da.Length) continue;
                sum += da[j] * db[i]; na += da[j] * da[j]; nb += db[i] * db[i];
            }
            double score = na > 0 && nb > 0 ? sum / Math.Sqrt(na * nb) : 0;
            if (score > best) { second = best; best = score; bestLag = lag; }
            else if (score > second) second = score;
        }
        return (bestLag / rate, Math.Clamp(best, 0, 1));
    }

    private static double[] Diff(float[] e)
    {
        var d = new double[e.Length];
        double mean = 0;
        for (int i = 1; i < e.Length; i++) { d[i] = e[i] - e[i - 1]; mean += d[i]; }
        mean /= Math.Max(1, e.Length);
        for (int i = 0; i < d.Length; i++) d[i] -= mean;
        return d;
    }
}

/// <summary>
/// Point tracker: follows a small patch from frame to frame by normalised cross-correlation
/// in a search window. Output positions can drive X/Y keyframes ("attach to tracked point").
/// </summary>
public static class PointTracker
{
    /// <summary>Tracks the point (x, y) of frames[0] through all frames. Coordinates in pixels.</summary>
    public static List<(double X, double Y, double Confidence)> Track(IReadOnlyList<BgraFrame> frames, double x, double y, int patch = 12, int search = 24)
    {
        var result = new List<(double, double, double)> { (x, y, 1) };
        if (frames.Count == 0) return result;
        var template = Gray(frames[0], (int)Math.Round(x), (int)Math.Round(y), patch);
        double cx = x, cy = y;
        for (int f = 1; f < frames.Count; f++)
        {
            var fr = frames[f];
            double bestScore = double.NegativeInfinity; int bx = (int)Math.Round(cx), by = (int)Math.Round(cy);
            for (int dy = -search; dy <= search; dy++)
                for (int dx = -search; dx <= search; dx++)
                {
                    int px = (int)Math.Round(cx) + dx, py = (int)Math.Round(cy) + dy;
                    if (px - patch < 0 || py - patch < 0 || px + patch >= fr.Width || py + patch >= fr.Height) continue;
                    double s = Ncc(template, fr, px, py, patch);
                    if (s > bestScore) { bestScore = s; bx = px; by = py; }
                }
            // Sub-pixel refinement would go here; whole pixels are plenty for attaching titles.
            cx = bx; cy = by;
            result.Add((cx, cy, Math.Max(0, bestScore)));
            // Slowly adapt the template so lighting changes don't lose the track.
            if (bestScore > 0.8)
            {
                var fresh = Gray(fr, bx, by, patch);
                for (int i = 0; i < template.Length; i++) template[i] = template[i] * 0.85f + fresh[i] * 0.15f;
            }
        }
        return result;
    }

    private static float[] Gray(BgraFrame f, int cx, int cy, int r)
    {
        int n = 2 * r + 1;
        var g = new float[n * n];
        for (int y = -r; y <= r; y++)
            for (int x = -r; x <= r; x++)
            {
                int px = Math.Clamp(cx + x, 0, f.Width - 1), py = Math.Clamp(cy + y, 0, f.Height - 1);
                int i = py * f.Stride + px * 4;
                g[(y + r) * n + x + r] = 0.299f * f.Data[i + 2] + 0.587f * f.Data[i + 1] + 0.114f * f.Data[i];
            }
        return g;
    }

    private static double Ncc(float[] t, BgraFrame f, int cx, int cy, int r)
    {
        int n = 2 * r + 1;
        double st = 0, sf = 0, stt = 0, sff = 0, stf = 0; int count = n * n;
        for (int y = -r; y <= r; y++)
        {
            int row = (cy + y) * f.Stride;
            for (int x = -r; x <= r; x++)
            {
                int i = row + (cx + x) * 4;
                double v = 0.299 * f.Data[i + 2] + 0.587 * f.Data[i + 1] + 0.114 * f.Data[i];
                double tv = t[(y + r) * n + x + r];
                st += tv; sf += v; stt += tv * tv; sff += v * v; stf += tv * v;
            }
        }
        double cov = stf - st * sf / count, vt = stt - st * st / count, vf = sff - sf * sf / count;
        return vt <= 1e-6 || vf <= 1e-6 ? 0 : cov / Math.Sqrt(vt * vf);
    }

    /// <summary>Turns a track (in source-frame pixels) into X/Y keyframes on a clip, relative to the canvas centre.</summary>
    public static void ApplyAsKeyframes(Clip target, IReadOnlyList<(long LocalTime, double X, double Y)> points, double toCanvasScale, double canvasW, double canvasH, double frameW, double frameH)
    {
        target.Keyframes.Remove(Prop.X); target.Keyframes.Remove(Prop.Y);
        // Source frame is fitted into the canvas; convert to canvas-centre offsets.
        foreach (var (lt, x, y) in points)
        {
            double cx = (x - frameW / 2) * toCanvasScale, cy = (y - frameH / 2) * toCanvasScale;
            Animation.SetKey(target, Prop.X, lt, Math.Round(cx, 1), 0).Easing = EasingKind.Linear;
            Animation.SetKey(target, Prop.Y, lt, Math.Round(cy, 1), 0).Easing = EasingKind.Linear;
        }
    }
}

/// <summary>
/// Auto reframe for vertical/square formats: finds where the action is (motion energy centroid)
/// in sampled frames and produces a smoothed horizontal pan for a "fill" crop.
/// </summary>
public static class AutoReframe
{
    /// <returns>Normalised horizontal centre (0..1) of the interesting region for each sample.</returns>
    public static List<double> Centres(IReadOnlyList<BgraFrame> frames)
    {
        var centres = new List<double>();
        for (int f = 0; f < frames.Count; f++)
        {
            var a = frames[f]; var b = frames[Math.Max(0, f - 1)];
            double sum = 0, wsum = 0;
            for (int y = 0; y < a.Height; y += 2)
                for (int x = 0; x < a.Width; x += 2)
                {
                    int i = y * a.Stride + x * 4;
                    // Motion plus a little contrast so static subjects still count.
                    double diff = Math.Abs(a.Data[i + 1] - b.Data[i + 1]) + Math.Abs(a.Data[i + 2] - b.Data[i + 2]);
                    double w = diff + 2;
                    sum += x * w; wsum += w;
                }
            centres.Add(wsum > 0 ? sum / wsum / a.Width : 0.5);
        }
        // Smooth heavily so the virtual camera glides instead of jittering.
        var smooth = new List<double>();
        double s = centres.Count > 0 ? centres[0] : 0.5;
        foreach (var c in centres) { s = s * 0.75 + c * 0.25; smooth.Add(s); }
        return smooth;
    }

    /// <summary>Sets scale to fill the canvas and X keyframes that keep the subject centred.</summary>
    public static void Apply(Clip c, IReadOnlyList<(long LocalTime, double Centre)> samples, double mediaW, double mediaH, double canvasW, double canvasH)
    {
        double fit = Math.Min(canvasW / mediaW, canvasH / mediaH), fill = Math.Max(canvasW / mediaW, canvasH / mediaH);
        double scale = fill / fit;
        c.Keyframes.Remove(Prop.X); c.Keyframes.Remove(Prop.Scale);
        c.Scale = scale;
        double shownW = mediaW * fill;
        double maxShift = Math.Max(0, (shownW - canvasW) / 2);
        foreach (var (lt, centre) in samples)
        {
            double x = Math.Clamp((0.5 - centre) * shownW, -maxShift, maxShift);
            Animation.SetKey(c, Prop.X, lt, Math.Round(x), 0).Easing = EasingKind.EaseInOut;
        }
    }
}

/// <summary>A recognised word with timing (from speech recognition).</summary>
public sealed record Word(string Text, double Start, double End);

/// <summary>Groups words into readable captions and finds filler words.</summary>
public static class Captions
{
    public static readonly HashSet<string> Fillers = new(StringComparer.OrdinalIgnoreCase) { "um", "uh", "erm", "er", "hmm", "uhm", "mm", "ah" };

    /// <summary>Caption chunks of at most <paramref name="maxChars"/> characters and <paramref name="maxSeconds"/> long, breaking at pauses.</summary>
    public static List<(string Text, double Start, double End)> Chunk(IReadOnlyList<Word> words, int maxChars = 32, double maxSeconds = 3.0, double pause = 0.6, bool dropFillers = true)
    {
        var res = new List<(string, double, double)>();
        var cur = new List<Word>();
        void Flush()
        {
            if (cur.Count == 0) return;
            res.Add((string.Join(" ", cur.Select(w => w.Text.Trim())), cur[0].Start, cur[^1].End));
            cur.Clear();
        }
        foreach (var w in words)
        {
            var text = w.Text.Trim();
            if (text.Length == 0) continue;
            if (dropFillers && Fillers.Contains(text.Trim('.', ',', '!', '?'))) continue;
            int len = cur.Sum(x => x.Text.Trim().Length + 1) + text.Length;
            if (cur.Count > 0 && (len > maxChars || w.End - cur[0].Start > maxSeconds || w.Start - cur[^1].End > pause)) Flush();
            cur.Add(w);
            if (text.EndsWith('.') || text.EndsWith('?') || text.EndsWith('!')) Flush();
        }
        Flush();
        return res;
    }

    /// <summary>Time ranges (seconds) of filler words, padded slightly.</summary>
    public static List<(double Start, double End)> FillerRanges(IReadOnlyList<Word> words, double pad = 0.03) =>
        words.Where(w => Fillers.Contains(w.Text.Trim().Trim('.', ',', '!', '?')))
             .Select(w => (Math.Max(0, w.Start - pad), w.End + pad)).ToList();

    /// <summary>Reads an .srt (or WebVTT) subtitle file.</summary>
    public static List<(string Text, double Start, double End)> ParseSrt(string srt)
    {
        var res = new List<(string, double, double)>();
        var blocks = System.Text.RegularExpressions.Regex.Split(srt.Replace("\r", ""), @"\n\s*\n");
        var rx = new System.Text.RegularExpressions.Regex(@"(\d+):(\d{2}):(\d{2})[,.](\d{1,3})\s*-->\s*(\d+):(\d{2}):(\d{2})[,.](\d{1,3})");
        foreach (var b in blocks)
        {
            var lines = b.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
            int i = lines.FindIndex(l => rx.IsMatch(l));
            if (i < 0) continue;
            var m = rx.Match(lines[i]);
            double T(int g) => int.Parse(m.Groups[g].Value) * 3600 + int.Parse(m.Groups[g + 1].Value) * 60 + int.Parse(m.Groups[g + 2].Value) + int.Parse(m.Groups[g + 3].Value.PadRight(3, '0')) / 1000.0;
            var text = string.Join("\n", lines.Skip(i + 1));
            text = System.Text.RegularExpressions.Regex.Replace(text, "<[^>]+>", ""); // <i>, <b>, <font>
            if (text.Length > 0) res.Add((text, T(1), T(5)));
        }
        return res;
    }

    /// <summary>For karaoke captions: one entry per word with the character range of that word inside the caption.</summary>
    public static List<(string Text, double Start, double End, int HiStart, int HiLength)> Karaoke(IReadOnlyList<Word> words, int maxChars = 32, double maxSeconds = 3.0)
    {
        var res = new List<(string, double, double, int, int)>();
        var kept = words.Where(w => w.Text.Trim().Length > 0 && !Fillers.Contains(w.Text.Trim().Trim('.', ',', '!', '?'))).ToList();
        int wi = 0;
        foreach (var (text, s, e) in Chunk(kept, maxChars, maxSeconds, dropFillers: false))
        {
            int pos = 0;
            var parts = text.Split(' ');
            for (int k = 0; k < parts.Length && wi < kept.Count; k++, wi++)
            {
                double ws = k == 0 ? s : kept[wi].Start;
                double we = k + 1 < parts.Length && wi + 1 < kept.Count ? kept[wi + 1].Start : e;
                res.Add((text, ws, Math.Max(we, ws + 0.05), pos, parts[k].Length));
                pos += parts[k].Length + 1;
            }
        }
        return res;
    }

    /// <summary>Formats captions as an .srt file.</summary>
    public static string ToSrt(IEnumerable<(string Text, double Start, double End)> caps)
    {
        static string T(double s) { var ts = TimeSpan.FromSeconds(Math.Max(0, s)); return $"{(int)ts.TotalHours:00}:{ts.Minutes:00}:{ts.Seconds:00},{ts.Milliseconds:000}"; }
        var sb = new System.Text.StringBuilder();
        int i = 1;
        foreach (var (text, s, e) in caps) sb.Append(i++).Append('\n').Append(T(s)).Append(" --> ").Append(T(e)).Append('\n').Append(text).Append("\n\n");
        return sb.ToString();
    }
}

/// <summary>Removes time ranges (silences, filler words) from a clip and closes the gaps.</summary>
public static class RangeCutter
{
    /// <summary>
    /// Cuts the given source-time ranges out of the clip on its track, rippling later clips left.
    /// Returns the number of ranges removed. Ranges shorter than <paramref name="minLength"/> are ignored.
    /// </summary>
    public static int RemoveSourceRanges(TimelineEditor ed, Track track, Clip clip, IEnumerable<(long Start, long End)> sourceRanges, long minLength)
    {
        int removed = 0;
        // Work from the end so earlier positions stay valid.
        foreach (var (s, e) in sourceRanges.Where(r => r.End - r.Start >= minLength).OrderByDescending(r => r.Start))
        {
            var target = track.Clips.FirstOrDefault(c => c.MediaId == clip.MediaId && !c.Reverse && c.SourceIn <= s && c.SourceOut >= e && c.Speed > 0);
            if (target == null) continue;
            long t0 = target.Start + (long)((s - target.SourceIn) / target.Speed);
            long t1 = target.Start + (long)((e - target.SourceIn) / target.Speed);
            t0 = Math.Max(target.Start, t0); t1 = Math.Min(target.End, t1);
            if (t1 - t0 < ed.MinDuration) continue;
            Clip middle = target;
            if (t0 > target.Start + ed.MinDuration) middle = ed.Split(track, target, t0) ?? target;
            if (t1 < middle.End - ed.MinDuration) ed.Split(track, middle, t1);
            if (ed.RippleDelete(track, middle)) removed++;
        }
        return removed;
    }
}
