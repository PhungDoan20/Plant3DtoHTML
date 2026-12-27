using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Plant3DtoHTML.Core.Geometry;
using Plant3DtoHTML.Core.Models;

namespace Plant3DtoHTML.Core.Links;

/// <summary>
/// Passive OS metadata snapshot for a linked .dwg file (master drawing or XREF).
/// Never requires opening or locking the .dwg file.
/// </summary>
public sealed class DwgFileStamp
{
    public string Name { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public DateTime LastWriteUtc { get; set; }
    public long FileSizeBytes { get; set; }
    public bool IsXref { get; set; }

    public DwgFileStamp() { }

    public DwgFileStamp(string name, string path, DateTime lastWriteUtc, long fileSizeBytes, bool isXref = false)
    {
        Name = name ?? string.Empty;
        Path = path ?? string.Empty;
        LastWriteUtc = lastWriteUtc.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(lastWriteUtc, DateTimeKind.Utc)
            : lastWriteUtc.ToUniversalTime();
        FileSizeBytes = fileSizeBytes;
        IsXref = isXref;
    }
}

/// <summary>
/// Captures the export settings used to generate a linked model so Refresh reproduces
/// the exact same mode, quality, XREF selection, insulation, and instancing choices.
/// </summary>
public sealed class DwgExportProfileSnapshot
{
    public OutputMode Mode { get; set; } = OutputMode.DesktopPackage;
    public QualityPreset Quality { get; set; } = QualityPreset.Balanced;
    public bool IncludeXrefs { get; set; } = true;
    public List<string>? SelectedXrefNames { get; set; }
    public bool IncludeInsulation { get; set; } = true;
    public bool IncludeFasteners { get; set; }
    public bool IncludeGenericAndProxy { get; set; } = true;
    public bool EnableInstancing { get; set; } = true;
    public string ModelTitle { get; set; } = string.Empty;

    public static DwgExportProfileSnapshot FromExportOptions(ExportOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return new DwgExportProfileSnapshot
        {
            Mode = options.Mode,
            Quality = options.Quality,
            IncludeXrefs = options.IncludeXrefs,
            SelectedXrefNames = options.SelectedXrefNames is { Count: > 0 }
                ? options.SelectedXrefNames.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList()
                : null,
            IncludeInsulation = options.IncludeInsulation,
            IncludeFasteners = options.IncludeFasteners,
            IncludeGenericAndProxy = options.IncludeGenericAndProxy,
            EnableInstancing = options.EnableInstancing,
            ModelTitle = options.ModelTitle ?? string.Empty
        };
    }

    public DwgExportProfileSnapshot Clone() => new()
    {
        Mode = Mode,
        Quality = Quality,
        IncludeXrefs = IncludeXrefs,
        SelectedXrefNames = SelectedXrefNames is { Count: > 0 } ? new List<string>(SelectedXrefNames) : null,
        IncludeInsulation = IncludeInsulation,
        IncludeFasteners = IncludeFasteners,
        IncludeGenericAndProxy = IncludeGenericAndProxy,
        EnableInstancing = EnableInstancing,
        ModelTitle = ModelTitle
    };

    public ExportOptions ToExportOptions(string outputPath)
    {
        return new ExportOptions
        {
            Scope = ExportScope.FullDrawing,
            Mode = Mode,
            Quality = Quality,
            IncludeXrefs = IncludeXrefs,
            SelectedXrefNames = SelectedXrefNames is { Count: > 0 }
                ? new HashSet<string>(SelectedXrefNames, StringComparer.OrdinalIgnoreCase)
                : null,
            IncludeInsulation = IncludeInsulation,
            IncludeFasteners = IncludeFasteners,
            IncludeGenericAndProxy = IncludeGenericAndProxy,
            EnableInstancing = EnableInstancing,
            ModelTitle = string.IsNullOrWhiteSpace(ModelTitle) ? "Plant 3D Model" : ModelTitle,
            OutputPath = outputPath ?? string.Empty,
            LinkToSourceDwg = true,
            OpenAfterExport = false
        };
    }
}

/// <summary>
/// Source DWG link metadata embedded inside .p3dview manifests, .p3dweb P3DW headers,
/// legacy .html files, and the local user link registry.
/// </summary>
public sealed class DwgSourceLinkMetadata
{
    public DwgFileStamp? MasterDwg { get; set; }
    public List<DwgFileStamp> Xrefs { get; set; } = new();
    public DwgExportProfileSnapshot? ExportProfile { get; set; }
    public string LastExportUtc { get; set; } = string.Empty;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsFederated { get; set; }

