using FlowCut.Core.Model;

namespace FlowCut.Core.Rendering;

/// <summary>3×3 projective transform (column vectors): (x, y, 1) → (X·w, Y·w, w).</summary>
public readonly record struct Homography(double M00, double M01, double M02, double M10, double M11, double M12, double M20, double M21, double M22)
{
    public (double X, double Y) Apply(double x, double y)
    {
        double w = M20 * x + M21 * y + M22;
        if (Math.Abs(w) < 1e-12) w = 1e-12;
        return ((M00 * x + M01 * y + M02) / w, (M10 * x + M11 * y + M12) / w);
    }

    /// <summary>Depth (w) of a point: positive in front of the camera.</summary>
    public double W(double x, double y) => M20 * x + M21 * y + M22;

    public Homography Invert()
    {
        double a = M00, b = M01, c = M02, d = M10, e = M11, f = M12, g = M20, h = M21, i = M22;
        double A = e * i - f * h, B = -(d * i - f * g), C = d * h - e * g;
        double det = a * A + b * B + c * C;
        if (Math.Abs(det) < 1e-18) return new(0, 0, 0, 0, 0, 0, 0, 0, 1);
        double D = -(b * i - c * h), E = a * i - c * g, F = -(a * h - b * g);
        double G = b * f - c * e, H = -(a * f - c * d), I = a * e - b * d;
        return new(A / det, D / det, G / det, B / det, E / det, H / det, C / det, F / det, I / det);
    }

    /// <summary>Maps the rectangle (0,0)–(w,h) onto a quad (corners clockwise from top-left).</summary>
    public static Homography FromQuad(double w, double h, (double X, double Y) p0, (double X, double Y) p1, (double X, double Y) p2, (double X, double Y) p3)
    {
        // Unit square → quad (Heckbert), then scale the input by 1/w, 1/h.
        double sx = p0.X - p1.X + p2.X - p3.X, sy = p0.Y - p1.Y + p2.Y - p3.Y;
        double a, b, c, d, e, f, g, hh;
        if (Math.Abs(sx) < 1e-12 && Math.Abs(sy) < 1e-12)
        {
            a = p1.X - p0.X; b = p2.X - p1.X; c = p0.X; d = p1.Y - p0.Y; e = p2.Y - p1.Y; f = p0.Y; g = 0; hh = 0;
        }
        else
        {
            double dx1 = p1.X - p2.X, dx2 = p3.X - p2.X, dy1 = p1.Y - p2.Y, dy2 = p3.Y - p2.Y;
            double den = dx1 * dy2 - dx2 * dy1;
            if (Math.Abs(den) < 1e-12) den = 1e-12;
            g = (sx * dy2 - dx2 * sy) / den; hh = (dx1 * sy - sx * dy1) / den;
            a = p1.X - p0.X + g * p1.X; b = p3.X - p0.X + hh * p3.X; c = p0.X;
            d = p1.Y - p0.Y + g * p1.Y; e = p3.Y - p0.Y + hh * p3.Y; f = p0.Y;
        }
        return new Homography(a / w, b / h, c, d / w, e / h, f, g / w, hh / h, 1);
    }

    /// <summary>Scales the output by k and the input by (sx, sy): S(k) · this · S(sx, sy).</summary>
    public Homography Scaled(double k, double sx, double sy) =>
        new(M00 * k * sx, M01 * k * sy, M02 * k, M10 * k * sx, M11 * k * sy, M12 * k, M20 * sx, M21 * sy, M22);
}

