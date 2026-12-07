using FlowCut.Core.Model;
using FlowCut.Core.Rendering;
using Xunit;

namespace FlowCut.Core.Tests;

public class ShapeTypeTests
{
    static long Filled(BgraFrame f)
    {
        long n = 0;
        for (int y = 0; y < f.Height; y++)
            for (int x = 0; x < f.Width; x++)
                if ((f.GetPixel(x, y) & 0xFF) > 0) n++;
        return n;
    }

    [Fact]
    public void Heart_and_arrow_render_solid_shapes()
    {
        foreach (var type in new[] { ShapeType.Heart, ShapeType.Arrow })
        {
            var s = new ShapeLayer { Type = type, Width = 300, Height = 300, Fill = "#FF3366" };
            var f = ShapeRasterizer.Render(s, 400, 400, 1.0, 0, 1);
            long filled = Filled(f);
            Assert.InRange(filled, 2000, 160000); // a real filled region, not empty or the whole frame
        }
    }

    [Fact]
    public void Heart_is_centered_and_leaves_corners_empty()
    {
        var s = new ShapeLayer { Type = ShapeType.Heart, Width = 300, Height = 300, Fill = "#FF3366" };
        var f = ShapeRasterizer.Render(s, 400, 400, 1.0, 0, 1);
        Assert.True((f.GetPixel(200, 170) & 0xFF) > 0);  // upper-middle of the heart is filled
        Assert.True((f.GetPixel(5, 5) & 0xFF) == 0);     // corner empty
    }

    [Fact]
    public void New_shape_types_exist()
    {
        Assert.True(Enum.TryParse<ShapeType>("Heart", out _));
        Assert.True(Enum.TryParse<ShapeType>("Arrow", out _));
    }
}
