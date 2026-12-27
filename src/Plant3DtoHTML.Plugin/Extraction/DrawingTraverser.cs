using System.Diagnostics;
using System.IO;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.ProcessPower.PnP3dObjects;
using Autodesk.ProcessPower.PnP3dStructureObjects;
using Plant3DtoHTML.Core.Geometry;
using Plant3DtoHTML.Core.Links;
using Plant3DtoHTML.Core.Models;
using Plant3DtoHTML.Core.Packaging;
using AcApp = Autodesk.AutoCAD.ApplicationServices.Core.Application;

namespace Plant3DtoHTML.Plugin.Extraction;

public sealed class DetectedXrefInfo
{
    public string Name { get; set; } = "";
    public string Status { get; set; } = "Loaded";
    public bool IsLoaded { get; set; } = true;
}

public sealed class ExtractedLayerSlot
{
    public bool Reused { get; init; }
    public P3dViewSourceLayer? ReusedLayer { get; init; }
    public LayeredRawScene? ExtractedLayer { get; init; }

    public string LayerKey => Reused
        ? (ReusedLayer?.LayerKey ?? string.Empty)
        : (ExtractedLayer?.LayerKey ?? string.Empty);
}

public sealed class LayeredExtractionResult
{
    public string ModelTitle { get; init; } = string.Empty;
    public DrawingUnit SourceUnit { get; init; } = DrawingUnit.Millimeters;
    public double MetersPerUnit { get; init; } = 0.001;
    public DwgSourceLinkMetadata SourceLink { get; init; } = new();
    public List<ExtractedLayerSlot> OrderedSlots { get; init; } = new();
    public List<LayeredRawScene> ExtractedLayers { get; init; } = new();
    public List<string> Warnings { get; init; } = new();
    public int TotalExtractedComponents { get; init; }
    public int ReusedLayerCount { get; init; }
    public int SkippedProxies { get; init; }
}

public sealed class DrawingTraverser
{
    public static (DrawingUnit Unit, double MetersPerUnit) DetectDrawingUnits(Database db)
    {
        UnitsValue ins = db.Insunits;
        return ins switch
        {
            UnitsValue.Meters => (DrawingUnit.Meters, 1.0),
            UnitsValue.Inches => (DrawingUnit.Inches, 0.0254),
            UnitsValue.Feet => (DrawingUnit.Feet, 0.3048),
            UnitsValue.Centimeters => (DrawingUnit.Centimeters, 0.01),
            _ => (DrawingUnit.Millimeters, 0.001)
        };
    }

    /// <summary>
    /// Scans the active drawing for attached XREFs so the WPF Export Dialog can display a live checklist.
    /// </summary>
    public static List<DetectedXrefInfo> GetAttachedXrefs(Database db)
    {
        var list = new List<DetectedXrefInfo>();
        try
        {
            using Transaction tr = db.TransactionManager.StartTransaction();
            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            foreach (ObjectId btrId in bt)
            {
                if (tr.GetObject(btrId, OpenMode.ForRead) is BlockTableRecord btr &&
                    btr.IsFromExternalReference)
                {
                    bool loaded = btr.XrefStatus == XrefStatus.Resolved;
                    list.Add(new DetectedXrefInfo
                    {
                        Name = btr.Name ?? "XREF",
                        Status = btr.XrefStatus.ToString(),
                        IsLoaded = loaded
                    });
                }
            }
            tr.Commit();
        }
        catch
        {
            // Ignore XREF enumeration errors
        }
        return list;
    }

