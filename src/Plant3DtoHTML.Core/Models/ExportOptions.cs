using Plant3DtoHTML.Core.Links;
using Plant3DtoHTML.Core.Packaging;

namespace Plant3DtoHTML.Core.Models;

public enum ExportScope
{
    FullDrawing = 0,
    SelectionOnly = 1,
    ProjectMultiDwg = 2
}

public enum OutputMode
{
    SingleHtml = 0,
    ChunkedFolder = 1,
    AreaPackage = 2,
    DesktopPackage = 3
}

public enum QualityPreset
{
    UltraLight = 0,
    Balanced = 1,
    HighDetail = 2
}

public enum DrawingUnit
{
    Millimeters = 0,
    Meters = 1,
    Inches = 2,
    Feet = 3,
    Centimeters = 4
}

public sealed class ExportOptions
{
    public ExportScope Scope { get; set; } = ExportScope.FullDrawing;
    public OutputMode Mode { get; set; } = OutputMode.SingleHtml;
    public QualityPreset Quality { get; set; } = QualityPreset.Balanced;

    public bool IncludeXrefs { get; set; } = true;
    public HashSet<string>? SelectedXrefNames { get; set; }

    /// <summary>
    /// Selected .dwg file paths when <see cref="Scope"/> is <see cref="ExportScope.ProjectMultiDwg"/>.
    /// </summary>
    public List<string>? SelectedDwgPaths { get; set; }

    /// <summary>
    /// Opt-in flag controlling whether nested XREFs inside each selected .dwg are included
    /// during Project / Multi-DWG Federation (defaults to false for speed and zero duplication).
    /// </summary>
    public bool IncludeXrefsInMultiDwg { get; set; }

    /// <summary>
    /// Optional set of normalized full .dwg paths to skip when traversing nested XREFs,
    /// preventing cross-XREF geometry duplication across federated DWGs.
    /// </summary>
    public HashSet<string>? ExcludedXrefPaths { get; set; }

    public bool IncludeFasteners { get; set; } = false;
    public bool IncludeInsulation { get; set; } = true;
    public bool IncludeGenericAndProxy { get; set; } = true;
    public bool EnableInstancing { get; set; } = true;

    public int ChunkMaxBytes { get; set; } = 3 * 1024 * 1024; // ~3 MB compressed per chunk script
    public int MaxTrianglesPerBatch { get; set; } = 140_000;
    public int MaxTrianglesPerPrototype { get; set; } = 2_500;
    public int MaxTrianglesPerComponent { get; set; } = 15_000;

    public string OutputPath { get; set; } = string.Empty;
    public string ModelTitle { get; set; } = "Plant 3D Model";
    public bool OpenAfterExport { get; set; } = true;

    /// <summary>
    /// Optional password for AES-256-GCM encryption when Mode == OutputMode.DesktopPackage (.p3dview).
    /// Null or empty disables encryption.
    /// </summary>
    public string? EncryptionPassword { get; set; }

    /// <summary>
    /// Embeds read-only source DWG/XREF link metadata into exported output files for change tracking and Refresh.
    /// </summary>
    public bool LinkToSourceDwg { get; set; } = true;

    /// <summary>
    /// Optional locked CAD world origin (in source drawing units) used during DWG Refresh
    /// so existing 3D Pins, Viewpoints, Section Boxes, and Appended packages experience 0.0 mm drift.
    /// </summary>
    public Vec3d? FixedWorldOriginCad { get; set; }

    /// <summary>
    /// Optional explicit source DWG link metadata overriding RawSceneData.SourceLink.
    /// </summary>
    public DwgSourceLinkMetadata? SourceLink { get; set; }

    /// <summary>
    /// Optional preserved review payload JSON (3D Pins, Viewpoints, Redlines) carried forward across Refresh.
    /// </summary>
    public string? PreservedReviewJson { get; set; }

    public long PreservedReviewUpdatedAt { get; set; }
    public int PreservedReviewPinsCount { get; set; }
    public int PreservedReviewViewpointsCount { get; set; }

