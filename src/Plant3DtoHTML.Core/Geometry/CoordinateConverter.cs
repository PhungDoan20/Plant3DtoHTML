using Plant3DtoHTML.Core.Models;

namespace Plant3DtoHTML.Core.Geometry;

public static class CoordinateConverter
{
    public static double GetMetersPerUnit(DrawingUnit unit) => unit switch
    {
        DrawingUnit.Millimeters => 0.001,
        DrawingUnit.Centimeters => 0.01,
        DrawingUnit.Meters => 1.0,
        DrawingUnit.Inches => 0.0254,
        DrawingUnit.Feet => 0.3048,
        _ => 0.001
    };

    public static string GetUnitShortName(DrawingUnit unit) => unit switch
    {
        DrawingUnit.Millimeters => "mm",
        DrawingUnit.Centimeters => "cm",
        DrawingUnit.Meters => "m",
        DrawingUnit.Inches => "in",
        DrawingUnit.Feet => "ft",
        _ => "mm"
    };

    public static DrawingUnit ParseUnitShortName(string? unitShortName)
    {
        if (string.IsNullOrWhiteSpace(unitShortName))
            return DrawingUnit.Millimeters;

        return unitShortName.Trim().ToLowerInvariant() switch
        {
            "m" or "meter" or "meters" or "metre" or "metres" => DrawingUnit.Meters,
            "cm" or "centimeter" or "centimeters" or "centimetre" or "centimetres" => DrawingUnit.Centimeters,
            "in" or "inch" or "inches" => DrawingUnit.Inches,
            "ft" or "foot" or "feet" => DrawingUnit.Feet,
            _ => DrawingUnit.Millimeters
        };
    }

    /// <summary>
    /// Returns true if a pipe's centerline length matches its straight chord within
    /// max(2 mm, 1.5% of chord), scaled properly to the drawing's source units.
    /// </summary>
    public static bool IsStraightPipeLength(double lengthCad, double chordCad, double metersPerUnit)
    {
        double tolCad = 0.002 / Math.Max(1e-9, metersPerUnit);
        return Math.Abs(lengthCad - chordCad) <= Math.Max(tolCad, chordCad * 0.015);
    }

    /// <summary>
    /// Converts a CAD Z-up point (X=Easting, Y=Northing, Z=Elevation) in source units
    /// to WebGL Y-up coordinates (x=E, y=EL, z=-N) in meters relative to WorldOriginCad.
    /// </summary>
    public static Vec3f CadToWebGlPoint(Vec3d cadPt, Vec3d originCad, double metersPerUnit)
    {
        double dx = (cadPt.X - originCad.X) * metersPerUnit;
        double dy = (cadPt.Y - originCad.Y) * metersPerUnit;
        double dz = (cadPt.Z - originCad.Z) * metersPerUnit;
        return new Vec3f(
            QuantizeMeters((float)dx),
            QuantizeMeters((float)dz),
            QuantizeMeters((float)(-dy)));
    }

    /// <summary>
    /// Converts a local prototype CAD point (no origin subtraction) to WebGL Y-up meters.
    /// Deliberately unquantized so scaled block/instance matrices do not amplify rounding error.
    /// </summary>
    public static Vec3f CadLocalToWebGlMeters(double x, double y, double z, double metersPerUnit)
    {
        return new Vec3f(
            (float)(x * metersPerUnit),
            (float)(z * metersPerUnit),
            (float)(-y * metersPerUnit));
    }

    /// <summary>
    /// Converts a CAD Z-up direction/normal vector to WebGL Y-up direction vector.
    /// </summary>
    public static Vec3f CadToWebGlDirection(double nx, double ny, double nz)
    {
        double len = Math.Sqrt(nx * nx + ny * ny + nz * nz);
        if (len < 1e-12) return new Vec3f(0f, 1f, 0f);
        return new Vec3f((float)(nx / len), (float)(nz / len), (float)(-ny / len));
    }

    /// <summary>
    /// Inverse mapping: WebGL Y-up meters back to CAD Z-up world coordinates in source units.
    /// </summary>
    public static Vec3d WebGlToCadPoint(Vec3f glPt, Vec3d originCad, double metersPerUnit)
    {
        double invScale = 1.0 / Math.Max(1e-12, metersPerUnit);
        double cadX = originCad.X + glPt.X * invScale;
        double cadY = originCad.Y - glPt.Z * invScale;
        double cadZ = originCad.Z + glPt.Y * invScale;
        return new Vec3d(cadX, cadY, cadZ);
    }

