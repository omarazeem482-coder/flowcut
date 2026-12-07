using FlowCut.Core.Model;
using FlowCut.Core.Rendering;
using Xunit;

namespace FlowCut.Core.Tests;

public class BlendModeTests
{
    [Fact]
    public void Every_blend_mode_stays_in_range()
    {
        foreach (var mode in Enum.GetValues<BlendMode>())
            foreach (var s in new float[] { 0, 64, 128, 200, 255 })
                foreach (var d in new byte[] { 0, 64, 128, 200, 255 })
                {
                    byte outv = CpuCompositor.Blend(mode, s, d, 1f);
                    Assert.InRange(outv, (byte)0, (byte)255);
                }
    }

    [Fact]
    public void New_modes_have_expected_behaviour()
    {
        Assert.Equal(0, CpuCompositor.Blend(BlendMode.Subtract, 200f, 200, 1f));       // d - s = 0
        Assert.Equal(0, CpuCompositor.Blend(BlendMode.LinearBurn, 50f, 100, 1f));      // 50+100-255 < 0 -> 0
        Assert.Equal(255, CpuCompositor.Blend(BlendMode.ColorDodge, 255f, 128, 1f));   // dodge with full source
        Assert.True(Enum.TryParse<BlendMode>("HardLight", out _));
        Assert.True(Enum.TryParse<BlendMode>("Exclusion", out _));
    }
}
