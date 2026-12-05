using FlowCut.Core.Model;
using FlowCut.Core.Rendering;

namespace FlowCut.Core.Media;

/// <summary>Reads file metadata (duration, streams, size) into a <see cref="MediaAsset"/>.</summary>
public interface IMediaProbe
{
    Task<MediaAsset> ProbeAsync(string path, CancellationToken ct = default);
}

/// <summary>
/// Supplies decoded video frames. <paramref name="streamKey"/> identifies the consumer
/// (normally the clip id) so two clips that use the same file each get their own
/// sequential decoder instead of fighting over one.
/// </summary>
public interface IFrameSource : IDisposable
{
    BgraFrame? GetFrame(MediaAsset media, long sourceTime, int maxWidth, int maxHeight, Guid streamKey);
    /// <summary>Releases decoders whose stream keys are not in <paramref name="active"/>.</summary>
    void Trim(IReadOnlyCollection<Guid> active);
}

/// <summary>Supplies decoded audio as interleaved float stereo at <see cref="Audio.AudioMixer.SampleRate"/>.</summary>
public interface IAudioSource : IDisposable
{
    /// <summary>Fills <paramref name="dest"/> with <paramref name="frames"/> stereo frames starting at <paramref name="sourceTime"/>; returns frames written.</summary>
    int Read(MediaAsset media, Guid streamKey, long sourceTime, Span<float> dest, int frames);
}

/// <summary>Receives rendered frames during export (an encoder).</summary>
public interface IFrameSink : IDisposable
{
    void Begin(Export.ExportSettings settings, Export.AudioMixPlan audio);
    void WriteFrame(BgraFrame frame);
    /// <summary>Flushes and finalises the file.</summary>
    Task CompleteAsync(CancellationToken ct);
    void Abort();
}
