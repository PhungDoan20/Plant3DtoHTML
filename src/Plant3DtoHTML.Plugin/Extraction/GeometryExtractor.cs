using System.IO;
using Autodesk.AutoCAD.BoundaryRepresentation;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.ProcessPower.PnP3dObjects;
using Autodesk.ProcessPower.PnP3dStructureObjects;
using Plant3DtoHTML.Core.Geometry;
using Plant3DtoHTML.Core.Models;
using AcDbRegion = Autodesk.AutoCAD.DatabaseServices.Region;
using AcDbSurface = Autodesk.AutoCAD.DatabaseServices.Surface;

namespace Plant3DtoHTML.Plugin.Extraction;

public sealed class GeometryExtractor
{
    private readonly ExportOptions _options;
    private readonly double _metersPerUnit;
    private readonly double _backOffsetCad;
    private readonly double _baseSurfDev;
    private readonly double _relSurfTol;
    private readonly double _normDevDegrees;
    private readonly double _normDevRadians;
    private readonly ushort _maxGrid;
    private readonly int _maxTrianglesPerPrototype;
    private readonly int _maxTrianglesPerComponent;
    private readonly MeshFaceterData _defaultFaceterData;
    private readonly Dictionary<string, RawMesh?> _symbolMeshCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RawMesh?> _insulationMeshCache = new(StringComparer.Ordinal);

    public int SkippedProxiesCount { get; private set; }

    public GeometryExtractor(ExportOptions options, double metersPerUnit)
    {
        _options = options;
        _metersPerUnit = metersPerUnit;
        // 0.2 mm in CAD drawing units (2x the 0.1 mm meter quantization step so double-sided faces never z-fight)
        _backOffsetCad = 0.0002 / Math.Max(1e-9, metersPerUnit);

        _baseSurfDev = options.GetSurfaceDeviation(metersPerUnit);
        _relSurfTol = options.GetRelativeSurfaceTolerance();
        _normDevDegrees = options.GetNormalDeviationDegrees();
        _normDevRadians = options.GetNormalDeviationRadians();
        _maxGrid = (ushort)Math.Clamp(options.GetFaceterMaxGrid(), 4, ushort.MaxValue);
        _maxTrianglesPerPrototype = options.GetMaxTrianglesPerPrototype();
        _maxTrianglesPerComponent = options.GetMaxTrianglesPerComponent();

        // IMPORTANT: AutoCAD MeshFaceterData's 2nd parameter (faceterDevNormal) is in DEGREES (15..40), NOT radians!
        _defaultFaceterData = new MeshFaceterData(
            _baseSurfDev,
            _normDevDegrees,
            0.0,       // grid ratio
            0.0,       // max edge length (auto)
            _maxGrid,  // max U/V grid lines per face
            0,         // min u grid
            0,         // min v grid
            2);        // 2 = pure triangles
    }

    public static bool IsNonPhysicalMarkerEntity(Entity ent)
    {
        string rxName = ent.GetRXClass()?.Name ?? ent.GetType().Name;
        if (IsMarkerClassName(rxName)) return true;

        if (ent is ProxyEntity proxy && !string.IsNullOrEmpty(proxy.OriginalClassName))
        {
            if (IsMarkerClassName(proxy.OriginalClassName)) return true;
        }
        return false;
    }