    public bool HasAnySourceLink()
    {
        if (MasterDwg != null && !string.IsNullOrWhiteSpace(MasterDwg.Path))
            return true;

        if (Xrefs != null)
        {
            foreach (var xref in Xrefs)
            {
                if (xref != null && !string.IsNullOrWhiteSpace(xref.Path))
                    return true;
            }
        }

        return false;
    }
}

/// <summary>
/// Per-source DWG layer slice inside a multi-layer .p3dview / .html model.
/// Allows incremental Navisworks-style refresh where unchanged XREF chunks are kept bit-for-bit.
/// </summary>
public sealed class P3dViewSourceLayer
{
    public string LayerKey { get; set; } = string.Empty;
    public string SourceName { get; set; } = string.Empty;
    public string SourceDwgPath { get; set; } = string.Empty;
    public bool IsHost { get; set; }
    public DateTime LastWriteUtc { get; set; }
    public long FileSizeBytes { get; set; }
    public double[]? XrefTransform4x4 { get; set; }
    public List<DwgFileStamp>? ChildXrefs { get; set; }
    public int FirstChunkIndex { get; set; }
    public int ChunkCount { get; set; }
    public int ComponentCount { get; set; }
    public long TriangleCount { get; set; }

    public P3dViewSourceLayer Clone() => new()
    {
        LayerKey = LayerKey,
        SourceName = SourceName,
        SourceDwgPath = SourceDwgPath,
        IsHost = IsHost,
        LastWriteUtc = LastWriteUtc,
        FileSizeBytes = FileSizeBytes,
        XrefTransform4x4 = XrefTransform4x4 is { Length: > 0 } ? (double[])XrefTransform4x4.Clone() : null,
        ChildXrefs = ChildXrefs is { Count: > 0 }
            ? ChildXrefs.Select(c => new DwgFileStamp(c.Name, c.Path, c.LastWriteUtc, c.FileSizeBytes, c.IsXref)).ToList()
            : null,
        FirstChunkIndex = FirstChunkIndex,
        ChunkCount = ChunkCount,
        ComponentCount = ComponentCount,
        TriangleCount = TriangleCount
    };
}

/// <summary>
/// Single extracted or reused layer entry inside a layered staging payload or headless refresh result.
/// When <see cref="Reused"/> is true, <see cref="Chunks"/> is empty and existing chunk bytes are preserved bit-for-bit.
/// </summary>
public sealed class LayeredStagingEntry
{
    public P3dViewSourceLayer Layer { get; set; } = new();
    public bool Reused { get; set; }

    /// <summary>
    /// Compiled P3DW chunks for this layer (stored in binary DwgStagingPayload.Chunks rather than JSON).
    /// </summary>
    [JsonIgnore]
    public List<byte[]> Chunks { get; set; } = new();
}

/// <summary>
/// JSON job specification passed to headless accoreconsole.exe via the <see cref="EnvVarName"/>
/// environment variable. All file paths opened by accoreconsole.exe must reside strictly inside
/// the isolated shadow directory.
/// </summary>
public sealed class HeadlessRefreshJobSpec
{
    public const string EnvVarName = "P3D2HTML_HEADLESS_JOB";
    public const string ModeSingleLayer = "SingleLayer";
    public const string ModeFullLayered = "FullLayered";
    public const string CommandName = "P3D2HTMLHEADLESS";

    public string Mode { get; set; } = ModeSingleLayer;
    public string ShadowDwgPath { get; set; } = string.Empty;
    public string OriginalDwgPath { get; set; } = string.Empty;
    public string? ShadowPipingDcfPath { get; set; }
    public string? LayerKey { get; set; }
    public string? SourceName { get; set; }
    public bool IsHost { get; set; }
    public double[]? XrefTransform4x4 { get; set; }
    public double[]? FixedWorldOriginCad { get; set; }
    public DwgExportProfileSnapshot? ExportProfile { get; set; }
    public List<P3dViewSourceLayer>? ReusableLayers { get; set; }
    public string OutputStagingPath { get; set; } = string.Empty;
    public string ResultJsonPath { get; set; } = string.Empty;

