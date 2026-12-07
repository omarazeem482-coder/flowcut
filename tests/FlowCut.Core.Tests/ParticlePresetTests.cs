using FlowCut.Core.Model;
using FlowCut.Core.Rendering;
using FlowCut.Core.Time;
using Xunit;

namespace FlowCut.Core.Tests;

public class ParticlePresetTests
{
    [Fact]
    public void Every_preset_renders_without_error_and_emits_pixels()
    {
        foreach (var preset in Enum.GetValues<ParticlePreset>())
        {
            var layer = new ParticleLayer { Preset = preset, Rate = 160, Size = 1, Speed = 1, Seed = 3 };
            var f = ParticleRenderer.Render(layer, 320, 180, 1.0, Flicks.FromSeconds(1.5));
            long lit = 0;
            for (int y = 0; y < 180; y++)
                for (int x = 0; x < 320; x++)
                    if ((f.GetPixel(x, y) & 0xFF) > 0) lit++;
            Assert.True(lit > 0, $"{preset} produced no visible particles");
        }
    }

    [Fact]
    public void New_presets_exist()
    {
        foreach (var name in new[] { "Rain", "Fire", "Smoke", "Stars", "Leaves", "Embers" })
            Assert.True(Enum.TryParse<ParticlePreset>(name, out _));
    }
}
