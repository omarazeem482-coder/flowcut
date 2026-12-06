namespace FlowCut.Core.Model;

/// <summary>
/// A single scene light for 3D layers. It shades each 3D layer by how much it faces the light (so layers
/// brighten and darken as they rotate), and drives the direction of cast shadows.
/// </summary>
public sealed class SceneLight
{
    public bool Enabled { get; set; }
    /// <summary>Horizontal direction of the light, degrees (0 = from the front/camera, 90 = from the right).</summary>
    public double Azimuth { get; set; } = 35;
    /// <summary>Height of the light, degrees (0 = level, 90 = straight above).</summary>
    public double Elevation { get; set; } = 35;
    /// <summary>Strength of the directional light (0 = flat/ambient only, 1 = normal).</summary>
    public double Intensity { get; set; } = 0.8;
    /// <summary>Base light everywhere, so nothing goes fully black (0..1).</summary>
    public double Ambient { get; set; } = 0.6;

    public SceneLight Clone() => (SceneLight)MemberwiseClone();
}

public static class Lighting
{
    private static double Rad(double deg) => deg * Math.PI / 180;

    /// <summary>Unit direction from a surface toward the light.</summary>
    public static (double X, double Y, double Z) Direction(SceneLight light)
    {
        double az = Rad(light.Azimuth), el = Rad(light.Elevation);
        return (Math.Sin(az) * Math.Cos(el), Math.Sin(el), Math.Cos(az) * Math.Cos(el));
    }

    /// <summary>
    /// Brightness multiplier for a flat 3D layer rotated by <paramref name="rotXDeg"/> / <paramref name="rotYDeg"/>.
    /// 1 = unchanged. Facing the light is brightest; edge-on is dimmest (down to the ambient level).
    /// </summary>
    public static double Shade(double rotXDeg, double rotYDeg, SceneLight light)
    {
        if (!light.Enabled) return 1.0;
        double rx = Rad(rotXDeg), ry = Rad(rotYDeg);
        // Layer normal: (0,0,1) rotated by RotX then RotY.
        double nx = Math.Cos(rx) * Math.Sin(ry), ny = -Math.Sin(rx), nz = Math.Cos(rx) * Math.Cos(ry);
        var (lx, ly, lz) = Direction(light);
        double facing = Math.Abs(nx * lx + ny * ly + nz * lz); // both faces of a flat card catch light
        return Math.Clamp(light.Ambient + light.Intensity * facing, 0.05, 2.0);
    }

    /// <summary>Exposure in stops that produces the shade multiplier (for the ColorCorrect effect).</summary>
    public static double ShadeStops(double rotXDeg, double rotYDeg, SceneLight light) =>
        Math.Log2(Shade(rotXDeg, rotYDeg, light));

    /// <summary>Cast-shadow direction (degrees) and length for a layer, from the light. Shadow falls away from the light.</summary>
    public static (double Angle, double Distance) Shadow(SceneLight light, double depth)
    {
        double angle = (light.Azimuth + 180) % 360;                       // opposite the light, horizontally
        double lengthFromHeight = 1 - Math.Sin(Rad(Math.Clamp(light.Elevation, 0, 89))); // lower light = longer shadow
        double distance = (14 + 46 * lengthFromHeight) * (1 + depth / 2000.0);
        return (angle, Math.Clamp(distance, 2, 300));
    }
}