    /// <summary>
    /// Optional map from shadow .dwg full paths back to their original live project paths
    /// so extracted metadata and source links never persist temporary shadow paths.
    /// </summary>
    public Dictionary<string, string>? ShadowToOriginalPathMap { get; set; }

    /// <summary>
    /// Optional normalized original .dwg full paths to skip when traversing nested XREFs
    /// so cross-XREFs between federated DWGs are never duplicated.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? ExcludedXrefPaths { get; set; }
}

/// <summary>
/// JSON execution summary written by headless _P3D2HTMLHEADLESS to <see cref="HeadlessRefreshJobSpec.ResultJsonPath"/>.
/// </summary>
public sealed class HeadlessRefreshJobResult
{
    public bool Ok { get; set; }
    public string Message { get; set; } = string.Empty;
    public string Mode { get; set; } = string.Empty;
    public string? OutputStagingPath { get; set; }
    public string? ExportId { get; set; }
    public string? ModelTitle { get; set; }
    public string? Unit { get; set; }
    public double[]? WorldOriginCad { get; set; }
    public DwgSourceLinkMetadata? SourceLink { get; set; }
    public List<P3dViewSourceLayer>? SourceLayers { get; set; }
    public List<LayeredStagingEntry>? Layers { get; set; }
    public int TotalComponents { get; set; }
    public long TotalTriangles { get; set; }
    public long ElapsedMs { get; set; }
    public List<string>? Warnings { get; set; }
    public bool UsedShadowPipingDcf { get; set; }
}

/// <summary>
/// Persisted entry in %LOCALAPPDATA%\Plant3DtoHTML\dwg-links.json mapping an exported
/// output file back to its source DWG(s), export profile, and locked CAD world origin.
/// </summary>
public sealed class DwgLinkEntry
{
    public string TargetOutputPath { get; set; } = string.Empty;
    public DwgSourceLinkMetadata? SourceLink { get; set; }
    public double[]? WorldOriginCad { get; set; }
    public bool Enabled { get; set; } = true;
}

public enum DwgFileChangeStatus
{
    UpToDate = 0,
    Modified = 1,
    Missing = 2
}

public sealed class DwgFileChangeDetail
{
    public string Name { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public bool IsXref { get; set; }
    public bool IsAppendedSource { get; set; }
    public DwgFileChangeStatus Status { get; set; }
    public DateTime RecordedLastWriteUtc { get; set; }
    public DateTime? CurrentLastWriteUtc { get; set; }
    public long RecordedFileSizeBytes { get; set; }
    public long? CurrentFileSizeBytes { get; set; }
}

public sealed class DwgChangeCheckResult
{
    public DwgFileChangeStatus OverallStatus { get; set; }
    public List<DwgFileChangeDetail> ModifiedFiles { get; set; } = new();
    public List<DwgFileChangeDetail> AllFiles { get; set; } = new();
    public bool HasAnyAccessibleSource { get; set; }
    public string SummaryText { get; set; } = string.Empty;

    [JsonIgnore]
    public bool HasModifications => ModifiedFiles.Count > 0;
}

/// <summary>
/// Local-only Named Pipe IPC request sent from Plant3DViewer.exe to AutoCAD Plant 3D.
/// Never carries passwords or encryption keys.
/// </summary>
public sealed class DwgRefreshIpcRequest
{
    public string Action { get; set; } = DwgLinkProtocol.ActionPing;
    public string? TargetOutputPath { get; set; }
    public string? SourceDwgPath { get; set; }
    public DwgExportProfileSnapshot? ExportProfile { get; set; }
    public double[]? FixedWorldOriginCad { get; set; }
    public bool StageOnlyForEncrypted { get; set; }
}

/// <summary>
/// Local-only Named Pipe IPC response returned by AutoCAD Plant 3D to Plant3DViewer.exe.
/// </summary>
public sealed class DwgRefreshIpcResponse
{
    public bool Ok { get; set; }
    public string Message { get; set; } = string.Empty;
    public string? AcadVersion { get; set; }
    public List<string>? OpenDwgPaths { get; set; }
    public string? StagingFilePath { get; set; }
    public string? NewExportId { get; set; }
    public DwgSourceLinkMetadata? NewSourceLink { get; set; }
    public int TotalComponents { get; set; }
    public long TotalTriangles { get; set; }
    public long ElapsedMs { get; set; }
    public bool HadUnsavedEdits { get; set; }
}

/// <summary>
/// Shared constants, JSON options, per-current-user Windows Named Pipe name helper,
/// and length-prefixed JSON framing for local-only IPC between AutoCAD Plant 3D and Plant3DViewer.exe.
/// </summary>
public static class DwgLinkProtocol
{
    public const string ActionPing = "ping";
    public const string ActionRefresh = "refresh";
    public const int MaxIpcMessageBytes = 4 * 1024 * 1024;

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>
    /// Returns a deterministic, current-user-scoped local Windows Named Pipe base name (no network sockets).
    /// Paired with PipeOptions.CurrentUserOnly on the pipe server.
    /// </summary>
    public static string GetCurrentUserPipeName()
    {
        string identityKey = $"{Environment.UserDomainName}\\{Environment.UserName}".ToUpperInvariant();
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(identityKey));
        string suffix = Convert.ToHexString(hash.AsSpan(0, 8)).ToLowerInvariant();
        return $"Plant3DtoHTML.DwgLink.v1.{suffix}";
    }