/// <summary>The virtual camera for 3D layers: position, orientation, zoom (focal length in pixels) and depth of field.</summary>
public sealed record CameraState(double[] View, double Zoom, double Focus, double Aperture)
{
    /// <summary>The topmost camera clip at time t, or the default camera (which shows 3D layers at Z = 0 exactly as 2D).</summary>
    public static CameraState For(Sequence seq, long t)
    {
        double W = seq.Width, H = seq.Height, defZoom = Math.Round(W * 1.3889, 1); // ≈ 50 mm lens, like After Effects
        Clip? cam = null;
        foreach (var tr in seq.VideoTracks)
            if (!tr.Hidden && tr.ClipAt(t) is { Kind: ClipKind.Camera } c) cam = c; // later tracks are on top
        if (cam == null) return new CameraState(Mat.Inverse(Mat.Translate(W / 2, H / 2, -defZoom)), defZoom, defZoom, 0);
        long lt = Math.Clamp(t - cam.Start, 0, Math.Max(0, cam.Duration - 1));
        double V(string p) => Animation.Value(cam, p, lt);
        double zoom = V(Prop.Zoom) > 1 ? V(Prop.Zoom) : defZoom;
        var world = Mat.Mul(Mat.Translate(W / 2 + V(Prop.X), H / 2 + V(Prop.Y), -zoom + V(Prop.Z)),
            Mat.Mul(Mat.RotY(V(Prop.RotationY)), Mat.Mul(Mat.RotX(V(Prop.RotationX)), Mat.RotZ(V(Prop.Rotation)))));
        return new CameraState(Mat.Inverse(world), zoom, V(Prop.Focus) > 1 ? V(Prop.Focus) : zoom, Math.Max(0, V(Prop.Aperture)));
    }

    /// <summary>
    /// Projects a layer's plane (content units) to canvas pixels. Returns null when the layer is behind the camera.
    /// Depth is the camera distance of the layer's anchor point.
    /// </summary>
    public (Homography H, double Depth)? Project(Sequence seq, double[] layerWorld, double cw, double ch, double ax, double ay)
    {
        var a = Mat.Mul(View, layerWorld);
        double W2 = seq.Width / 2.0, H2 = seq.Height / 2.0, z = Zoom;
        var h = new Homography(
            z * a[0] + W2 * a[8], z * a[1] + W2 * a[9], z * a[3] + W2 * a[11],
            z * a[4] + H2 * a[8], z * a[5] + H2 * a[9], z * a[7] + H2 * a[11],
            a[8], a[9], a[11]);
        foreach (var (u, v) in new[] { (0.0, 0.0), (cw, 0.0), (cw, ch), (0.0, ch) })
            if (h.W(u, v) < 1) return null; // (part of) the layer is behind the camera
        return (h, h.W(ax, ay));
    }
}

/// <summary>Row-major 4×4 matrices for column vectors.</summary>
public static class Mat
{
    public static double[] Identity() => new double[] { 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1 };
    public static double[] Translate(double x, double y, double z) => new double[] { 1, 0, 0, x, 0, 1, 0, y, 0, 0, 1, z, 0, 0, 0, 1 };
    public static double[] Scale(double x, double y, double z) => new double[] { x, 0, 0, 0, 0, y, 0, 0, 0, 0, z, 0, 0, 0, 0, 1 };
    private static (double C, double S) CS(double deg) { double r = deg * Math.PI / 180; return (Math.Cos(r), Math.Sin(r)); }
    /// <summary>Same direction as 2D rotation (clockwise on screen, y down).</summary>
    public static double[] RotZ(double deg) { var (c, s) = CS(deg); return new double[] { c, -s, 0, 0, s, c, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1 }; }
    public static double[] RotX(double deg) { var (c, s) = CS(deg); return new double[] { 1, 0, 0, 0, 0, c, -s, 0, 0, s, c, 0, 0, 0, 0, 1 }; }
    public static double[] RotY(double deg) { var (c, s) = CS(deg); return new double[] { c, 0, s, 0, 0, 1, 0, 0, -s, 0, c, 0, 0, 0, 0, 1 }; }

    public static double[] Mul(double[] a, double[] b)
    {
        var r = new double[16];
        for (int i = 0; i < 4; i++)
            for (int j = 0; j < 4; j++)
                r[i * 4 + j] = a[i * 4] * b[j] + a[i * 4 + 1] * b[4 + j] + a[i * 4 + 2] * b[8 + j] + a[i * 4 + 3] * b[12 + j];
        return r;
    }

    /// <summary>Inverse of a rigid transform (rotation + translation).</summary>
    public static double[] Inverse(double[] m)
    {
        var r = Identity();
        for (int i = 0; i < 3; i++) for (int j = 0; j < 3; j++) r[i * 4 + j] = m[j * 4 + i];
        for (int i = 0; i < 3; i++) r[i * 4 + 3] = -(r[i * 4] * m[3] + r[i * 4 + 1] * m[7] + r[i * 4 + 2] * m[11]);
        return r;
    }
}
