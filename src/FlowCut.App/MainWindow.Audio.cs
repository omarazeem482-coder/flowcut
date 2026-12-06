using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using FlowCut.Core.Model;
using FlowCut.Core.Time;
using FlowCut.Media;

namespace FlowCut.App;

public sealed partial class MainWindow
{
    // Per-clip loudness envelopes (0..1) sampled at this many values per second, for beat-reactive animators.
    private const int AudioEnvRate = 30;
    private readonly ConcurrentDictionary<Guid, float[]> _audioEnv = new();
    private readonly ConcurrentDictionary<Guid, byte> _audioEnvBusy = new();

    /// <summary>Hooks the animator system up to our envelope cache. Called once at startup.</summary>
    private void SetupAudioReactivity()
    {
        Animators.AudioProvider = (clipId, seconds) =>
        {
            if (!_audioEnv.TryGetValue(clipId, out var env) || env.Length == 0) return 1.0; // no data yet → full motion
            int i = (int)Math.Round(seconds * AudioEnvRate);
            i = Math.Clamp(i, 0, env.Length - 1);
            return env[i];
        };
    }

    /// <summary>Makes sure a clip with reactive animators has its loudness envelope computed (once).</summary>
    private void EnsureAudioEnvelope(Guid clipId)
    {
        if (_audioEnv.ContainsKey(clipId) || !_audioEnvBusy.TryAdd(clipId, 1)) return;
        _ = Task.Run(async () =>
        {
            try
            {
                if (_session.Sequence.Find(clipId) is not (FlowCut.Core.Model.Track, Clip c)) return;
                var m = _session.Project.FindMedia(c.MediaId);
                if (m is null || !m.HasAudio || !FfmpegLocator.Available) { _audioEnv[clipId] = Array.Empty<float>(); return; }
                double start = Flicks.ToSeconds(c.SourceIn), length = Math.Max(0.1, Flicks.ToSeconds(c.SourceLength));
                var raw = await MediaAnalyzer.EnvelopeAsync(m.Path, start, length, AudioEnvRate, CancellationToken.None);
                _audioEnv[clipId] = Normalize(raw);
            }
            catch { _audioEnv[clipId] = Array.Empty<float>(); }
            finally
            {
                _audioEnvBusy.TryRemove(clipId, out _);
                DispatcherQueue.TryEnqueue(() => _player.RequestFrame());
            }
        });
    }

    private void InvalidateAudioEnvelope(Guid clipId)
    {
        _audioEnv.TryRemove(clipId, out _);
    }

    /// <summary>Scales to 0..1 against the loudest point, with a soft noise floor so quiet parts settle.</summary>
    private static float[] Normalize(float[] env)
    {
        if (env.Length == 0) return env;
        float max = 0;
        foreach (var v in env) if (v > max) max = v;
        if (max <= 1e-6f) return new float[env.Length];
        var outp = new float[env.Length];
        for (int i = 0; i < env.Length; i++)
        {
            float n = env[i] / max;
            outp[i] = n < 0.08f ? 0 : (n - 0.08f) / 0.92f; // drop the noise floor, rescale
        }
        return outp;
    }
}