    /// <summary>
    /// Returns a per-process, current-user-scoped local Named Pipe name so multiple AutoCAD instances
    /// (e.g. Plant 3D 2026 &amp; 2027, or overlapping restarts) can all listen concurrently without locking each other out.
    /// </summary>
    public static string GetCurrentUserPipeName(int processId)
    {
        if (processId <= 0)
            throw new ArgumentOutOfRangeException(nameof(processId), "Process ID must be positive.");
        return $"{GetCurrentUserPipeName()}.{processId}";
    }

    /// <summary>
    /// Enumerates active local Windows Named Pipes matching either <paramref name="basePipePrefix"/> exactly
    /// or per-process pipes formatted as <c>{basePipePrefix}.{pid}</c>.
    /// </summary>
    public static List<string> EnumeratePipeNames(string basePipePrefix)
    {
        if (string.IsNullOrWhiteSpace(basePipePrefix))
            return new List<string>();

        if (!OperatingSystem.IsWindows())
            return new List<string> { basePipePrefix };

        const string pipeRoot = @"\\.\pipe\";
        var matches = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        bool enumeratedOk = false;
        try
        {
            foreach (string rawEntry in Directory.GetFiles(pipeRoot, basePipePrefix + "*"))
            {
                string candidate = rawEntry.StartsWith(pipeRoot, StringComparison.OrdinalIgnoreCase)
                    ? rawEntry[pipeRoot.Length..]
                    : Path.GetFileName(rawEntry);

                if (IsMatchingPipeName(candidate, basePipePrefix) && seen.Add(candidate))
                    matches.Add(candidate);
            }
            enumeratedOk = true;
        }
        catch
        {
            enumeratedOk = false;
        }

        // Fallback to probing running AutoCAD PIDs if NPFS enumeration threw, or returned empty for the real user pipe
        if (!enumeratedOk ||
            (matches.Count == 0 &&
             string.Equals(basePipePrefix, GetCurrentUserPipeName(), StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                foreach (var proc in System.Diagnostics.Process.GetProcessesByName("acad"))
                {
                    try
                    {
                        string pidPipe = $"{basePipePrefix}.{proc.Id}";
                        if (seen.Add(pidPipe))
                            matches.Add(pidPipe);
                    }
                    finally
                    {
                        proc.Dispose();
                    }
                }
            }
            catch
            {
                // Ignore process enumeration failures
            }

            if (!enumeratedOk && seen.Add(basePipePrefix))
                matches.Add(basePipePrefix);
        }

        return matches;
    }

    public static List<string> EnumerateCurrentUserPipeNames() =>
        EnumeratePipeNames(GetCurrentUserPipeName());

    public static bool IsMatchingPipeName(string candidateName, string basePipePrefix)
    {
        if (string.IsNullOrWhiteSpace(candidateName) || string.IsNullOrWhiteSpace(basePipePrefix))
            return false;

        if (string.Equals(candidateName, basePipePrefix, StringComparison.OrdinalIgnoreCase))
            return true;

        if (candidateName.Length <= basePipePrefix.Length + 1 ||
            candidateName[basePipePrefix.Length] != '.' ||
            !candidateName.StartsWith(basePipePrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        ReadOnlySpan<char> pidSpan = candidateName.AsSpan(basePipePrefix.Length + 1);
        return int.TryParse(
            pidSpan,
            System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture,
            out int pid) && pid > 0;
    }

    public static async Task WriteMessageAsync<T>(Stream stream, T message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(message, JsonOptions);
        if (payload.Length > MaxIpcMessageBytes)
            throw new InvalidDataException($"IPC message exceeds maximum size ({payload.Length} bytes).");

        byte[] lenBuf = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(lenBuf, payload.Length);
        await stream.WriteAsync(lenBuf, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<T?> ReadMessageAsync<T>(Stream stream, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        byte[] lenBuf = new byte[4];
        int headerRead = 0;
        while (headerRead < 4)
        {
            int n = await stream.ReadAsync(lenBuf.AsMemory(headerRead, 4 - headerRead), cancellationToken).ConfigureAwait(false);
            if (n == 0)
            {
                if (headerRead == 0) return default;
                throw new EndOfStreamException("Unexpected end of IPC stream while reading frame length.");
            }
            headerRead += n;
        }

        int payloadLen = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
        if (payloadLen <= 0 || payloadLen > MaxIpcMessageBytes)
            throw new InvalidDataException($"Invalid IPC frame length: {payloadLen}.");

        byte[] payload = new byte[payloadLen];
        await stream.ReadExactlyAsync(payload, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(payload, JsonOptions);
    }
}

/// <summary>
/// Binary staging container ("P3DS" v1) used to pass freshly compiled P3DW chunks and metadata
/// from AutoCAD Plant 3D to Plant3DViewer.exe when refreshing an encrypted .p3dview file
/// without ever transmitting passwords or AES keys over IPC.
/// </summary>
public sealed class DwgStagingPayload
{
    private static ReadOnlySpan<byte> MagicBytes => "P3DS"u8;
    private const ushort FormatVersion = 1;
    private const int MaxMetaBytes = 8 * 1024 * 1024;
    private const int MaxChunkCount = 100_000;

    public string ExportId { get; set; } = string.Empty;
    public string ModelTitle { get; set; } = "Plant 3D Model";
    public string Unit { get; set; } = "mm";
    public double[]? WorldOriginCad { get; set; }
    public DwgSourceLinkMetadata? SourceLink { get; set; }
    public int TotalComponents { get; set; }
    public long TotalTriangles { get; set; }
    public string CreatedUtc { get; set; } = string.Empty;
    public List<byte[]> Chunks { get; set; } = new();
    public List<P3dViewSourceLayer>? SourceLayers { get; set; }
    public List<LayeredStagingEntry>? Layers { get; set; }

    private sealed class StagingMetaDto
    {
        public string ExportId { get; set; } = string.Empty;
        public string ModelTitle { get; set; } = "Plant 3D Model";
        public string Unit { get; set; } = "mm";
        public double[]? WorldOriginCad { get; set; }
        public DwgSourceLinkMetadata? SourceLink { get; set; }
        public int TotalComponents { get; set; }
        public long TotalTriangles { get; set; }
        public string CreatedUtc { get; set; } = string.Empty;
        public List<P3dViewSourceLayer>? SourceLayers { get; set; }
        public List<LayeredStagingEntry>? Layers { get; set; }
    }

    public static string GetDefaultStagingDirectory()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData))
            localAppData = Path.GetTempPath();
        return Path.Combine(localAppData, "Plant3DtoHTML", "staging");
    }

    public static DwgStagingPayload CreateFromCompiled(CompiledScene compiled, IReadOnlyList<byte[]> chunks)
    {
        ArgumentNullException.ThrowIfNull(compiled);
        ArgumentNullException.ThrowIfNull(chunks);

        string exportId = string.IsNullOrWhiteSpace(compiled.ExportId)
            ? Guid.NewGuid().ToString("N")
            : compiled.ExportId;

        return new DwgStagingPayload
        {
            ExportId = exportId,
            ModelTitle = compiled.ModelTitle,
            Unit = CoordinateConverter.GetUnitShortName(compiled.SourceUnit),
            WorldOriginCad = new double[] { compiled.WorldOriginCad.X, compiled.WorldOriginCad.Y, compiled.WorldOriginCad.Z },
            SourceLink = compiled.SourceLink,
            TotalComponents = compiled.Components.Count,
            TotalTriangles = compiled.TotalTriangles,
            CreatedUtc = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
            Chunks = new List<byte[]>(chunks)
        };
    }

    public static DwgStagingPayload CreateFromLayered(
        string modelTitle,
        string unit,
        double[]? worldOriginCad,
        IReadOnlyList<LayeredStagingEntry> layers,
        DwgSourceLinkMetadata? sourceLink = null,
        string? exportId = null)
    {
        ArgumentNullException.ThrowIfNull(layers);

        string resolvedExportId = string.IsNullOrWhiteSpace(exportId)
            ? Guid.NewGuid().ToString("N")
            : exportId.Trim();

        var flatChunks = new List<byte[]>();
        var clonedEntries = new List<LayeredStagingEntry>(layers.Count);
        var sourceLayers = new List<P3dViewSourceLayer>(layers.Count);
        int totalComponents = 0;
        long totalTriangles = 0;

        foreach (var entry in layers)
        {
            if (entry == null) continue;
            P3dViewSourceLayer layerClone = (entry.Layer ?? new P3dViewSourceLayer()).Clone();
            var entryChunks = new List<byte[]>();

            if (entry.Reused)
            {
                layerClone.FirstChunkIndex = 0;
                layerClone.ChunkCount = 0;
            }
            else
            {
                layerClone.FirstChunkIndex = flatChunks.Count;
                if (entry.Chunks is { Count: > 0 })
                {
                    foreach (byte[] chunk in entry.Chunks)
                    {
                        flatChunks.Add(chunk);
                        entryChunks.Add(chunk);
                    }
                }
                layerClone.ChunkCount = entryChunks.Count;
                totalComponents += layerClone.ComponentCount;
                totalTriangles += layerClone.TriangleCount;
            }

            clonedEntries.Add(new LayeredStagingEntry
            {
                Layer = layerClone,
                Reused = entry.Reused,
                Chunks = entryChunks
            });
            sourceLayers.Add(layerClone);
        }

        return new DwgStagingPayload
        {
            ExportId = resolvedExportId,
            ModelTitle = string.IsNullOrWhiteSpace(modelTitle) ? "Plant 3D Model" : modelTitle,
            Unit = string.IsNullOrWhiteSpace(unit) ? "mm" : unit,
            WorldOriginCad = worldOriginCad is { Length: 3 } ? (double[])worldOriginCad.Clone() : null,
            SourceLink = sourceLink,
            TotalComponents = totalComponents,
            TotalTriangles = totalTriangles,
            CreatedUtc = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
            Chunks = flatChunks,
            SourceLayers = sourceLayers,
            Layers = clonedEntries
        };
    }

    /// <summary>
    /// Atomically writes staged geometry chunks and metadata to a unique file inside the current user's
    /// staging directory and returns the full staging file path.
    /// </summary>
    public static string WriteToFile(DwgStagingPayload payload, string? stagingDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(payload);

        string dir = string.IsNullOrWhiteSpace(stagingDirectory)
            ? GetDefaultStagingDirectory()
            : Path.GetFullPath(stagingDirectory);
        Directory.CreateDirectory(dir);

        string fileId = Guid.NewGuid().ToString("N");
        string targetPath = Path.Combine(dir, $"stage_{fileId}.p3dstage");
        WriteToExactPath(payload, targetPath);
        return targetPath;
    }

    /// <summary>
    /// Atomically writes staged geometry chunks and layered metadata to an exact target file path.
    /// </summary>
    public static void WriteToExactPath(DwgStagingPayload payload, string targetFilePath)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetFilePath);

        List<byte[]> effectiveChunks;
        List<LayeredStagingEntry>? effectiveLayers = null;
        List<P3dViewSourceLayer>? effectiveSourceLayers = payload.SourceLayers?.Select(l => l.Clone()).ToList();

        if (payload.Layers is { Count: > 0 })
        {
            bool anyEntryHasInlineChunks = payload.Layers.Any(l => l != null && !l.Reused && l.Chunks is { Count: > 0 });
            if (anyEntryHasInlineChunks)
            {
                effectiveChunks = new List<byte[]>();
                effectiveLayers = new List<LayeredStagingEntry>(payload.Layers.Count);
                effectiveSourceLayers = new List<P3dViewSourceLayer>(payload.Layers.Count);

                foreach (var entry in payload.Layers)
                {
                    if (entry == null) continue;
                    P3dViewSourceLayer layerClone = (entry.Layer ?? new P3dViewSourceLayer()).Clone();
                    if (entry.Reused)
                    {
                        layerClone.FirstChunkIndex = 0;
                        layerClone.ChunkCount = 0;
                    }
                    else
                    {
                        layerClone.FirstChunkIndex = effectiveChunks.Count;
                        if (entry.Chunks is { Count: > 0 })
                            effectiveChunks.AddRange(entry.Chunks);
                        layerClone.ChunkCount = entry.Chunks?.Count ?? 0;
                    }

                    effectiveLayers.Add(new LayeredStagingEntry
                    {
                        Layer = layerClone,
                        Reused = entry.Reused
                    });
                    effectiveSourceLayers.Add(layerClone);
                }
            }
            else
            {
                effectiveChunks = payload.Chunks != null ? new List<byte[]>(payload.Chunks) : new List<byte[]>();
                effectiveLayers = payload.Layers
                    .Where(l => l != null)
                    .Select(l => new LayeredStagingEntry
                    {
                        Layer = (l.Layer ?? new P3dViewSourceLayer()).Clone(),
                        Reused = l.Reused
                    })
                    .ToList();
                effectiveSourceLayers ??= effectiveLayers.Select(l => l.Layer.Clone()).ToList();

                foreach (var entry in effectiveLayers)
                {
                    if (entry.Reused || entry.Layer.ChunkCount == 0) continue;
                    if (entry.Layer.FirstChunkIndex < 0 ||
                        entry.Layer.ChunkCount < 0 ||
                        entry.Layer.FirstChunkIndex + entry.Layer.ChunkCount > effectiveChunks.Count)
                    {
                        throw new ArgumentException(
                            $"Layer '{entry.Layer.LayerKey}' chunk slice [{entry.Layer.FirstChunkIndex}..+{entry.Layer.ChunkCount}) exceeds staging chunk count ({effectiveChunks.Count}).",
                            nameof(payload));
                    }
                }
            }
        }
        else
        {
            if (payload.Chunks == null || payload.Chunks.Count == 0)
                throw new ArgumentException("At least one compiled P3DW chunk is required.", nameof(payload));
            effectiveChunks = payload.Chunks;
        }

        if (effectiveChunks.Count > MaxChunkCount)
            throw new ArgumentOutOfRangeException(nameof(payload), $"Chunk count exceeds maximum ({MaxChunkCount}).");

        string fullTarget = Path.GetFullPath(targetFilePath);
        string dir = Path.GetDirectoryName(fullTarget) ?? ".";
        Directory.CreateDirectory(dir);
        string tempPath = Path.Combine(dir, $".{Path.GetFileName(fullTarget)}.{Guid.NewGuid():N}.tmp");

        var meta = new StagingMetaDto
        {
            ExportId = string.IsNullOrWhiteSpace(payload.ExportId) ? Guid.NewGuid().ToString("N") : payload.ExportId,
            ModelTitle = string.IsNullOrWhiteSpace(payload.ModelTitle) ? "Plant 3D Model" : payload.ModelTitle,
            Unit = string.IsNullOrWhiteSpace(payload.Unit) ? "mm" : payload.Unit,
            WorldOriginCad = payload.WorldOriginCad is { Length: 3 } ? (double[])payload.WorldOriginCad.Clone() : null,
            SourceLink = payload.SourceLink,
            TotalComponents = payload.TotalComponents,
            TotalTriangles = payload.TotalTriangles,
            CreatedUtc = string.IsNullOrWhiteSpace(payload.CreatedUtc)
                ? DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ")
                : payload.CreatedUtc,
            SourceLayers = effectiveSourceLayers,
            Layers = effectiveLayers
        };

        byte[] metaBytes = JsonSerializer.SerializeToUtf8Bytes(meta, DwgLinkProtocol.JsonOptions);
        if (metaBytes.Length == 0 || metaBytes.Length > MaxMetaBytes)
            throw new InvalidDataException($"Staging metadata exceeds bounds ({metaBytes.Length} bytes).");

        try
        {
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(MagicBytes);
                Span<byte> u16 = stackalloc byte[2];
                BinaryPrimitives.WriteUInt16LittleEndian(u16, FormatVersion);
                fs.Write(u16);

                WriteInt32LE(fs, metaBytes.Length);
                fs.Write(metaBytes);

                WriteInt32LE(fs, effectiveChunks.Count);
                for (int i = 0; i < effectiveChunks.Count; i++)
                {
                    byte[] chunk = effectiveChunks[i] ?? throw new ArgumentException($"Staging chunk {i} is null.", nameof(payload));
                    WriteInt32LE(fs, chunk.Length);
                    fs.Write(chunk);
                }

                fs.Flush(flushToDisk: true);
            }

            File.Move(tempPath, fullTarget, overwrite: true);
        }
        catch
        {
            TryDelete(tempPath);
            throw;
        }
    }

