using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Plant3DtoHTML.Core.Geometry;
using Plant3DtoHTML.Core.Links;
using Plant3DtoHTML.Core.Models;
using Plant3DtoHTML.Core.Packaging;
using Plant3DtoHTML.Core.Serialization;

namespace Plant3DtoHTML.Desktop.Services;

public enum DesktopFileKind
{
    None = 0,
    P3dView = 1,
    LegacyHtml = 2,
    AreaPackage = 3
}

public sealed record DesktopModelSnapshot(
    bool HasModel,
    string ExportId,
    string ModelTitle,
    bool IsEncrypted,
    string SourceFileName,
    IReadOnlyList<byte[]> Chunks,
    IReadOnlyList<P3dViewAppendedPackage> AppendedPackages,
    string ReviewJson,
    double[]? WorldOriginCad = null,
    string Unit = "mm")
{
    public static DesktopModelSnapshot Empty { get; } = new(
        HasModel: false,
        ExportId: string.Empty,
        ModelTitle: "Plant 3D Offline Viewer",
        IsEncrypted: false,
        SourceFileName: string.Empty,
        Chunks: Array.Empty<byte[]>(),
        AppendedPackages: Array.Empty<P3dViewAppendedPackage>(),
        ReviewJson: "{}",
        WorldOriginCad: null,
        Unit: "mm");
}

public sealed record DesktopOpenOutcome(
    bool Ok,
    bool Cancelled,
    bool WrongPassword,
    string? ErrorMessage,
    DesktopFileKind FileKind,
    string? FilePath,
    string ExportId,
    string ModelTitle,
    bool IsEncrypted,
    int ChunkCount,
    int AppendedCount);

public sealed class DesktopSaveRequest
{
    public string ReviewJson { get; init; } = "{}";
    public long ReviewUpdatedAt { get; init; }
    public int ReviewPinsCount { get; init; }
    public int ReviewViewpointsCount { get; init; }
    public bool SaveAs { get; init; }
    public string? TargetPath { get; init; }
    public string? NewPassword { get; init; }
    public bool ForceOverwrite { get; init; }
    public IReadOnlyList<P3dViewAppendedPackage>? AppendedPackages { get; init; }
}

public sealed record DesktopSaveResult(
    bool Ok,
    bool Cancelled,
    bool Conflict,
    string? ConflictKind,
    string Message,
    string? SavedPath,
    string? SavedName,
    long UpdatedAt,
    long DiskReviewUpdatedAt = 0,
    int DiskPinsCount = 0,
    int DiskViewpointsCount = 0);

public sealed record DesktopSyncResult(
    string Status, // "updated" | "up-to-date" | "new-model" | "error"
    string? ReviewJson,
    long UpdatedAt,
    string? ExportId,
    string Message,
    bool RequiresPassword = false);

public sealed record DesktopRefreshApplyResult(
    bool Ok,
    string Message,
    string? NewExportId);

public sealed record FileAssociationResult(
    bool Ok,
    string Message,
    string? ExePath);

/// <summary>
/// Pure C# (WPF-free, unit-testable) session host owning the active .p3dview / .html / .p3dweb file,
/// in-memory AES-256 key lifecycle, 0-dialog atomic Save with conflict detection,
/// 10 ms tail-only Sync, and HKCU .p3dview file association registration.
/// </summary>
public sealed partial class DesktopSessionHost : IDisposable
{
    public const string FileExtension = ".p3dview";
    public const string ProgId = "Plant3DViewer.Document";
    private const string EmbeddedReviewScriptId = "p3d-embedded-review-data";

    private readonly object _sync = new();
    private readonly DwgLinkRegistry _linkRegistry;
    private bool _disposed;

    private string? _currentFilePath;
    private DesktopFileKind _currentFileKind = DesktopFileKind.None;
    private bool _isLegacyHtmlChunked;
    private bool _isEncrypted;
    private string _exportId = string.Empty;
    private string _baseDiskExportId = string.Empty;
    private string _modelTitle = "Plant 3D Offline Viewer";
    private string _unit = "mm";
    private int _totalComponents;
    private long _totalTriangles;
    private long _loadedDiskReviewUpdatedAt;
    private long _lastDiskReviewUpdatedAt;
    private int _reviewPinsCount;
    private int _reviewViewpointsCount;
    private byte[]? _derivedKey;
    private byte[]? _salt;
    private int _iterations;
    private DwgSourceLinkMetadata? _sourceLink;
    private List<P3dViewSourceLayer>? _sourceLayers;
    private double[]? _worldOriginCad;
    private List<byte[]> _chunks = new();
    private List<P3dViewAppendedPackage> _appendedPackages = new();
    private bool _appendedDirty;
    private bool _layersDirty;
    private string _reviewJson = "{}";

    public DesktopSessionHost(DwgLinkRegistry? linkRegistry = null)
    {
        _linkRegistry = linkRegistry ?? new DwgLinkRegistry();
    }

    public string? CurrentFilePath { get { lock (_sync) return _currentFilePath; } }
    public DesktopFileKind CurrentFileKind { get { lock (_sync) return _currentFileKind; } }
    public bool IsEncrypted { get { lock (_sync) return _isEncrypted; } }
    public string ExportId { get { lock (_sync) return _exportId; } }
    public string ModelTitle { get { lock (_sync) return _modelTitle; } }
    public long LoadedDiskReviewUpdatedAt { get { lock (_sync) return _loadedDiskReviewUpdatedAt; } }
    public long LastDiskReviewUpdatedAt { get { lock (_sync) return _lastDiskReviewUpdatedAt; } }
    public int ChunkCount { get { lock (_sync) return _chunks.Count; } }
    public int AppendedCount { get { lock (_sync) return _appendedPackages.Count; } }
    public bool HasOpenModel { get { lock (_sync) return _currentFileKind != DesktopFileKind.None && _chunks.Count > 0; } }
    public bool HasUnsavedLayerChanges { get { lock (_sync) return _layersDirty; } }
    public bool HasUnsavedStructuralChanges
    {
        get
        {
            lock (_sync)
            {
                return _layersDirty ||
                       _appendedDirty ||
                       (_currentFileKind != DesktopFileKind.None && _chunks.Count > 0 && string.IsNullOrWhiteSpace(_currentFilePath));
            }
        }
    }
    public DwgSourceLinkMetadata? SourceLink { get { lock (_sync) return _sourceLink; } }
    public IReadOnlyList<P3dViewSourceLayer>? SourceLayers { get { lock (_sync) return CloneSourceLayers(_sourceLayers); } }
    public double[]? WorldOriginCad { get { lock (_sync) return CloneOrigin(_worldOriginCad); } }
    public string Unit { get { lock (_sync) return _unit; } }
    public bool HasLinkedDwg
    {
        get
        {
            lock (_sync)
            {
                return (_sourceLink?.HasAnySourceLink() ?? false) ||
                       (_sourceLayers?.Any(l => !string.IsNullOrWhiteSpace(l.SourceDwgPath)) ?? false);
            }
        }
    }

    public List<DwgFileStamp> GetAppendedSourceStamps()
    {
        P3dViewAppendedPackage[] snapshot;
        lock (_sync)
        {
            if (_appendedPackages.Count == 0)
                return new List<DwgFileStamp>();
            snapshot = _appendedPackages.ToArray();
        }
        return DwgLinkTracker.ExtractAppendedSourceStamps(snapshot);
    }

    public DesktopModelSnapshot GetSnapshot()
    {
        lock (_sync)
        {
            if (_currentFileKind == DesktopFileKind.None)
                return DesktopModelSnapshot.Empty;

            return new DesktopModelSnapshot(
                HasModel: _chunks.Count > 0,
                ExportId: _exportId,
                ModelTitle: _modelTitle,
                IsEncrypted: _isEncrypted,
                SourceFileName: string.IsNullOrEmpty(_currentFilePath) ? string.Empty : Path.GetFileName(_currentFilePath),
                Chunks: _chunks.ToArray(),
                AppendedPackages: _appendedPackages.ToArray(),
                ReviewJson: _reviewJson,
                WorldOriginCad: CloneOrigin(_worldOriginCad),
                Unit: string.IsNullOrWhiteSpace(_unit) ? "mm" : _unit);
        }
    }

    public DesktopOpenOutcome OpenFile(string path, string? password = null)
    {
        return OpenFile(
            path,
            passwordProvider: (_, _) => password,
            maxPasswordAttempts: 1);
    }

