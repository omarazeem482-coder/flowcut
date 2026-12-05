using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using FlowCut.Core.Rendering;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;

namespace FlowCut.App.Services;

/// <summary>
/// Custom shader effects: wraps the user's function in a Direct2D pixel shader, compiles it with the
/// Windows shader compiler (d3dcompiler_47.dll, part of Windows), and runs it on the graphics card for
/// preview and export. Write <c>float4 effect(float4 color, float2 uv)</c>; helpers: <c>pixel(uv)</c>,
/// <c>time</c>, <c>amount</c>, <c>param1</c>, <c>param2</c>, <c>size</c> (pixels). GLSL names (vec2, mix, fract…) work too.
/// </summary>
public static class ShaderHost
{
    private static readonly ConcurrentDictionary<string, (byte[]? Code, string? Error)> Compiled = new();

    public const string Example = """
        // Ripple: waves spread from the centre.
        float4 effect(float4 color, float2 uv)
        {
            float2 d = uv - 0.5;
            float r = length(d);
            float2 offset = d / max(r, 0.0001) * sin(r * 60.0 - time * 6.0) * 0.006 * amount;
            return pixel(uv + offset);
        }
        """;

    public static readonly (string Name, string Code)[] Presets =
    {
        ("Ripple", Example),
        ("Duotone", """
            float4 effect(float4 color, float2 uv)
            {
                float l = dot(color.rgb, float3(0.299, 0.587, 0.114));
                float3 tone = lerp(float3(0.1, 0.05, 0.35), float3(1.0, 0.55, 0.3), l);
                return float4(lerp(color.rgb, tone * color.a, amount), color.a);
            }
            """),
        ("Scanlines", """
            float4 effect(float4 color, float2 uv)
            {
                float line = 0.75 + 0.25 * sin(uv.y * size.y * 3.14159);
                return float4(color.rgb * lerp(1.0, line, amount), color.a);
            }
            """),
        ("Kaleidoscope", """
            float4 effect(float4 color, float2 uv)
            {
                float2 p = uv - 0.5;
                float a = atan2(p.y, p.x) + time * 0.3;
                float r = length(p);
                float seg = 6.28318 / max(2.0, floor(param1 * 6.0 + 2.0));
                a = abs(fmod(a, seg) - seg * 0.5);
                return pixel(0.5 + r * float2(cos(a), sin(a)));
            }
            """),
        ("Pixelate wave", """
            float4 effect(float4 color, float2 uv)
            {
                float cells = lerp(400.0, 30.0, amount * (0.5 + 0.5 * sin(time * 2.0)));
                return pixel((floor(uv * cells) + 0.5) / cells);
            }
            """),
        ("RGB shift (GLSL style)", """
            vec4 effect(vec4 color, vec2 uv)
            {
                vec2 o = vec2(0.004 * amount * (1.0 + sin(time * 3.0)), 0.0);
                return vec4(pixel(uv + o).r, color.g, pixel(uv - o).b, color.a);
            }
            """),
    };

    private const string Prefix = """
        Texture2D InputTexture : register(t0);
        SamplerState InputSampler : register(s0);
        cbuffer constants : register(b0) { float time; float amount; float param1; float param2; float2 size; };
        #define vec2 float2
        #define vec3 float3
        #define vec4 float4
        #define mix lerp
        #define fract frac
        #define mod fmod
        float4 pixel(float2 uv) { return InputTexture.Sample(InputSampler, uv); }
        #line 1
        """;

    private const string Suffix = """

        float4 main(float4 pos : SV_POSITION, float4 posScene : SCENE_POSITION, float4 uv0 : TEXCOORD0) : SV_Target
        {
            float4 c = InputTexture.Sample(InputSampler, uv0.xy);
            return effect(c, uv0.xy);
        }
        """;

    /// <summary>Compiles (cached). Returns an error message, or null when it compiles.</summary>
    public static string? Check(string code) => Compile(code).Error;

    private static (byte[]? Code, string? Error) Compile(string code) => Compiled.GetOrAdd(code, src =>
    {
        try
        {
            var full = Encoding.UTF8.GetBytes(Prefix + "\n" + src + Suffix);
            int hr = D3DCompile(full, (nuint)full.Length, "effect", IntPtr.Zero, IntPtr.Zero, "main", "ps_4_0", 1 << 15, 0, out var code, out var errors);
            string? msg = null;
            if (errors != IntPtr.Zero)
            {
                msg = Marshal.PtrToStringAnsi(BlobPtr(errors), (int)BlobSize(errors))?.Trim();
                Marshal.Release(errors);
            }
            if (hr < 0 || code == IntPtr.Zero)
                return (null, Tidy(msg) ?? $"The shader didn't compile (0x{hr:X8}).");
            var bytes = new byte[(int)BlobSize(code)];
            Marshal.Copy(BlobPtr(code), bytes, 0, bytes.Length);
            Marshal.Release(code);
            return (bytes, null);
        }
        catch (DllNotFoundException) { return (null, "The Windows shader compiler (d3dcompiler_47.dll) isn't available on this PC."); }
    });

