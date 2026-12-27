using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Plant3DtoHTML.Core.Geometry;
using Plant3DtoHTML.Core.Links;
using Plant3DtoHTML.Core.Models;
using Plant3DtoHTML.Core.Packaging;
using Plant3DtoHTML.Core.Serialization;
using Plant3DtoHTML.Plugin.Extraction;
using AcApp = Autodesk.AutoCAD.ApplicationServices.Application;
using AcCoreApp = Autodesk.AutoCAD.ApplicationServices.Core.Application;

namespace Plant3DtoHTML.Plugin.Links;

public sealed class DwgRefreshResult
{
    public bool Ok { get; init; }
    public bool WasCancelled { get; init; }
    public string Message { get; init; } = string.Empty;
    public string TargetOutputPath { get; init; } = string.Empty;
    public string NewExportId { get; init; } = string.Empty;
    public DwgSourceLinkMetadata? NewSourceLink { get; init; }
    public int TotalComponents { get; init; }
    public long TotalTriangles { get; init; }
    public long ElapsedMs { get; init; }
    public bool HadUnsavedEdits { get; init; }
}

/// <summary>
/// Strictly read-only Navisworks-style refresh engine running on AutoCAD's main thread.
/// Locks WorldOriginCad, preserves existing 3D Pins / Viewpoints / Redlines / Appended packages,
/// reloads only modified XREFs on open drawings, and opens closed DWGs read-only with immediate CloseAndDiscard.
/// </summary>
public static class DwgRefreshService
{
    private static readonly object SecretLock = new();
    private static readonly Dictionary<string, byte[]> SessionPasswords = new(StringComparer.OrdinalIgnoreCase);
    private static int _refreshInProgress;

    public static bool IsRefreshInProgress => Volatile.Read(ref _refreshInProgress) != 0;

    /// <summary>
    /// Zeroes and clears all session-only RAM password buffers. Called in PluginEntry.Terminate().
    /// </summary>
    public static void ClearSessionSecrets()
    {
        lock (SecretLock)
        {
            foreach (byte[] secret in SessionPasswords.Values)
            {
                CryptographicOperations.ZeroMemory(secret);
            }
            SessionPasswords.Clear();
        }
    }

    public static string GetAcadYearString()
    {
#if ACAD_2027
        return "2027";
#elif ACAD_2026
        return "2026";
#else
        return "2027";
#endif
    }