    public static RawSceneData ExtractScene(
        Document doc,
        ExportOptions options,
        ObjectId[]? preselectedIds,
        IProgress<(int Percent, string Status)>? progress,
        CancellationToken ct)
    {
        Database db = doc.Database;
        var (unit, metersPerUnit) = DetectDrawingUnits(db);
        string hostModelName = Path.GetFileNameWithoutExtension(doc.Name);
        if (string.IsNullOrWhiteSpace(hostModelName)) hostModelName = "Current Drawing";

        string masterPath = ResolveMasterDwgPath(doc, db);
        var sourceLink = new DwgSourceLinkMetadata
        {
            MasterDwg = !string.IsNullOrWhiteSpace(masterPath)
                ? DwgLinkTracker.CaptureFileStamp(masterPath, Path.GetFileName(masterPath), isXref: false)
                : null,
            ExportProfile = DwgExportProfileSnapshot.FromExportOptions(options),
            LastExportUtc = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ")
        };
        var recordedXrefPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var rawScene = new RawSceneData
        {
            ModelTitle = !string.IsNullOrWhiteSpace(options.ModelTitle) ? options.ModelTitle : hostModelName,
            SourceUnit = unit,
            MetersPerUnit = metersPerUnit,
            SourceLink = sourceLink
        };

        var metaExtractor = new PlantMetadataExtractor();

        // Save Plant 3D insulation display sysvars and ensure PLANTINSULATIONDISPLAY = 0 during bare extraction
        // so _symbolMeshCache[SymbolId] stays 100% bare. Skip setting if already 0; always restore in finally.
        object? savedInsulDisplay = TryGetSysVar("PLANTINSULATIONDISPLAY");
        object? savedInsulUsePartLayer = TryGetSysVar("PLANTINSULATIONUSEPARTLAYER");

        try
        {
            if (!TryAsInt(savedInsulDisplay, out int insulDisplayVal) || insulDisplayVal != 0)
            {
                TrySetIntSysVar("PLANTINSULATIONDISPLAY", 0);
            }

            var geomExtractor = new GeometryExtractor(options, metersPerUnit);
            var layerCache = new Dictionary<ObjectId, (bool IsVisible, uint ColorRgb, string Name)>();

            using Transaction tr = db.TransactionManager.StartTransaction();
            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            var modelSpace = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);

            var rootEntityIds = new List<ObjectId>();
            if (options.Scope == ExportScope.SelectionOnly && preselectedIds != null && preselectedIds.Length > 0)
            {
                rootEntityIds.AddRange(preselectedIds);
            }
            else
            {
                foreach (ObjectId id in modelSpace)
                {
                    rootEntityIds.Add(id);
                }
            }

            int totalRoot = Math.Max(1, rootEntityIds.Count);
            int processedRoot = 0;
            int nextCompId = 1;
            int visitedEntities = 0;
            double currentRootSubFrac = 0.0;
            string currentXrefLabel = "";
            var progressSw = Stopwatch.StartNew();

            void ReportExtractionProgress(bool force = false)
            {
                if (progress == null) return;
                if (!force && progressSw.ElapsedMilliseconds < 45) return;
                progressSw.Restart();
                double overallFrac = ((processedRoot - 1) + Math.Clamp(currentRootSubFrac, 0.0, 1.0)) / totalRoot;
                int pct = Math.Clamp((int)Math.Round(5.0 + overallFrac * 80.0), 5, 85);
                string scopeLabel = string.IsNullOrEmpty(currentXrefLabel)
                    ? $"Extracting 3D entities ({processedRoot:N0} / {totalRoot:N0})"
                    : $"Extracting XREF '{currentXrefLabel}' ({processedRoot:N0} / {totalRoot:N0})";
                progress.Report((pct, $"{scopeLabel} — Found {rawScene.Components.Count:N0} components..."));
            }

            void ProcessEntityRecursive(
                Entity ent,
                Matrix3d parentTransform,
                string currentModelName,
                uint inheritedBlockColor,
                int blockDepth)
            {
                ct.ThrowIfCancellationRequested();
                if (blockDepth > 12) return;

                visitedEntities++;
                if ((visitedEntities & 31) == 0)
                    ReportExtractionProgress();

                if (!ColorAndLayerResolver.IsEntityAndLayerVisible(ent, tr, layerCache))
                    return;

                if (GeometryExtractor.IsNonPhysicalMarkerEntity(ent))
                    return;

                var (layerName, colorRgb) = ColorAndLayerResolver.ResolveLayerAndColor(
                    ent, inheritedBlockColor, tr, layerCache);

                // Check if this is a BlockReference (either an XREF or a nested CAD/Revit/Inventor block)
                if (ent is BlockReference br && !br.BlockTableRecord.IsNull && br.BlockTableRecord.IsValid)
                {
                    if (tr.GetObject(br.BlockTableRecord, OpenMode.ForRead) is BlockTableRecord btr)
                    {
                        if (btr.IsFromExternalReference)
                        {
                            if (!options.IncludeXrefs) return;
                            string xrefName = btr.Name ?? "XREF";
                            if (options.SelectedXrefNames != null &&
                                !options.SelectedXrefNames.Contains(xrefName))
                            {
                                return;
                            }

                            if (btr.XrefStatus != XrefStatus.Resolved)
                            {
                                rawScene.Warnings.Add($"Skipped unresolved/unloaded XREF: {xrefName} ({btr.XrefStatus})");
                                return;
                            }

                            string? resolvedXrefPath = TryResolveXrefPath(btr, db);
                            if (!string.IsNullOrWhiteSpace(resolvedXrefPath))
                            {
                                string normalizedXrefPath = SafeGetFullPath(resolvedXrefPath);
                                if (recordedXrefPaths.Add(normalizedXrefPath))
                                {
                                    string fileName = Path.GetFileName(normalizedXrefPath);
                                    sourceLink.Xrefs.Add(DwgLinkTracker.CaptureFileStamp(
                                        normalizedXrefPath,
                                        string.IsNullOrWhiteSpace(fileName) ? xrefName : fileName,
                                        isXref: true));
                                }
                            }

                            Matrix3d xrefMat = parentTransform * br.BlockTransform;
                            bool trackXrefSubProgress = blockDepth == 0;
                            int xrefTotal = 0;
                            if (trackXrefSubProgress && progress != null)
                            {
                                foreach (ObjectId _ in btr) xrefTotal++;
                                currentXrefLabel = xrefName;
                                currentRootSubFrac = 0.0;
                                ReportExtractionProgress(force: true);
                            }

                            int xrefDone = 0;
                            foreach (ObjectId childId in btr)
                            {
                                xrefDone++;
                                if (trackXrefSubProgress && xrefTotal > 0)
                                    currentRootSubFrac = (double)xrefDone / xrefTotal;
                                if (!childId.IsValid || childId.IsErased) continue;
                                if (tr.GetObject(childId, OpenMode.ForRead, false) is Entity childEnt)
                                {
                                    ProcessEntityRecursive(childEnt, xrefMat, xrefName, colorRgb, blockDepth + 1);
                                }
                            }

                            if (trackXrefSubProgress)
                            {
                                currentXrefLabel = "";
                                currentRootSubFrac = 1.0;
                            }
                            return;
                        }

                        // Non-XREF BlockReference: check if it contains sub-blocks or Plant 3D entities
                        bool hasNestedBlocksOrPlantParts = false;
                        foreach (ObjectId childId in btr)
                        {
                            if (!childId.IsValid || childId.IsErased) continue;
                            if (tr.GetObject(childId, OpenMode.ForRead, false) is Entity ce &&
                                (ce is BlockReference || ce is Part || GeometryExtractor.IsPlantStructureEntity(ce)))
                            {
                                hasNestedBlocksOrPlantParts = true;
                                break;
                            }
                        }

                        if (hasNestedBlocksOrPlantParts)
                        {
                            Matrix3d blkMat = parentTransform * br.BlockTransform;
                            foreach (ObjectId childId in btr)
                            {
                                if (!childId.IsValid || childId.IsErased) continue;
                                if (tr.GetObject(childId, OpenMode.ForRead, false) is Entity childEnt)
                                {
                                    ProcessEntityRecursive(childEnt, blkMat, currentModelName, colorRgb, blockDepth + 1);
                                }
                            }
                            return;
                        }

                        // Pure geometry block (e.g. Inventor/Revit equipment block or custom valve block) -> extract as 1 instanced component!
                        if (!options.IncludeGenericAndProxy) return;
                        int blkCompId = nextCompId;
                        if (geomExtractor.TryExtractPureBlockInstance(blkCompId, br, btr, parentTransform, tr, layerCache, rawScene))
                        {
                            var compRec = metaExtractor.ExtractComponentRecord(
                                blkCompId, br, currentModelName, layerName, colorRgb);
                            rawScene.Components.Add(compRec);
                            nextCompId++;
                        }
                        return;
                    }
                }

                // Leaf 3D Entity (Plant 3D Pipe/Part/Equipment/Structure, Solid3d, SubDMesh, ProxyEntity, etc.)
                int cid = nextCompId;
                if (geomExtractor.TryExtractEntityGeometry(cid, ent, parentTransform, rawScene))
                {
                    var compRec = metaExtractor.ExtractComponentRecord(
                        cid, ent, currentModelName, layerName, colorRgb);
                    rawScene.Components.Add(compRec);
                    nextCompId++;
                }
            }

            foreach (ObjectId rootId in rootEntityIds)
            {
                ct.ThrowIfCancellationRequested();
                processedRoot++;
                currentRootSubFrac = 0.0;
                currentXrefLabel = "";
                if (processedRoot % 50 == 0 || processedRoot == 1 || totalRoot < 50)
                    ReportExtractionProgress();

                if (!rootId.IsValid || rootId.IsErased) continue;
                if (tr.GetObject(rootId, OpenMode.ForRead, false) is Entity ent)
                {
                    ProcessEntityRecursive(ent, Matrix3d.Identity, hostModelName, 0, blockDepth: 0);
                }
            }
            currentRootSubFrac = 1.0;
            currentXrefLabel = "";
            ReportExtractionProgress(force: true);

            rawScene.SkippedProxies = geomExtractor.SkippedProxiesCount;
            tr.Commit();
            return rawScene;
        }
        finally
        {
            TryRestoreSysVar("PLANTINSULATIONUSEPARTLAYER", savedInsulUsePartLayer);
            TryRestoreSysVar("PLANTINSULATIONDISPLAY", savedInsulDisplay);
        }
    }

    public static Matrix3d RowMajor16ToMatrix3d(double[]? values)
    {
        if (values is not { Length: 16 })
            return Matrix3d.Identity;
        return new Matrix3d(values);
    }

    /// <summary>
    /// Extracts a drawing into separate per-source-DWG layers: root ModelSpace ("HOST") plus one layer per
    /// top-level resolved XREF with its exact 16-double row-major transform and nested ChildXrefs stamps.
    /// When <paramref name="reusableLayers"/> matches an unchanged XREF (LayerKey, original path, timestamp,
    /// size, transform, and nested ChildXrefs), traversal and tessellation of that XREF are skipped completely (0 ms).
    /// </summary>
    public static LayeredExtractionResult ExtractLayeredScenes(
        Document doc,
        ExportOptions options,
        ObjectId[]? preselectedIds,
        IReadOnlyDictionary<string, P3dViewSourceLayer>? reusableLayers,
        IReadOnlyDictionary<string, string>? shadowToOriginalPathMap,
        ShadowPipingDcfReader? shadowDcfReader,
        IProgress<(int Percent, string Status)>? progress,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(options);

        Database db = doc.Database;
        var (unit, metersPerUnit) = DetectDrawingUnits(db);

        string rawMasterPath = ResolveMasterDwgPath(doc, db);
        string originalMasterPath = MapShadowToOriginal(rawMasterPath, shadowToOriginalPathMap);
        string hostModelName = Path.GetFileNameWithoutExtension(
            !string.IsNullOrWhiteSpace(originalMasterPath) ? originalMasterPath : doc.Name);
        if (string.IsNullOrWhiteSpace(hostModelName))
            hostModelName = "Current Drawing";

        DwgFileStamp? masterStamp = !string.IsNullOrWhiteSpace(originalMasterPath)
            ? CaptureOriginalStamp(originalMasterPath, rawMasterPath, Path.GetFileName(originalMasterPath), isXref: false)
            : null;

        var sourceLink = new DwgSourceLinkMetadata
        {
            MasterDwg = masterStamp,
            ExportProfile = DwgExportProfileSnapshot.FromExportOptions(options),
            LastExportUtc = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ")
        };
        var recordedSourceLinkXrefs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void RecordSourceLinkXref(DwgFileStamp stamp)
        {
            if (string.IsNullOrWhiteSpace(stamp.Path))
                return;
            string key = SafeGetFullPath(stamp.Path);
            if (recordedSourceLinkXrefs.Add(key))
                sourceLink.Xrefs.Add(stamp);
        }

        var hostScene = new RawSceneData
        {
            ModelTitle = hostModelName,
            SourceUnit = unit,
            MetersPerUnit = metersPerUnit,
            SourceLink = sourceLink
        };
        var hostChildXrefs = new List<DwgFileStamp>();
        var hostChildXrefKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var warnings = new List<string>();
        var usedLayerKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            IncrementalRefreshPlanner.HostLayerKey
        };
        var xrefSlots = new List<ExtractedLayerSlot>();
        var nonReusedXrefLayers = new List<LayeredRawScene>();
        int reusedLayerCount = 0;
        int totalExtractedComponents = 0;

        var metaExtractor = new PlantMetadataExtractor(shadowDcfReader, originalMasterPath);

        object? savedInsulDisplay = TryGetSysVar("PLANTINSULATIONDISPLAY");
        object? savedInsulUsePartLayer = TryGetSysVar("PLANTINSULATIONUSEPARTLAYER");

        try
        {
            if (!TryAsInt(savedInsulDisplay, out int insulDisplayVal) || insulDisplayVal != 0)
            {
                TrySetIntSysVar("PLANTINSULATIONDISPLAY", 0);
            }

            var geomExtractor = new GeometryExtractor(options, metersPerUnit);
            var layerCache = new Dictionary<ObjectId, (bool IsVisible, uint ColorRgb, string Name)>();

            using Transaction tr = db.TransactionManager.StartTransaction();
            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            var modelSpace = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);

            var rootEntityIds = new List<ObjectId>();
            if (options.Scope == ExportScope.SelectionOnly && preselectedIds != null && preselectedIds.Length > 0)
            {
                rootEntityIds.AddRange(preselectedIds);
            }
            else
            {
                foreach (ObjectId id in modelSpace)
                    rootEntityIds.Add(id);
            }

            int totalRoot = Math.Max(1, rootEntityIds.Count);
            int processedRoot = 0;
            int hostNextCompId = 1;
            int visitedEntities = 0;
            double currentRootSubFrac = 0.0;
            string currentXrefLabel = "";
            var progressSw = Stopwatch.StartNew();

            void ReportExtractionProgress(bool force = false)
            {
                if (progress == null) return;
                if (!force && progressSw.ElapsedMilliseconds < 45) return;
                progressSw.Restart();
                double overallFrac = ((processedRoot - 1) + Math.Clamp(currentRootSubFrac, 0.0, 1.0)) / totalRoot;
                int pct = Math.Clamp((int)Math.Round(5.0 + overallFrac * 80.0), 5, 85);
                string scopeLabel = string.IsNullOrEmpty(currentXrefLabel)
                    ? $"Extracting 3D entities ({processedRoot:N0} / {totalRoot:N0})"
                    : $"Extracting XREF '{currentXrefLabel}' ({processedRoot:N0} / {totalRoot:N0})";
                progress.Report((pct, $"{scopeLabel} — Found {totalExtractedComponents:N0} components..."));
            }

            void ProcessEntityIntoScene(
                Entity ent,
                Matrix3d parentTransform,
                string currentModelName,
                string? currentDrawingPath,
                uint inheritedBlockColor,
                int blockDepth,
                RawSceneData targetScene,
                ref int nextCompId,
                List<DwgFileStamp> nestedXrefStamps,
                HashSet<string> nestedXrefKeys)
            {
                ct.ThrowIfCancellationRequested();
                if (blockDepth > 12) return;

                visitedEntities++;
                if ((visitedEntities & 31) == 0)
                    ReportExtractionProgress();

                if (!ColorAndLayerResolver.IsEntityAndLayerVisible(ent, tr, layerCache))
                    return;

                if (GeometryExtractor.IsNonPhysicalMarkerEntity(ent))
                    return;

                var (layerName, colorRgb) = ColorAndLayerResolver.ResolveLayerAndColor(
                    ent, inheritedBlockColor, tr, layerCache);

                if (ent is BlockReference br && !br.BlockTableRecord.IsNull && br.BlockTableRecord.IsValid)
                {
                    if (tr.GetObject(br.BlockTableRecord, OpenMode.ForRead) is BlockTableRecord btr)
                    {
                        if (btr.IsFromExternalReference)
                        {
                            if (!options.IncludeXrefs) return;
                            string nestedName = btr.Name ?? "XREF";
                            if (btr.XrefStatus != XrefStatus.Resolved)
                            {
                                string warn = $"Skipped unresolved/unloaded XREF: {nestedName} ({btr.XrefStatus})";
                                targetScene.Warnings.Add(warn);
                                warnings.Add(warn);
                                return;
                            }

                            string? resolvedNested = TryResolveXrefPath(btr, db);
                            string origNested = MapShadowToOriginal(resolvedNested, shadowToOriginalPathMap);
                            if (!string.IsNullOrWhiteSpace(origNested))
                            {
                                string normKey = SafeGetFullPath(origNested);
                                DwgFileStamp nestedStamp = CaptureOriginalStamp(
                                    origNested,
                                    resolvedNested,
                                    Path.GetFileName(origNested),
                                    isXref: true);
                                RecordSourceLinkXref(nestedStamp);
                                if (nestedXrefKeys.Add(normKey))
                                    nestedXrefStamps.Add(nestedStamp);
                            }

                            Matrix3d nestedMat = parentTransform * br.BlockTransform;
                            foreach (ObjectId childId in btr)
                            {
                                if (!childId.IsValid || childId.IsErased) continue;
                                if (tr.GetObject(childId, OpenMode.ForRead, false) is Entity childEnt)
                                {
                                    ProcessEntityIntoScene(
                                        childEnt,
                                        nestedMat,
                                        nestedName,
                                        string.IsNullOrWhiteSpace(origNested) ? currentDrawingPath : origNested,
                                        colorRgb,
                                        blockDepth + 1,
                                        targetScene,
                                        ref nextCompId,
                                        nestedXrefStamps,
                                        nestedXrefKeys);
                                }
                            }
                            return;
                        }

                        bool hasNestedBlocksOrPlantParts = false;
                        foreach (ObjectId childId in btr)
                        {
                            if (!childId.IsValid || childId.IsErased) continue;
                            if (tr.GetObject(childId, OpenMode.ForRead, false) is Entity ce &&
                                (ce is BlockReference || ce is Part || GeometryExtractor.IsPlantStructureEntity(ce)))
                            {
                                hasNestedBlocksOrPlantParts = true;
                                break;
                            }
                        }

                        if (hasNestedBlocksOrPlantParts)
                        {
                            Matrix3d blkMat = parentTransform * br.BlockTransform;
                            foreach (ObjectId childId in btr)
                            {
                                if (!childId.IsValid || childId.IsErased) continue;
                                if (tr.GetObject(childId, OpenMode.ForRead, false) is Entity childEnt)
                                {
                                    ProcessEntityIntoScene(
                                        childEnt,
                                        blkMat,
                                        currentModelName,
                                        currentDrawingPath,
                                        colorRgb,
                                        blockDepth + 1,
                                        targetScene,
                                        ref nextCompId,
                                        nestedXrefStamps,
                                        nestedXrefKeys);
                                }
                            }
                            return;
                        }

                        if (!options.IncludeGenericAndProxy) return;
                        int blkCompId = nextCompId;
                        if (geomExtractor.TryExtractPureBlockInstance(blkCompId, br, btr, parentTransform, tr, layerCache, targetScene))
                        {
                            var compRec = metaExtractor.ExtractComponentRecord(
                                blkCompId, br, currentModelName, layerName, colorRgb, currentDrawingPath);
                            targetScene.Components.Add(compRec);
                            nextCompId++;
                            totalExtractedComponents++;
                        }
                        return;
                    }
                }

                int cid = nextCompId;
                if (geomExtractor.TryExtractEntityGeometry(cid, ent, parentTransform, targetScene))
                {
                    var compRec = metaExtractor.ExtractComponentRecord(
                        cid, ent, currentModelName, layerName, colorRgb, currentDrawingPath);
                    targetScene.Components.Add(compRec);
                    nextCompId++;
                    totalExtractedComponents++;
                }
            }

            foreach (ObjectId rootId in rootEntityIds)
            {
                ct.ThrowIfCancellationRequested();
                processedRoot++;
                currentRootSubFrac = 0.0;
                currentXrefLabel = "";
                if (processedRoot % 50 == 0 || processedRoot == 1 || totalRoot < 50)
                    ReportExtractionProgress();

                if (!rootId.IsValid || rootId.IsErased) continue;
                if (tr.GetObject(rootId, OpenMode.ForRead, false) is not Entity ent)
                    continue;

                // Top-level resolved XREF -> separate per-DWG layer (with 0 ms reuse skip when unchanged)
                if (ent is BlockReference rootBr &&
                    !rootBr.BlockTableRecord.IsNull &&
                    rootBr.BlockTableRecord.IsValid &&
                    ColorAndLayerResolver.IsEntityAndLayerVisible(rootBr, tr, layerCache) &&
                    tr.GetObject(rootBr.BlockTableRecord, OpenMode.ForRead) is BlockTableRecord rootBtr &&
                    rootBtr.IsFromExternalReference)
                {
                    if (!options.IncludeXrefs)
                        continue;

                    string xrefName = rootBtr.Name ?? "XREF";
                    if (options.SelectedXrefNames != null &&
                        !options.SelectedXrefNames.Contains(xrefName))
                    {
                        continue;
                    }

                    if (rootBtr.XrefStatus != XrefStatus.Resolved)
                    {
                        string warn = $"Skipped unresolved/unloaded XREF: {xrefName} ({rootBtr.XrefStatus})";
                        hostScene.Warnings.Add(warn);
                        warnings.Add(warn);
                        continue;
                    }

                    Matrix3d xrefMat = rootBr.BlockTransform;
                    double[] xform16 = GeometryExtractor.ToRowMajor4x4(xrefMat);
                    string layerKey = AllocateUniqueLayerKey(
                        IncrementalRefreshPlanner.BuildLayerKey(isHost: false, xrefName, xform16),
                        usedLayerKeys);

                    string? resolvedXrefPath = TryResolveXrefPath(rootBtr, db);
                    string originalXrefPath = MapShadowToOriginal(resolvedXrefPath, shadowToOriginalPathMap);
                    string displayFileName = !string.IsNullOrWhiteSpace(originalXrefPath)
                        ? Path.GetFileName(originalXrefPath)
                        : xrefName;

                    DwgFileStamp xrefStamp = !string.IsNullOrWhiteSpace(originalXrefPath)
                        ? CaptureOriginalStamp(originalXrefPath, resolvedXrefPath, displayFileName, isXref: true)
                        : new DwgFileStamp(xrefName, string.Empty, default, 0, isXref: true);
                    RecordSourceLinkXref(xrefStamp);

                    List<DwgFileStamp> cheapNestedChildren = CollectNestedChildXrefStampsCheap(
                        rootBtr, db, shadowToOriginalPathMap);

                    if (TryFindReusableLayer(reusableLayers, layerKey, out P3dViewSourceLayer? candidate) &&
                        candidate != null &&
                        IsReusableXrefMatch(candidate, originalXrefPath, xrefStamp, xform16, cheapNestedChildren))
                    {
                        foreach (var childStamp in cheapNestedChildren)
                            RecordSourceLinkXref(childStamp);

                        P3dViewSourceLayer reusedClone = candidate.Clone();
                        reusedClone.LayerKey = layerKey;
                        xrefSlots.Add(new ExtractedLayerSlot
                        {
                            Reused = true,
                            ReusedLayer = reusedClone
                        });
                        reusedLayerCount++;
                        continue;
                    }

                    var (_, rootColorRgb) = ColorAndLayerResolver.ResolveLayerAndColor(rootBr, 0, tr, layerCache);
                    var xrefScene = new RawSceneData
                    {
                        ModelTitle = xrefName,
                        SourceUnit = unit,
                        MetersPerUnit = metersPerUnit
                    };
                    var layerChildXrefs = new List<DwgFileStamp>();
                    var layerChildXrefKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    // Pre-record any nested XREF definitions found in the XREF's block table
                    foreach (var childStamp in cheapNestedChildren)
                    {
                        RecordSourceLinkXref(childStamp);
                        if (!string.IsNullOrWhiteSpace(childStamp.Path) &&
                            layerChildXrefKeys.Add(SafeGetFullPath(childStamp.Path)))
                        {
                            layerChildXrefs.Add(childStamp);
                        }
                    }

                    int xrefTotal = 0;
                    if (progress != null)
                    {
                        foreach (ObjectId _ in rootBtr) xrefTotal++;
                        currentXrefLabel = xrefName;
                        currentRootSubFrac = 0.0;
                        ReportExtractionProgress(force: true);
                    }

                    int xrefNextCompId = 1;
                    int xrefDone = 0;
                    foreach (ObjectId childId in rootBtr)
                    {
                        xrefDone++;
                        if (progress != null && xrefTotal > 0)
                            currentRootSubFrac = (double)xrefDone / xrefTotal;
                        if (!childId.IsValid || childId.IsErased) continue;
                        if (tr.GetObject(childId, OpenMode.ForRead, false) is Entity childEnt)
                        {
                            ProcessEntityIntoScene(
                                childEnt,
                                xrefMat,
                                xrefName,
                                originalXrefPath,
                                rootColorRgb,
                                blockDepth: 1,
                                xrefScene,
                                ref xrefNextCompId,
                                layerChildXrefs,
                                layerChildXrefKeys);
                        }
                    }

                    currentXrefLabel = "";
                    currentRootSubFrac = 1.0;

                    var layeredXref = new LayeredRawScene
                    {
                        LayerKey = layerKey,
                        SourceName = xrefName,
                        SourceDwgPath = originalXrefPath,
                        IsHost = false,
                        LastWriteUtc = xrefStamp.LastWriteUtc,
                        FileSizeBytes = xrefStamp.FileSizeBytes,
                        XrefTransform4x4 = xform16,
                        ChildXrefs = layerChildXrefs.Count > 0 ? layerChildXrefs : null,
                        RawScene = xrefScene
                    };

                    xrefSlots.Add(new ExtractedLayerSlot
                    {
                        Reused = false,
                        ExtractedLayer = layeredXref
                    });
                    nonReusedXrefLayers.Add(layeredXref);
                    continue;
                }

                // Root host ModelSpace entity
                ProcessEntityIntoScene(
                    ent,
                    Matrix3d.Identity,
                    hostModelName,
                    originalMasterPath,
                    0,
                    blockDepth: 0,
                    hostScene,
                    ref hostNextCompId,
                    hostChildXrefs,
                    hostChildXrefKeys);
            }

            currentRootSubFrac = 1.0;
            currentXrefLabel = "";
            ReportExtractionProgress(force: true);

            hostScene.SkippedProxies = geomExtractor.SkippedProxiesCount;
            tr.Commit();

            var hostLayer = new LayeredRawScene
            {
                LayerKey = IncrementalRefreshPlanner.HostLayerKey,
                SourceName = hostModelName,
                SourceDwgPath = originalMasterPath,
                IsHost = true,
                LastWriteUtc = masterStamp?.LastWriteUtc ?? default,
                FileSizeBytes = masterStamp?.FileSizeBytes ?? 0,
                XrefTransform4x4 = null,
                ChildXrefs = hostChildXrefs.Count > 0 ? hostChildXrefs : null,
                RawScene = hostScene
            };

            var orderedSlots = new List<ExtractedLayerSlot>(1 + xrefSlots.Count)
            {
                new ExtractedLayerSlot
                {
                    Reused = false,
                    ExtractedLayer = hostLayer
                }
            };
            orderedSlots.AddRange(xrefSlots);

            var extractedLayers = new List<LayeredRawScene>(1 + nonReusedXrefLayers.Count)
            {
                hostLayer
            };
            extractedLayers.AddRange(nonReusedXrefLayers);

            string overallTitle = !string.IsNullOrWhiteSpace(options.ModelTitle)
                ? options.ModelTitle
                : hostModelName;

            return new LayeredExtractionResult
            {
                ModelTitle = overallTitle,
                SourceUnit = unit,
                MetersPerUnit = metersPerUnit,
                SourceLink = sourceLink,
                OrderedSlots = orderedSlots,
                ExtractedLayers = extractedLayers,
                Warnings = warnings,
                TotalExtractedComponents = totalExtractedComponents,
                ReusedLayerCount = reusedLayerCount,
                SkippedProxies = geomExtractor.SkippedProxiesCount
            };
        }
        finally
        {
            TryRestoreSysVar("PLANTINSULATIONUSEPARTLAYER", savedInsulUsePartLayer);
            TryRestoreSysVar("PLANTINSULATIONDISPLAY", savedInsulDisplay);
        }
    }

    /// <summary>
    /// Fast single-XREF (or single-DWG) layered extraction applying <paramref name="xrefTransform"/> directly
    /// to all root ModelSpace entities so geometry lands in Master CAD World Coordinates without opening Master.dwg.
    /// </summary>
    public static LayeredRawScene ExtractSingleDwgLayer(
        Document doc,
        ExportOptions options,
        Matrix3d xrefTransform,
        string sourceName,
        string layerKey,
        string originalDwgPath,
        ShadowPipingDcfReader? shadowDcfReader,
        CancellationToken ct,
        IReadOnlyDictionary<string, string>? shadowToOriginalPathMap = null)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(options);

        Database db = doc.Database;
        var (unit, metersPerUnit) = DetectDrawingUnits(db);

        string rawDocPath = ResolveMasterDwgPath(doc, db);
        string effectiveOrigPath = !string.IsNullOrWhiteSpace(originalDwgPath)
            ? SafeGetFullPath(originalDwgPath)
            : MapShadowToOriginal(rawDocPath, shadowToOriginalPathMap);

        string resolvedSourceName = !string.IsNullOrWhiteSpace(sourceName)
            ? sourceName.Trim()
            : Path.GetFileNameWithoutExtension(
                !string.IsNullOrWhiteSpace(effectiveOrigPath) ? effectiveOrigPath : doc.Name);
        if (string.IsNullOrWhiteSpace(resolvedSourceName))
            resolvedSourceName = "XREF";

        bool isHost = string.Equals(layerKey, IncrementalRefreshPlanner.HostLayerKey, StringComparison.OrdinalIgnoreCase);
        double[]? xform16 = isHost ? null : GeometryExtractor.ToRowMajor4x4(xrefTransform);
        string resolvedLayerKey = !string.IsNullOrWhiteSpace(layerKey)
            ? layerKey.Trim()
            : IncrementalRefreshPlanner.BuildLayerKey(isHost, resolvedSourceName, xform16);

        DwgFileStamp stamp = !string.IsNullOrWhiteSpace(effectiveOrigPath)
            ? CaptureOriginalStamp(effectiveOrigPath, rawDocPath, Path.GetFileName(effectiveOrigPath), isXref: !isHost)
            : new DwgFileStamp(resolvedSourceName, string.Empty, default, 0, isXref: !isHost);

        var rawScene = new RawSceneData
        {
            ModelTitle = resolvedSourceName,
            SourceUnit = unit,
            MetersPerUnit = metersPerUnit
        };

        var childXrefs = new List<DwgFileStamp>();
        var childXrefKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        HashSet<string>? normalizedExcludedXrefPaths = null;
        if (options.ExcludedXrefPaths is { Count: > 0 })
        {
            normalizedExcludedXrefPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string excludedPath in options.ExcludedXrefPaths)
            {
                if (!string.IsNullOrWhiteSpace(excludedPath))
                    normalizedExcludedXrefPaths.Add(NormalizePathKey(excludedPath));
            }
            if (normalizedExcludedXrefPaths.Count == 0)
                normalizedExcludedXrefPaths = null;
        }
        var metaExtractor = new PlantMetadataExtractor(shadowDcfReader, effectiveOrigPath);

        object? savedInsulDisplay = TryGetSysVar("PLANTINSULATIONDISPLAY");
        object? savedInsulUsePartLayer = TryGetSysVar("PLANTINSULATIONUSEPARTLAYER");

        try
        {
            if (!TryAsInt(savedInsulDisplay, out int insulDisplayVal) || insulDisplayVal != 0)
            {
                TrySetIntSysVar("PLANTINSULATIONDISPLAY", 0);
            }

            var geomExtractor = new GeometryExtractor(options, metersPerUnit);
            var layerCache = new Dictionary<ObjectId, (bool IsVisible, uint ColorRgb, string Name)>();

            using Transaction tr = db.TransactionManager.StartTransaction();
            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            var modelSpace = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);

            int nextCompId = 1;

            void ProcessEntityRecursive(
                Entity ent,
                Matrix3d parentTransform,
                string currentModelName,
                string? currentDrawingPath,
                uint inheritedBlockColor,
                int blockDepth)
            {
                ct.ThrowIfCancellationRequested();
                if (blockDepth > 12) return;

                if (!ColorAndLayerResolver.IsEntityAndLayerVisible(ent, tr, layerCache))
                    return;

                if (GeometryExtractor.IsNonPhysicalMarkerEntity(ent))
                    return;

                var (layerName, colorRgb) = ColorAndLayerResolver.ResolveLayerAndColor(
                    ent, inheritedBlockColor, tr, layerCache);

                if (ent is BlockReference br && !br.BlockTableRecord.IsNull && br.BlockTableRecord.IsValid)
                {
                    if (tr.GetObject(br.BlockTableRecord, OpenMode.ForRead) is BlockTableRecord btr)
                    {
                        if (btr.IsFromExternalReference)
                        {
                            if (!options.IncludeXrefs) return;
                            string nestedName = btr.Name ?? "XREF";
                            if (btr.XrefStatus != XrefStatus.Resolved)
                            {
                                rawScene.Warnings.Add($"Skipped unresolved/unloaded XREF: {nestedName} ({btr.XrefStatus})");
                                return;
                            }

                            string? resolvedNested = TryResolveXrefPath(btr, db);
                            string origNested = MapShadowToOriginal(resolvedNested, shadowToOriginalPathMap);
                            if (!string.IsNullOrWhiteSpace(origNested))
                            {
                                string normKey = NormalizePathKey(origNested);
                                if (normalizedExcludedXrefPaths != null &&
                                    normalizedExcludedXrefPaths.Contains(normKey))
                                {
                                    rawScene.Warnings.Add(
                                        $"Skipped cross-XREF '{nestedName}' (already selected directly in federation)");
                                    return;
                                }

                                if (childXrefKeys.Add(normKey))
                                {
                                    childXrefs.Add(CaptureOriginalStamp(
                                        origNested,
                                        resolvedNested,
                                        Path.GetFileName(origNested),
                                        isXref: true));
                                }
                            }

                            Matrix3d nestedMat = parentTransform * br.BlockTransform;
                            foreach (ObjectId childId in btr)
                            {
                                if (!childId.IsValid || childId.IsErased) continue;
                                if (tr.GetObject(childId, OpenMode.ForRead, false) is Entity childEnt)
                                {
                                    ProcessEntityRecursive(
                                        childEnt,
                                        nestedMat,
                                        nestedName,
                                        string.IsNullOrWhiteSpace(origNested) ? currentDrawingPath : origNested,
                                        colorRgb,
                                        blockDepth + 1);
                                }
                            }
                            return;
                        }

                        bool hasNestedBlocksOrPlantParts = false;
                        foreach (ObjectId childId in btr)
                        {
                            if (!childId.IsValid || childId.IsErased) continue;
                            if (tr.GetObject(childId, OpenMode.ForRead, false) is Entity ce &&
                                (ce is BlockReference || ce is Part || GeometryExtractor.IsPlantStructureEntity(ce)))
                            {
                                hasNestedBlocksOrPlantParts = true;
                                break;
                            }
                        }

                        if (hasNestedBlocksOrPlantParts)
                        {
                            Matrix3d blkMat = parentTransform * br.BlockTransform;
                            foreach (ObjectId childId in btr)
                            {
                                if (!childId.IsValid || childId.IsErased) continue;
                                if (tr.GetObject(childId, OpenMode.ForRead, false) is Entity childEnt)
                                {
                                    ProcessEntityRecursive(
                                        childEnt,
                                        blkMat,
                                        currentModelName,
                                        currentDrawingPath,
                                        colorRgb,
                                        blockDepth + 1);
                                }
                            }
                            return;
                        }

                        if (!options.IncludeGenericAndProxy) return;
                        int blkCompId = nextCompId;
                        if (geomExtractor.TryExtractPureBlockInstance(blkCompId, br, btr, parentTransform, tr, layerCache, rawScene))
                        {
                            var compRec = metaExtractor.ExtractComponentRecord(
                                blkCompId, br, currentModelName, layerName, colorRgb, currentDrawingPath);
                            rawScene.Components.Add(compRec);
                            nextCompId++;
                        }
                        return;
                    }
                }

                int cid = nextCompId;
                if (geomExtractor.TryExtractEntityGeometry(cid, ent, parentTransform, rawScene))
                {
                    var compRec = metaExtractor.ExtractComponentRecord(
                        cid, ent, currentModelName, layerName, colorRgb, currentDrawingPath);
                    rawScene.Components.Add(compRec);
                    nextCompId++;
                }
            }

            foreach (ObjectId rootId in modelSpace)
            {
                ct.ThrowIfCancellationRequested();
                if (!rootId.IsValid || rootId.IsErased) continue;
                if (tr.GetObject(rootId, OpenMode.ForRead, false) is Entity ent)
                {
                    ProcessEntityRecursive(
                        ent,
                        xrefTransform,
                        resolvedSourceName,
                        effectiveOrigPath,
                        0,
                        blockDepth: 0);
                }
            }

            rawScene.SkippedProxies = geomExtractor.SkippedProxiesCount;
            tr.Commit();

            return new LayeredRawScene
            {
                LayerKey = resolvedLayerKey,
                SourceName = resolvedSourceName,
                SourceDwgPath = effectiveOrigPath,
                IsHost = isHost,
                LastWriteUtc = stamp.LastWriteUtc,
                FileSizeBytes = stamp.FileSizeBytes,
                XrefTransform4x4 = xform16,
                ChildXrefs = childXrefs.Count > 0 ? childXrefs : null,
                RawScene = rawScene
            };
        }
        finally
        {
            TryRestoreSysVar("PLANTINSULATIONUSEPARTLAYER", savedInsulUsePartLayer);
            TryRestoreSysVar("PLANTINSULATIONDISPLAY", savedInsulDisplay);
        }
    }

    private static string AllocateUniqueLayerKey(string baseKey, HashSet<string> usedKeys)
    {
        if (usedKeys.Add(baseKey))
            return baseKey;

        for (int suffix = 2; ; suffix++)
        {
            string candidate = $"{baseKey}#{suffix}";
            if (usedKeys.Add(candidate))
                return candidate;
        }
    }

    private static bool TryFindReusableLayer(
        IReadOnlyDictionary<string, P3dViewSourceLayer>? reusableLayers,
        string layerKey,
        out P3dViewSourceLayer? layer)
    {
        layer = null;
        if (reusableLayers == null || reusableLayers.Count == 0)
            return false;

        if (reusableLayers.TryGetValue(layerKey, out layer) && layer != null)
            return true;

        foreach (var kv in reusableLayers)
        {
            if (string.Equals(kv.Key, layerKey, StringComparison.OrdinalIgnoreCase) && kv.Value != null)
            {
                layer = kv.Value;
                return true;
            }
        }

        return false;
    }

    private static List<DwgFileStamp> CollectNestedChildXrefStampsCheap(
        BlockTableRecord rootXrefBtr,
        Database hostDb,
        IReadOnlyDictionary<string, string>? shadowToOriginalPathMap)
    {
        var stamps = new List<DwgFileStamp>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visitedDbs = new HashSet<IntPtr>();

        void ScanXrefDatabase(Database? xrefDb, int depth)
        {
            if (xrefDb == null || depth > 8)
                return;

            IntPtr ptr = xrefDb.UnmanagedObject;
            if (ptr == IntPtr.Zero || !visitedDbs.Add(ptr))
                return;

            try
            {
                using Transaction subTr = xrefDb.TransactionManager.StartTransaction();
                var subBt = (BlockTable)subTr.GetObject(xrefDb.BlockTableId, OpenMode.ForRead);
                foreach (ObjectId btrId in subBt)
                {
                    if (!btrId.IsValid || btrId.IsErased) continue;
                    if (subTr.GetObject(btrId, OpenMode.ForRead) is BlockTableRecord subBtr &&
                        subBtr.IsFromExternalReference &&
                        subBtr.XrefStatus == XrefStatus.Resolved)
                    {
                        string? resolved = TryResolveXrefPath(subBtr, hostDb);
                        string orig = MapShadowToOriginal(resolved, shadowToOriginalPathMap);
                        if (!string.IsNullOrWhiteSpace(orig))
                        {
                            string key = SafeGetFullPath(orig);
                            if (seenPaths.Add(key))
                            {
                                stamps.Add(CaptureOriginalStamp(
                                    orig,
                                    resolved,
                                    Path.GetFileName(orig),
                                    isXref: true));
                            }
                        }

                        Database? deeperDb = null;
                        try { deeperDb = subBtr.GetXrefDatabase(false); } catch { /* ignore */ }
                        if (deeperDb != null)
                            ScanXrefDatabase(deeperDb, depth + 1);
                    }
                }
                subTr.Commit();
            }
            catch
            {
                // Best-effort nested XREF discovery
            }
        }

        try
        {
            Database? rootXrefDb = rootXrefBtr.GetXrefDatabase(false);
            if (rootXrefDb != null)
                ScanXrefDatabase(rootXrefDb, 0);
        }
        catch
        {
            // Ignore
        }

        return stamps;
    }

    private static bool IsReusableXrefMatch(
        P3dViewSourceLayer candidate,
        string originalXrefPath,
        DwgFileStamp currentStamp,
        double[] currentXform16,
        List<DwgFileStamp> currentChildXrefs)
    {
        if (string.IsNullOrWhiteSpace(originalXrefPath) || string.IsNullOrWhiteSpace(candidate.SourceDwgPath))
            return false;

        if (!string.Equals(SafeGetFullPath(candidate.SourceDwgPath), SafeGetFullPath(originalXrefPath), StringComparison.OrdinalIgnoreCase))
            return false;

        if (!IncrementalRefreshPlanner.AreTransformsEqual(candidate.XrefTransform4x4, currentXform16))
            return false;

        if (!DoStampsMatch(candidate.LastWriteUtc, candidate.FileSizeBytes, currentStamp.LastWriteUtc, currentStamp.FileSizeBytes))
            return false;

        var candidateChildren = new Dictionary<string, DwgFileStamp>(StringComparer.OrdinalIgnoreCase);
        if (candidate.ChildXrefs != null)
        {
            foreach (var c in candidate.ChildXrefs)
            {
                if (c != null && !string.IsNullOrWhiteSpace(c.Path))
                    candidateChildren[SafeGetFullPath(c.Path)] = c;
            }
        }

        var currentChildren = new Dictionary<string, DwgFileStamp>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in currentChildXrefs)
        {
            if (c != null && !string.IsNullOrWhiteSpace(c.Path))
                currentChildren[SafeGetFullPath(c.Path)] = c;
        }

        if (candidateChildren.Count != currentChildren.Count)
            return false;

        foreach (var kv in candidateChildren)
        {
            if (!currentChildren.TryGetValue(kv.Key, out DwgFileStamp? diskChild))
                return false;

            if (!DoStampsMatch(kv.Value.LastWriteUtc, kv.Value.FileSizeBytes, diskChild.LastWriteUtc, diskChild.FileSizeBytes))
                return false;
        }

        return true;
    }

    private static bool DoStampsMatch(DateTime recordedRaw, long recordedSize, DateTime diskRaw, long diskSize)
    {
        if (recordedRaw == default || diskRaw == default)
            return false;

        if (recordedSize != diskSize)
            return false;

        DateTime recordedUtc = recordedRaw.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(recordedRaw, DateTimeKind.Utc)
            : recordedRaw.ToUniversalTime();
        DateTime diskUtc = diskRaw.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(diskRaw, DateTimeKind.Utc)
            : diskRaw.ToUniversalTime();

        return Math.Abs((diskUtc - recordedUtc).TotalSeconds) <= DwgLinkTracker.TimestampToleranceSeconds;
    }

    private static DwgFileStamp CaptureOriginalStamp(
        string originalPath,
        string? fallbackPath,
        string displayName,
        bool isXref)
    {
        if (!string.IsNullOrWhiteSpace(originalPath) && File.Exists(originalPath))
            return DwgLinkTracker.CaptureFileStamp(originalPath, displayName, isXref);

        if (!string.IsNullOrWhiteSpace(fallbackPath) && File.Exists(fallbackPath))
        {
            DwgFileStamp fb = DwgLinkTracker.CaptureFileStamp(fallbackPath, displayName, isXref);
            return new DwgFileStamp(displayName, originalPath, fb.LastWriteUtc, fb.FileSizeBytes, isXref);
        }

        return new DwgFileStamp(displayName, originalPath, default, 0, isXref);
    }

    private static string MapShadowToOriginal(
        string? candidatePath,
        IReadOnlyDictionary<string, string>? shadowToOriginalPathMap)
    {
        if (string.IsNullOrWhiteSpace(candidatePath))
            return string.Empty;

        string full = SafeGetFullPath(candidatePath);
        if (shadowToOriginalPathMap == null || shadowToOriginalPathMap.Count == 0)
            return full;

        if (shadowToOriginalPathMap.TryGetValue(full, out string? mapped) && !string.IsNullOrWhiteSpace(mapped))
            return SafeGetFullPath(mapped);

        foreach (var kv in shadowToOriginalPathMap)
        {
            if (string.Equals(SafeGetFullPath(kv.Key), full, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(kv.Value))
            {
                return SafeGetFullPath(kv.Value);
            }
        }

        return full;
    }

    internal static string? TryResolveXrefPath(BlockTableRecord btr, Database hostDb)
    {
        try
        {
            Database? xrefDb = btr.GetXrefDatabase(false);
            if (!string.IsNullOrWhiteSpace(xrefDb?.Filename))
                return xrefDb.Filename;
        }
        catch { /* ignore */ }

        try
        {
            string rawPath = btr.PathName;
            if (!string.IsNullOrWhiteSpace(rawPath))
            {
                Database lookupDb = btr.Database ?? hostDb;
                try
                {
                    string found = HostApplicationServices.Current.FindFile(
                        rawPath, lookupDb, FindFileHint.XRefDrawing);
                    if (!string.IsNullOrWhiteSpace(found))
                        return found;
                }
                catch { /* ignore */ }

                if (!ReferenceEquals(lookupDb, hostDb))
                {
                    try
                    {
                        string found = HostApplicationServices.Current.FindFile(
                            rawPath, hostDb, FindFileHint.XRefDrawing);
                        if (!string.IsNullOrWhiteSpace(found))
                            return found;
                    }
                    catch { /* ignore */ }
                }

                if (Path.IsPathRooted(rawPath))
                    return rawPath;
            }
        }
        catch { /* ignore */ }

        return null;
    }

    private static string ResolveMasterDwgPath(Document doc, Database db)
    {
        string docName = doc.Name ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(docName) && File.Exists(docName))
            return SafeGetFullPath(docName);

        string dbFile = db.Filename ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(dbFile) && File.Exists(dbFile))
            return SafeGetFullPath(dbFile);

        if (!string.IsNullOrWhiteSpace(docName))
            return SafeGetFullPath(docName);

        return string.IsNullOrWhiteSpace(dbFile) ? string.Empty : SafeGetFullPath(dbFile);
    }

    internal static string NormalizePathKey(string path)
    {
        return SafeGetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static string SafeGetFullPath(string path)
    {
        try { return Path.GetFullPath(path.Trim()); }
        catch { return path.Trim(); }
    }

    internal static object? TryGetSysVar(string name)
    {
        try { return AcApp.GetSystemVariable(name); }
        catch { return null; }
    }

    internal static void TrySetIntSysVar(string name, int value)
    {
        try
        {
            AcApp.SetSystemVariable(name, (short)value);
        }
        catch
        {
            try { AcApp.SetSystemVariable(name, value); }
            catch { /* sysvar not available in this profile */ }
        }
    }

    internal static void TryRestoreSysVar(string name, object? savedValue)
    {
        if (savedValue == null) return;
        try
        {
            object? current = TryGetSysVar(name);
            if (current != null && Equals(current, savedValue))
                return;
            if (TryAsInt(current, out int curInt) && TryAsInt(savedValue, out int savedInt) && curInt == savedInt)
                return;
            AcApp.SetSystemVariable(name, savedValue);
        }
        catch { /* ignore */ }
    }

    private static bool TryAsInt(object? value, out int result)
    {
        result = 0;
        if (value == null) return false;
        try
        {
            result = Convert.ToInt32(value);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
