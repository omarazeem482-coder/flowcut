using FlowCut.Core.Audio;
using FlowCut.Core.Editing;
using FlowCut.Core.Time;
using FlowCut.Media;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace FlowCut.App.Services;

/// <summary>
/// Low-latency preview audio through WASAPI shared mode. The mixer is pulled from the
/// audio thread, and the number of samples played is the master clock for video sync.
/// </summary>
public sealed class AudioOutput : IDisposable
{
    private IWavePlayer? _player;
    private MixProvider? _provider;

    public bool IsRunning => _player?.PlaybackState == PlaybackState.Playing;

    /// <summary>Timeline time the listener is hearing now (output latency compensated).</summary>
    public long? Position => _provider?.HeardTime(_latencyMs);

    private int _latencyMs = 40;

    public void Start(RenderSnapshot snap, long t)
    {
        Stop();
        if (!AudioMixer.AudibleClips(snap.Sequence, snap.FindMedia).Any())
            return; // nothing audible: the stopwatch clock drives video
        _provider = new MixProvider(snap, t);
        try
        {
            var wasapi = new WasapiOut(AudioClientShareMode.Shared, true, _latencyMs);
            wasapi.Init(_provider);
            _player = wasapi;
        }
        catch (Exception e)
        {
            // Some devices reject 48 kHz float in shared mode; WaveOut resamples for us.
            AppLog.Write("WASAPI init failed, using WaveOut: " + e.Message);
            var wo = new WaveOutEvent { DesiredLatency = 80 };
            wo.Init(_provider);
            _player = wo;
            _latencyMs = 80;
        }
        _player.Play();
    }

    public void UpdateSnapshot(RenderSnapshot snap) { if (_provider != null) _provider.Snapshot = snap; }

    public void Stop()
    {
        var p = _player;
        _player = null;
        if (p != null) { try { p.Stop(); } catch { } p.Dispose(); }
        _provider?.Dispose();
        _provider = null;
    }

    public void Dispose() => Stop();

    private sealed class MixProvider : ISampleProvider, IDisposable
    {
        private readonly FfmpegAudioReader _reader = new();
        private readonly long _start;
        private long _samplesOut;

        public MixProvider(RenderSnapshot snap, long start) { Snapshot = snap; _start = start; }

        public volatile RenderSnapshot Snapshot;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(AudioMixer.SampleRate, AudioMixer.Channels);

        public long HeardTime(int latencyMs)
        {
            long played = Interlocked.Read(ref _samplesOut) - AudioMixer.SampleRate * latencyMs / 1000;
            return _start + Flicks.SampleToTime(Math.Max(0, played), AudioMixer.SampleRate);
        }

        public int Read(float[] buffer, int offset, int count)
        {
            int frames = count / AudioMixer.Channels;
            long t = _start + Flicks.SampleToTime(Interlocked.Read(ref _samplesOut), AudioMixer.SampleRate);
            try { AudioMixer.Mix(Snapshot, t, buffer.AsSpan(offset, frames * AudioMixer.Channels), frames, _reader); }
            catch (Exception e) { AppLog.Write("Audio mix: " + e.Message); Array.Clear(buffer, offset, count); }
            Interlocked.Add(ref _samplesOut, frames);
            return frames * AudioMixer.Channels;
        }

        public void Dispose() => _reader.Dispose();
    }
}