    /// <summary>Error lines like "effect(3,10): error X3004: undeclared identifier 'foo'" → "line 3: undeclared identifier 'foo'".</summary>
    private static string? Tidy(string? msg) => msg == null ? null : string.Join("\n", msg.Split('\n').Select(l =>
    {
        var m = System.Text.RegularExpressions.Regex.Match(l, @"effect\((\d+),\d+(?:-\d+)?\): (?:error|warning) \w+: (.*)");
        return m.Success ? $"line {m.Groups[1].Value}: {m.Groups[2].Value.Trim()}" : l.Trim();
    }).Where(l => l.Length > 0).Take(4));

    /// <summary>Runs the shader on a frame (straight alpha in and out). Null on error.</summary>
    public static BgraFrame? Run(BgraFrame f, string code, double time, double amount, double p1, double p2)
    {
        var (bytes, err) = Compile(code);
        if (bytes == null) { LastError = err; return null; }
        LastError = null;
        try
        {
            var device = CanvasDevice.GetSharedDevice();
            var pre = new byte[f.Data.Length];
            for (int i = 0; i < pre.Length; i += 4)
            {
                int a = f.Data[i + 3];
                pre[i] = (byte)(f.Data[i] * a / 255); pre[i + 1] = (byte)(f.Data[i + 1] * a / 255); pre[i + 2] = (byte)(f.Data[i + 2] * a / 255); pre[i + 3] = (byte)a;
            }
            using var bmp = CanvasBitmap.CreateFromBytes(device, pre, f.Width, f.Height, Windows.Graphics.DirectX.DirectXPixelFormat.B8G8R8A8UIntNormalized, 96, CanvasAlphaMode.Premultiplied);
            using var fx = new PixelShaderEffect(bytes) { Source1 = bmp, Source1Mapping = SamplerCoordinateMapping.Unknown, Source1BorderMode = EffectBorderMode.Hard };
            fx.Properties["time"] = (float)time; fx.Properties["amount"] = (float)amount;
            fx.Properties["param1"] = (float)p1; fx.Properties["param2"] = (float)p2;
            fx.Properties["size"] = new System.Numerics.Vector2(f.Width, f.Height);
            using var target = new CanvasRenderTarget(device, f.Width, f.Height, 96);
            using (var ds = target.CreateDrawingSession()) { ds.Clear(Windows.UI.Color.FromArgb(0, 0, 0, 0)); ds.DrawImage(fx); }
            var outBytes = new byte[f.Data.Length];
            target.GetPixelBytes(outBytes.AsBuffer());
            for (int i = 0; i < outBytes.Length; i += 4)
            {
                int a = outBytes[i + 3];
                if (a is 0 or 255) continue;
                outBytes[i] = (byte)Math.Min(255, outBytes[i] * 255 / a); outBytes[i + 1] = (byte)Math.Min(255, outBytes[i + 1] * 255 / a); outBytes[i + 2] = (byte)Math.Min(255, outBytes[i + 2] * 255 / a);
            }
            return new BgraFrame(f.Width, f.Height, outBytes) { IsOpaque = f.IsOpaque };
        }
        catch (Exception e)
        {
            LastError = e.Message;
            AppLog.Write("Shader: " + e.Message);
            return null;
        }
    }

    public static string? LastError { get; private set; }

    public static void Install() => EffectEngine.ShaderHost = Run;

    // ---- d3dcompiler
    [DllImport("d3dcompiler_47.dll", CharSet = CharSet.Ansi)]
    private static extern int D3DCompile(byte[] src, nuint size, string name, IntPtr defines, IntPtr include, string entry, string target, uint flags1, uint flags2, out IntPtr code, out IntPtr errors);

    // ID3DBlob: IUnknown (3 slots), then GetBufferPointer, GetBufferSize.
    private delegate IntPtr GetPtrFn(IntPtr self);
    private delegate nuint GetSizeFn(IntPtr self);
    private static IntPtr Slot(IntPtr com, int i) => Marshal.ReadIntPtr(Marshal.ReadIntPtr(com), i * IntPtr.Size);
    private static IntPtr BlobPtr(IntPtr blob) => Marshal.GetDelegateForFunctionPointer<GetPtrFn>(Slot(blob, 3))(blob);
    private static nuint BlobSize(IntPtr blob) => Marshal.GetDelegateForFunctionPointer<GetSizeFn>(Slot(blob, 4))(blob);
}
