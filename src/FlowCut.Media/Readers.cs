using System.Diagnostics;
using FlowCut.Core.Audio;
using FlowCut.Core.Media;
using FlowCut.Core.Model;
using FlowCut.Core.Rendering;
using FlowCut.Core.Time;

namespace FlowCut.Media;

/// <summary>
/// Decodes video frames by running ffmpeg and reading raw BGRA from its stdout.
/// Each stream key (clip) gets its own decoder that reads forward sequentially;
/// a jump backwards or more than <see cref="MaxReadAhead"/> forwards restarts it
/// with an accurate seek. On Windows, hardware decode (D3D11VA/DXVA2) is used when available.
/// </summary>
public sealed class FfmpegFrameReader : IFrameSource
{
    private readonly object _lock = new();
    private readonly Dictionary<Guid, Decoder> _decoders = new();
    private readonly Dictionary<(string, int, int), BgraFrame> _stills = new();

    public bool HardwareDecode { get; set; } = OperatingSystem.IsWindows();
    /// <summary>Forward jumps shorter than this are decoded through rather than seeked.</summary>
    public TimeSpan MaxReadAhead { get; set; } = TimeSpan.FromSeconds(2);
    public int Restarts { get; private set; }

    /// <summary>Output size for a source of w×h fitted inside maxW×maxH (never upscaled, even numbers).</summary>
    public static (int W, int H) FitSize(int w, int h, int maxW, int maxH)
    {
        if (w <= 0 || h <= 0) return (Math.Max(2, maxW / 2 * 2), Math.Max(2, maxH / 2 * 2));
        double k = Math.Min(1.0, Math.Min(maxW / (double)w, maxH / (double)h));
        static int Even(double v) => Math.Max(2, (int)Math.Round(v / 2, MidpointRounding.AwayFromZero) * 2);
        return (Even(w * k), Even(h * k));
    }

    public BgraFrame? GetFrame(MediaAsset media, long sourceTime, int maxWidth, int maxHeight, Guid streamKey)
    {
        var (w, h) = FitSize(media.Width, media.Height, maxWidth, maxHeight);
        if (media.IsStill) return GetStill(media, w, h);
        lock (_lock)
        {
            var rate = media.FrameRate ?? FrameRate.Fps30;
            long target = Math.Max(0, rate.TimeToFrame(sourceTime));
            if (media.Duration > 0) target = Math.Min(target, Math.Max(0, rate.FrameCount(media.Duration) - 1));
            _decoders.TryGetValue(streamKey, out var d);
            if (d != null && (d.Path != media.DecodePath || d.W != w || d.H != h)) { d.Dispose(); _decoders.Remove(streamKey); d = null; }
            long maxAhead = (long)(MaxReadAhead.TotalSeconds * rate.Value);
            if (d != null && d.Last != null && target == d.Next - 1) return d.Last;
            if (d == null || target < d.Next || target - d.Next > maxAhead)
            {
                d?.Dispose();
                d = new Decoder(media.DecodePath, w, h, rate, target, HardwareDecode && !media.HasAlpha, alpha: media.HasAlpha);
                _decoders[streamKey] = d;
                Restarts++;
            }
            while (d.Next <= target)
                if (!d.ReadFrame()) break; // end of file: hold the last frame
            if (d.Last == null && target > 0)
            {
                // Seeked past the real last frame (container duration was optimistic):
                // back up one second and keep the final decoded frame.
                d.Dispose();
                long back = Math.Max(0, target - (long)Math.Ceiling(rate.Value));
                d = new Decoder(media.DecodePath, w, h, rate, back, HardwareDecode && !media.HasAlpha, alpha: media.HasAlpha);
                _decoders[streamKey] = d;
                Restarts++;
                while (d.ReadFrame()) { }
            }
            return d.Last;
        }
    }

    private BgraFrame? GetStill(MediaAsset media, int w, int h)
    {
        var key = (media.DecodePath, w, h);
        lock (_lock)
        {
            if (_stills.TryGetValue(key, out var f)) return f;
            using var d = new Decoder(media.DecodePath, w, h, FrameRate.Fps30, 0, false, still: true);
            d.ReadFrame();
            if (d.Last != null) _stills[key] = d.Last;
            return d.Last;
        }
    }

