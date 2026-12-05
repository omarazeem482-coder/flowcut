using System.Diagnostics;
using FlowCut.Core.Editing;
using FlowCut.Core.Model;
using FlowCut.Core.Rendering;
using FlowCut.Core.Time;
using FlowCut.Media;
using Microsoft.UI.Dispatching;

namespace FlowCut.App.Services;

/// <summary>
/// Real-time preview. A dedicated worker thread evaluates, decodes and composites
/// frames; the UI thread only copies the finished frame to the screen. Rendering is
/// "latest wins": if a frame takes too long, stale frames are skipped, never queued,
/// so the UI never stalls. During normal-speed playback the audio device is the clock.
/// </summary>
public sealed class PreviewPlayer : IDisposable
{
    private readonly EditorSession _session;
    private readonly DispatcherQueue _ui;
    private readonly FfmpegFrameReader _reader = new();
    private readonly FrameRenderer _renderer;
    private readonly ITextRasterizer? _text;
    private readonly AudioOutput _audio = new();
    private readonly Thread _thread;
    private readonly AutoResetEvent _wake = new(false);
    private readonly BgraFrame?[] _buffers = new BgraFrame?[2];
    private readonly SemaphoreSlim[] _bufferFree = { new(1, 1), new(1, 1) };
    private volatile RenderSnapshot _snap;
    private volatile bool _disposed;
    private volatile bool _frameRequested = true;
    private int _next;

    // Playback clock
    private readonly Stopwatch _clock = new();
    private long _clockOrigin;     // timeline time when the clock started
    private double _rate;          // 0 = paused; negative = reverse (J)
    private bool _settingPlayhead;

