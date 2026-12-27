using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Plant3DtoHTML.Core.Geometry;
using Plant3DtoHTML.Core.Links;
using Plant3DtoHTML.Core.Models;
using Plant3DtoHTML.Core.Serialization;

namespace Plant3DtoHTML.Core.Packaging;

/// <summary>
/// Snapshot of an existing exported model (.p3dview, .html, ChunkedFolder, or .p3dweb)
/// inspected prior to a DWG Refresh so WorldOriginCad, Reviews, and Appended packages are preserved.
/// </summary>
public sealed class ExistingModelState
{
    public bool Exists { get; init; }
    public bool IsEncrypted { get; init; }
    public Vec3d? WorldOriginCad { get; init; }
    public DwgSourceLinkMetadata? SourceLink { get; init; }
    public string ReviewJson { get; init; } = "{}";
    public long ReviewUpdatedAt { get; init; }
    public int ReviewPinsCount { get; init; }
    public int ReviewViewpointsCount { get; init; }
    public IReadOnlyList<P3dViewAppendedPackage> AppendedPackages { get; init; } = Array.Empty<P3dViewAppendedPackage>();
    public OutputMode Mode { get; init; } = OutputMode.DesktopPackage;
    public string ExportId { get; init; } = string.Empty;
    public IReadOnlyList<P3dViewSourceLayer>? SourceLayers { get; init; }
}

/// <summary>
/// Input layer representing a single source DWG (Host or top-level XREF) prior to parallel compilation.
/// </summary>
public sealed class LayeredRawScene
{
    public string LayerKey { get; set; } = string.Empty;
    public string SourceName { get; set; } = string.Empty;
    public string SourceDwgPath { get; set; } = string.Empty;
    public bool IsHost { get; set; }
    public DateTime LastWriteUtc { get; set; }
    public long FileSizeBytes { get; set; }
    public double[]? XrefTransform4x4 { get; set; }
    public List<DwgFileStamp>? ChildXrefs { get; set; }
    public RawSceneData RawScene { get; set; } = new();
}

/// <summary>
/// Compiled single source-DWG layer with its serialized P3DW chunk slice and manifest metadata.
/// </summary>
public sealed class CompiledLayerEntry
{
    public P3dViewSourceLayer Layer { get; init; } = new();
    public CompiledScene Compiled { get; init; } = new();
    public List<byte[]> Chunks { get; init; } = new();
}

/// <summary>
/// Result of <see cref="HtmlPackager.CompileLayered"/> containing all compiled per-DWG layers
/// sharing a single locked CAD world origin.
/// </summary>
public sealed class CompiledLayeredScene
{
    public string ExportId { get; set; } = Guid.NewGuid().ToString("N");
    public string ModelTitle { get; set; } = "Plant 3D Model";
    public DrawingUnit SourceUnit { get; set; } = DrawingUnit.Millimeters;
    public double MetersPerUnit { get; set; } = 0.001;
    public Vec3d WorldOriginCad { get; set; }
    public BBox3d WorldBBoxCad { get; set; }
    public DwgSourceLinkMetadata? SourceLink { get; set; }
    public List<CompiledLayerEntry> Layers { get; init; } = new();
    public List<byte[]> AllChunks { get; init; } = new();
    public List<P3dViewSourceLayer> SourceLayers { get; init; } = new();
    public int TotalComponents { get; init; }
    public long TotalTriangles { get; init; }
    public int ParametricPipes { get; init; }
    public int InsulatedPipes { get; init; }
    public int InsulatedFittings { get; init; }
    public int UniquePrototypes { get; init; }
    public int InstancedParts { get; init; }
    public int BatchedParts { get; init; }
    public int TotalBatches { get; init; }
    public int SkippedProxies { get; init; }
    public List<string> Warnings { get; init; } = new();
}

public static class HtmlPackager
{
    private const string EmbeddedReviewPlaceholder = "<script id=\"p3d-embedded-review-data\" type=\"application/json\">{}</script>";

    private static readonly JsonSerializerOptions SourceLinkJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>
    /// Inspects an existing exported model (.p3dview, .html, ChunkedFolder, or .p3dweb) and extracts its
    /// locked WorldOriginCad, SourceLink, ReviewJson/counts, AppendedPackages, Mode, and encryption flag.
    /// For encrypted .p3dview files: passing null/empty password reads public manifest metadata (IsEncrypted = true,
    /// WorldOriginCad, SourceLink, review counts) without throwing; passing a password decrypts full reviews &amp; appended packages
    /// (throwing CryptographicException if wrong).
    /// </summary>
    public static ExistingModelState ReadExistingModelState(string targetPath, string? password = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);

        string fullPath = Path.GetFullPath(targetPath);
        if (Directory.Exists(fullPath))
        {
            string indexPath = Path.Combine(fullPath, "index.html");
            if (File.Exists(indexPath))
                fullPath = indexPath;
            else
                return new ExistingModelState { Exists = false, Mode = OutputMode.ChunkedFolder };
        }

        if (!File.Exists(fullPath))
            return new ExistingModelState { Exists = false, Mode = GuessModeFromPath(fullPath) };

        string ext = Path.GetExtension(fullPath);
        bool isP3dView = ext.Equals(".p3dview", StringComparison.OrdinalIgnoreCase) || HasP3dViewMagic(fullPath);

        if (isP3dView)
        {
            P3dViewManifest manifest = P3dViewContainer.ReadManifest(fullPath);
            if (manifest.Encrypted && string.IsNullOrEmpty(password))
            {
                return new ExistingModelState
                {
                    Exists = true,
                    IsEncrypted = true,
                    WorldOriginCad = ToVec3d(manifest.WorldOriginCad),
                    SourceLink = manifest.SourceLink,
                    ReviewJson = "{}",
                    ReviewUpdatedAt = manifest.ReviewUpdatedAt,
                    ReviewPinsCount = manifest.ReviewPinsCount,
                    ReviewViewpointsCount = manifest.ReviewViewpointsCount,
                    AppendedPackages = Array.Empty<P3dViewAppendedPackage>(),
                    Mode = OutputMode.DesktopPackage,
                    ExportId = manifest.ExportId ?? string.Empty,
                    SourceLayers = manifest.SourceLayers
                };
            }

            P3dViewOpenResult opened = P3dViewContainer.OpenFull(fullPath, manifest.Encrypted ? password : null);
            try
            {
                Vec3d? origin = ToVec3d(opened.Manifest.WorldOriginCad);
                DwgSourceLinkMetadata? sourceLink = opened.Manifest.SourceLink;

                if ((origin == null || sourceLink == null) && opened.Chunks.Count > 0)
                {
                    try
                    {
                        var inspected = P3dwSerializer.InspectChunk(opened.Chunks[0]);
                        origin ??= ToVec3d(inspected.Header?.worldOriginCad);
                        sourceLink ??= inspected.Header?.sourceLink;
                    }
                    catch
                    {
                        // Ignore fallback inspection failure
                    }
                }

                return new ExistingModelState
                {
                    Exists = true,
                    IsEncrypted = opened.Manifest.Encrypted,
                    WorldOriginCad = origin,
                    SourceLink = sourceLink,
                    ReviewJson = string.IsNullOrWhiteSpace(opened.ReviewJson) ? "{}" : opened.ReviewJson,
                    ReviewUpdatedAt = opened.Manifest.ReviewUpdatedAt,
                    ReviewPinsCount = opened.Manifest.ReviewPinsCount,
                    ReviewViewpointsCount = opened.Manifest.ReviewViewpointsCount,
                    AppendedPackages = opened.AppendedPackages,
                    Mode = OutputMode.DesktopPackage,
                    ExportId = opened.Manifest.ExportId ?? string.Empty,
                    SourceLayers = opened.Manifest.SourceLayers
                };
            }
            finally
            {
                P3dViewContainer.ZeroKey(opened.DerivedKey);
            }
        }