    /// <summary>
    /// Checks whether the active AutoCAD document has unsaved edits (DBMOD != 0)
    /// and matches any tracked Master DWG or XREF across <paramref name="targets"/>.
    /// </summary>
    internal static bool HasUnsavedActiveEditsForTargets(
        Document? activeDoc,
        IEnumerable<DwgLinkEntry> targets,
        out string? dirtyDrawingName)
    {
        dirtyDrawingName = null;
        if (activeDoc == null || !HasUnsavedEdits(activeDoc))
            return false;

        string activePath = ResolveDocumentPath(activeDoc);
        if (string.IsNullOrWhiteSpace(activePath))
            return false;

        foreach (DwgLinkEntry entry in targets)
        {
            DwgSourceLinkMetadata? src = entry?.SourceLink;
            if (src == null) continue;

            if (src.MasterDwg != null &&
                !string.IsNullOrWhiteSpace(src.MasterDwg.Path) &&
                string.Equals(SafeFullPath(src.MasterDwg.Path), activePath, StringComparison.OrdinalIgnoreCase))
            {
                dirtyDrawingName = Path.GetFileName(activePath);
                return true;
            }

            if (src.Xrefs != null)
            {
                foreach (var xref in src.Xrefs)
                {
                    if (xref != null &&
                        !string.IsNullOrWhiteSpace(xref.Path) &&
                        string.Equals(SafeFullPath(xref.Path), activePath, StringComparison.OrdinalIgnoreCase))
                    {
                        dirtyDrawingName = Path.GetFileName(activePath);
                        return true;
                    }
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Checks whether the active AutoCAD document has unsaved edits (DBMOD != 0)
    /// and matches any of the specified .dwg file paths.
    /// </summary>
    internal static bool HasUnsavedActiveEditsForPaths(
        Document? activeDoc,
        IEnumerable<string> dwgPaths,
        out string? dirtyDrawingName)
    {
        dirtyDrawingName = null;
        if (activeDoc == null || dwgPaths == null || !HasUnsavedEdits(activeDoc))
            return false;

        string activePath = ResolveDocumentPath(activeDoc);
        if (string.IsNullOrWhiteSpace(activePath))
            return false;

        foreach (string rawPath in dwgPaths)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
                continue;

            if (string.Equals(SafeFullPath(rawPath), activePath, StringComparison.OrdinalIgnoreCase))
            {
                dirtyDrawingName = Path.GetFileName(activePath);
                return true;
            }
        }

        return false;
    }

    internal sealed class ModelLayerInspection
    {
        public bool Exists { get; init; }
        public bool IsEncrypted { get; init; }
        public OutputMode Mode { get; init; } = OutputMode.DesktopPackage;
        public string ModelTitle { get; init; } = string.Empty;
        public string Unit { get; init; } = "mm";
        public double[]? WorldOriginCad { get; init; }
        public DwgSourceLinkMetadata? SourceLink { get; init; }
        public List<P3dViewSourceLayer> SourceLayers { get; init; } = new();
        public int TotalComponents { get; init; }
        public long TotalTriangles { get; init; }
        public bool IsLegacySingleBlob { get; init; }
    }

    /// <summary>
    /// Reads public container metadata and layer list without prompting for an encryption password.
    /// Used to open ManageLinkedDwgsDialog before deciding whether password unlock is required on Apply.
    /// </summary>
    internal static ModelLayerInspection InspectModelForLayerManagement(
        string targetPath,
        DwgLinkEntry? fallbackEntry = null)
    {
        string normalizedTarget = SafeFullPath(targetPath);
        string inspectPath = normalizedTarget;
        if (Directory.Exists(inspectPath))
        {
            string idx = Path.Combine(inspectPath, "index.html");
            if (File.Exists(idx))
                inspectPath = idx;
            else
                return new ModelLayerInspection { Exists = false, Mode = OutputMode.ChunkedFolder };
        }

        if (!File.Exists(inspectPath))
        {
            return new ModelLayerInspection
            {
                Exists = false,
                Mode = fallbackEntry?.SourceLink?.ExportProfile?.Mode ?? GuessOutputMode(normalizedTarget)
            };
        }

        string ext = Path.GetExtension(inspectPath);
        if (ext.Equals(".p3dview", StringComparison.OrdinalIgnoreCase))
        {
            P3dViewManifest manifest = P3dViewContainer.ReadManifest(inspectPath);
            bool hasLayers = manifest.SourceLayers is { Count: > 0 };
            return new ModelLayerInspection
            {
                Exists = true,
                IsEncrypted = manifest.Encrypted,
                Mode = OutputMode.DesktopPackage,
                ModelTitle = FirstNonEmpty(manifest.ModelTitle, Path.GetFileNameWithoutExtension(inspectPath)) ?? "Plant 3D Model",
                Unit = FirstNonEmpty(manifest.Unit) ?? "mm",
                WorldOriginCad = IsFiniteOrigin(manifest.WorldOriginCad) ? (double[])manifest.WorldOriginCad!.Clone() : fallbackEntry?.WorldOriginCad,
                SourceLink = manifest.SourceLink ?? fallbackEntry?.SourceLink,
                SourceLayers = hasLayers
                    ? manifest.SourceLayers!.Where(l => l != null).Select(l => l.Clone()).ToList()
                    : new List<P3dViewSourceLayer>(),
                TotalComponents = manifest.TotalComponents,
                TotalTriangles = manifest.TotalTriangles,
                IsLegacySingleBlob = !hasLayers
            };
        }

        if (ext.Equals(".html", StringComparison.OrdinalIgnoreCase) || ext.Equals(".htm", StringComparison.OrdinalIgnoreCase))
        {
            P3dViewOpenResult extracted = P3dViewContainer.ExtractFromLegacyHtml(inspectPath);
            OutputMode htmlMode = string.Equals(extracted.SourceFormat, "html-chunked", StringComparison.OrdinalIgnoreCase)
                ? OutputMode.ChunkedFolder
                : OutputMode.SingleHtml;
            bool hasLayers = extracted.Manifest.SourceLayers is { Count: > 0 };
            return new ModelLayerInspection
            {
                Exists = true,
                IsEncrypted = false,
                Mode = htmlMode,
                ModelTitle = FirstNonEmpty(extracted.Manifest.ModelTitle, Path.GetFileNameWithoutExtension(inspectPath)) ?? "Plant 3D Model",
                Unit = FirstNonEmpty(extracted.Manifest.Unit) ?? "mm",
                WorldOriginCad = IsFiniteOrigin(extracted.Manifest.WorldOriginCad) ? (double[])extracted.Manifest.WorldOriginCad!.Clone() : fallbackEntry?.WorldOriginCad,
                SourceLink = extracted.Manifest.SourceLink ?? fallbackEntry?.SourceLink,
                SourceLayers = hasLayers
                    ? extracted.Manifest.SourceLayers!.Where(l => l != null).Select(l => l.Clone()).ToList()
                    : new List<P3dViewSourceLayer>(),
                TotalComponents = extracted.Manifest.TotalComponents,
                TotalTriangles = extracted.Manifest.TotalTriangles,
                IsLegacySingleBlob = !hasLayers
            };
        }

        return new ModelLayerInspection
        {
            Exists = true,
            Mode = GuessOutputMode(inspectPath),
            ModelTitle = Path.GetFileNameWithoutExtension(inspectPath),
            SourceLink = fallbackEntry?.SourceLink,
            WorldOriginCad = fallbackEntry?.WorldOriginCad,
            IsLegacySingleBlob = true
        };
    }

    /// <summary>
    /// Atomically applies federated layer additions and/or removals to an existing .p3dview, .html,
    /// or ChunkedFolder model while preserving Reviews, Appended .p3dweb packages, AES-256 encryption,
    /// and locked WorldOriginCad (0.0 mm drift). Updates DwgLinkRegistry on success.
    /// </summary>
    internal static DwgRefreshResult CommitLayerMutations(
        DwgLinkEntry entry,
        IReadOnlyList<LayeredStagingEntry>? addedOrReplacedLayers,
        IReadOnlyCollection<string>? layerKeysToRemove,
        string? password,
        bool? includeXrefsOverride = null,
        double[]? fallbackOrigin = null,
        string? fallbackUnit = null)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var sw = Stopwatch.StartNew();

        string normalizedTarget = SafeFullPath(entry.TargetOutputPath);
        OutputMode mode = GuessOutputMode(normalizedTarget);
        if (File.Exists(normalizedTarget) && normalizedTarget.EndsWith(".p3dview", StringComparison.OrdinalIgnoreCase))
            mode = OutputMode.DesktopPackage;

        if (mode == OutputMode.DesktopPackage)
        {
            string outPath = normalizedTarget.EndsWith(".p3dview", StringComparison.OrdinalIgnoreCase)
                ? normalizedTarget
                : normalizedTarget + ".p3dview";

            if (!File.Exists(outPath))
            {
                return new DwgRefreshResult
                {
                    Ok = false,
                    TargetOutputPath = outPath,
                    Message = $"Target model file was not found: {outPath}",
                    ElapsedMs = sw.ElapsedMilliseconds
                };
            }

            P3dViewOpenResult? opened = null;
            try
            {
                opened = P3dViewContainer.OpenFull(outPath, string.IsNullOrEmpty(password) ? null : password);
                DwgSourceLinkMetadata? baseLink = opened.Manifest.SourceLink ?? entry.SourceLink;

                var (chunks, layers, totalComps, totalTris, updatedLink) = P3dViewContainer.ApplyLayerMutations(
                    opened.Chunks,
                    opened.Manifest.SourceLayers,
                    addedOrReplacedLayers,
                    layerKeysToRemove,
                    baseLink,
                    opened.Manifest.TotalComponents,
                    opened.Manifest.TotalTriangles,
                    opened.Manifest.ModelTitle);

                ApplyExportProfileOnMutatedLink(updatedLink, baseLink, OutputMode.DesktopPackage, opened.Manifest.ModelTitle, includeXrefsOverride);

                double[]? finalOrigin = IsFiniteOrigin(opened.Manifest.WorldOriginCad)
                    ? opened.Manifest.WorldOriginCad
                    : (IsFiniteOrigin(entry.WorldOriginCad) ? entry.WorldOriginCad : fallbackOrigin);

                string exportId = Guid.NewGuid().ToString("N");
                string modelTitle = FirstNonEmpty(opened.Manifest.ModelTitle, Path.GetFileNameWithoutExtension(outPath))
                    ?? "Plant 3D Model";
                string unit = FirstNonEmpty(opened.Manifest.Unit, fallbackUnit) ?? "mm";

                var writeInput = new P3dViewWriteInput
                {
                    ExportId = exportId,
                    ModelTitle = modelTitle,
                    Unit = unit,
                    WorldOriginCad = finalOrigin,
                    SourceLink = updatedLink,
                    SourceLayers = layers,
                    Chunks = chunks,
                    AppendedPackages = opened.AppendedPackages,
                    ReviewJson = opened.ReviewJson ?? "{}",
                    ReviewUpdatedAt = opened.Manifest.ReviewUpdatedAt,
                    ReviewPinsCount = opened.Manifest.ReviewPinsCount,
                    ReviewViewpointsCount = opened.Manifest.ReviewViewpointsCount,
                    TotalComponents = totalComps,
                    TotalTriangles = totalTris
                };

                bool encrypted = opened.Manifest.Encrypted;
                if (encrypted && opened.DerivedKey != null && opened.Salt != null)
                {
                    P3dViewContainer.WriteWithDerivedKey(outPath, writeInput, opened.DerivedKey, opened.Salt, opened.Iterations);
                }
                else
                {
                    P3dViewContainer.Write(outPath, writeInput, encrypted ? password : null);
                }

                Vec3d originVec = ToVec3d(finalOrigin) ?? Vec3d.Zero;
                UpdateRegistryAfterRefresh(entry.TargetOutputPath, outPath, updatedLink, originVec);
                sw.Stop();

                return new DwgRefreshResult
                {
                    Ok = true,
                    Message = BuildMutationSuccessMessage(
                        Path.GetFileName(outPath),
                        addedOrReplacedLayers?.Count ?? 0,
                        layerKeysToRemove?.Count ?? 0,
                        totalComps,
                        totalTris,
                        sw.ElapsedMilliseconds,
                        encrypted),
                    TargetOutputPath = outPath,
                    NewExportId = exportId,
                    NewSourceLink = updatedLink,
                    TotalComponents = totalComps,
                    TotalTriangles = totalTris,
                    ElapsedMs = sw.ElapsedMilliseconds
                };
            }
            finally
            {
                if (opened != null)
                    P3dViewContainer.ZeroKey(opened.DerivedKey);
            }
        }

        if (mode is OutputMode.SingleHtml or OutputMode.ChunkedFolder)
        {
            string htmlInspectPath = normalizedTarget;
            if (Directory.Exists(htmlInspectPath))
            {
                string idx = Path.Combine(htmlInspectPath, "index.html");
                if (File.Exists(idx))
                    htmlInspectPath = idx;
            }

            if (!File.Exists(htmlInspectPath))
            {
                return new DwgRefreshResult
                {
                    Ok = false,
                    TargetOutputPath = normalizedTarget,
                    Message = $"Target HTML model file was not found: {htmlInspectPath}",
                    ElapsedMs = sw.ElapsedMilliseconds
                };
            }

            P3dViewOpenResult opened = P3dViewContainer.ExtractFromLegacyHtml(htmlInspectPath);
            OutputMode resolvedHtmlMode = string.Equals(opened.SourceFormat, "html-chunked", StringComparison.OrdinalIgnoreCase)
                ? OutputMode.ChunkedFolder
                : OutputMode.SingleHtml;
            DwgSourceLinkMetadata? baseLink = opened.Manifest.SourceLink ?? entry.SourceLink;

            var (chunks, layers, totalComps, totalTris, updatedLink) = P3dViewContainer.ApplyLayerMutations(
                opened.Chunks,
                opened.Manifest.SourceLayers,
                addedOrReplacedLayers,
                layerKeysToRemove,
                baseLink,
                opened.Manifest.TotalComponents,
                opened.Manifest.TotalTriangles,
                opened.Manifest.ModelTitle);

            ApplyExportProfileOnMutatedLink(updatedLink, baseLink, resolvedHtmlMode, opened.Manifest.ModelTitle, includeXrefsOverride);

            double[]? finalOrigin = IsFiniteOrigin(opened.Manifest.WorldOriginCad)
                ? opened.Manifest.WorldOriginCad
                : (IsFiniteOrigin(entry.WorldOriginCad) ? entry.WorldOriginCad : fallbackOrigin);
            Vec3d originVec = ToVec3d(finalOrigin) ?? Vec3d.Zero;

            string exportId = Guid.NewGuid().ToString("N");
            string modelTitle = FirstNonEmpty(opened.Manifest.ModelTitle, Path.GetFileNameWithoutExtension(normalizedTarget))
                ?? "Plant 3D Model";
            string unitName = FirstNonEmpty(opened.Manifest.Unit, fallbackUnit) ?? "mm";
            DrawingUnit unit = CoordinateConverter.ParseUnitShortName(unitName);

            DwgExportProfileSnapshot profile = updatedLink?.ExportProfile?.Clone() ?? new DwgExportProfileSnapshot
            {
                Mode = resolvedHtmlMode,
                ModelTitle = modelTitle
            };
            ExportOptions exportOpts = profile.ToExportOptions(normalizedTarget);
            exportOpts.Mode = resolvedHtmlMode;
            exportOpts.ModelTitle = modelTitle;
            exportOpts.LinkToSourceDwg = true;
            exportOpts.OpenAfterExport = false;
            exportOpts.FixedWorldOriginCad = originVec;
            exportOpts.SourceLink = updatedLink;
            exportOpts.PreservedReviewJson = opened.ReviewJson;
            exportOpts.PreservedReviewUpdatedAt = opened.Manifest.ReviewUpdatedAt;
            exportOpts.PreservedReviewPinsCount = opened.Manifest.ReviewPinsCount;
            exportOpts.PreservedReviewViewpointsCount = opened.Manifest.ReviewViewpointsCount;
            exportOpts.PreservedAppendedPackages = opened.AppendedPackages;

            var compiledWrapper = new CompiledLayeredScene
            {
                ExportId = exportId,
                ModelTitle = modelTitle,
                SourceUnit = unit,
                MetersPerUnit = CoordinateConverter.GetMetersPerUnit(unit),
                WorldOriginCad = originVec,
                SourceLink = updatedLink,
                AllChunks = chunks,
                SourceLayers = layers,
                TotalComponents = totalComps,
                TotalTriangles = totalTris
            };

            ExportResult res = HtmlPackager.ExportCompiledLayered(compiledWrapper, exportOpts);
            UpdateRegistryAfterRefresh(entry.TargetOutputPath, res.MainOutputPath, updatedLink, originVec);
            sw.Stop();

            return new DwgRefreshResult
            {
                Ok = true,
                Message = BuildMutationSuccessMessage(
                    Path.GetFileName(res.MainOutputPath),
                    addedOrReplacedLayers?.Count ?? 0,
                    layerKeysToRemove?.Count ?? 0,
                    res.TotalComponents,
                    res.TotalTriangles,
                    sw.ElapsedMilliseconds,
                    encrypted: false),
                TargetOutputPath = res.MainOutputPath,
                NewExportId = res.ExportId,
                NewSourceLink = updatedLink,
                TotalComponents = res.TotalComponents,
                TotalTriangles = res.TotalTriangles,
                ElapsedMs = sw.ElapsedMilliseconds
            };
        }

        return new DwgRefreshResult
        {
            Ok = false,
            TargetOutputPath = normalizedTarget,
            Message = $"Editing linked DWGs is not supported for output mode '{mode}'.",
            ElapsedMs = sw.ElapsedMilliseconds
        };
    }

    private static void ApplyExportProfileOnMutatedLink(
        DwgSourceLinkMetadata? updatedLink,
        DwgSourceLinkMetadata? baseLink,
        OutputMode mode,
        string? modelTitle,
        bool? includeXrefsOverride)
    {
        if (updatedLink == null)
            return;

        DwgExportProfileSnapshot profile = updatedLink.ExportProfile != null
            ? updatedLink.ExportProfile.Clone()
            : (baseLink?.ExportProfile != null
                ? baseLink.ExportProfile.Clone()
                : new DwgExportProfileSnapshot { Mode = mode, IncludeXrefs = false });

        profile.Mode = mode;
        if (string.IsNullOrWhiteSpace(profile.ModelTitle) && !string.IsNullOrWhiteSpace(modelTitle))
            profile.ModelTitle = modelTitle;
        if (includeXrefsOverride.HasValue &&
            (updatedLink.MasterDwg == null || string.IsNullOrWhiteSpace(updatedLink.MasterDwg.Path)))
        {
            profile.IncludeXrefs = includeXrefsOverride.Value;
        }

        updatedLink.ExportProfile = profile;
    }

    private static string BuildMutationSuccessMessage(
        string displayName,
        int addedCount,
        int removedCount,
        int totalComponents,
        long totalTriangles,
        long elapsedMs,
        bool encrypted)
    {
        var actions = new List<string>(2);
        if (addedCount > 0) actions.Add($"added {addedCount} DWG{(addedCount == 1 ? "" : "s")}");
        if (removedCount > 0) actions.Add($"removed {removedCount} layer{(removedCount == 1 ? "" : "s")}");
        string actionSummary = actions.Count > 0 ? string.Join(", ", actions) : "updated layers";
        string timeStr = elapsedMs < 1000 ? $"{elapsedMs} ms" : $"{elapsedMs / 1000.0:F2}s";
        string noAcadSuffix = addedCount == 0 && removedCount > 0 ? " (0 AutoCAD calls)" : "";
        return $"Updated '{displayName}' ({actionSummary}): {totalComponents:N0} components, {totalTriangles:N0} triangles in {timeStr}{noAcadSuffix}" +
               (encrypted ? " [AES-256 Encrypted]" : "");
    }

    private static bool IsFiniteOrigin(double[]? arr)
    {
        return arr is { Length: 3 } &&
               double.IsFinite(arr[0]) &&
               double.IsFinite(arr[1]) &&
               double.IsFinite(arr[2]);
    }

    internal static (ExistingModelState? State, string? Password, bool Cancelled, string? Error)
        InspectAndUnlockExistingModel(string targetPath, Func<string, string?, string?>? passwordPrompt)
    {
        string normalizedTarget = SafeFullPath(targetPath);
        if (!File.Exists(normalizedTarget) && !Directory.Exists(normalizedTarget))
        {
            return (new ExistingModelState { Exists = false, Mode = GuessOutputMode(normalizedTarget) }, null, false, null);
        }

        ExistingModelState state;
        try
        {
            state = HtmlPackager.ReadExistingModelState(normalizedTarget, password: null);
        }
        catch (System.Exception ex)
        {
            return (null, null, false, $"Failed to inspect existing model '{Path.GetFileName(normalizedTarget)}': {ex.Message}");
        }

        if (!state.IsEncrypted)
            return (state, null, false, null);

        if (passwordPrompt == null)
        {
            return (null, null, false, "Target .p3dview is AES-256 encrypted. Enter password to refresh.");
        }

        return DecryptExistingModelWithPrompt(normalizedTarget, passwordPrompt);
    }

    /// <summary>
    /// Atomically commits a <see cref="BackgroundRefreshRunResult"/> into an existing or new
    /// .p3dview, .html, or ChunkedFolder output by splicing changed layer chunks while preserving
    /// unchanged layer chunks bit-for-bit, latest on-disk Reviews, Appended .p3dweb packages,
    /// AES-256 encryption, and locked WorldOriginCad.
    /// </summary>
    internal static DwgRefreshResult CommitBackgroundRefreshResult(
        DwgLinkEntry entry,
        BackgroundRefreshRunResult bgResult,
        ExistingModelState? existingState,
        string? password)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(bgResult);

        string normalizedTarget = SafeFullPath(entry.TargetOutputPath);
        OutputMode mode = existingState?.Exists == true
            ? existingState.Mode
            : (entry.SourceLink?.ExportProfile?.Mode ?? GuessOutputMode(normalizedTarget));

        DwgSourceLinkMetadata? baseSourceLink = existingState?.SourceLink ?? entry.SourceLink;
        double[]? lockedOrigin = existingState?.WorldOriginCad is { } exWo
            ? new[] { exWo.X, exWo.Y, exWo.Z }
            : (entry.WorldOriginCad is { Length: 3 } entWo ? entWo : bgResult.WorldOriginCad);

        if (mode == OutputMode.DesktopPackage)
        {
            return CommitDesktopPackageBackgroundResult(
                entry.TargetOutputPath,
                normalizedTarget,
                bgResult,
                baseSourceLink,
                lockedOrigin,
                password);
        }

        if (mode is OutputMode.SingleHtml or OutputMode.ChunkedFolder)
        {
            return CommitHtmlBackgroundResult(
                entry.TargetOutputPath,
                normalizedTarget,
                mode,
                bgResult,
                baseSourceLink,
                lockedOrigin);
        }

        return new DwgRefreshResult
        {
            Ok = false,
            TargetOutputPath = normalizedTarget,
            Message = $"Unsupported output mode '{mode}' for layered background commit.",
            ElapsedMs = bgResult.ElapsedMs
        };
    }

    private static DwgRefreshResult CommitDesktopPackageBackgroundResult(
        string originalRegistryPath,
        string normalizedTarget,
        BackgroundRefreshRunResult bgResult,
        DwgSourceLinkMetadata? baseSourceLink,
        double[]? lockedOrigin,
        string? password)
    {
        string outPath = normalizedTarget.EndsWith(".p3dview", StringComparison.OrdinalIgnoreCase)
            ? normalizedTarget
            : normalizedTarget + ".p3dview";

        P3dViewOpenResult? opened = null;
        try
        {
            if (File.Exists(outPath))
            {
                opened = P3dViewContainer.OpenFull(outPath, string.IsNullOrEmpty(password) ? null : password);
            }

            DwgSourceLinkMetadata? effectiveBaseLink = opened?.Manifest.SourceLink ?? baseSourceLink;
            var (chunks, layers, totalComps, totalTris, updatedLink) = ResolveSplicedLayers(
                opened?.Chunks,
                opened?.Manifest.SourceLayers,
                bgResult,
                effectiveBaseLink);

            if (updatedLink != null && updatedLink.ExportProfile == null)
                updatedLink.ExportProfile = effectiveBaseLink?.ExportProfile;

            double[]? finalOrigin = opened?.Manifest.WorldOriginCad is { Length: 3 } openWo
                ? openWo
                : (lockedOrigin ?? bgResult.WorldOriginCad);

            string exportId = !string.IsNullOrWhiteSpace(bgResult.ExportId)
                ? bgResult.ExportId
                : Guid.NewGuid().ToString("N");
            string modelTitle = FirstNonEmpty(opened?.Manifest.ModelTitle, bgResult.ModelTitle, Path.GetFileNameWithoutExtension(outPath))
                ?? "Plant 3D Model";
            string unit = FirstNonEmpty(opened?.Manifest.Unit, bgResult.Unit) ?? "mm";

            var writeInput = new P3dViewWriteInput
            {
                ExportId = exportId,
                ModelTitle = modelTitle,
                Unit = unit,
                WorldOriginCad = finalOrigin,
                SourceLink = updatedLink,
                SourceLayers = layers,
                Chunks = chunks,
                AppendedPackages = opened?.AppendedPackages,
                ReviewJson = opened?.ReviewJson ?? "{}",
                ReviewUpdatedAt = opened?.Manifest.ReviewUpdatedAt ?? 0,
                ReviewPinsCount = opened?.Manifest.ReviewPinsCount ?? 0,
                ReviewViewpointsCount = opened?.Manifest.ReviewViewpointsCount ?? 0,
                TotalComponents = totalComps,
                TotalTriangles = totalTris
            };

            string? parentDir = Path.GetDirectoryName(outPath);
            if (!string.IsNullOrWhiteSpace(parentDir))
                Directory.CreateDirectory(parentDir);

            bool encrypted = opened is { Manifest.Encrypted: true };
            if (encrypted && opened!.DerivedKey != null && opened.Salt != null)
            {
                P3dViewContainer.WriteWithDerivedKey(outPath, writeInput, opened.DerivedKey, opened.Salt, opened.Iterations);
            }
            else
            {
                P3dViewContainer.Write(outPath, writeInput, encrypted ? password : null);
            }

            Vec3d originVec = ToVec3d(finalOrigin) ?? Vec3d.Zero;
            UpdateRegistryAfterRefresh(originalRegistryPath, outPath, updatedLink, originVec);

            long outBytes = File.Exists(outPath) ? new FileInfo(outPath).Length : 0;
            string sizeStr = outBytes >= 1024 * 1024
                ? $"{outBytes / (1024.0 * 1024.0):F2} MB"
                : $"{outBytes / 1024.0:F1} KB";
            string msg =
                $"Refreshed {totalComps:N0} components ({totalTris:N0} triangles, {sizeStr}) in {bgResult.ElapsedMs / 1000.0:F2}s" +
                (encrypted ? " [AES-256 Encrypted]" : "");

            return new DwgRefreshResult
            {
                Ok = true,
                Message = msg,
                TargetOutputPath = outPath,
                NewExportId = exportId,
                NewSourceLink = updatedLink,
                TotalComponents = totalComps,
                TotalTriangles = totalTris,
                ElapsedMs = bgResult.ElapsedMs
            };
        }
        finally
        {
            if (opened != null)
                P3dViewContainer.ZeroKey(opened.DerivedKey);
        }
    }

    private static DwgRefreshResult CommitHtmlBackgroundResult(
        string originalRegistryPath,
        string normalizedTarget,
        OutputMode mode,
        BackgroundRefreshRunResult bgResult,
        DwgSourceLinkMetadata? baseSourceLink,
        double[]? lockedOrigin)
    {
        string htmlInspectPath = normalizedTarget;
        if (Directory.Exists(htmlInspectPath))
        {
            string idx = Path.Combine(htmlInspectPath, "index.html");
            if (File.Exists(idx))
                htmlInspectPath = idx;
        }

        P3dViewOpenResult? opened = null;
        if (File.Exists(htmlInspectPath))
        {
            opened = P3dViewContainer.ExtractFromLegacyHtml(htmlInspectPath);
        }

        DwgSourceLinkMetadata? effectiveBaseLink = opened?.Manifest.SourceLink ?? baseSourceLink;
        var (chunks, layers, totalComps, totalTris, updatedLink) = ResolveSplicedLayers(
            opened?.Chunks,
            opened?.Manifest.SourceLayers,
            bgResult,
            effectiveBaseLink);

        if (updatedLink != null && updatedLink.ExportProfile == null)
            updatedLink.ExportProfile = effectiveBaseLink?.ExportProfile;

        double[]? finalOrigin = opened?.Manifest.WorldOriginCad is { Length: 3 } openWo
            ? openWo
            : (lockedOrigin ?? bgResult.WorldOriginCad);
        Vec3d originVec = ToVec3d(finalOrigin) ?? Vec3d.Zero;

        string exportId = !string.IsNullOrWhiteSpace(bgResult.ExportId)
            ? bgResult.ExportId
            : Guid.NewGuid().ToString("N");
        string modelTitle = FirstNonEmpty(opened?.Manifest.ModelTitle, bgResult.ModelTitle, Path.GetFileNameWithoutExtension(normalizedTarget))
            ?? "Plant 3D Model";
        string unitName = FirstNonEmpty(opened?.Manifest.Unit, bgResult.Unit) ?? "mm";
        DrawingUnit unit = ParseDrawingUnit(unitName);

        DwgExportProfileSnapshot profile = effectiveBaseLink?.ExportProfile ?? new DwgExportProfileSnapshot
        {
            Mode = mode,
            ModelTitle = modelTitle
        };
        ExportOptions exportOpts = profile.ToExportOptions(normalizedTarget);
        exportOpts.Mode = mode;
        exportOpts.ModelTitle = modelTitle;
        exportOpts.LinkToSourceDwg = true;
        exportOpts.OpenAfterExport = false;
        exportOpts.FixedWorldOriginCad = originVec;
        exportOpts.SourceLink = updatedLink;
        if (opened != null)
        {
            exportOpts.PreservedReviewJson = opened.ReviewJson;
            exportOpts.PreservedReviewUpdatedAt = opened.Manifest.ReviewUpdatedAt;
            exportOpts.PreservedReviewPinsCount = opened.Manifest.ReviewPinsCount;
            exportOpts.PreservedReviewViewpointsCount = opened.Manifest.ReviewViewpointsCount;
            exportOpts.PreservedAppendedPackages = opened.AppendedPackages;
        }

        var compiledWrapper = new CompiledLayeredScene
        {
            ExportId = exportId,
            ModelTitle = modelTitle,
            SourceUnit = unit,
            MetersPerUnit = CoordinateConverter.GetMetersPerUnit(unit),
            WorldOriginCad = originVec,
            SourceLink = updatedLink,
            AllChunks = chunks,
            SourceLayers = layers,
            TotalComponents = totalComps,
            TotalTriangles = totalTris
        };

        ExportResult res = HtmlPackager.ExportCompiledLayered(compiledWrapper, exportOpts);
        UpdateRegistryAfterRefresh(originalRegistryPath, res.MainOutputPath, updatedLink, originVec);

        return new DwgRefreshResult
        {
            Ok = true,
            Message = BuildSuccessMessage(res, encrypted: false, hadUnsavedEdits: false),
            TargetOutputPath = res.MainOutputPath,
            NewExportId = res.ExportId,
            NewSourceLink = updatedLink,
            TotalComponents = res.TotalComponents,
            TotalTriangles = res.TotalTriangles,
            ElapsedMs = bgResult.ElapsedMs
        };
    }

    private static (
        List<byte[]> Chunks,
        List<P3dViewSourceLayer> Layers,
        int TotalComponents,
        long TotalTriangles,
        DwgSourceLinkMetadata? UpdatedSourceLink)
    ResolveSplicedLayers(
        IReadOnlyList<byte[]>? existingChunks,
        IReadOnlyList<P3dViewSourceLayer>? existingLayers,
        BackgroundRefreshRunResult bgResult,
        DwgSourceLinkMetadata? baseSourceLink)
    {
        if (!bgResult.IsFullLayerSet)
        {
            if (existingChunks == null || existingLayers == null)
                throw new InvalidOperationException("Cannot apply incremental layer replacements without existing container layers.");

            return P3dViewContainer.SpliceLayers(
                existingChunks,
                existingLayers,
                bgResult.LayerReplacements,
                baseSourceLink);
        }

        if (bgResult.OrderedLayers is { Count: > 0 })
        {
            return P3dViewContainer.SpliceOrderedLayers(
                existingChunks ?? Array.Empty<byte[]>(),
                existingLayers,
                bgResult.OrderedLayers,
                baseSourceLink ?? bgResult.UpdatedSourceLink);
        }

        List<byte[]> fullChunks = bgResult.FullUpgradeChunks != null
            ? new List<byte[]>(bgResult.FullUpgradeChunks)
            : new List<byte[]>();
        List<P3dViewSourceLayer> fullLayers = bgResult.FullUpgradeLayers != null
            ? bgResult.FullUpgradeLayers.Where(l => l != null).Select(l => l.Clone()).ToList()
            : new List<P3dViewSourceLayer>();

        if (existingLayers is { Count: > 0 } && existingChunks is { Count: > 0 })
        {
            var emittedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var emittedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var emitted in fullLayers)
            {
                if (!string.IsNullOrWhiteSpace(emitted.LayerKey))
                    emittedKeys.Add(emitted.LayerKey.Trim());
                if (!string.IsNullOrWhiteSpace(emitted.SourceDwgPath))
                    emittedPaths.Add(NormalizePathKey(emitted.SourceDwgPath));
                if (emitted.ChildXrefs is { Count: > 0 })
                {
                    foreach (var child in emitted.ChildXrefs)
                    {
                        if (child != null && !string.IsNullOrWhiteSpace(child.Path))
                            emittedPaths.Add(NormalizePathKey(child.Path));
                    }
                }
            }

            foreach (var existing in existingLayers)
            {
                if (existing == null || !IncrementalRefreshPlanner.IsFederatedLayer(existing))
                    continue;

                string key = existing.LayerKey?.Trim() ?? string.Empty;
                string normPath = !string.IsNullOrWhiteSpace(existing.SourceDwgPath)
                    ? NormalizePathKey(existing.SourceDwgPath)
                    : string.Empty;

                if ((!string.IsNullOrEmpty(key) && emittedKeys.Contains(key)) ||
                    (!string.IsNullOrEmpty(normPath) && emittedPaths.Contains(normPath)))
                {
                    continue;
                }

                if (existing.FirstChunkIndex < 0 ||
                    existing.ChunkCount < 0 ||
                    existing.FirstChunkIndex + existing.ChunkCount > existingChunks.Count)
                {
                    throw new InvalidDataException(
                        $"Existing layer '{existing.LayerKey}' chunk slice [{existing.FirstChunkIndex}..+{existing.ChunkCount}) exceeds existing chunk count ({existingChunks.Count}).");
                }

                P3dViewSourceLayer kept = existing.Clone();
                kept.FirstChunkIndex = fullChunks.Count;
                for (int k = 0; k < existing.ChunkCount; k++)
                    fullChunks.Add(existingChunks[existing.FirstChunkIndex + k]);
                kept.ChunkCount = existing.ChunkCount;
                fullLayers.Add(kept);

                if (!string.IsNullOrEmpty(key))
                    emittedKeys.Add(key);
                if (!string.IsNullOrEmpty(normPath))
                    emittedPaths.Add(normPath);
            }
        }

        int comps = fullLayers.Sum(l => l.ComponentCount);
        long tris = fullLayers.Sum(l => l.TriangleCount);
        DwgSourceLinkMetadata? link = P3dViewContainer.BuildSourceLinkFromLayers(fullLayers, baseSourceLink ?? bgResult.UpdatedSourceLink);
        return (fullChunks, fullLayers, comps, tris, link);
    }

