using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Plant3DtoHTML.Core.Packaging;
using Plant3DtoHTML.Core.Serialization;

namespace Plant3DtoHTML.Core.Links;

/// <summary>
/// Isolated shadow workspace created strictly under %LOCALAPPDATA%\Plant3DtoHTML\shadow\&lt;jobGuid&gt;\.
/// Guarantees zero locks, zero writes, and zero temp files inside the user's live Plant 3D project directory.
/// </summary>
public sealed class ShadowWorkspaceInfo
{
    public string ShadowRoot { get; init; } = string.Empty;
    public string ShadowJobDir { get; init; } = string.Empty;
    public string ShadowModelDir { get; init; } = string.Empty;
    public string PrimaryShadowDwgPath { get; init; } = string.Empty;
    public string PrimaryOriginalDwgPath { get; init; } = string.Empty;
    public string? ShadowPipingDcfPath { get; init; }
    public string? OriginalPipingDcfPath { get; init; }
    public Dictionary<string, string> ShadowToOriginalPathMap { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class BackgroundRefreshRequest
{
    public IncrementalRefreshPlan Plan { get; init; } = null!;
    public DwgSourceLinkMetadata? SourceLink { get; init; }
    public IReadOnlyList<P3dViewSourceLayer>? ExistingLayers { get; init; }
    public DwgExportProfileSnapshot? ExportProfile { get; init; }
    public double[]? FixedWorldOriginCad { get; init; }
    public string? PreferredAcadVersion { get; init; }
    public AcCoreConsoleInstallation? InstallationOverride { get; init; }
    public int MaxParallelWorkers { get; init; } = 3;
    public TimeSpan WorkerTimeout { get; init; } = TimeSpan.FromMinutes(15);
    public string? ShadowRootOverride { get; init; }
}

public sealed class BackgroundRefreshRunResult
{
    public bool Ok { get; init; }
    public bool WasCancelled { get; init; }
    public bool WasUpToDate { get; init; }
    public string Message { get; init; } = string.Empty;
    public IncrementalRefreshPlanKind PlanKind { get; init; }
    public string? AcadVersionUsed { get; init; }
    public long ElapsedMs { get; init; }

    /// <summary>
    /// True for FullUpgrade / FullWithLayerReuse where <see cref="OrderedLayers"/> carries the complete
    /// new layer order (with Reused=true entries referencing unchanged existing chunks).
    /// False for IncrementalXrefsOnly where <see cref="LayerReplacements"/> contains only modified XREF layers.
    /// </summary>
    public bool IsFullLayerSet { get; init; }

    /// <summary>
    /// Freshly compiled layer replacements keyed by LayerKey, ready for P3dViewContainer.SpliceLayers(...).
    /// </summary>
    public Dictionary<string, (List<byte[]> Chunks, P3dViewSourceLayer Layer)> LayerReplacements { get; init; }
        = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Complete ordered layer entries for FullUpgrade / FullWithLayerReuse (ready for P3dViewContainer.SpliceOrderedLayers).
    /// </summary>
    public List<LayeredStagingEntry>? OrderedLayers { get; init; }

    /// <summary>
    /// Flattened chunks and source layers for FullUpgrade when all layers were freshly extracted.
    /// </summary>
    public List<byte[]>? FullUpgradeChunks { get; init; }
    public List<P3dViewSourceLayer>? FullUpgradeLayers { get; init; }

    public string? ExportId { get; init; }
    public string? ModelTitle { get; init; }
    public string? Unit { get; init; }
    public double[]? WorldOriginCad { get; init; }
    public DwgSourceLinkMetadata? UpdatedSourceLink { get; init; }
    public int TotalComponents { get; init; }
    public long TotalTriangles { get; init; }
    public List<string> Warnings { get; init; } = new();
}

/// <summary>
/// Request for parallel zero-touch extraction of multiple independent .dwg files
/// (Navisworks-style Project / Multi-DWG Federation without XREF Attach).
/// </summary>
public sealed class BackgroundDwgBatchRequest
{
    public IReadOnlyList<string> DwgPaths { get; init; } = Array.Empty<string>();
    public bool IncludeXrefsInsideDwgs { get; init; }
    public IReadOnlyCollection<string>? AlreadyFederatedDwgPaths { get; init; }
    public DwgExportProfileSnapshot? ExportProfile { get; init; }
    public double[]? FixedWorldOriginCad { get; init; }
    public string? FixedUnit { get; init; }
    public string? ModelTitle { get; init; }
    public string? PreferredAcadVersion { get; init; }
    public AcCoreConsoleInstallation? InstallationOverride { get; init; }
    public int MaxParallelWorkers { get; init; } = 3;
    public TimeSpan WorkerTimeout { get; init; } = TimeSpan.FromMinutes(15);
    public string? ShadowRootOverride { get; init; }
}

/// <summary>
/// Result of <see cref="BackgroundAcCoreRefreshRunner.ExtractDwgBatchAsync"/> containing
/// deterministic per-DWG layers, flattened chunks, locked WorldOriginCad/Unit, and federated SourceLink.
/// </summary>
public sealed class BackgroundDwgBatchResult
{
    public bool Ok { get; init; }
    public bool WasCancelled { get; init; }
    public string Message { get; init; } = string.Empty;
    public string? AcadVersionUsed { get; init; }
    public long ElapsedMs { get; init; }
    public string ExportId { get; init; } = string.Empty;
    public string ModelTitle { get; init; } = "Plant 3D Model";
    public string Unit { get; init; } = "mm";
    public double[]? WorldOriginCad { get; init; }
    public DwgSourceLinkMetadata? SourceLink { get; init; }
    public List<LayeredStagingEntry> Layers { get; init; } = new();
    public List<P3dViewSourceLayer> SourceLayers { get; init; } = new();
    public List<byte[]> AllChunks { get; init; } = new();
    public int TotalComponents { get; init; }
    public long TotalTriangles { get; init; }
    public int SucceededDwgCount { get; init; }
    public int FailedDwgCount { get; init; }
    public List<string> Warnings { get; init; } = new();
    public List<string> FailedDwgs { get; init; } = new();
}

/// <summary>
/// Shared zero-freeze, zero-touch out-of-process AutoCAD Core Console refresh runner callable from
/// BOTH Plant3DViewer.exe and AutoCAD Plant 3D's ExportDialog.
///
/// Strict Zero-Touch Invariant:
/// - NEVER passes any live Plant 3D project .dwg or .dcf path to accoreconsole.exe (not even with /readonly).
/// - Copies ONLY required .dwg files and SQLite Piping.dcf (+ -wal/-shm) using FileShare.ReadWrite | FileShare.Delete
///   into %LOCALAPPDATA%\Plant3DtoHTML\shadow\&lt;jobGuid&gt;\, marks copies ReadOnly, and never copies Project.xml.
/// - Enforces a hard runtime path guard before Process.Start.
/// - Launches hidden accoreconsole.exe at ProcessPriorityClass.BelowNormal, supports CancellationToken process-tree kill,
///   and wipes the shadow directory completely in finally.
/// </summary>
public static class BackgroundAcCoreRefreshRunner
{
    private static ReadOnlySpan<byte> SqliteHeaderPrefix => "SQLite format 3"u8;
    private const int MaxCompanionShadowDwgs = 500;

    public static string GetShadowBaseDirectory()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData))
            localAppData = Path.GetTempPath();
        return Path.Combine(localAppData, "Plant3DtoHTML", "shadow");
    }

    /// <summary>
    /// Executes an <see cref="IncrementalRefreshPlan"/> using isolated read-only shadow copies and
    /// hidden low-priority accoreconsole.exe worker(s).
    /// </summary>
    public static async Task<BackgroundRefreshRunResult> RunAsync(
        BackgroundRefreshRequest request,
        IProgress<(int Completed, int Total, string Status)>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Plan);

        var sw = Stopwatch.StartNew();
        IncrementalRefreshPlan plan = request.Plan;

        if (plan.Kind == IncrementalRefreshPlanKind.UpToDate)
        {
            return new BackgroundRefreshRunResult
            {
                Ok = true,
                WasUpToDate = true,
                PlanKind = plan.Kind,
                Message = string.IsNullOrWhiteSpace(plan.SummaryText) ? "All linked DWG files are up to date." : plan.SummaryText,
                ElapsedMs = sw.ElapsedMilliseconds
            };
        }

        AcCoreConsoleInstallation? install = request.InstallationOverride
            ?? AcCoreConsoleLocator.FindBest(request.PreferredAcadVersion);

        if (install == null || !File.Exists(install.AcCoreConsolePath))
        {
            return new BackgroundRefreshRunResult
            {
                Ok = false,
                PlanKind = plan.Kind,
                Message = "AutoCAD Plant 3D Core Console (accoreconsole.exe) was not found on this machine.",
                ElapsedMs = sw.ElapsedMilliseconds
            };
        }

        string shadowBaseRoot = string.IsNullOrWhiteSpace(request.ShadowRootOverride)
            ? GetShadowBaseDirectory()
            : Path.GetFullPath(request.ShadowRootOverride);
        string shadowJobDir = Path.Combine(shadowBaseRoot, Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(shadowJobDir);
            ct.ThrowIfCancellationRequested();

            if (plan.Kind == IncrementalRefreshPlanKind.IncrementalXrefsOnly)
            {
                return await RunIncrementalXrefsAsync(
                    request,
                    install,
                    shadowJobDir,
                    progress,
                    sw,
                    ct).ConfigureAwait(false);
            }

            return await RunFullLayeredAsync(
                request,
                install,
                shadowJobDir,
                progress,
                sw,
                ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new BackgroundRefreshRunResult
            {
                Ok = false,
                WasCancelled = true,
                PlanKind = plan.Kind,
                AcadVersionUsed = install.AcadVersion,
                Message = "Background DWG refresh was cancelled.",
                ElapsedMs = sw.ElapsedMilliseconds
            };
        }
        catch (Exception ex)
        {
            return new BackgroundRefreshRunResult
            {
                Ok = false,
                PlanKind = plan.Kind,
                AcadVersionUsed = install.AcadVersion,
                Message = $"Background refresh failed: {ex.Message}",
                ElapsedMs = sw.ElapsedMilliseconds
            };
        }
        finally
        {
            DeleteShadowDirectory(shadowJobDir);
        }
    }

    /// <summary>
    /// Extracts multiple independent .dwg files in parallel using isolated read-only shadow workspaces
    /// and hidden BelowNormal accoreconsole.exe workers (Navisworks-style Multi-DWG Federation).
    /// Enforces 100% zero-touch on all live project files and cleans up the shadow workspace in finally.
    /// </summary>
    public static async Task<BackgroundDwgBatchResult> ExtractDwgBatchAsync(
        BackgroundDwgBatchRequest request,
        IProgress<(int Completed, int Total, string Status)>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var sw = Stopwatch.StartNew();
        List<string> selectedPaths = NormalizeDistinctDwgPaths(request.DwgPaths);
        if (selectedPaths.Count == 0)
        {
            return new BackgroundDwgBatchResult
            {
                Ok = false,
                Message = "No DWG files were selected for extraction.",
                ElapsedMs = sw.ElapsedMilliseconds
            };
        }

        AcCoreConsoleInstallation? install = request.InstallationOverride
            ?? AcCoreConsoleLocator.FindBest(request.PreferredAcadVersion);

        if (install == null || !File.Exists(install.AcCoreConsolePath))
        {
            return new BackgroundDwgBatchResult
            {
                Ok = false,
                Message = "AutoCAD Plant 3D Core Console (accoreconsole.exe) was not found on this machine.",
                ElapsedMs = sw.ElapsedMilliseconds
            };
        }

        string shadowBaseRoot = string.IsNullOrWhiteSpace(request.ShadowRootOverride)
            ? GetShadowBaseDirectory()
            : Path.GetFullPath(request.ShadowRootOverride);
        string shadowJobDir = Path.Combine(shadowBaseRoot, Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(shadowJobDir);
            ct.ThrowIfCancellationRequested();

            int total = selectedPaths.Count;
            int maxWorkers = Math.Min(total, Math.Clamp(request.MaxParallelWorkers, 1, 3));
            int completedCount = 0;

            progress?.Report((
                0,
                total,
                $"Extracting {total} DWG{(total == 1 ? "" : "s")} in background — AutoCAD unaffected..."));

            // Cache read-only SQLite Piping.dcf snapshots per unique original Piping.dcf path
            var dcfCache = new Dictionary<string, string?>(GetPathComparer());
            var dcfCacheLock = new object();

            // When IncludeXrefsInsideDwgs == true, shadow companion .dwg files ONCE into shared read-only model\
            Dictionary<string, string>? sharedShadowToOrig = null;
            Dictionary<string, string>? sharedOrigToShadow = null;
            List<string>? allFederatedNormPaths = null;
            var batchSetupWarnings = new List<string>();

            if (request.IncludeXrefsInsideDwgs)
            {
                List<string> existingSelected = selectedPaths
                    .Where(p => IsAllowedShadowDwgPath(p) && File.Exists(p))
                    .ToList();

                if (existingSelected.Count > 0)
                {
                    List<string> companionDwgs = DiscoverCompanionDwgPaths(existingSelected, MaxCompanionShadowDwgs);
                    string sharedModelDir = Path.Combine(shadowJobDir, "model");
                    (sharedShadowToOrig, sharedOrigToShadow) = CreateSharedShadowModelDir(
                        shadowJobDir,
                        sharedModelDir,
                        companionDwgs,
                        new HashSet<string>(existingSelected, GetPathComparer()),
                        batchSetupWarnings);
                }

                var fedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string p in selectedPaths)
                    fedSet.Add(DwgLinkTracker.NormalizePathKey(p));
                if (request.AlreadyFederatedDwgPaths != null)
                {
                    foreach (string raw in request.AlreadyFederatedDwgPaths)
                    {
                        if (!string.IsNullOrWhiteSpace(raw))
                            fedSet.Add(DwgLinkTracker.NormalizePathKey(raw));
                    }
                }
                allFederatedNormPaths = fedSet.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
            }

            var slotResults = new BatchSlotOutcome?[total];
            using var semaphore = new SemaphoreSlim(maxWorkers, maxWorkers);
            var tasks = new List<Task>(total);

            for (int i = 0; i < total; i++)
            {
                int slotIndex = i;
                string origDwgPath = selectedPaths[i];

                tasks.Add(Task.Run(async () =>
                {
                    await semaphore.WaitAsync(ct).ConfigureAwait(false);
                    string displayName = Path.GetFileName(origDwgPath);
                    try
                    {
                        ct.ThrowIfCancellationRequested();

                        if (!IsAllowedShadowDwgPath(origDwgPath))
                        {
                            slotResults[slotIndex] = BatchSlotOutcome.Failed(displayName, $"Refused non-DWG path: {origDwgPath}");
                            return;
                        }

                        if (!File.Exists(origDwgPath))
                        {
                            slotResults[slotIndex] = BatchSlotOutcome.Failed(displayName, $"DWG file not found: {origDwgPath}");
                            return;
                        }

                        (string? shadowDcfPath, string? origDcfPath) = GetOrSnapshotPipingDcf(
                            origDwgPath,
                            shadowJobDir,
                            dcfCache,
                            dcfCacheLock);

                        string shadowDwgPath;
                        Dictionary<string, string> shadowToOrigMap;
                        List<string>? excludedForWorker = null;

                        if (request.IncludeXrefsInsideDwgs)
                        {
                            if (sharedOrigToShadow == null ||
                                sharedShadowToOrig == null ||
                                !sharedOrigToShadow.TryGetValue(origDwgPath, out string? mappedShadow) ||
                                string.IsNullOrWhiteSpace(mappedShadow))
                            {
                                slotResults[slotIndex] = BatchSlotOutcome.Failed(displayName, $"Failed to shadow DWG: {origDwgPath}");
                                return;
                            }

                            shadowDwgPath = mappedShadow;
                            shadowToOrigMap = sharedShadowToOrig;

                            if (allFederatedNormPaths is { Count: > 1 })
                            {
                                string selfNorm = DwgLinkTracker.NormalizePathKey(origDwgPath);
                                excludedForWorker = allFederatedNormPaths
                                    .Where(p => !string.Equals(p, selfNorm, StringComparison.OrdinalIgnoreCase))
                                    .ToList();
                                if (excludedForWorker.Count == 0)
                                    excludedForWorker = null;
                            }
                        }
                        else
                        {
                            string workerModelSubDir = Path.Combine(shadowJobDir, "model", $"w{slotIndex}");
                            ShadowWorkspaceInfo shadow = CreateShadowWorkspaceInModelDir(
                                shadowJobDir,
                                workerModelSubDir,
                                origDwgPath,
                                additionalDwgPaths: null,
                                shadowDcfPath,
                                origDcfPath);
                            shadowDwgPath = shadow.PrimaryShadowDwgPath;
                            shadowToOrigMap = shadow.ShadowToOriginalPathMap;
                        }

                        string sourceName = Path.GetFileNameWithoutExtension(origDwgPath);
                        if (string.IsNullOrWhiteSpace(sourceName))
                            sourceName = $"DWG_{slotIndex}";
                        string layerKey = IncrementalRefreshPlanner.BuildFederatedLayerKey(origDwgPath);

                        string workerRunDir = Path.Combine(shadowJobDir, $"w{slotIndex}");
                        Directory.CreateDirectory(workerRunDir);
                        string outputStagingPath = Path.Combine(workerRunDir, "stage.p3dstage");
                        string resultJsonPath = Path.Combine(workerRunDir, "result.json");

                        DwgExportProfileSnapshot workerProfile = request.ExportProfile != null
                            ? request.ExportProfile.Clone()
                            : new DwgExportProfileSnapshot();
                        workerProfile.IncludeXrefs = request.IncludeXrefsInsideDwgs;
                        workerProfile.SelectedXrefNames = null;
                        workerProfile.ModelTitle = sourceName;

                        var requestedLayer = new P3dViewSourceLayer
                        {
                            LayerKey = layerKey,
                            SourceName = sourceName,
                            SourceDwgPath = origDwgPath,
                            IsHost = false
                        };

                        var jobSpec = new HeadlessRefreshJobSpec
                        {
                            Mode = HeadlessRefreshJobSpec.ModeSingleLayer,
                            ShadowDwgPath = shadowDwgPath,
                            OriginalDwgPath = origDwgPath,
                            ShadowPipingDcfPath = shadowDcfPath,
                            LayerKey = layerKey,
                            SourceName = sourceName,
                            IsHost = false,
                            XrefTransform4x4 = null,
                            FixedWorldOriginCad = null,
                            ExportProfile = workerProfile,
                            ExcludedXrefPaths = excludedForWorker,
                            OutputStagingPath = outputStagingPath,
                            ResultJsonPath = resultJsonPath,
                            ShadowToOriginalPathMap = shadowToOrigMap
                        };

                        WorkerExecutionOutcome workerOutcome = await ExecuteWorkerAsync(
                            install,
                            shadowJobDir,
                            workerRunDir,
                            jobSpec,
                            request.WorkerTimeout,
                            ct).ConfigureAwait(false);

                        if (!workerOutcome.Ok || workerOutcome.Payload == null)
                        {
                            slotResults[slotIndex] = BatchSlotOutcome.Failed(displayName, workerOutcome.ErrorMessage);
                            return;
                        }

                        var slotWarnings = new List<string>();
                        if (workerOutcome.Result?.Warnings != null)
                            slotWarnings.AddRange(workerOutcome.Result.Warnings);

                        (List<byte[]> layerChunks, P3dViewSourceLayer updatedLayer) = ExtractSingleLayerOutcome(
                            requestedLayer,
                            workerOutcome.Payload,
                            workerOutcome.Result,
                            shadowToOrigMap);

                        // Keep 0-component DWGs as ChunkCount=0 layers so future edits appear on Refresh
                        if (updatedLayer.ComponentCount <= 0 && updatedLayer.TriangleCount <= 0)
                        {
                            layerChunks.Clear();
                            updatedLayer.ChunkCount = 0;
                            slotWarnings.Add($"'{displayName}' has 0 visible 3D components (layer retained for future Refresh).");
                        }

                        double[]? layerOrigin = null;
                        string? layerUnit = null;
                        if (layerChunks.Count > 0)
                        {
                            layerOrigin = ExtractFiniteOrigin(workerOutcome.Result?.WorldOriginCad)
                                ?? ExtractFiniteOrigin(workerOutcome.Payload.WorldOriginCad);
                            layerUnit = FirstNonEmpty(workerOutcome.Result?.Unit, workerOutcome.Payload.Unit);

                            if (layerOrigin == null || string.IsNullOrWhiteSpace(layerUnit))
                            {
                                try
                                {
                                    var inspected = P3dwSerializer.InspectChunk(layerChunks[0]);
                                    layerOrigin ??= ExtractFiniteOrigin(inspected.Header?.worldOriginCad);
                                    layerUnit = FirstNonEmpty(layerUnit, inspected.Header?.sourceUnit);
                                }
                                catch
                                {
                                    // Best-effort fallback
                                }
                            }
                        }

                        slotResults[slotIndex] = BatchSlotOutcome.Succeeded(
                            updatedLayer,
                            layerChunks,
                            layerOrigin,
                            layerUnit,
                            slotWarnings);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        slotResults[slotIndex] = BatchSlotOutcome.Failed(displayName, ex.Message);
                    }
                    finally
                    {
                        if (!ct.IsCancellationRequested)
                        {
                            int done = Interlocked.Increment(ref completedCount);
                            progress?.Report((done, total, $"{done} / {total} — {displayName}"));
                        }
                        semaphore.Release();
                    }
                }, ct));
            }

            await Task.WhenAll(tasks).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            // Assemble deterministically in input order 0..N-1
            var allChunks = new List<byte[]>();
            var sourceLayers = new List<P3dViewSourceLayer>(total);
            var layeredEntries = new List<LayeredStagingEntry>(total);
            var warnings = new List<string>(batchSetupWarnings);
            var failedDwgs = new List<string>();
            int totalComponents = 0;
            long totalTriangles = 0;
            int succeededCount = 0;
            int failedCount = 0;
            double[]? firstNonEmptyOrigin = null;
            string? firstNonEmptyUnit = null;

            for (int i = 0; i < total; i++)
            {
                BatchSlotOutcome? outcome = slotResults[i];
                if (outcome == null || !outcome.Ok || outcome.Layer == null)
                {
                    failedCount++;
                    string err = outcome?.ErrorMessage ?? $"{Path.GetFileName(selectedPaths[i])}: Unknown extraction failure.";
                    failedDwgs.Add(err);
                    warnings.Add($"Failed DWG: {err}");
                    continue;
                }

                succeededCount++;
                if (outcome.Warnings is { Count: > 0 })
                    warnings.AddRange(outcome.Warnings);

                P3dViewSourceLayer layer = outcome.Layer.Clone();
                layer.FirstChunkIndex = allChunks.Count;
                List<byte[]> chunks = outcome.Chunks ?? new List<byte[]>();
                layer.ChunkCount = chunks.Count;
                allChunks.AddRange(chunks);

                sourceLayers.Add(layer);
                layeredEntries.Add(new LayeredStagingEntry
                {
                    Layer = layer.Clone(),
                    Reused = false,
                    Chunks = chunks
                });

                totalComponents += layer.ComponentCount;
                totalTriangles += layer.TriangleCount;

                if (chunks.Count > 0 && firstNonEmptyOrigin == null)
                {
                    firstNonEmptyOrigin = outcome.WorldOriginCad;
                    firstNonEmptyUnit = outcome.Unit;
                }
            }

            if (succeededCount == 0)
            {
                return new BackgroundDwgBatchResult
                {
                    Ok = false,
                    AcadVersionUsed = install.AcadVersion,
                    ElapsedMs = sw.ElapsedMilliseconds,
                    FailedDwgCount = failedCount,
                    FailedDwgs = failedDwgs,
                    Warnings = warnings,
                    Message = $"Failed to extract any selected DWG: {string.Join(" | ", failedDwgs)}"
                };
            }

            if (allChunks.Count == 0)
            {
                return new BackgroundDwgBatchResult
                {
                    Ok = false,
                    AcadVersionUsed = install.AcadVersion,
                    ElapsedMs = sw.ElapsedMilliseconds,
                    SucceededDwgCount = succeededCount,
                    FailedDwgCount = failedCount,
                    FailedDwgs = failedDwgs,
                    SourceLayers = sourceLayers,
                    Layers = layeredEntries,
                    Warnings = warnings,
                    Message = "No visible 3D geometry was found in any of the selected DWG files."
                };
            }

            string resolvedModelTitle = !string.IsNullOrWhiteSpace(request.ModelTitle)
                ? request.ModelTitle.Trim()
                : (!string.IsNullOrWhiteSpace(request.ExportProfile?.ModelTitle)
                    ? request.ExportProfile.ModelTitle.Trim()
                    : (sourceLayers.Count == 1
                        ? sourceLayers[0].SourceName
                        : $"Federated Model ({sourceLayers.Count} DWGs)"));

            double[]? fixedOrigin = ExtractFiniteOrigin(request.FixedWorldOriginCad);
            double[] resolvedOrigin = fixedOrigin ?? firstNonEmptyOrigin ?? new double[] { 0.0, 0.0, 0.0 };
            string resolvedUnit = fixedOrigin != null
                ? (FirstNonEmpty(request.FixedUnit, firstNonEmptyUnit) ?? "mm")
                : (FirstNonEmpty(firstNonEmptyUnit, request.FixedUnit) ?? "mm");

            DwgExportProfileSnapshot baseProfile = request.ExportProfile != null
                ? request.ExportProfile.Clone()
                : new DwgExportProfileSnapshot();
            baseProfile.IncludeXrefs = request.IncludeXrefsInsideDwgs;
            baseProfile.SelectedXrefNames = null;
            baseProfile.ModelTitle = resolvedModelTitle;

            var baseLink = new DwgSourceLinkMetadata
            {
                MasterDwg = null,
                IsFederated = true,
                ExportProfile = baseProfile
            };
            DwgSourceLinkMetadata? sourceLink = P3dViewContainer.BuildSourceLinkFromLayers(sourceLayers, baseLink);
            if (sourceLink != null)
            {
                sourceLink.IsFederated = true;
                sourceLink.MasterDwg = null;
                sourceLink.ExportProfile = baseProfile;
            }

            string summaryMsg = failedCount > 0
                ? $"Extracted {succeededCount}/{total} DWG{(total == 1 ? "" : "s")} ({failedCount} failed, {totalComponents:N0} components) in {sw.Elapsed.TotalSeconds:F1}s."
                : $"Extracted {succeededCount} DWG{(succeededCount == 1 ? "" : "s")} ({totalComponents:N0} components) in {sw.Elapsed.TotalSeconds:F1}s.";

            return new BackgroundDwgBatchResult
            {
                Ok = true,
                AcadVersionUsed = install.AcadVersion,
                ElapsedMs = sw.ElapsedMilliseconds,
                ExportId = Guid.NewGuid().ToString("N"),
                ModelTitle = resolvedModelTitle,
                Unit = resolvedUnit,
                WorldOriginCad = (double[])resolvedOrigin.Clone(),
                SourceLink = sourceLink,
                Layers = layeredEntries,
                SourceLayers = sourceLayers,
                AllChunks = allChunks,
                TotalComponents = totalComponents,
                TotalTriangles = totalTriangles,
                SucceededDwgCount = succeededCount,
                FailedDwgCount = failedCount,
                Warnings = warnings,
                FailedDwgs = failedDwgs,
                Message = summaryMsg
            };
        }
        catch (OperationCanceledException)
        {
            return new BackgroundDwgBatchResult
            {
                Ok = false,
                WasCancelled = true,
                AcadVersionUsed = install.AcadVersion,
                ElapsedMs = sw.ElapsedMilliseconds,
                Message = "Background multi-DWG extraction was cancelled."
            };
        }
        catch (Exception ex)
        {
            return new BackgroundDwgBatchResult
            {
                Ok = false,
                AcadVersionUsed = install.AcadVersion,
                ElapsedMs = sw.ElapsedMilliseconds,
                Message = $"Background multi-DWG extraction failed: {ex.Message}"
            };
        }
        finally
        {
            DeleteShadowDirectory(shadowJobDir);
        }
    }

    private sealed record BatchSlotOutcome(
        bool Ok,
        string ErrorMessage,
        P3dViewSourceLayer? Layer,
        List<byte[]>? Chunks,
        double[]? WorldOriginCad,
        string? Unit,
        List<string>? Warnings)
    {
        public static BatchSlotOutcome Succeeded(
            P3dViewSourceLayer layer,
            List<byte[]> chunks,
            double[]? origin,
            string? unit,
            List<string> warnings)
            => new(true, string.Empty, layer, chunks, origin, unit, warnings);

        public static BatchSlotOutcome Failed(string displayName, string error)
            => new(false, $"{displayName}: {error}", null, null, null, null, null);
    }

    private static async Task<BackgroundRefreshRunResult> RunIncrementalXrefsAsync(
        BackgroundRefreshRequest request,
        AcCoreConsoleInstallation install,
        string shadowJobDir,
        IProgress<(int Completed, int Total, string Status)>? progress,
        Stopwatch sw,
        CancellationToken ct)
    {
        IncrementalRefreshPlan plan = request.Plan;
        List<P3dViewSourceLayer> modifiedLayers = plan.ModifiedLayers;
        if (modifiedLayers.Count == 0)
        {
            return new BackgroundRefreshRunResult
            {
                Ok = true,
                WasUpToDate = true,
                PlanKind = plan.Kind,
                AcadVersionUsed = install.AcadVersion,
                Message = "No modified XREF layers require refresh.",
                ElapsedMs = sw.ElapsedMilliseconds
            };
        }

        // Snapshot SQLite Piping.dcf read-only per unique original Piping.dcf path
        var dcfCache = new Dictionary<string, string?>(GetPathComparer());
        var dcfCacheLock = new object();

        DwgExportProfileSnapshot? effectiveProfile = request.ExportProfile ?? request.SourceLink?.ExportProfile;
        bool includeXrefs = effectiveProfile?.IncludeXrefs ?? true;
        string? masterDwgPath = !string.IsNullOrWhiteSpace(plan.MasterDwgPath)
            ? plan.MasterDwgPath
            : request.SourceLink?.MasterDwg?.Path;

        int total = modifiedLayers.Count;
        int maxWorkers = Math.Min(total, Math.Clamp(request.MaxParallelWorkers, 1, 3));
        int completedCount = 0;

        string initialPreview = string.Join(", ", modifiedLayers.Take(2).Select(GetDisplayDwgName));
        if (modifiedLayers.Count > 2)
            initialPreview += $" +{modifiedLayers.Count - 2} more";

        progress?.Report((
            0,
            total,
            $"Refreshing {total} modified DWG{(total == 1 ? "" : "s")} ({initialPreview}) in background — AutoCAD unaffected..."));

        var replacements = new ConcurrentDictionary<string, (List<byte[]> Chunks, P3dViewSourceLayer Layer)>(
            StringComparer.OrdinalIgnoreCase);
        var warnings = new ConcurrentBag<string>();
        var errors = new ConcurrentBag<string>();

        using var semaphore = new SemaphoreSlim(maxWorkers, maxWorkers);
        var tasks = new List<Task>(total);

        for (int i = 0; i < total; i++)
        {
            int workerIndex = i;
            P3dViewSourceLayer targetLayer = modifiedLayers[i];

            tasks.Add(Task.Run(async () =>
            {
                await semaphore.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    ct.ThrowIfCancellationRequested();

                    string layerDisplay = GetDisplayDwgName(targetLayer);
                    if (string.IsNullOrWhiteSpace(targetLayer.SourceDwgPath) || !File.Exists(targetLayer.SourceDwgPath))
                    {
                        errors.Add($"Modified layer '{layerDisplay}' DWG file is not accessible: {targetLayer.SourceDwgPath}");
                        return;
                    }

                    (string? shadowDcfPath, string? origDcfPath) = GetOrSnapshotPipingDcf(
                        targetLayer.SourceDwgPath,
                        shadowJobDir,
                        dcfCache,
                        dcfCacheLock);

                    bool isFederatedLayer = IncrementalRefreshPlanner.IsFederatedLayer(targetLayer);
                    bool targetIncludeXrefs = isFederatedLayer
                        ? ShouldFederatedLayerIncludeXrefs(targetLayer, request.SourceLink, effectiveProfile)
                        : includeXrefs;

                    List<string>? extraDwgs = null;
                    List<string>? excludedXrefPaths = null;

                    if (targetIncludeXrefs)
                    {
                        extraDwgs = targetLayer.ChildXrefs?
                            .Where(c => c != null && !string.IsNullOrWhiteSpace(c.Path))
                            .Select(c => c.Path)
                            .ToList();

                        if (isFederatedLayer)
                        {
                            excludedXrefPaths = BuildExcludedXrefPathsForLayer(
                                targetLayer.SourceDwgPath,
                                request.ExistingLayers,
                                plan.ReusableLayers,
                                modifiedLayers,
                                masterDwgPath);

                            List<string> companions = DiscoverCompanionDwgPaths([targetLayer.SourceDwgPath], MaxCompanionShadowDwgs);
                            if (companions.Count > 1)
                            {
                                extraDwgs ??= new List<string>(companions.Count);
                                extraDwgs.AddRange(companions);
                            }
                        }
                    }

                    DwgExportProfileSnapshot? workerProfile = effectiveProfile;
                    if (isFederatedLayer)
                    {
                        workerProfile = effectiveProfile != null
                            ? effectiveProfile.Clone()
                            : new DwgExportProfileSnapshot();
                        workerProfile.IncludeXrefs = targetIncludeXrefs;
                        workerProfile.SelectedXrefNames = null;
                        if (!string.IsNullOrWhiteSpace(targetLayer.SourceName))
                            workerProfile.ModelTitle = targetLayer.SourceName;
                    }

                    string workerModelSubDir = Path.Combine(shadowJobDir, "model", $"w{workerIndex}");
                    ShadowWorkspaceInfo shadow = CreateShadowWorkspaceInModelDir(
                        shadowJobDir,
                        workerModelSubDir,
                        targetLayer.SourceDwgPath,
                        extraDwgs,
                        shadowDcfPath,
                        origDcfPath);

                    string workerRunDir = Path.Combine(shadowJobDir, $"w{workerIndex}");
                    Directory.CreateDirectory(workerRunDir);
                    string outputStagingPath = Path.Combine(workerRunDir, "stage.p3dstage");
                    string resultJsonPath = Path.Combine(workerRunDir, "result.json");

                    var jobSpec = new HeadlessRefreshJobSpec
                    {
                        Mode = HeadlessRefreshJobSpec.ModeSingleLayer,
                        ShadowDwgPath = shadow.PrimaryShadowDwgPath,
                        OriginalDwgPath = shadow.PrimaryOriginalDwgPath,
                        ShadowPipingDcfPath = shadow.ShadowPipingDcfPath,
                        LayerKey = targetLayer.LayerKey,
                        SourceName = targetLayer.SourceName,
                        IsHost = targetLayer.IsHost,
                        XrefTransform4x4 = targetLayer.XrefTransform4x4 is { Length: 16 }
                            ? (double[])targetLayer.XrefTransform4x4.Clone()
                            : null,
                        FixedWorldOriginCad = isFederatedLayer
                            ? null
                            : (request.FixedWorldOriginCad is { Length: 3 }
                                ? (double[])request.FixedWorldOriginCad.Clone()
                                : null),
                        ExportProfile = workerProfile,
                        ExcludedXrefPaths = excludedXrefPaths,
                        OutputStagingPath = outputStagingPath,
                        ResultJsonPath = resultJsonPath,
                        ShadowToOriginalPathMap = shadow.ShadowToOriginalPathMap
                    };

                    var workerOutcome = await ExecuteWorkerAsync(
                        install,
                        shadowJobDir,
                        workerRunDir,
                        jobSpec,
                        request.WorkerTimeout,
                        ct).ConfigureAwait(false);

                    if (!workerOutcome.Ok || workerOutcome.Payload == null)
                    {
                        errors.Add($"{layerDisplay}: {workerOutcome.ErrorMessage}");
                        return;
                    }

                    if (workerOutcome.Result?.Warnings != null)
                    {
                        foreach (string w in workerOutcome.Result.Warnings)
                            warnings.Add(w);
                    }

                    (List<byte[]> layerChunks, P3dViewSourceLayer updatedLayer) = ExtractSingleLayerOutcome(
                        targetLayer,
                        workerOutcome.Payload,
                        workerOutcome.Result,
                        shadow.ShadowToOriginalPathMap);

                    if (isFederatedLayer && updatedLayer.ComponentCount <= 0 && updatedLayer.TriangleCount <= 0)
                    {
                        layerChunks.Clear();
                        updatedLayer.ChunkCount = 0;
                        warnings.Add($"'{layerDisplay}' has 0 visible 3D components (layer retained for future Refresh).");
                    }

                    replacements[updatedLayer.LayerKey] = (layerChunks, updatedLayer);

                    int done = Interlocked.Increment(ref completedCount);
                    progress?.Report((done, total, $"Refreshed {done}/{total} ({layerDisplay})"));
                }
                finally
                {
                    semaphore.Release();
                }
            }, ct));
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        if (!errors.IsEmpty)
        {
            return new BackgroundRefreshRunResult
            {
                Ok = false,
                PlanKind = plan.Kind,
                AcadVersionUsed = install.AcadVersion,
                ElapsedMs = sw.ElapsedMilliseconds,
                Message = string.Join(" | ", errors),
                Warnings = warnings.ToList()
            };
        }

        var replacementDict = new Dictionary<string, (List<byte[]> Chunks, P3dViewSourceLayer Layer)>(
            replacements,
            StringComparer.OrdinalIgnoreCase);

        int refreshedComps = replacementDict.Values.Sum(v => v.Layer.ComponentCount);
        long refreshedTris = replacementDict.Values.Sum(v => v.Layer.TriangleCount);

        return new BackgroundRefreshRunResult
        {
            Ok = true,
            PlanKind = plan.Kind,
            AcadVersionUsed = install.AcadVersion,
            ElapsedMs = sw.ElapsedMilliseconds,
            IsFullLayerSet = false,
            LayerReplacements = replacementDict,
            WorldOriginCad = request.FixedWorldOriginCad is { Length: 3 }
                ? (double[])request.FixedWorldOriginCad.Clone()
                : null,
            TotalComponents = refreshedComps,
            TotalTriangles = refreshedTris,
            Warnings = warnings.ToList(),
            Message = $"Refreshed {replacementDict.Count}/{total} modified DWG{(total == 1 ? "" : "s")} in {sw.Elapsed.TotalSeconds:F1}s."
        };
    }

    private sealed record FederatedRefreshOutcome(
        bool Ok,
        string ErrorMessage,
        P3dViewSourceLayer? Layer,
        List<byte[]>? Chunks,
        List<string>? Warnings)
    {
        public static FederatedRefreshOutcome Succeeded(
            P3dViewSourceLayer layer,
            List<byte[]> chunks,
            List<string> warnings)
            => new(true, string.Empty, layer, chunks, warnings);

        public static FederatedRefreshOutcome Failed(string displayName, string error)
            => new(false, $"{displayName}: {error}", null, null, null);
    }

    private static async Task<BackgroundRefreshRunResult> RunFullLayeredAsync(
        BackgroundRefreshRequest request,
        AcCoreConsoleInstallation install,
        string shadowJobDir,
        IProgress<(int Completed, int Total, string Status)>? progress,
        Stopwatch sw,
        CancellationToken ct)
    {
        IncrementalRefreshPlan plan = request.Plan;
        string? masterPath = !string.IsNullOrWhiteSpace(plan.MasterDwgPath)
            ? plan.MasterDwgPath
            : request.SourceLink?.MasterDwg?.Path;

        if (string.IsNullOrWhiteSpace(masterPath) || !File.Exists(masterPath))
        {
            return new BackgroundRefreshRunResult
            {
                Ok = false,
                PlanKind = plan.Kind,
                AcadVersionUsed = install.AcadVersion,
                ElapsedMs = sw.ElapsedMilliseconds,
                Message = string.IsNullOrWhiteSpace(masterPath)
                    ? "No linked master DWG path is recorded for this model."
                    : $"Master DWG file is not accessible: {masterPath}"
            };
        }

        // Preserve original order of any existing federated ("DWG:...") layers and partition
        // them into modified-on-disk (refreshed in parallel with Master.dwg) vs unchanged/offline (reused bit-for-bit).
        var existingFederatedLayers = new List<P3dViewSourceLayer>();
        if (request.ExistingLayers != null)
        {
            foreach (var layer in request.ExistingLayers)
            {
                if (layer != null && IncrementalRefreshPlanner.IsFederatedLayer(layer))
                    existingFederatedLayers.Add(layer);
            }
        }

        var modifiedLayerKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var modifiedNormPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (plan.ModifiedLayers != null)
        {
            foreach (var mod in plan.ModifiedLayers)
            {
                if (mod == null) continue;
                if (!string.IsNullOrWhiteSpace(mod.LayerKey))
                    modifiedLayerKeys.Add(mod.LayerKey.Trim());
                if (!string.IsNullOrWhiteSpace(mod.SourceDwgPath))
                    modifiedNormPaths.Add(DwgLinkTracker.NormalizePathKey(mod.SourceDwgPath));
            }
        }

        var modifiedFederatedLayers = new List<P3dViewSourceLayer>();
        foreach (var fedLayer in existingFederatedLayers)
        {
            bool isMarkedModified =
                (!string.IsNullOrWhiteSpace(fedLayer.LayerKey) && modifiedLayerKeys.Contains(fedLayer.LayerKey.Trim())) ||
                (!string.IsNullOrWhiteSpace(fedLayer.SourceDwgPath) && modifiedNormPaths.Contains(DwgLinkTracker.NormalizePathKey(fedLayer.SourceDwgPath)));

            if (isMarkedModified &&
                !string.IsNullOrWhiteSpace(fedLayer.SourceDwgPath) &&
                File.Exists(fedLayer.SourceDwgPath))
            {
                modifiedFederatedLayers.Add(fedLayer);
            }
        }

        List<P3dViewSourceLayer> reusableNonFedLayers = plan.Kind == IncrementalRefreshPlanKind.FullWithLayerReuse &&
                                                        plan.ReusableLayers is { Count: > 0 }
            ? plan.ReusableLayers
                .Where(l => l != null && !IncrementalRefreshPlanner.IsFederatedLayer(l))
                .Select(l => l.Clone())
                .ToList()
            : new List<P3dViewSourceLayer>();

        string masterDisplay = Path.GetFileName(masterPath);
        int totalWorkItems = 1 + modifiedFederatedLayers.Count;
        int maxWorkers = Math.Min(totalWorkItems, Math.Clamp(request.MaxParallelWorkers, 1, 3));
        int completedCount = 0;

        string statusMsg;
        if (plan.Kind == IncrementalRefreshPlanKind.FullUpgrade)
        {
            statusMsg = modifiedFederatedLayers.Count > 0
                ? $"Upgrading {masterDisplay} + refreshing {modifiedFederatedLayers.Count} modified DWG{(modifiedFederatedLayers.Count == 1 ? "" : "s")} in background — AutoCAD unaffected..."
                : $"Upgrading {masterDisplay} to multi-layer incremental format in background — AutoCAD unaffected...";
        }
        else if (modifiedFederatedLayers.Count > 0)
        {
            statusMsg = $"Refreshing {masterDisplay} + {modifiedFederatedLayers.Count} modified DWG{(modifiedFederatedLayers.Count == 1 ? "" : "s")} in background — AutoCAD unaffected...";
        }
        else
        {
            statusMsg = $"Refreshing {masterDisplay} (reusing {reusableNonFedLayers.Count} unchanged XREF{(reusableNonFedLayers.Count == 1 ? "" : "s")}) in background — AutoCAD unaffected...";
        }
        progress?.Report((0, totalWorkItems, statusMsg));

        // Collect ONLY required referenced XREFs for Master.dwg (never Project.xml, never unrelated project DWGs)
        var masterCompanionDwgs = new List<string>();
        if (request.ExistingLayers != null)
        {
            foreach (var layer in request.ExistingLayers)
            {
                if (layer == null) continue;
                if (!string.IsNullOrWhiteSpace(layer.SourceDwgPath))
                    masterCompanionDwgs.Add(layer.SourceDwgPath);
                if (layer.ChildXrefs != null)
                {
                    foreach (var child in layer.ChildXrefs)
                    {
                        if (child != null && !string.IsNullOrWhiteSpace(child.Path))
                            masterCompanionDwgs.Add(child.Path);
                    }
                }
            }
        }
        if (request.SourceLink?.Xrefs != null)
        {
            foreach (var xref in request.SourceLink.Xrefs)
            {
                if (xref != null && !string.IsNullOrWhiteSpace(xref.Path))
                    masterCompanionDwgs.Add(xref.Path);
            }
        }

        // Shared read-only SQLite Piping.dcf snapshot cache across Master.dwg (w0) and modified federated DWGs (w1..wk)
        var dcfCache = new Dictionary<string, string?>(GetPathComparer());
        var dcfCacheLock = new object();
        DwgExportProfileSnapshot? effectiveProfile = request.ExportProfile ?? request.SourceLink?.ExportProfile;

        WorkerExecutionOutcome? masterOutcome = null;
        Dictionary<string, string>? masterShadowToOrigMap = null;
        var fedOutcomes = new FederatedRefreshOutcome?[modifiedFederatedLayers.Count];

        using var semaphore = new SemaphoreSlim(maxWorkers, maxWorkers);
        var allTasks = new List<Task>(totalWorkItems);

        // Worker w0: Master.dwg (ModeFullLayered)
        allTasks.Add(Task.Run(async () =>
        {
            await semaphore.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ct.ThrowIfCancellationRequested();

                (string? shadowDcfPath, string? origDcfPath) = GetOrSnapshotPipingDcf(
                    masterPath,
                    shadowJobDir,
                    dcfCache,
                    dcfCacheLock);

                string masterModelDir = Path.Combine(shadowJobDir, "model", "w0");
                ShadowWorkspaceInfo shadow = CreateShadowWorkspaceInModelDir(
                    shadowJobDir,
                    masterModelDir,
                    masterPath,
                    masterCompanionDwgs,
                    shadowDcfPath,
                    origDcfPath);
                masterShadowToOrigMap = shadow.ShadowToOriginalPathMap;

                string workerRunDir = Path.Combine(shadowJobDir, "w0");
                Directory.CreateDirectory(workerRunDir);
                string outputStagingPath = Path.Combine(workerRunDir, "stage.p3dstage");
                string resultJsonPath = Path.Combine(workerRunDir, "result.json");

                var jobSpec = new HeadlessRefreshJobSpec
                {
                    Mode = HeadlessRefreshJobSpec.ModeFullLayered,
                    ShadowDwgPath = shadow.PrimaryShadowDwgPath,
                    OriginalDwgPath = shadow.PrimaryOriginalDwgPath,
                    ShadowPipingDcfPath = shadow.ShadowPipingDcfPath,
                    LayerKey = IncrementalRefreshPlanner.HostLayerKey,
                    SourceName = Path.GetFileNameWithoutExtension(masterPath),
                    IsHost = true,
                    FixedWorldOriginCad = request.FixedWorldOriginCad is { Length: 3 }
                        ? (double[])request.FixedWorldOriginCad.Clone()
                        : null,
                    ExportProfile = effectiveProfile,
                    ReusableLayers = reusableNonFedLayers.Count > 0 ? reusableNonFedLayers : null,
                    OutputStagingPath = outputStagingPath,
                    ResultJsonPath = resultJsonPath,
                    ShadowToOriginalPathMap = shadow.ShadowToOriginalPathMap
                };

                masterOutcome = await ExecuteWorkerAsync(
                    install,
                    shadowJobDir,
                    workerRunDir,
                    jobSpec,
                    request.WorkerTimeout,
                    ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                masterOutcome = new WorkerExecutionOutcome(false, ex.Message, null, null);
            }
            finally
            {
                if (!ct.IsCancellationRequested)
                {
                    int done = Interlocked.Increment(ref completedCount);
                    progress?.Report((done, totalWorkItems, $"Refreshed {done}/{totalWorkItems} ({masterDisplay})"));
                }
                semaphore.Release();
            }
        }, ct));

        // Workers w1..wk: Modified federated DWGs (ModeSingleLayer) in parallel with w0
        for (int i = 0; i < modifiedFederatedLayers.Count; i++)
        {
            int slotIdx = i;
            int workerIndex = i + 1;
            P3dViewSourceLayer fedLayer = modifiedFederatedLayers[i];

            allTasks.Add(Task.Run(async () =>
            {
                await semaphore.WaitAsync(ct).ConfigureAwait(false);
                string fedDisplay = GetDisplayDwgName(fedLayer);
                try
                {
                    ct.ThrowIfCancellationRequested();

                    if (!IsAllowedShadowDwgPath(fedLayer.SourceDwgPath))
                    {
                        fedOutcomes[slotIdx] = FederatedRefreshOutcome.Failed(fedDisplay, $"Refused non-DWG path: {fedLayer.SourceDwgPath}");
                        return;
                    }

                    (string? shadowDcfPath, string? origDcfPath) = GetOrSnapshotPipingDcf(
                        fedLayer.SourceDwgPath,
                        shadowJobDir,
                        dcfCache,
                        dcfCacheLock);

                    bool fedIncludeXrefs = ShouldFederatedLayerIncludeXrefs(fedLayer, request.SourceLink, effectiveProfile);
                    List<string>? extraDwgs = null;
                    List<string>? excludedXrefPaths = null;

                    if (fedIncludeXrefs)
                    {
                        extraDwgs = fedLayer.ChildXrefs?
                            .Where(c => c != null && !string.IsNullOrWhiteSpace(c.Path))
                            .Select(c => c.Path)
                            .ToList();

                        excludedXrefPaths = BuildExcludedXrefPathsForLayer(
                            fedLayer.SourceDwgPath,
                            request.ExistingLayers,
                            plan.ReusableLayers,
                            plan.ModifiedLayers,
                            masterPath);

                        List<string> companions = DiscoverCompanionDwgPaths([fedLayer.SourceDwgPath], MaxCompanionShadowDwgs);
                        if (companions.Count > 1)
                        {
                            extraDwgs ??= new List<string>(companions.Count);
                            extraDwgs.AddRange(companions);
                        }
                    }

                    string workerModelSubDir = Path.Combine(shadowJobDir, "model", $"w{workerIndex}");
                    ShadowWorkspaceInfo fedShadow = CreateShadowWorkspaceInModelDir(
                        shadowJobDir,
                        workerModelSubDir,
                        fedLayer.SourceDwgPath,
                        additionalDwgPaths: extraDwgs,
                        shadowDcfPath,
                        origDcfPath);

                    string workerRunDir = Path.Combine(shadowJobDir, $"w{workerIndex}");
                    Directory.CreateDirectory(workerRunDir);
                    string outputStagingPath = Path.Combine(workerRunDir, "stage.p3dstage");
                    string resultJsonPath = Path.Combine(workerRunDir, "result.json");

                    DwgExportProfileSnapshot workerProfile = effectiveProfile != null
                        ? effectiveProfile.Clone()
                        : new DwgExportProfileSnapshot();
                    workerProfile.IncludeXrefs = fedIncludeXrefs;
                    workerProfile.SelectedXrefNames = null;
                    if (!string.IsNullOrWhiteSpace(fedLayer.SourceName))
                        workerProfile.ModelTitle = fedLayer.SourceName;

                    string resolvedSourceName = !string.IsNullOrWhiteSpace(fedLayer.SourceName)
                        ? fedLayer.SourceName
                        : Path.GetFileNameWithoutExtension(fedLayer.SourceDwgPath);

                    var fedJobSpec = new HeadlessRefreshJobSpec
                    {
                        Mode = HeadlessRefreshJobSpec.ModeSingleLayer,
                        ShadowDwgPath = fedShadow.PrimaryShadowDwgPath,
                        OriginalDwgPath = fedShadow.PrimaryOriginalDwgPath,
                        ShadowPipingDcfPath = fedShadow.ShadowPipingDcfPath,
                        LayerKey = fedLayer.LayerKey,
                        SourceName = resolvedSourceName,
                        IsHost = false,
                        XrefTransform4x4 = fedLayer.XrefTransform4x4 is { Length: 16 }
                            ? (double[])fedLayer.XrefTransform4x4.Clone()
                            : null,
                        FixedWorldOriginCad = null,
                        ExportProfile = workerProfile,
                        ExcludedXrefPaths = excludedXrefPaths,
                        OutputStagingPath = outputStagingPath,
                        ResultJsonPath = resultJsonPath,
                        ShadowToOriginalPathMap = fedShadow.ShadowToOriginalPathMap
                    };

                    WorkerExecutionOutcome outcome = await ExecuteWorkerAsync(
                        install,
                        shadowJobDir,
                        workerRunDir,
                        fedJobSpec,
                        request.WorkerTimeout,
                        ct).ConfigureAwait(false);

                    if (!outcome.Ok || outcome.Payload == null)
                    {
                        fedOutcomes[slotIdx] = FederatedRefreshOutcome.Failed(fedDisplay, outcome.ErrorMessage);
                        return;
                    }

                    var slotWarnings = new List<string>();
                    if (outcome.Result?.Warnings != null)
                        slotWarnings.AddRange(outcome.Result.Warnings);

                    (List<byte[]> layerChunks, P3dViewSourceLayer updatedLayer) = ExtractSingleLayerOutcome(
                        fedLayer,
                        outcome.Payload,
                        outcome.Result,
                        fedShadow.ShadowToOriginalPathMap);

                    // Keep 0-component DWGs as ChunkCount=0 layers cleanly (same as ExtractDwgBatchAsync)
                    if (updatedLayer.ComponentCount <= 0 && updatedLayer.TriangleCount <= 0)
                    {
                        layerChunks.Clear();
                        updatedLayer.ChunkCount = 0;
                        slotWarnings.Add($"'{fedDisplay}' has 0 visible 3D components (layer retained for future Refresh).");
                    }

                    fedOutcomes[slotIdx] = FederatedRefreshOutcome.Succeeded(updatedLayer, layerChunks, slotWarnings);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    fedOutcomes[slotIdx] = FederatedRefreshOutcome.Failed(fedDisplay, ex.Message);
                }
                finally
                {
                    if (!ct.IsCancellationRequested)
                    {
                        int done = Interlocked.Increment(ref completedCount);
                        progress?.Report((done, totalWorkItems, $"Refreshed {done}/{totalWorkItems} ({fedDisplay})"));
                    }
                    semaphore.Release();
                }
            }, ct));
        }

        await Task.WhenAll(allTasks).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        // Fail cleanly if Master.dwg or any modified federated DWG worker failed (never silently drop a layer)
        var failureMessages = new List<string>();
        var allWarnings = new List<string>();

        if (masterOutcome == null || !masterOutcome.Ok || masterOutcome.Payload == null)
        {
            failureMessages.Add($"{masterDisplay}: {masterOutcome?.ErrorMessage ?? "Unknown master DWG refresh failure."}");
        }
        else if (masterOutcome.Result?.Warnings != null)
        {
            allWarnings.AddRange(masterOutcome.Result.Warnings);
        }

        for (int i = 0; i < modifiedFederatedLayers.Count; i++)
        {
            FederatedRefreshOutcome? fedOutcome = fedOutcomes[i];
            if (fedOutcome == null || !fedOutcome.Ok || fedOutcome.Layer == null)
            {
                string err = fedOutcome?.ErrorMessage ?? $"{GetDisplayDwgName(modifiedFederatedLayers[i])}: Unknown refresh failure.";
                failureMessages.Add(err);
            }
            else if (fedOutcome.Warnings is { Count: > 0 })
            {
                allWarnings.AddRange(fedOutcome.Warnings);
            }
        }

        if (failureMessages.Count > 0)
        {
            return new BackgroundRefreshRunResult
            {
                Ok = false,
                PlanKind = plan.Kind,
                AcadVersionUsed = install.AcadVersion,
                ElapsedMs = sw.ElapsedMilliseconds,
                Warnings = allWarnings,
                Message = string.Join(" | ", failureMessages)
            };
        }

        DwgStagingPayload staging = masterOutcome!.Payload!;
        HeadlessRefreshJobResult? jobResult = masterOutcome.Result;
        Dictionary<string, string> masterMap = masterShadowToOrigMap ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // Hydrate ordered layers from Master.dwg staging (handling both Layers and SourceLayers+Chunks forms)
        List<LayeredStagingEntry> masterOrderedLayers = BuildOrderedLayersFromStaging(staging, jobResult, masterMap);
        SanitizeSourceLinkPaths(staging.SourceLink, masterMap);
        SanitizeSourceLinkPaths(jobResult?.SourceLink, masterMap);

        // Track every LayerKey and normalized DWG path (including ChildXrefs) already emitted by Master.dwg
        // so if Master.dwg newly XREF-attached a previously appended federated DWG, it is never duplicated.
        var emittedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var emittedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in masterOrderedLayers)
        {
            if (entry?.Layer == null) continue;
            if (!string.IsNullOrWhiteSpace(entry.Layer.LayerKey))
                emittedKeys.Add(entry.Layer.LayerKey.Trim());
            if (!string.IsNullOrWhiteSpace(entry.Layer.SourceDwgPath))
                emittedPaths.Add(DwgLinkTracker.NormalizePathKey(entry.Layer.SourceDwgPath));
            if (entry.Layer.ChildXrefs is { Count: > 0 })
            {
                foreach (var child in entry.Layer.ChildXrefs)
                {
                    if (child != null && !string.IsNullOrWhiteSpace(child.Path))
                        emittedPaths.Add(DwgLinkTracker.NormalizePathKey(child.Path));
                }
            }
        }

        var refreshedFedByKey = new Dictionary<string, (P3dViewSourceLayer Layer, List<byte[]> Chunks)>(
            StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < modifiedFederatedLayers.Count; i++)
        {
            FederatedRefreshOutcome outcome = fedOutcomes[i]!;
            refreshedFedByKey[modifiedFederatedLayers[i].LayerKey.Trim()] = (outcome.Layer!, outcome.Chunks ?? new List<byte[]>());
        }

        // Merge masterOrderedLayers + existing federated layers in their original order
        var orderedLayers = new List<LayeredStagingEntry>(masterOrderedLayers.Count + existingFederatedLayers.Count);
        orderedLayers.AddRange(masterOrderedLayers);

        int refreshedFedCount = 0;
        int preservedFedCount = 0;

        foreach (var fedLayer in existingFederatedLayers)
        {
            string fedKey = fedLayer.LayerKey?.Trim() ?? string.Empty;
            string fedNormPath = !string.IsNullOrWhiteSpace(fedLayer.SourceDwgPath)
                ? DwgLinkTracker.NormalizePathKey(fedLayer.SourceDwgPath)
                : string.Empty;

            if ((!string.IsNullOrEmpty(fedKey) && emittedKeys.Contains(fedKey)) ||
                (!string.IsNullOrEmpty(fedNormPath) && emittedPaths.Contains(fedNormPath)))
            {
                continue;
            }

            if (!string.IsNullOrEmpty(fedKey) && refreshedFedByKey.TryGetValue(fedKey, out var refreshed))
            {
                orderedLayers.Add(new LayeredStagingEntry
                {
                    Layer = refreshed.Layer.Clone(),
                    Reused = false,
                    Chunks = refreshed.Chunks
                });
                refreshedFedCount++;
            }
            else
            {
                orderedLayers.Add(new LayeredStagingEntry
                {
                    Layer = fedLayer.Clone(),
                    Reused = true,
                    Chunks = new List<byte[]>()
                });
                preservedFedCount++;
            }

            if (!string.IsNullOrEmpty(fedKey))
                emittedKeys.Add(fedKey);
            if (!string.IsNullOrEmpty(fedNormPath))
                emittedPaths.Add(fedNormPath);
        }

        var layerReplacements = new Dictionary<string, (List<byte[]> Chunks, P3dViewSourceLayer Layer)>(
            StringComparer.OrdinalIgnoreCase);
        var combinedSourceLayers = new List<P3dViewSourceLayer>(orderedLayers.Count);
        bool anyReused = false;
        int totalComponents = 0;
        long totalTriangles = 0;

        foreach (var entry in orderedLayers)
        {
            if (entry?.Layer == null) continue;
            combinedSourceLayers.Add(entry.Layer);
            totalComponents += entry.Layer.ComponentCount;
            totalTriangles += entry.Layer.TriangleCount;

            if (entry.Reused)
            {
                anyReused = true;
                continue;
            }
            layerReplacements[entry.Layer.LayerKey] = (entry.Chunks, entry.Layer);
        }

        int masterFallbackComps = jobResult?.TotalComponents > 0 ? jobResult.TotalComponents : staging.TotalComponents;
        long masterFallbackTris = jobResult?.TotalTriangles > 0 ? jobResult.TotalTriangles : staging.TotalTriangles;
        if (totalComponents == 0 && masterFallbackComps > 0)
            totalComponents = masterFallbackComps;
        if (totalTriangles == 0 && masterFallbackTris > 0)
            totalTriangles = masterFallbackTris;

        List<byte[]>? fullUpgradeChunks = null;
        List<P3dViewSourceLayer>? fullUpgradeLayers = null;
        if (!anyReused)
        {
            fullUpgradeChunks = new List<byte[]>();
            fullUpgradeLayers = new List<P3dViewSourceLayer>(orderedLayers.Count);
            foreach (var entry in orderedLayers)
            {
                P3dViewSourceLayer clone = entry.Layer.Clone();
                clone.FirstChunkIndex = fullUpgradeChunks.Count;
                clone.ChunkCount = entry.Chunks.Count;
                fullUpgradeChunks.AddRange(entry.Chunks);
                fullUpgradeLayers.Add(clone);
            }
        }

        DwgSourceLinkMetadata? masterLink = jobResult?.SourceLink ?? staging.SourceLink;
        DwgSourceLinkMetadata? linkBase = masterLink ?? request.SourceLink;
        if (linkBase != null && linkBase.ExportProfile == null && effectiveProfile != null)
        {
            linkBase = new DwgSourceLinkMetadata
            {
                MasterDwg = linkBase.MasterDwg,
                Xrefs = linkBase.Xrefs,
                ExportProfile = effectiveProfile.Clone(),
                LastExportUtc = linkBase.LastExportUtc,
                IsFederated = linkBase.IsFederated
            };
        }
        else if (linkBase == null && effectiveProfile != null)
        {
            linkBase = new DwgSourceLinkMetadata
            {
                ExportProfile = effectiveProfile.Clone()
            };
        }

        DwgSourceLinkMetadata? updatedSourceLink = P3dViewContainer.BuildSourceLinkFromLayers(combinedSourceLayers, linkBase)
            ?? masterLink;

        string finalMessage;
        if (plan.Kind == IncrementalRefreshPlanKind.FullUpgrade)
        {
            finalMessage = $"Upgraded {masterDisplay} to multi-layer incremental format ({orderedLayers.Count} layer{(orderedLayers.Count == 1 ? "" : "s")}) in {sw.Elapsed.TotalSeconds:F1}s.";
        }
        else if (refreshedFedCount > 0 && preservedFedCount > 0)
        {
            finalMessage = $"Refreshed {masterDisplay} + {refreshedFedCount} modified DWG{(refreshedFedCount == 1 ? "" : "s")} (preserved {preservedFedCount} unchanged DWG{(preservedFedCount == 1 ? "" : "s")}, {orderedLayers.Count} layers total) in {sw.Elapsed.TotalSeconds:F1}s.";
        }
        else if (refreshedFedCount > 0)
        {
            finalMessage = $"Refreshed {masterDisplay} + {refreshedFedCount} modified DWG{(refreshedFedCount == 1 ? "" : "s")} ({orderedLayers.Count} layers total) in {sw.Elapsed.TotalSeconds:F1}s.";
        }
        else if (preservedFedCount > 0)
        {
            finalMessage = $"Refreshed {masterDisplay} (preserved {preservedFedCount} unchanged DWG{(preservedFedCount == 1 ? "" : "s")}, {orderedLayers.Count} layers total) in {sw.Elapsed.TotalSeconds:F1}s.";
        }
        else
        {
            finalMessage = $"Refreshed {masterDisplay} ({orderedLayers.Count} layer{(orderedLayers.Count == 1 ? "" : "s")}) in {sw.Elapsed.TotalSeconds:F1}s.";
        }

        progress?.Report((totalWorkItems, totalWorkItems, finalMessage));

        return new BackgroundRefreshRunResult
        {
            Ok = true,
            PlanKind = plan.Kind,
            AcadVersionUsed = install.AcadVersion,
            ElapsedMs = sw.ElapsedMilliseconds,
            IsFullLayerSet = true,
            LayerReplacements = layerReplacements,
            OrderedLayers = orderedLayers,
            FullUpgradeChunks = fullUpgradeChunks,
            FullUpgradeLayers = fullUpgradeLayers,
            ExportId = FirstNonEmpty(jobResult?.ExportId, staging.ExportId),
            ModelTitle = FirstNonEmpty(jobResult?.ModelTitle, staging.ModelTitle),
            Unit = FirstNonEmpty(jobResult?.Unit, staging.Unit),
            WorldOriginCad = jobResult?.WorldOriginCad is { Length: 3 }
                ? (double[])jobResult.WorldOriginCad.Clone()
                : (staging.WorldOriginCad is { Length: 3 } ? (double[])staging.WorldOriginCad.Clone() : null),
            UpdatedSourceLink = updatedSourceLink,
            TotalComponents = totalComponents,
            TotalTriangles = totalTriangles,
            Warnings = allWarnings,
            Message = finalMessage
        };
    }

    // -------------------------------------------------------------------------
    // Public Zero-Touch Shadow Copy, Path Guard & Cleanup Primitives
    // -------------------------------------------------------------------------

    /// <summary>
    /// Walks up 0..4 directories from <paramref name="dwgPath"/> looking for a SQLite Plant 3D Piping.dcf
    /// whose first 16 bytes start with "SQLite format 3" (skipping XML SQL Server pointers).
    /// Opens strictly with FileShare.ReadWrite | FileShare.Delete and never locks or modifies the file.
    /// </summary>
    public static string? FindProjectPipingDcf(string? dwgPath)
    {
        if (string.IsNullOrWhiteSpace(dwgPath))
            return null;

        try
        {
            string fullDwg = Path.GetFullPath(dwgPath);
            string? dir = Path.GetDirectoryName(fullDwg);

            for (int level = 0; level <= 4 && !string.IsNullOrWhiteSpace(dir); level++)
            {
                string candidate = Path.Combine(dir, "Piping.dcf");
                if (IsSqliteFile(candidate))
                    return candidate;

                dir = Path.GetDirectoryName(dir);
            }
        }
        catch
        {
            // Ignore directory walk failures
        }

        return null;
    }

    /// <summary>
    /// Creates an isolated read-only shadow workspace under %LOCALAPPDATA%\Plant3DtoHTML\shadow\&lt;jobGuid&gt;\
    /// containing ONLY the required .dwg file(s) (preserving relative subfolder structure, never copying Project.xml,
    /// marked FileAttributes.ReadOnly) plus optional SQLite Piping.dcf (+ -wal/-shm) under \dcf\.
    /// </summary>
    public static ShadowWorkspaceInfo CreateShadowWorkspace(
        string primaryDwgPath,
        IEnumerable<string>? additionalDwgPaths = null,
        string? shadowBaseRoot = null,
        bool includePipingDcf = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(primaryDwgPath);

        string baseRoot = string.IsNullOrWhiteSpace(shadowBaseRoot)
            ? GetShadowBaseDirectory()
            : Path.GetFullPath(shadowBaseRoot);
        string shadowJobDir = Path.Combine(baseRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(shadowJobDir);

        (string? shadowDcf, string? origDcf) = includePipingDcf
            ? SnapshotPipingDcfIfPresent(primaryDwgPath, shadowJobDir)
            : (null, null);

        string modelDir = Path.Combine(shadowJobDir, "model");
        return CreateShadowWorkspaceInModelDir(
            shadowJobDir,
            modelDir,
            primaryDwgPath,
            additionalDwgPaths,
            shadowDcf,
            origDcf);
    }

    /// <summary>
    /// Hard runtime zero-touch path guard executed immediately before Process.Start.
    /// Throws <see cref="InvalidOperationException"/> if ANY path passed to accoreconsole.exe
    /// (the /i DWG, /s script, ShadowPipingDcfPath, staging/result JSON paths, or WorkingDirectory)
    /// escapes <paramref name="shadowRoot"/> or equals the original live project file.
    /// </summary>
    public static void AssertPathsStrictlyInsideShadowRoot(
        string shadowRoot,
        string shadowDwgPath,
        string shadowScriptPath,
        string workingDirectory,
        string? shadowPipingDcfPath = null,
        string? originalDwgPath = null,
        string? outputStagingPath = null,
        string? resultJsonPath = null)
    {
        if (string.IsNullOrWhiteSpace(shadowRoot))
            throw new InvalidOperationException("Zero-touch safety guard violated: shadowRoot is empty.");

        string canonicalRoot = NormalizeDirWithTrailingSep(shadowRoot);

        AssertSinglePathInsideShadow(canonicalRoot, shadowDwgPath, "/i shadow DWG path", allowEqualToRoot: false);
        AssertSinglePathInsideShadow(canonicalRoot, shadowScriptPath, "/s shadow script path", allowEqualToRoot: false);
        AssertSinglePathInsideShadow(canonicalRoot, workingDirectory, "WorkingDirectory", allowEqualToRoot: true);

        if (!string.IsNullOrWhiteSpace(shadowPipingDcfPath))
            AssertSinglePathInsideShadow(canonicalRoot, shadowPipingDcfPath, "ShadowPipingDcfPath", allowEqualToRoot: false);

        if (!string.IsNullOrWhiteSpace(outputStagingPath))
            AssertSinglePathInsideShadow(canonicalRoot, outputStagingPath, "OutputStagingPath", allowEqualToRoot: false);

        if (!string.IsNullOrWhiteSpace(resultJsonPath))
            AssertSinglePathInsideShadow(canonicalRoot, resultJsonPath, "ResultJsonPath", allowEqualToRoot: false);

        if (!string.IsNullOrWhiteSpace(originalDwgPath))
        {
            string fullShadowDwg = Path.GetFullPath(shadowDwgPath);
            string fullOriginalDwg = Path.GetFullPath(originalDwgPath);
            if (string.Equals(fullShadowDwg, fullOriginalDwg, GetPathComparison()))
            {
                throw new InvalidOperationException(
                    $"Zero-touch safety guard violated: /i path '{fullShadowDwg}' points directly to the live project DWG.");
            }
        }
    }

    /// <summary>
    /// Builds the ASCII AutoCAD Core Console script invoking _P3D2HTMLHEADLESS with an automatic
    /// AutoLISP NETLOAD fallback if the command was not autoloaded from Plant3DtoHTML.bundle.
    /// </summary>
    public static string BuildHeadlessScript(string? pluginDllPath)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(pluginDllPath))
        {
            string escapedPath = Path.GetFullPath(pluginDllPath)
                .Replace('\\', '/')
                .Replace("\"", "\\\"", StringComparison.Ordinal);
            sb.Append($"(if (not (getcname \"_{HeadlessRefreshJobSpec.CommandName}\")) (command \"_.NETLOAD\" \"{escapedPath}\"))\r\n");
        }
        sb.Append($"_{HeadlessRefreshJobSpec.CommandName}\r\n");
        return sb.ToString();
    }

    /// <summary>
    /// Recursively clears FileAttributes.ReadOnly on all files/directories under <paramref name="shadowDir"/>
    /// and deletes the directory completely.
    /// </summary>
    public static void DeleteShadowDirectory(string? shadowDir)
    {
        if (string.IsNullOrWhiteSpace(shadowDir))
            return;

        string fullDir;
        try { fullDir = Path.GetFullPath(shadowDir); }
        catch { return; }

        if (!Directory.Exists(fullDir))
            return;

        const int maxAttempts = 5;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                ClearReadOnlyAttributesRecursive(fullDir);
                Directory.Delete(fullDir, recursive: true);
                return;
            }
            catch when (attempt < maxAttempts)
            {
                Thread.Sleep(attempt * 80);
            }
            catch
            {
                return;
            }
        }
    }

    // -------------------------------------------------------------------------
    // Internal Shadow & Worker Execution Helpers
    // -------------------------------------------------------------------------

    private static ShadowWorkspaceInfo CreateShadowWorkspaceInModelDir(
        string shadowJobDir,
        string shadowModelDir,
        string primaryDwgPath,
        IEnumerable<string>? additionalDwgPaths,
        string? shadowPipingDcfPath,
        string? originalPipingDcfPath)
    {
        string fullPrimary = Path.GetFullPath(primaryDwgPath);
        if (!IsAllowedShadowDwgPath(fullPrimary))
            throw new InvalidOperationException($"Refused to shadow non-DWG file: {fullPrimary}");
        if (!File.Exists(fullPrimary))
            throw new FileNotFoundException($"Source DWG file not found: {fullPrimary}", fullPrimary);

        Directory.CreateDirectory(shadowModelDir);

        var uniqueDwgs = new List<string> { fullPrimary };
        var seen = new HashSet<string>(GetPathComparer()) { fullPrimary };

        if (additionalDwgPaths != null)
        {
            foreach (string rawPath in additionalDwgPaths)
            {
                if (string.IsNullOrWhiteSpace(rawPath)) continue;
                string full;
                try { full = Path.GetFullPath(rawPath); }
                catch { continue; }

                if (!IsAllowedShadowDwgPath(full))
                    continue;
                if (!seen.Add(full))
                    continue;
                if (File.Exists(full))
                    uniqueDwgs.Add(full);
            }
        }

        string primaryRoot = Path.GetPathRoot(fullPrimary) ?? string.Empty;
        var sameRootDwgs = uniqueDwgs
            .Where(p => string.Equals(Path.GetPathRoot(p), primaryRoot, GetPathComparison()))
            .ToList();

        string? commonRootDir = sameRootDwgs.Count > 1
            ? ComputeCommonAncestorDirectory(sameRootDwgs)
            : Path.GetDirectoryName(fullPrimary);

        string shadowModelRootWithSep = NormalizeDirWithTrailingSep(shadowModelDir);
        var shadowToOrig = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? primaryShadowPath = null;
        int externalIndex = 0;

        foreach (string srcFull in uniqueDwgs)
        {
            string destPath;
            if (!string.IsNullOrWhiteSpace(commonRootDir) &&
                string.Equals(Path.GetPathRoot(srcFull), primaryRoot, GetPathComparison()))
            {
                string relPath = Path.GetRelativePath(commonRootDir, srcFull);
                if (Path.IsPathRooted(relPath) ||
                    relPath.StartsWith("..", StringComparison.Ordinal))
                {
                    destPath = Path.Combine(shadowModelDir, "_ext", $"{externalIndex++}_{Path.GetFileName(srcFull)}");
                }
                else
                {
                    destPath = Path.Combine(shadowModelDir, relPath);
                }
            }
            else
            {
                destPath = Path.Combine(shadowModelDir, "_ext", $"{externalIndex++}_{Path.GetFileName(srcFull)}");
            }

            string fullDest = Path.GetFullPath(destPath);
            if (!fullDest.StartsWith(shadowModelRootWithSep, GetPathComparison()))
                throw new InvalidOperationException($"Zero-touch safety guard violated: computed shadow destination '{fullDest}' escapes shadow model root.");

            CopyFileReadOnlyShared(srcFull, fullDest, markReadOnly: true);
            shadowToOrig[fullDest] = srcFull;

            if (string.Equals(srcFull, fullPrimary, GetPathComparison()))
                primaryShadowPath = fullDest;
        }

        if (string.IsNullOrWhiteSpace(primaryShadowPath))
            throw new InvalidOperationException("Failed to create primary shadow DWG copy.");

        return new ShadowWorkspaceInfo
        {
            ShadowRoot = Path.GetDirectoryName(Path.GetFullPath(shadowJobDir)) ?? shadowJobDir,
            ShadowJobDir = Path.GetFullPath(shadowJobDir),
            ShadowModelDir = Path.GetFullPath(shadowModelDir),
            PrimaryShadowDwgPath = primaryShadowPath,
            PrimaryOriginalDwgPath = fullPrimary,
            ShadowPipingDcfPath = shadowPipingDcfPath,
            OriginalPipingDcfPath = originalPipingDcfPath,
            ShadowToOriginalPathMap = shadowToOrig
        };
    }

    private static (string? ShadowDcfPath, string? OriginalDcfPath) SnapshotPipingDcfIfPresent(
        string? probeDwgPath,
        string shadowJobDir,
        string dcfSubFolderName = "dcf")
    {
        string? liveDcf = FindProjectPipingDcf(probeDwgPath);
        if (string.IsNullOrWhiteSpace(liveDcf))
            return (null, null);

        string dcfDir = Path.Combine(shadowJobDir, dcfSubFolderName);
        Directory.CreateDirectory(dcfDir);

        string shadowDcf = Path.Combine(dcfDir, "Piping.dcf");
        try
        {
            CopyFileReadOnlyShared(liveDcf, shadowDcf, markReadOnly: true);
        }
        catch
        {
            return (null, null);
        }

        // Copy SQLite WAL/SHM sidecars if present so uncommitted WAL pages are readable in the shadow snapshot
        CopyOptionalSqliteSidecar(liveDcf + "-wal", Path.Combine(dcfDir, "Piping.dcf-wal"));
        CopyOptionalSqliteSidecar(liveDcf + "-shm", Path.Combine(dcfDir, "Piping.dcf-shm"));

        return (shadowDcf, liveDcf);
    }

    private static (string? ShadowDcfPath, string? OriginalDcfPath) GetOrSnapshotPipingDcf(
        string? probeDwgPath,
        string shadowJobDir,
        Dictionary<string, string?> dcfCache,
        object dcfCacheLock)
    {
        string? liveDcf = FindProjectPipingDcf(probeDwgPath);
        if (string.IsNullOrWhiteSpace(liveDcf))
            return (null, null);

        string normalizedLiveDcf = DwgLinkTracker.NormalizePathKey(liveDcf);
        lock (dcfCacheLock)
        {
            if (dcfCache.TryGetValue(normalizedLiveDcf, out string? cachedShadow))
                return (cachedShadow, liveDcf);

            string subFolder = Path.Combine("dcf", $"p{dcfCache.Count}");
            (string? shadowDcf, _) = SnapshotPipingDcfIfPresent(probeDwgPath, shadowJobDir, subFolder);
            dcfCache[normalizedLiveDcf] = shadowDcf;
            return (shadowDcf, liveDcf);
        }
    }

    private static List<string> NormalizeDistinctDwgPaths(IReadOnlyList<string>? rawPaths)
    {
        var result = new List<string>();
        if (rawPaths == null)
            return result;

        var seen = new HashSet<string>(GetPathComparer());
        foreach (string raw in rawPaths)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            string full;
            try { full = Path.GetFullPath(raw.Trim()); }
            catch { continue; }

            if (seen.Add(full))
                result.Add(full);
        }

        return result;
    }

    private static List<string> DiscoverCompanionDwgPaths(
        IReadOnlyList<string> selectedPaths,
        int maxTotalDwgs)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(GetPathComparer());

        foreach (string path in selectedPaths)
        {
            if (string.IsNullOrWhiteSpace(path)) continue;
            string full;
            try { full = Path.GetFullPath(path); }
            catch { continue; }

            if (IsAllowedShadowDwgPath(full) && File.Exists(full) && seen.Add(full))
                result.Add(full);
        }

        if (result.Count >= maxTotalDwgs)
            return result;

        // Priority 1: immediate parent directories of selected DWGs
        // Priority 2: Plant 3D Models subfolder / project root containing Piping.dcf
        var rootQueue = new Queue<string>();
        var queuedRoots = new HashSet<string>(GetPathComparer());

        void EnqueueRoot(string? dir)
        {
            if (string.IsNullOrWhiteSpace(dir)) return;
            try
            {
                string fullDir = Path.GetFullPath(dir);
                if (Directory.Exists(fullDir) &&
                    (File.GetAttributes(fullDir) & FileAttributes.ReparsePoint) == 0 &&
                    queuedRoots.Add(fullDir))
                {
                    rootQueue.Enqueue(fullDir);
                }
            }
            catch
            {
                // Ignore inaccessible roots
            }
        }

        foreach (string dwg in result)
            EnqueueRoot(Path.GetDirectoryName(dwg));

        foreach (string dwg in result)
        {
            string? dcfPath = FindProjectPipingDcf(dwg);
            if (!string.IsNullOrWhiteSpace(dcfPath))
            {
                string? projectRoot = Path.GetDirectoryName(dcfPath);
                if (!string.IsNullOrWhiteSpace(projectRoot))
                {
                    EnqueueRoot(Path.Combine(projectRoot, "Plant 3D Models"));
                    EnqueueRoot(Path.Combine(projectRoot, "Plant_3D_Models"));
                    EnqueueRoot(projectRoot);
                }
            }
        }

        var visitedDirs = new HashSet<string>(GetPathComparer());
        while (rootQueue.Count > 0 && result.Count < maxTotalDwgs)
        {
            string startDir = rootQueue.Dequeue();
            var bfs = new Queue<string>();
            if (visitedDirs.Add(startDir))
                bfs.Enqueue(startDir);

            while (bfs.Count > 0 && result.Count < maxTotalDwgs)
            {
                string currentDir = bfs.Dequeue();

                try
                {
                    foreach (string file in Directory.EnumerateFiles(currentDir, "*.dwg", SearchOption.TopDirectoryOnly))
                    {
                        if (result.Count >= maxTotalDwgs)
                            break;

                        string fullFile;
                        try { fullFile = Path.GetFullPath(file); }
                        catch { continue; }

                        if (!IsAllowedShadowDwgPath(fullFile))
                            continue;

                        try
                        {
                            if ((File.GetAttributes(fullFile) & FileAttributes.ReparsePoint) != 0)
                                continue;
                        }
                        catch
                        {
                            continue;
                        }

                        if (seen.Add(fullFile))
                            result.Add(fullFile);
                    }
                }
                catch
                {
                    // Ignore inaccessible directory
                }

                if (result.Count >= maxTotalDwgs)
                    break;

                try
                {
                    foreach (string subDir in Directory.EnumerateDirectories(currentDir, "*", SearchOption.TopDirectoryOnly))
                    {
                        try
                        {
                            if ((File.GetAttributes(subDir) & FileAttributes.ReparsePoint) != 0)
                                continue;
                            string fullSub = Path.GetFullPath(subDir);
                            if (visitedDirs.Add(fullSub))
                                bfs.Enqueue(fullSub);
                        }
                        catch
                        {
                            // Ignore inaccessible subdir
                        }
                    }
                }
                catch
                {
                    // Ignore inaccessible directory
                }
            }
        }

        return result;
    }

    private static (Dictionary<string, string> ShadowToOrig, Dictionary<string, string> OrigToShadow)
        CreateSharedShadowModelDir(
            string shadowJobDir,
            string shadowModelDir,
            IReadOnlyList<string> dwgPaths,
            HashSet<string> requiredSelectedPaths,
            List<string> warnings)
    {
        Directory.CreateDirectory(shadowModelDir);
        string shadowModelRootWithSep = NormalizeDirWithTrailingSep(shadowModelDir);
        var shadowToOrig = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var origToShadow = new Dictionary<string, string>(GetPathComparer());

        if (dwgPaths.Count == 0)
            return (shadowToOrig, origToShadow);

        string primaryRoot = Path.GetPathRoot(dwgPaths[0]) ?? string.Empty;
        var groupedByRoot = new Dictionary<string, List<string>>(GetPathComparer());
        foreach (string src in dwgPaths)
        {
            if (!IsAllowedShadowDwgPath(src) || !File.Exists(src))
                continue;
            string root = Path.GetPathRoot(src) ?? string.Empty;
            if (!groupedByRoot.TryGetValue(root, out var list))
            {
                list = new List<string>();
                groupedByRoot[root] = list;
            }
            list.Add(src);
        }

        int extRootIdx = 0;
        int fallbackIdx = 0;

        foreach (var kv in groupedByRoot)
        {
            string rootKey = kv.Key;
            List<string> groupFiles = kv.Value;
            string groupBaseDir = string.Equals(rootKey, primaryRoot, GetPathComparison())
                ? shadowModelDir
                : Path.Combine(shadowModelDir, "_ext", $"r{extRootIdx++}");

            string? commonRootDir = groupFiles.Count > 1
                ? ComputeCommonAncestorDirectory(groupFiles)
                : Path.GetDirectoryName(groupFiles[0]);

            foreach (string srcFull in groupFiles)
            {
                string destPath;
                if (!string.IsNullOrWhiteSpace(commonRootDir))
                {
                    string relPath = Path.GetRelativePath(commonRootDir, srcFull);
                    if (Path.IsPathRooted(relPath) || relPath.StartsWith("..", StringComparison.Ordinal))
                        destPath = Path.Combine(groupBaseDir, $"f{fallbackIdx++}_{Path.GetFileName(srcFull)}");
                    else
                        destPath = Path.Combine(groupBaseDir, relPath);
                }
                else
                {
                    destPath = Path.Combine(groupBaseDir, $"f{fallbackIdx++}_{Path.GetFileName(srcFull)}");
                }

                string fullDest = Path.GetFullPath(destPath);
                if (!fullDest.StartsWith(shadowModelRootWithSep, GetPathComparison()))
                {
                    throw new InvalidOperationException(
                        $"Zero-touch safety guard violated: computed shadow destination '{fullDest}' escapes shadow model root.");
                }

                try
                {
                    CopyFileReadOnlyShared(srcFull, fullDest, markReadOnly: true);
                    shadowToOrig[fullDest] = srcFull;
                    origToShadow[srcFull] = fullDest;
                }
                catch (Exception ex) when (!requiredSelectedPaths.Contains(srcFull))
                {
                    warnings.Add($"Skipped unreadable companion XREF '{Path.GetFileName(srcFull)}': {ex.Message}");
                }
            }
        }

        _ = shadowJobDir;
        return (shadowToOrig, origToShadow);
    }

    private static bool ShouldFederatedLayerIncludeXrefs(
        P3dViewSourceLayer fedLayer,
        DwgSourceLinkMetadata? sourceLink,
        DwgExportProfileSnapshot? effectiveProfile)
    {
        if (fedLayer.ChildXrefs is { Count: > 0 })
            return true;

        bool isPureFederated = sourceLink?.IsFederated == true &&
                               (sourceLink.MasterDwg == null || string.IsNullOrWhiteSpace(sourceLink.MasterDwg.Path));
        return isPureFederated && (effectiveProfile?.IncludeXrefs ?? false);
    }

    private static List<string>? BuildExcludedXrefPathsForLayer(
        string targetSourceDwgPath,
        IReadOnlyList<P3dViewSourceLayer>? existingLayers,
        IReadOnlyList<P3dViewSourceLayer>? reusableLayers,
        IReadOnlyList<P3dViewSourceLayer>? modifiedLayers,
        string? masterDwgPath = null)
    {
        string selfNorm = DwgLinkTracker.NormalizePathKey(targetSourceDwgPath);
        var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(masterDwgPath))
        {
            string masterNorm = DwgLinkTracker.NormalizePathKey(masterDwgPath);
            if (!string.Equals(masterNorm, selfNorm, StringComparison.OrdinalIgnoreCase))
                excluded.Add(masterNorm);
        }

        void AddLayers(IReadOnlyList<P3dViewSourceLayer>? layers)
        {
            if (layers == null) return;
            foreach (var layer in layers)
            {
                if (layer == null)
                    continue;

                if (!string.IsNullOrWhiteSpace(layer.SourceDwgPath))
                {
                    string norm = DwgLinkTracker.NormalizePathKey(layer.SourceDwgPath);
                    if (string.Equals(norm, selfNorm, StringComparison.OrdinalIgnoreCase))
                        continue;
                    excluded.Add(norm);
                }

                // Exclude Master/Host attached XREFs (non-federated child XREFs) so federated layers never duplicate them
                if (!IncrementalRefreshPlanner.IsFederatedLayer(layer) && layer.ChildXrefs is { Count: > 0 })
                {
                    foreach (var child in layer.ChildXrefs)
                    {
                        if (child == null || string.IsNullOrWhiteSpace(child.Path))
                            continue;
                        string childNorm = DwgLinkTracker.NormalizePathKey(child.Path);
                        if (!string.Equals(childNorm, selfNorm, StringComparison.OrdinalIgnoreCase))
                            excluded.Add(childNorm);
                    }
                }
            }
        }

        AddLayers(existingLayers);
        AddLayers(reusableLayers);
        AddLayers(modifiedLayers);

        return excluded.Count > 0
            ? excluded.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList()
            : null;
    }

    private static double[]? ExtractFiniteOrigin(double[]? arr)
    {
        if (arr is not { Length: 3 })
            return null;
        if (!double.IsFinite(arr[0]) || !double.IsFinite(arr[1]) || !double.IsFinite(arr[2]))
            return null;
        return (double[])arr.Clone();
    }

    private static void CopyOptionalSqliteSidecar(string srcPath, string dstPath)
    {
        try
        {
            if (File.Exists(srcPath))
                CopyFileReadOnlyShared(srcPath, dstPath, markReadOnly: true);
        }
        catch
        {
            // Ignore transient sidecar removal if SQLite checkpointed mid-snapshot
        }
    }

    private static bool IsAllowedShadowDwgPath(string fullPath)
    {
        string fileName = Path.GetFileName(fullPath);
        if (string.Equals(fileName, "Project.xml", StringComparison.OrdinalIgnoreCase))
            return false;
        return string.Equals(Path.GetExtension(fileName), ".dwg", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSqliteFile(string path)
    {
        try
        {
            if (!File.Exists(path))
                return false;

            using var fs = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);

            if (fs.Length < 16)
                return false;

            Span<byte> header = stackalloc byte[16];
            fs.ReadExactly(header);
            return header[..SqliteHeaderPrefix.Length].SequenceEqual(SqliteHeaderPrefix);
        }
        catch
        {
            return false;
        }
    }

    private static void CopyFileReadOnlyShared(string sourcePath, string destinationPath, bool markReadOnly)
    {
        string? destDir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(destDir))
            Directory.CreateDirectory(destDir);

        using (var src = new FileStream(
            sourcePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 81_920,
            FileOptions.SequentialScan))
        using (var dst = new FileStream(
            destinationPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 81_920))
        {
            src.CopyTo(dst, 81_920);
            dst.Flush();
        }

        if (markReadOnly)
        {
            FileAttributes attrs = File.GetAttributes(destinationPath);
            File.SetAttributes(destinationPath, attrs | FileAttributes.ReadOnly);
        }
    }

    private static string? ComputeCommonAncestorDirectory(List<string> fullFilePaths)
    {
        if (fullFilePaths.Count == 0)
            return null;

        string? common = Path.GetDirectoryName(fullFilePaths[0]);
        if (string.IsNullOrWhiteSpace(common))
            return null;

        StringComparison cmp = GetPathComparison();
        for (int i = 1; i < fullFilePaths.Count; i++)
        {
            string? dir = Path.GetDirectoryName(fullFilePaths[i]);
            if (string.IsNullOrWhiteSpace(dir))
                return null;

            while (!string.IsNullOrWhiteSpace(common))
            {
                string commonWithSep = NormalizeDirWithTrailingSep(common);
                string dirWithSep = NormalizeDirWithTrailingSep(dir);
                if (dirWithSep.StartsWith(commonWithSep, cmp))
                    break;

                string? parent = Path.GetDirectoryName(common);
                if (string.IsNullOrWhiteSpace(parent) || string.Equals(parent, common, cmp))
                {
                    common = Path.GetPathRoot(fullFilePaths[0]);
                    break;
                }
                common = parent;
            }
        }

        return common;
    }

    private sealed record WorkerExecutionOutcome(
        bool Ok,
        string ErrorMessage,
        HeadlessRefreshJobResult? Result,
        DwgStagingPayload? Payload);

    private static async Task<WorkerExecutionOutcome> ExecuteWorkerAsync(
        AcCoreConsoleInstallation install,
        string shadowJobDir,
        string workerRunDir,
        HeadlessRefreshJobSpec jobSpec,
        TimeSpan timeout,
        CancellationToken ct)
    {
        string jobJsonPath = Path.Combine(workerRunDir, "job.json");
        string scriptPath = Path.Combine(workerRunDir, "run.scr");
        string workerTempDir = Path.Combine(workerRunDir, "tmp");
        Directory.CreateDirectory(workerTempDir);

        string jobJson = JsonSerializer.Serialize(jobSpec, DwgLinkProtocol.JsonOptions);
        await File.WriteAllTextAsync(
            jobJsonPath,
            jobJson,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            ct).ConfigureAwait(false);

        string scriptText = BuildHeadlessScript(install.PluginDllPath);
        await File.WriteAllTextAsync(
            scriptPath,
            scriptText,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            ct).ConfigureAwait(false);

        // Hard runtime path guard immediately before Process.Start — throws if ANY path escapes shadowJobDir!
        AssertPathsStrictlyInsideShadowRoot(
            shadowRoot: shadowJobDir,
            shadowDwgPath: jobSpec.ShadowDwgPath,
            shadowScriptPath: scriptPath,
            workingDirectory: workerRunDir,
            shadowPipingDcfPath: jobSpec.ShadowPipingDcfPath,
            originalDwgPath: jobSpec.OriginalDwgPath,
            outputStagingPath: jobSpec.OutputStagingPath,
            resultJsonPath: jobSpec.ResultJsonPath);

        string arguments = $"/i \"{jobSpec.ShadowDwgPath}\" /readonly /s \"{scriptPath}\" /product PLNT3D /l en-US";
        var psi = new ProcessStartInfo
        {
            FileName = install.AcCoreConsolePath,
            Arguments = arguments,
            WorkingDirectory = workerRunDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true
        };
        psi.Environment[HeadlessRefreshJobSpec.EnvVarName] = jobJsonPath;
        psi.Environment["TEMP"] = workerTempDir;
        psi.Environment["TMP"] = workerTempDir;

        using var proc = new Process { StartInfo = psi };
        if (!proc.Start())
            return new WorkerExecutionOutcome(false, "Failed to start accoreconsole.exe.", null, null);

        try
        {
            proc.PriorityClass = ProcessPriorityClass.BelowNormal;
        }
        catch
        {
            // Ignore if process already exited or OS disallowed priority adjustment
        }

        try
        {
            proc.StandardInput.Close();
        }
        catch
        {
            // Ignore
        }

        Task<string> stdoutTask = proc.StandardOutput.ReadToEndAsync(CancellationToken.None);
        Task<string> stderrTask = proc.StandardError.ReadToEndAsync(CancellationToken.None);

        using var timeoutCts = timeout > TimeSpan.Zero ? new CancellationTokenSource(timeout) : new CancellationTokenSource();
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

        using (linkedCts.Token.Register(() => TryKillProcessTree(proc)))
        {
            try
            {
                await proc.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                TryKillProcessTree(proc);
                if (ct.IsCancellationRequested)
                    throw;

                return new WorkerExecutionOutcome(
                    false,
                    $"Background accoreconsole.exe timed out after {timeout.TotalMinutes:0.#} minutes.",
                    null,
                    null);
            }
        }

        string stdout = await SafeAwaitStringAsync(stdoutTask).ConfigureAwait(false);
        string stderr = await SafeAwaitStringAsync(stderrTask).ConfigureAwait(false);

        if (!File.Exists(jobSpec.ResultJsonPath))
        {
            string diag = FormatProcessDiagnostics(proc.ExitCode, stdout, stderr);
            return new WorkerExecutionOutcome(
                false,
                $"Headless refresh did not produce a result file (exit code {proc.ExitCode}). {diag}",
                null,
                null);
        }

        HeadlessRefreshJobResult? jobResult;
        try
        {
            string resText = await File.ReadAllTextAsync(jobSpec.ResultJsonPath, Encoding.UTF8, ct).ConfigureAwait(false);
            jobResult = JsonSerializer.Deserialize<HeadlessRefreshJobResult>(resText, DwgLinkProtocol.JsonOptions);
        }
        catch (Exception ex)
        {
            return new WorkerExecutionOutcome(false, $"Failed to parse headless refresh result JSON: {ex.Message}", null, null);
        }

        if (jobResult == null)
            return new WorkerExecutionOutcome(false, "Headless refresh produced an empty result JSON.", null, null);

        if (!jobResult.Ok)
        {
            string msg = string.IsNullOrWhiteSpace(jobResult.Message)
                ? $"Headless refresh reported failure (exit code {proc.ExitCode})."
                : jobResult.Message;
            return new WorkerExecutionOutcome(false, msg, jobResult, null);
        }

        string stagingPath = !string.IsNullOrWhiteSpace(jobResult.OutputStagingPath)
            ? jobResult.OutputStagingPath
            : jobSpec.OutputStagingPath;

        if (!File.Exists(stagingPath))
            return new WorkerExecutionOutcome(false, $"Headless refresh staging file was not created: {stagingPath}", jobResult, null);

        DwgStagingPayload payload = DwgStagingPayload.ReadFromFile(stagingPath);
        return new WorkerExecutionOutcome(true, string.Empty, jobResult, payload);
    }

    private static (List<byte[]> Chunks, P3dViewSourceLayer Layer) ExtractSingleLayerOutcome(
        P3dViewSourceLayer requestedLayer,
        DwgStagingPayload staging,
        HeadlessRefreshJobResult? jobResult,
        Dictionary<string, string> shadowToOriginalMap)
    {
        List<byte[]> chunks;
        P3dViewSourceLayer layer;

        if (staging.Layers is { Count: > 0 })
        {
            LayeredStagingEntry entry = staging.Layers.FirstOrDefault(l =>
                    string.Equals(l.Layer?.LayerKey, requestedLayer.LayerKey, StringComparison.OrdinalIgnoreCase))
                ?? staging.Layers[0];
            chunks = entry.Chunks is { Count: > 0 } ? new List<byte[]>(entry.Chunks) : new List<byte[]>();
            layer = (entry.Layer ?? new P3dViewSourceLayer()).Clone();
        }
        else
        {
            chunks = staging.Chunks != null ? new List<byte[]>(staging.Chunks) : new List<byte[]>();
            P3dViewSourceLayer? metaLayer = staging.SourceLayers?.FirstOrDefault()
                ?? jobResult?.SourceLayers?.FirstOrDefault();
            layer = metaLayer != null ? metaLayer.Clone() : requestedLayer.Clone();
            layer.ComponentCount = metaLayer?.ComponentCount ?? staging.TotalComponents;
            layer.TriangleCount = metaLayer?.TriangleCount ?? staging.TotalTriangles;
        }

        if (string.IsNullOrWhiteSpace(layer.LayerKey))
            layer.LayerKey = requestedLayer.LayerKey;
        if (string.IsNullOrWhiteSpace(layer.SourceName))
            layer.SourceName = requestedLayer.SourceName;

        layer.IsHost = requestedLayer.IsHost;
        layer.SourceDwgPath = ResolveOriginalPath(layer.SourceDwgPath, shadowToOriginalMap, requestedLayer.SourceDwgPath);

        if (layer.XrefTransform4x4 is not { Length: 16 } && requestedLayer.XrefTransform4x4 is { Length: 16 })
            layer.XrefTransform4x4 = (double[])requestedLayer.XrefTransform4x4.Clone();

        // Refresh passive OS stamp from live DWG if plugin did not fill it
        if (layer.LastWriteUtc == default && !string.IsNullOrWhiteSpace(layer.SourceDwgPath))
        {
            DwgFileStamp fresh = DwgLinkTracker.CaptureFileStamp(layer.SourceDwgPath, layer.SourceName, isXref: !layer.IsHost);
            layer.LastWriteUtc = fresh.LastWriteUtc;
            layer.FileSizeBytes = fresh.FileSizeBytes;
        }

        SanitizeChildXrefPaths(layer.ChildXrefs, shadowToOriginalMap);
        layer.FirstChunkIndex = 0;
        layer.ChunkCount = chunks.Count;
        return (chunks, layer);
    }

    private static List<LayeredStagingEntry> BuildOrderedLayersFromStaging(
        DwgStagingPayload staging,
        HeadlessRefreshJobResult? jobResult,
        Dictionary<string, string> shadowToOriginalMap)
    {
        var result = new List<LayeredStagingEntry>();

        if (staging.Layers is { Count: > 0 })
        {
            foreach (var entry in staging.Layers)
            {
                if (entry == null) continue;
                P3dViewSourceLayer layer = (entry.Layer ?? new P3dViewSourceLayer()).Clone();
                layer.SourceDwgPath = ResolveOriginalPath(layer.SourceDwgPath, shadowToOriginalMap, layer.SourceDwgPath);
                SanitizeChildXrefPaths(layer.ChildXrefs, shadowToOriginalMap);

                result.Add(new LayeredStagingEntry
                {
                    Layer = layer,
                    Reused = entry.Reused,
                    Chunks = entry.Reused ? new List<byte[]>() : new List<byte[]>(entry.Chunks)
                });
            }
            return result;
        }

        List<P3dViewSourceLayer>? sourceLayers = staging.SourceLayers ?? jobResult?.SourceLayers;
        if (sourceLayers is { Count: > 0 })
        {
            foreach (var rawLayer in sourceLayers)
            {
                if (rawLayer == null) continue;
                P3dViewSourceLayer layer = rawLayer.Clone();
                layer.SourceDwgPath = ResolveOriginalPath(layer.SourceDwgPath, shadowToOriginalMap, layer.SourceDwgPath);
                SanitizeChildXrefPaths(layer.ChildXrefs, shadowToOriginalMap);

                var slice = new List<byte[]>();
                if (layer.ChunkCount > 0 &&
                    layer.FirstChunkIndex >= 0 &&
                    layer.FirstChunkIndex + layer.ChunkCount <= staging.Chunks.Count)
                {
                    for (int k = 0; k < layer.ChunkCount; k++)
                        slice.Add(staging.Chunks[layer.FirstChunkIndex + k]);
                }

                result.Add(new LayeredStagingEntry
                {
                    Layer = layer,
                    Reused = false,
                    Chunks = slice
                });
            }
        }

        return result;
    }

    private static string ResolveOriginalPath(
        string? candidatePath,
        Dictionary<string, string> shadowToOriginalMap,
        string fallbackOriginalPath)
    {
        if (string.IsNullOrWhiteSpace(candidatePath))
            return fallbackOriginalPath;

        string normalized;
        try { normalized = Path.GetFullPath(candidatePath); }
        catch { normalized = candidatePath; }

        if (shadowToOriginalMap.TryGetValue(normalized, out string? mapped))
            return mapped;

        return candidatePath;
    }

    private static void SanitizeChildXrefPaths(
        List<DwgFileStamp>? childXrefs,
        Dictionary<string, string> shadowToOriginalMap)
    {
        if (childXrefs == null) return;
        foreach (var child in childXrefs)
        {
            if (child == null || string.IsNullOrWhiteSpace(child.Path)) continue;
            child.Path = ResolveOriginalPath(child.Path, shadowToOriginalMap, child.Path);
        }
    }

    private static void SanitizeSourceLinkPaths(
        DwgSourceLinkMetadata? sourceLink,
        Dictionary<string, string> shadowToOriginalMap)
    {
        if (sourceLink == null) return;
        if (sourceLink.MasterDwg != null && !string.IsNullOrWhiteSpace(sourceLink.MasterDwg.Path))
        {
            sourceLink.MasterDwg.Path = ResolveOriginalPath(
                sourceLink.MasterDwg.Path,
                shadowToOriginalMap,
                sourceLink.MasterDwg.Path);
        }
        if (sourceLink.Xrefs != null)
        {
            foreach (var xref in sourceLink.Xrefs)
            {
                if (xref == null || string.IsNullOrWhiteSpace(xref.Path)) continue;
                xref.Path = ResolveOriginalPath(xref.Path, shadowToOriginalMap, xref.Path);
            }
        }
    }

    private static void AssertSinglePathInsideShadow(
        string canonicalRootWithSep,
        string path,
        string label,
        bool allowEqualToRoot)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new InvalidOperationException($"Zero-touch safety guard violated: {label} is empty.");

        string full = Path.GetFullPath(path);
        StringComparison cmp = GetPathComparison();

        if (allowEqualToRoot)
        {
            string fullWithSep = NormalizeDirWithTrailingSep(full);
            if (!fullWithSep.StartsWith(canonicalRootWithSep, cmp))
            {
                throw new InvalidOperationException(
                    $"Zero-touch safety guard violated: {label} '{full}' is outside shadow root '{canonicalRootWithSep}'.");
            }
        }
        else if (!full.StartsWith(canonicalRootWithSep, cmp))
        {
            throw new InvalidOperationException(
                $"Zero-touch safety guard violated: {label} '{full}' is outside shadow root '{canonicalRootWithSep}'.");
        }

        // Prevent reparse point / symlink escapes out of the shadow directory
        try
        {
            if (File.Exists(full) && (File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
            {
                throw new InvalidOperationException(
                    $"Zero-touch safety guard violated: {label} '{full}' is a symbolic link/reparse point.");
            }
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch
        {
            // Ignore attribute checks on not-yet-created output files
        }
    }

    private static void ClearReadOnlyAttributesRecursive(string rootDir)
    {
        foreach (string file in Directory.EnumerateFiles(rootDir, "*", SearchOption.AllDirectories))
        {
            try
            {
                FileAttributes attrs = File.GetAttributes(file);
                if ((attrs & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(file, attrs & ~FileAttributes.ReadOnly);
            }
            catch
            {
                // Best-effort cleanup
            }
        }

        foreach (string dir in Directory.EnumerateDirectories(rootDir, "*", SearchOption.AllDirectories))
        {
            try
            {
                FileAttributes attrs = File.GetAttributes(dir);
                if ((attrs & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(dir, attrs & ~FileAttributes.ReadOnly);
            }
            catch
            {
                // Best-effort cleanup
            }
        }

        try
        {
            FileAttributes rootAttrs = File.GetAttributes(rootDir);
            if ((rootAttrs & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(rootDir, rootAttrs & ~FileAttributes.ReadOnly);
        }
        catch
        {
            // Best-effort cleanup
        }
    }

    private static void TryKillProcessTree(Process proc)
    {
        try
        {
            if (!proc.HasExited)
                proc.Kill(entireProcessTree: true);
        }
        catch
        {
            // Ignore if process already terminated
        }
    }

    private static async Task<string> SafeAwaitStringAsync(Task<string> task)
    {
        try { return await task.ConfigureAwait(false); }
        catch { return string.Empty; }
    }

    private static string FormatProcessDiagnostics(int exitCode, string stdout, string stderr)
    {
        string combined = string.IsNullOrWhiteSpace(stderr) ? stdout : $"{stderr}\n{stdout}";
        if (string.IsNullOrWhiteSpace(combined))
            return $"accoreconsole exited with code {exitCode} and no output.";

        string trimmed = combined.Trim();
        if (trimmed.Length > 600)
            trimmed = "..." + trimmed[^600..];
        return trimmed.Replace('\r', ' ').Replace('\n', ' ');
    }

    private static string GetDisplayDwgName(P3dViewSourceLayer layer)
    {
        if (!string.IsNullOrWhiteSpace(layer.SourceDwgPath))
            return Path.GetFileName(layer.SourceDwgPath);
        if (!string.IsNullOrWhiteSpace(layer.SourceName))
            return layer.SourceName;
        return layer.LayerKey;
    }

    private static string NormalizeDirWithTrailingSep(string dir)
    {
        string full = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return full + Path.DirectorySeparatorChar;
    }

    private static StringComparison GetPathComparison() =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static StringComparer GetPathComparer() =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static string? FirstNonEmpty(params string?[] candidates)
    {
        foreach (string? c in candidates)
        {
            if (!string.IsNullOrWhiteSpace(c))
                return c.Trim();
        }
        return null;
    }
}