        if (ext.Equals(".html", StringComparison.OrdinalIgnoreCase) || ext.Equals(".htm", StringComparison.OrdinalIgnoreCase))
        {
            P3dViewOpenResult extracted = P3dViewContainer.ExtractFromLegacyHtml(fullPath);
            OutputMode htmlMode = string.Equals(extracted.SourceFormat, "html-chunked", StringComparison.OrdinalIgnoreCase)
                ? OutputMode.ChunkedFolder
                : OutputMode.SingleHtml;

            return new ExistingModelState
            {
                Exists = true,
                IsEncrypted = false,
                WorldOriginCad = ToVec3d(extracted.Manifest.WorldOriginCad),
                SourceLink = extracted.Manifest.SourceLink,
                ReviewJson = string.IsNullOrWhiteSpace(extracted.ReviewJson) ? "{}" : extracted.ReviewJson,
                ReviewUpdatedAt = extracted.Manifest.ReviewUpdatedAt,
                ReviewPinsCount = extracted.Manifest.ReviewPinsCount,
                ReviewViewpointsCount = extracted.Manifest.ReviewViewpointsCount,
                AppendedPackages = extracted.AppendedPackages,
                Mode = htmlMode,
                ExportId = extracted.Manifest.ExportId ?? string.Empty,
                SourceLayers = extracted.Manifest.SourceLayers
            };
        }

        if (ext.Equals(".p3dweb", StringComparison.OrdinalIgnoreCase) || ext.Equals(".p3dw", StringComparison.OrdinalIgnoreCase))
        {
            P3dViewOpenResult opened = P3dViewContainer.OpenAreaPackage(fullPath);
            return new ExistingModelState
            {
                Exists = true,
                IsEncrypted = false,
                WorldOriginCad = ToVec3d(opened.Manifest.WorldOriginCad),
                SourceLink = opened.Manifest.SourceLink,
                ReviewJson = "{}",
                ReviewUpdatedAt = 0,
                ReviewPinsCount = 0,
                ReviewViewpointsCount = 0,
                AppendedPackages = Array.Empty<P3dViewAppendedPackage>(),
                Mode = OutputMode.AreaPackage,
                ExportId = opened.Manifest.ExportId ?? string.Empty
            };
        }