    private static DrawingUnit ParseDrawingUnit(string unitShortName) => unitShortName.Trim().ToLowerInvariant() switch
    {
        "m" => DrawingUnit.Meters,
        "in" => DrawingUnit.Inches,
        "ft" => DrawingUnit.Feet,
        "cm" => DrawingUnit.Centimeters,
        _ => DrawingUnit.Millimeters
    };

    public static string GetAcadVersionString()
    {
#if ACAD_2027
        const string product = "AutoCAD Plant 3D 2027";
#elif ACAD_2026
        const string product = "AutoCAD Plant 3D 2026";
#else
        const string product = "AutoCAD Plant 3D";
#endif
        try
        {
            Version ver = AcCoreApp.Version;
            return $"{product} ({ver.Major}.{ver.Minor})";
        }
        catch
        {
            return product;
        }
    }

    public static List<string> GetOpenDwgPaths()
    {
        var paths = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            DocumentCollection docs = AcCoreApp.DocumentManager;
            foreach (object? obj in docs)
            {
                if (obj is not Document doc) continue;
                string candidate = ResolveDocumentPath(doc);
                if (!string.IsNullOrWhiteSpace(candidate) && seen.Add(candidate))
                {
                    paths.Add(candidate);
                }
            }
        }
        catch
        {
            // Ignore when DocumentManager is unavailable
        }

