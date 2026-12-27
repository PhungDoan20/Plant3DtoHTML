using Plant3DtoHTML.Core.Links;

namespace Plant3DtoHTML.Core.Models;

public readonly record struct Vec3d(double X, double Y, double Z)
{
    public static readonly Vec3d Zero = new(0, 0, 0);

    public double Length => Math.Sqrt(X * X + Y * Y + Z * Z);

    public double DistanceTo(Vec3d other)
    {
        double dx = X - other.X;
        double dy = Y - other.Y;
        double dz = Z - other.Z;
        return Math.Sqrt(dx * dx + dy * dy + dz * dz);
    }

    public Vec3d Normalized()
    {
        double len = Length;
        return len > 1e-12 ? new Vec3d(X / len, Y / len, Z / len) : Zero;
    }

    public static Vec3d operator +(Vec3d a, Vec3d b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public static Vec3d operator -(Vec3d a, Vec3d b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
    public static Vec3d operator *(Vec3d a, double s) => new(a.X * s, a.Y * s, a.Z * s);
}

public readonly record struct Vec3f(float X, float Y, float Z)
{
    public static readonly Vec3f Zero = new(0f, 0f, 0f);
    public float Length => MathF.Sqrt(X * X + Y * Y + Z * Z);
}

public struct BBox3d
{
    public double MinX;
    public double MinY;
    public double MinZ;
    public double MaxX;
    public double MaxY;
    public double MaxZ;

    public static BBox3d CreateEmpty() => new()
    {
        MinX = double.PositiveInfinity,
        MinY = double.PositiveInfinity,
        MinZ = double.PositiveInfinity,
        MaxX = double.NegativeInfinity,
        MaxY = double.NegativeInfinity,
        MaxZ = double.NegativeInfinity
    };

    public readonly bool IsValid =>
        !double.IsInfinity(MinX) && !double.IsNaN(MinX) && MaxX >= MinX;

    public void Expand(double x, double y, double z)
    {
        if (double.IsNaN(x) || double.IsNaN(y) || double.IsNaN(z) ||
            double.IsInfinity(x) || double.IsInfinity(y) || double.IsInfinity(z))
            return;

        if (x < MinX) MinX = x;
        if (y < MinY) MinY = y;
        if (z < MinZ) MinZ = z;
        if (x > MaxX) MaxX = x;
        if (y > MaxY) MaxY = y;
        if (z > MaxZ) MaxZ = z;
    }

    public void Expand(Vec3d pt) => Expand(pt.X, pt.Y, pt.Z);

    public void Merge(in BBox3d other)
    {
        if (!other.IsValid) return;
        Expand(other.MinX, other.MinY, other.MinZ);
        Expand(other.MaxX, other.MaxY, other.MaxZ);
    }

    public readonly Vec3d Center => IsValid
        ? new Vec3d((MinX + MaxX) * 0.5, (MinY + MaxY) * 0.5, (MinZ + MaxZ) * 0.5)
        : Vec3d.Zero;
}

/// <summary>
/// Row-major 3x4 affine transformation matrix:
/// [ M00 M01 M02 Tx ]
/// [ M10 M11 M12 Ty ]
/// [ M20 M21 M22 Tz ]
/// Maps directly to Three.js Matrix4.set(M00, M01, M02, Tx, M10, M11, M12, Ty, M20, M21, M22, Tz, 0, 0, 0, 1).
/// </summary>
public readonly struct Matrix4x3f
{
    public readonly float M00, M01, M02, Tx;
    public readonly float M10, M11, M12, Ty;
    public readonly float M20, M21, M22, Tz;

    public Matrix4x3f(
        float m00, float m01, float m02, float tx,
        float m10, float m11, float m12, float ty,
        float m20, float m21, float m22, float tz)
    {
        M00 = m00; M01 = m01; M02 = m02; Tx = tx;
        M10 = m10; M11 = m11; M12 = m12; Ty = ty;
        M20 = m20; M21 = m21; M22 = m22; Tz = tz;
    }

    public static readonly Matrix4x3f Identity = new(
        1, 0, 0, 0,
        0, 1, 0, 0,
        0, 0, 1, 0);

    public float Determinant3x3() =>
        M00 * (M11 * M22 - M12 * M21) -
        M01 * (M10 * M22 - M12 * M20) +
        M02 * (M10 * M21 - M11 * M20);

    public Vec3f TransformPoint(float x, float y, float z) => new(
        M00 * x + M01 * y + M02 * z + Tx,
        M10 * x + M11 * y + M12 * z + Ty,
        M20 * x + M21 * y + M22 * z + Tz);

    public Vec3f TransformDirection(float x, float y, float z) => new(
        M00 * x + M01 * y + M02 * z,
        M10 * x + M11 * y + M12 * z,
        M20 * x + M21 * y + M22 * z);
}

public sealed class RawMesh
{
    /// <summary>XYZ positions (length = VertexCount * 3).</summary>
    public float[] Positions { get; set; } = Array.Empty<float>();

    /// <summary>Optional XYZ normals (length = VertexCount * 3).</summary>
    public float[]? Normals { get; set; }

    /// <summary>Triangle indices (length = TriangleCount * 3).</summary>
    public int[] Indices { get; set; } = Array.Empty<int>();

    public int VertexCount => Positions.Length / 3;
    public int TriangleCount => Indices.Length / 3;
    public bool IsEmpty => VertexCount < 3 || TriangleCount < 1;
}

public sealed class ComponentRecord
{
    /// <summary>1-based unique component identifier (1..N).</summary>
    public int CompId { get; set; }
    public string SourceModel { get; set; } = "Current Drawing";
    public string Category { get; set; } = "Piping";
    public string LineNumber { get; set; } = "Unassigned";
    public string Size { get; set; } = "";
    public string Spec { get; set; } = "";
    public string Service { get; set; } = "";
    public string PartType { get; set; } = "Part";
    public string Tag { get; set; } = "";
    public string Layer { get; set; } = "0";
    public uint ColorRgb { get; set; } = 0x7FA8C9;

    /// <summary>Bounding box in CAD world source units (Easting X, Northing Y, Elevation Z).</summary>
    public BBox3d WorldBBoxCad { get; set; } = BBox3d.CreateEmpty();

    /// <summary>Bounding box in WebGL local meters (recentered, Y-up).</summary>
    public float[] WebGlBBoxMeters { get; set; } = new float[6];

    /// <summary>Center of Pipe elevation in CAD source units (NaN if N/A).</summary>
    public double CopElevation { get; set; } = double.NaN;

    /// <summary>Bottom of Pipe elevation in CAD source units (NaN if N/A).</summary>
    public double BopElevation { get; set; } = double.NaN;

    /// <summary>Top of Pipe elevation in CAD source units (NaN if N/A).</summary>
    public double TopElevation { get; set; } = double.NaN;

    /// <summary>Pipe centerline length in CAD source units (NaN if N/A).</summary>
    public double PipeLength { get; set; } = double.NaN;

    public Dictionary<string, string> Properties { get; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class ParametricPipeRecord
{
    public int CompId { get; set; }
    public Vec3d StartCad { get; set; }
    public Vec3d EndCad { get; set; }
    public double OuterRadiusCad { get; set; }
    public double InsulationRadiusCad { get; set; }
}

public sealed class CandidatePartGeometry
{
    public int CompId { get; set; }
    /// <summary>
    /// Optional explicit symbol/block key (e.g., "DB0:SYM:104F").
    /// When null, deduplicator falls back to geometric signature hashing if LocalMeshCad has a placement transform,
    /// or attempts local-centroid extraction.
    /// </summary>
    public string? ExplicitPrototypeKey { get; set; }

    /// <summary>
    /// Mesh in local prototype CAD coordinates (if TransformCadRowMajor4x4 != null) or CAD world coordinates (if null).
    /// </summary>
    public RawMesh MeshCad { get; set; } = new();

    /// <summary>
    /// Optional 4x4 row-major CAD transform mapping local prototype coordinates to CAD world coordinates.
    /// </summary>
    public double[]? TransformCadRowMajor4x4 { get; set; }
}

public sealed class RawSceneData
{
    public string ModelTitle { get; set; } = "Plant 3D Model";
    public DrawingUnit SourceUnit { get; set; } = DrawingUnit.Millimeters;
    public double MetersPerUnit { get; set; } = 0.001;
    public List<ComponentRecord> Components { get; } = new();
    public List<ParametricPipeRecord> Pipes { get; } = new();
    public List<CandidatePartGeometry> PartGeometries { get; } = new();
    public List<CandidatePartGeometry> InsulationPartGeometries { get; } = new();
    public int SkippedProxies { get; set; }
    public List<string> Warnings { get; } = new();
    public DwgSourceLinkMetadata? SourceLink { get; set; }
}

/// <summary>
/// Normalized WebGL Y-up parametric pipe (recentered in meters).
/// </summary>
public readonly record struct CompiledPipe(
    int CompId,
    Vec3f StartGl,
    Vec3f EndGl,
    float OuterRadiusMeters,
    float InsulationRadiusMeters);

/// <summary>
/// Deduplicated prototype mesh in WebGL Y-up local meters with octahedral-encoded normals.
/// </summary>
public sealed class CompiledPrototype
{
    public int ProtoId { get; set; }
    public float[] Positions { get; set; } = Array.Empty<float>();
    /// <summary>Octahedral-encoded normals: 2 signed bytes (sbyte) per vertex (length = VertexCount * 2).</summary>
    public sbyte[] OctNormals { get; set; } = Array.Empty<sbyte>();
    public int[] Indices { get; set; } = Array.Empty<int>();
    public int VertexCount => Positions.Length / 3;
    public int TriangleCount => Indices.Length / 3;
}

public readonly record struct CompiledInstance(
    int ProtoId,
    int CompId,
    Matrix4x3f TransformGl);

/// <summary>
/// Spatially merged unique geometry batch in WebGL Y-up meters with per-vertex CompId.
/// </summary>
public sealed class CompiledBatch
{
    public int BatchId { get; set; }
    public float[] Positions { get; set; } = Array.Empty<float>();
    public sbyte[] OctNormals { get; set; } = Array.Empty<sbyte>();
    public uint[] VertexCompIds { get; set; } = Array.Empty<uint>();
    public uint[] Indices { get; set; } = Array.Empty<uint>();
    public int VertexCount => Positions.Length / 3;
    public int TriangleCount => Indices.Length / 3;
}

public sealed class CompiledScene
{
    public string ExportId { get; set; } = Guid.NewGuid().ToString("N");
    public string ModelTitle { get; set; } = "Plant 3D Model";
    public DrawingUnit SourceUnit { get; set; } = DrawingUnit.Millimeters;
    public double MetersPerUnit { get; set; } = 0.001;
    public int CylinderSegments { get; set; } = 20;

    /// <summary>Exact double-precision CAD world origin (in source units) subtracted before converting to WebGL meters.</summary>
    public Vec3d WorldOriginCad { get; set; }
    public BBox3d WorldBBoxCad { get; set; }

    public List<ComponentRecord> Components { get; set; } = new();
    public List<CompiledPipe> Pipes { get; set; } = new();
    public List<CompiledPrototype> Prototypes { get; set; } = new();
    public List<CompiledInstance> Instances { get; set; } = new();
    public List<CompiledBatch> Batches { get; set; } = new();

    public List<CompiledPrototype> InsulationPrototypes { get; set; } = new();
    public List<CompiledInstance> InsulationInstances { get; set; } = new();
    public List<CompiledBatch> InsulationBatches { get; set; } = new();

    public int SkippedProxies { get; set; }
    public List<string> Warnings { get; set; } = new();
    public long TotalTriangles { get; set; }
    public DwgSourceLinkMetadata? SourceLink { get; set; }
}
