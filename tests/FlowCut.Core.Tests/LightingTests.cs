using FlowCut.Core.Model;
using Xunit;

namespace FlowCut.Core.Tests;

public class LightingTests
{
    static SceneLight On() => new() { Enabled = true, Azimuth = 0, Elevation = 0, Intensity = 0.8, Ambient = 0.5 };

    [Fact]
    public void Disabled_light_never_shades()
    {
        Assert.Equal(1.0, Lighting.Shade(45, 60, new SceneLight { Enabled = false }), 6);
    }

    [Fact]
    public void Facing_the_light_is_brighter_than_edge_on()
    {
        var l = On(); // light from the front (az 0, el 0)
        double facing = Lighting.Shade(0, 0, l);   // layer faces the camera/light
        double edge = Lighting.Shade(0, 90, l);    // layer turned edge-on
        Assert.True(facing > edge);
        Assert.InRange(facing, 1.29, 1.31);        // ambient 0.5 + intensity 0.8 * 1
        Assert.InRange(edge, 0.49, 0.56);          // ~ambient only
    }

    [Fact]
    public void Shade_stays_in_range_for_all_orientations()
    {
        var l = new SceneLight { Enabled = true, Azimuth = 40, Elevation = 30, Intensity = 1.5, Ambient = 0.3 };
        for (int rx = -180; rx <= 180; rx += 15)
            for (int ry = -180; ry <= 180; ry += 15)
            {
                double s = Lighting.Shade(rx, ry, l);
                Assert.InRange(s, 0.05, 2.0);
            }
    }

    [Fact]
    public void Shadow_falls_away_from_the_light()
    {
        var (angle, dist) = Lighting.Shadow(new SceneLight { Azimuth = 90, Elevation = 30 }, 0);
        Assert.Equal(270, angle, 3);               // light from the right → shadow to the left
        Assert.InRange(dist, 2, 300);
    }

    [Fact]
    public void Lower_light_casts_a_longer_shadow()
    {
        var low = Lighting.Shadow(new SceneLight { Azimuth = 0, Elevation = 5 }, 0).Distance;
        var high = Lighting.Shadow(new SceneLight { Azimuth = 0, Elevation = 80 }, 0).Distance;
        Assert.True(low > high);
    }

    [Fact]
    public void Light_and_cast_shadow_round_trip()
    {
        var s = TestUtil.Session(TestUtil.Image());
        var clip = s.AddToTimeline(s.Project.Media[0].Id)!;
        s.SetLight("test", l => { l.Enabled = true; l.Azimuth = 50; });
        s.SetCastShadow(clip.Id, true);
        var q = FlowCut.Core.Persistence.ProjectSerializer.Deserialize(FlowCut.Core.Persistence.ProjectSerializer.Serialize(s.Project));
        Assert.True(q.Sequence.Light.Enabled);
        Assert.Equal(50, q.Sequence.Light.Azimuth);
        Assert.True(q.Sequence.Tracks.SelectMany(t => t.Clips).First(c => c.Id == clip.Id).CastShadow);
    }
}