        return paths;
    }

    public static void RegisterExportedLink(
        string mainOutputPath,
        DwgSourceLinkMetadata? sourceLink,
        Vec3d worldOriginCad)
    {
        if (string.IsNullOrWhiteSpace(mainOutputPath) || sourceLink == null || !sourceLink.HasAnySourceLink())
            return;

        try
        {
            double[]? originArr =
                double.IsFinite(worldOriginCad.X) &&
                double.IsFinite(worldOriginCad.Y) &&
                double.IsFinite(worldOriginCad.Z)
                    ? new[] { worldOriginCad.X, worldOriginCad.Y, worldOriginCad.Z }
                    : null;

            var registry = new DwgLinkRegistry();
            registry.UpsertLink(new DwgLinkEntry
            {
                TargetOutputPath = mainOutputPath,
                SourceLink = sourceLink,
                WorldOriginCad = originArr,
                Enabled = true
            });
        }
        catch
        {
            // Non-fatal: link registration should never fail an otherwise successful export
        }
    }

    /// <summary>
    /// Synchronous AutoCAD UI refresh entry point. Must run on AutoCAD's main thread.
    /// </summary>
    public static DwgRefreshResult RefreshLinkEntry(
        DwgLinkEntry entry,
        Func<string, string?, string?>? passwordPrompt,
        IProgress<(int Percent, string Status)>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var sw = Stopwatch.StartNew();

        if (Interlocked.CompareExchange(ref _refreshInProgress, 1, 0) != 0)
        {
            return new DwgRefreshResult
            {
                Ok = false,
                TargetOutputPath = entry.TargetOutputPath,
                Message = "Another DWG refresh is already in progress. Please wait and try again."
            };
        }

        try
        {
            var prepared = PrepareRefresh(
                targetOutputPath: entry.TargetOutputPath,
                explicitSourceDwgPath: entry.SourceLink?.MasterDwg?.Path,
                explicitProfile: entry.SourceLink?.ExportProfile,
                explicitFixedOrigin: entry.WorldOriginCad,
                fallbackSourceLink: entry.SourceLink,
                stageOnlyForEncrypted: false,
                passwordPrompt: passwordPrompt);

            if (!prepared.Ok)
            {
                return new DwgRefreshResult
                {
                    Ok = false,
                    WasCancelled = prepared.WasCancelled,
                    TargetOutputPath = entry.TargetOutputPath,
                    Message = prepared.ErrorMessage,
                    ElapsedMs = sw.ElapsedMilliseconds
                };
            }

            var extraction = ExtractFromSourceDwg(
                prepared.SourceDwgPath,
                prepared.Options,
                prepared.PreviousSourceLink,
                progress,
                ct);

            if (!extraction.Ok || extraction.RawScene == null)
            {
                return new DwgRefreshResult
                {
                    Ok = false,
                    TargetOutputPath = prepared.TargetOutputPath,
                    Message = extraction.ErrorMessage,
                    HadUnsavedEdits = extraction.HadUnsavedEdits,
                    ElapsedMs = sw.ElapsedMilliseconds
                };
            }

            progress?.Report((88, "Compiling & updating model while preserving reviews and origin..."));
            var (res, effectiveSourceLink) = ExportMainThreadPreservingFederatedLayers(
                extraction.RawScene,
                prepared.Options,
                prepared.TargetOutputPath,
                prepared.SourceDwgPath,
                prepared.KnownHasFederatedLayers);
            UpdateRegistryAfterRefresh(entry.TargetOutputPath, res.MainOutputPath, effectiveSourceLink, res.WorldOriginCad);

            sw.Stop();
            return new DwgRefreshResult
            {
                Ok = true,
                Message = BuildSuccessMessage(res, prepared.Options.EncryptionPassword != null, extraction.HadUnsavedEdits),
                TargetOutputPath = res.MainOutputPath,
                NewExportId = res.ExportId,
                NewSourceLink = effectiveSourceLink,
                TotalComponents = res.TotalComponents,
                TotalTriangles = res.TotalTriangles,
                ElapsedMs = sw.ElapsedMilliseconds,
                HadUnsavedEdits = extraction.HadUnsavedEdits
            };
        }
        catch (OperationCanceledException)
        {
            return new DwgRefreshResult
            {
                Ok = false,
                WasCancelled = true,
                TargetOutputPath = entry.TargetOutputPath,
                Message = "Refresh cancelled.",
                ElapsedMs = sw.ElapsedMilliseconds
            };
        }
        catch (System.Exception ex)
        {
            return new DwgRefreshResult
            {
                Ok = false,
                TargetOutputPath = entry.TargetOutputPath,
                Message = ex.Message,
                ElapsedMs = sw.ElapsedMilliseconds
            };
        }
        finally
        {
            Interlocked.Exchange(ref _refreshInProgress, 0);
        }
    }

    /// <summary>
    /// Async AutoCAD WPF UI refresh entry point: executes AutoCAD extraction strictly on AutoCAD's main thread,
    /// then offloads pure-C# compilation & packaging to a background thread so the dialog stays responsive.
    /// </summary>
    public static async Task<DwgRefreshResult> RefreshLinkEntryAsync(
        DwgLinkEntry entry,
        Func<string, string?, string?>? passwordPrompt,
        IProgress<(int Percent, string Status)>? progress = null,
        Action<bool>? setIndeterminate = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var sw = Stopwatch.StartNew();

        if (Interlocked.CompareExchange(ref _refreshInProgress, 1, 0) != 0)
        {
            return new DwgRefreshResult
            {
                Ok = false,
                TargetOutputPath = entry.TargetOutputPath,
                Message = "Another DWG refresh is already in progress. Please wait and try again."
            };
        }

        try
        {
            var prepared = PrepareRefresh(
                targetOutputPath: entry.TargetOutputPath,
                explicitSourceDwgPath: entry.SourceLink?.MasterDwg?.Path,
                explicitProfile: entry.SourceLink?.ExportProfile,
                explicitFixedOrigin: entry.WorldOriginCad,
                fallbackSourceLink: entry.SourceLink,
                stageOnlyForEncrypted: false,
                passwordPrompt: passwordPrompt);

            if (!prepared.Ok)
            {
                return new DwgRefreshResult
                {
                    Ok = false,
                    WasCancelled = prepared.WasCancelled,
                    TargetOutputPath = entry.TargetOutputPath,
                    Message = prepared.ErrorMessage,
                    ElapsedMs = sw.ElapsedMilliseconds
                };
            }

            var extraction = ExtractFromSourceDwg(
                prepared.SourceDwgPath,
                prepared.Options,
                prepared.PreviousSourceLink,
                progress,
                ct);

            if (!extraction.Ok || extraction.RawScene == null)
            {
                return new DwgRefreshResult
                {
                    Ok = false,
                    TargetOutputPath = prepared.TargetOutputPath,
                    Message = extraction.ErrorMessage,
                    HadUnsavedEdits = extraction.HadUnsavedEdits,
                    ElapsedMs = sw.ElapsedMilliseconds
                };
            }

            progress?.Report((88, prepared.Options.EncryptionPassword != null
                ? $"Compiling & re-encrypting {extraction.RawScene.Components.Count:N0} components (.p3dview AES-256-GCM)..."
                : $"Compiling & updating {extraction.RawScene.Components.Count:N0} components (preserving reviews & origin)..."));
            setIndeterminate?.Invoke(true);

            ExportResult res;
            DwgSourceLinkMetadata? effectiveSourceLink;
            try
            {
                RawSceneData rawToCompile = extraction.RawScene;
                ExportOptions optsToCompile = prepared.Options;
                string targetPath = prepared.TargetOutputPath;
                string sourcePath = prepared.SourceDwgPath;
                bool? knownHasFed = prepared.KnownHasFederatedLayers;
                (res, effectiveSourceLink) = await Task.Run(
                    () => ExportMainThreadPreservingFederatedLayers(rawToCompile, optsToCompile, targetPath, sourcePath, knownHasFed),
                    ct);
            }
            finally
            {
                setIndeterminate?.Invoke(false);
            }

            UpdateRegistryAfterRefresh(entry.TargetOutputPath, res.MainOutputPath, effectiveSourceLink, res.WorldOriginCad);

            sw.Stop();
            return new DwgRefreshResult
            {
                Ok = true,
                Message = BuildSuccessMessage(res, prepared.Options.EncryptionPassword != null, extraction.HadUnsavedEdits),
                TargetOutputPath = res.MainOutputPath,
                NewExportId = res.ExportId,
                NewSourceLink = effectiveSourceLink,
                TotalComponents = res.TotalComponents,
                TotalTriangles = res.TotalTriangles,
                ElapsedMs = sw.ElapsedMilliseconds,
                HadUnsavedEdits = extraction.HadUnsavedEdits
            };
        }
        catch (OperationCanceledException)
        {
            return new DwgRefreshResult
            {
                Ok = false,
                WasCancelled = true,
                TargetOutputPath = entry.TargetOutputPath,
                Message = "Refresh cancelled.",
                ElapsedMs = sw.ElapsedMilliseconds
            };
        }
        catch (System.Exception ex)
        {
            return new DwgRefreshResult
            {
                Ok = false,
                TargetOutputPath = entry.TargetOutputPath,
                Message = ex.Message,
                ElapsedMs = sw.ElapsedMilliseconds
            };
        }
        finally
        {
            Interlocked.Exchange(ref _refreshInProgress, 0);
        }
    }

    internal sealed class IpcExtractionStepResult
    {
        public bool Ok { get; init; }
        public string ErrorMessage { get; init; } = string.Empty;
        public string AcadVersion { get; init; } = string.Empty;
        public string TargetOutputPath { get; init; } = string.Empty;
        public string SourceDwgPath { get; init; } = string.Empty;
        public bool? KnownHasFederatedLayers { get; init; }
        public ExportOptions? Options { get; init; }
        public RawSceneData? RawScene { get; init; }
        public bool HadUnsavedEdits { get; init; }
    }

    /// <summary>
    /// Must run on AutoCAD's main STA thread. Returns true when a GUI AutoCAD session with at least
    /// one open drawing needs ExecuteInCommandContextAsync to open a closed DWG read-only without
    /// hitting COM 0x802000C8 (Invalid execution context) inside a WPF Dispatcher callback.
    /// </summary>
    internal static bool NeedsCommandContextForIpcRefresh(DwgRefreshIpcRequest request)
    {
        if (request == null || IsHeadlessConsoleHost())
            return false;

        DocumentCollection? docMgr = AcCoreApp.DocumentManager;
        if (docMgr == null || docMgr.Count == 0)
            return false;

        string? sourceDwgPath = ResolveIpcSourceDwgPath(request);
        if (string.IsNullOrWhiteSpace(sourceDwgPath))
            return false;

        return FindOpenDocumentByPath(SafeFullPath(sourceDwgPath)) is null;
    }

    private static string? ResolveIpcSourceDwgPath(DwgRefreshIpcRequest request)
    {
        if (!string.IsNullOrWhiteSpace(request.SourceDwgPath))
            return request.SourceDwgPath.Trim();

        if (string.IsNullOrWhiteSpace(request.TargetOutputPath))
            return null;

        string normalizedTarget = SafeFullPath(request.TargetOutputPath);
        try
        {
            if (File.Exists(normalizedTarget) || Directory.Exists(normalizedTarget))
            {
                ExistingModelState existing = HtmlPackager.ReadExistingModelState(normalizedTarget, password: null);
                if (!string.IsNullOrWhiteSpace(existing.SourceLink?.MasterDwg?.Path))
                    return existing.SourceLink.MasterDwg.Path.Trim();
            }
        }
        catch { /* ignore */ }

        try
        {
            if (new DwgLinkRegistry().TryGetLink(normalizedTarget, out DwgLinkEntry? regEntry) &&
                !string.IsNullOrWhiteSpace(regEntry?.SourceLink?.MasterDwg?.Path))
            {
                return regEntry.SourceLink.MasterDwg.Path.Trim();
            }
        }
        catch { /* ignore */ }

        return null;
    }

    /// <summary>
    /// Async IPC refresh entry point: executes AutoCAD extraction on AutoCAD's main STA thread
    /// (immediately releasing/closing any temporarily opened DWG), then offloads pure-C# compilation,
    /// compression, and disk output to a background thread so AutoCAD's UI stays responsive.
    /// </summary>
    internal static async Task<DwgRefreshIpcResponse> RefreshFromIpcAsync(
        DwgRefreshIpcRequest request,
        Func<Func<bool, IpcExtractionStepResult>, CancellationToken, Task<IpcExtractionStepResult>> runExtractionOnAcadThreadAsync,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(runExtractionOnAcadThreadAsync);
        var sw = Stopwatch.StartNew();

        if (Interlocked.CompareExchange(ref _refreshInProgress, 1, 0) != 0)
        {
            return new DwgRefreshIpcResponse
            {
                Ok = false,
                AcadVersion = GetAcadVersionString(),
                Message = "Another DWG refresh is already in progress in AutoCAD Plant 3D. Please wait and try again."
            };
        }

        try
        {
            if (string.IsNullOrWhiteSpace(request.TargetOutputPath))
            {
                return new DwgRefreshIpcResponse
                {
                    Ok = false,
                    AcadVersion = GetAcadVersionString(),
                    Message = "TargetOutputPath is required for refresh."
                };
            }

            IpcExtractionStepResult step = await runExtractionOnAcadThreadAsync(
                allowCmdCtxOpen => ExtractForIpcOnMainThread(request, allowCmdCtxOpen),
                ct).ConfigureAwait(false);

            if (!step.Ok || step.RawScene == null || step.Options == null)
            {
                return new DwgRefreshIpcResponse
                {
                    Ok = false,
                    AcadVersion = string.IsNullOrWhiteSpace(step.AcadVersion) ? GetAcadVersionString() : step.AcadVersion,
                    Message = step.ErrorMessage,
                    HadUnsavedEdits = step.HadUnsavedEdits,
                    ElapsedMs = sw.ElapsedMilliseconds
                };
            }

            return await Task.Run(
                () => FinalizeIpcRefresh(request, step, sw),
                ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (System.Exception ex)
        {
            return new DwgRefreshIpcResponse
            {
                Ok = false,
                AcadVersion = GetAcadVersionString(),
                Message = ex.Message,
                ElapsedMs = sw.ElapsedMilliseconds
            };
        }
        finally
        {
            Interlocked.Exchange(ref _refreshInProgress, 0);
        }
    }

    /// <summary>
    /// Synchronous IPC refresh entry point called on AutoCAD's main thread.
    /// When StageOnlyForEncrypted is true, compiles P3DW chunks into a staging file and never touches passwords/keys.
    /// </summary>
    public static DwgRefreshIpcResponse RefreshFromIpc(DwgRefreshIpcRequest request, bool allowCommandContextOpen = false)
    {
        ArgumentNullException.ThrowIfNull(request);
        var sw = Stopwatch.StartNew();

        if (Interlocked.CompareExchange(ref _refreshInProgress, 1, 0) != 0)
        {
            return new DwgRefreshIpcResponse
            {
                Ok = false,
                AcadVersion = GetAcadVersionString(),
                Message = "Another DWG refresh is already in progress in AutoCAD Plant 3D. Please wait and try again."
            };
        }

        try
        {
            if (string.IsNullOrWhiteSpace(request.TargetOutputPath))
            {
                return new DwgRefreshIpcResponse
                {
                    Ok = false,
                    AcadVersion = GetAcadVersionString(),
                    Message = "TargetOutputPath is required for refresh."
                };
            }

            IpcExtractionStepResult step = ExtractForIpcOnMainThread(request, allowCommandContextOpen);
            if (!step.Ok || step.RawScene == null || step.Options == null)
            {
                return new DwgRefreshIpcResponse
                {
                    Ok = false,
                    AcadVersion = string.IsNullOrWhiteSpace(step.AcadVersion) ? GetAcadVersionString() : step.AcadVersion,
                    Message = step.ErrorMessage,
                    HadUnsavedEdits = step.HadUnsavedEdits,
                    ElapsedMs = sw.ElapsedMilliseconds
                };
            }

            return FinalizeIpcRefresh(request, step, sw);
        }
        catch (System.Exception ex)
        {
            return new DwgRefreshIpcResponse
            {
                Ok = false,
                AcadVersion = GetAcadVersionString(),
                Message = ex.Message,
                ElapsedMs = sw.ElapsedMilliseconds
            };
        }
        finally
        {
            Interlocked.Exchange(ref _refreshInProgress, 0);
        }
    }

    private static IpcExtractionStepResult ExtractForIpcOnMainThread(
        DwgRefreshIpcRequest request,
        bool allowCommandContextOpen)
    {
        string acadVersion = GetAcadVersionString();
        var prepared = PrepareRefresh(
            targetOutputPath: request.TargetOutputPath!,
            explicitSourceDwgPath: request.SourceDwgPath,
            explicitProfile: request.ExportProfile,
            explicitFixedOrigin: request.FixedWorldOriginCad,
            fallbackSourceLink: null,
            stageOnlyForEncrypted: request.StageOnlyForEncrypted,
            passwordPrompt: null);

        if (!prepared.Ok)
        {
            return new IpcExtractionStepResult
            {
                Ok = false,
                AcadVersion = acadVersion,
                ErrorMessage = prepared.ErrorMessage
            };
        }

        var extraction = ExtractFromSourceDwg(
            prepared.SourceDwgPath,
            prepared.Options,
            prepared.PreviousSourceLink,
            progress: null,
            CancellationToken.None,
            allowCommandContextOpen);

        if (!extraction.Ok || extraction.RawScene == null)
        {
            return new IpcExtractionStepResult
            {
                Ok = false,
                AcadVersion = acadVersion,
                ErrorMessage = extraction.ErrorMessage,
                HadUnsavedEdits = extraction.HadUnsavedEdits
            };
        }

        return new IpcExtractionStepResult
        {
            Ok = true,
            AcadVersion = acadVersion,
            TargetOutputPath = prepared.TargetOutputPath,
            SourceDwgPath = prepared.SourceDwgPath,
            KnownHasFederatedLayers = prepared.KnownHasFederatedLayers,
            Options = prepared.Options,
            RawScene = extraction.RawScene,
            HadUnsavedEdits = extraction.HadUnsavedEdits
        };
    }

    private static DwgRefreshIpcResponse FinalizeIpcRefresh(
        DwgRefreshIpcRequest request,
        IpcExtractionStepResult step,
        Stopwatch sw)
    {
        RawSceneData rawScene = step.RawScene!;
        ExportOptions options = step.Options!;
        string acadVersion = step.AcadVersion;

        if (request.StageOnlyForEncrypted)
        {
            // Encrypted .p3dview unlocked in Plant3DViewer.exe:
            // compile chunks and write to a current-user staging file — NEVER touch passwords or keys.
            CompiledScene compiled = SceneCompiler.Compile(rawScene, options);
            compiled.ExportId = Guid.NewGuid().ToString("N");
            compiled.SourceLink = rawScene.SourceLink;

            List<byte[]> chunks = P3dwSerializer.WriteChunkedPayloads(
                compiled,
                Math.Max(1024 * 1024, options.ChunkMaxBytes * 2));

            DwgStagingPayload stagingPayload = DwgStagingPayload.CreateFromCompiled(compiled, chunks);
            string stagingFilePath = DwgStagingPayload.WriteToFile(stagingPayload);

            // Do not update DwgLinkRegistry until Plant3DViewer.exe commits the staged file atomically.
            sw.Stop();
            return new DwgRefreshIpcResponse
            {
                Ok = true,
                Message = step.HadUnsavedEdits
                    ? $"Staged {compiled.Components.Count:N0} components from open DWG (contains unsaved edits in AutoCAD)."
                    : $"Staged {compiled.Components.Count:N0} components ({compiled.TotalTriangles:N0} triangles).",
                AcadVersion = acadVersion,
                StagingFilePath = stagingFilePath,
                NewExportId = compiled.ExportId,
                NewSourceLink = compiled.SourceLink,
                TotalComponents = compiled.Components.Count,
                TotalTriangles = compiled.TotalTriangles,
                ElapsedMs = sw.ElapsedMilliseconds,
                HadUnsavedEdits = step.HadUnsavedEdits
            };
        }

        var (res, effectiveSourceLink) = ExportMainThreadPreservingFederatedLayers(
            rawScene,
            options,
            string.IsNullOrWhiteSpace(step.TargetOutputPath) ? request.TargetOutputPath! : step.TargetOutputPath,
            step.SourceDwgPath,
            step.KnownHasFederatedLayers);
        UpdateRegistryAfterRefresh(
            request.TargetOutputPath!,
            res.MainOutputPath,
            effectiveSourceLink,
            res.WorldOriginCad);

        sw.Stop();
        return new DwgRefreshIpcResponse
        {
            Ok = true,
            Message = BuildSuccessMessage(res, encrypted: false, step.HadUnsavedEdits),
            AcadVersion = acadVersion,
            NewExportId = res.ExportId,
            NewSourceLink = effectiveSourceLink,
            TotalComponents = res.TotalComponents,
            TotalTriangles = res.TotalTriangles,
            ElapsedMs = sw.ElapsedMilliseconds,
            HadUnsavedEdits = step.HadUnsavedEdits
        };
    }

    private sealed class PreservedFederatedTargetData
    {
        public List<(P3dViewSourceLayer Layer, List<byte[]> Chunks)> Layers { get; init; } = new();
        public string? ModelTitle { get; init; }
        public double[]? WorldOriginCad { get; init; }
        public string ReviewJson { get; init; } = "{}";
        public long ReviewUpdatedAt { get; init; }
        public int ReviewPinsCount { get; init; }
        public int ReviewViewpointsCount { get; init; }
        public IReadOnlyList<P3dViewAppendedPackage> AppendedPackages { get; init; } = Array.Empty<P3dViewAppendedPackage>();
        public OutputMode ResolvedMode { get; init; }
    }

    /// <summary>
    /// Writes a main-thread refreshed Master/XREF scene to .p3dview, .html, or ChunkedFolder while
    /// preserving any existing federated ("DWG:...") layers on disk bit-for-bit (excluding any federated
    /// DWG now already covered by Master or its attached XREFs). Keeps the common single-scene fast path
    /// untouched when no federated layers exist on disk.
    /// </summary>
    private static (ExportResult Result, DwgSourceLinkMetadata? EffectiveSourceLink)
        ExportMainThreadPreservingFederatedLayers(
            RawSceneData rawScene,
            ExportOptions options,
            string targetOutputPath,
            string sourceDwgPath,
            bool? knownHasFederatedLayers)
    {
        var sw = Stopwatch.StartNew();

        PreservedFederatedTargetData? preserved = TryLoadExistingFederatedLayers(
            targetOutputPath,
            options,
            rawScene.SourceLink,
            sourceDwgPath,
            knownHasFederatedLayers);

        if (preserved == null || preserved.Layers.Count == 0)
        {
            ExportResult fastRes = HtmlPackager.Export(rawScene, options);
            return (fastRes, rawScene.SourceLink);
        }

        if (!options.FixedWorldOriginCad.HasValue && preserved.WorldOriginCad is { Length: 3 })
        {
            options.FixedWorldOriginCad = ToVec3d(preserved.WorldOriginCad);
        }

        CompiledScene compiled = SceneCompiler.Compile(rawScene, options);
        string exportId = Guid.NewGuid().ToString("N");
        compiled.ExportId = exportId;

        DwgFileStamp? masterStamp = rawScene.SourceLink?.MasterDwg;
        string masterPath = FirstNonEmpty(masterStamp?.Path, sourceDwgPath) ?? string.Empty;
        if (masterStamp == null && !string.IsNullOrWhiteSpace(masterPath))
        {
            masterStamp = DwgLinkTracker.CaptureFileStamp(masterPath, Path.GetFileName(masterPath), isXref: false);
        }

        string hostName = !string.IsNullOrWhiteSpace(masterStamp?.Name)
            ? Path.GetFileNameWithoutExtension(masterStamp.Name)
            : (!string.IsNullOrWhiteSpace(masterPath)
                ? Path.GetFileNameWithoutExtension(masterPath)
                : FirstNonEmpty(compiled.ModelTitle, "Master")!);
        if (string.IsNullOrWhiteSpace(hostName))
            hostName = "Master";

        List<DwgFileStamp>? hostChildXrefs = rawScene.SourceLink?.Xrefs is { Count: > 0 }
            ? rawScene.SourceLink.Xrefs
                .Where(x => x != null && !string.IsNullOrWhiteSpace(x.Path))
                .Select(x => new DwgFileStamp(x.Name, x.Path, x.LastWriteUtc, x.FileSizeBytes, isXref: true))
                .ToList()
            : null;

        var hostLayer = new P3dViewSourceLayer
        {
            LayerKey = IncrementalRefreshPlanner.HostLayerKey,
            SourceName = hostName,
            SourceDwgPath = masterPath,
            IsHost = true,
            LastWriteUtc = masterStamp?.LastWriteUtc ?? default,
            FileSizeBytes = masterStamp?.FileSizeBytes ?? 0,
            XrefTransform4x4 = null,
            ChildXrefs = hostChildXrefs is { Count: > 0 } ? hostChildXrefs : null,
            FirstChunkIndex = 0,
            ChunkCount = 0,
            ComponentCount = compiled.Components.Count,
            TriangleCount = compiled.TotalTriangles
        };

        var allLayers = new List<P3dViewSourceLayer>(1 + preserved.Layers.Count) { hostLayer };
        foreach (var item in preserved.Layers)
            allLayers.Add(item.Layer);

        DwgSourceLinkMetadata? updatedSourceLink = options.LinkToSourceDwg
            ? P3dViewContainer.BuildSourceLinkFromLayers(allLayers, rawScene.SourceLink)
            : null;
        if (updatedSourceLink != null && updatedSourceLink.ExportProfile == null)
        {
            updatedSourceLink.ExportProfile = rawScene.SourceLink?.ExportProfile?.Clone()
                ?? DwgExportProfileSnapshot.FromExportOptions(options);
        }

        compiled.SourceLink = updatedSourceLink;

        int targetChunkBytes = preserved.ResolvedMode == OutputMode.SingleHtml
            ? 8 * 1024 * 1024
            : Math.Max(1024 * 1024, options.ChunkMaxBytes * 2);
        List<byte[]> hostChunks = P3dwSerializer.WriteChunkedPayloads(compiled, targetChunkBytes);

        var allChunks = new List<byte[]>(hostChunks.Count + preserved.Layers.Sum(p => p.Chunks.Count));
        hostLayer.FirstChunkIndex = 0;
        hostLayer.ChunkCount = hostChunks.Count;
        allChunks.AddRange(hostChunks);

        foreach (var item in preserved.Layers)
        {
            item.Layer.FirstChunkIndex = allChunks.Count;
            item.Layer.ChunkCount = item.Chunks.Count;
            allChunks.AddRange(item.Chunks);
        }

        int totalComponents = allLayers.Sum(l => l.ComponentCount);
        long totalTriangles = allLayers.Sum(l => l.TriangleCount);

        int insulatedPipes = 0;
        foreach (var p in compiled.Pipes)
        {
            if (p.InsulationRadiusMeters > p.OuterRadiusMeters)
                insulatedPipes++;
        }

        var insulFittingIds = new HashSet<int>();
        foreach (var inst in compiled.InsulationInstances)
            insulFittingIds.Add(inst.CompId);
        foreach (var batch in compiled.InsulationBatches)
        {
            foreach (uint cid in batch.VertexCompIds)
                insulFittingIds.Add((int)cid);
        }

        string modelTitle = FirstNonEmpty(options.ModelTitle, preserved.ModelTitle, compiled.ModelTitle)
            ?? "Plant 3D Model";

        var compiledLayered = new CompiledLayeredScene
        {
            ExportId = exportId,
            ModelTitle = modelTitle,
            SourceUnit = compiled.SourceUnit,
            MetersPerUnit = compiled.MetersPerUnit,
            WorldOriginCad = compiled.WorldOriginCad,
            WorldBBoxCad = compiled.WorldBBoxCad,
            SourceLink = updatedSourceLink,
            AllChunks = allChunks,
            SourceLayers = allLayers,
            TotalComponents = totalComponents,
            TotalTriangles = totalTriangles,
            ParametricPipes = compiled.Pipes.Count,
            InsulatedPipes = insulatedPipes,
            InsulatedFittings = insulFittingIds.Count,
            UniquePrototypes = compiled.Prototypes.Count,
            InstancedParts = compiled.Instances.Count,
            BatchedParts = Math.Max(0, compiled.Components.Count - compiled.Pipes.Count - compiled.Instances.Count),
            TotalBatches = compiled.Batches.Count,
            SkippedProxies = compiled.SkippedProxies
        };
        if (compiled.Warnings is { Count: > 0 })
            compiledLayered.Warnings.AddRange(compiled.Warnings);

        options.Mode = preserved.ResolvedMode;
        options.ModelTitle = modelTitle;
        options.SourceLink = updatedSourceLink;
        if (!string.IsNullOrWhiteSpace(preserved.ReviewJson) &&
            (preserved.ReviewUpdatedAt > options.PreservedReviewUpdatedAt ||
             string.IsNullOrWhiteSpace(options.PreservedReviewJson) ||
             options.PreservedReviewJson == "{}"))
        {
            options.PreservedReviewJson = preserved.ReviewJson;
            options.PreservedReviewUpdatedAt = preserved.ReviewUpdatedAt;
            options.PreservedReviewPinsCount = preserved.ReviewPinsCount;
            options.PreservedReviewViewpointsCount = preserved.ReviewViewpointsCount;
        }
        if (preserved.AppendedPackages is { Count: > 0 })
        {
            options.PreservedAppendedPackages = preserved.AppendedPackages;
        }

        ExportResult layeredRes = HtmlPackager.ExportCompiledLayered(compiledLayered, options, sw);
        rawScene.SourceLink = updatedSourceLink;
        return (layeredRes, updatedSourceLink);
    }

    private static PreservedFederatedTargetData? TryLoadExistingFederatedLayers(
        string targetOutputPath,
        ExportOptions options,
        DwgSourceLinkMetadata? refreshedSourceLink,
        string? refreshedMasterDwgPath,
        bool? knownHasFederatedLayers)
    {
        if (options.Mode == OutputMode.AreaPackage || string.IsNullOrWhiteSpace(targetOutputPath))
            return null;

        string normalizedTarget = SafeFullPath(targetOutputPath);
        var coveredPaths = BuildCoveredSourcePaths(refreshedSourceLink, refreshedMasterDwgPath);

        if (options.Mode == OutputMode.DesktopPackage)
        {
            string p3dPath = normalizedTarget.EndsWith(".p3dview", StringComparison.OrdinalIgnoreCase)
                ? normalizedTarget
                : normalizedTarget + ".p3dview";
            if (!File.Exists(p3dPath))
                return null;

            P3dViewManifest manifest = P3dViewContainer.ReadManifest(p3dPath);
            if (!HasPreservableFederatedLayers(manifest.SourceLayers, coveredPaths))
                return null;

            P3dViewOpenResult? opened = null;
            try
            {
                string? pwd = manifest.Encrypted ? options.EncryptionPassword : null;
                opened = P3dViewContainer.OpenFull(p3dPath, string.IsNullOrEmpty(pwd) ? null : pwd);
                return ExtractPreservedFederatedData(opened, OutputMode.DesktopPackage, coveredPaths);
            }
            finally
            {
                if (opened != null)
                    P3dViewContainer.ZeroKey(opened.DerivedKey);
            }
        }

        if (options.Mode is OutputMode.SingleHtml or OutputMode.ChunkedFolder)
        {
            if (knownHasFederatedLayers == false)
                return null;

            string htmlInspectPath = normalizedTarget;
            if (Directory.Exists(htmlInspectPath))
            {
                string idx = Path.Combine(htmlInspectPath, "index.html");
                if (File.Exists(idx))
                    htmlInspectPath = idx;
            }
            else if (options.Mode == OutputMode.SingleHtml &&
                     !htmlInspectPath.EndsWith(".html", StringComparison.OrdinalIgnoreCase) &&
                     !htmlInspectPath.EndsWith(".htm", StringComparison.OrdinalIgnoreCase))
            {
                string withExt = htmlInspectPath + ".html";
                if (File.Exists(withExt))
                    htmlInspectPath = withExt;
            }

            if (!File.Exists(htmlInspectPath))
                return null;

            P3dViewOpenResult opened = P3dViewContainer.ExtractFromLegacyHtml(htmlInspectPath);
            if (!HasPreservableFederatedLayers(opened.Manifest.SourceLayers, coveredPaths))
                return null;

            OutputMode resolvedHtmlMode = string.Equals(opened.SourceFormat, "html-chunked", StringComparison.OrdinalIgnoreCase)
                ? OutputMode.ChunkedFolder
                : OutputMode.SingleHtml;
            return ExtractPreservedFederatedData(opened, resolvedHtmlMode, coveredPaths);
        }

        return null;
    }

    private static HashSet<string> BuildCoveredSourcePaths(
        DwgSourceLinkMetadata? refreshedSourceLink,
        string? refreshedMasterDwgPath)
    {
        var covered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(refreshedMasterDwgPath))
            covered.Add(NormalizePathKey(refreshedMasterDwgPath));

        if (refreshedSourceLink != null)
        {
            if (refreshedSourceLink.MasterDwg != null && !string.IsNullOrWhiteSpace(refreshedSourceLink.MasterDwg.Path))
                covered.Add(NormalizePathKey(refreshedSourceLink.MasterDwg.Path));

            if (refreshedSourceLink.Xrefs != null)
            {
                foreach (var xref in refreshedSourceLink.Xrefs)
                {
                    if (xref != null && !string.IsNullOrWhiteSpace(xref.Path))
                        covered.Add(NormalizePathKey(xref.Path));
                }
            }
        }

        return covered;
    }

    private static bool HasPreservableFederatedLayers(
        IReadOnlyList<P3dViewSourceLayer>? sourceLayers,
        HashSet<string> coveredPaths)
    {
        if (sourceLayers is not { Count: > 0 })
            return false;

        foreach (var layer in sourceLayers)
        {
            if (layer == null || !IncrementalRefreshPlanner.IsFederatedLayer(layer))
                continue;

            string normPath = !string.IsNullOrWhiteSpace(layer.SourceDwgPath)
                ? NormalizePathKey(layer.SourceDwgPath)
                : string.Empty;
            if (!string.IsNullOrEmpty(normPath) && coveredPaths.Contains(normPath))
                continue;

            return true;
        }

        return false;
    }

    private static PreservedFederatedTargetData? ExtractPreservedFederatedData(
        P3dViewOpenResult opened,
        OutputMode resolvedMode,
        HashSet<string> coveredPaths)
    {
        if (opened.Manifest.SourceLayers is not { Count: > 0 })
            return null;

        var preserved = new List<(P3dViewSourceLayer Layer, List<byte[]> Chunks)>();
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var layer in opened.Manifest.SourceLayers)
        {
            if (layer == null || !IncrementalRefreshPlanner.IsFederatedLayer(layer))
                continue;

            string key = layer.LayerKey?.Trim() ?? string.Empty;
            string normPath = !string.IsNullOrWhiteSpace(layer.SourceDwgPath)
                ? NormalizePathKey(layer.SourceDwgPath)
                : string.Empty;

            if (!string.IsNullOrEmpty(normPath) && coveredPaths.Contains(normPath))
                continue;
            if (!string.IsNullOrEmpty(key) && !seenKeys.Add(key))
                continue;
            if (!string.IsNullOrEmpty(normPath) && !seenPaths.Add(normPath))
                continue;

            if (layer.FirstChunkIndex < 0 ||
                layer.ChunkCount < 0 ||
                layer.FirstChunkIndex + layer.ChunkCount > opened.Chunks.Count)
            {
                throw new InvalidDataException(
                    $"Existing federated layer '{layer.LayerKey}' chunk slice [{layer.FirstChunkIndex}..+{layer.ChunkCount}) exceeds existing chunk count ({opened.Chunks.Count}).");
            }

            var slice = new List<byte[]>(layer.ChunkCount);
            for (int k = 0; k < layer.ChunkCount; k++)
                slice.Add(opened.Chunks[layer.FirstChunkIndex + k]);

            preserved.Add((layer.Clone(), slice));
        }

        if (preserved.Count == 0)
            return null;

        return new PreservedFederatedTargetData
        {
            Layers = preserved,
            ModelTitle = opened.Manifest.ModelTitle,
            WorldOriginCad = IsFiniteOrigin(opened.Manifest.WorldOriginCad)
                ? (double[])opened.Manifest.WorldOriginCad!.Clone()
                : null,
            ReviewJson = string.IsNullOrWhiteSpace(opened.ReviewJson) ? "{}" : opened.ReviewJson,
            ReviewUpdatedAt = opened.Manifest.ReviewUpdatedAt,
            ReviewPinsCount = opened.Manifest.ReviewPinsCount,
            ReviewViewpointsCount = opened.Manifest.ReviewViewpointsCount,
            AppendedPackages = opened.AppendedPackages,
            ResolvedMode = resolvedMode
        };
    }

    private sealed class PreparedRefreshContext
    {
        public bool Ok { get; init; }
        public bool WasCancelled { get; init; }
        public string ErrorMessage { get; init; } = string.Empty;
        public string TargetOutputPath { get; init; } = string.Empty;
        public string SourceDwgPath { get; init; } = string.Empty;
        public ExportOptions Options { get; init; } = new();
        public DwgSourceLinkMetadata? PreviousSourceLink { get; init; }
        public bool? KnownHasFederatedLayers { get; init; }
    }

    private sealed class ExtractionOutcome
    {
        public bool Ok { get; init; }
        public string ErrorMessage { get; init; } = string.Empty;
        public RawSceneData? RawScene { get; init; }
        public bool HadUnsavedEdits { get; init; }
    }

    private static PreparedRefreshContext PrepareRefresh(
        string targetOutputPath,
        string? explicitSourceDwgPath,
        DwgExportProfileSnapshot? explicitProfile,
        double[]? explicitFixedOrigin,
        DwgSourceLinkMetadata? fallbackSourceLink,
        bool stageOnlyForEncrypted,
        Func<string, string?, string?>? passwordPrompt)
    {
        string normalizedTarget = SafeFullPath(targetOutputPath);
        DwgLinkEntry? registryEntry = null;
        try
        {
            new DwgLinkRegistry().TryGetLink(normalizedTarget, out registryEntry);
        }
        catch { /* ignore registry read failure */ }

        ExistingModelState? existingState = null;
        string? resolvedPassword = null;

        try
        {
            if (File.Exists(normalizedTarget) || Directory.Exists(normalizedTarget))
            {
                existingState = HtmlPackager.ReadExistingModelState(normalizedTarget, password: null);
            }
        }
        catch (System.Exception ex)
        {
            if (!stageOnlyForEncrypted)
            {
                return new PreparedRefreshContext
                {
                    Ok = false,
                    ErrorMessage = $"Failed to inspect existing model '{Path.GetFileName(normalizedTarget)}': {ex.Message}"
                };
            }
        }

        if (!stageOnlyForEncrypted && existingState is { Exists: true, IsEncrypted: true })
        {
            if (passwordPrompt == null)
            {
                return new PreparedRefreshContext
                {
                    Ok = false,
                    ErrorMessage = "Target .p3dview is AES-256 encrypted. Unlock it in Plant3DViewer.exe for staged refresh or run P3D2HTMLREFRESH in AutoCAD."
                };
            }

            (ExistingModelState? decrypted, string? pwd, bool cancelled, string? err) =
                DecryptExistingModelWithPrompt(normalizedTarget, passwordPrompt);
            if (cancelled)
            {
                return new PreparedRefreshContext
                {
                    Ok = false,
                    WasCancelled = true,
                    ErrorMessage = "Refresh cancelled."
                };
            }
            if (decrypted == null || string.IsNullOrEmpty(pwd))
            {
                return new PreparedRefreshContext
                {
                    Ok = false,
                    ErrorMessage = string.IsNullOrWhiteSpace(err) ? "Could not decrypt encrypted .p3dview." : err
                };
            }

            existingState = decrypted;
            resolvedPassword = pwd;
        }

        string? sourceDwgPath = FirstNonEmpty(
            explicitSourceDwgPath,
            existingState?.SourceLink?.MasterDwg?.Path,
            fallbackSourceLink?.MasterDwg?.Path,
            registryEntry?.SourceLink?.MasterDwg?.Path);

        if (string.IsNullOrWhiteSpace(sourceDwgPath))
        {
            return new PreparedRefreshContext
            {
                Ok = false,
                ErrorMessage = "No source DWG path is recorded for this linked model."
            };
        }

        sourceDwgPath = SafeFullPath(sourceDwgPath);
        Document? openDoc = FindOpenDocumentByPath(sourceDwgPath);
        if (openDoc == null && !File.Exists(sourceDwgPath))
        {
            return new PreparedRefreshContext
            {
                Ok = false,
                ErrorMessage = $"Source DWG file not found: {sourceDwgPath}"
            };
        }

        DwgExportProfileSnapshot profile =
            explicitProfile ??
            existingState?.SourceLink?.ExportProfile ??
            fallbackSourceLink?.ExportProfile ??
            registryEntry?.SourceLink?.ExportProfile ??
            new DwgExportProfileSnapshot
            {
                Mode = existingState?.Exists == true ? existingState.Mode : GuessOutputMode(normalizedTarget),
                Quality = QualityPreset.Balanced,
                IncludeXrefs = true,
                IncludeInsulation = true,
                IncludeFasteners = false,
                IncludeGenericAndProxy = true,
                EnableInstancing = true,
                ModelTitle = Path.GetFileNameWithoutExtension(sourceDwgPath)
            };

        ExportOptions options = profile.ToExportOptions(normalizedTarget);
        if (existingState?.Exists == true)
        {
            options.Mode = existingState.Mode;
        }
        options.LinkToSourceDwg = true;
        options.OpenAfterExport = false;
        options.EncryptionPassword = resolvedPassword;

        Vec3d? fixedOrigin = stageOnlyForEncrypted
            ? (ToVec3d(explicitFixedOrigin) ?? existingState?.WorldOriginCad ?? ToVec3d(registryEntry?.WorldOriginCad))
            : (existingState?.WorldOriginCad ?? ToVec3d(explicitFixedOrigin) ?? ToVec3d(registryEntry?.WorldOriginCad));
        options.FixedWorldOriginCad = fixedOrigin;

        if (!stageOnlyForEncrypted && existingState?.Exists == true)
        {
            options.PreservedReviewJson = existingState.ReviewJson;
            options.PreservedReviewUpdatedAt = existingState.ReviewUpdatedAt;
            options.PreservedReviewPinsCount = existingState.ReviewPinsCount;
            options.PreservedReviewViewpointsCount = existingState.ReviewViewpointsCount;
            options.PreservedAppendedPackages = existingState.AppendedPackages;
        }

        DwgSourceLinkMetadata? previousSourceLink =
            existingState?.SourceLink ?? fallbackSourceLink ?? registryEntry?.SourceLink;

        bool? knownHasFederatedLayers = existingState == null
            ? null
            : (existingState.Exists &&
               existingState.SourceLayers is { Count: > 0 } &&
               existingState.SourceLayers.Any(l => l != null && IncrementalRefreshPlanner.IsFederatedLayer(l)));

        return new PreparedRefreshContext
        {
            Ok = true,
            TargetOutputPath = normalizedTarget,
            SourceDwgPath = sourceDwgPath,
            Options = options,
            PreviousSourceLink = previousSourceLink,
            KnownHasFederatedLayers = knownHasFederatedLayers
        };
    }

    private static ExtractionOutcome ExtractFromSourceDwg(
        string sourceDwgPath,
        ExportOptions options,
        DwgSourceLinkMetadata? previousSourceLink,
        IProgress<(int Percent, string Status)>? progress,
        CancellationToken ct,
        bool allowCommandContextOpen = false)
    {
        Document? openDoc = FindOpenDocumentByPath(sourceDwgPath);
        if (openDoc != null)
        {
            bool hadUnsavedEdits = HasUnsavedEdits(openDoc);
            progress?.Report((5, $"Reading open drawing '{Path.GetFileName(sourceDwgPath)}'..."));

            RawSceneData rawScene;
            Database? prevWorkingDb = HostApplicationServices.WorkingDatabase;
            bool switchedWorkingDb = !ReferenceEquals(prevWorkingDb, openDoc.Database);
            using (openDoc.LockDocument())
            {
                try
                {
                    if (switchedWorkingDb)
                        HostApplicationServices.WorkingDatabase = openDoc.Database;

                    ReloadModifiedXrefsIfNeeded(openDoc.Database, previousSourceLink, progress);
                    rawScene = DrawingTraverser.ExtractScene(openDoc, options, null, progress, ct);
                }
                finally
                {
                    if (switchedWorkingDb && prevWorkingDb != null)
                        HostApplicationServices.WorkingDatabase = prevWorkingDb;
                }
            }

            if (rawScene.Components.Count == 0)
            {
                return new ExtractionOutcome
                {
                    Ok = false,
                    ErrorMessage = "No visible 3D components were found in the source drawing.",
                    HadUnsavedEdits = hadUnsavedEdits
                };
            }

            return new ExtractionOutcome
            {
                Ok = true,
                RawScene = rawScene,
                HadUnsavedEdits = hadUnsavedEdits
            };
        }

        // Unopened DWG: must open strictly read-only in Application Context (or IPC Command Context) and immediately CloseAndDiscard in finally.
        if (!allowCommandContextOpen && !AcCoreApp.DocumentManager.IsApplicationContext)
        {
            return new ExtractionOutcome
            {
                Ok = false,
                ErrorMessage =
                    $"'{Path.GetFileName(sourceDwgPath)}' is not currently open in AutoCAD. " +
                    "To refresh a closed DWG on demand, run P3D2HTMLREFRESH (Refresh Linked on the Ribbon) or open the DWG first."
            };
        }

        if (IsHeadlessConsoleHost())
        {
            return new ExtractionOutcome
            {
                Ok = false,
                ErrorMessage =
                    $"'{Path.GetFileName(sourceDwgPath)}' is not open in this headless AutoCAD Core Console session. " +
                    "Open the drawing in AutoCAD Plant 3D to refresh it."
            };
        }

        return ExtractFromClosedDwgReadOnly(sourceDwgPath, options, progress, ct);
    }

    internal static bool IsHeadlessConsoleHost()
    {
        try
        {
            return AcCoreApp.MainWindow is null || AcCoreApp.MainWindow.Handle == IntPtr.Zero;
        }
        catch
        {
            return true;
        }
    }

    // Keep acmgd.dll (DocumentCollectionExtension / DocumentExtension) out of ExtractFromSourceDwg JIT scope
    // so headless accoreconsole.exe never loads GUI acmgd.dll when refreshing an already-open drawing.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ExtractionOutcome ExtractFromClosedDwgReadOnly(
        string sourceDwgPath,
        ExportOptions options,
        IProgress<(int Percent, string Status)>? progress,
        CancellationToken ct)
    {
        progress?.Report((4, $"Opening '{Path.GetFileName(sourceDwgPath)}' read-only..."));
        Document? prevActiveDoc = null;
        try { prevActiveDoc = AcCoreApp.DocumentManager.MdiActiveDocument; } catch { /* ignore */ }
        Database? prevWorkingDb = HostApplicationServices.WorkingDatabase;
        Document? openedDoc = null;
        try
        {
            openedDoc = DocumentCollectionExtension.Open(AcApp.DocumentManager, sourceDwgPath, forReadOnly: true);
            RawSceneData rawScene;
            using (openedDoc.LockDocument())
            {
                try
                {
                    HostApplicationServices.WorkingDatabase = openedDoc.Database;
                    rawScene = DrawingTraverser.ExtractScene(openedDoc, options, null, progress, ct);
                }
                finally
                {
                    if (prevWorkingDb != null)
                        HostApplicationServices.WorkingDatabase = prevWorkingDb;
                }
            }

            if (rawScene.Components.Count == 0)
            {
                return new ExtractionOutcome
                {
                    Ok = false,
                    ErrorMessage = "No visible 3D components were found in the source drawing."
                };
            }

            return new ExtractionOutcome
            {
                Ok = true,
                RawScene = rawScene,
                HadUnsavedEdits = false
            };
        }
        finally
        {
            if (openedDoc != null)
            {
                try
                {
                    DocumentExtension.CloseAndDiscard(openedDoc);
                }
                catch
                {
                    // Ignore close errors during cleanup
                }
            }

            if (prevActiveDoc != null)
            {
                try
                {
                    if (!prevActiveDoc.IsDisposed &&
                        !ReferenceEquals(AcCoreApp.DocumentManager.MdiActiveDocument, prevActiveDoc))
                    {
                        AcCoreApp.DocumentManager.MdiActiveDocument = prevActiveDoc;
                    }
                }
                catch
                {
                    // Ignore active-tab restore errors if previous document was already closed
                }
            }
        }
    }

    /// <summary>
    /// Reloads ONLY XREF BlockTableRecords whose underlying .dwg files have changed on disk
    /// since the previous export. Skips ReloadXrefs entirely when no tracked XREF changed.
    /// </summary>
    private static void ReloadModifiedXrefsIfNeeded(
        Database db,
        DwgSourceLinkMetadata? previousSourceLink,
        IProgress<(int Percent, string Status)>? progress)
    {
        if (previousSourceLink?.Xrefs is not { Count: > 0 })
            return;

        DwgChangeCheckResult check = DwgLinkTracker.CheckLinkStatus(previousSourceLink);
        var modifiedXrefPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var mod in check.ModifiedFiles)
        {
            if (mod.IsXref && !string.IsNullOrWhiteSpace(mod.Path))
                modifiedXrefPaths.Add(SafeFullPath(mod.Path));
        }

        if (modifiedXrefPaths.Count == 0)
            return;

        var changedIds = new ObjectIdCollection();
        using (Transaction tr = db.TransactionManager.StartTransaction())
        {
            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            foreach (ObjectId btrId in bt)
            {
                if (tr.GetObject(btrId, OpenMode.ForRead) is BlockTableRecord btr &&
                    btr.IsFromExternalReference)
                {
                    string? resolved = DrawingTraverser.TryResolveXrefPath(btr, db);
                    if (!string.IsNullOrWhiteSpace(resolved) &&
                        modifiedXrefPaths.Contains(SafeFullPath(resolved)))
                    {
                        changedIds.Add(btrId);
                    }
                }
            }
            tr.Commit();
        }

        if (changedIds.Count > 0)
        {
            progress?.Report((6, $"Reloading {changedIds.Count} modified XREF(s) before extraction..."));
            try
            {
                db.ReloadXrefs(changedIds);
            }
            catch
            {
                // Proceed with currently loaded XREF graphics if AutoCAD cannot reload a locked XREF
            }
        }
    }

    private static (ExistingModelState? State, string? Password, bool Cancelled, string? Error)
        DecryptExistingModelWithPrompt(string targetPath, Func<string, string?, string?> passwordPrompt)
    {
        string? cachedPwd = TryGetSessionPassword(targetPath);
        if (!string.IsNullOrEmpty(cachedPwd))
        {
            try
            {
                ExistingModelState state = HtmlPackager.ReadExistingModelState(targetPath, cachedPwd);
                return (state, cachedPwd, false, null);
            }
            catch (CryptographicException)
            {
                RemoveSessionPassword(targetPath);
            }
            catch (System.Exception ex)
            {
                return (null, null, false, ex.Message);
            }
        }

        string? lastError = null;
        while (true)
        {
            string? entered = passwordPrompt(targetPath, lastError);
            if (entered == null)
                return (null, null, true, null);

            if (string.IsNullOrWhiteSpace(entered))
            {
                lastError = "Password cannot be empty.";
                continue;
            }

            try
            {
                ExistingModelState state = HtmlPackager.ReadExistingModelState(targetPath, entered);
                SetSessionPassword(targetPath, entered);
                return (state, entered, false, null);
            }
            catch (CryptographicException)
            {
                lastError = "Incorrect password. Please try again.";
            }
            catch (System.Exception ex)
            {
                return (null, null, false, ex.Message);
            }
        }
    }

    private static string? TryGetSessionPassword(string normalizedTargetPath)
    {
        lock (SecretLock)
        {
            if (SessionPasswords.TryGetValue(normalizedTargetPath, out byte[]? bytes) && bytes.Length > 0)
                return Encoding.UTF8.GetString(bytes);
            return null;
        }
    }

    private static void SetSessionPassword(string normalizedTargetPath, string password)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(password);
        lock (SecretLock)
        {
            if (SessionPasswords.TryGetValue(normalizedTargetPath, out byte[]? oldBytes))
                CryptographicOperations.ZeroMemory(oldBytes);
            SessionPasswords[normalizedTargetPath] = bytes;
        }
    }

    private static void RemoveSessionPassword(string normalizedTargetPath)
    {
        lock (SecretLock)
        {
            if (SessionPasswords.TryGetValue(normalizedTargetPath, out byte[]? oldBytes))
            {
                CryptographicOperations.ZeroMemory(oldBytes);
                SessionPasswords.Remove(normalizedTargetPath);
            }
        }
    }

    private static Document? FindOpenDocumentByPath(string normalizedDwgPath)
    {
        try
        {
            foreach (object? obj in AcCoreApp.DocumentManager)
            {
                if (obj is not Document doc) continue;
                string docPath = ResolveDocumentPath(doc);
                if (!string.IsNullOrWhiteSpace(docPath) &&
                    string.Equals(docPath, normalizedDwgPath, StringComparison.OrdinalIgnoreCase))
                {
                    return doc;
                }
            }
        }
        catch
        {
            // Ignore lookup failures
        }
        return null;
    }

    private static string ResolveDocumentPath(Document doc)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(doc.Name) && Path.IsPathRooted(doc.Name))
                return SafeFullPath(doc.Name);
            string dbFile = doc.Database?.Filename ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(dbFile) && Path.IsPathRooted(dbFile))
                return SafeFullPath(dbFile);
            return string.IsNullOrWhiteSpace(doc.Name) ? string.Empty : SafeFullPath(doc.Name);
        }
        catch
        {
            return string.Empty;
        }
    }

    private static bool HasUnsavedEdits(Document doc)
    {
        try
        {
            if (ReferenceEquals(doc, AcCoreApp.DocumentManager.MdiActiveDocument))
            {
                object? dbmod = AcCoreApp.GetSystemVariable("DBMOD");
                return dbmod != null && Convert.ToInt32(dbmod) != 0;
            }
        }
        catch
        {
            // Ignore sysvar read errors
        }
        return false;
    }

    private static void UpdateRegistryAfterRefresh(
        string originalTargetPath,
        string mainOutputPath,
        DwgSourceLinkMetadata? sourceLink,
        Vec3d worldOriginCad)
    {
        try
        {
            string normOrig = SafeFullPath(originalTargetPath);
            string normNew = SafeFullPath(mainOutputPath);
            if (!string.Equals(normOrig, normNew, StringComparison.OrdinalIgnoreCase))
            {
                new DwgLinkRegistry().RemoveLink(normOrig);
            }
            RegisterExportedLink(normNew, sourceLink, worldOriginCad);
        }
        catch
        {
            // Ignore non-fatal registry update errors
        }
    }

    private static string BuildSuccessMessage(ExportResult res, bool encrypted, bool hadUnsavedEdits)
    {
        string sizeStr = res.OutputBytes >= 1024 * 1024
            ? $"{res.OutputBytes / (1024.0 * 1024.0):F2} MB"
            : $"{res.OutputBytes / 1024.0:F1} KB";

        string msg =
            $"Refreshed {res.TotalComponents:N0} components ({res.TotalTriangles:N0} triangles, {sizeStr}) in {res.ElapsedMs / 1000.0:F2}s";
        if (encrypted)
            msg += " [AES-256 Encrypted]";
        if (hadUnsavedEdits)
            msg += " (source DWG has unsaved edits in AutoCAD)";
        return msg;
    }

    private static Vec3d? ToVec3d(double[]? arr)
    {
        if (arr is not { Length: 3 }) return null;
        if (!double.IsFinite(arr[0]) || !double.IsFinite(arr[1]) || !double.IsFinite(arr[2]))
            return null;
        return new Vec3d(arr[0], arr[1], arr[2]);
    }

    private static OutputMode GuessOutputMode(string path)
    {
        string ext = Path.GetExtension(path);
        if (ext.Equals(".p3dview", StringComparison.OrdinalIgnoreCase))
            return OutputMode.DesktopPackage;
        if (ext.Equals(".p3dweb", StringComparison.OrdinalIgnoreCase))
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

    private static string? FirstNonEmpty(params string?[] candidates)
    {
        foreach (string? c in candidates)
        {
            if (!string.IsNullOrWhiteSpace(c))
                return c.Trim();
        }
        return null;
    }

    private static string NormalizePathKey(string path)
    {
        return SafeFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static string SafeFullPath(string path)
    {
        try { return Path.GetFullPath(path.Trim()); }
        catch { return path.Trim(); }
    }
}