    public void Trim(IReadOnlyCollection<Guid> active)
    {
        lock (_lock)
            foreach (var k in _decoders.Keys.Where(k => !active.Contains(k)).ToList())
            {
                _decoders[k].Dispose();
                _decoders.Remove(k);
            }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            foreach (var d in _decoders.Values) d.Dispose();
            _decoders.Clear();
            _stills.Clear();
        }
    }

    private sealed class Decoder : IDisposable
    {
        private readonly Process _p;
        private readonly Stream _out;
        private readonly int _size;
        private bool _eof;
        private readonly bool _still; // stills (PNG etc.) can carry real transparency

        public Decoder(string path, int w, int h, FrameRate rate, long startFrame, bool hw, bool still = false, bool alpha = false)
        {
            Path = path; W = w; H = h; Next = startFrame; _size = w * h * 4; _still = still || alpha;
            var args = new List<string> { "-hide_banner", "-loglevel", "error", "-nostdin" };
            if (hw) args.AddRange(new[] { "-hwaccel", "auto" });
            if (!still && startFrame > 0)
                args.AddRange(new[] { "-ss", ProcessRunner.F(Flicks.ToSeconds(rate.FrameToTime(startFrame))) });
            // VP9/WebM keeps alpha in a side channel only libvpx decodes.
            if (alpha && path.EndsWith(".webm", StringComparison.OrdinalIgnoreCase)) args.AddRange(new[] { "-c:v", "libvpx-vp9" });
            args.AddRange(new[] { "-i", path, "-an", "-sn", "-dn" });
            if (still) args.AddRange(new[] { "-frames:v", "1" });
            // Constant frame rate output at the media's own rate: output frame k == source frame startFrame + k.
            else args.AddRange(new[] { "-fps_mode", "cfr", "-r", $"{rate.Numerator}/{rate.Denominator}" });
            args.AddRange(new[] { "-vf", $"scale={w}:{h}:flags=bilinear,format=bgra", "-f", "rawvideo", "pipe:1" });
            _p = Process.Start(ProcessRunner.Info(FfmpegLocator.Ffmpeg, args))!;
            ProcessRunner.DrainStderr(_p);
            _out = _p.StandardOutput.BaseStream;
        }

        public string Path { get; }
        public int W { get; }
        public int H { get; }
        public long Next { get; private set; }
        public BgraFrame? Last { get; private set; }
        private BgraFrame? _spare;

        public bool ReadFrame()
        {
            if (_eof) return false;
            // Double-buffer: never overwrite the frame the caller may still be drawing.
            var f = _spare != null && _spare != Last ? _spare : new BgraFrame(W, H) { IsOpaque = !_still };
            try { _out.ReadExactly(f.Data, 0, _size); }
            catch (EndOfStreamException) { _eof = true; return false; }
            _spare = Last;
            Last = f;
            Next++;
            return true;
        }

        public void Dispose()
        {
            ProcessRunner.TryKill(_p);
            try { _p.WaitForExit(2000); } catch (InvalidOperationException) { } // Windows keeps the file locked until the process is gone
            _p.Dispose();
        }
    }
}

/// <summary>Decodes audio to interleaved float stereo at 48 kHz through an ffmpeg pipe.</summary>
public sealed class FfmpegAudioReader : IAudioSource
{
    private readonly object _lock = new();
    private readonly Dictionary<Guid, AudioDecoder> _dec = new();

    public int Read(MediaAsset media, Guid streamKey, long sourceTime, Span<float> dest, int frames)
    {
        lock (_lock)
        {
            long sample = Math.Max(0, Flicks.TimeToSample(sourceTime, AudioMixer.SampleRate));
            _dec.TryGetValue(streamKey, out var d);
            if (d != null && d.Path != media.DecodePath) { d.Dispose(); d = null; }
            if (d == null || sample < d.Next - 2 || sample > d.Next + AudioMixer.SampleRate)
            {
                d?.Dispose();
                d = new AudioDecoder(media.DecodePath, sample);
                _dec[streamKey] = d;
            }
            if (sample > d.Next) d.Skip(sample - d.Next);
            return d.Read(dest, frames);
        }
    }

    public void Trim(IReadOnlyCollection<Guid> active)
    {
        lock (_lock)
            foreach (var k in _dec.Keys.Where(k => !active.Contains(k)).ToList()) { _dec[k].Dispose(); _dec.Remove(k); }
    }

    public void Dispose()
    {
        lock (_lock) { foreach (var d in _dec.Values) d.Dispose(); _dec.Clear(); }
    }

    private sealed class AudioDecoder : IDisposable
    {
        private readonly Process _p;
        private readonly Stream _out;
        private readonly byte[] _buf = new byte[65536];
        private bool _eof;

        public AudioDecoder(string path, long startSample)
        {
            Path = path; Next = startSample;
            var args = new List<string> { "-hide_banner", "-loglevel", "error", "-nostdin" };
            if (startSample > 0) args.AddRange(new[] { "-ss", ProcessRunner.F(startSample / (double)AudioMixer.SampleRate) });
            args.AddRange(new[] { "-i", path, "-vn", "-sn", "-ac", "2", "-ar", AudioMixer.SampleRate.ToString(), "-f", "f32le", "pipe:1" });
            _p = Process.Start(ProcessRunner.Info(FfmpegLocator.Ffmpeg, args))!;
            ProcessRunner.DrainStderr(_p);
            _out = _p.StandardOutput.BaseStream;
        }

        public string Path { get; }
        public long Next { get; private set; }

        public int Read(Span<float> dest, int frames)
        {
            int done = 0;
            while (done < frames && !_eof)
            {
                int want = Math.Min(frames - done, _buf.Length / 8);
                int bytes = ReadFull(want * 8);
                int got = bytes / 8;
                var src = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(_buf.AsSpan(0, got * 8));
                src.CopyTo(dest.Slice(done * 2, got * 2));
                done += got;
                Next += got;
                if (got < want) _eof = true;
            }
            if (done < frames) dest.Slice(done * 2, (frames - done) * 2).Clear();
            return done;
        }

        public void Skip(long samples)
        {
            var scratch = new float[4096];
            while (samples > 0 && !_eof)
            {
                int n = (int)Math.Min(samples, 2048);
                int got = Read(scratch, n);
                samples -= n;
                if (got < n) break;
            }
        }

        private int ReadFull(int count)
        {
            int total = 0;
            while (total < count)
            {
                int n = _out.Read(_buf, total, count - total);
                if (n <= 0) break;
                total += n;
            }
            return total - total % 8;
        }

        public void Dispose()
        {
            ProcessRunner.TryKill(_p);
            try { _p.WaitForExit(2000); } catch (InvalidOperationException) { }
            _p.Dispose();
        }
    }
}