    public DesktopOpenOutcome OpenFile(
        string path,
        Func<string, bool, string?>? passwordProvider,
        int maxPasswordAttempts = 5)
    {
        if (string.IsNullOrWhiteSpace(path))
            return FailedOpen("No file path was provided.");

        string fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath))
            return FailedOpen($"File not found: {fullPath}");

        DesktopFileKind kind = DetectFileKind(fullPath);
        try
        {
            return kind switch
            {
                DesktopFileKind.P3dView => OpenP3dViewFile(fullPath, passwordProvider, maxPasswordAttempts),
                DesktopFileKind.LegacyHtml => OpenLegacyHtmlFile(fullPath),
                DesktopFileKind.AreaPackage => OpenAreaPackageFile(fullPath),
                _ => FailedOpen($"Unsupported file format: {Path.GetExtension(fullPath)}")
            };
        }
        catch (Exception ex)
        {
            return FailedOpen($"Failed to open \"{Path.GetFileName(fullPath)}\": {ex.Message}");
        }
    }

    public (int Index, string Title, int ByteLength) AppendAreaPackage(string p3dwebPath)
    {
        if (string.IsNullOrWhiteSpace(p3dwebPath))
            throw new ArgumentException("Area package path is required.", nameof(p3dwebPath));

        string fullPath = Path.GetFullPath(p3dwebPath);
        if (!File.Exists(fullPath))
            throw new FileNotFoundException("Area package file not found.", fullPath);

        P3dViewOpenResult opened = P3dViewContainer.OpenAreaPackage(fullPath);
        byte[] payloadBytes = opened.Chunks.Count > 0
            ? opened.Chunks[0]
            : ReadAllBytesShared(fullPath);
        string title = !string.IsNullOrWhiteSpace(opened.Manifest.ModelTitle)
            ? opened.Manifest.ModelTitle
            : Path.GetFileNameWithoutExtension(fullPath);

        lock (_sync)
        {
            var pkg = new P3dViewAppendedPackage(title, payloadBytes);
            _appendedPackages.Add(pkg);
            _appendedDirty = true;
            int idx = _appendedPackages.Count - 1;
            return (idx, title, payloadBytes.Length);
        }
    }

    public DesktopSaveResult HandleSave(DesktopSaveRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        try
        {
            return HandleSaveCore(request);
        }
        catch (Exception ex)
        {
            return new DesktopSaveResult(
                Ok: false,
                Cancelled: false,
                Conflict: false,
                ConflictKind: null,
                Message: $"Save failed: {ex.Message}",
                SavedPath: null,
                SavedName: string.IsNullOrWhiteSpace(_currentFilePath) ? null : Path.GetFileName(_currentFilePath),
                UpdatedAt: 0);
        }
    }

    private DesktopSaveResult HandleSaveCore(DesktopSaveRequest request)
    {
        lock (_sync)
        {
            if (_currentFileKind == DesktopFileKind.None || _chunks.Count == 0)
            {
                return new DesktopSaveResult(
                    Ok: false,
                    Cancelled: false,
                    Conflict: false,
                    ConflictKind: null,
                    Message: "No model is currently open.",
                    SavedPath: null,
                    SavedName: null,
                    UpdatedAt: 0);
            }

            List<P3dViewAppendedPackage> effectiveAppended = MergeAppendedPackages(request.AppendedPackages, out bool appendedChanged);
            bool writeAppendedSection = _appendedDirty || appendedChanged;
            string normalizedReviewJson = NormalizeReviewJson(request.ReviewJson, out long parsedUpdatedAt, out int parsedPins, out int parsedVps);
            int pinsCount = request.ReviewPinsCount > 0 ? request.ReviewPinsCount : parsedPins;
            int vpsCount = request.ReviewViewpointsCount > 0 ? request.ReviewViewpointsCount : parsedVps;

            bool needsSaveAs = request.SaveAs ||
                               _currentFileKind == DesktopFileKind.AreaPackage ||
                               string.IsNullOrWhiteSpace(_currentFilePath);

            if (needsSaveAs)
            {
                if (string.IsNullOrWhiteSpace(request.TargetPath))
                {
                    return new DesktopSaveResult(
                        Ok: false,
                        Cancelled: true,
                        Conflict: false,
                        ConflictKind: null,
                        Message: "Save As cancelled.",
                        SavedPath: null,
                        SavedName: null,
                        UpdatedAt: 0);
                }

                string targetFullPath = EnsureP3dViewExtension(Path.GetFullPath(request.TargetPath));
                long saveAsTs = ComputeNextTimestamp(request.ReviewUpdatedAt, parsedUpdatedAt, minFloor: 0);
                string saveAsExportId = string.IsNullOrWhiteSpace(_exportId) ? Guid.NewGuid().ToString("N") : _exportId;
                normalizedReviewJson = StampReviewUpdatedAt(normalizedReviewJson, saveAsTs, saveAsExportId);

                var writeInput = new P3dViewWriteInput
                {
                    ExportId = saveAsExportId,
                    ModelTitle = _modelTitle,
                    Unit = _unit,
                    Chunks = _chunks,
                    AppendedPackages = effectiveAppended,
                    ReviewJson = normalizedReviewJson,
                    ReviewUpdatedAt = saveAsTs,
                    ReviewPinsCount = pinsCount,
                    ReviewViewpointsCount = vpsCount,
                    TotalComponents = _totalComponents,
                    TotalTriangles = _totalTriangles,
                    WorldOriginCad = CloneOrigin(_worldOriginCad),
                    SourceLink = _sourceLink,
                    SourceLayers = CloneSourceLayers(_sourceLayers)
                };

                string? pwd = string.IsNullOrEmpty(request.NewPassword) ? null : request.NewPassword;
                P3dViewContainer.Write(targetFullPath, writeInput, pwd, out byte[]? newDerivedKey, out byte[]? newSalt);

                ZeroAndReplaceCryptoState(
                    newDerivedKey,
                    newSalt,
                    pwd is not null ? P3dViewContainer.DefaultPbkdf2Iterations : 0);
                _currentFilePath = targetFullPath;
                _currentFileKind = DesktopFileKind.P3dView;
                _isLegacyHtmlChunked = false;
                _isEncrypted = pwd is not null;
                _exportId = writeInput.ExportId;
                _baseDiskExportId = writeInput.ExportId;
                _layersDirty = false;
                _appendedPackages = effectiveAppended;
                _appendedDirty = false;
                _reviewJson = normalizedReviewJson;
                _loadedDiskReviewUpdatedAt = saveAsTs;
                _lastDiskReviewUpdatedAt = saveAsTs;
                _reviewPinsCount = pinsCount;
                _reviewViewpointsCount = vpsCount;

                UpdateLinkRegistryQuietly(targetFullPath, _sourceLink, _worldOriginCad);

                string savedName = Path.GetFileName(targetFullPath);
                string encNote = _isEncrypted ? " [AES-256 encrypted]" : string.Empty;
                return new DesktopSaveResult(
                    Ok: true,
                    Cancelled: false,
                    Conflict: false,
                    ConflictKind: null,
                    Message: $"Saved \"{savedName}\"{encNote} ({pinsCount} pin(s), {vpsCount} view(s))",
                    SavedPath: targetFullPath,
                    SavedName: savedName,
                    UpdatedAt: saveAsTs);
            }

            // In-place Save (zero Save As dialog!)
            if (_currentFileKind == DesktopFileKind.P3dView)
            {
                return SaveP3dViewInPlace(
                    _currentFilePath!,
                    normalizedReviewJson,
                    request.ReviewUpdatedAt,
                    parsedUpdatedAt,
                    pinsCount,
                    vpsCount,
                    effectiveAppended,
                    writeAppendedSection,
                    request.ForceOverwrite);
            }

            if (_currentFileKind == DesktopFileKind.LegacyHtml)
            {
                return SaveLegacyHtmlInPlace(
                    _currentFilePath!,
                    normalizedReviewJson,
                    request.ReviewUpdatedAt,
                    parsedUpdatedAt,
                    pinsCount,
                    vpsCount,
                    effectiveAppended,
                    writeAppendedSection,
                    request.ForceOverwrite);
            }

            return new DesktopSaveResult(
                Ok: false,
                Cancelled: false,
                Conflict: false,
                ConflictKind: null,
                Message: "Unsupported open file kind for in-place save.",
                SavedPath: null,
                SavedName: null,
                UpdatedAt: 0);
        }
    }

    public DesktopSyncResult HandleSync()
    {
        lock (_sync)
        {
            if (_currentFileKind == DesktopFileKind.None || string.IsNullOrWhiteSpace(_currentFilePath))
            {
                return new DesktopSyncResult("error", null, 0, null, "No model file is currently open.");
            }

            if (!File.Exists(_currentFilePath))
            {
                return new DesktopSyncResult("error", null, 0, _exportId, $"File no longer exists on disk: {_currentFilePath}");
            }

            try
            {
                if (_currentFileKind == DesktopFileKind.P3dView)
                {
                    return SyncP3dViewLocked(_currentFilePath);
                }

                if (_currentFileKind == DesktopFileKind.LegacyHtml)
                {
                    return SyncLegacyHtmlLocked(_currentFilePath);
                }

                if (_currentFileKind == DesktopFileKind.AreaPackage)
                {
                    return SyncAreaPackageLocked(_currentFilePath);
                }

                return new DesktopSyncResult("up-to-date", null, _loadedDiskReviewUpdatedAt, _exportId, "Area package (.p3dweb) does not store embedded review data.");
            }
            catch (CryptographicException ex)
            {
                return new DesktopSyncResult("error", null, 0, _exportId, $"Sync decryption failed (file may have been re-encrypted or modified): {ex.Message}");
            }
            catch (Exception ex)
            {
                return new DesktopSyncResult("error", null, 0, _exportId, $"Sync failed: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Fast passive check (&lt; 1 ms for .p3dview) comparing disk manifest/header state against the currently
    /// loaded model without reloading geometry or decrypting anything.
    /// </summary>
    public (bool HasUpdate, bool IsNewModel, string Summary) CheckDiskModelChanged()
    {
        string? filePath;
        DesktopFileKind kind;
        string expectedDiskExportId;
        long loadedReviewTs;
        int appendedCount;
        int chunkCount;
        bool isEncrypted;
        bool layersDirty;

        lock (_sync)
        {
            filePath = _currentFilePath;
            kind = _currentFileKind;
            expectedDiskExportId = GetExpectedDiskExportIdLocked();
            loadedReviewTs = _loadedDiskReviewUpdatedAt;
            appendedCount = _appendedPackages.Count;
            chunkCount = _chunks.Count;
            isEncrypted = _isEncrypted;
            layersDirty = _layersDirty;
        }

        if (kind == DesktopFileKind.None || string.IsNullOrWhiteSpace(filePath))
            return (false, false, string.Empty);

        try
        {
            if (!File.Exists(filePath))
                return (false, false, string.Empty);

            if (kind == DesktopFileKind.P3dView)
            {
                P3dViewManifest diskManifest = P3dViewContainer.ReadManifest(filePath);

                bool exportChanged =
                    !string.IsNullOrEmpty(diskManifest.ExportId) &&
                    !string.IsNullOrEmpty(expectedDiskExportId) &&
                    !string.Equals(diskManifest.ExportId, expectedDiskExportId, StringComparison.Ordinal);

                if (exportChanged)
                    return (true, true, "Model updated from DWG — Click Sync");

                bool structureChanged =
                    diskManifest.AppendedCount != appendedCount ||
                    (!layersDirty && diskManifest.ChunkCount != chunkCount) ||
                    diskManifest.Encrypted != isEncrypted;

                if (structureChanged)
                    return (true, true, "Model updated on disk — Click Sync");

                if (diskManifest.ReviewUpdatedAt > loadedReviewTs)
                {
                    return (
                        true,
                        false,
                        $"New review comments on disk ({diskManifest.ReviewPinsCount} pin(s), {diskManifest.ReviewViewpointsCount} view(s)) — Click Sync");
                }

                return (false, false, string.Empty);
            }

            if (kind == DesktopFileKind.LegacyHtml)
            {
                string diskHtml = ReadAllTextShared(filePath);
                string diskExportId = ExtractExportIdFromHtml(diskHtml);

                bool exportChanged =
                    !string.IsNullOrEmpty(diskExportId) &&
                    !string.IsNullOrEmpty(expectedDiskExportId) &&
                    !string.Equals(diskExportId, expectedDiskExportId, StringComparison.Ordinal);

                if (exportChanged)
                    return (true, true, "Model updated from DWG — Click Sync");

                int diskAppendedCount = AppendedPkgScriptRegex().Matches(diskHtml).Count;
                if (diskAppendedCount != appendedCount)
                    return (true, true, "Updated appended packages on disk — Click Sync");

                string? diskReviewJson = ExtractEmbeddedReviewJsonFromHtml(diskHtml);
                long diskUpdatedAt = ExtractUpdatedAt(diskReviewJson);
                if (diskUpdatedAt > loadedReviewTs)
                {
                    ExtractCounts(diskReviewJson, out int pins, out int vps);
                    return (true, false, $"New review comments on disk ({pins} pin(s), {vps} view(s)) — Click Sync");
                }

                return (false, false, string.Empty);
            }

            if (kind == DesktopFileKind.AreaPackage)
            {
                byte[] bytes = ReadAllBytesShared(filePath);
                var inspected = P3dwSerializer.InspectChunk(bytes);
                string? diskExportId = inspected.Header?.exportId;

                if (!string.IsNullOrEmpty(diskExportId) &&
                    !string.IsNullOrEmpty(expectedDiskExportId) &&
                    !string.Equals(diskExportId, expectedDiskExportId, StringComparison.Ordinal))
                {
                    return (true, true, "Model updated from DWG — Click Sync");
                }
            }
        }
        catch
        {
            // Swallow transient I/O, partial-write, or disconnected SMB share errors cleanly
        }

        return (false, false, string.Empty);
    }

    /// <summary>
    /// Reads freshly compiled geometry chunks from a local user-ACL staging file produced by AutoCAD Plant 3D,
    /// preserves any federated DWG layers currently loaded in memory, merges with preserved reviews and appended
    /// packages, writes the target .p3dview atomically when clean (using the in-memory derived key + salt if
    /// encrypted, with zero password prompt) or applies strictly in memory when unsaved layer changes exist,
    /// and always deletes the staging file in finally.
    /// </summary>
    public DesktopRefreshApplyResult ApplyRefreshedStagingAtomic(string stagingPath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(stagingPath))
                return new DesktopRefreshApplyResult(false, "Staging file path is empty.", null);

            DwgStagingPayload payload = DwgStagingPayload.ReadFromFile(stagingPath);
            if (payload.Chunks is null || payload.Chunks.Count == 0)
                return new DesktopRefreshApplyResult(false, "Staging file contains no compiled geometry chunks.", null);

            lock (_sync)
            {
                if (_currentFileKind == DesktopFileKind.None || string.IsNullOrWhiteSpace(_currentFilePath))
                    return new DesktopRefreshApplyResult(false, "No model file is currently open.", null);

                if (_currentFileKind != DesktopFileKind.P3dView)
                    return new DesktopRefreshApplyResult(false, "Staged refresh commit is only supported for .p3dview files.", null);

                bool writeToDisk = !_layersDirty;
                if (writeToDisk &&
                    _isEncrypted &&
                    (_derivedKey is not { Length: P3dViewContainer.KeySize } ||
                     _salt is not { Length: P3dViewContainer.SaltSize }))
                {
                    return new DesktopRefreshApplyResult(
                        false,
                        "In-memory encryption key or salt is unavailable for encrypted .p3dview refresh.",
                        null);
                }

                string newExportId = string.IsNullOrWhiteSpace(payload.ExportId)
                    ? Guid.NewGuid().ToString("N")
                    : payload.ExportId.Trim();
                string modelTitle = string.IsNullOrWhiteSpace(payload.ModelTitle) ? _modelTitle : payload.ModelTitle;
                string unit = string.IsNullOrWhiteSpace(payload.Unit) ? _unit : payload.Unit;
                double[]? mergedOrigin = payload.WorldOriginCad is { Length: 3 }
                    ? (double[])payload.WorldOriginCad.Clone()
                    : CloneOrigin(_worldOriginCad);
                DwgSourceLinkMetadata? mergedSourceLink = payload.SourceLink ?? _sourceLink;

                var stagedChunks = new List<byte[]>(payload.Chunks);
                List<P3dViewSourceLayer>? stagedLayers = CloneSourceLayers(payload.SourceLayers);
                int totalComponents = payload.TotalComponents;
                long totalTriangles = payload.TotalTriangles;

                bool hasExistingFederated = _sourceLayers is { Count: > 0 } &&
                    _sourceLayers.Any(l => l is not null && IncrementalRefreshPlanner.IsFederatedLayer(l));
                if (hasExistingFederated)
                {
                    if (stagedLayers is not { Count: > 0 })
                    {
                        DwgFileStamp? masterStamp = payload.SourceLink?.MasterDwg ?? _sourceLink?.MasterDwg;
                        string hostName = !string.IsNullOrWhiteSpace(masterStamp?.Name)
                            ? Path.GetFileNameWithoutExtension(masterStamp.Name)
                            : (!string.IsNullOrWhiteSpace(masterStamp?.Path)
                                ? Path.GetFileNameWithoutExtension(masterStamp.Path)
                                : modelTitle);
                        if (string.IsNullOrWhiteSpace(hostName))
                            hostName = "Master";

                        // Use only payload.SourceLink.Xrefs (never _sourceLink.Xrefs which already includes federated DWGs)
                        List<DwgFileStamp>? childXrefs = payload.SourceLink?.Xrefs is { Count: > 0 }
                            ? payload.SourceLink.Xrefs
                                .Where(x => x is not null && !string.IsNullOrWhiteSpace(x.Path))
                                .Select(x => new DwgFileStamp(x.Name, x.Path, x.LastWriteUtc, x.FileSizeBytes, x.IsXref))
                                .ToList()
                            : null;

                        stagedLayers = new List<P3dViewSourceLayer>
                        {
                            new P3dViewSourceLayer
                            {
                                LayerKey = IncrementalRefreshPlanner.HostLayerKey,
                                SourceName = hostName,
                                SourceDwgPath = masterStamp?.Path ?? string.Empty,
                                IsHost = true,
                                LastWriteUtc = masterStamp?.LastWriteUtc ?? default,
                                FileSizeBytes = masterStamp?.FileSizeBytes ?? 0,
                                ChildXrefs = childXrefs is { Count: > 0 } ? childXrefs : null,
                                FirstChunkIndex = 0,
                                ChunkCount = stagedChunks.Count,
                                ComponentCount = Math.Max(0, payload.TotalComponents),
                                TriangleCount = Math.Max(0L, payload.TotalTriangles)
                            }
                        };
                    }

                    int incomingComps = stagedLayers.Sum(l => l.ComponentCount);
                    long incomingTris = stagedLayers.Sum(l => l.TriangleCount);
                    int preservedCount = PreserveUnlistedFederatedLayers(
                        _chunks,
                        _sourceLayers,
                        stagedChunks,
                        stagedLayers,
                        out int preservedComps,
                        out long preservedTris);
                    if (preservedCount > 0)
                    {
                        totalComponents = (incomingComps > 0 ? incomingComps : payload.TotalComponents) + preservedComps;
                        totalTriangles = (incomingTris > 0 ? incomingTris : payload.TotalTriangles) + preservedTris;
                        DwgSourceLinkMetadata? baseLink = MergeBaseSourceLink(payload.SourceLink, _sourceLink);
                        mergedSourceLink = P3dViewContainer.BuildSourceLinkFromLayers(stagedLayers, baseLink) ?? mergedSourceLink;
                    }
                }

                if (!writeToDisk)
                {
                    _chunks = stagedChunks;
                    _sourceLayers = stagedLayers;
                    _exportId = newExportId;
                    _modelTitle = modelTitle;
                    _unit = unit;
                    _sourceLink = mergedSourceLink;
                    _worldOriginCad = mergedOrigin;
                    _totalComponents = totalComponents;
                    _totalTriangles = totalTriangles;
                    _layersDirty = true;

                    return new DesktopRefreshApplyResult(
                        Ok: true,
                        Message: $"Refreshed \"{Path.GetFileName(_currentFilePath)}\" in memory ({totalComponents:N0} components — unsaved).",
                        NewExportId: newExportId);
                }

                string expectedDiskExportId = GetExpectedDiskExportIdLocked();
                string effectiveReviewJson = _reviewJson;
                long effectiveReviewUpdatedAt = _loadedDiskReviewUpdatedAt;
                ExtractCounts(effectiveReviewJson, out int parsedPins, out int parsedVps);
                int pinsCount = parsedPins > 0 || effectiveReviewJson != "{}" ? parsedPins : _reviewPinsCount;
                int vpsCount = parsedVps > 0 || effectiveReviewJson != "{}" ? parsedVps : _reviewViewpointsCount;

                // Preserve any newer shared-folder reviews saved on disk by a teammate before refreshing
                if (File.Exists(_currentFilePath))
                {
                    try
                    {
                        P3dViewManifest diskManifest = P3dViewContainer.ReadManifest(_currentFilePath);
                        if (diskManifest.Encrypted == _isEncrypted &&
                            string.Equals(diskManifest.ExportId, expectedDiskExportId, StringComparison.Ordinal) &&
                            diskManifest.ReviewUpdatedAt > _loadedDiskReviewUpdatedAt)
                        {
                            P3dViewReviewReadResult fresher = P3dViewContainer.ReadReviewOnly(
                                _currentFilePath,
                                _isEncrypted ? _derivedKey : null);
                            string diskReview = string.IsNullOrWhiteSpace(fresher.ReviewJson) ? "{}" : fresher.ReviewJson;
                            long diskTs = Math.Max(fresher.ReviewUpdatedAt, ExtractUpdatedAt(diskReview));
                            ExtractCounts(diskReview, out int diskPins, out int diskVps);

                            effectiveReviewJson = diskReview;
                            effectiveReviewUpdatedAt = diskTs;
                            pinsCount = diskPins > 0 || diskReview != "{}" ? diskPins : fresher.ReviewPinsCount;
                            vpsCount = diskVps > 0 || diskReview != "{}" ? diskVps : fresher.ReviewViewpointsCount;
                        }
                    }
                    catch (CryptographicException ex)
                    {
                        return new DesktopRefreshApplyResult(
                            false,
                            $"Cannot refresh in-place because the encrypted file on disk was modified with a different key: {ex.Message}",
                            null);
                    }
                    catch
                    {
                        // If disk manifest cannot be inspected, fall back to in-memory review state
                    }
                }

                var writeInput = new P3dViewWriteInput
                {
                    ExportId = newExportId,
                    ModelTitle = modelTitle,
                    Unit = unit,
                    Chunks = stagedChunks,
                    AppendedPackages = _appendedPackages,
                    ReviewJson = effectiveReviewJson,
                    ReviewUpdatedAt = effectiveReviewUpdatedAt,
                    ReviewPinsCount = pinsCount,
                    ReviewViewpointsCount = vpsCount,
                    TotalComponents = totalComponents,
                    TotalTriangles = totalTriangles,
                    CreatedUtc = string.IsNullOrWhiteSpace(payload.CreatedUtc) ? null : payload.CreatedUtc,
                    WorldOriginCad = mergedOrigin,
                    SourceLink = mergedSourceLink,
                    SourceLayers = stagedLayers
                };

                if (_isEncrypted)
                {
                    int iter = _iterations > 0 ? _iterations : P3dViewContainer.DefaultPbkdf2Iterations;
                    P3dViewContainer.WriteWithDerivedKey(_currentFilePath, writeInput, _derivedKey!, _salt!, iter);
                }
                else
                {
                    P3dViewContainer.Write(_currentFilePath, writeInput, password: null);
                }

                _chunks = stagedChunks;
                _sourceLayers = stagedLayers;
                _exportId = newExportId;
                _baseDiskExportId = newExportId;
                _modelTitle = modelTitle;
                _unit = unit;
                _sourceLink = mergedSourceLink;
                _worldOriginCad = mergedOrigin;
                _totalComponents = totalComponents;
                _totalTriangles = totalTriangles;
                _reviewJson = effectiveReviewJson;
                _loadedDiskReviewUpdatedAt = effectiveReviewUpdatedAt;
                _lastDiskReviewUpdatedAt = Math.Max(_lastDiskReviewUpdatedAt, effectiveReviewUpdatedAt);
                _reviewPinsCount = pinsCount;
                _reviewViewpointsCount = vpsCount;
                _appendedDirty = false;

                UpdateLinkRegistryQuietly(_currentFilePath, mergedSourceLink, mergedOrigin);

                return new DesktopRefreshApplyResult(
                    Ok: true,
                    Message: $"Refreshed \"{Path.GetFileName(_currentFilePath)}\" ({totalComponents:N0} components).",
                    NewExportId: newExportId);
            }
        }
        catch (Exception ex)
        {
            return new DesktopRefreshApplyResult(false, $"Failed to apply refreshed staging data: {ex.Message}", null);
        }
        finally
        {
            DwgStagingPayload.TryDelete(stagingPath);
        }
    }

    /// <summary>
    /// Atomically commits the result of a background out-of-process accoreconsole.exe refresh
    /// (IncrementalXrefsOnly, FullWithLayerReuse, or FullUpgrade) into the active .p3dview (plain or AES-256
    /// encrypted with zero password prompt), legacy .html, or single-chunk .p3dweb while preserving
    /// unchanged layer bytes bit-for-bit, unsaved federated DWG layers, fresher shared-folder teammate reviews,
    /// appended packages, and locked origin. When unsaved layer changes exist (_layersDirty) or no disk file is
    /// attached, updates strictly in memory without overwriting disk until Save.
    /// </summary>
    public DesktopRefreshApplyResult ApplyBackgroundRefreshAtomic(BackgroundRefreshRunResult runResult)
    {
        if (runResult is null)
            return new DesktopRefreshApplyResult(false, "Background refresh result is null.", null);

        if (!runResult.Ok)
        {
            string msg = string.IsNullOrWhiteSpace(runResult.Message)
                ? "Background refresh did not succeed."
                : runResult.Message;
            return new DesktopRefreshApplyResult(false, msg, null);
        }

        if (runResult.WasUpToDate)
        {
            return new DesktopRefreshApplyResult(
                Ok: true,
                Message: string.IsNullOrWhiteSpace(runResult.Message) ? "All linked DWG files are already up to date." : runResult.Message,
                NewExportId: ExportId);
        }

        try
        {
            lock (_sync)
            {
                if (_currentFileKind == DesktopFileKind.None || _chunks.Count == 0)
                    return new DesktopRefreshApplyResult(false, "No model file is currently open.", null);

                bool hasDiskFile = !string.IsNullOrWhiteSpace(_currentFilePath);
                if (!hasDiskFile && _currentFileKind != DesktopFileKind.AreaPackage)
                    return new DesktopRefreshApplyResult(false, "No model file is currently open.", null);

                bool writeToDisk = !_layersDirty && hasDiskFile;

                if (writeToDisk &&
                    _currentFileKind == DesktopFileKind.P3dView &&
                    _isEncrypted &&
                    (_derivedKey is not { Length: P3dViewContainer.KeySize } ||
                     _salt is not { Length: P3dViewContainer.SaltSize }))
                {
                    return new DesktopRefreshApplyResult(
                        false,
                        "In-memory encryption key or salt is unavailable for encrypted .p3dview refresh.",
                        null);
                }

                DwgSourceLinkMetadata? baseSourceLink = MergeBaseSourceLink(runResult.UpdatedSourceLink, _sourceLink);

                List<byte[]> newChunks;
                List<P3dViewSourceLayer> newLayers;
                int totalComponents;
                long totalTriangles;
                DwgSourceLinkMetadata? updatedSourceLink;

                if (runResult.PlanKind == IncrementalRefreshPlanKind.IncrementalXrefsOnly)
                {
                    if (_sourceLayers is not { Count: > 0 })
                        return new DesktopRefreshApplyResult(false, "Current model has no source layer table for incremental splicing.", null);

                    if (runResult.LayerReplacements is not { Count: > 0 })
                        return new DesktopRefreshApplyResult(false, "Background incremental refresh produced no layer replacements.", null);

                    (newChunks, newLayers, totalComponents, totalTriangles, updatedSourceLink) =
                        P3dViewContainer.SpliceLayers(_chunks, _sourceLayers, runResult.LayerReplacements, baseSourceLink);
                }
                else if (runResult.PlanKind == IncrementalRefreshPlanKind.FullWithLayerReuse)
                {
                    if (runResult.OrderedLayers is { Count: > 0 })
                    {
                        (newChunks, newLayers, totalComponents, totalTriangles, updatedSourceLink) =
                            P3dViewContainer.SpliceOrderedLayers(_chunks, _sourceLayers, runResult.OrderedLayers, baseSourceLink);
                    }
                    else if (runResult.FullUpgradeChunks is { Count: > 0 } && runResult.FullUpgradeLayers is { Count: > 0 })
                    {
                        newChunks = new List<byte[]>(runResult.FullUpgradeChunks);
                        newLayers = CloneSourceLayers(runResult.FullUpgradeLayers) ?? new List<P3dViewSourceLayer>();
                        int incomingComps = newLayers.Sum(l => l.ComponentCount);
                        long incomingTris = newLayers.Sum(l => l.TriangleCount);
                        PreserveUnlistedFederatedLayers(_chunks, _sourceLayers, newChunks, newLayers, out int preservedComps, out long preservedTris);
                        totalComponents = (incomingComps > 0 ? incomingComps : runResult.TotalComponents) + preservedComps;
                        totalTriangles = (incomingTris > 0 ? incomingTris : runResult.TotalTriangles) + preservedTris;
                        updatedSourceLink = P3dViewContainer.BuildSourceLinkFromLayers(newLayers, baseSourceLink) ?? baseSourceLink;
                    }
                    else
                    {
                        return new DesktopRefreshApplyResult(false, "Background full refresh with layer reuse produced no layers.", null);
                    }
                }
                else if (runResult.PlanKind == IncrementalRefreshPlanKind.FullUpgrade || runResult.IsFullLayerSet)
                {
                    if (runResult.FullUpgradeChunks is { Count: > 0 } && runResult.FullUpgradeLayers is { Count: > 0 })
                    {
                        newChunks = new List<byte[]>(runResult.FullUpgradeChunks);
                        newLayers = CloneSourceLayers(runResult.FullUpgradeLayers) ?? new List<P3dViewSourceLayer>();
                        int incomingComps = newLayers.Sum(l => l.ComponentCount);
                        long incomingTris = newLayers.Sum(l => l.TriangleCount);
                        PreserveUnlistedFederatedLayers(_chunks, _sourceLayers, newChunks, newLayers, out int preservedComps, out long preservedTris);
                        totalComponents = (incomingComps > 0 ? incomingComps : runResult.TotalComponents) + preservedComps;
                        totalTriangles = (incomingTris > 0 ? incomingTris : runResult.TotalTriangles) + preservedTris;
                        updatedSourceLink = P3dViewContainer.BuildSourceLinkFromLayers(newLayers, baseSourceLink) ?? baseSourceLink;
                    }
                    else if (runResult.OrderedLayers is { Count: > 0 })
                    {
                        (newChunks, newLayers, totalComponents, totalTriangles, updatedSourceLink) =
                            P3dViewContainer.SpliceOrderedLayers(_chunks, _sourceLayers, runResult.OrderedLayers, baseSourceLink);
                    }
                    else
                    {
                        return new DesktopRefreshApplyResult(false, "Background full upgrade produced no compiled geometry layers.", null);
                    }
                }
                else
                {
                    return new DesktopRefreshApplyResult(false, $"Unsupported background refresh plan kind: {runResult.PlanKind}.", null);
                }

                if (newChunks.Count == 0)
                    return new DesktopRefreshApplyResult(false, "Refreshed model contains no compiled geometry chunks.", null);

                string newExportId = !string.IsNullOrWhiteSpace(runResult.ExportId) &&
                                     !string.Equals(runResult.ExportId.Trim(), _exportId, StringComparison.Ordinal)
                    ? runResult.ExportId.Trim()
                    : Guid.NewGuid().ToString("N");
                string modelTitle = string.IsNullOrWhiteSpace(runResult.ModelTitle) ? _modelTitle : runResult.ModelTitle;
                string unit = string.IsNullOrWhiteSpace(runResult.Unit) ? _unit : runResult.Unit;
                double[]? mergedOrigin = IsFiniteOrigin(runResult.WorldOriginCad)
                    ? CloneOrigin(runResult.WorldOriginCad)
                    : CloneOrigin(_worldOriginCad);
                DwgSourceLinkMetadata? mergedSourceLink = MergeBaseSourceLink(updatedSourceLink, baseSourceLink);

                if (!writeToDisk)
                {
                    _chunks = newChunks;
                    _sourceLayers = newLayers.Count > 0 ? newLayers : null;
                    _exportId = newExportId;
                    _modelTitle = modelTitle;
                    _unit = unit;
                    _sourceLink = mergedSourceLink;
                    _worldOriginCad = mergedOrigin;
                    _totalComponents = totalComponents;
                    _totalTriangles = totalTriangles;
                    _layersDirty = true;

                    string memTargetDisplay = hasDiskFile ? Path.GetFileName(_currentFilePath!) : modelTitle;
                    return new DesktopRefreshApplyResult(
                        Ok: true,
                        Message: $"Refreshed \"{memTargetDisplay}\" ({totalComponents:N0} components).",
                        NewExportId: newExportId);
                }

                string expectedDiskExportId = GetExpectedDiskExportIdLocked();
                string effectiveReviewJson = _reviewJson;
                long effectiveReviewUpdatedAt = _loadedDiskReviewUpdatedAt;
                ExtractCounts(effectiveReviewJson, out int parsedPins, out int parsedVps);
                int pinsCount = parsedPins > 0 || effectiveReviewJson != "{}" ? parsedPins : _reviewPinsCount;
                int vpsCount = parsedVps > 0 || effectiveReviewJson != "{}" ? parsedVps : _reviewViewpointsCount;

                if (_currentFileKind == DesktopFileKind.P3dView)
                {
                    // Preserve any newer shared-folder reviews saved on disk by a teammate before committing
                    if (File.Exists(_currentFilePath!))
                    {
                        try
                        {
                            P3dViewManifest diskManifest = P3dViewContainer.ReadManifest(_currentFilePath!);
                            if (diskManifest.Encrypted == _isEncrypted &&
                                string.Equals(diskManifest.ExportId, expectedDiskExportId, StringComparison.Ordinal) &&
                                diskManifest.ReviewUpdatedAt > _loadedDiskReviewUpdatedAt)
                            {
                                P3dViewReviewReadResult fresher = P3dViewContainer.ReadReviewOnly(
                                    _currentFilePath!,
                                    _isEncrypted ? _derivedKey : null);
                                string diskReview = string.IsNullOrWhiteSpace(fresher.ReviewJson) ? "{}" : fresher.ReviewJson;
                                long diskTs = Math.Max(fresher.ReviewUpdatedAt, ExtractUpdatedAt(diskReview));
                                ExtractCounts(diskReview, out int diskPins, out int diskVps);

                                effectiveReviewJson = diskReview;
                                effectiveReviewUpdatedAt = diskTs;
                                pinsCount = diskPins > 0 || diskReview != "{}" ? diskPins : fresher.ReviewPinsCount;
                                vpsCount = diskVps > 0 || diskReview != "{}" ? diskVps : fresher.ReviewViewpointsCount;
                            }
                        }
                        catch (CryptographicException ex)
                        {
                            return new DesktopRefreshApplyResult(
                                false,
                                $"Cannot refresh in-place because the encrypted file on disk was modified with a different key: {ex.Message}",
                                null);
                        }
                        catch
                        {
                            // If disk manifest cannot be inspected, fall back to in-memory review state
                        }
                    }

                    var writeInput = new P3dViewWriteInput
                    {
                        ExportId = newExportId,
                        ModelTitle = modelTitle,
                        Unit = unit,
                        Chunks = newChunks,
                        AppendedPackages = _appendedPackages,
                        ReviewJson = effectiveReviewJson,
                        ReviewUpdatedAt = effectiveReviewUpdatedAt,
                        ReviewPinsCount = pinsCount,
                        ReviewViewpointsCount = vpsCount,
                        TotalComponents = totalComponents,
                        TotalTriangles = totalTriangles,
                        WorldOriginCad = mergedOrigin,
                        SourceLink = mergedSourceLink,
                        SourceLayers = newLayers
                    };

                    if (_isEncrypted)
                    {
                        int iter = _iterations > 0 ? _iterations : P3dViewContainer.DefaultPbkdf2Iterations;
                        P3dViewContainer.WriteWithDerivedKey(_currentFilePath!, writeInput, _derivedKey!, _salt!, iter);
                    }
                    else
                    {
                        P3dViewContainer.Write(_currentFilePath!, writeInput, password: null);
                    }
                }
                else if (_currentFileKind == DesktopFileKind.LegacyHtml)
                {
                    // Preserve any fresher shared-folder reviews saved on disk in the HTML file before rewriting
                    if (File.Exists(_currentFilePath!))
                    {
                        try
                        {
                            string diskHtml = ReadAllTextShared(_currentFilePath!);
                            string diskExportId = ExtractExportIdFromHtml(diskHtml);
                            if (string.Equals(diskExportId, expectedDiskExportId, StringComparison.Ordinal))
                            {
                                string? diskReviewJson = ExtractEmbeddedReviewJsonFromHtml(diskHtml);
                                long diskTs = ExtractUpdatedAt(diskReviewJson);
                                if (diskTs > _loadedDiskReviewUpdatedAt && !string.IsNullOrWhiteSpace(diskReviewJson))
                                {
                                    ExtractCounts(diskReviewJson, out int diskPins, out int diskVps);
                                    effectiveReviewJson = diskReviewJson;
                                    effectiveReviewUpdatedAt = diskTs;
                                    pinsCount = diskPins;
                                    vpsCount = diskVps;
                                }
                            }
                        }
                        catch
                        {
                            // Fall back to in-memory review state if disk HTML cannot be inspected
                        }
                    }

                    WriteLayeredLegacyHtmlAtomic(
                        _currentFilePath!,
                        _isLegacyHtmlChunked,
                        newExportId,
                        modelTitle,
                        unit,
                        mergedOrigin,
                        mergedSourceLink,
                        newChunks,
                        newLayers,
                        totalComponents,
                        totalTriangles,
                        effectiveReviewJson,
                        effectiveReviewUpdatedAt,
                        pinsCount,
                        vpsCount,
                        _appendedPackages);
                }
                else if (_currentFileKind == DesktopFileKind.AreaPackage)
                {
                    if (newChunks.Count != 1)
                    {
                        return new DesktopRefreshApplyResult(
                            false,
                            "Multi-layer refresh requires saving this area package as .p3dview first (Save As).",
                            null);
                    }

                    WriteAllBytesAtomic(_currentFilePath!, newChunks[0]);
                    newLayers = new List<P3dViewSourceLayer>();
                }
                else
                {
                    return new DesktopRefreshApplyResult(false, "Unsupported file format for background refresh.", null);
                }

                _chunks = newChunks;
                _sourceLayers = newLayers.Count > 0 ? newLayers : null;
                _exportId = newExportId;
                _baseDiskExportId = newExportId;
                _modelTitle = modelTitle;
                _unit = unit;
                _sourceLink = mergedSourceLink;
                _worldOriginCad = mergedOrigin;
                _totalComponents = totalComponents;
                _totalTriangles = totalTriangles;
                _reviewJson = effectiveReviewJson;
                _loadedDiskReviewUpdatedAt = effectiveReviewUpdatedAt;
                _lastDiskReviewUpdatedAt = Math.Max(_lastDiskReviewUpdatedAt, effectiveReviewUpdatedAt);
                _reviewPinsCount = pinsCount;
                _reviewViewpointsCount = vpsCount;
                _appendedDirty = false;

                UpdateLinkRegistryQuietly(_currentFilePath!, mergedSourceLink, mergedOrigin);

                return new DesktopRefreshApplyResult(
                    Ok: true,
                    Message: $"Refreshed \"{Path.GetFileName(_currentFilePath!)}\" ({totalComponents:N0} components).",
                    NewExportId: newExportId);
            }
        }
        catch (Exception ex)
        {
            return new DesktopRefreshApplyResult(false, $"Failed to apply background refresh: {ex.Message}", null);
        }
    }

    /// <summary>
    /// Atomically adds, replaces, and/or removes federated DWG layers strictly in memory.
    /// Case A (no model open): initializes a live unsaved federated session in memory so the user can view
    /// DWG files immediately from the Welcome screen and Save As .p3dview later.
    /// Case B (model already open): preserves locked WorldOriginCad/Unit (0.0 mm drift even when Layer 0 is removed),
    /// keeps the original file on disk untouched until the user saves, marks _layersDirty = true, and detaches
    /// single-chunk .p3dweb paths so Save routes to Save As .p3dview.
    /// </summary>
    public DesktopRefreshApplyResult ApplyFederatedLayerMutationsAtomic(
        IReadOnlyList<LayeredStagingEntry>? addedOrReplacedLayers,
        IReadOnlyCollection<string>? removedLayerKeys,
        double[]? fallbackOriginCad = null,
        string? fallbackUnit = null,
        string? fallbackModelTitle = null,
        DwgExportProfileSnapshot? fallbackProfile = null)
    {
        bool hasAdditions = addedOrReplacedLayers is { Count: > 0 };
        bool hasRemovals = removedLayerKeys is { Count: > 0 };
        if (!hasAdditions && !hasRemovals)
            return new DesktopRefreshApplyResult(false, "No layer additions or removals were specified.", null);

        try
        {
            lock (_sync)
            {
                bool hasOpen = _currentFileKind != DesktopFileKind.None && _chunks.Count > 0;

                // Case A: No model currently open -> initialize a live unsaved federated session in memory
                if (!hasOpen)
                {
                    if (!hasAdditions)
                        return new DesktopRefreshApplyResult(false, "No compiled DWG layers were provided to open.", null);

                    DwgExportProfileSnapshot initialProfile = fallbackProfile is not null
                        ? fallbackProfile.Clone()
                        : new DwgExportProfileSnapshot { IncludeXrefs = false };

                    var seedLink = new DwgSourceLinkMetadata
                    {
                        MasterDwg = null,
                        IsFederated = true,
                        ExportProfile = initialProfile
                    };

                    (List<byte[]> newChunks,
                     List<P3dViewSourceLayer> newLayers,
                     int totalComponents,
                     long totalTriangles,
                     DwgSourceLinkMetadata? updatedSourceLink) =
                        P3dViewContainer.ApplyLayerMutations(
                            Array.Empty<byte[]>(),
                            null,
                            addedOrReplacedLayers,
                            removedLayerKeys,
                            seedLink,
                            0,
                            0,
                            fallbackModelTitle);

                    string resolvedModelTitle = !string.IsNullOrWhiteSpace(fallbackModelTitle)
                        ? fallbackModelTitle.Trim()
                        : (!string.IsNullOrWhiteSpace(initialProfile.ModelTitle)
                            ? initialProfile.ModelTitle.Trim()
                            : (newLayers.Count == 1 && !string.IsNullOrWhiteSpace(newLayers[0].SourceName)
                                ? newLayers[0].SourceName.Trim()
                                : $"Federated Model ({newLayers.Count} DWGs)"));

                    initialProfile.ModelTitle = resolvedModelTitle;
                    if (updatedSourceLink is not null)
                    {
                        updatedSourceLink.IsFederated = true;
                        updatedSourceLink.MasterDwg = null;
                        updatedSourceLink.ExportProfile ??= initialProfile;
                    }

                    double[]? resolvedOrigin = IsFiniteOrigin(fallbackOriginCad)
                        ? CloneOrigin(fallbackOriginCad)
                        : null;
                    string resolvedUnit = !string.IsNullOrWhiteSpace(fallbackUnit) ? fallbackUnit.Trim() : string.Empty;

                    if ((resolvedOrigin is null || string.IsNullOrEmpty(resolvedUnit)) && newChunks.Count > 0)
                    {
                        try
                        {
                            var inspected = P3dwSerializer.InspectChunk(newChunks[0]);
                            if (resolvedOrigin is null && IsFiniteOrigin(inspected.Header?.worldOriginCad))
                                resolvedOrigin = CloneOrigin(inspected.Header!.worldOriginCad);
                            if (string.IsNullOrEmpty(resolvedUnit) && !string.IsNullOrWhiteSpace(inspected.Header?.sourceUnit))
                                resolvedUnit = inspected.Header!.sourceUnit!.Trim();
                        }
                        catch
                        {
                            // Best-effort fallback for synthetic chunks
                        }
                    }

                    if (string.IsNullOrEmpty(resolvedUnit))
                        resolvedUnit = "mm";

                    string newExportId = Guid.NewGuid().ToString("N");
                    ZeroAndReplaceCryptoState(null, null, 0);
                    _currentFileKind = DesktopFileKind.AreaPackage;
                    _currentFilePath = null;
                    _isLegacyHtmlChunked = false;
                    _isEncrypted = false;
                    _exportId = newExportId;
                    _baseDiskExportId = string.Empty;
                    _modelTitle = resolvedModelTitle;
                    _unit = resolvedUnit;
                    _totalComponents = totalComponents;
                    _totalTriangles = totalTriangles;
                    _worldOriginCad = resolvedOrigin;
                    _sourceLink = updatedSourceLink;
                    _sourceLayers = newLayers;
                    _chunks = newChunks;
                    _appendedPackages = new List<P3dViewAppendedPackage>();
                    _appendedDirty = false;
                    _layersDirty = true;
                    _reviewJson = "{}";
                    _loadedDiskReviewUpdatedAt = 0;
                    _lastDiskReviewUpdatedAt = 0;
                    _reviewPinsCount = 0;
                    _reviewViewpointsCount = 0;

                    return new DesktopRefreshApplyResult(
                        Ok: true,
                        Message: $"Opened {newLayers.Count} federated DWG layer{(newLayers.Count == 1 ? "" : "s")} ({totalComponents:N0} components).",
                        NewExportId: newExportId);
                }

                // Case B: Model already open -> apply mutations strictly in memory (never overwrite disk until Save)
                bool hasDiskFile = !string.IsNullOrWhiteSpace(_currentFilePath);

                // Strictly preserve existing locked WorldOriginCad and Unit (0.0 mm drift even if Layer 0 is removed)
                double[]? preservedOrigin = IsFiniteOrigin(_worldOriginCad)
                    ? CloneOrigin(_worldOriginCad)
                    : (IsFiniteOrigin(fallbackOriginCad) ? CloneOrigin(fallbackOriginCad) : null);
                string preservedUnit = !string.IsNullOrWhiteSpace(_unit)
                    ? _unit
                    : (!string.IsNullOrWhiteSpace(fallbackUnit) ? fallbackUnit.Trim() : "mm");

                DwgSourceLinkMetadata? baseSourceLink = _sourceLink;
                if (baseSourceLink is null && fallbackProfile is not null)
                {
                    baseSourceLink = new DwgSourceLinkMetadata
                    {
                        ExportProfile = fallbackProfile.Clone()
                    };
                }
                else if (baseSourceLink is not null && baseSourceLink.ExportProfile is null && fallbackProfile is not null)
                {
                    baseSourceLink = new DwgSourceLinkMetadata
                    {
                        MasterDwg = baseSourceLink.MasterDwg,
                        Xrefs = baseSourceLink.Xrefs,
                        ExportProfile = fallbackProfile.Clone(),
                        LastExportUtc = baseSourceLink.LastExportUtc,
                        IsFederated = baseSourceLink.IsFederated
                    };
                }

                (List<byte[]> mutatedChunks,
                 List<P3dViewSourceLayer> mutatedLayers,
                 int mutatedComponents,
                 long mutatedTriangles,
                 DwgSourceLinkMetadata? mutatedSourceLink) =
                    P3dViewContainer.ApplyLayerMutations(
                        _chunks,
                        _sourceLayers,
                        addedOrReplacedLayers,
                        removedLayerKeys,
                        baseSourceLink,
                        _totalComponents,
                        _totalTriangles,
                        _modelTitle);

                string freshExportId = Guid.NewGuid().ToString("N");

                if (_currentFileKind == DesktopFileKind.AreaPackage && hasDiskFile)
                {
                    // Detach from the single-chunk .p3dweb on disk so Save routes to Save As .p3dview
                    _currentFilePath = null;
                    _baseDiskExportId = string.Empty;
                }

                _chunks = mutatedChunks;
                _sourceLayers = mutatedLayers;
                _exportId = freshExportId;
                _unit = preservedUnit;
                _sourceLink = mutatedSourceLink;
                _worldOriginCad = preservedOrigin;
                _totalComponents = mutatedComponents;
                _totalTriangles = mutatedTriangles;
                _layersDirty = true;

                int addedCount = addedOrReplacedLayers?.Count ?? 0;
                int removedCount = removedLayerKeys?.Count ?? 0;
                string summaryMessage = (addedCount, removedCount) switch
                {
                    (> 0, 0) => $"Added {addedCount} DWG layer{(addedCount == 1 ? "" : "s")} ({mutatedLayers.Count} total, {mutatedComponents:N0} components).",
                    (0, > 0) => $"Removed {removedCount} DWG layer{(removedCount == 1 ? "" : "s")} ({mutatedLayers.Count} remaining, {mutatedComponents:N0} components).",
                    _ => $"Updated federated DWG layers (+{addedCount}, -{removedCount}; {mutatedLayers.Count} total, {mutatedComponents:N0} components)."
                };

                return new DesktopRefreshApplyResult(
                    Ok: true,
                    Message: summaryMessage,
                    NewExportId: freshExportId);
            }
        }
        catch (Exception ex)
        {
            return new DesktopRefreshApplyResult(false, $"Failed to update federated DWG layers: {ex.Message}", null);
        }
    }

    public void CloseSession()
    {
        lock (_sync)
        {
            ZeroAndReplaceCryptoState(null, null, 0);
            _currentFilePath = null;
            _currentFileKind = DesktopFileKind.None;
            _isLegacyHtmlChunked = false;
            _isEncrypted = false;
            _exportId = string.Empty;
            _baseDiskExportId = string.Empty;
            _modelTitle = "Plant 3D Offline Viewer";
            _unit = "mm";
            _totalComponents = 0;
            _totalTriangles = 0;
            _loadedDiskReviewUpdatedAt = 0;
            _lastDiskReviewUpdatedAt = 0;
            _reviewPinsCount = 0;
            _reviewViewpointsCount = 0;
            _sourceLink = null;
            _sourceLayers = null;
            _worldOriginCad = null;
            _chunks = new List<byte[]>();
            _appendedPackages = new List<P3dViewAppendedPackage>();
            _appendedDirty = false;
            _layersDirty = false;
            _reviewJson = "{}";
        }
    }

    /// <summary>
    /// Registers .p3dview double-click file association under HKCU\Software\Classes (no Admin privileges required).
    /// </summary>
    public static FileAssociationResult RegisterFileAssociation(
        string? viewerExePath = null,
        string classesSubKeyPrefix = @"Software\Classes")
    {
        if (!OperatingSystem.IsWindows())
            return new FileAssociationResult(false, "File association registration is only supported on Windows.", null);

        string exePath = string.IsNullOrWhiteSpace(viewerExePath)
            ? (Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "Plant3DViewer.exe"))
            : Path.GetFullPath(viewerExePath);

        if (string.IsNullOrWhiteSpace(exePath))
            return new FileAssociationResult(false, "Unable to locate Plant3DViewer.exe path.", null);

        try
        {
            string extKey = $@"{classesSubKeyPrefix}\{FileExtension}";
            string progKey = $@"{classesSubKeyPrefix}\{ProgId}";
            string iconKey = $@"{progKey}\DefaultIcon";
            string openKey = $@"{progKey}\shell\open";
            string cmdKey = $@"{openKey}\command";

            WriteHkcuStringValue(extKey, null, ProgId);
            WriteHkcuStringValue(extKey, "Content Type", "application/vnd.plant3d.view");
            WriteHkcuStringValue(progKey, null, "Plant 3D Offline Secure Model (.p3dview)");
            WriteHkcuStringValue(iconKey, null, $"\"{exePath}\",0");
            WriteHkcuStringValue(openKey, null, "Open with Plant 3D Offline Viewer");
            WriteHkcuStringValue(cmdKey, null, $"\"{exePath}\" \"%1\"");

            if (string.Equals(classesSubKeyPrefix, @"Software\Classes", StringComparison.OrdinalIgnoreCase))
            {
                SHChangeNotify(SHCNE_ASSOCCHANGED, SHCNF_IDLIST, IntPtr.Zero, IntPtr.Zero);
            }

            return new FileAssociationResult(
                true,
                $"Registered {FileExtension} file association (HKCU) -> \"{exePath}\"",
                exePath);
        }
        catch (Exception ex)
        {
            return new FileAssociationResult(false, $"Failed to register {FileExtension} association: {ex.Message}", exePath);
        }
    }

    public static FileAssociationResult UnregisterFileAssociation(string classesSubKeyPrefix = @"Software\Classes")
    {
        if (!OperatingSystem.IsWindows())
            return new FileAssociationResult(false, "File association unregistration is only supported on Windows.", null);

        try
        {
            DeleteHkcuKeyTree($@"{classesSubKeyPrefix}\{FileExtension}");
            DeleteHkcuKeyTree($@"{classesSubKeyPrefix}\{ProgId}");

            if (string.Equals(classesSubKeyPrefix, @"Software\Classes", StringComparison.OrdinalIgnoreCase))
            {
                SHChangeNotify(SHCNE_ASSOCCHANGED, SHCNF_IDLIST, IntPtr.Zero, IntPtr.Zero);
            }

            return new FileAssociationResult(true, $"Removed {FileExtension} file association from HKCU.", null);
        }
        catch (Exception ex)
        {
            return new FileAssociationResult(false, $"Failed to remove {FileExtension} association: {ex.Message}", null);
        }
    }

    public static string? ReadHkcuDefaultValue(string subKey)
    {
        if (!OperatingSystem.IsWindows())
            return null;

        int openRes = RegOpenKeyExW(HKEY_CURRENT_USER, subKey, 0, KEY_READ, out IntPtr hKey);
        if (openRes != 0)
            return null;

        try
        {
            uint type = 0;
            uint sizeBytes = 0;
            int querySize = RegQueryValueExW(hKey, null, IntPtr.Zero, ref type, IntPtr.Zero, ref sizeBytes);
            if (querySize != 0 || sizeBytes == 0)
                return null;

            IntPtr buffer = Marshal.AllocHGlobal((int)sizeBytes);
            try
            {
                int queryVal = RegQueryValueExW(hKey, null, IntPtr.Zero, ref type, buffer, ref sizeBytes);
                if (queryVal != 0)
                    return null;

                return Marshal.PtrToStringUni(buffer);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        finally
        {
            _ = RegCloseKey(hKey);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        CloseSession();
        _disposed = true;
    }

    private DesktopOpenOutcome OpenP3dViewFile(
        string fullPath,
        Func<string, bool, string?>? passwordProvider,
        int maxPasswordAttempts)
    {
        P3dViewManifest manifest = P3dViewContainer.ReadManifest(fullPath);
        P3dViewOpenResult opened;

        if (!manifest.Encrypted)
        {
            opened = P3dViewContainer.OpenFull(fullPath, password: null);
        }
        else
        {
            if (passwordProvider is null)
            {
                return new DesktopOpenOutcome(
                    Ok: false,
                    Cancelled: false,
                    WrongPassword: true,
                    ErrorMessage: "Password is required to open this encrypted .p3dview file.",
                    FileKind: DesktopFileKind.P3dView,
                    FilePath: fullPath,
                    ExportId: manifest.ExportId ?? string.Empty,
                    ModelTitle: manifest.ModelTitle ?? Path.GetFileNameWithoutExtension(fullPath),
                    IsEncrypted: true,
                    ChunkCount: manifest.ChunkCount,
                    AppendedCount: 0);
            }

            int attempts = Math.Max(1, maxPasswordAttempts);
            P3dViewOpenResult? decrypted = null;
            string fileName = Path.GetFileName(fullPath);

            for (int attempt = 0; attempt < attempts; attempt++)
            {
                string? pwd = passwordProvider(fileName, attempt > 0);
                if (pwd is null)
                {
                    return new DesktopOpenOutcome(
                        Ok: false,
                        Cancelled: true,
                        WrongPassword: false,
                        ErrorMessage: "Open cancelled.",
                        FileKind: DesktopFileKind.P3dView,
                        FilePath: fullPath,
                        ExportId: manifest.ExportId ?? string.Empty,
                        ModelTitle: manifest.ModelTitle ?? Path.GetFileNameWithoutExtension(fullPath),
                        IsEncrypted: true,
                        ChunkCount: manifest.ChunkCount,
                        AppendedCount: 0);
                }

                try
                {
                    decrypted = P3dViewContainer.OpenFull(fullPath, pwd);
                    break;
                }
                catch (CryptographicException)
                {
                    if (attempt + 1 >= attempts)
                    {
                        return new DesktopOpenOutcome(
                            Ok: false,
                            Cancelled: false,
                            WrongPassword: true,
                            ErrorMessage: "Incorrect password or corrupted encrypted file.",
                            FileKind: DesktopFileKind.P3dView,
                            FilePath: fullPath,
                            ExportId: manifest.ExportId ?? string.Empty,
                            ModelTitle: manifest.ModelTitle ?? Path.GetFileNameWithoutExtension(fullPath),
                            IsEncrypted: true,
                            ChunkCount: manifest.ChunkCount,
                            AppendedCount: 0);
                    }
                }
            }

            opened = decrypted!;
        }

        string reviewJson = string.IsNullOrWhiteSpace(opened.ReviewJson) ? "{}" : opened.ReviewJson;
        long loadedTs = Math.Max(opened.Manifest.ReviewUpdatedAt, ExtractUpdatedAt(reviewJson));
        ExtractCounts(reviewJson, out int parsedPins, out int parsedVps);
        var (resolvedSourceLink, resolvedOrigin) = ResolveSourceLinkAndOrigin(fullPath, opened.Manifest, opened.Chunks);

        lock (_sync)
        {
            ZeroAndReplaceCryptoState(
                opened.DerivedKey,
                opened.Salt,
                opened.Manifest.Encrypted
                    ? (opened.Iterations > 0 ? opened.Iterations : P3dViewContainer.DefaultPbkdf2Iterations)
                    : 0);
            _currentFilePath = fullPath;
            _currentFileKind = DesktopFileKind.P3dView;
            _isLegacyHtmlChunked = false;
            _isEncrypted = opened.Manifest.Encrypted;
            _exportId = opened.Manifest.ExportId ?? string.Empty;
            _baseDiskExportId = _exportId;
            _modelTitle = string.IsNullOrWhiteSpace(opened.Manifest.ModelTitle)
                ? Path.GetFileNameWithoutExtension(fullPath)
                : opened.Manifest.ModelTitle;
            _unit = string.IsNullOrWhiteSpace(opened.Manifest.Unit) ? "mm" : opened.Manifest.Unit;
            _totalComponents = opened.Manifest.TotalComponents;
            _totalTriangles = opened.Manifest.TotalTriangles;
            _sourceLink = resolvedSourceLink;
            _sourceLayers = CloneSourceLayers(opened.Manifest.SourceLayers);
            _worldOriginCad = resolvedOrigin;
            _chunks = new List<byte[]>(opened.Chunks);
            _appendedPackages = new List<P3dViewAppendedPackage>(opened.AppendedPackages);
            _appendedDirty = false;
            _layersDirty = false;
            _reviewJson = reviewJson;
            _loadedDiskReviewUpdatedAt = loadedTs;
            _lastDiskReviewUpdatedAt = loadedTs;
            _reviewPinsCount = parsedPins > 0 ? parsedPins : opened.Manifest.ReviewPinsCount;
            _reviewViewpointsCount = parsedVps > 0 ? parsedVps : opened.Manifest.ReviewViewpointsCount;

            return new DesktopOpenOutcome(
                Ok: true,
                Cancelled: false,
                WrongPassword: false,
                ErrorMessage: null,
                FileKind: _currentFileKind,
                FilePath: _currentFilePath,
                ExportId: _exportId,
                ModelTitle: _modelTitle,
                IsEncrypted: _isEncrypted,
                ChunkCount: _chunks.Count,
                AppendedCount: _appendedPackages.Count);
        }
    }

    private DesktopOpenOutcome OpenLegacyHtmlFile(string fullPath)
    {
        P3dViewOpenResult extracted = P3dViewContainer.ExtractFromLegacyHtml(fullPath);
        string reviewJson = string.IsNullOrWhiteSpace(extracted.ReviewJson) ? "{}" : extracted.ReviewJson;
        long loadedTs = Math.Max(extracted.Manifest.ReviewUpdatedAt, ExtractUpdatedAt(reviewJson));
        ExtractCounts(reviewJson, out int parsedPins, out int parsedVps);
        var (resolvedSourceLink, resolvedOrigin) = ResolveSourceLinkAndOrigin(fullPath, extracted.Manifest, extracted.Chunks);

        lock (_sync)
        {
            ZeroAndReplaceCryptoState(null, null, 0);
            _currentFilePath = fullPath;
            _currentFileKind = DesktopFileKind.LegacyHtml;
            _isLegacyHtmlChunked = string.Equals(extracted.SourceFormat, "html-chunked", StringComparison.OrdinalIgnoreCase);
            _isEncrypted = false;
            _exportId = extracted.Manifest.ExportId ?? string.Empty;
            _baseDiskExportId = _exportId;
            _modelTitle = string.IsNullOrWhiteSpace(extracted.Manifest.ModelTitle)
                ? Path.GetFileNameWithoutExtension(fullPath)
                : extracted.Manifest.ModelTitle;
            _unit = string.IsNullOrWhiteSpace(extracted.Manifest.Unit) ? "mm" : extracted.Manifest.Unit;
            _totalComponents = extracted.Manifest.TotalComponents;
            _totalTriangles = extracted.Manifest.TotalTriangles;
            _sourceLink = resolvedSourceLink;
            _sourceLayers = CloneSourceLayers(extracted.Manifest.SourceLayers);
            _worldOriginCad = resolvedOrigin;
            _chunks = new List<byte[]>(extracted.Chunks);
            _appendedPackages = new List<P3dViewAppendedPackage>(extracted.AppendedPackages);
            _appendedDirty = false;
            _layersDirty = false;
            _reviewJson = reviewJson;
            _loadedDiskReviewUpdatedAt = loadedTs;
            _lastDiskReviewUpdatedAt = loadedTs;
            _reviewPinsCount = parsedPins > 0 ? parsedPins : extracted.Manifest.ReviewPinsCount;
            _reviewViewpointsCount = parsedVps > 0 ? parsedVps : extracted.Manifest.ReviewViewpointsCount;

            return new DesktopOpenOutcome(
                Ok: true,
                Cancelled: false,
                WrongPassword: false,
                ErrorMessage: null,
                FileKind: _currentFileKind,
                FilePath: _currentFilePath,
                ExportId: _exportId,
                ModelTitle: _modelTitle,
                IsEncrypted: false,
                ChunkCount: _chunks.Count,
                AppendedCount: _appendedPackages.Count);
        }
    }

    private DesktopOpenOutcome OpenAreaPackageFile(string fullPath)
    {
        P3dViewOpenResult opened = P3dViewContainer.OpenAreaPackage(fullPath);
        var (resolvedSourceLink, resolvedOrigin) = ResolveSourceLinkAndOrigin(fullPath, opened.Manifest, opened.Chunks);

        lock (_sync)
        {
            ZeroAndReplaceCryptoState(null, null, 0);
            _currentFilePath = fullPath;
            _currentFileKind = DesktopFileKind.AreaPackage;
            _isLegacyHtmlChunked = false;
            _isEncrypted = false;
            _exportId = opened.Manifest.ExportId ?? string.Empty;
            _baseDiskExportId = _exportId;
            _modelTitle = string.IsNullOrWhiteSpace(opened.Manifest.ModelTitle)
                ? Path.GetFileNameWithoutExtension(fullPath)
                : opened.Manifest.ModelTitle;
            _unit = string.IsNullOrWhiteSpace(opened.Manifest.Unit) ? "mm" : opened.Manifest.Unit;
            _totalComponents = opened.Manifest.TotalComponents;
            _totalTriangles = opened.Manifest.TotalTriangles;
            _sourceLink = resolvedSourceLink;
            _sourceLayers = null;
            _worldOriginCad = resolvedOrigin;
            _chunks = new List<byte[]>(opened.Chunks);
            _appendedPackages = new List<P3dViewAppendedPackage>();
            _appendedDirty = false;
            _layersDirty = false;
            _reviewJson = "{}";
            _loadedDiskReviewUpdatedAt = 0;
            _lastDiskReviewUpdatedAt = 0;
            _reviewPinsCount = 0;
            _reviewViewpointsCount = 0;

            return new DesktopOpenOutcome(
                Ok: true,
                Cancelled: false,
                WrongPassword: false,
                ErrorMessage: null,
                FileKind: _currentFileKind,
                FilePath: _currentFilePath,
                ExportId: _exportId,
                ModelTitle: _modelTitle,
                IsEncrypted: false,
                ChunkCount: _chunks.Count,
                AppendedCount: 0);
        }
    }

    private DesktopSaveResult SaveP3dViewInPlace(
        string filePath,
        string reviewJson,
        long requestedUpdatedAt,
        long parsedUpdatedAt,
        int pinsCount,
        int vpsCount,
        List<P3dViewAppendedPackage> appendedPackages,
        bool writeAppendedSection,
        bool forceOverwrite)
    {
        string fileName = Path.GetFileName(filePath);
        string expectedDiskExportId = GetExpectedDiskExportIdLocked();

        if (File.Exists(filePath))
        {
            P3dViewManifest diskManifest = P3dViewContainer.ReadManifest(filePath);

            // Never allow in-place overwrite over a foreign export (would corrupt manifest/review parity or fail AAD)
            if (!string.IsNullOrEmpty(expectedDiskExportId) &&
                !string.IsNullOrEmpty(diskManifest.ExportId) &&
                !string.Equals(diskManifest.ExportId, expectedDiskExportId, StringComparison.Ordinal))
            {
                return new DesktopSaveResult(
                    Ok: false,
                    Cancelled: false,
                    Conflict: true,
                    ConflictKind: "export-mismatch",
                    Message: $"Cannot overwrite in-place: \"{fileName}\" on disk belongs to a different Plant 3D export. Click Sync to load the newer model or use Save As to save a separate copy.",
                    SavedPath: null,
                    SavedName: fileName,
                    UpdatedAt: 0,
                    DiskReviewUpdatedAt: diskManifest.ReviewUpdatedAt,
                    DiskPinsCount: diskManifest.ReviewPinsCount,
                    DiskViewpointsCount: diskManifest.ReviewViewpointsCount);
            }

            if (diskManifest.Encrypted != _isEncrypted)
            {
                return new DesktopSaveResult(
                    Ok: false,
                    Cancelled: false,
                    Conflict: true,
                    ConflictKind: "export-mismatch",
                    Message: $"Cannot overwrite in-place: encryption state of \"{fileName}\" changed on disk. Click Sync or use Save As.",
                    SavedPath: null,
                    SavedName: fileName,
                    UpdatedAt: 0,
                    DiskReviewUpdatedAt: diskManifest.ReviewUpdatedAt,
                    DiskPinsCount: diskManifest.ReviewPinsCount,
                    DiskViewpointsCount: diskManifest.ReviewViewpointsCount);
            }

            if (diskManifest.ReviewUpdatedAt > _lastDiskReviewUpdatedAt)
                _lastDiskReviewUpdatedAt = diskManifest.ReviewUpdatedAt;

            if (!forceOverwrite && diskManifest.ReviewUpdatedAt > _loadedDiskReviewUpdatedAt)
            {
                return new DesktopSaveResult(
                    Ok: false,
                    Cancelled: false,
                    Conflict: true,
                    ConflictKind: "review-conflict",
                    Message: $"Conflict: \"{fileName}\" on disk has newer review changes ({diskManifest.ReviewPinsCount} pin(s), {diskManifest.ReviewViewpointsCount} view(s)). Click Sync first or confirm overwrite.",
                    SavedPath: null,
                    SavedName: fileName,
                    UpdatedAt: 0,
                    DiskReviewUpdatedAt: diskManifest.ReviewUpdatedAt,
                    DiskPinsCount: diskManifest.ReviewPinsCount,
                    DiskViewpointsCount: diskManifest.ReviewViewpointsCount);
            }
        }

        long nextTs = ComputeNextTimestamp(requestedUpdatedAt, parsedUpdatedAt, _lastDiskReviewUpdatedAt);

        if (_layersDirty)
        {
            if (_isEncrypted &&
                (_derivedKey is not { Length: P3dViewContainer.KeySize } ||
                 _salt is not { Length: P3dViewContainer.SaltSize }))
            {
                return new DesktopSaveResult(
                    Ok: false,
                    Cancelled: false,
                    Conflict: false,
                    ConflictKind: null,
                    Message: $"In-memory encryption key or salt is unavailable for encrypted \"{fileName}\". Use Save As to write a new copy.",
                    SavedPath: null,
                    SavedName: fileName,
                    UpdatedAt: 0);
            }

            string saveExportId = Guid.NewGuid().ToString("N");
            string stampedFullReviewJson = StampReviewUpdatedAt(reviewJson, nextTs, saveExportId);
            var writeInput = new P3dViewWriteInput
            {
                ExportId = saveExportId,
                ModelTitle = _modelTitle,
                Unit = _unit,
                Chunks = _chunks,
                AppendedPackages = appendedPackages,
                ReviewJson = stampedFullReviewJson,
                ReviewUpdatedAt = nextTs,
                ReviewPinsCount = pinsCount,
                ReviewViewpointsCount = vpsCount,
                TotalComponents = _totalComponents,
                TotalTriangles = _totalTriangles,
                WorldOriginCad = CloneOrigin(_worldOriginCad),
                SourceLink = _sourceLink,
                SourceLayers = CloneSourceLayers(_sourceLayers)
            };

            if (_isEncrypted)
            {
                int iter = _iterations > 0 ? _iterations : P3dViewContainer.DefaultPbkdf2Iterations;
                P3dViewContainer.WriteWithDerivedKey(filePath, writeInput, _derivedKey!, _salt!, iter);
            }
            else
            {
                P3dViewContainer.Write(filePath, writeInput, password: null);
            }

            _exportId = saveExportId;
            _baseDiskExportId = saveExportId;
            _layersDirty = false;
            _appendedPackages = appendedPackages;
            _appendedDirty = false;
            _reviewJson = stampedFullReviewJson;
            _loadedDiskReviewUpdatedAt = nextTs;
            _lastDiskReviewUpdatedAt = nextTs;
            _reviewPinsCount = pinsCount;
            _reviewViewpointsCount = vpsCount;

            UpdateLinkRegistryQuietly(filePath, _sourceLink, _worldOriginCad);

            return new DesktopSaveResult(
                Ok: true,
                Cancelled: false,
                Conflict: false,
                ConflictKind: null,
                Message: $"Saved directly to \"{fileName}\" ({pinsCount} pin(s), {vpsCount} view(s))",
                SavedPath: filePath,
                SavedName: fileName,
                UpdatedAt: nextTs);
        }

        string stampedReviewJson = StampReviewUpdatedAt(reviewJson, nextTs, _exportId);

        if (File.Exists(filePath))
        {
            P3dViewContainer.UpdateReviewAtomic(
                filePath,
                stampedReviewJson,
                nextTs,
                pinsCount,
                vpsCount,
                writeAppendedSection ? appendedPackages : null,
                _derivedKey);
        }
        else
        {
            if (_isEncrypted)
            {
                return new DesktopSaveResult(
                    Ok: false,
                    Cancelled: false,
                    Conflict: false,
                    ConflictKind: null,
                    Message: $"Original encrypted file \"{fileName}\" was moved or deleted. Use Save As to write a new encrypted copy.",
                    SavedPath: null,
                    SavedName: fileName,
                    UpdatedAt: 0);
            }

            P3dViewContainer.Write(
                filePath,
                new P3dViewWriteInput
                {
                    ExportId = _exportId,
                    ModelTitle = _modelTitle,
                    Unit = _unit,
                    Chunks = _chunks,
                    AppendedPackages = appendedPackages,
                    ReviewJson = stampedReviewJson,
                    ReviewUpdatedAt = nextTs,
                    ReviewPinsCount = pinsCount,
                    ReviewViewpointsCount = vpsCount,
                    TotalComponents = _totalComponents,
                    TotalTriangles = _totalTriangles,
                    WorldOriginCad = CloneOrigin(_worldOriginCad),
                    SourceLink = _sourceLink,
                    SourceLayers = CloneSourceLayers(_sourceLayers)
                },
                password: null);

            _baseDiskExportId = _exportId;
        }

        _appendedPackages = appendedPackages;
        _appendedDirty = false;
        _reviewJson = stampedReviewJson;
        _loadedDiskReviewUpdatedAt = nextTs;
        _lastDiskReviewUpdatedAt = nextTs;
        _reviewPinsCount = pinsCount;
        _reviewViewpointsCount = vpsCount;

        return new DesktopSaveResult(
            Ok: true,
            Cancelled: false,
            Conflict: false,
            ConflictKind: null,
            Message: $"Saved directly to \"{fileName}\" ({pinsCount} pin(s), {vpsCount} view(s))",
            SavedPath: filePath,
            SavedName: fileName,
            UpdatedAt: nextTs);
    }

    private DesktopSaveResult SaveLegacyHtmlInPlace(
        string filePath,
        string reviewJson,
        long requestedUpdatedAt,
        long parsedUpdatedAt,
        int pinsCount,
        int vpsCount,
        List<P3dViewAppendedPackage> appendedPackages,
        bool writeAppendedSection,
        bool forceOverwrite)
    {
        string fileName = Path.GetFileName(filePath);
        string expectedDiskExportId = GetExpectedDiskExportIdLocked();
        string? diskHtml = File.Exists(filePath) ? ReadAllTextShared(filePath) : null;

        if (diskHtml is not null)
        {
            string diskExportId = ExtractExportIdFromHtml(diskHtml);
            if (!string.IsNullOrEmpty(expectedDiskExportId) &&
                !string.IsNullOrEmpty(diskExportId) &&
                !string.Equals(diskExportId, expectedDiskExportId, StringComparison.Ordinal))
            {
                return new DesktopSaveResult(
                    Ok: false,
                    Cancelled: false,
                    Conflict: true,
                    ConflictKind: "export-mismatch",
                    Message: $"Cannot overwrite in-place: \"{fileName}\" on disk belongs to a different Plant 3D export. Click Sync to load the newer model or use Save As.",
                    SavedPath: null,
                    SavedName: fileName,
                    UpdatedAt: 0);
            }

            string? diskReviewJson = ExtractEmbeddedReviewJsonFromHtml(diskHtml);
            long diskUpdatedAt = ExtractUpdatedAt(diskReviewJson);
            if (diskUpdatedAt > _lastDiskReviewUpdatedAt)
                _lastDiskReviewUpdatedAt = diskUpdatedAt;

            if (!forceOverwrite && diskUpdatedAt > _loadedDiskReviewUpdatedAt)
            {
                ExtractCounts(diskReviewJson, out int diskPins, out int diskVps);
                return new DesktopSaveResult(
                    Ok: false,
                    Cancelled: false,
                    Conflict: true,
                    ConflictKind: "review-conflict",
                    Message: $"Conflict: \"{fileName}\" on disk has newer review changes ({diskPins} pin(s), {diskVps} view(s)). Click Sync first or confirm overwrite.",
                    SavedPath: null,
                    SavedName: fileName,
                    UpdatedAt: 0,
                    DiskReviewUpdatedAt: diskUpdatedAt,
                    DiskPinsCount: diskPins,
                    DiskViewpointsCount: diskVps);
            }
        }

        long nextTs = ComputeNextTimestamp(requestedUpdatedAt, parsedUpdatedAt, _lastDiskReviewUpdatedAt);

        if (_layersDirty)
        {
            string saveExportId = Guid.NewGuid().ToString("N");
            string stampedFullReviewJson = StampReviewUpdatedAt(reviewJson, nextTs, saveExportId);
            List<P3dViewSourceLayer> layersToWrite = CloneSourceLayers(_sourceLayers) ?? new List<P3dViewSourceLayer>();

            WriteLayeredLegacyHtmlAtomic(
                filePath,
                _isLegacyHtmlChunked,
                saveExportId,
                _modelTitle,
                _unit,
                _worldOriginCad,
                _sourceLink,
                _chunks,
                layersToWrite,
                _totalComponents,
                _totalTriangles,
                stampedFullReviewJson,
                nextTs,
                pinsCount,
                vpsCount,
                appendedPackages);

            _exportId = saveExportId;
            _baseDiskExportId = saveExportId;
            _layersDirty = false;
            _appendedPackages = appendedPackages;
            _appendedDirty = false;
            _reviewJson = stampedFullReviewJson;
            _loadedDiskReviewUpdatedAt = nextTs;
            _lastDiskReviewUpdatedAt = nextTs;
            _reviewPinsCount = pinsCount;
            _reviewViewpointsCount = vpsCount;

            UpdateLinkRegistryQuietly(filePath, _sourceLink, _worldOriginCad);

            return new DesktopSaveResult(
                Ok: true,
                Cancelled: false,
                Conflict: false,
                ConflictKind: null,
                Message: $"Saved directly to \"{fileName}\" ({pinsCount} pin(s), {vpsCount} view(s))",
                SavedPath: filePath,
                SavedName: fileName,
                UpdatedAt: nextTs);
        }

        diskHtml ??= ReadAllTextShared(filePath);
        string stampedReviewJson = StampReviewUpdatedAt(reviewJson, nextTs, _exportId);
        string escapedForScript = EscapeJsonForHtmlScript(stampedReviewJson);

        string updatedHtml = ReplaceEmbeddedReviewInHtml(diskHtml, escapedForScript);
        if (writeAppendedSection)
        {
            updatedHtml = ReplaceEmbeddedAppendedPackagesInHtml(updatedHtml, appendedPackages);
        }
        WriteAllTextAtomic(filePath, updatedHtml);

        _appendedPackages = appendedPackages;
        _appendedDirty = false;
        _reviewJson = stampedReviewJson;
        _loadedDiskReviewUpdatedAt = nextTs;
        _lastDiskReviewUpdatedAt = nextTs;
        _reviewPinsCount = pinsCount;
        _reviewViewpointsCount = vpsCount;

        return new DesktopSaveResult(
            Ok: true,
            Cancelled: false,
            Conflict: false,
            ConflictKind: null,
            Message: $"Saved directly to \"{fileName}\" ({pinsCount} pin(s), {vpsCount} view(s))",
            SavedPath: filePath,
            SavedName: fileName,
            UpdatedAt: nextTs);
    }

    private DesktopSyncResult SyncP3dViewLocked(string filePath)
    {
        P3dViewManifest diskManifest = P3dViewContainer.ReadManifest(filePath);
        string expectedDiskExportId = GetExpectedDiskExportIdLocked();

        bool exportChanged =
            !string.IsNullOrEmpty(diskManifest.ExportId) &&
            !string.IsNullOrEmpty(expectedDiskExportId) &&
            !string.Equals(diskManifest.ExportId, expectedDiskExportId, StringComparison.Ordinal);

        bool structureChanged =
            exportChanged ||
            diskManifest.AppendedCount != _appendedPackages.Count ||
            (!_layersDirty && diskManifest.ChunkCount != _chunks.Count) ||
            diskManifest.Encrypted != _isEncrypted;

        if (structureChanged)
        {
            if (diskManifest.Encrypted)
            {
                return new DesktopSyncResult(
                    Status: "new-model",
                    ReviewJson: null,
                    UpdatedAt: diskManifest.ReviewUpdatedAt,
                    ExportId: diskManifest.ExportId,
                    Message: "Updated encrypted model or appended packages detected on disk. Password is required to reload.",
                    RequiresPassword: true);
            }

            List<LayeredStagingEntry> unsavedFederated = SnapshotUnsavedFederatedLayersLocked();
            double[]? previousOrigin = CloneOrigin(_worldOriginCad);

            // Seamlessly reload the updated unencrypted chunks & appended packages into memory
            P3dViewOpenResult reloaded = P3dViewContainer.OpenFull(filePath, password: null);
            string newReview = string.IsNullOrWhiteSpace(reloaded.ReviewJson) ? "{}" : reloaded.ReviewJson;
            long newTs = Math.Max(reloaded.Manifest.ReviewUpdatedAt, ExtractUpdatedAt(newReview));
            ExtractCounts(newReview, out int reloadedPins, out int reloadedVps);
            var (resolvedSourceLink, resolvedOrigin) = ResolveSourceLinkAndOrigin(filePath, reloaded.Manifest, reloaded.Chunks);

            ZeroAndReplaceCryptoState(null, null, 0);
            _isEncrypted = false;
            _exportId = reloaded.Manifest.ExportId ?? string.Empty;
            _baseDiskExportId = _exportId;
            _modelTitle = string.IsNullOrWhiteSpace(reloaded.Manifest.ModelTitle)
                ? Path.GetFileNameWithoutExtension(filePath)
                : reloaded.Manifest.ModelTitle;
            _unit = string.IsNullOrWhiteSpace(reloaded.Manifest.Unit) ? "mm" : reloaded.Manifest.Unit;
            _totalComponents = reloaded.Manifest.TotalComponents;
            _totalTriangles = reloaded.Manifest.TotalTriangles;
            _sourceLink = resolvedSourceLink;
            _sourceLayers = CloneSourceLayers(reloaded.Manifest.SourceLayers);
            _worldOriginCad = resolvedOrigin ?? previousOrigin;
            _chunks = new List<byte[]>(reloaded.Chunks);
            _appendedPackages = new List<P3dViewAppendedPackage>(reloaded.AppendedPackages);
            _appendedDirty = false;
            _layersDirty = false;
            _reviewJson = newReview;
            _loadedDiskReviewUpdatedAt = newTs;
            _lastDiskReviewUpdatedAt = newTs;
            _reviewPinsCount = reloadedPins > 0 ? reloadedPins : reloaded.Manifest.ReviewPinsCount;
            _reviewViewpointsCount = reloadedVps > 0 ? reloadedVps : reloaded.Manifest.ReviewViewpointsCount;

            bool preservedUnsaved = ReapplyUnsavedFederatedLayersLocked(unsavedFederated);

            string reason = preservedUnsaved
                ? "Newer Plant 3D model export detected on disk — reloading geometry while keeping unsaved appended DWGs."
                : (exportChanged
                    ? "Newer Plant 3D model export detected on disk — reloading geometry while keeping current view."
                    : "Updated appended packages or geometry detected on disk — reloading while keeping current view.");

            return new DesktopSyncResult(
                Status: "new-model",
                ReviewJson: newReview,
                UpdatedAt: newTs,
                ExportId: _exportId,
                Message: reason);
        }

        // Fast ~5-10 ms tail-only read without touching immutable 3D geometry (or unsaved in-memory DWGs)!
        P3dViewReviewReadResult tail = P3dViewContainer.ReadReviewOnly(filePath, _derivedKey);
        string diskReviewJson = string.IsNullOrWhiteSpace(tail.ReviewJson) ? "{}" : tail.ReviewJson;
        long diskUpdatedAt = Math.Max(tail.Manifest.ReviewUpdatedAt, ExtractUpdatedAt(diskReviewJson));

        if (diskUpdatedAt > _lastDiskReviewUpdatedAt)
            _lastDiskReviewUpdatedAt = diskUpdatedAt;

        bool hasUpdate = diskUpdatedAt > _loadedDiskReviewUpdatedAt ||
                         !string.Equals(diskReviewJson, _reviewJson, StringComparison.Ordinal);

        if (!hasUpdate)
        {
            return new DesktopSyncResult(
                Status: "up-to-date",
                ReviewJson: null,
                UpdatedAt: _loadedDiskReviewUpdatedAt,
                ExportId: _exportId,
                Message: "Already up to date with disk.");
        }

        _reviewJson = diskReviewJson;
        _loadedDiskReviewUpdatedAt = diskUpdatedAt;
        _lastDiskReviewUpdatedAt = Math.Max(_lastDiskReviewUpdatedAt, diskUpdatedAt);
        _reviewPinsCount = tail.Manifest.ReviewPinsCount;
        _reviewViewpointsCount = tail.Manifest.ReviewViewpointsCount;

        return new DesktopSyncResult(
            Status: "updated",
            ReviewJson: diskReviewJson,
            UpdatedAt: diskUpdatedAt,
            ExportId: _exportId,
            Message: $"Synced latest review data ({tail.Manifest.ReviewPinsCount} pin(s), {tail.Manifest.ReviewViewpointsCount} view(s)).");
    }

    private DesktopSyncResult SyncLegacyHtmlLocked(string filePath)
    {
        string diskHtml = ReadAllTextShared(filePath);
        string diskExportId = ExtractExportIdFromHtml(diskHtml);
        string expectedDiskExportId = GetExpectedDiskExportIdLocked();

        bool exportChanged =
            !string.IsNullOrEmpty(diskExportId) &&
            !string.IsNullOrEmpty(expectedDiskExportId) &&
            !string.Equals(diskExportId, expectedDiskExportId, StringComparison.Ordinal);

        int diskAppendedCount = AppendedPkgScriptRegex().Matches(diskHtml).Count;
        if (exportChanged || diskAppendedCount != _appendedPackages.Count)
        {
            List<LayeredStagingEntry> unsavedFederated = SnapshotUnsavedFederatedLayersLocked();
            double[]? previousOrigin = CloneOrigin(_worldOriginCad);

            P3dViewOpenResult reloaded = P3dViewContainer.ExtractFromLegacyHtml(filePath);
            string newReview = string.IsNullOrWhiteSpace(reloaded.ReviewJson) ? "{}" : reloaded.ReviewJson;
            long newTs = Math.Max(reloaded.Manifest.ReviewUpdatedAt, ExtractUpdatedAt(newReview));
            ExtractCounts(newReview, out int reloadedPins, out int reloadedVps);
            var (resolvedSourceLink, resolvedOrigin) = ResolveSourceLinkAndOrigin(filePath, reloaded.Manifest, reloaded.Chunks);

            _isLegacyHtmlChunked = string.Equals(reloaded.SourceFormat, "html-chunked", StringComparison.OrdinalIgnoreCase);
            _exportId = reloaded.Manifest.ExportId ?? string.Empty;
            _baseDiskExportId = _exportId;
            _modelTitle = string.IsNullOrWhiteSpace(reloaded.Manifest.ModelTitle)
                ? Path.GetFileNameWithoutExtension(filePath)
                : reloaded.Manifest.ModelTitle;
            _unit = string.IsNullOrWhiteSpace(reloaded.Manifest.Unit) ? "mm" : reloaded.Manifest.Unit;
            _totalComponents = reloaded.Manifest.TotalComponents;
            _totalTriangles = reloaded.Manifest.TotalTriangles;
            _sourceLink = resolvedSourceLink;
            _sourceLayers = CloneSourceLayers(reloaded.Manifest.SourceLayers);
            _worldOriginCad = resolvedOrigin ?? previousOrigin;
            _chunks = new List<byte[]>(reloaded.Chunks);
            _appendedPackages = new List<P3dViewAppendedPackage>(reloaded.AppendedPackages);
            _appendedDirty = false;
            _layersDirty = false;
            _reviewJson = newReview;
            _loadedDiskReviewUpdatedAt = newTs;
            _lastDiskReviewUpdatedAt = newTs;
            _reviewPinsCount = reloadedPins > 0 ? reloadedPins : reloaded.Manifest.ReviewPinsCount;
            _reviewViewpointsCount = reloadedVps > 0 ? reloadedVps : reloaded.Manifest.ReviewViewpointsCount;

            bool preservedUnsaved = ReapplyUnsavedFederatedLayersLocked(unsavedFederated);

            return new DesktopSyncResult(
                Status: "new-model",
                ReviewJson: newReview,
                UpdatedAt: newTs,
                ExportId: _exportId,
                Message: preservedUnsaved
                    ? "Newer HTML model export detected on disk — reloading geometry while keeping unsaved appended DWGs."
                    : (exportChanged
                        ? "Newer HTML model export detected on disk — reloading geometry."
                        : "Updated appended packages detected in HTML file — reloading geometry."));
        }

        string diskReviewJson = ExtractEmbeddedReviewJsonFromHtml(diskHtml) ?? "{}";
        long diskUpdatedAt = ExtractUpdatedAt(diskReviewJson);
        if (diskUpdatedAt > _lastDiskReviewUpdatedAt)
            _lastDiskReviewUpdatedAt = diskUpdatedAt;

        if (diskUpdatedAt <= _loadedDiskReviewUpdatedAt &&
            string.Equals(diskReviewJson, _reviewJson, StringComparison.Ordinal))
        {
            return new DesktopSyncResult("up-to-date", null, _loadedDiskReviewUpdatedAt, _exportId, "Already up to date with disk.");
        }

        ExtractCounts(diskReviewJson, out int syncedPins, out int syncedVps);
        _reviewJson = diskReviewJson;
        _loadedDiskReviewUpdatedAt = diskUpdatedAt;
        _lastDiskReviewUpdatedAt = Math.Max(_lastDiskReviewUpdatedAt, diskUpdatedAt);
        _reviewPinsCount = syncedPins;
        _reviewViewpointsCount = syncedVps;

        return new DesktopSyncResult(
            Status: "updated",
            ReviewJson: diskReviewJson,
            UpdatedAt: diskUpdatedAt,
            ExportId: _exportId,
            Message: "Synced latest review data from HTML file.");
    }

    private DesktopSyncResult SyncAreaPackageLocked(string filePath)
    {
        P3dViewOpenResult reloaded = P3dViewContainer.OpenAreaPackage(filePath);
        string diskExportId = reloaded.Manifest.ExportId ?? string.Empty;
        string expectedDiskExportId = GetExpectedDiskExportIdLocked();

        bool exportChanged =
            !string.IsNullOrEmpty(diskExportId) &&
            !string.IsNullOrEmpty(expectedDiskExportId) &&
            !string.Equals(diskExportId, expectedDiskExportId, StringComparison.Ordinal);

        if (!exportChanged)
        {
            return new DesktopSyncResult("up-to-date", null, _loadedDiskReviewUpdatedAt, _exportId, "Area package (.p3dweb) is already up to date with disk.");
        }

        var (resolvedSourceLink, resolvedOrigin) = ResolveSourceLinkAndOrigin(filePath, reloaded.Manifest, reloaded.Chunks);
        _exportId = diskExportId;
        _baseDiskExportId = diskExportId;
        _layersDirty = false;
        _modelTitle = string.IsNullOrWhiteSpace(reloaded.Manifest.ModelTitle)
            ? Path.GetFileNameWithoutExtension(filePath)
            : reloaded.Manifest.ModelTitle;
        _unit = string.IsNullOrWhiteSpace(reloaded.Manifest.Unit) ? "mm" : reloaded.Manifest.Unit;
        _totalComponents = reloaded.Manifest.TotalComponents;
        _totalTriangles = reloaded.Manifest.TotalTriangles;
        _sourceLink = resolvedSourceLink;
        _sourceLayers = null;
        _worldOriginCad = resolvedOrigin;
        _chunks = new List<byte[]>(reloaded.Chunks);

        return new DesktopSyncResult(
            Status: "new-model",
            ReviewJson: null,
            UpdatedAt: 0,
            ExportId: _exportId,
            Message: "Newer area package (.p3dweb) export detected on disk — reloading geometry.");
    }

    private string GetExpectedDiskExportIdLocked() =>
        !string.IsNullOrEmpty(_baseDiskExportId) ? _baseDiskExportId : _exportId;

    private List<LayeredStagingEntry> SnapshotUnsavedFederatedLayersLocked()
    {
        var result = new List<LayeredStagingEntry>();
        if (!_layersDirty || _sourceLayers is not { Count: > 0 } || _chunks.Count == 0)
            return result;

        foreach (P3dViewSourceLayer layer in _sourceLayers)
        {
            if (layer is null || !IncrementalRefreshPlanner.IsFederatedLayer(layer))
                continue;
            if (layer.FirstChunkIndex < 0 ||
                layer.ChunkCount < 0 ||
                layer.FirstChunkIndex + layer.ChunkCount > _chunks.Count)
            {
                continue;
            }

            var layerChunks = new List<byte[]>(layer.ChunkCount);
            for (int i = 0; i < layer.ChunkCount; i++)
                layerChunks.Add(_chunks[layer.FirstChunkIndex + i]);

            result.Add(new LayeredStagingEntry
            {
                Layer = layer.Clone(),
                Chunks = layerChunks,
                Reused = false
            });
        }

        return result;
    }

    private bool ReapplyUnsavedFederatedLayersLocked(List<LayeredStagingEntry> unsavedFederated)
    {
        if (unsavedFederated.Count == 0 || _chunks.Count == 0)
            return false;

        var reloadedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var reloadedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (_sourceLayers is { Count: > 0 })
        {
            foreach (P3dViewSourceLayer layer in _sourceLayers)
            {
                if (layer is null) continue;
                if (!string.IsNullOrWhiteSpace(layer.LayerKey))
                    reloadedKeys.Add(layer.LayerKey.Trim());
                if (!string.IsNullOrWhiteSpace(layer.SourceDwgPath))
                    reloadedPaths.Add(NormalizePathKey(layer.SourceDwgPath));
                if (layer.ChildXrefs is { Count: > 0 })
                {
                    foreach (DwgFileStamp child in layer.ChildXrefs)
                    {
                        if (child is not null && !string.IsNullOrWhiteSpace(child.Path))
                            reloadedPaths.Add(NormalizePathKey(child.Path));
                    }
                }
            }
        }

        if (_sourceLink is not null)
        {
            if (!string.IsNullOrWhiteSpace(_sourceLink.MasterDwg?.Path))
                reloadedPaths.Add(NormalizePathKey(_sourceLink.MasterDwg.Path));
            if (_sourceLink.Xrefs is { Count: > 0 })
            {
                foreach (DwgFileStamp xref in _sourceLink.Xrefs)
                {
                    if (xref is not null && !string.IsNullOrWhiteSpace(xref.Path))
                        reloadedPaths.Add(NormalizePathKey(xref.Path));
                }
            }
        }

        var layersToOverlay = new List<LayeredStagingEntry>(unsavedFederated.Count);
        foreach (LayeredStagingEntry entry in unsavedFederated)
        {
            string key = entry.Layer?.LayerKey?.Trim() ?? string.Empty;
            string normPath = !string.IsNullOrWhiteSpace(entry.Layer?.SourceDwgPath)
                ? NormalizePathKey(entry.Layer.SourceDwgPath)
                : string.Empty;

            if ((!string.IsNullOrEmpty(key) && reloadedKeys.Contains(key)) ||
                (!string.IsNullOrEmpty(normPath) && reloadedPaths.Contains(normPath)))
            {
                continue;
            }

            layersToOverlay.Add(entry);
        }

        if (layersToOverlay.Count == 0)
            return false;

        (List<byte[]> mergedChunks,
         List<P3dViewSourceLayer> mergedLayers,
         int mergedComponents,
         long mergedTriangles,
         DwgSourceLinkMetadata? mergedSourceLink) =
            P3dViewContainer.ApplyLayerMutations(
                _chunks,
                _sourceLayers,
                layersToOverlay,
                layerKeysToRemove: null,
                existingSourceLink: _sourceLink,
                existingTotalComponents: _totalComponents,
                existingTotalTriangles: _totalTriangles,
                legacyBaseTitle: _modelTitle);

        _chunks = mergedChunks;
        _sourceLayers = mergedLayers;
        _sourceLink = mergedSourceLink;
        _totalComponents = mergedComponents;
        _totalTriangles = mergedTriangles;
        _exportId = Guid.NewGuid().ToString("N");
        _layersDirty = true;
        return true;
    }

    private static int PreserveUnlistedFederatedLayers(
        IReadOnlyList<byte[]> existingChunks,
        IReadOnlyList<P3dViewSourceLayer>? existingLayers,
        List<byte[]> outChunks,
        List<P3dViewSourceLayer> outLayers,
        out int preservedComponents,
        out long preservedTriangles)
    {
        preservedComponents = 0;
        preservedTriangles = 0;

        if (existingLayers is not { Count: > 0 })
            return 0;

        var emittedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var emittedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (P3dViewSourceLayer emitted in outLayers)
        {
            if (emitted is null) continue;
            if (!string.IsNullOrWhiteSpace(emitted.LayerKey))
                emittedKeys.Add(emitted.LayerKey.Trim());
            if (!string.IsNullOrWhiteSpace(emitted.SourceDwgPath))
                emittedPaths.Add(NormalizePathKey(emitted.SourceDwgPath));
            if (emitted.ChildXrefs is { Count: > 0 })
            {
                foreach (DwgFileStamp child in emitted.ChildXrefs)
                {
                    if (child is not null && !string.IsNullOrWhiteSpace(child.Path))
                        emittedPaths.Add(NormalizePathKey(child.Path));
                }
            }
        }

        int preservedCount = 0;
        foreach (P3dViewSourceLayer existing in existingLayers)
        {
            if (existing is null || !IncrementalRefreshPlanner.IsFederatedLayer(existing))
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
                continue;
            }

            P3dViewSourceLayer kept = existing.Clone();
            kept.FirstChunkIndex = outChunks.Count;
            for (int k = 0; k < existing.ChunkCount; k++)
                outChunks.Add(existingChunks[existing.FirstChunkIndex + k]);
            kept.ChunkCount = existing.ChunkCount;

            outLayers.Add(kept);
            preservedComponents += kept.ComponentCount;
            preservedTriangles += kept.TriangleCount;
            preservedCount++;

            if (!string.IsNullOrEmpty(key))
                emittedKeys.Add(key);
            if (!string.IsNullOrEmpty(normPath))
                emittedPaths.Add(normPath);
        }

        return preservedCount;
    }

    private static string NormalizePathKey(string path)
    {
        string trimmed = path.Trim();
        try
        {
            return Path.GetFullPath(trimmed).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return trimmed.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
    }

    private List<P3dViewAppendedPackage> MergeAppendedPackages(
        IReadOnlyList<P3dViewAppendedPackage>? incoming,
        out bool changed)
    {
        changed = false;
        var merged = new List<P3dViewAppendedPackage>(_appendedPackages);
        if (incoming is null || incoming.Count == 0)
            return merged;

        foreach (P3dViewAppendedPackage pkg in incoming)
        {
            if (pkg.PayloadBytes is not { Length: > 0 })
                continue;

            bool alreadyPresent = false;
            foreach (P3dViewAppendedPackage existing in merged)
            {
                if (string.Equals(existing.Title, pkg.Title, StringComparison.Ordinal) &&
                    existing.PayloadBytes.AsSpan().SequenceEqual(pkg.PayloadBytes))
                {
                    alreadyPresent = true;
                    break;
                }
            }

            if (!alreadyPresent)
            {
                merged.Add(pkg);
                changed = true;
            }
        }

        return merged;
    }

    private void ZeroAndReplaceCryptoState(byte[]? newKey, byte[]? newSalt, int newIterations)
    {
        if (_derivedKey is not null && !ReferenceEquals(_derivedKey, newKey))
        {
            P3dViewContainer.ZeroKey(_derivedKey);
        }
        _derivedKey = newKey;

        if (_salt is not null && !ReferenceEquals(_salt, newSalt))
        {
            CryptographicOperations.ZeroMemory(_salt);
        }
        _salt = newSalt is { Length: > 0 } ? (byte[])newSalt.Clone() : null;
        _iterations = newSalt is { Length: > 0 } ? newIterations : 0;
    }

    private (DwgSourceLinkMetadata? SourceLink, double[]? WorldOriginCad) ResolveSourceLinkAndOrigin(
        string fullPath,
        P3dViewManifest manifest,
        IReadOnlyList<byte[]> chunks)
    {
        DwgSourceLinkMetadata? sourceLink = manifest.SourceLink;
        double[]? worldOrigin = CloneOrigin(manifest.WorldOriginCad);

        if (sourceLink is null || worldOrigin is null)
        {
            try
            {
                if (_linkRegistry.TryGetLink(fullPath, out DwgLinkEntry? regEntry) && regEntry is not null)
                {
                    if (sourceLink is null && regEntry.Enabled && regEntry.SourceLink is not null)
                        sourceLink = regEntry.SourceLink;

                    if (worldOrigin is null && regEntry.WorldOriginCad is { Length: 3 })
                        worldOrigin = CloneOrigin(regEntry.WorldOriginCad);
                }
            }
            catch
            {
                // Ignore registry read issues when opening models
            }
        }

        if ((worldOrigin is null || sourceLink is null) && chunks is { Count: > 0 } && chunks[0] is { Length: > 0 })
        {
            try
            {
                var inspected = P3dwSerializer.InspectChunk(chunks[0]);
                if (worldOrigin is null && inspected.Header?.worldOriginCad is { Length: 3 })
                    worldOrigin = CloneOrigin(inspected.Header.worldOriginCad);
                if (sourceLink is null && inspected.Header?.sourceLink is not null)
                    sourceLink = inspected.Header.sourceLink;
            }
            catch
            {
                // Ignore non-P3DW chunks (e.g., synthetic test fixtures)
            }
        }

        return (sourceLink, worldOrigin);
    }

    private void UpdateLinkRegistryQuietly(
        string targetPath,
        DwgSourceLinkMetadata? sourceLink,
        double[]? worldOriginCad)
    {
        try
        {
            if (_linkRegistry.TryGetLink(targetPath, out DwgLinkEntry? regEntry) && regEntry != null)
            {
                if (sourceLink != null)
                    regEntry.SourceLink = sourceLink;
                if (worldOriginCad is { Length: 3 })
                    regEntry.WorldOriginCad = (double[])worldOriginCad.Clone();
                _linkRegistry.UpsertLink(regEntry);
            }
            else if (sourceLink?.HasAnySourceLink() == true)
            {
                _linkRegistry.UpsertLink(new DwgLinkEntry
                {
                    TargetOutputPath = targetPath,
                    SourceLink = sourceLink,
                    WorldOriginCad = worldOriginCad is { Length: 3 } ? (double[])worldOriginCad.Clone() : null,
                    Enabled = true
                });
            }
        }
        catch
        {
            // Never fail refresh apply if local link registry cannot be updated
        }
    }

    private static void WriteLayeredLegacyHtmlAtomic(
        string targetHtmlPath,
        bool isChunkedFolder,
        string exportId,
        string modelTitle,
        string unit,
        double[]? worldOriginCad,
        DwgSourceLinkMetadata? sourceLink,
        List<byte[]> chunks,
        List<P3dViewSourceLayer> layers,
        int totalComponents,
        long totalTriangles,
        string reviewJson,
        long reviewUpdatedAt,
        int reviewPinsCount,
        int reviewViewpointsCount,
        IReadOnlyList<P3dViewAppendedPackage> appendedPackages)
    {
        DrawingUnit parsedUnit = ParseDrawingUnit(unit);
        var compiledLayered = new CompiledLayeredScene
        {
            ExportId = exportId,
            ModelTitle = modelTitle,
            SourceUnit = parsedUnit,
            MetersPerUnit = CoordinateConverter.GetMetersPerUnit(parsedUnit),
            WorldOriginCad = IsFiniteOrigin(worldOriginCad)
                ? new Vec3d(worldOriginCad![0], worldOriginCad[1], worldOriginCad[2])
                : Vec3d.Zero,
            SourceLink = sourceLink,
            AllChunks = chunks,
            SourceLayers = layers,
            TotalComponents = totalComponents,
            TotalTriangles = totalTriangles
        };

        bool useChunkedMode = isChunkedFolder &&
                              string.Equals(Path.GetFileName(targetHtmlPath), "index.html", StringComparison.OrdinalIgnoreCase);
        bool preserveHtmExtension = !useChunkedMode &&
                                    targetHtmlPath.EndsWith(".htm", StringComparison.OrdinalIgnoreCase);

        string exportOutputPath = targetHtmlPath;
        if (preserveHtmExtension)
        {
            string dir = Path.GetDirectoryName(targetHtmlPath) ?? ".";
            Directory.CreateDirectory(dir);
            exportOutputPath = Path.Combine(dir, $".{Path.GetFileName(targetHtmlPath)}.{Guid.NewGuid():N}.html");
        }

        try
        {
            var exportOptions = new ExportOptions
            {
                Mode = useChunkedMode ? OutputMode.ChunkedFolder : OutputMode.SingleHtml,
                OutputPath = exportOutputPath,
                ModelTitle = modelTitle,
                LinkToSourceDwg = sourceLink != null,
                SourceLink = sourceLink,
                PreservedReviewJson = reviewJson,
                PreservedReviewUpdatedAt = reviewUpdatedAt,
                PreservedReviewPinsCount = reviewPinsCount,
                PreservedReviewViewpointsCount = reviewViewpointsCount,
                PreservedAppendedPackages = appendedPackages,
                OpenAfterExport = false
            };

            HtmlPackager.ExportCompiledLayered(compiledLayered, exportOptions);

            if (preserveHtmExtension)
            {
                File.Move(exportOutputPath, targetHtmlPath, overwrite: true);
            }
        }
        catch
        {
            if (preserveHtmExtension)
            {
                try { if (File.Exists(exportOutputPath)) File.Delete(exportOutputPath); } catch { /* ignore */ }
            }
            throw;
        }
    }

    private static DrawingUnit ParseDrawingUnit(string? unit) =>
        (unit?.Trim().ToLowerInvariant()) switch
        {
            "cm" or "centimeters" => DrawingUnit.Centimeters,
            "m" or "meters" => DrawingUnit.Meters,
            "in" or "inches" => DrawingUnit.Inches,
            "ft" or "feet" => DrawingUnit.Feet,
            _ => DrawingUnit.Millimeters
        };

    private static List<P3dViewSourceLayer>? CloneSourceLayers(IReadOnlyList<P3dViewSourceLayer>? layers)
    {
        if (layers is not { Count: > 0 })
            return null;

        var list = new List<P3dViewSourceLayer>(layers.Count);
        foreach (P3dViewSourceLayer? layer in layers)
        {
            if (layer is not null)
                list.Add(layer.Clone());
        }
        return list.Count > 0 ? list : null;
    }

    private static DwgSourceLinkMetadata? MergeBaseSourceLink(
        DwgSourceLinkMetadata? preferred,
        DwgSourceLinkMetadata? fallback)
    {
        if (preferred is null)
            return fallback;

        if (fallback is null)
            return preferred;

        return new DwgSourceLinkMetadata
        {
            MasterDwg = preferred.MasterDwg ?? fallback.MasterDwg,
            Xrefs = preferred.Xrefs is { Count: > 0 } ? preferred.Xrefs : fallback.Xrefs,
            ExportProfile = preferred.ExportProfile ?? fallback.ExportProfile,
            LastExportUtc = string.IsNullOrWhiteSpace(preferred.LastExportUtc)
                ? fallback.LastExportUtc
                : preferred.LastExportUtc,
            IsFederated = preferred.IsFederated || fallback.IsFederated
        };
    }

    private static bool IsFiniteOrigin(double[]? origin) =>
        origin is { Length: 3 } &&
        double.IsFinite(origin[0]) &&
        double.IsFinite(origin[1]) &&
        double.IsFinite(origin[2]);

    private static double[]? CloneOrigin(double[]? origin)
    {
        if (origin is not { Length: 3 })
            return null;
        return [origin[0], origin[1], origin[2]];
    }

    private static DesktopOpenOutcome FailedOpen(string message) =>
        new(false, false, false, message, DesktopFileKind.None, null, string.Empty, string.Empty, false, 0, 0);

    private static DesktopFileKind DetectFileKind(string fullPath)
    {
        string ext = Path.GetExtension(fullPath);
        if (ext.Equals(".p3dview", StringComparison.OrdinalIgnoreCase))
            return DesktopFileKind.P3dView;
        if (ext.Equals(".html", StringComparison.OrdinalIgnoreCase) || ext.Equals(".htm", StringComparison.OrdinalIgnoreCase))
            return DesktopFileKind.LegacyHtml;
        if (ext.Equals(".p3dweb", StringComparison.OrdinalIgnoreCase) || ext.Equals(".p3dw", StringComparison.OrdinalIgnoreCase))
            return DesktopFileKind.AreaPackage;

        // Sniff magic bytes if extension is non-standard
        using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        Span<byte> header = stackalloc byte[4];
        int read = fs.Read(header);
        if (read == 4 && header[0] == (byte)'P' && header[1] == (byte)'3' && header[2] == (byte)'D' && header[3] == (byte)'V')
            return DesktopFileKind.P3dView;

        return DesktopFileKind.None;
    }

    private static string EnsureP3dViewExtension(string path) =>
        path.EndsWith(FileExtension, StringComparison.OrdinalIgnoreCase) ? path : path + FileExtension;

    private static long ComputeNextTimestamp(long requestedTs, long parsedTs, long minFloor)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long candidate = Math.Max(now, Math.Max(requestedTs, parsedTs));
        return minFloor > 0 ? Math.Max(candidate, minFloor + 1) : candidate;
    }

    private static string NormalizeReviewJson(string? raw, out long updatedAt, out int pinsCount, out int viewpointsCount)
    {
        updatedAt = 0;
        pinsCount = 0;
        viewpointsCount = 0;
        if (string.IsNullOrWhiteSpace(raw))
            return "{}";

        try
        {
            using JsonDocument doc = JsonDocument.Parse(raw);
            JsonElement root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("updatedAt", out JsonElement tsEl) && tsEl.TryGetInt64(out long ts))
                    updatedAt = ts;
                if (root.TryGetProperty("reviewPins", out JsonElement pinsEl) && pinsEl.ValueKind == JsonValueKind.Array)
                    pinsCount = pinsEl.GetArrayLength();
                if (root.TryGetProperty("viewpoints", out JsonElement vpsEl) && vpsEl.ValueKind == JsonValueKind.Array)
                    viewpointsCount = vpsEl.GetArrayLength();
            }
            return raw;
        }
        catch
        {
            return "{}";
        }
    }

    private static string StampReviewUpdatedAt(string reviewJson, long updatedAt, string exportId)
    {
        try
        {
            JsonNode? node = JsonNode.Parse(reviewJson);
            if (node is JsonObject obj)
            {
                obj["updatedAt"] = updatedAt;
                if (!string.IsNullOrWhiteSpace(exportId) && obj["exportId"] is null)
                    obj["exportId"] = exportId;
                return obj.ToJsonString();
            }
        }
        catch
        {
            // Fall through and return raw JSON
        }
        return reviewJson;
    }

    private static long ExtractUpdatedAt(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return 0;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("updatedAt", out JsonElement el) &&
                el.TryGetInt64(out long ts))
            {
                return ts;
            }
        }
        catch
        {
            // ignore
        }
        return 0;
    }

    private static void ExtractCounts(string? json, out int pinsCount, out int viewpointsCount)
    {
        pinsCount = 0;
        viewpointsCount = 0;
        if (string.IsNullOrWhiteSpace(json))
            return;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (doc.RootElement.TryGetProperty("reviewPins", out JsonElement pinsEl) && pinsEl.ValueKind == JsonValueKind.Array)
                    pinsCount = pinsEl.GetArrayLength();
                if (doc.RootElement.TryGetProperty("viewpoints", out JsonElement vpsEl) && vpsEl.ValueKind == JsonValueKind.Array)
                    viewpointsCount = vpsEl.GetArrayLength();
            }
        }
        catch
        {
            // ignore
        }
    }

    private static string ExtractExportIdFromHtml(string html)
    {
        Match m = MetaExportIdRegex().Match(html);
        return m.Success ? m.Groups[1].Value.Trim() : string.Empty;
    }

    private static string? ExtractEmbeddedReviewJsonFromHtml(string html)
    {
        Match m = EmbeddedReviewScriptRegex().Match(html);
        return m.Success ? m.Groups[2].Value.Trim() : null;
    }

    private static string ReplaceEmbeddedAppendedPackagesInHtml(
        string html,
        IReadOnlyList<P3dViewAppendedPackage> appendedPackages)
    {
        // Strip existing embedded appended-package scripts so re-saves never duplicate them
        string cleaned = AppendedPkgScriptRegex().Replace(html, string.Empty);
        if (appendedPackages.Count == 0)
            return cleaned;

        var sb = new StringBuilder();
        foreach (P3dViewAppendedPackage pkg in appendedPackages)
        {
            if (pkg.PayloadBytes is not { Length: > 0 })
                continue;

            string json = JsonSerializer.Serialize(new
            {
                title = string.IsNullOrWhiteSpace(pkg.Title) ? "Appended Model" : pkg.Title,
                b64 = Convert.ToBase64String(pkg.PayloadBytes)
            });
            sb.Append("  <script class=\"p3d-appended-pkg\">window.__P3D_APPENDED_BOOT__ = window.__P3D_APPENDED_BOOT__ || []; window.__P3D_APPENDED_BOOT__.push(");
            sb.Append(json);
            sb.AppendLine(");</script>");
        }

        string block = sb.ToString();
        if (block.Length == 0)
            return cleaned;

        Match revMatch = EmbeddedReviewScriptRegex().Match(cleaned);
        if (revMatch.Success)
            return cleaned.Insert(revMatch.Index, block + "  ");

        int bodyEnd = cleaned.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
        return bodyEnd >= 0 ? cleaned.Insert(bodyEnd, "\n" + block) : cleaned + "\n" + block;
    }

    private static string ReplaceEmbeddedReviewInHtml(string html, string escapedJson)
    {
        Match m = EmbeddedReviewScriptRegex().Match(html);
        if (m.Success)
        {
            return html[..m.Groups[2].Index] + escapedJson + html[(m.Groups[2].Index + m.Groups[2].Length)..];
        }

        string tag = $"\n  <script id=\"{EmbeddedReviewScriptId}\" type=\"application/json\">{escapedJson}</script>\n";
        int bodyEnd = html.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
        return bodyEnd >= 0 ? html.Insert(bodyEnd, tag) : html + tag;
    }

    private static string EscapeJsonForHtmlScript(string json) =>
        json.Replace("<", "\\u003c", StringComparison.Ordinal)
            .Replace(">", "\\u003e", StringComparison.Ordinal)
            .Replace("&", "\\u0026", StringComparison.Ordinal);

    private static byte[] ReadAllBytesShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var ms = new MemoryStream((int)Math.Min(int.MaxValue, fs.Length));
        fs.CopyTo(ms);
        return ms.ToArray();
    }

    private static string ReadAllTextShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var sr = new StreamReader(fs, Encoding.UTF8);
        return sr.ReadToEnd();
    }

    private static void WriteAllBytesAtomic(string targetPath, byte[] bytes)
    {
        string dir = Path.GetDirectoryName(targetPath) ?? ".";
        Directory.CreateDirectory(dir);
        string tmpPath = Path.Combine(dir, $".{Path.GetFileName(targetPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var fs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes);
                fs.Flush(flushToDisk: true);
            }
            File.Move(tmpPath, targetPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { /* ignore */ }
            throw;
        }
    }

    private static void WriteAllTextAtomic(string targetPath, string content)
    {
        string dir = Path.GetDirectoryName(targetPath) ?? ".";
        Directory.CreateDirectory(dir);
        string tmpPath = Path.Combine(dir, $".{Path.GetFileName(targetPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(tmpPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tmpPath, targetPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { /* ignore */ }
            throw;
        }
    }

    private static void WriteHkcuStringValue(string subKey, string? valueName, string data)
    {
        int createRes = RegCreateKeyExW(
            HKEY_CURRENT_USER,
            subKey,
            0,
            null,
            0,
            KEY_WRITE,
            IntPtr.Zero,
            out IntPtr hKey,
            out _);

        if (createRes != 0)
            throw new IOException($"RegCreateKeyExW failed for HKCU\\{subKey} (error {createRes}).");

        try
        {
            byte[] bytes = Encoding.Unicode.GetBytes(data + '\0');
            int setRes = RegSetValueExW(hKey, valueName, 0, REG_SZ, bytes, (uint)bytes.Length);
            if (setRes != 0)
                throw new IOException($"RegSetValueExW failed for HKCU\\{subKey} (error {setRes}).");
        }
        finally
        {
            _ = RegCloseKey(hKey);
        }
    }

    private static void DeleteHkcuKeyTree(string subKey)
    {
        int res = RegDeleteTreeW(HKEY_CURRENT_USER, subKey);
        // ERROR_FILE_NOT_FOUND (2) is fine when already unregistered
        if (res != 0 && res != 2)
            throw new IOException($"RegDeleteTreeW failed for HKCU\\{subKey} (error {res}).");
    }

    private static readonly IntPtr HKEY_CURRENT_USER = new(unchecked((int)0x80000001));
    private const uint KEY_READ = 0x20019;
    private const uint KEY_WRITE = 0x20006;
    private const uint REG_SZ = 1;
    private const uint SHCNE_ASSOCCHANGED = 0x08000000;
    private const uint SHCNF_IDLIST = 0x0000;

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegCreateKeyExW(
        IntPtr hKey,
        string lpSubKey,
        uint reserved,
        string? lpClass,
        uint dwOptions,
        uint samDesired,
        IntPtr lpSecurityAttributes,
        out IntPtr phkResult,
        out uint lpdwDisposition);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegOpenKeyExW(
        IntPtr hKey,
        string lpSubKey,
        uint ulOptions,
        uint samDesired,
        out IntPtr phkResult);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegSetValueExW(
        IntPtr hKey,
        string? lpValueName,
        uint reserved,
        uint dwType,
        byte[] lpData,
        uint cbData);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegQueryValueExW(
        IntPtr hKey,
        string? lpValueName,
        IntPtr lpReserved,
        ref uint lpType,
        IntPtr lpData,
        ref uint lpcbData);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegDeleteTreeW(IntPtr hKey, string? lpSubKey);

    [DllImport("advapi32.dll")]
    private static extern int RegCloseKey(IntPtr hKey);

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(uint wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);

    [GeneratedRegex("<meta\\s+name=[\"']p3d-export-id[\"']\\s+content=[\"']([^\"']*)[\"']", RegexOptions.IgnoreCase)]
    private static partial Regex MetaExportIdRegex();

    [GeneratedRegex("(<script\\s+[^>]*id=[\"']p3d-embedded-review-data[\"'][^>]*>)([\\s\\S]*?)(</script>)", RegexOptions.IgnoreCase)]
    private static partial Regex EmbeddedReviewScriptRegex();

    [GeneratedRegex("[ \\t]*<script\\s+[^>]*class=[\"'][^\"']*\\bp3d-appended-pkg\\b[^\"']*[\"'][^>]*>[\\s\\S]*?</script>\\r?\\n?", RegexOptions.IgnoreCase)]
    private static partial Regex AppendedPkgScriptRegex();
}