    public static DwgStagingPayload ReadFromFile(string stagingFilePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stagingFilePath);

        using var fs = new FileStream(stagingFilePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        Span<byte> header = stackalloc byte[6];
        fs.ReadExactly(header);

        if (!header[..4].SequenceEqual(MagicBytes))
            throw new InvalidDataException("Invalid staging file magic bytes (expected 'P3DS').");

        ushort version = BinaryPrimitives.ReadUInt16LittleEndian(header.Slice(4, 2));
        if (version != FormatVersion)
            throw new InvalidDataException($"Unsupported staging file version {version}.");

        int metaLen = ReadInt32LE(fs);
        if (metaLen <= 0 || metaLen > MaxMetaBytes || metaLen > fs.Length - fs.Position)
            throw new InvalidDataException($"Invalid staging metadata length: {metaLen}.");

        byte[] metaBytes = new byte[metaLen];
        fs.ReadExactly(metaBytes);
        StagingMetaDto meta = JsonSerializer.Deserialize<StagingMetaDto>(metaBytes, DwgLinkProtocol.JsonOptions)
            ?? throw new InvalidDataException("Empty staging metadata JSON.");

        int chunkCount = ReadInt32LE(fs);
        bool isLayered = meta.Layers is { Count: > 0 } || meta.SourceLayers is { Count: > 0 };
        if (chunkCount < 0 || (!isLayered && chunkCount == 0) || chunkCount > MaxChunkCount)
            throw new InvalidDataException($"Invalid staging chunk count: {chunkCount}.");

        var chunks = new List<byte[]>(chunkCount);
        for (int i = 0; i < chunkCount; i++)
        {
            int chunkLen = ReadInt32LE(fs);
            if (chunkLen < 0 || chunkLen > fs.Length - fs.Position)
                throw new InvalidDataException($"Invalid staging chunk[{i}] length: {chunkLen}.");

            byte[] chunk = new byte[chunkLen];
            fs.ReadExactly(chunk);
            chunks.Add(chunk);
        }

        if (fs.Position != fs.Length)
            throw new InvalidDataException("Unexpected trailing bytes in staging file.");

        if (meta.Layers is { Count: > 0 })
        {
            foreach (var entry in meta.Layers)
            {
                if (entry == null) continue;
                entry.Layer ??= new P3dViewSourceLayer();
                entry.Chunks = new List<byte[]>();
                if (entry.Reused || entry.Layer.ChunkCount <= 0)
                    continue;

                if (entry.Layer.FirstChunkIndex < 0 ||
                    entry.Layer.FirstChunkIndex + entry.Layer.ChunkCount > chunks.Count)
                {
                    throw new InvalidDataException(
                        $"Staging layer '{entry.Layer.LayerKey}' chunk slice [{entry.Layer.FirstChunkIndex}..+{entry.Layer.ChunkCount}) is out of range ({chunks.Count}).");
                }

                for (int k = 0; k < entry.Layer.ChunkCount; k++)
                {
                    entry.Chunks.Add(chunks[entry.Layer.FirstChunkIndex + k]);
                }
            }
        }

        return new DwgStagingPayload
        {
            ExportId = meta.ExportId,
            ModelTitle = meta.ModelTitle,
            Unit = meta.Unit,
            WorldOriginCad = meta.WorldOriginCad,
            SourceLink = meta.SourceLink,
            TotalComponents = meta.TotalComponents,
            TotalTriangles = meta.TotalTriangles,
            CreatedUtc = meta.CreatedUtc,
            Chunks = chunks,
            SourceLayers = meta.SourceLayers,
            Layers = meta.Layers
        };
    }

    public static void TryDelete(string? stagingFilePath)
    {
        if (string.IsNullOrWhiteSpace(stagingFilePath))
            return;
        try
        {
            if (File.Exists(stagingFilePath))
                File.Delete(stagingFilePath);
        }
        catch
        {
            // Ignore cleanup errors
        }
    }

    private static void WriteInt32LE(Stream s, int value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(buf, value);
        s.Write(buf);
    }

    private static int ReadInt32LE(Stream s)
    {
        Span<byte> buf = stackalloc byte[4];
        s.ReadExactly(buf);
        return BinaryPrimitives.ReadInt32LittleEndian(buf);
    }
}
