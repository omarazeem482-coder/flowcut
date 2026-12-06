using FlowCut.Core.Editing;
using FlowCut.Core.Model;
using FlowCut.Core.Rendering;
using Xunit;
using static FlowCut.Core.Tests.TestUtil;

namespace FlowCut.Core.Tests;

public class MaskShapeTests
{
    static uint A(BgraFrame f, int x, int y) => f.GetPixel(x, y) & 0xFF;

    static BgraFrame RenderWithMask(MaskShape shape)
    {
        var s = new EditorSession();
        s.SetCanvas(100, 100);
        var c = s.AddGenerated(ClipKind.Solid, 0, x => x.SolidColor = "#FFFFFF", S(1))!;
        s.Sequence.Find(c.Id)!.Value.Clip.Masks.Add(new Mask { Shape = shape, X = 0.1, Y = 0.1, W = 0.8, H = 0.8, Feather = 2 });
        return new FrameRenderer(new SolidFrameSource(_ => 0), new CpuCompositor()).Render(s.Snapshot(), 0, 100, 100);
    }

    [Theory]
    [InlineData(MaskShape.Ellipse)]
    [InlineData(MaskShape.Diamond)]
    [InlineData(MaskShape.Triangle)]
    [InlineData(MaskShape.Heart)]
    [InlineData(MaskShape.Star)]
    public void Shape_shows_the_centre_and_hides_the_corners(MaskShape shape)
    {
        var f = RenderWithMask(shape);
        Assert.True(A(f, 50, 55) > 200, $"{shape}: centre should be visible");
        Assert.True(A(f, 5, 5) < 40, $"{shape}: top-left corner should be hidden");
        Assert.True(A(f, 95, 95) < 40, $"{shape}: bottom-right corner should be hidden");
    }

    [Fact]
    public void Triangle_hides_top_corners_but_shows_near_the_base()
    {
        var f = RenderWithMask(MaskShape.Triangle);
        Assert.True(A(f, 12, 12) < 40);   // top-left corner outside the triangle
        Assert.True(A(f, 50, 85) > 150);  // near the base, under the apex
    }

    [Fact]
    public void Masks_survive_save_and_load()
    {
        var s = Session(Image());
        var clip = s.AddToTimeline(s.Project.Media[0].Id)!;
        s.Sequence.Find(clip.Id)!.Value.Clip.Masks.Add(new Mask { Shape = MaskShape.Star });
        var q = FlowCut.Core.Persistence.ProjectSerializer.Deserialize(FlowCut.Core.Persistence.ProjectSerializer.Serialize(s.Project));
        Assert.Equal(MaskShape.Star, q.Sequence.Tracks.SelectMany(t => t.Clips).First(c => c.Masks.Count > 0).Masks[0].Shape);
    }
}