        return new ExistingModelState { Exists = true, Mode = GuessModeFromPath(fullPath) };
    }
    public static ExportResult Export(RawSceneData rawScene, ExportOptions options)
    {
        var sw = Stopwatch.StartNew();
        CompiledScene compiled = SceneCompiler.Compile(rawScene, options);
        return ExportCompiled(compiled, options, sw);
    }

    /// <summary>
    /// Compiles multiple per-DWG <see cref="LayeredRawScene"/> layers in parallel using ONE shared
    /// double-precision <see cref="Vec3d"/> WorldOriginCad (locked to <see cref="ExportOptions.FixedWorldOriginCad"/>
    /// when provided, otherwise computed from the combined bounding box across all layers).
    /// </summary>
    public static CompiledLayeredScene CompileLayered(
        IReadOnlyList<LayeredRawScene> layers,
        ExportOptions options,
        DwgSourceLinkMetadata? sourceLink = null,
        bool allowEmptyFallbackChunk = true)
    {
        ArgumentNullException.ThrowIfNull(layers);
        ArgumentNullException.ThrowIfNull(options);

        string exportId = Guid.NewGuid().ToString("N");

        // 1. Compute ONE shared CAD WorldOriginCad across all layers (or lock to FixedWorldOriginCad)
        BBox3d globalBBoxCad = BBox3d.CreateEmpty();
        DrawingUnit sourceUnit = DrawingUnit.Millimeters;
        double metersPerUnit = 0.001;
        bool unitInitialized = false;
        bool anyNonEmptyLayer = false;

        foreach (var layer in layers)
        {
            if (layer?.RawScene == null) continue;
            if (!unitInitialized)
            {
                sourceUnit = layer.RawScene.SourceUnit;
                metersPerUnit = layer.RawScene.MetersPerUnit > 0
                    ? layer.RawScene.MetersPerUnit
                    : CoordinateConverter.GetMetersPerUnit(sourceUnit);
                unitInitialized = true;
            }

            if (HasLayerContent(layer.RawScene))
                anyNonEmptyLayer = true;

            BBox3d layerBox = SceneCompiler.ComputeSceneWorldBBoxCad(layer.RawScene, options.IncludeInsulation);
            globalBBoxCad.Merge(in layerBox);
        }

        bool hasValidFixedOrigin = options.FixedWorldOriginCad.HasValue &&
            double.IsFinite(options.FixedWorldOriginCad.Value.X) &&
            double.IsFinite(options.FixedWorldOriginCad.Value.Y) &&
            double.IsFinite(options.FixedWorldOriginCad.Value.Z);

        Vec3d sharedOriginCad = hasValidFixedOrigin
            ? options.FixedWorldOriginCad!.Value
            : (globalBBoxCad.IsValid
                ? new Vec3d(
                    Math.Round(globalBBoxCad.Center.X),
                    Math.Round(globalBBoxCad.Center.Y),
                    Math.Round(globalBBoxCad.Center.Z))
                : Vec3d.Zero);

        DwgSourceLinkMetadata? effectiveSourceLink = options.LinkToSourceDwg
            ? (sourceLink ?? options.SourceLink ?? layers.FirstOrDefault(l => l?.RawScene?.SourceLink != null)?.RawScene.SourceLink)
            : null;

        int targetChunkBytes = options.Mode == OutputMode.SingleHtml
            ? 8 * 1024 * 1024
            : Math.Max(1024 * 1024, options.ChunkMaxBytes * 2);

        // Identify the first layer that will actually emit chunks so fallback SourceLink can be embedded there
        int firstEmittingIdx = -1;
        for (int i = 0; i < layers.Count; i++)
        {
            if (layers[i]?.RawScene == null) continue;
            if ((allowEmptyFallbackChunk && !anyNonEmptyLayer) || HasLayerContent(layers[i].RawScene))
            {
                firstEmittingIdx = i;
                break;
            }
        }

        // 2. Compile & serialize each layer in parallel (thread-safe per-index output array)
        var compiledEntries = new CompiledLayerEntry?[layers.Count];
        Parallel.For(0, layers.Count, i =>
        {
            LayeredRawScene layer = layers[i];
            if (layer == null) return;

            RawSceneData raw = layer.RawScene ?? new RawSceneData();
            string layerTitle = !string.IsNullOrWhiteSpace(layer.SourceName)
                ? layer.SourceName.Trim()
                : (!string.IsNullOrWhiteSpace(raw.ModelTitle) ? raw.ModelTitle : $"Layer_{i}");
            raw.ModelTitle = layerTitle;

            ExportOptions layerOptions = CloneOptionsForLayer(
                options,
                sharedOriginCad,
                layerTitle,
                i == firstEmittingIdx ? effectiveSourceLink : null);

            CompiledScene compiled = SceneCompiler.Compile(raw, layerOptions);
            compiled.ExportId = exportId;
            compiled.SourceLink = i == firstEmittingIdx ? effectiveSourceLink : null;

            bool shouldEmitChunks = HasLayerContent(raw) || (allowEmptyFallbackChunk && !anyNonEmptyLayer && i == firstEmittingIdx);
            List<byte[]> chunks = shouldEmitChunks
                ? P3dwSerializer.WriteChunkedPayloads(compiled, targetChunkBytes)
                : new List<byte[]>();

            string layerKey = !string.IsNullOrWhiteSpace(layer.LayerKey)
                ? layer.LayerKey
                : IncrementalRefreshPlanner.BuildLayerKey(layer.IsHost, layerTitle, layer.XrefTransform4x4);

            var meta = new P3dViewSourceLayer
            {
                LayerKey = layerKey,
                SourceName = layerTitle,
                SourceDwgPath = layer.SourceDwgPath ?? string.Empty,
                IsHost = layer.IsHost,
                LastWriteUtc = layer.LastWriteUtc,
                FileSizeBytes = layer.FileSizeBytes,
                XrefTransform4x4 = layer.XrefTransform4x4 is { Length: 16 }
                    ? (double[])layer.XrefTransform4x4.Clone()
                    : null,
                ChildXrefs = layer.ChildXrefs is { Count: > 0 }
                    ? layer.ChildXrefs.Select(c => new DwgFileStamp(c.Name, c.Path, c.LastWriteUtc, c.FileSizeBytes, c.IsXref)).ToList()
                    : null,
                FirstChunkIndex = 0,
                ChunkCount = chunks.Count,
                ComponentCount = compiled.Components.Count,
                TriangleCount = compiled.TotalTriangles
            };

            compiledEntries[i] = new CompiledLayerEntry
            {
                Layer = meta,
                Compiled = compiled,
                Chunks = chunks
            };
        });

        // 3. Stitch chunks sequentially in deterministic layer order and compute aggregate stats
        var orderedEntries = new List<CompiledLayerEntry>(layers.Count);
        var allChunks = new List<byte[]>();
        var sourceLayers = new List<P3dViewSourceLayer>(layers.Count);
        var warnings = new List<string>();

        int totalComponents = 0;
        long totalTriangles = 0;
        int parametricPipes = 0;
        int insulatedPipes = 0;
        int insulatedFittings = 0;
        int uniquePrototypes = 0;
        int instancedParts = 0;
        int batchedParts = 0;
        int totalBatches = 0;
        int skippedProxies = 0;

        foreach (var entry in compiledEntries)
        {
            if (entry == null) continue;
            entry.Layer.FirstChunkIndex = allChunks.Count;
            entry.Layer.ChunkCount = entry.Chunks.Count;
            allChunks.AddRange(entry.Chunks);
            orderedEntries.Add(entry);
            sourceLayers.Add(entry.Layer);

            CompiledScene c = entry.Compiled;
            totalComponents += c.Components.Count;
            totalTriangles += c.TotalTriangles;
            parametricPipes += c.Pipes.Count;
            uniquePrototypes += c.Prototypes.Count;
            instancedParts += c.Instances.Count;
            batchedParts += Math.Max(0, c.Components.Count - c.Pipes.Count - c.Instances.Count);
            totalBatches += c.Batches.Count;
            skippedProxies += c.SkippedProxies;
            warnings.AddRange(c.Warnings);

            foreach (var p in c.Pipes)
            {
                if (p.InsulationRadiusMeters > p.OuterRadiusMeters)
                    insulatedPipes++;
            }

            var layerInsulFittingIds = new HashSet<int>();
            foreach (var inst in c.InsulationInstances)
                layerInsulFittingIds.Add(inst.CompId);
            foreach (var batch in c.InsulationBatches)
            {
                foreach (uint cid in batch.VertexCompIds)
                    layerInsulFittingIds.Add((int)cid);
            }
            insulatedFittings += layerInsulFittingIds.Count;
        }

        if (options.LinkToSourceDwg && effectiveSourceLink == null && sourceLayers.Count > 0)
        {
            effectiveSourceLink = P3dViewContainer.BuildSourceLinkFromLayers(sourceLayers, null);
            if (effectiveSourceLink != null)
                effectiveSourceLink.ExportProfile = DwgExportProfileSnapshot.FromExportOptions(options);
        }

        string overallTitle = !string.IsNullOrWhiteSpace(options.ModelTitle)
            ? options.ModelTitle
            : (sourceLayers.FirstOrDefault(l => l.IsHost)?.SourceName ?? sourceLayers.FirstOrDefault()?.SourceName ?? "Plant 3D Model");

        return new CompiledLayeredScene
        {
            ExportId = exportId,
            ModelTitle = overallTitle,
            SourceUnit = sourceUnit,
            MetersPerUnit = metersPerUnit,
            WorldOriginCad = sharedOriginCad,
            WorldBBoxCad = globalBBoxCad,
            SourceLink = effectiveSourceLink,
            Layers = orderedEntries,
            AllChunks = allChunks,
            SourceLayers = sourceLayers,
            TotalComponents = totalComponents,
            TotalTriangles = totalTriangles,
            ParametricPipes = parametricPipes,
            InsulatedPipes = insulatedPipes,
            InsulatedFittings = insulatedFittings,
            UniquePrototypes = uniquePrototypes,
            InstancedParts = instancedParts,
            BatchedParts = batchedParts,
            TotalBatches = totalBatches,
            SkippedProxies = skippedProxies,
            Warnings = warnings
        };
    }

    /// <summary>
    /// Compiles and exports multi-layer per-DWG scenes (.p3dview with SourceLayers manifest,
    /// multi-layer .html / ChunkedFolder, or merged .p3dweb AreaPackage).
    /// </summary>
    public static ExportResult ExportLayered(
        IReadOnlyList<LayeredRawScene> layers,
        DwgSourceLinkMetadata? sourceLink,
        ExportOptions options)
    {
        ArgumentNullException.ThrowIfNull(layers);
        ArgumentNullException.ThrowIfNull(options);

        var sw = Stopwatch.StartNew();

        // AreaPackage (.p3dweb) is strictly a single P3DW binary payload; merge raw layers if requested.
        if (options.Mode == OutputMode.AreaPackage)
        {
            RawSceneData merged = MergeLayersIntoSingleRawScene(layers, options.ModelTitle, sourceLink ?? options.SourceLink);
            CompiledScene compiledMerged = SceneCompiler.Compile(merged, options);
            return ExportCompiled(compiledMerged, options, sw);
        }

        CompiledLayeredScene compiledLayered = CompileLayered(layers, options, sourceLink);
        return ExportCompiledLayered(compiledLayered, options, sw, layers);
    }

    public static ExportResult ExportLayered(
        IReadOnlyList<LayeredRawScene> layers,
        ExportOptions options)
    {
        return ExportLayered(layers, options.SourceLink, options);
    }

    /// <summary>
    /// Packages the pre-extracted per-DWG chunks and layers produced by
    /// <see cref="BackgroundAcCoreRefreshRunner.ExtractDwgBatchAsync"/> into .p3dview, .html,
    /// ChunkedFolder, or .p3dweb by delegating directly to <see cref="ExportCompiledLayered"/>.
    /// </summary>
    public static ExportResult ExportFederatedLayers(
        BackgroundDwgBatchResult batch,
        ExportOptions options)
    {
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentNullException.ThrowIfNull(options);

        if (!batch.Ok)
        {
            throw new InvalidOperationException(
                string.IsNullOrWhiteSpace(batch.Message)
                    ? "Cannot export a failed federated DWG batch."
                    : batch.Message);
        }

        var allChunks = new List<byte[]>();
        var sourceLayers = new List<P3dViewSourceLayer>();

        if (batch.AllChunks is { Count: > 0 } && batch.SourceLayers is { Count: > 0 })
        {
            allChunks.AddRange(batch.AllChunks);
            foreach (var layer in batch.SourceLayers)
            {
                if (layer != null)
                    sourceLayers.Add(layer.Clone());
            }
        }
        else if (batch.Layers is { Count: > 0 })
        {
            foreach (var entry in batch.Layers)
            {
                if (entry == null) continue;
                P3dViewSourceLayer layer = (entry.Layer ?? new P3dViewSourceLayer()).Clone();
                layer.FirstChunkIndex = allChunks.Count;
                int count = entry.Chunks?.Count ?? 0;
                if (entry.Chunks != null)
                    allChunks.AddRange(entry.Chunks);
                layer.ChunkCount = count;
                sourceLayers.Add(layer);
            }
        }

        if (allChunks.Count == 0)
            throw new InvalidOperationException("Cannot export a federated DWG batch containing 0 geometry chunks.");

        DrawingUnit sourceUnit = CoordinateConverter.ParseUnitShortName(batch.Unit);
        double metersPerUnit = CoordinateConverter.GetMetersPerUnit(sourceUnit);

        Vec3d originCad = (options.FixedWorldOriginCad.HasValue &&
                           double.IsFinite(options.FixedWorldOriginCad.Value.X) &&
                           double.IsFinite(options.FixedWorldOriginCad.Value.Y) &&
                           double.IsFinite(options.FixedWorldOriginCad.Value.Z))
            ? options.FixedWorldOriginCad.Value
            : (ToVec3d(batch.WorldOriginCad) ?? Vec3d.Zero);

        string modelTitle = !string.IsNullOrWhiteSpace(options.ModelTitle)
            ? options.ModelTitle.Trim()
            : (!string.IsNullOrWhiteSpace(batch.ModelTitle) ? batch.ModelTitle.Trim() : "Plant 3D Model");

        DwgSourceLinkMetadata? sourceLink = null;
        if (options.LinkToSourceDwg)
        {
            sourceLink = options.SourceLink ?? batch.SourceLink ?? P3dViewContainer.BuildSourceLinkFromLayers(sourceLayers, null);
            if (sourceLink != null)
            {
                DwgExportProfileSnapshot profile = sourceLink.ExportProfile != null
                    ? sourceLink.ExportProfile.Clone()
                    : DwgExportProfileSnapshot.FromExportOptions(options);
                if (sourceLink.ExportProfile == null)
                    profile.IncludeXrefs = options.IncludeXrefsInMultiDwg;
                profile.Mode = options.Mode;
                profile.ModelTitle = modelTitle;

                sourceLink = new DwgSourceLinkMetadata
                {
                    MasterDwg = sourceLink.MasterDwg,
                    Xrefs = sourceLink.Xrefs,
                    ExportProfile = profile,
                    LastExportUtc = string.IsNullOrWhiteSpace(sourceLink.LastExportUtc)
                        ? DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ")
                        : sourceLink.LastExportUtc,
                    IsFederated = sourceLink.IsFederated || (sourceLink.MasterDwg == null && sourceLayers.Any(IncrementalRefreshPlanner.IsFederatedLayer))
                };
            }
        }

        var compiledLayered = new CompiledLayeredScene
        {
            ExportId = string.IsNullOrWhiteSpace(batch.ExportId) ? Guid.NewGuid().ToString("N") : batch.ExportId,
            ModelTitle = modelTitle,
            SourceUnit = sourceUnit,
            MetersPerUnit = metersPerUnit,
            WorldOriginCad = originCad,
            SourceLink = sourceLink,
            TotalComponents = batch.TotalComponents > 0 ? batch.TotalComponents : sourceLayers.Sum(l => l.ComponentCount),
            TotalTriangles = batch.TotalTriangles > 0 ? batch.TotalTriangles : sourceLayers.Sum(l => l.TriangleCount)
        };
        compiledLayered.AllChunks.AddRange(allChunks);
        compiledLayered.SourceLayers.AddRange(sourceLayers);
        if (batch.Warnings is { Count: > 0 })
            compiledLayered.Warnings.AddRange(batch.Warnings);

        return ExportCompiledLayered(compiledLayered, options, Stopwatch.StartNew());
    }

    public static ExportResult ExportCompiledLayered(
        CompiledLayeredScene compiledLayered,
        ExportOptions options,
        Stopwatch? sw = null,
        IReadOnlyList<LayeredRawScene>? rawLayersForAreaCompanion = null)
    {
        ArgumentNullException.ThrowIfNull(compiledLayered);
        ArgumentNullException.ThrowIfNull(options);
        sw ??= Stopwatch.StartNew();

        string exportId = string.IsNullOrWhiteSpace(compiledLayered.ExportId)
            ? Guid.NewGuid().ToString("N")
            : compiledLayered.ExportId;
        compiledLayered.ExportId = exportId;

        DwgSourceLinkMetadata? effectiveSourceLink = options.LinkToSourceDwg
            ? (options.SourceLink ?? compiledLayered.SourceLink)
            : null;
        compiledLayered.SourceLink = effectiveSourceLink;

        double[] worldOriginArr = new double[]
        {
            compiledLayered.WorldOriginCad.X,
            compiledLayered.WorldOriginCad.Y,
            compiledLayered.WorldOriginCad.Z
        };
        double[]? finiteWorldOriginArr = IsFiniteOrigin(worldOriginArr) ? worldOriginArr : null;
        string unitShortName = CoordinateConverter.GetUnitShortName(compiledLayered.SourceUnit);

        string preservedReviewJson = string.IsNullOrWhiteSpace(options.PreservedReviewJson)
            ? "{}"
            : options.PreservedReviewJson.Trim();
        long preservedReviewUpdatedAt = options.PreservedReviewUpdatedAt;
        int preservedReviewPinsCount = options.PreservedReviewPinsCount;
        int preservedReviewViewpointsCount = options.PreservedReviewViewpointsCount;

        if (preservedReviewJson != "{}" &&
            (preservedReviewUpdatedAt == 0 || (preservedReviewPinsCount == 0 && preservedReviewViewpointsCount == 0)))
        {
            if (TryExtractReviewStats(preservedReviewJson, out long parsedUpd, out int parsedPins, out int parsedVps))
            {
                if (preservedReviewUpdatedAt == 0) preservedReviewUpdatedAt = parsedUpd;
                if (preservedReviewPinsCount == 0) preservedReviewPinsCount = parsedPins;
                if (preservedReviewViewpointsCount == 0) preservedReviewViewpointsCount = parsedVps;
            }
        }

        string modelTitle = !string.IsNullOrWhiteSpace(options.ModelTitle)
            ? options.ModelTitle
            : compiledLayered.ModelTitle;

        long rawEstimate = compiledLayered.TotalTriangles * 50L + compiledLayered.TotalComponents * 512L;
        string mainOutPath;
        long totalOutputBytes = 0;

        switch (options.Mode)
        {
            case OutputMode.DesktopPackage:
            {
                mainOutPath = EnsureExtension(options.OutputPath, ".p3dview");
                EnsureParentDir(mainOutPath);

                var writeInput = new P3dViewWriteInput
                {
                    ExportId = exportId,
                    ModelTitle = modelTitle,
                    Unit = CoordinateConverter.GetUnitShortName(compiledLayered.SourceUnit),
                    WorldOriginCad = worldOriginArr,
                    SourceLink = effectiveSourceLink,
                    SourceLayers = compiledLayered.SourceLayers,
                    Chunks = compiledLayered.AllChunks,
                    AppendedPackages = options.PreservedAppendedPackages,
                    ReviewJson = preservedReviewJson,
                    ReviewUpdatedAt = preservedReviewUpdatedAt,
                    ReviewPinsCount = preservedReviewPinsCount,
                    ReviewViewpointsCount = preservedReviewViewpointsCount,
                    TotalComponents = compiledLayered.TotalComponents,
                    TotalTriangles = compiledLayered.TotalTriangles
                };

                string? password = string.IsNullOrEmpty(options.EncryptionPassword)
                    ? null
                    : options.EncryptionPassword;

                P3dViewContainer.Write(mainOutPath, writeInput, password);
                totalOutputBytes = new FileInfo(mainOutPath).Length;
                break;
            }

            case OutputMode.AreaPackage:
            {
                if (compiledLayered.AllChunks.Count > 1)
                {
                    throw new InvalidOperationException(
                        $"Area Package (.p3dweb) supports only a single P3DW chunk (received {compiledLayered.AllChunks.Count} chunks). Export multi-DWG or multi-chunk models as .p3dview, Single HTML (.html), or Chunked Folder.");
                }

                mainOutPath = EnsureExtension(options.OutputPath, ".p3dweb");
                EnsureParentDir(mainOutPath);
                byte[] pkg = compiledLayered.AllChunks.Count == 1
                    ? compiledLayered.AllChunks[0]
                    : P3dwSerializer.WriteFullPackage(new CompiledScene
                    {
                        ExportId = exportId,
                        ModelTitle = modelTitle,
                        SourceUnit = compiledLayered.SourceUnit,
                        MetersPerUnit = compiledLayered.MetersPerUnit,
                        WorldOriginCad = compiledLayered.WorldOriginCad,
                        SourceLink = effectiveSourceLink
                    });
                WriteAllBytesAtomic(mainOutPath, pkg);
                totalOutputBytes = pkg.Length;
                break;
            }

            case OutputMode.ChunkedFolder:
            {
                string folderPath = ResolveChunkedFolderPath(options.OutputPath);
                string chunksDir = Path.Combine(folderPath, "chunks");
                Directory.CreateDirectory(chunksDir);

                IReadOnlyList<byte[]> chunks = compiledLayered.AllChunks;
                var chunkRelPaths = new List<string>(chunks.Count);
                var expectedChunkFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                for (int i = 0; i < chunks.Count; i++)
                {
                    string fileName = $"chunk_{i:D3}.js";
                    string fullChunkPath = Path.Combine(chunksDir, fileName);
                    expectedChunkFiles.Add(fullChunkPath);
                    string b64 = Convert.ToBase64String(chunks[i]);
                    string jsContent = $"window.__P3D_RECEIVE_CHUNK__({i}, \"{b64}\");\n";
                    WriteAllTextAtomic(fullChunkPath, jsContent);
                    totalOutputBytes += new FileInfo(fullChunkPath).Length;
                    chunkRelPaths.Add($"chunks/{fileName}");
                }

                foreach (var oldFile in Directory.GetFiles(chunksDir, "chunk_*.js"))
                {
                    if (!expectedChunkFiles.Contains(oldFile))
                    {
                        try { File.Delete(oldFile); } catch { /* ignore */ }
                    }
                }

                string safeName = SanitizeFileName(modelTitle);
                string areaFilePath = Path.Combine(folderPath, $"{safeName}.p3dweb");
                if (chunks.Count == 1)
                {
                    WriteAllBytesAtomic(areaFilePath, chunks[0]);
                }
                else if (rawLayersForAreaCompanion is { Count: > 0 })
                {
                    RawSceneData merged = MergeLayersIntoSingleRawScene(rawLayersForAreaCompanion, modelTitle, effectiveSourceLink);
                    ExportOptions companionOpts = CloneOptionsForLayer(options, compiledLayered.WorldOriginCad, modelTitle, effectiveSourceLink);
                    CompiledScene mergedCompiled = SceneCompiler.Compile(merged, companionOpts);
                    mergedCompiled.ExportId = exportId;
                    WriteAllBytesAtomic(areaFilePath, P3dwSerializer.WriteFullPackage(mergedCompiled));
                }

                var manifestObj = new
                {
                    mode = "chunked",
                    exportId,
                    modelTitle,
                    worldOriginCad = finiteWorldOriginArr,
                    sourceUnit = unitShortName,
                    totalChunks = chunks.Count,
                    chunkFiles = chunkRelPaths,
                    areaPackageFile = $"{safeName}.p3dweb"
                };
                string manifestJson = JsonSerializer.Serialize(manifestObj, SourceLinkJsonOptions);
                var sb = new StringBuilder();
                sb.AppendLine("<script id=\"p3d-boot-manifest\">");
                sb.AppendLine($"window.__P3D_BOOT__ = {manifestJson};");
                sb.Append("</script>");
                AppendSourceLinkAndAppendedScripts(sb, effectiveSourceLink, options.PreservedAppendedPackages, compiledLayered.SourceLayers);

                string indexHtmlPath = Path.Combine(folderPath, "index.html");
                string html = BuildViewerHtml(modelTitle, sb.ToString(), exportId, preservedReviewJson);
                WriteAllTextAtomic(indexHtmlPath, html);
                totalOutputBytes += new FileInfo(indexHtmlPath).Length;
                mainOutPath = indexHtmlPath;
                break;
            }

            case OutputMode.SingleHtml:
            default:
            {
                mainOutPath = EnsureExtension(options.OutputPath, ".html");
                EnsureParentDir(mainOutPath);

                IReadOnlyList<byte[]> chunks = compiledLayered.AllChunks;
                var sb = new StringBuilder();
                sb.AppendLine("<script id=\"p3d-boot-manifest\">");
                string bootObjJson = JsonSerializer.Serialize(new
                {
                    mode = "inline",
                    modelTitle,
                    worldOriginCad = finiteWorldOriginArr,
                    sourceUnit = unitShortName,
                    chunks = Array.Empty<string>()
                }, SourceLinkJsonOptions);
                sb.AppendLine($"window.__P3D_BOOT__ = {bootObjJson};");
                sb.AppendLine("</script>");

                for (int i = 0; i < chunks.Count; i++)
                {
                    string b64 = Convert.ToBase64String(chunks[i]);
                    sb.Append("<script class=\"p3d-boot-chunk\">window.__P3D_BOOT__.chunks.push(\"");
                    sb.Append(b64);
                    sb.AppendLine("\");</script>");
                }

                AppendSourceLinkAndAppendedScripts(sb, effectiveSourceLink, options.PreservedAppendedPackages, compiledLayered.SourceLayers);

                string html = BuildViewerHtml(modelTitle, sb.ToString(), exportId, preservedReviewJson);
                WriteAllTextAtomic(mainOutPath, html);
                totalOutputBytes = new FileInfo(mainOutPath).Length;
                break;
            }
        }

        sw.Stop();
        var result = new ExportResult
        {
            TotalComponents = compiledLayered.TotalComponents,
            ParametricPipes = compiledLayered.ParametricPipes,
            InsulatedPipes = compiledLayered.InsulatedPipes,
            InsulatedFittings = compiledLayered.InsulatedFittings,
            UniquePrototypes = compiledLayered.UniquePrototypes,
            InstancedParts = compiledLayered.InstancedParts,
            BatchedParts = compiledLayered.BatchedParts,
            TotalBatches = compiledLayered.TotalBatches,
            TotalTriangles = compiledLayered.TotalTriangles,
            SkippedProxies = compiledLayered.SkippedProxies,
            OutputBytes = totalOutputBytes,
            RawEstimateBytes = Math.Max(totalOutputBytes, rawEstimate),
            ElapsedMs = sw.ElapsedMilliseconds,
            MainOutputPath = mainOutPath,
            ExportId = exportId,
            WorldOriginCad = compiledLayered.WorldOriginCad
        };
        result.Warnings.AddRange(compiledLayered.Warnings);
        return result;
    }

    public static ExportResult ExportCompiled(CompiledScene compiled, ExportOptions options, Stopwatch? sw = null)
    {
        sw ??= Stopwatch.StartNew();

        // Assign a fresh export ID per export so re-exports to the same path never inherit stale browser review drafts
        compiled.ExportId = Guid.NewGuid().ToString("N");

        DwgSourceLinkMetadata? effectiveSourceLink = options.LinkToSourceDwg
            ? (options.SourceLink ?? compiled.SourceLink)
            : null;
        compiled.SourceLink = effectiveSourceLink;

        double[] worldOriginArr = new double[]
        {
            compiled.WorldOriginCad.X,
            compiled.WorldOriginCad.Y,
            compiled.WorldOriginCad.Z
        };
        double[]? finiteWorldOriginArr = IsFiniteOrigin(worldOriginArr) ? worldOriginArr : null;
        string unitShortName = CoordinateConverter.GetUnitShortName(compiled.SourceUnit);

        string preservedReviewJson = string.IsNullOrWhiteSpace(options.PreservedReviewJson)
            ? "{}"
            : options.PreservedReviewJson.Trim();
        long preservedReviewUpdatedAt = options.PreservedReviewUpdatedAt;
        int preservedReviewPinsCount = options.PreservedReviewPinsCount;
        int preservedReviewViewpointsCount = options.PreservedReviewViewpointsCount;

        if (preservedReviewJson != "{}" &&
            (preservedReviewUpdatedAt == 0 || (preservedReviewPinsCount == 0 && preservedReviewViewpointsCount == 0)))
        {
            if (TryExtractReviewStats(preservedReviewJson, out long parsedUpd, out int parsedPins, out int parsedVps))
            {
                if (preservedReviewUpdatedAt == 0) preservedReviewUpdatedAt = parsedUpd;
                if (preservedReviewPinsCount == 0) preservedReviewPinsCount = parsedPins;
                if (preservedReviewViewpointsCount == 0) preservedReviewViewpointsCount = parsedVps;
            }
        }

        // Estimate naive unoptimized triangle STL/OBJ size (~50 bytes/triangle + 512 bytes metadata/part)
        long rawEstimate = compiled.TotalTriangles * 50L + compiled.Components.Count * 512L;

        int insulatedPipes = 0;
        foreach (var p in compiled.Pipes)
        {
            if (p.InsulationRadiusMeters > p.OuterRadiusMeters)
                insulatedPipes++;
        }

        var insulatedFittingIds = new HashSet<int>();
        foreach (var inst in compiled.InsulationInstances)
        {
            insulatedFittingIds.Add(inst.CompId);
        }
        foreach (var batch in compiled.InsulationBatches)
        {
            foreach (uint cid in batch.VertexCompIds)
            {
                insulatedFittingIds.Add((int)cid);
            }
        }
        int insulatedFittings = insulatedFittingIds.Count;

        int batchedParts = Math.Max(0, compiled.Components.Count - compiled.Pipes.Count - compiled.Instances.Count);

        string mainOutPath;
        long totalOutputBytes = 0;

        switch (options.Mode)
        {
            case OutputMode.DesktopPackage:
            {
                mainOutPath = EnsureExtension(options.OutputPath, ".p3dview");
                EnsureParentDir(mainOutPath);

                List<byte[]> chunks = P3dwSerializer.WriteChunkedPayloads(
                    compiled,
                    Math.Max(1024 * 1024, options.ChunkMaxBytes * 2));

                var writeInput = new P3dViewWriteInput
                {
                    ExportId = compiled.ExportId,
                    ModelTitle = compiled.ModelTitle,
                    Unit = CoordinateConverter.GetUnitShortName(compiled.SourceUnit),
                    WorldOriginCad = worldOriginArr,
                    SourceLink = effectiveSourceLink,
                    Chunks = chunks,
                    AppendedPackages = options.PreservedAppendedPackages,
                    ReviewJson = preservedReviewJson,
                    ReviewUpdatedAt = preservedReviewUpdatedAt,
                    ReviewPinsCount = preservedReviewPinsCount,
                    ReviewViewpointsCount = preservedReviewViewpointsCount,
                    TotalComponents = compiled.Components.Count,
                    TotalTriangles = compiled.TotalTriangles
                };

                string? password = string.IsNullOrEmpty(options.EncryptionPassword)
                    ? null
                    : options.EncryptionPassword;

                P3dViewContainer.Write(mainOutPath, writeInput, password);
                totalOutputBytes = new FileInfo(mainOutPath).Length;
                break;
            }

            case OutputMode.AreaPackage:
            {
                mainOutPath = EnsureExtension(options.OutputPath, ".p3dweb");
                EnsureParentDir(mainOutPath);
                byte[] pkg = P3dwSerializer.WriteFullPackage(compiled);
                WriteAllBytesAtomic(mainOutPath, pkg);
                totalOutputBytes = pkg.Length;
                break;
            }

            case OutputMode.ChunkedFolder:
            {
                string folderPath = ResolveChunkedFolderPath(options.OutputPath);
                string chunksDir = Path.Combine(folderPath, "chunks");
                Directory.CreateDirectory(chunksDir);

                List<byte[]> chunks = P3dwSerializer.WriteChunkedPayloads(compiled, Math.Max(1024 * 1024, options.ChunkMaxBytes * 2));
                var chunkRelPaths = new List<string>(chunks.Count);
                var expectedChunkFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                for (int i = 0; i < chunks.Count; i++)
                {
                    string fileName = $"chunk_{i:D3}.js";
                    string fullChunkPath = Path.Combine(chunksDir, fileName);
                    expectedChunkFiles.Add(fullChunkPath);
                    string b64 = Convert.ToBase64String(chunks[i]);
                    string jsContent = $"window.__P3D_RECEIVE_CHUNK__({i}, \"{b64}\");\n";
                    WriteAllTextAtomic(fullChunkPath, jsContent);
                    totalOutputBytes += new FileInfo(fullChunkPath).Length;
                    chunkRelPaths.Add($"chunks/{fileName}");
                }

                // Clean leftover chunk files from prior larger exports after new chunks are in place
                foreach (var oldFile in Directory.GetFiles(chunksDir, "chunk_*.js"))
                {
                    if (!expectedChunkFiles.Contains(oldFile))
                    {
                        try { File.Delete(oldFile); } catch { /* ignore */ }
                    }
                }

                // Also save a raw .p3dweb file in the folder so this area can be easily appended into other viewers
                string safeName = SanitizeFileName(compiled.ModelTitle);
                string areaFilePath = Path.Combine(folderPath, $"{safeName}.p3dweb");
                byte[] fullPkg = chunks.Count == 1 ? chunks[0] : P3dwSerializer.WriteFullPackage(compiled);
                WriteAllBytesAtomic(areaFilePath, fullPkg);

                var manifestObj = new
                {
                    mode = "chunked",
                    exportId = compiled.ExportId,
                    modelTitle = compiled.ModelTitle,
                    worldOriginCad = finiteWorldOriginArr,
                    sourceUnit = unitShortName,
                    totalChunks = chunks.Count,
                    chunkFiles = chunkRelPaths,
                    areaPackageFile = $"{safeName}.p3dweb"
                };
                string manifestJson = JsonSerializer.Serialize(manifestObj, SourceLinkJsonOptions);
                var sb = new StringBuilder();
                sb.AppendLine("<script id=\"p3d-boot-manifest\">");
                sb.AppendLine($"window.__P3D_BOOT__ = {manifestJson};");
                sb.Append("</script>");
                AppendSourceLinkAndAppendedScripts(sb, effectiveSourceLink, options.PreservedAppendedPackages);

                string indexHtmlPath = Path.Combine(folderPath, "index.html");
                string html = BuildViewerHtml(compiled.ModelTitle, sb.ToString(), compiled.ExportId, preservedReviewJson);
                WriteAllTextAtomic(indexHtmlPath, html);
                totalOutputBytes += new FileInfo(indexHtmlPath).Length;
                mainOutPath = indexHtmlPath;
                break;
            }

            case OutputMode.SingleHtml:
            default:
            {
                mainOutPath = EnsureExtension(options.OutputPath, ".html");
                EnsureParentDir(mainOutPath);

                List<byte[]> chunks = P3dwSerializer.WriteChunkedPayloads(compiled);
                var sb = new StringBuilder();
                sb.AppendLine("<script id=\"p3d-boot-manifest\">");
                string bootObjJson = JsonSerializer.Serialize(new
                {
                    mode = "inline",
                    modelTitle = compiled.ModelTitle,
                    worldOriginCad = finiteWorldOriginArr,
                    sourceUnit = unitShortName,
                    chunks = Array.Empty<string>()
                }, SourceLinkJsonOptions);
                sb.AppendLine($"window.__P3D_BOOT__ = {bootObjJson};");
                sb.AppendLine("</script>");

                for (int i = 0; i < chunks.Count; i++)
                {
                    string b64 = Convert.ToBase64String(chunks[i]);
                    sb.Append("<script class=\"p3d-boot-chunk\">window.__P3D_BOOT__.chunks.push(\"");
                    sb.Append(b64);
                    sb.AppendLine("\");</script>");
                }

                AppendSourceLinkAndAppendedScripts(sb, effectiveSourceLink, options.PreservedAppendedPackages);

                string html = BuildViewerHtml(compiled.ModelTitle, sb.ToString(), compiled.ExportId, preservedReviewJson);
                WriteAllTextAtomic(mainOutPath, html);
                totalOutputBytes = new FileInfo(mainOutPath).Length;
                break;
            }
        }

        sw.Stop();
        var result = new ExportResult
        {
            TotalComponents = compiled.Components.Count,
            ParametricPipes = compiled.Pipes.Count,
            InsulatedPipes = insulatedPipes,
            InsulatedFittings = insulatedFittings,
            UniquePrototypes = compiled.Prototypes.Count,
            InstancedParts = compiled.Instances.Count,
            BatchedParts = batchedParts,
            TotalBatches = compiled.Batches.Count,
            TotalTriangles = compiled.TotalTriangles,
            SkippedProxies = compiled.SkippedProxies,
            OutputBytes = totalOutputBytes,
            RawEstimateBytes = Math.Max(totalOutputBytes, rawEstimate),
            ElapsedMs = sw.ElapsedMilliseconds,
            MainOutputPath = mainOutPath,
            ExportId = compiled.ExportId,
            WorldOriginCad = compiled.WorldOriginCad
        };
        result.Warnings.AddRange(compiled.Warnings);
        return result;
    }

    private static string BuildViewerHtml(string modelTitle, string bootDataScripts, string exportId, string? embeddedReviewJson = null)
    {
        string template = LoadViewerAsset("template.html", "Viewer.template.html");
        string css = LoadViewerAsset("styles.css", "Viewer.styles.css");
        string threeJs = LoadViewerAsset(Path.Combine("vendor", "three.bundle.js"), "Viewer.vendor.three.bundle.js");

        var appJsBuilder = new StringBuilder(128 * 1024);
        string[] jsFiles =
        {
            "binaryDecoder.js",
            "sceneManager.js",
            "pickingEngine.js",
            "cameraControls.js",
            "sectionGizmo.js",
            "uiController.js"
        };

        foreach (string jsFile in jsFiles)
        {
            appJsBuilder.AppendLine($"/* === {jsFile} === */");
            appJsBuilder.AppendLine(LoadViewerAsset(Path.Combine("js", jsFile), $"Viewer.js.{jsFile}"));
            appJsBuilder.AppendLine();
        }

        string safeTitle = System.Net.WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(modelTitle) ? "Plant 3D Model" : modelTitle);
        string safeExportId = System.Net.WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(exportId) ? Guid.NewGuid().ToString("N") : exportId);

        // Use StringBuilder replacement so large scripts with '$' symbols are placed verbatim
        string result = template
            .Replace("__EXPORT_ID__", safeExportId)
            .Replace("__PAGE_TITLE__", safeTitle)
            .Replace("/*__VIEWER_CSS__*/", css)
            .Replace("/*__THREE_BUNDLE_JS__*/", threeJs)
            .Replace("<!--__BOOT_DATA_SCRIPTS__-->", bootDataScripts)
            .Replace("/*__VIEWER_APP_JS__*/", appJsBuilder.ToString());

        if (!string.IsNullOrWhiteSpace(embeddedReviewJson) && embeddedReviewJson != "{}")
        {
            string escapedReview = EscapeJsonForHtmlScript(embeddedReviewJson);
            string replacementTag = $"<script id=\"p3d-embedded-review-data\" type=\"application/json\">{escapedReview}</script>";
            if (result.Contains(EmbeddedReviewPlaceholder, StringComparison.Ordinal))
            {
                result = result.Replace(EmbeddedReviewPlaceholder, replacementTag, StringComparison.Ordinal);
            }
            else
            {
                int bodyEnd = result.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
                result = bodyEnd >= 0
                    ? result.Insert(bodyEnd, "\n  " + replacementTag + "\n")
                    : result + "\n" + replacementTag;
            }
        }

        return result;
    }

    private static void AppendSourceLinkAndAppendedScripts(
        StringBuilder sb,
        DwgSourceLinkMetadata? sourceLink,
        IReadOnlyList<P3dViewAppendedPackage>? appendedPackages,
        IReadOnlyList<P3dViewSourceLayer>? sourceLayers = null)
    {
        if (sourceLink != null)
        {
            string linkJson = EscapeJsonForHtmlScript(JsonSerializer.Serialize(sourceLink, SourceLinkJsonOptions));
            sb.AppendLine();
            sb.Append("<script id=\"p3d-source-link\" type=\"application/json\">");
            sb.Append(linkJson);
            sb.Append("</script>");
        }

        if (sourceLayers is { Count: > 0 })
        {
            string layersJson = EscapeJsonForHtmlScript(JsonSerializer.Serialize(sourceLayers, SourceLinkJsonOptions));
            sb.AppendLine();
            sb.Append("<script id=\"p3d-source-layers\" type=\"application/json\">");
            sb.Append(layersJson);
            sb.Append("</script>");
        }

        if (appendedPackages is { Count: > 0 })
        {
            foreach (var pkg in appendedPackages)
            {
                if (pkg?.PayloadBytes is not { Length: > 0 })
                    continue;

                string pkgJson = JsonSerializer.Serialize(new
                {
                    title = string.IsNullOrWhiteSpace(pkg.Title) ? "Appended Model" : pkg.Title,
                    b64 = Convert.ToBase64String(pkg.PayloadBytes)
                });
                sb.AppendLine();
                sb.Append("<script class=\"p3d-appended-pkg\">window.__P3D_APPENDED_BOOT__ = window.__P3D_APPENDED_BOOT__ || []; window.__P3D_APPENDED_BOOT__.push(");
                sb.Append(pkgJson);
                sb.Append(");</script>");
            }
        }
    }

    private static string LoadViewerAsset(string relativeDiskPath, string embeddedLogicalName)
    {
        // 1. Check disk locations relative to assembly or workspace (allows live editing without recompile)
        string asmDir = Path.GetDirectoryName(typeof(HtmlPackager).Assembly.Location) ?? AppContext.BaseDirectory;
        string[] candidateDirs =
        {
            Path.Combine(asmDir, "Viewer"),
            Path.Combine(asmDir, "..", "Viewer"),
            Path.GetFullPath(Path.Combine(asmDir, "..", "..", "..", "..", "src", "Viewer")),
            Path.GetFullPath(Path.Combine(asmDir, "..", "..", "..", "..", "..", "src", "Viewer")),
            @"d:\Plant3DtoHTML\src\Viewer"
        };

        foreach (string dir in candidateDirs)
        {
            string candidate = Path.Combine(dir, relativeDiskPath);
            if (File.Exists(candidate))
            {
                return File.ReadAllText(candidate, Encoding.UTF8);
            }
        }

        // 2. Fallback to embedded resource in Plant3DtoHTML.Core.dll
        Assembly asm = typeof(HtmlPackager).Assembly;
        using Stream? s = asm.GetManifestResourceStream(embeddedLogicalName);
        if (s != null)
        {
            using var sr = new StreamReader(s, Encoding.UTF8);
            return sr.ReadToEnd();
        }

        throw new FileNotFoundException($"Viewer asset not found: {relativeDiskPath} ({embeddedLogicalName})");
    }

    private static bool HasLayerContent(RawSceneData raw) =>
        raw.Components.Count > 0 ||
        raw.Pipes.Count > 0 ||
        raw.PartGeometries.Count > 0 ||
        raw.InsulationPartGeometries.Count > 0;

    private static ExportOptions CloneOptionsForLayer(
        ExportOptions source,
        Vec3d lockedOriginCad,
        string layerTitle,
        DwgSourceLinkMetadata? layerSourceLink)
    {
        return new ExportOptions
        {
            Scope = source.Scope,
            Mode = source.Mode,
            Quality = source.Quality,
            IncludeXrefs = source.IncludeXrefs,
            SelectedXrefNames = source.SelectedXrefNames,
            IncludeXrefsInMultiDwg = source.IncludeXrefsInMultiDwg,
            ExcludedXrefPaths = source.ExcludedXrefPaths,
            IncludeFasteners = source.IncludeFasteners,
            IncludeInsulation = source.IncludeInsulation,
            IncludeGenericAndProxy = source.IncludeGenericAndProxy,
            EnableInstancing = source.EnableInstancing,
            ChunkMaxBytes = source.ChunkMaxBytes,
            MaxTrianglesPerBatch = source.MaxTrianglesPerBatch,
            MaxTrianglesPerPrototype = source.MaxTrianglesPerPrototype,
            MaxTrianglesPerComponent = source.MaxTrianglesPerComponent,
            OutputPath = source.OutputPath,
            ModelTitle = layerTitle,
            OpenAfterExport = false,
            LinkToSourceDwg = layerSourceLink != null,
            FixedWorldOriginCad = lockedOriginCad,
            SourceLink = layerSourceLink
        };
    }

    private static RawSceneData MergeLayersIntoSingleRawScene(
        IReadOnlyList<LayeredRawScene> layers,
        string? modelTitle,
        DwgSourceLinkMetadata? sourceLink)
    {
        var merged = new RawSceneData
        {
            ModelTitle = string.IsNullOrWhiteSpace(modelTitle) ? "Plant 3D Model" : modelTitle,
            SourceLink = sourceLink
        };

        bool unitSet = false;
        int nextCompId = 1;

        foreach (var layer in layers)
        {
            if (layer?.RawScene == null) continue;
            RawSceneData src = layer.RawScene;
            if (!unitSet)
            {
                merged.SourceUnit = src.SourceUnit;
                merged.MetersPerUnit = src.MetersPerUnit;
                unitSet = true;
            }

            var idMap = new Dictionary<int, int>(src.Components.Count);
            foreach (var c in src.Components)
            {
                int newId = nextCompId++;
                idMap[c.CompId] = newId;
                var clone = new ComponentRecord
                {
                    CompId = newId,
                    SourceModel = c.SourceModel,
                    Category = c.Category,
                    LineNumber = c.LineNumber,
                    Size = c.Size,
                    Spec = c.Spec,
                    Service = c.Service,
                    PartType = c.PartType,
                    Tag = c.Tag,
                    Layer = c.Layer,
                    ColorRgb = c.ColorRgb,
                    WorldBBoxCad = c.WorldBBoxCad,
                    CopElevation = c.CopElevation,
                    BopElevation = c.BopElevation,
                    TopElevation = c.TopElevation,
                    PipeLength = c.PipeLength
                };
                foreach (var kv in c.Properties)
                    clone.Properties[kv.Key] = kv.Value;
                merged.Components.Add(clone);
            }

            foreach (var p in src.Pipes)
            {
                if (!idMap.TryGetValue(p.CompId, out int mappedId)) continue;
                merged.Pipes.Add(new ParametricPipeRecord
                {
                    CompId = mappedId,
                    StartCad = p.StartCad,
                    EndCad = p.EndCad,
                    OuterRadiusCad = p.OuterRadiusCad,
                    InsulationRadiusCad = p.InsulationRadiusCad
                });
            }

            foreach (var g in src.PartGeometries)
            {
                if (!idMap.TryGetValue(g.CompId, out int mappedId)) continue;
                merged.PartGeometries.Add(new CandidatePartGeometry
                {
                    CompId = mappedId,
                    ExplicitPrototypeKey = g.ExplicitPrototypeKey,
                    MeshCad = g.MeshCad,
                    TransformCadRowMajor4x4 = g.TransformCadRowMajor4x4
                });
            }

            foreach (var ig in src.InsulationPartGeometries)
            {
                if (!idMap.TryGetValue(ig.CompId, out int mappedId)) continue;
                merged.InsulationPartGeometries.Add(new CandidatePartGeometry
                {
                    CompId = mappedId,
                    ExplicitPrototypeKey = ig.ExplicitPrototypeKey,
                    MeshCad = ig.MeshCad,
                    TransformCadRowMajor4x4 = ig.TransformCadRowMajor4x4
                });
            }

            merged.SkippedProxies += src.SkippedProxies;
            merged.Warnings.AddRange(src.Warnings);
        }

        return merged;
    }

    private static string EnsureExtension(string path, string ext)
    {
        if (string.IsNullOrWhiteSpace(path))
            path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Plant3D_Export" + ext);
        if (path.EndsWith(':'))
            path += Path.DirectorySeparatorChar;
        if (path.EndsWith(Path.DirectorySeparatorChar) || path.EndsWith(Path.AltDirectorySeparatorChar))
            return Path.Combine(path, "Plant3D_Export" + ext);
        if (path.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
            return path;
        if (path.EndsWith(".p3dview", StringComparison.OrdinalIgnoreCase))
            return path[..^8] + ext;
        if (path.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
            return path[..^5] + ext;
        if (path.EndsWith(".htm", StringComparison.OrdinalIgnoreCase))
            return path[..^4] + ext;
        if (path.EndsWith(".p3dweb", StringComparison.OrdinalIgnoreCase))
            return path[..^7] + ext;
        return path + ext;
    }

    private static string ResolveChunkedFolderPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Plant3D_Viewer");

        if (path.EndsWith(".p3dview", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(".htm", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(".p3dweb", StringComparison.OrdinalIgnoreCase))
        {
            string dir = Path.GetDirectoryName(path) ?? ".";
            string fileName = Path.GetFileName(path);
            if (fileName.Equals("index.html", StringComparison.OrdinalIgnoreCase) &&
                (File.Exists(path) || Directory.Exists(Path.Combine(dir, "chunks"))))
            {
                return dir;
            }
            string stem = Path.GetFileNameWithoutExtension(path);
            return Path.Combine(dir, stem + "_Viewer");
        }
        return path;
    }

    private static string EscapeJsonForHtmlScript(string json) =>
        json.Replace("<", "\\u003c", StringComparison.Ordinal)
            .Replace(">", "\\u003e", StringComparison.Ordinal)
            .Replace("&", "\\u0026", StringComparison.Ordinal);

    private static Vec3d? ToVec3d(double[]? arr)
    {
        if (arr is not { Length: 3 })
            return null;
        if (!double.IsFinite(arr[0]) || !double.IsFinite(arr[1]) || !double.IsFinite(arr[2]))
            return null;
        return new Vec3d(arr[0], arr[1], arr[2]);
    }

    private static bool IsFiniteOrigin(double[]? arr) =>
        arr is { Length: 3 } &&
        double.IsFinite(arr[0]) &&
        double.IsFinite(arr[1]) &&
        double.IsFinite(arr[2]);

    private static bool HasP3dViewMagic(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> header = stackalloc byte[4];
            return fs.Read(header) == 4 &&
                   header[0] == (byte)'P' &&
                   header[1] == (byte)'3' &&
                   header[2] == (byte)'D' &&
                   header[3] == (byte)'V';
        }
        catch
        {
            return false;
        }
    }

    private static OutputMode GuessModeFromPath(string path)
    {
        string ext = Path.GetExtension(path);
        if (ext.Equals(".p3dview", StringComparison.OrdinalIgnoreCase))
            return OutputMode.DesktopPackage;
        if (ext.Equals(".p3dweb", StringComparison.OrdinalIgnoreCase) || ext.Equals(".p3dw", StringComparison.OrdinalIgnoreCase))
            return OutputMode.AreaPackage;
        if (ext.Equals(".html", StringComparison.OrdinalIgnoreCase) || ext.Equals(".htm", StringComparison.OrdinalIgnoreCase))
        {
            string dir = Path.GetDirectoryName(path) ?? ".";
            if (Path.GetFileName(path).Equals("index.html", StringComparison.OrdinalIgnoreCase) &&
                Directory.Exists(Path.Combine(dir, "chunks")))
            {
                return OutputMode.ChunkedFolder;
            }
            return OutputMode.SingleHtml;
        }
        return OutputMode.ChunkedFolder;
    }

    private static bool TryExtractReviewStats(string json, out long updatedAt, out int pinsCount, out int viewpointsCount)
    {
        updatedAt = 0;
        pinsCount = 0;
        viewpointsCount = 0;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;

            if (root.TryGetProperty("updatedAt", out var updProp) && updProp.ValueKind == JsonValueKind.Number)
            {
                if (updProp.TryGetInt64(out long l))
                    updatedAt = l;
                else if (updProp.TryGetDouble(out double d) && double.IsFinite(d))
                    updatedAt = (long)d;
            }

            if (root.TryGetProperty("reviewPins", out var pinsProp) && pinsProp.ValueKind == JsonValueKind.Array)
                pinsCount = pinsProp.GetArrayLength();

            if (root.TryGetProperty("viewpoints", out var vpsProp) && vpsProp.ValueKind == JsonValueKind.Array)
                viewpointsCount = vpsProp.GetArrayLength();

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static void WriteAllTextAtomic(string targetPath, string content)
    {
        EnsureParentDir(targetPath);
        string dir = Path.GetDirectoryName(targetPath) ?? ".";
        string tempPath = Path.Combine(dir, $".{Path.GetFileName(targetPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var sw = new StreamWriter(fs, Encoding.UTF8))
            {
                sw.Write(content);
                sw.Flush();
                fs.Flush(flushToDisk: true);
            }
            MoveAtomicWithRetry(tempPath, targetPath);
        }
        catch
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { /* ignore */ }
            throw;
        }
    }

    private static void WriteAllBytesAtomic(string targetPath, byte[] bytes)
    {
        EnsureParentDir(targetPath);
        string dir = Path.GetDirectoryName(targetPath) ?? ".";
        string tempPath = Path.Combine(dir, $".{Path.GetFileName(targetPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes);
                fs.Flush(flushToDisk: true);
            }
            MoveAtomicWithRetry(tempPath, targetPath);
        }
        catch
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { /* ignore */ }
            throw;
        }
    }

    private static void MoveAtomicWithRetry(string tempPath, string targetPath)
    {
        const int maxAttempts = 6;
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(tempPath, targetPath, overwrite: true);
                return;
            }
            catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException) && attempt < maxAttempts)
            {
                Thread.Sleep(attempt * 20);
            }
        }
    }

    private static void EnsureParentDir(string filePath)
    {
        string? dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
    }

    private static string SanitizeFileName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "Model";
        char[] invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
        {
            sb.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
        }
        return sb.ToString();
    }
}
