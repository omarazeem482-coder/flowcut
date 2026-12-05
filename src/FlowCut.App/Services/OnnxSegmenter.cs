using FlowCut.Core.Analysis;
using FlowCut.Core.Rendering;
using FlowCut.Media;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace FlowCut.App.Services;

/// <summary>A background-removal model (open models from the rembg project, Apache 2.0 / MIT).</summary>
public sealed record SegmentModel(string Id, string Name, string File, int Size, int SizeMb, (float, float, float) Mean, (float, float, float) Std)
{
    public string Url => $"https://github.com/danielgatis/rembg/releases/download/v0.0.0/{File}";
}

/// <summary>Runs a segmentation model with ONNX Runtime — on the GPU through DirectML when possible, otherwise on the CPU.</summary>
public sealed class OnnxSegmenter : ISegmenter
{
    private static readonly (float, float, float) ImageNetMean = (0.485f, 0.456f, 0.406f), ImageNetStd = (0.229f, 0.224f, 0.225f);

    public static readonly SegmentModel[] Models =
    {
        new("people", "People (best for creators)", "u2net_human_seg.onnx", 320, 168, ImageNetMean, ImageNetStd),
        new("general", "Anything (objects, pets, products)", "isnet-general-use.onnx", 1024, 170, (0.5f, 0.5f, 0.5f), (1f, 1f, 1f)),
        new("quick", "Quick (small, less accurate)", "u2netp.onnx", 320, 5, ImageNetMean, ImageNetStd),
    };

    private readonly InferenceSession _session;
    private readonly string _input;
    private readonly SegmentModel _model;

    public bool UsingGpu { get; }
    public int InputSize { get; }

    private OnnxSegmenter(InferenceSession s, SegmentModel m, bool gpu)
    {
        _session = s; _model = m; UsingGpu = gpu;
        _input = s.InputMetadata.Keys.First();
        var dims = s.InputMetadata[_input].Dimensions;
        InputSize = dims.Length == 4 && dims[2] > 0 ? dims[2] : m.Size;
    }

    public static string PathFor(SegmentModel m) => Path.Combine(ToolLocator.ModelsDir, m.File);

    /// <summary>Downloads the model if needed and opens it (GPU first, CPU fallback).</summary>
    public static async Task<OnnxSegmenter> LoadAsync(SegmentModel m, IProgress<double>? progress, CancellationToken ct)
    {
        var path = PathFor(m);
        if (!File.Exists(path)) await ToolLocator.DownloadFileAsync(m.Url, path, progress, ct);
        return await Task.Run(() =>
        {
            try
            {
                var o = new SessionOptions { EnableMemoryPattern = false, ExecutionMode = ExecutionMode.ORT_SEQUENTIAL, GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL };
                o.AppendExecutionProvider_DML(0);
                return new OnnxSegmenter(new InferenceSession(path, o), m, true);
            }
            catch (Exception e)
            {
                AppLog.Write("DirectML unavailable, using CPU: " + e.Message);
                var o = new SessionOptions { GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL, IntraOpNumThreads = Math.Max(1, Environment.ProcessorCount - 1) };
                return new OnnxSegmenter(new InferenceSession(path, o), m, false);
            }
        }, ct);
    }

    public float[] Segment(BgraFrame frame)
    {
        int n = InputSize;
        var data = MatteRefiner.ToTensor(frame, n, _model.Mean, _model.Std);
        var input = new DenseTensor<float>(data, new[] { 1, 3, n, n });
        using var results = _session.Run(new[] { NamedOnnxValue.CreateFromTensor(_input, input) });
        var outT = results.First().AsTensor<float>();
        var mask = new float[n * n];
        int i = 0;
        foreach (var v in outT) { if (i >= mask.Length) break; mask[i++] = v; }
        MatteRefiner.Normalize(mask);
        return mask;
    }

    public void Dispose() => _session.Dispose();
}