    private static bool IsMarkerClassName(string className)
    {
        if (string.IsNullOrEmpty(className)) return false;
        return className.Contains("IsoSymbol", StringComparison.OrdinalIgnoreCase) ||
               className.Contains("IsoSphere", StringComparison.OrdinalIgnoreCase) ||
               className.Contains("CenterOfGravity", StringComparison.OrdinalIgnoreCase) ||
               className.Contains("PointMarker", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsPlantStructureEntity(Entity ent)
    {
        if (ent is Structure) return true;
        string rxName = ent.GetRXClass()?.Name ?? ent.GetType().Name;
        return rxName.StartsWith("AcPpDb3dStructure", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsStructureGratingOrPlate(Entity ent)
    {
#if ACAD_2027
        if (ent is StructureGrating || ent is StructurePlate) return true;
#endif
        string rxName = ent.GetRXClass()?.Name ?? ent.GetType().Name;
        return rxName.Contains("StructureGrating", StringComparison.OrdinalIgnoreCase) ||
               rxName.Contains("StructurePlate", StringComparison.OrdinalIgnoreCase);
    }

    private static double GetStructurePlateThickness(Entity ent)
    {
#if ACAD_2027
        if (ent is StructurePlate sp)
        {
            try { return sp.Thickness; } catch { /* ignore */ }
        }
#endif
        return 0.0;
    }

    private static Extents3d? TryGetExtents(Entity ent)
    {
        try
        {
            Extents3d ext = ent.GeometricExtents;
            if (double.IsFinite(ext.MinPoint.X) && double.IsFinite(ext.MaxPoint.X) &&
                ext.MaxPoint.X >= ext.MinPoint.X)
            {
                return ext;
            }
        }
        catch
        {
            // GeometricExtents may throw on unbounded or non-world entities
        }
        return null;
    }

    /// <summary>
    /// Calls GeometricExtents prior to Explode() to warm up AutoCAD 2027's geometry cache
    /// and avoid the cold-explode stale-buffer regression.
    /// </summary>
    private static void SafeExplode(Entity ent, DBObjectCollection exploded)
    {
        try { _ = ent.GeometricExtents; } catch { /* ignore */ }
        ent.Explode(exploded);
    }

    public bool TryExtractEntityGeometry(
        int compId,
        Entity ent,
        Matrix3d parentTransform,
        RawSceneData sceneOut)
    {
        // Skip non-physical markers (IsoSphereSymbol, IsoSymbol, CenterOfGravity)
        if (IsNonPhysicalMarkerEntity(ent))
        {
            return false;
        }

        // Skip Fasteners/Connectors if disabled
        if (!_options.IncludeFasteners && ent is Connector)
        {
            return false;
        }

        // Tier 1: Parametric Straight Pipe Fast-Path
        if (ent is Pipe pipe && TryExtractStraightPipe(compId, pipe, parentTransform, sceneOut))
        {
            return true;
        }

        // Tier 2: Plant 3D InlineAsset / Support / Equipment / Curved Pipe Bend / Part / Structure with local ECS transform
        if (ent is Part || IsPlantStructureEntity(ent))
        {
            if (TryExtractPlantPartOrStructure(compId, ent, parentTransform, sceneOut))
                return true;
        }

        // Tier 3..5: Solid3d, Surface, SubDMesh, PolyFaceMesh, PolygonMesh, Face, ProxyEntity
        if (!_options.IncludeGenericAndProxy && ent is not Part && !IsPlantStructureEntity(ent))
        {
            return false;
        }

        var posList = new List<double>();
        var idxList = new List<int>();
        bool anyExtracted = AppendEntityTrianglesWorld(ent, parentTransform, posList, idxList, depth: 0);

        if (!anyExtracted || idxList.Count < 3)
        {
            if (ent is ProxyEntity)
                SkippedProxiesCount++;
            return false;
        }

        RawMesh rawMesh = BuildRawMeshFromDoublePositions(
            posList,
            idxList,
            recenterToLocal: _options.EnableInstancing,
            basePlacement: null,
            out double[]? placement4x4);
        rawMesh = MeshDecimator.DecimateIfNeeded(rawMesh, _maxTrianglesPerComponent);

        sceneOut.PartGeometries.Add(new CandidatePartGeometry
        {
            CompId = compId,
            ExplicitPrototypeKey = null,
            MeshCad = rawMesh,
            TransformCadRowMajor4x4 = placement4x4
        });
        return true;
    }

    /// <summary>
    /// Extracts a non-Plant generic BlockReference as an instanced prototype if its BlockTableRecord
    /// is pure geometry, or returns false so DrawingTraverser can traverse its children individually.
    /// </summary>
    public bool TryExtractPureBlockInstance(
        int compId,
        BlockReference br,
        BlockTableRecord btr,
        Matrix3d parentTransform,
        Transaction tr,
        Dictionary<ObjectId, (bool IsVisible, uint ColorRgb, string Name)> layerCache,
        RawSceneData sceneOut)
    {
        string cacheKey = $"BLK:{btr.Database?.UnmanagedObject}:{btr.ObjectId.OldIdPtr}";
        if (!_symbolMeshCache.TryGetValue(cacheKey, out RawMesh? localMesh))
        {
            var pos = new List<double>();
            var idx = new List<int>();

            foreach (ObjectId childId in btr)
            {
                if (!childId.IsValid || childId.IsErased) continue;
                if (tr.GetObject(childId, OpenMode.ForRead, false) is Entity childEnt)
                {
                    if (!childEnt.Visible || IsNonPhysicalMarkerEntity(childEnt)) continue;
                    // AutoCAD Layer "0" inside a block inherits the BlockReference's layer visibility (already checked);
                    // all other child layers must themselves be on and thawed.
                    if (!string.Equals(childEnt.Layer, "0", StringComparison.OrdinalIgnoreCase) &&
                        !ColorAndLayerResolver.IsEntityAndLayerVisible(childEnt, tr, layerCache))
                    {
                        continue;
                    }
                    AppendEntityTrianglesWorld(childEnt, Matrix3d.Identity, pos, idx, depth: 1);
                }
            }

            if (idx.Count >= 3)
            {
                float[] posF = new float[pos.Count];
                for (int i = 0; i < pos.Count; i++) posF[i] = (float)pos[i];
                localMesh = new RawMesh { Positions = posF, Indices = idx.ToArray() };
                // Use per-component budget (with area-retention protection) so structural/equipment blocks never shred
                localMesh = MeshDecimator.DecimateIfNeeded(localMesh, _maxTrianglesPerComponent);
            }
            else
            {
                localMesh = null;
            }
            _symbolMeshCache[cacheKey] = localMesh;
        }

        if (localMesh == null || localMesh.IsEmpty)
            return false;

        Matrix3d fullMat = parentTransform * br.BlockTransform;
        sceneOut.PartGeometries.Add(new CandidatePartGeometry
        {
            CompId = compId,
            // Leave ExplicitPrototypeKey null so SceneCompiler deduplicates identical blocks across XREFs by geometric signature
            ExplicitPrototypeKey = null,
            MeshCad = localMesh,
            TransformCadRowMajor4x4 = ToRowMajor4x4(fullMat)
        });
        return true;
    }

    private bool TryExtractStraightPipe(
        int compId,
        Pipe pipe,
        Matrix3d parentTransform,
        RawSceneData sceneOut)
    {
        try
        {
            double od = pipe.OuterDiameter;
            if (od <= 1e-4) return false;

            Point3d p0 = pipe.StartPoint;
            Point3d p1 = pipe.EndPoint;
            double chord = p0.DistanceTo(p1);
            if (chord <= 1e-3) return false;

            double len = pipe.Length > 0 ? pipe.Length : chord;
            double scale = GetApproximateUniformScale(parentTransform);
            // If pipe length differs from straight chord by > max(2 mm, 1.5% of chord), it is a curved bend -> BRep tessellation
            if (!CoordinateConverter.IsStraightPipeLength(len, chord, _metersPerUnit * scale))
                return false;

            Point3d w0 = p0.TransformBy(parentTransform);
            Point3d w1 = p1.TransformBy(parentTransform);

            double outerR = 0.5 * od * scale;
            double insulDia = pipe.InsulationDiameter;
            double insulR = insulDia > od ? 0.5 * insulDia * scale : 0.0;

            sceneOut.Pipes.Add(new ParametricPipeRecord
            {
                CompId = compId,
                StartCad = new Vec3d(w0.X, w0.Y, w0.Z),
                EndCad = new Vec3d(w1.X, w1.Y, w1.Z),
                OuterRadiusCad = outerR,
                InsulationRadiusCad = insulR
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    private bool TryExtractPlantPartOrStructure(
        int compId,
        Entity ent,
        Matrix3d parentTransform,
        RawSceneData sceneOut)
    {
        // Try to obtain the local Entity Coordinate System (ECS) and optional SymbolId for instancing
        Matrix3d localEcs = Matrix3d.Identity;
        bool hasEcs = false;
        string? explicitSymbolKey = null;

        try
        {
            if (ent is InlineAsset ia)
            {
                localEcs = ia.Ecs;
                hasEcs = true;
                if (!ia.SymbolId.IsNull && ia.SymbolId.IsValid)
                    explicitSymbolKey = $"SYM:{ent.Database?.UnmanagedObject}:{ia.SymbolId.OldIdPtr}";
            }
            else if (ent is Support sup)
            {
                localEcs = sup.Ecs;
                hasEcs = true;
                if (!sup.SymbolId.IsNull && sup.SymbolId.IsValid)
                    explicitSymbolKey = $"SYM:{ent.Database?.UnmanagedObject}:{sup.SymbolId.OldIdPtr}";
            }
            else if (ent is Equipment eq)
            {
                localEcs = eq.Ecs;
                hasEcs = true;
                try
                {
                    if (!eq.SymbolId.IsNull && eq.SymbolId.IsValid)
                        explicitSymbolKey = $"SYM:{ent.Database?.UnmanagedObject}:{eq.SymbolId.OldIdPtr}";
                }
                catch { /* ignore if SymbolId unavailable */ }
            }
            else if (ent is Connector conn)
            {
                localEcs = conn.Ecs;
                hasEcs = true;
            }
            else if (ent is Pipe curvedPipe)
            {
                localEcs = curvedPipe.Ecs;
                hasEcs = true;
            }
        }
        catch
        {
            hasEcs = false;
            localEcs = Matrix3d.Identity;
        }

        // Validate ECS invertibility BEFORE cache lookup so a singular ECS never enters the local-space fast path
        Matrix3d toLocal = Matrix3d.Identity;
        if (_options.EnableInstancing && hasEcs)
        {
            try
            {
                toLocal = localEcs.Inverse();
            }
            catch
            {
                hasEcs = false;
                toLocal = Matrix3d.Identity;
            }
        }

        bool useLocalEcs = _options.EnableInstancing && hasEcs;

        // Fast path: if we already cached this exact SymbolId's BARE local mesh, emit an instance immediately!
        // NOTE: Even on a bare cache hit, we must still check fitting insulation because instances sharing a
        // SymbolId may have different InsulationDiameter values (bare vs 50mm vs 80mm).
        if (useLocalEcs && explicitSymbolKey != null &&
            _symbolMeshCache.TryGetValue(explicitSymbolKey, out RawMesh? cachedProto) &&
            cachedProto != null && !cachedProto.IsEmpty)
        {
            Matrix3d worldPlacement = parentTransform * localEcs;
            sceneOut.PartGeometries.Add(new CandidatePartGeometry
            {
                CompId = compId,
                // Keep ExplicitPrototypeKey null so SceneCompiler deduplicates across XREFs and parametric SymbolIds by geometric signature
                ExplicitPrototypeKey = null,
                MeshCad = cachedProto,
                TransformCadRowMajor4x4 = ToRowMajor4x4(worldPlacement)
            });

            TryExtractAndAppendFittingInsulation(
                compId, ent, cachedProto, parentTransform, localEcs, hasEcs: true, explicitSymbolKey, sceneOut);
            return true;
        }

        // Otherwise tessellate into local ECS space (if useLocalEcs) or directly into world space
        var posList = new List<double>();
        var idxList = new List<int>();
        Matrix3d extractTransform = useLocalEcs ? toLocal : parentTransform;

        bool ok = AppendEntityTrianglesWorld(ent, extractTransform, posList, idxList, depth: 0);
        if (!ok || idxList.Count < 3)
            return false;

        RawMesh rawMesh = BuildRawMeshFromDoublePositions(
            posList,
            idxList,
            recenterToLocal: _options.EnableInstancing && (!useLocalEcs || explicitSymbolKey == null),
            basePlacement: useLocalEcs ? (parentTransform * localEcs) : null,
            out double[]? placement4x4);

        // Protect structural assemblies (ladders, stairs, railings, platforms) and equipment from low prototype budgets
        int maxBudgetTris = (ent is Equipment || IsPlantStructureEntity(ent) || !hasEcs)
            ? _maxTrianglesPerComponent
            : _maxTrianglesPerPrototype;
        rawMesh = MeshDecimator.DecimateIfNeeded(rawMesh, maxBudgetTris);

        if (_options.EnableInstancing && useLocalEcs && explicitSymbolKey != null)
        {
            _symbolMeshCache[explicitSymbolKey] = rawMesh;
        }

        sceneOut.PartGeometries.Add(new CandidatePartGeometry
        {
            CompId = compId,
            ExplicitPrototypeKey = null,
            MeshCad = rawMesh,
            TransformCadRowMajor4x4 = placement4x4
        });

        TryExtractAndAppendFittingInsulation(
            compId, ent, rawMesh, parentTransform, localEcs, hasEcs: useLocalEcs, explicitSymbolKey, sceneOut);

        return true;
    }

    private static double GetFittingInsulationDiameter(Entity ent)
    {
        try
        {
            if (ent is InlineAsset ia) return ia.InsulationDiameter;
            if (ent is Connector conn) return conn.InsulationDiameter;
            if (ent is Pipe curvedPipe)
                return curvedPipe.InsulationDiameter > curvedPipe.OuterDiameter ? curvedPipe.InsulationDiameter : 0.0;
        }
        catch { /* ignore */ }
        return 0.0;
    }

    /// <summary>
    /// Simplified-mode filter: extract Plant 3D curved insulation for Elbows, Tees, Reducers, Pipe Bends,
    /// Crosses, Laterals, Caps, Couplings, Olets — excluding Valves, Flanges, Gaskets, Bolts, and Instruments.
    /// </summary>
    private static bool ShouldExtractFittingInsulation(Entity ent)
    {
        if (ent is Pipe) return true; // Curved pipe bend

        string partType = "";
        string partCategory = "";
        string longDesc = "";
        try
        {
            if (ent is Part part && part.PartSizeProperties != null)
            {
                PartSizeProperties psp = part.PartSizeProperties;
                partType = psp.Type ?? "";

                // CRITICAL: Never call psp.PropValue(name) unless name is present in psp.PropNames!
                // Calling PropValue() with a missing property name causes a native 0xC0000005 Access Violation in Plant 3D.
                var propNames = psp.PropNames;
                if (propNames != null)
                {
                    foreach (string? pName in propNames)
                    {
                        if (string.IsNullOrEmpty(pName)) continue;
                        if (pName.Equals("PartCategory", StringComparison.OrdinalIgnoreCase))
                        {
                            partCategory = psp.PropValue(pName)?.ToString() ?? "";
                        }
                        else if (pName.Equals("PartSizeLongDesc", StringComparison.OrdinalIgnoreCase) ||
                                 pName.Equals("ShortDescription", StringComparison.OrdinalIgnoreCase))
                        {
                            longDesc = psp.PropValue(pName)?.ToString() ?? "";
                        }
                    }
                }
            }
        }
        catch { /* ignore */ }

        string rxName = ent.GetRXClass()?.Name ?? ent.GetType().Name;
        string combined = $"{partType} {partCategory} {longDesc} {rxName}";

        // Explicit allowlist first (handles e.g. "Flanged Elbow" or "Reducing Tee")
        if (ContainsAnyToken(partType, "Elbow", "Bend", "Miter", "Tee", "Cross", "Lateral", "Wye", "Reducer", "Swage", "Olet", "Cap", "Coupling", "Pipe"))
            return true;

        // Explicit denylist for Simplified mode (valves, flanges, fasteners, instruments, traps, strainers)
        if (ContainsAnyToken(combined, "Valve", "Flange", "Gasket", "Bolt", "Fastener", "Actuator", "Operator",
            "Instrument", "Blind", "Spectacle", "Strainer", "Trap", "Orifice", "Filter", "Silencer"))
            return false;

        return true;
    }

    private static bool ContainsAnyToken(string haystack, params string[] tokens)
    {
        if (string.IsNullOrWhiteSpace(haystack)) return false;
        foreach (string tok in tokens)
        {
            if (haystack.Contains(tok, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool IsInsulationLayerName(string? layerName)
    {
        if (string.IsNullOrWhiteSpace(layerName)) return false;
        if (layerName.EndsWith("_Insulation", StringComparison.OrdinalIgnoreCase))
            return true;
        int pipeBar = layerName.LastIndexOf('|');
        string baseLayer = pipeBar >= 0 && pipeBar + 1 < layerName.Length
            ? layerName.Substring(pipeBar + 1)
            : layerName;
        return baseLayer.Equals("Insulation", StringComparison.OrdinalIgnoreCase);
    }

    private void TryExtractAndAppendFittingInsulation(
        int compId,
        Entity ent,
        RawMesh bareMesh,
        Matrix3d parentTransform,
        Matrix3d localEcs,
        bool hasEcs,
        string? explicitSymbolKey,
        RawSceneData sceneOut)
    {
        if (!_options.IncludeInsulation) return;

        double insulDia = GetFittingInsulationDiameter(ent);
        if (insulDia <= 1e-4) return;
        if (!ShouldExtractFittingInsulation(ent)) return;

        bool useLocalEcs = _options.EnableInstancing && hasEcs;
        string? insulCacheKey = (useLocalEcs && explicitSymbolKey != null)
            ? $"{explicitSymbolKey}:INS:{Math.Round(insulDia, 4):F4}"
            : null;

        // 1. Cache hit -> emit insulation instance immediately without toggling sysvars or calling Explode()
        if (insulCacheKey != null && _insulationMeshCache.TryGetValue(insulCacheKey, out RawMesh? cachedInsul))
        {
            if (cachedInsul != null && !cachedInsul.IsEmpty)
            {
                Matrix3d worldPlacement = parentTransform * localEcs;
                sceneOut.InsulationPartGeometries.Add(new CandidatePartGeometry
                {
                    CompId = compId,
                    ExplicitPrototypeKey = null,
                    MeshCad = cachedInsul,
                    TransformCadRowMajor4x4 = ToRowMajor4x4(worldPlacement)
                });
            }
            return;
        }

        // 2. Cache miss -> temporarily toggle PLANTINSULATIONDISPLAY = 1 + PLANTINSULATIONUSEPARTLAYER = 0
        //    on the host database, Explode(), and keep ONLY children on *_Insulation layers.
        Matrix3d extractTransform = parentTransform;
        if (useLocalEcs)
        {
            try
            {
                extractTransform = localEcs.Inverse();
            }
            catch
            {
                useLocalEcs = false;
                insulCacheKey = null;
                extractTransform = parentTransform;
            }
        }

        var insPos = new List<double>();
        var insIdx = new List<int>();
        var exploded = new DBObjectCollection();

        try
        {
            DrawingTraverser.TrySetIntSysVar("PLANTINSULATIONUSEPARTLAYER", 0);
            DrawingTraverser.TrySetIntSysVar("PLANTINSULATIONDISPLAY", 1);

            SafeExplode(ent, exploded);
            foreach (DBObject obj in exploded)
            {
                if (obj is Entity childEnt && IsInsulationLayerName(childEnt.Layer))
                {
                    AppendEntityTrianglesWorld(childEnt, extractTransform, insPos, insIdx, depth: 1);
                }
            }
        }
        catch
        {
            // Safely ignore if entity cannot explode with insulation enabled
        }
        finally
        {
            foreach (DBObject obj in exploded)
            {
                try { obj.Dispose(); } catch { /* ignore */ }
            }
            DrawingTraverser.TrySetIntSysVar("PLANTINSULATIONDISPLAY", 0);
        }

        if (insIdx.Count < 3)
        {
            if (insulCacheKey != null)
                _insulationMeshCache[insulCacheKey] = null;
            return;
        }

        RawMesh insulMesh = BuildRawMeshFromDoublePositions(
            insPos,
            insIdx,
            recenterToLocal: _options.EnableInstancing && (!useLocalEcs || insulCacheKey == null),
            basePlacement: useLocalEcs ? (parentTransform * localEcs) : null,
            out double[]? insPlacement4x4);

        // Reject zero-thickness coplanar insulation shells (where InsulationDiameter == BareOD)
        // that would otherwise sit on top of the bare fitting and cause severe Z-fighting.
        double zeroThickTolCad = 0.0005 / Math.Max(1e-9, _metersPerUnit); // 0.5 mm in CAD units
        if (MeshWindingFixer.IsCoplanarZeroThicknessDuplicate(bareMesh, insulMesh, zeroThickTolCad))
        {
            if (insulCacheKey != null)
                _insulationMeshCache[insulCacheKey] = null;
            return;
        }

        insulMesh = MeshDecimator.DecimateIfNeeded(insulMesh, _maxTrianglesPerPrototype);

        if (insulCacheKey != null)
        {
            _insulationMeshCache[insulCacheKey] = insulMesh;
        }

        sceneOut.InsulationPartGeometries.Add(new CandidatePartGeometry
        {
            CompId = compId,
            ExplicitPrototypeKey = null,
            MeshCad = insulMesh,
            TransformCadRowMajor4x4 = insPlacement4x4
        });
    }

    private static RawMesh BuildRawMeshFromDoublePositions(
        List<double> posDouble,
        List<int> idxList,
        bool recenterToLocal,
        Matrix3d? basePlacement,
        out double[]? placement4x4)
    {
        int len = posDouble.Count;
        float[] posFloat = new float[len];

        if (recenterToLocal && len >= 3)
        {
            double minX = double.MaxValue, minY = double.MaxValue, minZ = double.MaxValue;
            double maxX = double.MinValue, maxY = double.MinValue, maxZ = double.MinValue;
            for (int i = 0; i + 2 < len; i += 3)
            {
                double x = posDouble[i], y = posDouble[i + 1], z = posDouble[i + 2];
                if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(z)) continue;
                if (x < minX) minX = x;
                if (y < minY) minY = y;
                if (z < minZ) minZ = z;
                if (x > maxX) maxX = x;
                if (y > maxY) maxY = y;
                if (z > maxZ) maxZ = z;
            }

            if (minX <= maxX)
            {
                double cx = 0.5 * (minX + maxX);
                double cy = 0.5 * (minY + maxY);
                double cz = 0.5 * (minZ + maxZ);

                if (basePlacement == null)
                {
                    for (int i = 0; i + 2 < len; i += 3)
                    {
                        posFloat[i] = (float)(posDouble[i] - cx);
                        posFloat[i + 1] = (float)(posDouble[i + 1] - cy);
                        posFloat[i + 2] = (float)(posDouble[i + 2] - cz);
                    }
                    placement4x4 = new double[]
                    {
                        1, 0, 0, cx,
                        0, 1, 0, cy,
                        0, 0, 1, cz,
                        0, 0, 0, 1
                    };
                    return new RawMesh { Positions = posFloat, Indices = idxList.ToArray() };
                }

                // If entity had an identity/far ECS while vertices live at large UTM coordinates, recenter in double precision
                if (Math.Abs(cx) > 1e5 || Math.Abs(cy) > 1e5 || Math.Abs(cz) > 1e5)
                {
                    for (int i = 0; i + 2 < len; i += 3)
                    {
                        posFloat[i] = (float)(posDouble[i] - cx);
                        posFloat[i + 1] = (float)(posDouble[i + 1] - cy);
                        posFloat[i + 2] = (float)(posDouble[i + 2] - cz);
                    }
                    Matrix3d shifted = basePlacement.Value * Matrix3d.Displacement(new Vector3d(cx, cy, cz));
                    placement4x4 = ToRowMajor4x4(shifted);
                    return new RawMesh { Positions = posFloat, Indices = idxList.ToArray() };
                }
            }
        }

        for (int i = 0; i < len; i++)
        {
            posFloat[i] = (float)posDouble[i];
        }
        placement4x4 = basePlacement.HasValue ? ToRowMajor4x4(basePlacement.Value) : null;
        return new RawMesh { Positions = posFloat, Indices = idxList.ToArray() };
    }

    private bool AppendEntityTrianglesWorld(
        Entity ent,
        Matrix3d transform,
        List<double> outPositions,
        List<int> outIndices,
        int depth,
        bool extractHatchesAsSlabs = false,
        Extents3d? ownerExtents = null,
        double ownerThickness = 0.0)
    {
        if (depth > 8) return false;

        if (IsNonPhysicalMarkerEntity(ent))
        {
            return false;
        }

        if (!_options.IncludeFasteners && ent is Connector)
        {
            return false;
        }

        // 1. Solid3d, Surface, Body, Region -> SubDMesh.GetObjectMesh (with BRep Mesh2d fallback)
        if (ent is Solid3d or AcDbSurface or Body or AcDbRegion)
        {
            if (TryTessellateWithObjectMesh(ent, transform, outPositions, outIndices))
                return true;
            if (TryTessellateWithBrep(ent, transform, outPositions, outIndices))
                return true;
        }

        // 2. Native SubDMesh (with closed-volume inversion check & open planar double-sided fix)
        if (ent is SubDMesh sdm)
        {
            if (TryExtractSubDMesh(sdm, transform, outPositions, outIndices))
                return true;
        }

        // 3. PolyFaceMesh
        if (ent is PolyFaceMesh pfm)
        {
            if (TryExtractPolyFaceMesh(pfm, transform, outPositions, outIndices))
                return true;
        }

        // 4. PolygonMesh
        if (ent is PolygonMesh pgm)
        {
            if (TryExtractPolygonMesh(pgm, transform, outPositions, outIndices))
                return true;
        }

        // 5. 3D Face (zero-thickness open sheet -> double-sided with crisp opposing normals)
        if (ent is Autodesk.AutoCAD.DatabaseServices.Face face3d)
        {
            if (TryExtract3dFace(face3d, transform, outPositions, outIndices))
                return true;
        }

        // 6. Hatch emitted by StructureGrating / StructurePlate -> triangulated & extruded 3D floor slab
        if (ent is Hatch hatch && extractHatchesAsSlabs)
        {
            if (TryExtractHatchAsSlab(hatch, ownerExtents, ownerThickness, transform, outPositions, outIndices))
                return true;
        }

        // 7. Explode fallback for Plant 3D Parts, StructureMember, StructureGrating, BlockReference, ProxyEntity
        bool isGratingOrPlate = IsStructureGratingOrPlate(ent);
        Extents3d? childOwnerExtents = isGratingOrPlate ? TryGetExtents(ent) : ownerExtents;
        double childOwnerThickness = isGratingOrPlate ? GetStructurePlateThickness(ent) : ownerThickness;
        bool childExtractHatches = extractHatchesAsSlabs || isGratingOrPlate;

        var exploded = new DBObjectCollection();
        bool anyAdded = false;
        try
        {
            SafeExplode(ent, exploded);
            foreach (DBObject obj in exploded)
            {
                if (obj is Entity childEnt)
                {
                    if (AppendEntityTrianglesWorld(
                            childEnt,
                            transform,
                            outPositions,
                            outIndices,
                            depth + 1,
                            childExtractHatches,
                            childOwnerExtents,
                            childOwnerThickness))
                    {
                        anyAdded = true;
                    }
                }
            }
        }
        catch
        {
            // Entity cannot be exploded (e.g. locked ProxyEntity without PROXYGRAPHICS)
        }
        finally
        {
            foreach (DBObject obj in exploded)
            {
                try { obj.Dispose(); } catch { /* ignore */ }
            }
        }

#if ACAD_2027
        // 8. AutoCAD 2027 fallback for StructureGrating / StructurePlate if Explode() produced no geometry:
        //    StructurePlate.Coordinates are ALREADY in WCS (do NOT multiply by Ecs), and ShapeJustification
        //    returns Center(0) in 2027 so use GeometricExtents for exact [MinZ..MaxZ] TOS/BOS span!
        if (!anyAdded && ent is StructurePlate plateFallback)
        {
            if (TryExtractStructurePlateFromCoordinates(plateFallback, childOwnerExtents, transform, outPositions, outIndices))
            {
                anyAdded = true;
            }
        }
#endif

        return anyAdded;
    }

    private bool TryExtractHatchAsSlab(
        Hatch hatch,
        Extents3d? ownerExtents,
        double ownerThickness,
        Matrix3d transform,
        List<double> outPositions,
        List<int> outIndices)
    {
        try
        {
            int numLoops = hatch.NumberOfLoops;
            if (numLoops <= 0) return false;

            Vector3d normal = hatch.Normal;
            if (normal.Length < 1e-8)
                normal = Vector3d.ZAxis;
            else
                normal = normal.GetNormal();

            var rawLoops = new List<IReadOnlyList<Vec2d>>(numLoops);
            for (int i = 0; i < numLoops; i++)
            {
                HatchLoop? loop = null;
                try { loop = hatch.GetLoopAt(i); } catch { continue; }
                if (loop == null) continue;

                var pts = ExtractHatchLoopPoints2d(loop);
                if (pts.Count >= 3)
                    rawLoops.Add(pts);
            }

            if (rawLoops.Count == 0) return false;

            var shells = PolygonTriangulator.OrganizeNestedLoops(rawLoops);
            if (shells.Count == 0) return false;

            // Compute exact [zOcsLow .. zOcsHigh] slab thickness span along hatch.Normal
            double defaultThick = ownerThickness > 1e-4 ? ownerThickness : (0.032 / Math.Max(1e-9, _metersPerUnit));
            double zOcsLow, zOcsHigh;
            if (ownerExtents.HasValue && Math.Abs(normal.Z) > 0.999)
            {
                Extents3d ext = ownerExtents.Value;
                double spanZ = ext.MaxPoint.Z - ext.MinPoint.Z;
                if (spanZ > 1e-4)
                {
                    if (normal.Z > 0)
                    {
                        zOcsLow = ext.MinPoint.Z;
                        zOcsHigh = ext.MaxPoint.Z;
                    }
                    else
                    {
                        zOcsLow = -ext.MaxPoint.Z;
                        zOcsHigh = -ext.MinPoint.Z;
                    }
                }
                else
                {
                    zOcsLow = hatch.Elevation - defaultThick;
                    zOcsHigh = hatch.Elevation;
                }
            }
            else if (Math.Abs(normal.Z) > 0.999)
            {
                zOcsLow = hatch.Elevation - defaultThick;
                zOcsHigh = hatch.Elevation;
            }
            else
            {
                zOcsLow = hatch.Elevation - 0.5 * defaultThick;
                zOcsHigh = hatch.Elevation + 0.5 * defaultThick;
            }

            Matrix3d ocsToWcs = Matrix3d.PlaneToWorld(normal);
            Matrix3d fullMat = transform * ocsToWcs;
            bool flip = IsMirrored(fullMat);

            var localOcsPos = new List<double>();
            var localOcsIdx = new List<int>();
            bool anyBuilt = false;

            foreach (var shell in shells)
            {
                if (PolygonTriangulator.BuildExtrudedSlabMesh(
                        shell.Outer, shell.Holes, zOcsLow, zOcsHigh, localOcsPos, localOcsIdx))
                {
                    anyBuilt = true;
                }
            }

            if (!anyBuilt || localOcsIdx.Count < 3) return false;

            int baseVertex = outPositions.Count / 3;
            for (int i = 0; i + 2 < localOcsPos.Count; i += 3)
            {
                Point3d pt = new Point3d(localOcsPos[i], localOcsPos[i + 1], localOcsPos[i + 2]).TransformBy(fullMat);
                outPositions.Add(pt.X);
                outPositions.Add(pt.Y);
                outPositions.Add(pt.Z);
            }

            for (int i = 0; i + 2 < localOcsIdx.Count; i += 3)
            {
                AddTri(outIndices,
                    baseVertex + localOcsIdx[i],
                    baseVertex + localOcsIdx[i + 1],
                    baseVertex + localOcsIdx[i + 2],
                    flip);
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static List<Vec2d> ExtractHatchLoopPoints2d(HatchLoop loop)
    {
        var pts = new List<Vec2d>();
        if (loop.IsPolyline)
        {
            BulgeVertexCollection bvc = loop.Polyline;
            int n = bvc.Count;
            for (int k = 0; k < n; k++)
            {
                BulgeVertex curr = bvc[k];
                BulgeVertex next = bvc[(k + 1) % n];
                var p0 = new Vec2d(curr.Vertex.X, curr.Vertex.Y);
                var p1 = new Vec2d(next.Vertex.X, next.Vertex.Y);
                pts.Add(p0);
                if (Math.Abs(curr.Bulge) > 1e-6)
                {
                    PolygonTriangulator.AppendBulgeArcInteriorPoints(p0, p1, curr.Bulge, pts);
                }
            }
            return pts;
        }

        Curve2dCollection? curves = loop.Curves;
        if (curves == null || curves.Count == 0) return pts;

        foreach (Curve2d curve in curves)
        {
            if (curve == null) continue;
            if (curve is LineSegment2d ls)
            {
                var pStart = new Vec2d(ls.StartPoint.X, ls.StartPoint.Y);
                var pEnd = new Vec2d(ls.EndPoint.X, ls.EndPoint.Y);
                if (pts.Count > 0 && DistSq2d(pts[pts.Count - 1], pEnd) < DistSq2d(pts[pts.Count - 1], pStart))
                {
                    AppendIfDistinct(pts, pEnd);
                    AppendIfDistinct(pts, pStart);
                }
                else
                {
                    AppendIfDistinct(pts, pStart);
                    AppendIfDistinct(pts, pEnd);
                }
            }
            else
            {
                int samples = 16;
                if (curve is CircularArc2d arc)
                {
                    double sweep = Math.Abs(arc.EndAngle - arc.StartAngle);
                    if (sweep <= 1e-6) sweep = 2.0 * Math.PI;
                    samples = Math.Clamp((int)Math.Ceiling(sweep / (Math.PI / 8.0)) + 1, 5, 33);
                }
                Point2d[] sampled = curve.GetSamplePoints(samples);
                if (sampled == null || sampled.Length == 0) continue;

                bool reverse = false;
                if (pts.Count > 0 && sampled.Length > 1)
                {
                    var last = pts[pts.Count - 1];
                    var firstPt = new Vec2d(sampled[0].X, sampled[0].Y);
                    var lastPt = new Vec2d(sampled[sampled.Length - 1].X, sampled[sampled.Length - 1].Y);
                    if (DistSq2d(last, lastPt) < DistSq2d(last, firstPt))
                        reverse = true;
                }

                if (reverse)
                {
                    for (int s = sampled.Length - 1; s >= 0; s--)
                        AppendIfDistinct(pts, new Vec2d(sampled[s].X, sampled[s].Y));
                }
                else
                {
                    for (int s = 0; s < sampled.Length; s++)
                        AppendIfDistinct(pts, new Vec2d(sampled[s].X, sampled[s].Y));
                }
            }
        }
        return pts;
    }

    private static double DistSq2d(Vec2d a, Vec2d b)
    {
        double dx = a.X - b.X, dy = a.Y - b.Y;
        return dx * dx + dy * dy;
    }

    private static void AppendIfDistinct(List<Vec2d> pts, Vec2d pt)
    {
        if (pts.Count > 0)
        {
            var last = pts[pts.Count - 1];
            double dx = pt.X - last.X, dy = pt.Y - last.Y;
            if (dx * dx + dy * dy <= 1e-10) return;
        }
        pts.Add(pt);
    }

#if ACAD_2027
    private bool TryExtractStructurePlateFromCoordinates(
        StructurePlate plate,
        Extents3d? ownerExtents,
        Matrix3d transform,
        List<double> outPositions,
        List<int> outIndices)
    {
        try
        {
            Point3dCollection? coords = plate.Coordinates;
            if (coords == null || coords.Count < 3) return false;

            // Compute Newell plane normal directly from WCS Coordinates (Coordinates are ALREADY in WCS!)
            double nx = 0, ny = 0, nz = 0;
            int n = coords.Count;
            for (int i = 0; i < n; i++)
            {
                Point3d a = coords[i];
                Point3d b = coords[(i + 1) % n];
                nx += (a.Y - b.Y) * (a.Z + b.Z);
                ny += (a.Z - b.Z) * (a.X + b.X);
                nz += (a.X - b.X) * (a.Y + b.Y);
            }
            Vector3d normal = new Vector3d(nx, ny, nz);
            if (normal.Length < 1e-8)
                normal = Vector3d.ZAxis;
            else
                normal = normal.GetNormal();

            // Keep horizontal decks oriented +Z so OCS Z matches WCS Z directly
            if (Math.Abs(normal.Z) > 0.999)
                normal = Vector3d.ZAxis;

            Matrix3d ocsToWcs = Matrix3d.PlaneToWorld(normal);
            Matrix3d wcsToOcs = ocsToWcs.Inverse();

            var poly2d = new List<Vec2d>(n);
            double sumOcsZ = 0.0;
            for (int i = 0; i < n; i++)
            {
                Point3d ocsPt = coords[i].TransformBy(wcsToOcs);
                poly2d.Add(new Vec2d(ocsPt.X, ocsPt.Y));
                sumOcsZ += ocsPt.Z;
            }
            double avgOcsZ = sumOcsZ / n;

            double defaultThick = plate.Thickness > 1e-4 ? plate.Thickness : (0.032 / Math.Max(1e-9, _metersPerUnit));
            double zLow, zHigh;
            if (ownerExtents.HasValue && Math.Abs(normal.Z) > 0.999 &&
                ownerExtents.Value.MaxPoint.Z - ownerExtents.Value.MinPoint.Z > 1e-4)
            {
                zLow = ownerExtents.Value.MinPoint.Z;
                zHigh = ownerExtents.Value.MaxPoint.Z;
            }
            else
            {
                zLow = avgOcsZ - 0.5 * defaultThick;
                zHigh = avgOcsZ + 0.5 * defaultThick;
            }

            var localOcsPos = new List<double>();
            var localOcsIdx = new List<int>();
            if (!PolygonTriangulator.BuildExtrudedSlabMesh(poly2d, null, zLow, zHigh, localOcsPos, localOcsIdx))
                return false;

            Matrix3d fullMat = transform * ocsToWcs;
            bool flip = IsMirrored(fullMat);
            int baseVertex = outPositions.Count / 3;
            for (int i = 0; i + 2 < localOcsPos.Count; i += 3)
            {
                Point3d pt = new Point3d(localOcsPos[i], localOcsPos[i + 1], localOcsPos[i + 2]).TransformBy(fullMat);
                outPositions.Add(pt.X);
                outPositions.Add(pt.Y);
                outPositions.Add(pt.Z);
            }
            for (int i = 0; i + 2 < localOcsIdx.Count; i += 3)
            {
                AddTri(outIndices,
                    baseVertex + localOcsIdx[i],
                    baseVertex + localOcsIdx[i + 1],
                    baseVertex + localOcsIdx[i + 2],
                    flip);
            }
            return true;
        }
        catch
        {
            return false;
        }
    }
#endif

    private double GetAdaptiveSurfaceDeviation(Entity ent)
    {
        try
        {
            Extents3d ext = ent.GeometricExtents;
            double diag = ext.MinPoint.DistanceTo(ext.MaxPoint);
            if (diag > 0.0 && double.IsFinite(diag))
            {
                return Math.Max(_baseSurfDev, diag * _relSurfTol);
            }
        }
        catch
        {
            // GeometricExtents may throw on unbounded or non-world entities
        }
        return _baseSurfDev;
    }

    private bool TryTessellateWithObjectMesh(
        Entity ent,
        Matrix3d transform,
        List<double> outPositions,
        List<int> outIndices)
    {
        try
        {
            double surfDev = GetAdaptiveSurfaceDeviation(ent);
            MeshFaceterData faceter = surfDev > _baseSurfDev * 1.05
                ? new MeshFaceterData(surfDev, _normDevDegrees, 0.0, 0.0, _maxGrid, 0, 0, 2)
                : _defaultFaceterData;

            MeshDataCollection md = SubDMesh.GetObjectMesh(ent, faceter);
            Point3dCollection pts = md.VertexArray;
            Int32Collection faces = md.FaceArray;
            if (pts == null || faces == null || pts.Count < 3 || faces.Count < 4)
                return false;

            return AppendPointAndFaceCollections(pts, faces, transform, outPositions, outIndices);
        }
        catch
        {
            return false;
        }
    }

    private bool TryTessellateWithBrep(
        Entity ent,
        Matrix3d transform,
        List<double> outPositions,
        List<int> outIndices)
    {
        try
        {
            double surfDev = GetAdaptiveSurfaceDeviation(ent);
            using var brep = new Brep(ent);
            using var ctrl = new Mesh2dControl
            {
                AngleTolerance = _normDevRadians,
                DistanceTolerance = surfDev
            };
            using var filter = new Mesh2dFilter();
            filter.Insert(brep, ctrl);
            using var mesh2d = new Mesh2d(filter);

            int startIdxCount = outIndices.Count;
            bool flip = IsMirrored(transform);

            foreach (Element2d elem in mesh2d.Element2ds)
            {
                using (elem)
                {
                    var polyVerts = new List<int>(4);
                    foreach (Node node in elem.Nodes)
                    {
                        using (node)
                        {
                            Point3d pt = node.Point.TransformBy(transform);
                            int vIdx = outPositions.Count / 3;
                            outPositions.Add(pt.X);
                            outPositions.Add(pt.Y);
                            outPositions.Add(pt.Z);
                            polyVerts.Add(vIdx);
                        }
                    }

                    for (int k = 1; k + 1 < polyVerts.Count; k++)
                    {
                        outIndices.Add(polyVerts[0]);
                        if (flip)
                        {
                            outIndices.Add(polyVerts[k + 1]);
                            outIndices.Add(polyVerts[k]);
                        }
                        else
                        {
                            outIndices.Add(polyVerts[k]);
                            outIndices.Add(polyVerts[k + 1]);
                        }
                    }
                }
            }

            return outIndices.Count > startIdxCount;
        }
        catch
        {
            return false;
        }
    }

    private bool TryExtractSubDMesh(
        SubDMesh sdm,
        Matrix3d transform,
        List<double> outPositions,
        List<int> outIndices)
    {
        try
        {
            Point3dCollection pts = sdm.Vertices;
            Int32Collection faces = sdm.FaceArray;
            if (pts == null || faces == null || pts.Count < 3 || faces.Count < 4)
                return false;

            int startIdx = outIndices.Count;
            bool ok = AppendPointAndFaceCollections(pts, faces, transform, outPositions, outIndices);
            if (ok)
            {
                MeshWindingFixer.FixSubMeshWindingOrMakeDoubleSided(
                    outPositions, outIndices, startIdx, _backOffsetCad);
            }
            return ok;
        }
        catch
        {
            return false;
        }
    }

    private static bool AppendPointAndFaceCollections(
        Point3dCollection pts,
        Int32Collection faces,
        Matrix3d transform,
        List<double> outPositions,
        List<int> outIndices)
    {
        int baseVertex = outPositions.Count / 3;
        int vCount = pts.Count;
        bool isIdentity = transform.IsEqualTo(Matrix3d.Identity);
        bool flip = !isIdentity && IsMirrored(transform);

        for (int i = 0; i < vCount; i++)
        {
            Point3d pt = isIdentity ? pts[i] : pts[i].TransformBy(transform);
            outPositions.Add(pt.X);
            outPositions.Add(pt.Y);
            outPositions.Add(pt.Z);
        }

        int startIndices = outIndices.Count;
        int cursor = 0;
        int fLen = faces.Count;

        while (cursor < fLen)
        {
            int nVerts = faces[cursor++];
            if (nVerts < 3 || cursor + nVerts > fLen)
                break;

            int v0 = baseVertex + faces[cursor];
            for (int k = 1; k + 1 < nVerts; k++)
            {
                int v1 = baseVertex + faces[cursor + k];
                int v2 = baseVertex + faces[cursor + k + 1];
                outIndices.Add(v0);
                if (flip)
                {
                    outIndices.Add(v2);
                    outIndices.Add(v1);
                }
                else
                {
                    outIndices.Add(v1);
                    outIndices.Add(v2);
                }
            }
            cursor += nVerts;
        }

        return outIndices.Count > startIndices;
    }

    private bool TryExtractPolyFaceMesh(
        PolyFaceMesh pfm,
        Matrix3d transform,
        List<double> outPositions,
        List<int> outIndices)
    {
        int startPos = outPositions.Count;
        int startIndices = outIndices.Count;
        try
        {
            int baseVertex = startPos / 3;
            int vCount = 0;
            bool flip = IsMirrored(transform);
            var faces = new List<(int I0, int I1, int I2, int I3)>();

            foreach (object item in pfm)
            {
                DBObject? dbObj = item as DBObject;
                if (dbObj == null && item is ObjectId oid && oid.IsValid)
                {
                    dbObj = pfm.Database != null
                        ? oid.GetObject(OpenMode.ForRead)
                        : null;
                }

                if (dbObj is PolyFaceMeshVertex vtx)
                {
                    Point3d pt = vtx.Position.TransformBy(transform);
                    outPositions.Add(pt.X);
                    outPositions.Add(pt.Y);
                    outPositions.Add(pt.Z);
                    vCount++;
                }
                else if (dbObj is FaceRecord fr)
                {
                    // FaceRecord.GetVertexAt(short) is 0-based (0..3) and returns 1-based vertex numbers (0 = unused, negative = invisible edge).
                    // Cast to int before Math.Abs so short.MinValue (-32768) cannot overflow.
                    int i0 = Math.Abs((int)fr.GetVertexAt(0)) - 1;
                    int i1 = Math.Abs((int)fr.GetVertexAt(1)) - 1;
                    int i2 = Math.Abs((int)fr.GetVertexAt(2)) - 1;
                    int i3 = Math.Abs((int)fr.GetVertexAt(3)) - 1;
                    faces.Add((i0, i1, i2, i3));
                }
            }

            foreach (var (i0, i1, i2, i3) in faces)
            {
                if (i0 >= 0 && i1 >= 0 && i2 >= 0 && i0 < vCount && i1 < vCount && i2 < vCount &&
                    i0 != i1 && i1 != i2 && i2 != i0)
                {
                    AddTri(outIndices, baseVertex + i0, baseVertex + i1, baseVertex + i2, flip);
                    if (i3 >= 0 && i3 < vCount && i3 != i2 && i3 != i0 && i3 != i1)
                    {
                        AddTri(outIndices, baseVertex + i0, baseVertex + i2, baseVertex + i3, flip);
                    }
                }
            }

            if (outIndices.Count > startIndices)
            {
                MeshWindingFixer.FixSubMeshWindingOrMakeDoubleSided(
                    outPositions, outIndices, startIndices, _backOffsetCad);
                return true;
            }
            outPositions.RemoveRange(startPos, outPositions.Count - startPos);
            return false;
        }
        catch
        {
            outPositions.RemoveRange(startPos, outPositions.Count - startPos);
            outIndices.RemoveRange(startIndices, outIndices.Count - startIndices);
            return false;
        }
    }

    private bool TryExtractPolygonMesh(
        PolygonMesh pgm,
        Matrix3d transform,
        List<double> outPositions,
        List<int> outIndices)
    {
        int startPos = outPositions.Count;
        int startIndices = outIndices.Count;
        try
        {
            bool isSmoothed = pgm.PolyMeshType != PolyMeshType.SimpleMesh &&
                              pgm.MSurfaceDensity >= 2 && pgm.NSurfaceDensity >= 2;
            int m = isSmoothed ? pgm.MSurfaceDensity : pgm.MSize;
            int n = isSmoothed ? pgm.NSurfaceDensity : pgm.NSize;
            if (m < 2 || n < 2) return false;

            var primaryVerts = new List<Point3d>(m * n);
            var controlVerts = isSmoothed ? new List<Point3d>(pgm.MSize * pgm.NSize) : null;

            foreach (object item in pgm)
            {
                PolygonMeshVertex? vtx = item as PolygonMeshVertex;
                if (vtx == null && item is ObjectId oid && oid.IsValid)
                    vtx = oid.GetObject(OpenMode.ForRead) as PolygonMeshVertex;
                if (vtx == null) continue;

                if (isSmoothed)
                {
                    if (vtx.VertexType == Vertex3dType.FitVertex)
                        primaryVerts.Add(vtx.Position.TransformBy(transform));
                    else if (vtx.VertexType == Vertex3dType.ControlVertex)
                        controlVerts!.Add(vtx.Position.TransformBy(transform));
                }
                else if (vtx.VertexType == Vertex3dType.SimpleVertex || vtx.VertexType == Vertex3dType.ControlVertex)
                {
                    primaryVerts.Add(vtx.Position.TransformBy(transform));
                }
            }

            // Fallback to control grid if a smoothed PolygonMesh has no precomputed fit vertices
            if (isSmoothed && primaryVerts.Count < m * n && controlVerts != null &&
                pgm.MSize >= 2 && pgm.NSize >= 2 && controlVerts.Count >= pgm.MSize * pgm.NSize)
            {
                primaryVerts = controlVerts;
                m = pgm.MSize;
                n = pgm.NSize;
            }

            if (primaryVerts.Count < m * n)
                return false;

            int baseVertex = startPos / 3;
            int totalGrid = m * n;
            for (int k = 0; k < totalGrid; k++)
            {
                Point3d pt = primaryVerts[k];
                outPositions.Add(pt.X);
                outPositions.Add(pt.Y);
                outPositions.Add(pt.Z);
            }

            bool flip = IsMirrored(transform);
            int mSegs = (pgm.IsMClosed && m >= 3) ? m : m - 1;
            int nSegs = (pgm.IsNClosed && n >= 3) ? n : n - 1;

            for (int i = 0; i < mSegs; i++)
            {
                int iNext = (i + 1) % m;
                for (int j = 0; j < nSegs; j++)
                {
                    int jNext = (j + 1) % n;
                    int v00 = baseVertex + i * n + j;
                    int v10 = baseVertex + iNext * n + j;
                    int v11 = baseVertex + iNext * n + jNext;
                    int v01 = baseVertex + i * n + jNext;
                    AddTri(outIndices, v00, v10, v11, flip);
                    AddTri(outIndices, v00, v11, v01, flip);
                }
            }

            if (outIndices.Count > startIndices)
            {
                MeshWindingFixer.FixSubMeshWindingOrMakeDoubleSided(
                    outPositions, outIndices, startIndices, _backOffsetCad);
                return true;
            }
            outPositions.RemoveRange(startPos, outPositions.Count - startPos);
            return false;
        }
        catch
        {
            outPositions.RemoveRange(startPos, outPositions.Count - startPos);
            outIndices.RemoveRange(startIndices, outIndices.Count - startIndices);
            return false;
        }
    }

    private bool TryExtract3dFace(
        Autodesk.AutoCAD.DatabaseServices.Face face3d,
        Matrix3d transform,
        List<double> outPositions,
        List<int> outIndices)
    {
        try
        {
            Point3d p0 = face3d.GetVertexAt(0).TransformBy(transform);
            Point3d p1 = face3d.GetVertexAt(1).TransformBy(transform);
            Point3d p2 = face3d.GetVertexAt(2).TransformBy(transform);
            Point3d p3 = face3d.GetVertexAt(3).TransformBy(transform);

            bool hasQuad = p3.DistanceTo(p2) > 1e-4 && p3.DistanceTo(p0) > 1e-4;
            bool flip = IsMirrored(transform);

            return MeshWindingFixer.AppendDoubleSidedZeroThicknessFace(
                outPositions, outIndices,
                p0.X, p0.Y, p0.Z,
                p1.X, p1.Y, p1.Z,
                p2.X, p2.Y, p2.Z,
                hasQuad,
                p3.X, p3.Y, p3.Z,
                flip,
                _backOffsetCad);
        }
        catch
        {
            return false;
        }
    }

    private static void AddTri(List<int> indices, int i0, int i1, int i2, bool flip)
    {
        indices.Add(i0);
        if (flip)
        {
            indices.Add(i2);
            indices.Add(i1);
        }
        else
        {
            indices.Add(i1);
            indices.Add(i2);
        }
    }

    private static bool IsMirrored(Matrix3d mat)
    {
        double[] a = mat.ToArray();
        if (a.Length < 12) return false;
        double det =
            a[0] * (a[5] * a[10] - a[6] * a[9]) -
            a[1] * (a[4] * a[10] - a[6] * a[8]) +
            a[2] * (a[4] * a[9] - a[5] * a[8]);
        return det < 0.0;
    }

    private static double GetApproximateUniformScale(Matrix3d mat)
    {
        try
        {
            Vector3d vx = new Vector3d(1, 0, 0).TransformBy(mat);
            double len = vx.Length;
            return len > 1e-6 ? len : 1.0;
        }
        catch
        {
            return 1.0;
        }
    }

    public static double[] ToRowMajor4x4(Matrix3d mat)
    {
        double[] a = mat.ToArray();
        if (a.Length == 16) return a;
        return new double[]
        {
            1, 0, 0, 0,
            0, 1, 0, 0,
            0, 0, 1, 0,
            0, 0, 0, 1
        };
    }
}