    public PreviewPlayer(EditorSession session, DispatcherQueue ui, ITextRasterizer? text = null)
    {
        _session = session;
        _ui = ui;
        _text = text;
        _renderer = new FrameRenderer(_reader, Gpu, text) { MotionBlurQuality = 4 }; // export and RAM preview use the full quality
        _snap = session.Snapshot();
        session.Changed += OnSessionChanged;
        _thread = new Thread(Worker) { IsBackground = true, Name = "FlowCut preview", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    /// <summary>Raised on the UI thread with a finished frame. Call <paramref name="release"/> after copying it.</summary>
    /// <summary>Graphics-card compositor for the preview (falls back to CPU by itself).</summary>
    public GpuCompositor Gpu { get; } = new();

    public event Action<BgraFrame, Action>? FrameReady;
    public event Action<bool>? PlayingChanged;

    /// <summary>1 = full, 0.5 = half, 0.25 = quarter resolution.</summary>
    public double Scale { get; set; } = 0.5;
    public bool IsPlaying => _rate != 0;
    public double Rate => _rate;
    public double LastRenderMs { get; private set; }

    private void OnSessionChanged(object? sender, SessionChange c)
    {
        if ((c & (SessionChange.Structure | SessionChange.Canvas | SessionChange.Media | SessionChange.History)) != 0) RefreshSnapshot();
        else if ((c & SessionChange.Playhead) != 0 && !_settingPlayhead)
        {
            if (IsPlaying) RestartClock(_session.Playhead);
            RequestFrame();
        }
    }

    // ------------------------------------------------------------------ RAM preview

    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, BgraFrame> _ram = new();
    private RenderSnapshot? _ramSnap;
    private (int W, int H) _ramSize;
    private CancellationTokenSource? _ramCts;

    /// <summary>Raised (on any thread) when RAM-cached frames are added or dropped.</summary>
    public event Action? RamChanged;

    /// <summary>Timeline ranges that will play from memory (for the green bar).</summary>
    public IReadOnlyList<(long Start, long End)> RamRanges
    {
        get
        {
            var rate = _snap.Sequence.Rate;
            var res = new List<(long, long)>();
            if (_ramSnap != _snap) return res;
            foreach (var f in _ram.Keys.OrderBy(x => x))
            {
                long a = rate.FrameToTime(f), b = rate.FrameToTime(f + 1);
                if (res.Count > 0 && res[^1].Item2 >= a) res[^1] = (res[^1].Item1, b); else res.Add((a, b));
            }
            return res;
        }
    }

    private (int W, int H) PreviewSize(Sequence seq)
    {
        double scale = PowerWatcher.SavingEnergy ? Math.Min(Scale, 0.25) : Scale;
        return (Math.Max(2, (int)Math.Round(seq.Width * scale / 2) * 2), Math.Max(2, (int)Math.Round(seq.Height * scale / 2) * 2));
    }

    private void ClearRam()
    {
        _ramCts?.Cancel();
        if (_ram.IsEmpty) return;
        _ram.Clear();
        _ramSnap = null;
        RamChanged?.Invoke();
    }

    /// <summary>
    /// Renders frames from <paramref name="from"/> into memory (up to about 2 GB, or <paramref name="to"/>) so heavy
    /// effects then play back in real time. Any edit clears the cache. Returns the end of what was rendered.
    /// </summary>
    public async Task<long> BuildRamPreviewAsync(long from, long to, IProgress<double>? progress, CancellationToken ct)
    {
        _ramCts?.Cancel();
        var cts = _ramCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var snap = _snap;
        var seq = snap.Sequence;
        var size = PreviewSize(seq);
        if (_ramSnap != snap || _ramSize != size) { _ram.Clear(); _ramSnap = snap; _ramSize = size; }
        var rate = seq.Rate;
        long f0 = rate.TimeToFrame(Math.Max(0, from));
        long budget = Math.Max(30, 2_000_000_000L / (size.W * (long)size.H * 4));
        long f1 = Math.Min(rate.TimeToFrame(Math.Min(to, seq.Duration)), f0 + budget);
        return await Task.Run(() =>
        {
            using var reader = new FfmpegFrameReader();
            using var gpu = new GpuCompositor { Enabled = Gpu.Enabled };
            var renderer = new FrameRenderer(reader, gpu, _text);
            long last = f0;
            for (long f = f0; f < f1; f++)
            {
                if (cts.IsCancellationRequested || _snap != snap) break;
                if (!_ram.ContainsKey(f))
                {
                    var frame = renderer.Render(snap, rate.FrameToTime(f), size.W, size.H);
                    _ram[f] = frame;
                }
                last = f + 1;
                if (f % 4 == 0) { progress?.Report((f - f0 + 1) / (double)Math.Max(1, f1 - f0)); RamChanged?.Invoke(); }
                if (f % 30 == 0) reader.Trim(FrameRenderer.ActiveStreams(snap, rate.FrameToTime(f), Flicks.PerSecond * 3));
            }
            RamChanged?.Invoke();
            return rate.FrameToTime(last);
        }, CancellationToken.None);
    }

    public void RefreshSnapshot()
    {
        ClearRam();
        _snap = _session.Snapshot();
        _audio.UpdateSnapshot(_snap);
        RequestFrame();
    }

    public void RequestFrame() { _frameRequested = true; _wake.Set(); }

    // ------------------------------------------------------------------ transport

    public void Play(double rate = 1)
    {
        if (_snap.Sequence.Duration <= 0) return;
        long t = _session.Playhead;
        if (rate > 0 && t >= _snap.Sequence.Duration - _snap.Sequence.Rate.FrameDuration) t = 0;
        if (rate < 0 && t <= 0) return;
        _rate = rate;
        RestartClock(t);
        PlayingChanged?.Invoke(true);
        _wake.Set();
    }

    public void Pause()
    {
        if (_rate == 0) return;
        _rate = 0;
        _audio.Stop();
        _clock.Reset();
        PlayingChanged?.Invoke(false);
        RequestFrame();
    }

    public void TogglePlay() { if (IsPlaying) Pause(); else Play(); }

    /// <summary>J/K/L shuttle: each L press doubles forward speed up to 8×; J does the same in reverse.</summary>
    public void Shuttle(int direction)
    {
        if (direction == 0) { Pause(); return; }
        double r = _rate;
        double next = Math.Sign(r) == direction ? Math.Clamp(Math.Abs(r) * 2, 1, 8) * direction : direction;
        Play(next);
    }

    private void RestartClock(long t)
    {
        _clockOrigin = t;
        _clock.Restart();
        _audio.Stop();
        // Audio plays only at normal forward speed; other speeds are silent scrubs in Phase 1.
        if (_rate == 1) _audio.Start(_snap, t);
    }

    private long ClockTime()
    {
        if (_rate == 1 && _audio.IsRunning && _audio.Position is long a) return a;
        return _clockOrigin + (long)(_clock.Elapsed.TotalSeconds * _rate * Flicks.PerSecond);
    }

    // ------------------------------------------------------------------ worker

    private void Worker()
    {
        long lastFrame = long.MinValue;
        while (!_disposed)
        {
            var snap = _snap;
            var rate = snap.Sequence.Rate;
            if (_rate == 0)
            {
                if (!_frameRequested) { _wake.WaitOne(250); continue; }
                _frameRequested = false;
                RenderAndPost(snap, _session.Playhead);
                continue;
            }

            long t = ClockTime();
            long dur = snap.Sequence.Duration;
            if (t >= dur || t < 0)
            {
                long end = Math.Clamp(t, 0, Math.Max(0, dur - rate.FrameDuration));
                _ui.TryEnqueue(() => { Pause(); SetPlayheadFromPlayer(end); });
                _wake.WaitOne(100);
                continue;
            }
            long frame = rate.TimeToFrame(t);
            if (frame == lastFrame)
            {
                long nextT = rate.FrameToTime(frame + Math.Sign(_rate));
                double waitMs = Math.Abs(Flicks.ToSeconds(nextT - t)) * 1000 / Math.Abs(_rate);
                _wake.WaitOne(TimeSpan.FromMilliseconds(Math.Clamp(waitMs, 1, 50)));
                continue;
            }
            lastFrame = frame;
            long ft = rate.FrameToTime(frame);
            RenderAndPost(snap, ft);
            _ui.TryEnqueue(() => { if (IsPlaying) SetPlayheadFromPlayer(ft); });
            if (frame % 30 == 0) _reader.Trim(FrameRenderer.ActiveStreams(snap, ft, Flicks.PerSecond * 3));
        }
    }

    private void SetPlayheadFromPlayer(long t)
    {
        _settingPlayhead = true;
        try { _session.SetPlayhead(t); } finally { _settingPlayhead = false; }
    }

    private void RenderAndPost(RenderSnapshot snap, long t)
    {
        var seq = snap.Sequence;
        var (w, h) = PreviewSize(seq);
        // RAM preview: a cached frame is posted as is (it's never written to again).
        if (_ramSnap == snap && _ramSize == (w, h) && _ram.TryGetValue(seq.Rate.TimeToFrame(t), out var cached))
        {
            LastRenderMs = 0;
            _ui.TryEnqueue(() => FrameReady?.Invoke(cached, () => { }));
            return;
        }
        int i = _next;
        _next ^= 1;
        if (!_bufferFree[i].Wait(200)) return; // UI hasn't copied the previous frame from this buffer yet
        try
        {
            var sw = Stopwatch.StartNew();
            _buffers[i] = _renderer.Render(snap, t, w, h, _buffers[i]);
            LastRenderMs = sw.Elapsed.TotalMilliseconds;
        }
        catch (Exception e)
        {
            AppLog.Write("Preview render: " + e.Message);
            _bufferFree[i].Release();
            return;
        }
        var frame = _buffers[i]!;
        var released = 0;
        void Release() { if (Interlocked.Exchange(ref released, 1) == 0) _bufferFree[i].Release(); }
        if (!_ui.TryEnqueue(() => { try { FrameReady?.Invoke(frame, Release); } finally { Release(); } })) Release();
    }

    public void Dispose()
    {
        _disposed = true;
        _session.Changed -= OnSessionChanged;
        _wake.Set();
        _thread.Join(500);
        _audio.Dispose();
        _reader.Dispose();
    }
}