    /// <summary>
    /// Optional preserved appended .p3dweb packages carried forward across Refresh.
    /// </summary>
    public IReadOnlyList<P3dViewAppendedPackage>? PreservedAppendedPackages { get; set; }

    /// <summary>
    /// Base surface chord deviation in drawing source units for SubDMesh.GetObjectMesh / BRep.
    /// </summary>
    public double GetSurfaceDeviation(double metersPerUnit)
    {
        double devMillimeters = Quality switch
        {
            QualityPreset.UltraLight => 3.5,
            QualityPreset.Balanced => 1.2,
            QualityPreset.HighDetail => 0.35,
            _ => 1.2
        };
        double devMeters = devMillimeters * 0.001;
        return Math.Max(1e-5, devMeters / Math.Max(1e-9, metersPerUnit));
    }

    /// <summary>
    /// Relative surface deviation fraction of entity bounding-box diagonal (adaptive chord tolerance).
    /// </summary>
    public double GetRelativeSurfaceTolerance() => Quality switch
    {
        QualityPreset.UltraLight => 0.008,
        QualityPreset.Balanced => 0.004,
        QualityPreset.HighDetail => 0.0015,
        _ => 0.004
    };

    /// <summary>
    /// Normal angular deviation in DEGREES for AutoCAD MeshFaceterData (which expects degrees 15..40, NOT radians).
    /// </summary>
    public double GetNormalDeviationDegrees() => Quality switch
    {
        QualityPreset.UltraLight => 36.0,
        QualityPreset.Balanced => 24.0,
        QualityPreset.HighDetail => 15.0,
        _ => 24.0
    };

    /// <summary>
    /// Normal angular deviation in RADIANS for BRep Mesh2dControl.AngleTolerance.
    /// </summary>
    public double GetNormalDeviationRadians() => GetNormalDeviationDegrees() * Math.PI / 180.0;

    /// <summary>
    /// Maximum U/V subdivision grid lines per BRep face in MeshFaceterData.
    /// </summary>
    public int GetFaceterMaxGrid() => Quality switch
    {
        QualityPreset.UltraLight => 24,
        QualityPreset.Balanced => 32,
        QualityPreset.HighDetail => 48,
        _ => 32
    };

    public int GetMaxTrianglesPerPrototype()
    {
        if (MaxTrianglesPerPrototype != 2_500) return Math.Max(64, MaxTrianglesPerPrototype);
        return Quality switch
        {
            QualityPreset.UltraLight => 1_200,
            QualityPreset.Balanced => 2_500,
            QualityPreset.HighDetail => 5_000,
            _ => 2_500
        };
    }

    public int GetMaxTrianglesPerComponent()
    {
        if (MaxTrianglesPerComponent != 15_000) return Math.Max(128, MaxTrianglesPerComponent);
        return Quality switch
        {
            QualityPreset.UltraLight => 8_000,
            QualityPreset.Balanced => 15_000,
            QualityPreset.HighDetail => 30_000,
            _ => 15_000
        };
    }

    public int GetCylinderSegments() => Quality switch
    {
        QualityPreset.UltraLight => 12,
        QualityPreset.Balanced => 16,
        QualityPreset.HighDetail => 24,
        _ => 16
    };
}

public sealed class ExportResult
{
    public int TotalComponents { get; set; }
    public int ParametricPipes { get; set; }
    public int InsulatedPipes { get; set; }
    public int InsulatedFittings { get; set; }
    public int UniquePrototypes { get; set; }
    public int InstancedParts { get; set; }
    public int BatchedParts { get; set; }
    public int TotalBatches { get; set; }
    public long TotalTriangles { get; set; }
    public int SkippedProxies { get; set; }
    public long OutputBytes { get; set; }
    public long RawEstimateBytes { get; set; }
    public long ElapsedMs { get; set; }
    public string MainOutputPath { get; set; } = string.Empty;
    public string ExportId { get; set; } = string.Empty;
    public Vec3d WorldOriginCad { get; set; }
    public List<string> Warnings { get; } = new();

    public double CompressionRatio => OutputBytes > 0 ? (double)RawEstimateBytes / OutputBytes : 1.0;
}