    /// <summary>
    /// Converts a row-major 4x4 CAD transform matrix into a WebGL Y-up 3x4 affine matrix:
    /// A_gl = R * A_cad * R^T,  t_gl = s * R * (t_cad - origin_cad)
    /// where R = [1 0 0; 0 0 1; 0 -1 0].
    /// </summary>
    public static Matrix4x3f CadTransformToWebGl(double[] mCad4x4, Vec3d originCad, double metersPerUnit)
    {
        // Row-major CAD 3x3:
        double a00 = mCad4x4[0], a01 = mCad4x4[1], a02 = mCad4x4[2], tx = mCad4x4[3];
        double a10 = mCad4x4[4], a11 = mCad4x4[5], a12 = mCad4x4[6], ty = mCad4x4[7];
        double a20 = mCad4x4[8], a21 = mCad4x4[9], a22 = mCad4x4[10], tz = mCad4x4[11];

        // R * A * R^T where R maps (0,1,2) -> (0, 2, -1):
        // Row 0 of R*A*R^T: (a00, a02, -a01)
        // Row 1 of R*A*R^T: (a20, a22, -a21)
        // Row 2 of R*A*R^T: (-a10, -a12, a11)
        float m00 = (float)a00;
        float m01 = (float)a02;
        float m02 = (float)(-a01);

        float m10 = (float)a20;
        float m11 = (float)a22;
        float m12 = (float)(-a21);

        float m20 = (float)(-a10);
        float m21 = (float)(-a12);
        float m22 = (float)a11;

        Vec3f tGl = CadToWebGlPoint(new Vec3d(tx, ty, tz), originCad, metersPerUnit);

        return new Matrix4x3f(
            m00, m01, m02, tGl.X,
            m10, m11, m12, tGl.Y,
            m20, m21, m22, tGl.Z);
    }

    /// <summary>
    /// Rounds meter coordinates to 0.1 mm (0.0001 m) to improve GZip compression ratio
    /// without losing sub-millimeter engineering precision.
    /// </summary>
    public static float QuantizeMeters(float meters) =>
        MathF.Round(meters * 10000f) * 0.0001f;

    /// <summary>
    /// Octahedral normal encoding into 2 signed bytes (-127..127).
    /// </summary>
    public static (sbyte X, sbyte Y) OctEncodeNormal(float nx, float ny, float nz)
    {
        float len = MathF.Sqrt(nx * nx + ny * ny + nz * nz);
        if (len < 1e-8f) return (0, 127);
        nx /= len;
        ny /= len;
        nz /= len;

        float invL1 = 1.0f / (MathF.Abs(nx) + MathF.Abs(ny) + MathF.Abs(nz));
        float ox = nx * invL1;
        float oy = ny * invL1;

        if (nz < 0f)
        {
            float tx = (1.0f - MathF.Abs(oy)) * (ox >= 0f ? 1.0f : -1.0f);
            float ty = (1.0f - MathF.Abs(ox)) * (oy >= 0f ? 1.0f : -1.0f);
            ox = tx;
            oy = ty;
        }

        sbyte bx = (sbyte)Math.Clamp((int)MathF.Round(ox * 127f), -127, 127);
        sbyte by = (sbyte)Math.Clamp((int)MathF.Round(oy * 127f), -127, 127);
        return (bx, by);
    }

    public static Vec3f OctDecodeNormal(sbyte bx, sbyte by)
    {
        float ox = bx / 127.0f;
        float oy = by / 127.0f;
        float nz = 1.0f - MathF.Abs(ox) - MathF.Abs(oy);
        if (nz < 0f)
        {
            float tx = (1.0f - MathF.Abs(oy)) * (ox >= 0f ? 1.0f : -1.0f);
            float ty = (1.0f - MathF.Abs(ox)) * (oy >= 0f ? 1.0f : -1.0f);
            ox = tx;
            oy = ty;
        }
        float len = MathF.Sqrt(ox * ox + oy * oy + nz * nz);
        return len > 1e-8f ? new Vec3f(ox / len, oy / len, nz / len) : new Vec3f(0f, 1f, 0f);
    }
}
