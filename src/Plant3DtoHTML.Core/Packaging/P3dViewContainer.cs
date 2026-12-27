using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Plant3DtoHTML.Core.Links;
using Plant3DtoHTML.Core.Serialization;

namespace Plant3DtoHTML.Core.Packaging;

public sealed class P3dViewManifest
{
    public int FormatVersion { get; set; } = P3dViewContainer.FormatVersion;
    public string ExportId { get; set; } = string.Empty;
    public string ModelTitle { get; set; } = "Plant 3D Model";
    public string Unit { get; set; } = "mm";
    public bool Encrypted { get; set; }
    public int ChunkCount { get; set; }
    public int AppendedCount { get; set; }
    public long ReviewUpdatedAt { get; set; }
    public int ReviewPinsCount { get; set; }
    public int ReviewViewpointsCount { get; set; }
    public int TotalComponents { get; set; }
    public long TotalTriangles { get; set; }
    public string CreatedUtc { get; set; } = string.Empty;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double[]? WorldOriginCad { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DwgSourceLinkMetadata? SourceLink { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<P3dViewSourceLayer>? SourceLayers { get; set; }
}

public sealed record P3dViewAppendedPackage(string Title, byte[] PayloadBytes);

public sealed class P3dViewWriteInput
{
    public string ExportId { get; set; } = string.Empty;
    public string ModelTitle { get; set; } = "Plant 3D Model";
    public string Unit { get; set; } = "mm";
    public IReadOnlyList<byte[]> Chunks { get; set; } = Array.Empty<byte[]>();
    public IReadOnlyList<P3dViewAppendedPackage>? AppendedPackages { get; set; }
    public string? ReviewJson { get; set; }
    public long ReviewUpdatedAt { get; set; }
    public int ReviewPinsCount { get; set; }
    public int ReviewViewpointsCount { get; set; }
    public int TotalComponents { get; set; }
    public long TotalTriangles { get; set; }
    public string? CreatedUtc { get; set; }
    public double[]? WorldOriginCad { get; set; }
    public DwgSourceLinkMetadata? SourceLink { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<P3dViewSourceLayer>? SourceLayers { get; set; }
}

public sealed class P3dViewOpenResult
{
    public P3dViewManifest Manifest { get; init; } = new();
    public List<byte[]> Chunks { get; init; } = new();
    public List<P3dViewAppendedPackage> AppendedPackages { get; init; } = new();
    public string ReviewJson { get; init; } = "{}";
    public byte[]? DerivedKey { get; init; }
    public byte[]? Salt { get; init; }
    public int Iterations { get; init; }
    public string SourceFormat { get; init; } = "p3dview";
}

public sealed class P3dViewReviewReadResult
{
    public P3dViewManifest Manifest { get; init; } = new();
    public string ReviewJson { get; init; } = "{}";
    public string ExportId { get; init; } = string.Empty;
    public long ReviewUpdatedAt { get; init; }
    public int ReviewPinsCount { get; init; }
    public int ReviewViewpointsCount { get; init; }
}

/// <summary>
/// Binary container (.p3dview / P3DV v1) for air-gapped offline desktop Plant 3D models.
/// Supports optional AES-256-GCM authenticated encryption (PBKDF2-HMAC-SHA256, 600,000 iterations)
/// with per-block random 96-bit nonces and explicit AAD binding exportId + section name,
/// fast O(1) tail-only review sync, and atomic in-place review updates preserving geometry bytes.
/// </summary>
public static class P3dViewContainer
{
    public const ushort FormatVersion = 1;
    public const string LegacyBaseLayerKey = "LEGACY_BASE";
    public const int HeaderSize = 32;
    public const byte FlagEncrypted = 0x01;
    public const int SaltSize = 16;
    public const int CryptoHeaderSize = 20; // 16B salt + 4B iterations
    public const int KeySize = 32;          // AES-256
    public const int NonceSize = 12;        // AES-GCM standard 96-bit nonce
    public const int TagSize = 16;          // AES-GCM 128-bit auth tag
    public const int DefaultPbkdf2Iterations = 600_000;

    private const int MinPbkdf2Iterations = 100_000;
    private const int MaxPbkdf2Iterations = 5_000_000;
    private const int MaxManifestBytes = 16 * 1024 * 1024;
    private const int MaxReviewBlockBytes = 128 * 1024 * 1024;
    private const int MaxChunkCount = 100_000;
    private const int MaxAppendedCount = 10_000;
    private const int StreamCopyBufferSize = 81_920;

    private static ReadOnlySpan<byte> MagicBytes => "P3DV"u8;

    private static readonly JsonSerializerOptions ManifestJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly Regex MetaTagRegex = new(
        @"<meta\b[^>]*>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex MetaExportIdNameRegex = new(
        @"\bname\s*=\s*[""']p3d-export-id[""']",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex MetaContentRegex = new(
        @"\bcontent\s*=\s*[""']([^""']*)[""']",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex TitleTagRegex = new(
        @"<title[^>]*>([\s\S]*?)</title>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex InlineChunkPushRegex = new(
        @"chunks\.push\s*\(\s*[""']([A-Za-z0-9+/=\s]+)[""']\s*\)",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex ChunkedReceiveRegex = new(
        @"__P3D_RECEIVE_CHUNK__\s*\(\s*\d+\s*,\s*[""']([A-Za-z0-9+/=\s]+)[""']\s*\)",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex AttrIdRegex = new(
        @"\bid\s*=\s*[""']([^""']+)[""']",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex AttrClassRegex = new(
        @"\bclass\s*=\s*[""']([^""']+)[""']",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private readonly record struct ParsedHeader(
        ushort Version,
        byte Flags,
        int ManifestLength,
        long ReviewBlockOffset,
        int ReviewBlockLength,
        long GeometrySectionLength)
    {
        public bool IsEncrypted => (Flags & FlagEncrypted) != 0;
        public long GeometrySectionOffset => HeaderSize + (long)ManifestLength + (IsEncrypted ? CryptoHeaderSize : 0);
    }

    public static byte[] DeriveKey(string password, ReadOnlySpan<byte> salt, int iterations = DefaultPbkdf2Iterations)
    {
        if (string.IsNullOrEmpty(password))
            throw new CryptographicException("Password cannot be empty.");
        if (salt.Length != SaltSize)
            throw new ArgumentException($"Salt must be exactly {SaltSize} bytes.", nameof(salt));
        ValidateIterations(iterations);

        byte[] key = new byte[KeySize];
        Rfc2898DeriveBytes.Pbkdf2(password.AsSpan(), salt, key, iterations, HashAlgorithmName.SHA256);
        return key;
    }

    public static void ZeroKey(byte[]? key)
    {
        if (key != null && key.Length > 0)
            CryptographicOperations.ZeroMemory(key);
    }

    /// <summary>
    /// Writes a .p3dview (P3DV v1) container atomically via sibling .tmp + File.Move(..., overwrite: true).
    /// Zeroes any derived key material before returning.
    /// </summary>
    public static void Write(string outputPath, P3dViewWriteInput input, string? password = null)
    {
        Write(outputPath, input, password, out byte[]? key, out _);
        ZeroKey(key);
    }

    /// <summary>
    /// Writes a .p3dview (P3DV v1) container atomically and returns ownership of the derived AES-256 key and salt
    /// (both null when unencrypted) so callers like DesktopSessionHost can continue saving/syncing in-session.
    /// </summary>
    public static void Write(
        string outputPath,
        P3dViewWriteInput input,
        string? password,
        out byte[]? derivedKey,
        out byte[]? salt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        ArgumentNullException.ThrowIfNull(input);

        bool encrypt = !string.IsNullOrEmpty(password);
        byte[]? localKey = null;
        byte[]? localSalt = null;

        try
        {
            if (encrypt)
            {
                localSalt = new byte[SaltSize];
                RandomNumberGenerator.Fill(localSalt);
                localKey = DeriveKey(password!, localSalt, DefaultPbkdf2Iterations);
            }

            WriteInternal(outputPath, input, encrypt, localKey, localSalt, encrypt ? DefaultPbkdf2Iterations : 0);
            derivedKey = localKey;
            salt = localSalt;
            localKey = null;
        }
        catch
        {
            ZeroKey(localKey);
            throw;
        }
    }

    /// <summary>
    /// Writes an encrypted .p3dview container atomically using a previously derived 32-byte key and its 16-byte salt
    /// (with fresh random 12-byte GCM nonces for every block). Caller retains ownership of <paramref name="derivedKey"/>.
    /// </summary>
    public static void WriteWithDerivedKey(
        string outputPath,
        P3dViewWriteInput input,
        byte[] derivedKey,
        byte[] salt,
        int iterations = DefaultPbkdf2Iterations)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        ArgumentNullException.ThrowIfNull(input);
        ValidateKey(derivedKey);
        if (salt == null || salt.Length != SaltSize)
            throw new ArgumentException($"Salt must be exactly {SaltSize} bytes.", nameof(salt));
        ValidateIterations(iterations);

        WriteInternal(outputPath, input, encrypt: true, derivedKey, salt, iterations);
    }

    /// <summary>
    /// Reads only the 32-byte header and public manifest JSON (< 1 ms, never reads geometry or review bytes).
    /// </summary>
    public static P3dViewManifest ReadManifest(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        using var fs = OpenReadShared(path);
        ParsedHeader header = ReadAndValidateHeader(fs);
        return ReadAndValidateManifest(fs, header);
    }

    /// <summary>
    /// Opens a full .p3dview container, deriving the AES-256 key if encrypted, verifying GCM tags on every
    /// chunk, appended package, and review block, and returning all payloads.
    /// Throws <see cref="CryptographicException"/> if the password is missing/wrong or any ciphertext/AAD is tampered.
    /// </summary>
    public static P3dViewOpenResult OpenFull(string path, string? password = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        using var fs = OpenReadShared(path);
        ParsedHeader header = ReadAndValidateHeader(fs);
        P3dViewManifest manifest = ReadAndValidateManifest(fs, header);

        byte[]? salt = null;
        int iterations = 0;
        byte[]? derivedKey = null;

        if (header.IsEncrypted)
        {
            if (string.IsNullOrEmpty(password))
                throw new CryptographicException("A password is required to open this encrypted .p3dview file.");

            (salt, iterations) = ReadCryptoHeader(fs);
            derivedKey = DeriveKey(password, salt, iterations);
        }

        var chunks = new List<byte[]>();
        var appended = new List<P3dViewAppendedPackage>();

        try
        {
            if (fs.Position != header.GeometrySectionOffset)
                fs.Seek(header.GeometrySectionOffset, SeekOrigin.Begin);

            long geomEnd = header.ReviewBlockOffset;

            int chunkCount = ReadInt32Bounded(fs, geomEnd, "chunkCount");
            if (chunkCount < 0 || chunkCount > MaxChunkCount)
                throw new InvalidDataException($"Invalid chunk count: {chunkCount}.");
            if (chunkCount != manifest.ChunkCount)
                throw new InvalidDataException($"Manifest chunkCount ({manifest.ChunkCount}) does not match geometry section ({chunkCount}).");

            chunks.Capacity = chunkCount;
            for (int i = 0; i < chunkCount; i++)
            {
                byte[] block = ReadLengthPrefixedBlock(fs, geomEnd, $"chunk[{i}]");
                if (header.IsEncrypted)
                {
                    byte[] aad = BuildChunkAad(manifest.ExportId, i);
                    chunks.Add(DecryptBlock(derivedKey!, block, aad));
                }
                else
                {
                    chunks.Add(block);
                }
            }

            int appendedCount = ReadInt32Bounded(fs, geomEnd, "appendedCount");
            if (appendedCount < 0 || appendedCount > MaxAppendedCount)
                throw new InvalidDataException($"Invalid appended package count: {appendedCount}.");
            if (appendedCount != manifest.AppendedCount)
                throw new InvalidDataException($"Manifest appendedCount ({manifest.AppendedCount}) does not match geometry section ({appendedCount}).");

            appended.Capacity = appendedCount;
            for (int i = 0; i < appendedCount; i++)
            {
                byte[] block = ReadLengthPrefixedBlock(fs, geomEnd, $"appended[{i}]");
                byte[] plainRecord = header.IsEncrypted
                    ? DecryptBlock(derivedKey!, block, BuildAppendedAad(manifest.ExportId, i))
                    : block;
                try
                {
                    appended.Add(DeserializeAppendedRecord(plainRecord));
                }
                finally
                {
                    if (header.IsEncrypted)
                        CryptographicOperations.ZeroMemory(plainRecord);
                }
            }

            if (fs.Position != header.ReviewBlockOffset)
                throw new InvalidDataException("Geometry section length mismatch before review block.");

            byte[] reviewBlock = ReadExactBytes(fs, header.ReviewBlockLength);
            string reviewJson = DecodeReviewBlock(reviewBlock, header.IsEncrypted, derivedKey, manifest.ExportId);

            return new P3dViewOpenResult
            {
                Manifest = manifest,
                Chunks = chunks,
                AppendedPackages = appended,
                ReviewJson = reviewJson,
                DerivedKey = derivedKey,
                Salt = salt,
                Iterations = iterations,
                SourceFormat = "p3dview"
            };
        }
        catch
        {
            ZeroKey(derivedKey);
            foreach (byte[] c in chunks)
                CryptographicOperations.ZeroMemory(c);
            foreach (var a in appended)
                CryptographicOperations.ZeroMemory(a.PayloadBytes);
            throw;
        }
    }

    /// <summary>
    /// Fast O(1) tail-only sync reader: verifies the 32-byte header and manifest, seeks directly to
    /// ReviewBlockOffset at EOF (skipping all 3D geometry bytes), and reads/decrypts only the review JSON.
    /// </summary>
    public static P3dViewReviewReadResult ReadReviewOnly(string path, byte[]? derivedKey = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        using var fs = OpenReadShared(path);
        ParsedHeader header = ReadAndValidateHeader(fs);
        P3dViewManifest manifest = ReadAndValidateManifest(fs, header);

        if (header.IsEncrypted)
            ValidateKey(derivedKey);

        fs.Seek(header.ReviewBlockOffset, SeekOrigin.Begin);
        byte[] reviewBlock = ReadExactBytes(fs, header.ReviewBlockLength);
        string reviewJson = DecodeReviewBlock(reviewBlock, header.IsEncrypted, derivedKey, manifest.ExportId);

        return new P3dViewReviewReadResult
        {
            Manifest = manifest,
            ReviewJson = reviewJson,
            ExportId = manifest.ExportId,
            ReviewUpdatedAt = manifest.ReviewUpdatedAt,
            ReviewPinsCount = manifest.ReviewPinsCount,
            ReviewViewpointsCount = manifest.ReviewViewpointsCount
        };
    }

    /// <summary>
    /// Atomically updates the EOF review block (and optionally the appended packages section) via sibling .tmp +
    /// File.Move(..., overwrite: true). When <paramref name="appendedPackages"/> is null, the entire binary
    /// Geometry Section is stream-copied bit-for-bit untouched. If encrypted, validates <paramref name="derivedKey"/>
    /// against the existing review block before writing and re-encrypts with a fresh random 96-bit nonce.
    /// </summary>
    public static void UpdateReviewAtomic(
        string path,
        string reviewJson,
        long reviewUpdatedAt,
        int reviewPinsCount,
        int reviewViewpointsCount,
        IReadOnlyList<P3dViewAppendedPackage>? appendedPackages = null,
        byte[]? derivedKey = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        string fullPath = Path.GetFullPath(path);
        string dir = Path.GetDirectoryName(fullPath) ?? ".";
        Directory.CreateDirectory(dir);
        string tempPath = CreateSiblingTempPath(fullPath);

        try
        {
            using (var srcFs = OpenReadShared(fullPath))
            {
                ParsedHeader oldHeader = ReadAndValidateHeader(srcFs);
                P3dViewManifest manifest = ReadAndValidateManifest(srcFs, oldHeader);

                byte[]? cryptoHeaderBytes = null;
                if (oldHeader.IsEncrypted)
                {
                    ValidateKey(derivedKey);
                    cryptoHeaderBytes = ReadExactBytes(srcFs, CryptoHeaderSize);

                    // Validate key authenticity against existing review block BEFORE rewriting file
                    srcFs.Seek(oldHeader.ReviewBlockOffset, SeekOrigin.Begin);
                    byte[] existingReviewBlock = ReadExactBytes(srcFs, oldHeader.ReviewBlockLength);
                    byte[] verifiedPlain = DecryptBlock(derivedKey!, existingReviewBlock, BuildReviewAad(manifest.ExportId));
                    CryptographicOperations.ZeroMemory(verifiedPlain);
                }

                long rawCopyLength;
                byte[]? newAppendedSectionBytes = null;

                if (appendedPackages == null)
                {
                    rawCopyLength = oldHeader.GeometrySectionLength;
                }
                else
                {
                    // Preserve all primary model chunks untouched; rebuild only the appended-packages tail of Geometry Section
                    srcFs.Seek(oldHeader.GeometrySectionOffset, SeekOrigin.Begin);
                    long geomEnd = oldHeader.ReviewBlockOffset;
                    int chunkCount = ReadInt32Bounded(srcFs, geomEnd, "chunkCount");
                    if (chunkCount != manifest.ChunkCount)
                        throw new InvalidDataException($"Manifest chunkCount ({manifest.ChunkCount}) does not match geometry section ({chunkCount}).");

                    for (int i = 0; i < chunkCount; i++)
                    {
                        int blockLen = ReadInt32Bounded(srcFs, geomEnd, $"chunk[{i}].length");
                        if (blockLen < 0 || blockLen > geomEnd - srcFs.Position)
                            throw new InvalidDataException($"Invalid chunk[{i}] length ({blockLen}).");
                        srcFs.Seek(blockLen, SeekOrigin.Current);
                    }

                    rawCopyLength = srcFs.Position - oldHeader.GeometrySectionOffset;
                    newAppendedSectionBytes = BuildAppendedSectionBytes(
                        appendedPackages,
                        oldHeader.IsEncrypted,
                        derivedKey,
                        manifest.ExportId);

                    manifest.AppendedCount = appendedPackages.Count;
                }

                manifest.ReviewUpdatedAt = reviewUpdatedAt;
                manifest.ReviewPinsCount = reviewPinsCount;
                manifest.ReviewViewpointsCount = reviewViewpointsCount;

                byte[] newManifestBytes = SerializeManifest(manifest);
                byte[] newReviewBlockBytes = EncodeReviewBlock(reviewJson, oldHeader.IsEncrypted, derivedKey, manifest.ExportId);

                long newGeometryLength = rawCopyLength + (newAppendedSectionBytes?.Length ?? 0L);
                long newGeometryOffset = HeaderSize + (long)newManifestBytes.Length + (oldHeader.IsEncrypted ? CryptoHeaderSize : 0L);
                long newReviewOffset = newGeometryOffset + newGeometryLength;

                byte[] headerBytes = BuildHeaderBytes(
                    oldHeader.Flags,
                    newManifestBytes.Length,
                    newReviewOffset,
                    newReviewBlockBytes.Length,
                    newGeometryLength);

                using (var dstFs = OpenWriteTemp(tempPath))
                {
                    dstFs.Write(headerBytes);
                    dstFs.Write(newManifestBytes);
                    if (cryptoHeaderBytes != null)
                        dstFs.Write(cryptoHeaderBytes);

                    srcFs.Seek(oldHeader.GeometrySectionOffset, SeekOrigin.Begin);
                    CopyExactBytes(srcFs, dstFs, rawCopyLength);

                    if (newAppendedSectionBytes != null && newAppendedSectionBytes.Length > 0)
                        dstFs.Write(newAppendedSectionBytes);

                    dstFs.Write(newReviewBlockBytes);
                    dstFs.Flush(flushToDisk: true);
                }
            }

            MoveAtomicWithRetry(tempPath, fullPath);
        }
        catch
        {
            TryDeleteQuietly(tempPath);
            throw;
        }
    }

    /// <summary>
    /// Splices freshly compiled replacement layer chunks into an existing multi-layer chunk list
    /// while keeping every unchanged layer's chunk byte arrays untouched bit-for-bit.
    /// </summary>
    public static (
        List<byte[]> Chunks,
        List<P3dViewSourceLayer> Layers,
        int TotalComponents,
        long TotalTriangles,
        DwgSourceLinkMetadata? UpdatedSourceLink)
    SpliceLayers(
        IReadOnlyList<byte[]> existingChunks,
        IReadOnlyList<P3dViewSourceLayer> existingLayers,
        IReadOnlyDictionary<string, (List<byte[]> NewChunks, P3dViewSourceLayer NewLayer)> replacements,
        DwgSourceLinkMetadata? existingSourceLink = null)
    {
        ArgumentNullException.ThrowIfNull(existingChunks);
        ArgumentNullException.ThrowIfNull(existingLayers);
        ArgumentNullException.ThrowIfNull(replacements);

        var repByKey = new Dictionary<string, (List<byte[]> NewChunks, P3dViewSourceLayer NewLayer)>(
            replacements.Count,
            StringComparer.OrdinalIgnoreCase);
        foreach (var kv in replacements)
        {
            if (!string.IsNullOrWhiteSpace(kv.Key))
                repByKey[kv.Key] = kv.Value;
        }

        var consumed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var outChunks = new List<byte[]>(existingChunks.Count);
        var outLayers = new List<P3dViewSourceLayer>(existingLayers.Count + repByKey.Count);
        int totalComponents = 0;
        long totalTriangles = 0;

        foreach (var existing in existingLayers)
        {
            if (existing == null) continue;

            if (!string.IsNullOrWhiteSpace(existing.LayerKey) &&
                repByKey.TryGetValue(existing.LayerKey, out var rep))
            {
                consumed.Add(existing.LayerKey);
                P3dViewSourceLayer newLayer = (rep.NewLayer ?? existing).Clone();
                newLayer.FirstChunkIndex = outChunks.Count;
                int newCount = rep.NewChunks?.Count ?? 0;
                if (rep.NewChunks != null)
                {
                    for (int k = 0; k < rep.NewChunks.Count; k++)
                        outChunks.Add(rep.NewChunks[k]);
                }
                newLayer.ChunkCount = newCount;
                outLayers.Add(newLayer);
                totalComponents += newLayer.ComponentCount;
                totalTriangles += newLayer.TriangleCount;
            }
            else
            {
                if (existing.FirstChunkIndex < 0 ||
                    existing.ChunkCount < 0 ||
                    existing.FirstChunkIndex + existing.ChunkCount > existingChunks.Count)
                {
                    throw new InvalidDataException(
                        $"Existing layer '{existing.LayerKey}' chunk slice [{existing.FirstChunkIndex}..+{existing.ChunkCount}) exceeds existing chunk count ({existingChunks.Count}).");
                }

                P3dViewSourceLayer keptLayer = existing.Clone();
                keptLayer.FirstChunkIndex = outChunks.Count;
                for (int k = 0; k < existing.ChunkCount; k++)
                {
                    // Exact byte[] reference preserved bit-for-bit untouched
                    outChunks.Add(existingChunks[existing.FirstChunkIndex + k]);
                }
                keptLayer.ChunkCount = existing.ChunkCount;
                outLayers.Add(keptLayer);
                totalComponents += keptLayer.ComponentCount;
                totalTriangles += keptLayer.TriangleCount;
            }
        }

        // Append any brand-new replacement layers that were not in existingLayers
        foreach (var kv in repByKey)
        {
            if (consumed.Contains(kv.Key))
                continue;

            P3dViewSourceLayer appendedLayer = (kv.Value.NewLayer ?? new P3dViewSourceLayer { LayerKey = kv.Key }).Clone();
            if (string.IsNullOrWhiteSpace(appendedLayer.LayerKey))
                appendedLayer.LayerKey = kv.Key;
            appendedLayer.FirstChunkIndex = outChunks.Count;
            int addedCount = kv.Value.NewChunks?.Count ?? 0;
            if (kv.Value.NewChunks != null)
            {
                for (int k = 0; k < kv.Value.NewChunks.Count; k++)
                    outChunks.Add(kv.Value.NewChunks[k]);
            }
            appendedLayer.ChunkCount = addedCount;
            outLayers.Add(appendedLayer);
            totalComponents += appendedLayer.ComponentCount;
            totalTriangles += appendedLayer.TriangleCount;
        }

        DwgSourceLinkMetadata? updatedLink = BuildSourceLinkFromLayers(outLayers, existingSourceLink);
        return (outChunks, outLayers, totalComponents, totalTriangles, updatedLink);
    }

    /// <summary>
    /// Rebuilds the flat chunk list and layer table from an ordered FullWithLayerReuse / FullUpgrade
    /// layer list, copying unchanged (Reused=true) layer chunks untouched bit-for-bit from <paramref name="existingChunks"/>.
    /// Supports added, removed, and reordered XREFs when Master.dwg changes, and optionally preserves any
    /// unlisted federated ("DWG:...") layers from <paramref name="existingLayers"/> bit-for-bit (defense-in-depth).
    /// </summary>
    public static (
        List<byte[]> Chunks,
        List<P3dViewSourceLayer> Layers,
        int TotalComponents,
        long TotalTriangles,
        DwgSourceLinkMetadata? UpdatedSourceLink)
    SpliceOrderedLayers(
        IReadOnlyList<byte[]> existingChunks,
        IReadOnlyList<P3dViewSourceLayer>? existingLayers,
        IReadOnlyList<LayeredStagingEntry> orderedEntries,
        DwgSourceLinkMetadata? baseSourceLink = null,
        bool preserveUnlistedFederatedLayers = true)
    {
        ArgumentNullException.ThrowIfNull(existingChunks);
        ArgumentNullException.ThrowIfNull(orderedEntries);

        var existingByKey = new Dictionary<string, P3dViewSourceLayer>(StringComparer.OrdinalIgnoreCase);
        if (existingLayers != null)
        {
            foreach (var layer in existingLayers)
            {
                if (layer != null && !string.IsNullOrWhiteSpace(layer.LayerKey))
                    existingByKey[layer.LayerKey] = layer;
            }
        }

        var outChunks = new List<byte[]>(existingChunks.Count);
        var outLayers = new List<P3dViewSourceLayer>(orderedEntries.Count + (existingLayers?.Count ?? 0));
        int totalComponents = 0;
        long totalTriangles = 0;

        foreach (var entry in orderedEntries)
        {
            if (entry == null) continue;

            if (entry.Reused)
            {
                string key = entry.Layer?.LayerKey ?? string.Empty;
                if (!existingByKey.TryGetValue(key, out P3dViewSourceLayer? oldLayer))
                {
                    throw new InvalidDataException(
                        $"Cannot reuse layer '{key}': no matching layer exists in the current container.");
                }

                AppendExistingLayerBitForBit(
                    oldLayer,
                    existingChunks,
                    outChunks,
                    outLayers,
                    ref totalComponents,
                    ref totalTriangles);
            }
            else
            {
                AppendIncomingLayer(
                    entry,
                    outChunks,
                    outLayers,
                    ref totalComponents,
                    ref totalTriangles);
            }
        }

        if (preserveUnlistedFederatedLayers && existingLayers is { Count: > 0 })
        {
            var emittedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var emittedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var emitted in outLayers)
            {
                if (emitted == null) continue;
                if (!string.IsNullOrWhiteSpace(emitted.LayerKey))
                    emittedKeys.Add(emitted.LayerKey.Trim());
                if (!string.IsNullOrWhiteSpace(emitted.SourceDwgPath))
                    emittedPaths.Add(DwgLinkTracker.NormalizePathKey(emitted.SourceDwgPath));
                if (emitted.ChildXrefs is { Count: > 0 })
                {
                    foreach (var child in emitted.ChildXrefs)
                    {
                        if (child != null && !string.IsNullOrWhiteSpace(child.Path))
                            emittedPaths.Add(DwgLinkTracker.NormalizePathKey(child.Path));
                    }
                }
            }

            foreach (var existing in existingLayers)
            {
                if (existing == null || !IncrementalRefreshPlanner.IsFederatedLayer(existing))
                    continue;

                string key = existing.LayerKey?.Trim() ?? string.Empty;
                string normPath = !string.IsNullOrWhiteSpace(existing.SourceDwgPath)
                    ? DwgLinkTracker.NormalizePathKey(existing.SourceDwgPath)
                    : string.Empty;

                if ((!string.IsNullOrEmpty(key) && emittedKeys.Contains(key)) ||
                    (!string.IsNullOrEmpty(normPath) && emittedPaths.Contains(normPath)))
                {
                    continue;
                }

                AppendExistingLayerBitForBit(
                    existing,
                    existingChunks,
                    outChunks,
                    outLayers,
                    ref totalComponents,
                    ref totalTriangles);

                if (!string.IsNullOrEmpty(key))
                    emittedKeys.Add(key);
                if (!string.IsNullOrEmpty(normPath))
                    emittedPaths.Add(normPath);
            }
        }

        DwgSourceLinkMetadata? updatedLink = BuildSourceLinkFromLayers(outLayers, baseSourceLink);
        return (outChunks, outLayers, totalComponents, totalTriangles, updatedLink);
    }

    /// <summary>
    /// Applies federated add/replace/remove mutations to an existing model's layer table in-memory:
    /// removes layers in <paramref name="layerKeysToRemove"/> (&lt; 5 ms, 0 AutoCAD calls), replaces matching
    /// remaining layers in-place by LayerKey or normalized SourceDwgPath, preserves untouched layer chunk byte[]
    /// references bit-for-bit, appends brand-new layers in order, and synthesizes a preserved base layer
    /// (HOST or LEGACY_BASE) when upgrading a legacy single-blob model.
    /// Throws <see cref="InvalidOperationException"/> if the resulting model would have 0 geometry chunks.
    /// </summary>
    public static (
        List<byte[]> Chunks,
        List<P3dViewSourceLayer> Layers,
        int TotalComponents,
        long TotalTriangles,
        DwgSourceLinkMetadata? UpdatedSourceLink)
    ApplyLayerMutations(
        IReadOnlyList<byte[]> existingChunks,
        IReadOnlyList<P3dViewSourceLayer>? existingLayers,
        IReadOnlyList<LayeredStagingEntry>? addedOrReplacedLayers,
        IReadOnlyCollection<string>? layerKeysToRemove,
        DwgSourceLinkMetadata? existingSourceLink = null,
        int existingTotalComponents = 0,
        long existingTotalTriangles = 0,
        string? legacyBaseTitle = null)
    {
        ArgumentNullException.ThrowIfNull(existingChunks);

        // 1. Build base layer list (soft-upgrading legacy single-blob models without losing geometry)
        var baseLayers = new List<P3dViewSourceLayer>();
        if (existingLayers is { Count: > 0 })
        {
            foreach (var layer in existingLayers)
            {
                if (layer != null)
                    baseLayers.Add(layer);
            }
        }
        else if (existingChunks.Count > 0)
        {
            bool hasMaster = existingSourceLink?.MasterDwg != null &&
                             !string.IsNullOrWhiteSpace(existingSourceLink.MasterDwg.Path);
            string baseName;
            if (hasMaster)
            {
                string masterStem = !string.IsNullOrWhiteSpace(existingSourceLink!.MasterDwg!.Name)
                    ? Path.GetFileNameWithoutExtension(existingSourceLink.MasterDwg.Name)
                    : Path.GetFileNameWithoutExtension(existingSourceLink.MasterDwg.Path);
                baseName = !string.IsNullOrWhiteSpace(masterStem)
                    ? masterStem
                    : (!string.IsNullOrWhiteSpace(legacyBaseTitle) ? legacyBaseTitle.Trim() : "Master");
            }
            else
            {
                baseName = !string.IsNullOrWhiteSpace(legacyBaseTitle) ? legacyBaseTitle.Trim() : "Base Model";
            }

            List<DwgFileStamp>? preservedChildren = existingSourceLink?.Xrefs is { Count: > 0 }
                ? existingSourceLink.Xrefs
                    .Where(x => x != null && !string.IsNullOrWhiteSpace(x.Path))
                    .Select(x => new DwgFileStamp(x.Name, x.Path, x.LastWriteUtc, x.FileSizeBytes, x.IsXref))
                    .ToList()
                : null;

            baseLayers.Add(new P3dViewSourceLayer
            {
                LayerKey = hasMaster ? IncrementalRefreshPlanner.HostLayerKey : LegacyBaseLayerKey,
                SourceName = baseName,
                SourceDwgPath = hasMaster ? existingSourceLink!.MasterDwg!.Path : string.Empty,
                IsHost = hasMaster,
                LastWriteUtc = hasMaster ? existingSourceLink!.MasterDwg!.LastWriteUtc : default,
                FileSizeBytes = hasMaster ? existingSourceLink!.MasterDwg!.FileSizeBytes : 0,
                ChildXrefs = preservedChildren is { Count: > 0 } ? preservedChildren : null,
                FirstChunkIndex = 0,
                ChunkCount = existingChunks.Count,
                ComponentCount = Math.Max(0, existingTotalComponents),
                TriangleCount = Math.Max(0L, existingTotalTriangles)
            });
        }

        // 2. Normalize removal keys
        var removeKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (layerKeysToRemove != null)
        {
            foreach (string rawKey in layerKeysToRemove)
            {
                if (!string.IsNullOrWhiteSpace(rawKey))
                    removeKeys.Add(rawKey.Trim());
            }
        }

        // 3. Deduplicate and index incoming layers by LayerKey AND normalized SourceDwgPath (last wins)
        var incomingList = new List<LayeredStagingEntry>();
        var incomingByKey = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var incomingByPath = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        if (addedOrReplacedLayers != null)
        {
            foreach (var entry in addedOrReplacedLayers)
            {
                if (entry == null) continue;
                P3dViewSourceLayer layer = entry.Layer ?? new P3dViewSourceLayer();
                string key = layer.LayerKey?.Trim() ?? string.Empty;
                string normPath = !string.IsNullOrWhiteSpace(layer.SourceDwgPath)
                    ? DwgLinkTracker.NormalizePathKey(layer.SourceDwgPath)
                    : string.Empty;

                int existingIncomingIdx = -1;
                if (!string.IsNullOrEmpty(key) && incomingByKey.TryGetValue(key, out int byKeyIdx))
                    existingIncomingIdx = byKeyIdx;
                else if (!string.IsNullOrEmpty(normPath) && incomingByPath.TryGetValue(normPath, out int byPathIdx))
                    existingIncomingIdx = byPathIdx;

                if (existingIncomingIdx >= 0)
                {
                    incomingList[existingIncomingIdx] = entry;
                    if (!string.IsNullOrEmpty(key))
                        incomingByKey[key] = existingIncomingIdx;
                    if (!string.IsNullOrEmpty(normPath))
                        incomingByPath[normPath] = existingIncomingIdx;
                }
                else
                {
                    int idx = incomingList.Count;
                    incomingList.Add(entry);
                    if (!string.IsNullOrEmpty(key))
                        incomingByKey[key] = idx;
                    if (!string.IsNullOrEmpty(normPath))
                        incomingByPath[normPath] = idx;
                }
            }
        }

        bool[] incomingConsumed = new bool[incomingList.Count];
        var outChunks = new List<byte[]>(existingChunks.Count);
        var outLayers = new List<P3dViewSourceLayer>(baseLayers.Count + incomingList.Count);
        int totalComponents = 0;
        long totalTriangles = 0;

        // 4. Process existing layers: remove, replace in-place, or keep untouched bit-for-bit
        foreach (var existing in baseLayers)
        {
            string existingKey = existing.LayerKey?.Trim() ?? string.Empty;
            if (!string.IsNullOrEmpty(existingKey) && removeKeys.Contains(existingKey))
                continue;

            int matchIdx = -1;
            if (!string.IsNullOrEmpty(existingKey) && incomingByKey.TryGetValue(existingKey, out int byKeyIdx))
            {
                matchIdx = byKeyIdx;
            }
            else if (!string.IsNullOrWhiteSpace(existing.SourceDwgPath))
            {
                string existingNormPath = DwgLinkTracker.NormalizePathKey(existing.SourceDwgPath);
                if (incomingByPath.TryGetValue(existingNormPath, out int byPathIdx))
                    matchIdx = byPathIdx;
            }

            if (matchIdx >= 0 && !incomingConsumed[matchIdx])
            {
                incomingConsumed[matchIdx] = true;
                LayeredStagingEntry incoming = incomingList[matchIdx];
                if (incoming.Reused)
                {
                    AppendExistingLayerBitForBit(existing, existingChunks, outChunks, outLayers, ref totalComponents, ref totalTriangles);
                }
                else
                {
                    AppendIncomingLayer(incoming, outChunks, outLayers, ref totalComponents, ref totalTriangles);
                }
            }
            else
            {
                AppendExistingLayerBitForBit(existing, existingChunks, outChunks, outLayers, ref totalComponents, ref totalTriangles);
            }
        }

        // 5. Append brand-new incoming layers in deterministic order
        for (int i = 0; i < incomingList.Count; i++)
        {
            if (incomingConsumed[i])
                continue;

            LayeredStagingEntry incoming = incomingList[i];
            if (incoming.Reused)
            {
                string k = incoming.Layer?.LayerKey ?? string.Empty;
                throw new InvalidDataException($"Cannot reuse layer '{k}': no matching existing layer found.");
            }

            AppendIncomingLayer(incoming, outChunks, outLayers, ref totalComponents, ref totalTriangles);
        }

        if (outChunks.Count == 0)
        {
            throw new InvalidOperationException(
                "Cannot remove the last remaining geometry layer; at least one geometry chunk must remain.");
        }

        // If HOST layer was explicitly removed and no host remains, clear stale MasterDwg stamp
        DwgSourceLinkMetadata? linkBase = existingSourceLink;
        if (linkBase?.MasterDwg != null &&
            removeKeys.Count > 0 &&
            !outLayers.Any(IncrementalRefreshPlanner.IsHostLayer))
        {
            linkBase = new DwgSourceLinkMetadata
            {
                MasterDwg = null,
                Xrefs = linkBase.Xrefs,
                ExportProfile = linkBase.ExportProfile,
                LastExportUtc = linkBase.LastExportUtc,
                IsFederated = linkBase.IsFederated || outLayers.Any(IncrementalRefreshPlanner.IsFederatedLayer)
            };
        }

        DwgSourceLinkMetadata? updatedLink = BuildSourceLinkFromLayers(outLayers, linkBase);
        return (outChunks, outLayers, totalComponents, totalTriangles, updatedLink);
    }

    private static void AppendExistingLayerBitForBit(
        P3dViewSourceLayer existing,
        IReadOnlyList<byte[]> existingChunks,
        List<byte[]> outChunks,
        List<P3dViewSourceLayer> outLayers,
        ref int totalComponents,
        ref long totalTriangles)
    {
        if (existing.FirstChunkIndex < 0 ||
            existing.ChunkCount < 0 ||
            existing.FirstChunkIndex + existing.ChunkCount > existingChunks.Count)
        {
            throw new InvalidDataException(
                $"Existing layer '{existing.LayerKey}' chunk slice [{existing.FirstChunkIndex}..+{existing.ChunkCount}) exceeds existing chunk count ({existingChunks.Count}).");
        }

        P3dViewSourceLayer kept = existing.Clone();
        kept.FirstChunkIndex = outChunks.Count;
        for (int k = 0; k < existing.ChunkCount; k++)
            outChunks.Add(existingChunks[existing.FirstChunkIndex + k]);
        kept.ChunkCount = existing.ChunkCount;

        outLayers.Add(kept);
        totalComponents += kept.ComponentCount;
        totalTriangles += kept.TriangleCount;
    }

    private static void AppendIncomingLayer(
        LayeredStagingEntry incoming,
        List<byte[]> outChunks,
        List<P3dViewSourceLayer> outLayers,
        ref int totalComponents,
        ref long totalTriangles)
    {
        P3dViewSourceLayer fresh = (incoming.Layer ?? new P3dViewSourceLayer()).Clone();
        fresh.FirstChunkIndex = outChunks.Count;
        int count = incoming.Chunks?.Count ?? 0;
        if (incoming.Chunks != null)
        {
            for (int k = 0; k < incoming.Chunks.Count; k++)
                outChunks.Add(incoming.Chunks[k]);
        }
        fresh.ChunkCount = count;

        outLayers.Add(fresh);
        totalComponents += fresh.ComponentCount;
        totalTriangles += fresh.TriangleCount;
    }

    public static DwgSourceLinkMetadata? BuildSourceLinkFromLayers(
        IReadOnlyList<P3dViewSourceLayer> layers,
        DwgSourceLinkMetadata? existingSourceLink = null)
    {
        if ((layers == null || layers.Count == 0) && existingSourceLink == null)
            return null;

        DwgFileStamp? masterStamp = existingSourceLink?.MasterDwg;
        if (layers != null)
        {
            foreach (var layer in layers)
            {
                if (layer != null &&
                    IncrementalRefreshPlanner.IsHostLayer(layer) &&
                    !string.IsNullOrWhiteSpace(layer.SourceDwgPath))
                {
                    string masterName = !string.IsNullOrWhiteSpace(layer.SourceName)
                        ? layer.SourceName
                        : Path.GetFileName(layer.SourceDwgPath);
                    masterStamp = new DwgFileStamp(
                        masterName,
                        layer.SourceDwgPath,
                        layer.LastWriteUtc,
                        layer.FileSizeBytes,
                        isXref: false);
                    break;
                }
            }
        }

        string? masterNorm = !string.IsNullOrWhiteSpace(masterStamp?.Path)
            ? DwgLinkTracker.NormalizePathKey(masterStamp.Path)
            : null;

        var xrefs = new List<DwgFileStamp>();
        var seenXrefPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (layers != null)
        {
            foreach (var layer in layers)
            {
                if (layer == null) continue;

                if (!IncrementalRefreshPlanner.IsHostLayer(layer) &&
                    !string.IsNullOrWhiteSpace(layer.SourceDwgPath))
                {
                    string key = DwgLinkTracker.NormalizePathKey(layer.SourceDwgPath);
                    if ((masterNorm == null || !string.Equals(key, masterNorm, StringComparison.OrdinalIgnoreCase)) &&
                        seenXrefPaths.Add(key))
                    {
                        string xrefName = !string.IsNullOrWhiteSpace(layer.SourceName)
                            ? layer.SourceName
                            : Path.GetFileName(layer.SourceDwgPath);
                        xrefs.Add(new DwgFileStamp(
                            xrefName,
                            layer.SourceDwgPath,
                            layer.LastWriteUtc,
                            layer.FileSizeBytes,
                            isXref: true));
                    }
                }

                if (layer.ChildXrefs is { Count: > 0 })
                {
                    foreach (var child in layer.ChildXrefs)
                    {
                        if (child == null || string.IsNullOrWhiteSpace(child.Path))
                            continue;
                        string childKey = DwgLinkTracker.NormalizePathKey(child.Path);
                        if (masterNorm != null && string.Equals(childKey, masterNorm, StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (seenXrefPaths.Add(childKey))
                        {
                            xrefs.Add(new DwgFileStamp(
                                child.Name,
                                child.Path,
                                child.LastWriteUtc,
                                child.FileSizeBytes,
                                isXref: true));
                        }
                    }
                }
            }
        }

        bool isFederated = existingSourceLink?.IsFederated == true ||
            (masterStamp == null &&
             layers != null &&
             layers.Any(l => l != null && IncrementalRefreshPlanner.IsFederatedLayer(l)));

        return new DwgSourceLinkMetadata
        {
            MasterDwg = masterStamp,
            Xrefs = xrefs,
            ExportProfile = existingSourceLink?.ExportProfile,
            LastExportUtc = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
            IsFederated = isFederated
        };
    }

    /// <summary>
    /// Extracts model chunks, embedded appended .p3dweb packages, and embedded review JSON from a legacy
    /// Plant3DtoHTML SingleHtml or ChunkedFolder HTML file so Plant3DViewer.exe can open it offline.
    /// Enforces strict path-traversal checks when loading external chunk scripts.
    /// </summary>
    public static P3dViewOpenResult ExtractFromLegacyHtml(string htmlPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(htmlPath);

        string fullHtmlPath = Path.GetFullPath(htmlPath);
        string htmlDir = Path.GetFullPath(Path.GetDirectoryName(fullHtmlPath) ?? ".");
        string html = ReadAllTextShared(fullHtmlPath);

        string? metaExportId = ExtractMetaExportId(html);
        string? htmlTitle = ExtractHtmlTitle(html);

        var chunks = new List<byte[]>();
        var appended = new List<P3dViewAppendedPackage>();
        string reviewJson = "{}";
        long reviewUpdatedAt = 0;
        int reviewPinsCount = 0;
        int reviewViewpointsCount = 0;

        bool isChunked = false;
        string? bootExportId = null;
        string? bootModelTitle = null;
        double[]? bootWorldOriginCad = null;
        string? bootSourceUnit = null;
        DwgSourceLinkMetadata? htmlSourceLink = null;
        List<P3dViewSourceLayer>? htmlSourceLayers = null;
        var chunkRelPaths = new List<string>();

        foreach (var (openTag, body) in EnumerateScriptElements(html))
        {
            string? idAttr = MatchAttributeValue(openTag, AttrIdRegex);
            string? classAttr = MatchAttributeValue(openTag, AttrClassRegex);

            if (string.Equals(idAttr, "p3d-boot-manifest", StringComparison.OrdinalIgnoreCase))
            {
                ParseBootManifestScript(
                    body,
                    ref isChunked,
                    ref bootExportId,
                    ref bootModelTitle,
                    ref bootWorldOriginCad,
                    ref bootSourceUnit,
                    chunkRelPaths,
                    chunks);
            }
            else if (HasCssClass(classAttr, "p3d-boot-chunk"))
            {
                foreach (Match m in InlineChunkPushRegex.Matches(body))
                {
                    chunks.Add(Convert.FromBase64String(m.Groups[1].Value));
                }
            }
            else if (HasCssClass(classAttr, "p3d-appended-pkg"))
            {
                TryParseAppendedPkgScript(body, appended);
            }
            else if (string.Equals(idAttr, "p3d-embedded-review-data", StringComparison.OrdinalIgnoreCase))
            {
                string trimmed = body.Trim();
                if (!string.IsNullOrEmpty(trimmed) && trimmed != "{}")
                {
                    if (TryExtractReviewStats(trimmed, out long upd, out int pins, out int vps))
                    {
                        reviewJson = trimmed;
                        reviewUpdatedAt = upd;
                        reviewPinsCount = pins;
                        reviewViewpointsCount = vps;
                    }
                }
            }
            else if (string.Equals(idAttr, "p3d-source-link", StringComparison.OrdinalIgnoreCase))
            {
                string trimmed = body.Trim();
                if (!string.IsNullOrEmpty(trimmed) && trimmed != "{}" && trimmed != "null")
                {
                    try
                    {
                        var parsedLink = JsonSerializer.Deserialize<DwgSourceLinkMetadata>(trimmed, ManifestJsonOptions);
                        if (parsedLink != null &&
                            (parsedLink.HasAnySourceLink() ||
                             parsedLink.IsFederated ||
                             parsedLink.ExportProfile != null))
                        {
                            htmlSourceLink = parsedLink;
                        }
                    }
                    catch (JsonException)
                    {
                        // Ignore malformed source link metadata
                    }
                }
            }
            else if (string.Equals(idAttr, "p3d-source-layers", StringComparison.OrdinalIgnoreCase))
            {
                string trimmed = body.Trim();
                if (!string.IsNullOrEmpty(trimmed) && trimmed != "[]" && trimmed != "null")
                {
                    try
                    {
                        var parsedLayers = JsonSerializer.Deserialize<List<P3dViewSourceLayer>>(trimmed, ManifestJsonOptions);
                        if (parsedLayers is { Count: > 0 })
                            htmlSourceLayers = parsedLayers;
                    }
                    catch (JsonException)
                    {
                        // Ignore malformed source layers metadata
                    }
                }
            }
        }

        if (isChunked && chunks.Count == 0)
        {
            if (chunkRelPaths.Count == 0)
                throw new InvalidDataException("Chunked HTML boot manifest lists no chunk files.");

            foreach (string relPath in chunkRelPaths)
            {
                string safeChunkPath = ResolveSafeChildPath(htmlDir, relPath);
                if (!File.Exists(safeChunkPath))
                    throw new FileNotFoundException($"Missing chunk script referenced by HTML: {relPath}", safeChunkPath);

                string jsText = ReadAllTextShared(safeChunkPath);
                Match m = ChunkedReceiveRegex.Match(jsText);
                if (!m.Success)
                    throw new InvalidDataException($"Chunk script does not contain a valid __P3D_RECEIVE_CHUNK__ payload: {relPath}");

                chunks.Add(Convert.FromBase64String(m.Groups[1].Value));
            }
        }

        if (chunks.Count == 0)
            throw new InvalidDataException("No P3DW model chunks were found in the HTML file.");

        var inspected = P3dwSerializer.InspectChunk(chunks[0]);
        P3dwHeaderDto? p3dwHeader = inspected.Header;

        int headerChunkCount = 0;
        int summedComponents = 0;
        long summedTriangles = 0;
        for (int i = 0; i < chunks.Count; i++)
        {
            var chunkInfo = i == 0 ? inspected : P3dwSerializer.InspectChunk(chunks[i]);
            if (chunkInfo.ChunkType == P3dwSerializer.ChunkTypeFull ||
                chunkInfo.ChunkType == P3dwSerializer.ChunkTypeHeaderAndCore)
            {
                headerChunkCount++;
                summedComponents += chunkInfo.Header?.totalComponents ?? chunkInfo.CompCount;
                summedTriangles += chunkInfo.Header?.totalTriangles ?? 0;
            }
        }

        string exportId = FirstNonEmpty(metaExportId, p3dwHeader?.exportId, bootExportId) ?? Guid.NewGuid().ToString("N");
        string modelTitle = headerChunkCount > 1
            ? (FirstNonEmpty(bootModelTitle, htmlTitle, p3dwHeader?.modelTitle) ?? Path.GetFileNameWithoutExtension(fullHtmlPath))
            : (FirstNonEmpty(p3dwHeader?.modelTitle, bootModelTitle, htmlTitle) ?? Path.GetFileNameWithoutExtension(fullHtmlPath));
        string unit = FirstNonEmpty(bootSourceUnit, p3dwHeader?.sourceUnit) ?? "mm";

        var manifest = new P3dViewManifest
        {
            FormatVersion = FormatVersion,
            ExportId = exportId,
            ModelTitle = modelTitle,
            Unit = unit,
            Encrypted = false,
            ChunkCount = chunks.Count,
            AppendedCount = appended.Count,
            ReviewUpdatedAt = reviewUpdatedAt,
            ReviewPinsCount = reviewPinsCount,
            ReviewViewpointsCount = reviewViewpointsCount,
            TotalComponents = headerChunkCount > 1 ? summedComponents : (p3dwHeader?.totalComponents ?? inspected.CompCount),
            TotalTriangles = headerChunkCount > 1 ? summedTriangles : (p3dwHeader?.totalTriangles ?? 0),
            CreatedUtc = p3dwHeader?.exportUtc ?? string.Empty,
            WorldOriginCad = bootWorldOriginCad is { Length: 3 }
                ? (double[])bootWorldOriginCad.Clone()
                : (p3dwHeader?.worldOriginCad is { Length: 3 }
                    ? (double[])p3dwHeader.worldOriginCad.Clone()
                    : null),
            SourceLink = htmlSourceLink ?? p3dwHeader?.sourceLink,
            SourceLayers = htmlSourceLayers
        };

        return new P3dViewOpenResult
        {
            Manifest = manifest,
            Chunks = chunks,
            AppendedPackages = appended,
            ReviewJson = reviewJson,
            DerivedKey = null,
            Salt = null,
            Iterations = 0,
            SourceFormat = isChunked ? "html-chunked" : "html-single"
        };
    }

    /// <summary>
    /// Opens a standalone .p3dweb (GZip-compressed P3DW v1) area package into the unified P3dViewOpenResult model.
    /// </summary>
    public static P3dViewOpenResult OpenAreaPackage(string p3dwebPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(p3dwebPath);

        string fullPath = Path.GetFullPath(p3dwebPath);
        byte[] payload = ReadAllBytesShared(fullPath);

        var inspected = P3dwSerializer.InspectChunk(payload);
        P3dwHeaderDto? p3dwHeader = inspected.Header;

        string exportId = FirstNonEmpty(p3dwHeader?.exportId) ?? Guid.NewGuid().ToString("N");
        string modelTitle = FirstNonEmpty(p3dwHeader?.modelTitle) ?? Path.GetFileNameWithoutExtension(fullPath);
        string unit = FirstNonEmpty(p3dwHeader?.sourceUnit) ?? "mm";

        var manifest = new P3dViewManifest
        {
            FormatVersion = FormatVersion,
            ExportId = exportId,
            ModelTitle = modelTitle,
            Unit = unit,
            Encrypted = false,
            ChunkCount = 1,
            AppendedCount = 0,
            ReviewUpdatedAt = 0,
            ReviewPinsCount = 0,
            ReviewViewpointsCount = 0,
            TotalComponents = p3dwHeader?.totalComponents ?? inspected.CompCount,
            TotalTriangles = p3dwHeader?.totalTriangles ?? 0,
            CreatedUtc = p3dwHeader?.exportUtc ?? string.Empty,
            WorldOriginCad = p3dwHeader?.worldOriginCad is { Length: 3 }
                ? (double[])p3dwHeader.worldOriginCad.Clone()
                : null,
            SourceLink = p3dwHeader?.sourceLink
        };

        return new P3dViewOpenResult
        {
            Manifest = manifest,
            Chunks = new List<byte[]> { payload },
            AppendedPackages = new List<P3dViewAppendedPackage>(),
            ReviewJson = "{}",
            DerivedKey = null,
            Salt = null,
            Iterations = 0,
            SourceFormat = "p3dweb"
        };
    }

    // -------------------------------------------------------------------------
    // Internal Binary Framing & Cryptography
    // -------------------------------------------------------------------------

    private static void WriteInternal(
        string outputPath,
        P3dViewWriteInput input,
        bool encrypt,
        byte[]? derivedKey,
        byte[]? salt,
        int iterations)
    {
        if (input.Chunks == null || input.Chunks.Count == 0)
            throw new ArgumentException("At least one P3DW chunk is required.", nameof(input));
        if (input.Chunks.Count > MaxChunkCount)
            throw new ArgumentOutOfRangeException(nameof(input), $"Chunk count exceeds maximum ({MaxChunkCount}).");

        var appended = input.AppendedPackages ?? Array.Empty<P3dViewAppendedPackage>();
        if (appended.Count > MaxAppendedCount)
            throw new ArgumentOutOfRangeException(nameof(input), $"Appended package count exceeds maximum ({MaxAppendedCount}).");

        string exportId = string.IsNullOrWhiteSpace(input.ExportId)
            ? Guid.NewGuid().ToString("N")
            : input.ExportId.Trim();

        var manifest = new P3dViewManifest
        {
            FormatVersion = FormatVersion,
            ExportId = exportId,
            ModelTitle = string.IsNullOrWhiteSpace(input.ModelTitle) ? "Plant 3D Model" : input.ModelTitle,
            Unit = string.IsNullOrWhiteSpace(input.Unit) ? "mm" : input.Unit,
            Encrypted = encrypt,
            ChunkCount = input.Chunks.Count,
            AppendedCount = appended.Count,
            ReviewUpdatedAt = input.ReviewUpdatedAt,
            ReviewPinsCount = input.ReviewPinsCount,
            ReviewViewpointsCount = input.ReviewViewpointsCount,
            TotalComponents = input.TotalComponents,
            TotalTriangles = input.TotalTriangles,
            CreatedUtc = string.IsNullOrWhiteSpace(input.CreatedUtc)
                ? DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ")
                : input.CreatedUtc,
            WorldOriginCad = input.WorldOriginCad is { Length: 3 }
                ? (double[])input.WorldOriginCad.Clone()
                : null,
            SourceLink = input.SourceLink,
            SourceLayers = input.SourceLayers?.Select(l => l.Clone()).ToList()
        };

        byte[] manifestBytes = SerializeManifest(manifest);
        byte[] reviewBlockBytes = EncodeReviewBlock(input.ReviewJson, encrypt, derivedKey, exportId);

        string fullPath = Path.GetFullPath(outputPath);
        string dir = Path.GetDirectoryName(fullPath) ?? ".";
        Directory.CreateDirectory(dir);
        string tempPath = CreateSiblingTempPath(fullPath);

        try
        {
            using (var fs = OpenWriteTemp(tempPath))
            {
                // Reserve 32-byte header space; patched cleanly after geometry section length is measured
                Span<byte> placeholder = stackalloc byte[HeaderSize];
                fs.Write(placeholder);
                fs.Write(manifestBytes);

                if (encrypt)
                {
                    fs.Write(salt!);
                    Span<byte> iterBuf = stackalloc byte[4];
                    BinaryPrimitives.WriteInt32LittleEndian(iterBuf, iterations);
                    fs.Write(iterBuf);
                }

                long geomStart = fs.Position;

                WriteInt32LE(fs, input.Chunks.Count);
                for (int i = 0; i < input.Chunks.Count; i++)
                {
                    byte[] chunkPlain = input.Chunks[i] ?? throw new ArgumentException($"Chunk {i} is null.", nameof(input));
                    byte[] block = encrypt
                        ? EncryptBlock(derivedKey!, chunkPlain, BuildChunkAad(exportId, i))
                        : chunkPlain;
                    WriteLengthPrefixedBlock(fs, block);
                }

                byte[] appendedSection = BuildAppendedSectionBytes(appended, encrypt, derivedKey, exportId);
                fs.Write(appendedSection);

                long reviewOffset = fs.Position;
                long geomLength = reviewOffset - geomStart;

                fs.Write(reviewBlockBytes);

                byte flags = encrypt ? FlagEncrypted : (byte)0;
                byte[] finalHeader = BuildHeaderBytes(
                    flags,
                    manifestBytes.Length,
                    reviewOffset,
                    reviewBlockBytes.Length,
                    geomLength);

                fs.Seek(0, SeekOrigin.Begin);
                fs.Write(finalHeader);
                fs.Flush(flushToDisk: true);
            }

            MoveAtomicWithRetry(tempPath, fullPath);
        }
        catch
        {
            TryDeleteQuietly(tempPath);
            throw;
        }
    }

    private static byte[] BuildHeaderBytes(
        byte flags,
        int manifestLen,
        long reviewBlockOffset,
        int reviewBlockLength,
        long geometrySectionLength)
    {
        byte[] header = new byte[HeaderSize];
        MagicBytes.CopyTo(header);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(4, 2), FormatVersion);
        header[6] = flags;
        header[7] = 0; // reserved
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(8, 4), manifestLen);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(12, 8), reviewBlockOffset);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(20, 4), reviewBlockLength);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(24, 8), geometrySectionLength);
        return header;
    }

    private static ParsedHeader ReadAndValidateHeader(FileStream fs)
    {
        if (fs.Length < HeaderSize)
            throw new InvalidDataException("File is too small to be a valid .p3dview container.");

        Span<byte> buf = stackalloc byte[HeaderSize];
        fs.Seek(0, SeekOrigin.Begin);
        fs.ReadExactly(buf);

        if (!buf[..4].SequenceEqual(MagicBytes))
            throw new InvalidDataException("Invalid .p3dview magic bytes (expected 'P3DV').");

        ushort version = BinaryPrimitives.ReadUInt16LittleEndian(buf.Slice(4, 2));
        if (version != FormatVersion)
            throw new InvalidDataException($"Unsupported .p3dview format version {version}.");

        byte flags = buf[6];
        byte reserved = buf[7];
        if ((flags & ~FlagEncrypted) != 0 || reserved != 0)
            throw new InvalidDataException($"Unsupported .p3dview header flags (0x{flags:X2}) or reserved byte (0x{reserved:X2}).");

        int manifestLen = BinaryPrimitives.ReadInt32LittleEndian(buf.Slice(8, 4));
        long reviewOffset = BinaryPrimitives.ReadInt64LittleEndian(buf.Slice(12, 8));
        int reviewLen = BinaryPrimitives.ReadInt32LittleEndian(buf.Slice(20, 4));
        long geomLen = BinaryPrimitives.ReadInt64LittleEndian(buf.Slice(24, 8));

        if (manifestLen <= 0 || manifestLen > MaxManifestBytes)
            throw new InvalidDataException($"Invalid .p3dview manifest length: {manifestLen}.");

        bool isEncrypted = (flags & FlagEncrypted) != 0;
        long expectedGeomOffset = HeaderSize + (long)manifestLen + (isEncrypted ? CryptoHeaderSize : 0L);

        if (geomLen < 8 || expectedGeomOffset > fs.Length || geomLen > fs.Length - expectedGeomOffset)
            throw new InvalidDataException($"Invalid .p3dview geometry section length: {geomLen}.");

        long expectedReviewOffset = expectedGeomOffset + geomLen;
        if (reviewOffset != expectedReviewOffset)
            throw new InvalidDataException($"Invalid .p3dview review block offset: {reviewOffset} (expected {expectedReviewOffset}).");

        int minReviewLen = isEncrypted ? (NonceSize + TagSize) : 0;
        if (reviewLen < minReviewLen || reviewLen > MaxReviewBlockBytes)
            throw new InvalidDataException($"Invalid .p3dview review block length: {reviewLen}.");

        if (reviewOffset + reviewLen != fs.Length)
            throw new InvalidDataException("Truncated or trailing bytes detected in .p3dview file.");

        return new ParsedHeader(version, flags, manifestLen, reviewOffset, reviewLen, geomLen);
    }

    private static P3dViewManifest ReadAndValidateManifest(FileStream fs, ParsedHeader header)
    {
        byte[] manifestBytes = ReadExactBytes(fs, header.ManifestLength);
        P3dViewManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<P3dViewManifest>(manifestBytes, ManifestJsonOptions);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Failed to parse .p3dview manifest JSON.", ex);
        }

        if (manifest == null)
            throw new InvalidDataException("Empty .p3dview manifest JSON.");
        if (manifest.Encrypted != header.IsEncrypted)
            throw new InvalidDataException("Header encryption flag disagrees with manifest.encrypted.");
        if (header.IsEncrypted && string.IsNullOrWhiteSpace(manifest.ExportId))
            throw new InvalidDataException("Encrypted .p3dview manifest is missing exportId.");

        return manifest;
    }

    private static (byte[] Salt, int Iterations) ReadCryptoHeader(FileStream fs)
    {
        byte[] salt = ReadExactBytes(fs, SaltSize);
        Span<byte> iterBuf = stackalloc byte[4];
        fs.ReadExactly(iterBuf);
        int iterations = BinaryPrimitives.ReadInt32LittleEndian(iterBuf);
        ValidateIterations(iterations);
        return (salt, iterations);
    }

    private static byte[] SerializeManifest(P3dViewManifest manifest)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(manifest, ManifestJsonOptions);
        if (bytes.Length == 0 || bytes.Length > MaxManifestBytes)
            throw new InvalidDataException($"Serialized manifest exceeds size bounds ({bytes.Length} bytes).");
        return bytes;
    }

    private static byte[] BuildAppendedSectionBytes(
        IReadOnlyList<P3dViewAppendedPackage> appended,
        bool encrypt,
        byte[]? derivedKey,
        string exportId)
    {
        using var ms = new MemoryStream();
        WriteInt32LE(ms, appended.Count);
        for (int i = 0; i < appended.Count; i++)
        {
            var pkg = appended[i] ?? throw new ArgumentException($"Appended package {i} is null.", nameof(appended));
            byte[] plainRecord = SerializeAppendedRecord(pkg);
            try
            {
                byte[] block = encrypt
                    ? EncryptBlock(derivedKey!, plainRecord, BuildAppendedAad(exportId, i))
                    : plainRecord;
                WriteLengthPrefixedBlock(ms, block);
            }
            finally
            {
                if (encrypt)
                    CryptographicOperations.ZeroMemory(plainRecord);
            }
        }
        return ms.ToArray();
    }

    private static byte[] SerializeAppendedRecord(P3dViewAppendedPackage pkg)
    {
        byte[] titleBytes = Encoding.UTF8.GetBytes(pkg.Title ?? string.Empty);
        byte[] payload = pkg.PayloadBytes ?? Array.Empty<byte>();

        byte[] record = new byte[8 + titleBytes.Length + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(record.AsSpan(0, 4), titleBytes.Length);
        titleBytes.CopyTo(record, 4);
        BinaryPrimitives.WriteInt32LittleEndian(record.AsSpan(4 + titleBytes.Length, 4), payload.Length);
        payload.CopyTo(record, 8 + titleBytes.Length);
        return record;
    }

    private static P3dViewAppendedPackage DeserializeAppendedRecord(byte[] record)
    {
        if (record.Length < 8)
            throw new InvalidDataException("Appended package record is truncated.");

        int titleLen = BinaryPrimitives.ReadInt32LittleEndian(record.AsSpan(0, 4));
        if (titleLen < 0 || titleLen > record.Length - 8)
            throw new InvalidDataException($"Invalid appended package title length: {titleLen}.");

        string title = Encoding.UTF8.GetString(record, 4, titleLen);
        int payloadLen = BinaryPrimitives.ReadInt32LittleEndian(record.AsSpan(4 + titleLen, 4));
        if (payloadLen < 0 || 8L + titleLen + payloadLen != record.Length)
            throw new InvalidDataException($"Invalid appended package payload length: {payloadLen}.");

        byte[] payload = new byte[payloadLen];
        Buffer.BlockCopy(record, 8 + titleLen, payload, 0, payloadLen);
        return new P3dViewAppendedPackage(title, payload);
    }

    private static byte[] EncodeReviewBlock(string? reviewJson, bool encrypt, byte[]? derivedKey, string exportId)
    {
        string normalized = string.IsNullOrWhiteSpace(reviewJson) ? "{}" : reviewJson;
        byte[] plainBytes = Encoding.UTF8.GetBytes(normalized);
        if (!encrypt)
            return plainBytes;

        try
        {
            return EncryptBlock(derivedKey!, plainBytes, BuildReviewAad(exportId));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plainBytes);
        }
    }

    private static string DecodeReviewBlock(byte[] block, bool encrypted, byte[]? derivedKey, string exportId)
    {
        if (!encrypted)
            return block.Length == 0 ? "{}" : Encoding.UTF8.GetString(block);

        byte[] plainBytes = DecryptBlock(derivedKey!, block, BuildReviewAad(exportId));
        try
        {
            return plainBytes.Length == 0 ? "{}" : Encoding.UTF8.GetString(plainBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plainBytes);
        }
    }

    private static byte[] BuildChunkAad(string exportId, int index)
        => Encoding.UTF8.GetBytes($"P3DV:v1:chunk:{index}:{exportId}");

    private static byte[] BuildAppendedAad(string exportId, int index)
        => Encoding.UTF8.GetBytes($"P3DV:v1:appended:{index}:{exportId}");

    private static byte[] BuildReviewAad(string exportId)
        => Encoding.UTF8.GetBytes($"P3DV:v1:review:{exportId}");

    private static byte[] EncryptBlock(byte[] key, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> aad)
    {
        ValidateKey(key);
        byte[] output = new byte[NonceSize + TagSize + plaintext.Length];
        Span<byte> nonce = output.AsSpan(0, NonceSize);
        Span<byte> tag = output.AsSpan(NonceSize, TagSize);
        Span<byte> ciphertext = output.AsSpan(NonceSize + TagSize, plaintext.Length);

        RandomNumberGenerator.Fill(nonce);
        using var aesGcm = new AesGcm(key, TagSize);
        aesGcm.Encrypt(nonce, plaintext, ciphertext, tag, aad);
        return output;
    }

    private static byte[] DecryptBlock(byte[] key, ReadOnlySpan<byte> block, ReadOnlySpan<byte> aad)
    {
        ValidateKey(key);
        if (block.Length < NonceSize + TagSize)
            throw new CryptographicException("Encrypted block is truncated or malformed.");

        ReadOnlySpan<byte> nonce = block.Slice(0, NonceSize);
        ReadOnlySpan<byte> tag = block.Slice(NonceSize, TagSize);
        ReadOnlySpan<byte> ciphertext = block.Slice(NonceSize + TagSize);

        byte[] plaintext = new byte[ciphertext.Length];
        try
        {
            using var aesGcm = new AesGcm(key, TagSize);
            aesGcm.Decrypt(nonce, ciphertext, tag, plaintext, aad);
            return plaintext;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(plaintext);
            throw;
        }
    }

    private static void ValidateKey(byte[]? key)
    {
        if (key == null || key.Length != KeySize)
            throw new CryptographicException($"A valid {KeySize}-byte AES-256 key is required.");
    }

    private static void ValidateIterations(int iterations)
    {
        if (iterations < MinPbkdf2Iterations || iterations > MaxPbkdf2Iterations)
            throw new InvalidDataException($"Unsupported PBKDF2 iteration count: {iterations}.");
    }

    // -------------------------------------------------------------------------
    // Stream & File I/O Helpers
    // -------------------------------------------------------------------------

    private static FileStream OpenReadShared(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    private static FileStream OpenWriteTemp(string tempPath) =>
        new(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);

    private static string CreateSiblingTempPath(string fullTargetPath)
    {
        string dir = Path.GetDirectoryName(fullTargetPath) ?? ".";
        string name = Path.GetFileName(fullTargetPath);
        return Path.Combine(dir, $".{name}.{Guid.NewGuid():N}.tmp");
    }

    private static void TryDeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Ignore cleanup errors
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

    private static string ReadAllTextShared(string path)
    {
        using var fs = OpenReadShared(path);
        using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return sr.ReadToEnd();
    }

    private static byte[] ReadAllBytesShared(string path)
    {
        using var fs = OpenReadShared(path);
        if (fs.Length > int.MaxValue)
            throw new InvalidDataException("File exceeds maximum supported in-memory byte array length.");
        return ReadExactBytes(fs, (int)fs.Length);
    }

    private static byte[] ReadExactBytes(Stream s, int count)
    {
        if (count == 0) return Array.Empty<byte>();
        byte[] buf = new byte[count];
        s.ReadExactly(buf);
        return buf;
    }

    private static int ReadInt32Bounded(Stream s, long sectionEndOffset, string fieldName)
    {
        if (s.Position + 4 > sectionEndOffset)
            throw new InvalidDataException($"Unexpected end of geometry section while reading {fieldName}.");
        Span<byte> buf = stackalloc byte[4];
        s.ReadExactly(buf);
        return BinaryPrimitives.ReadInt32LittleEndian(buf);
    }

    private static byte[] ReadLengthPrefixedBlock(Stream s, long sectionEndOffset, string blockName)
    {
        int len = ReadInt32Bounded(s, sectionEndOffset, $"{blockName}.length");
        if (len < 0 || len > sectionEndOffset - s.Position)
            throw new InvalidDataException($"Invalid block length ({len}) for {blockName}.");
        return ReadExactBytes(s, len);
    }

    private static void WriteInt32LE(Stream s, int value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(buf, value);
        s.Write(buf);
    }

    private static void WriteLengthPrefixedBlock(Stream s, ReadOnlySpan<byte> block)
    {
        WriteInt32LE(s, block.Length);
        s.Write(block);
    }

    private static void CopyExactBytes(Stream source, Stream destination, long byteCount)
    {
        byte[] buffer = new byte[Math.Min(StreamCopyBufferSize, (int)Math.Max(1, Math.Min(byteCount, StreamCopyBufferSize)))];
        long remaining = byteCount;
        while (remaining > 0)
        {
            int toRead = (int)Math.Min(buffer.Length, remaining);
            int read = source.Read(buffer, 0, toRead);
            if (read <= 0)
                throw new EndOfStreamException("Unexpected end of stream while copying .p3dview geometry section.");
            destination.Write(buffer, 0, read);
            remaining -= read;
        }
    }

    // -------------------------------------------------------------------------
    // Legacy HTML Extraction Helpers
    // -------------------------------------------------------------------------

    private static IEnumerable<(string OpenTag, string Body)> EnumerateScriptElements(string html)
    {
        int pos = 0;
        int len = html.Length;
        while (pos < len)
        {
            int start = html.IndexOf("<script", pos, StringComparison.OrdinalIgnoreCase);
            if (start < 0) yield break;

            int afterTagName = start + 7;
            if (afterTagName >= len || !(char.IsWhiteSpace(html[afterTagName]) || html[afterTagName] == '>'))
            {
                pos = afterTagName;
                continue;
            }

            int tagEnd = html.IndexOf('>', afterTagName);
            if (tagEnd < 0) yield break;

            int closeStart = html.IndexOf("</script", tagEnd + 1, StringComparison.OrdinalIgnoreCase);
            if (closeStart < 0) yield break;

            int closeEnd = html.IndexOf('>', closeStart + 8);
            if (closeEnd < 0) yield break;

            string openTag = html.Substring(start, tagEnd - start + 1);
            // Skip plain <script> blocks (e.g., three.bundle.js and uiController.js) without allocating their multi-MB bodies
            if (openTag.Length > 8)
            {
                string body = html.Substring(tagEnd + 1, closeStart - tagEnd - 1);
                yield return (openTag, body);
            }

            pos = closeEnd + 1;
        }
    }

    private static string? MatchAttributeValue(string openTag, Regex attrRegex)
    {
        Match m = attrRegex.Match(openTag);
        return m.Success ? m.Groups[1].Value : null;
    }

    private static bool HasCssClass(string? classAttr, string targetClass)
    {
        if (string.IsNullOrWhiteSpace(classAttr)) return false;
        foreach (string token in classAttr.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (string.Equals(token, targetClass, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static string? ExtractMetaExportId(string html)
    {
        int headEnd = html.IndexOf("</head>", StringComparison.OrdinalIgnoreCase);
        string head = headEnd > 0 ? html[..headEnd] : html[..Math.Min(html.Length, 16_384)];
        foreach (Match tag in MetaTagRegex.Matches(head))
        {
            if (!MetaExportIdNameRegex.IsMatch(tag.Value)) continue;
            Match content = MetaContentRegex.Match(tag.Value);
            if (!content.Success) continue;
            string val = WebUtility.HtmlDecode(content.Groups[1].Value).Trim();
            if (!string.IsNullOrEmpty(val) && !(val.StartsWith("__") && val.EndsWith("__")))
                return val;
        }
        return null;
    }

    private static string? ExtractHtmlTitle(string html)
    {
        int headEnd = html.IndexOf("</head>", StringComparison.OrdinalIgnoreCase);
        string head = headEnd > 0 ? html[..headEnd] : html[..Math.Min(html.Length, 16_384)];
        Match m = TitleTagRegex.Match(head);
        if (!m.Success) return null;
        string title = WebUtility.HtmlDecode(m.Groups[1].Value).Trim();
        const string suffix = " — Plant 3D HTML Viewer";
        if (title.EndsWith(suffix, StringComparison.Ordinal))
            title = title[..^suffix.Length].Trim();
        return string.IsNullOrWhiteSpace(title) ? null : title;
    }

    private static void ParseBootManifestScript(
        string body,
        ref bool isChunked,
        ref string? bootExportId,
        ref string? bootModelTitle,
        ref double[]? bootWorldOriginCad,
        ref string? bootSourceUnit,
        List<string> chunkRelPaths,
        List<byte[]> inlineChunks)
    {
        int eqIdx = body.IndexOf('=');
        if (eqIdx < 0) return;

        int braceStart = body.IndexOf('{', eqIdx + 1);
        int braceEnd = body.LastIndexOf('}');
        if (braceStart < 0 || braceEnd <= braceStart) return;

        string objText = body.Substring(braceStart, braceEnd - braceStart + 1);
        try
        {
            using var doc = JsonDocument.Parse(objText);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;

            if (root.TryGetProperty("mode", out var modeProp) && modeProp.ValueKind == JsonValueKind.String)
                isChunked = string.Equals(modeProp.GetString(), "chunked", StringComparison.OrdinalIgnoreCase);

            if (root.TryGetProperty("exportId", out var eidProp) && eidProp.ValueKind == JsonValueKind.String)
                bootExportId = eidProp.GetString();

            if (root.TryGetProperty("modelTitle", out var titleProp) && titleProp.ValueKind == JsonValueKind.String)
                bootModelTitle = titleProp.GetString();

            if (root.TryGetProperty("sourceUnit", out var unitProp) && unitProp.ValueKind == JsonValueKind.String)
            {
                string? parsedUnit = unitProp.GetString();
                if (!string.IsNullOrWhiteSpace(parsedUnit))
                    bootSourceUnit = parsedUnit.Trim();
            }

            if (root.TryGetProperty("worldOriginCad", out var origProp) &&
                origProp.ValueKind == JsonValueKind.Array &&
                origProp.GetArrayLength() == 3)
            {
                double[] coords = new double[3];
                bool allFinite = true;
                int idx = 0;
                foreach (var elem in origProp.EnumerateArray())
                {
                    if (elem.ValueKind == JsonValueKind.Number &&
                        elem.TryGetDouble(out double d) &&
                        double.IsFinite(d))
                    {
                        coords[idx++] = d;
                    }
                    else
                    {
                        allFinite = false;
                        break;
                    }
                }
                if (allFinite && idx == 3)
                    bootWorldOriginCad = coords;
            }

            if (root.TryGetProperty("chunkFiles", out var filesProp) && filesProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in filesProp.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        string? rel = item.GetString();
                        if (!string.IsNullOrWhiteSpace(rel))
                            chunkRelPaths.Add(rel);
                    }
                }
            }

            if (root.TryGetProperty("chunks", out var chunksProp) && chunksProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in chunksProp.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        string? b64 = item.GetString();
                        if (!string.IsNullOrWhiteSpace(b64))
                            inlineChunks.Add(Convert.FromBase64String(b64));
                    }
                }
            }
        }
        catch (JsonException)
        {
            // SingleHtml writes JS literal `{ mode: "inline", chunks: [] }` with unquoted keys;
            // actual chunks follow in <script class="p3d-boot-chunk"> elements.
        }
    }

    private static void TryParseAppendedPkgScript(string body, List<P3dViewAppendedPackage> appended)
    {
        int pushIdx = body.IndexOf(".push(", StringComparison.Ordinal);
        if (pushIdx < 0) return;

        int braceStart = body.IndexOf('{', pushIdx + 6);
        int braceEnd = body.LastIndexOf('}');
        if (braceStart < 0 || braceEnd <= braceStart) return;

        string jsonText = body.Substring(braceStart, braceEnd - braceStart + 1);
        using var doc = JsonDocument.Parse(jsonText);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return;

        string title = root.TryGetProperty("title", out var tProp) && tProp.ValueKind == JsonValueKind.String
            ? (tProp.GetString() ?? "Appended Model")
            : "Appended Model";

        if (!root.TryGetProperty("b64", out var bProp) || bProp.ValueKind != JsonValueKind.String)
            return;

        string? b64 = bProp.GetString();
        if (string.IsNullOrWhiteSpace(b64))
            return;

        appended.Add(new P3dViewAppendedPackage(title, Convert.FromBase64String(b64)));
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

    private static string ResolveSafeChildPath(string baseDirFull, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
            throw new InvalidDataException($"Invalid chunk file path: '{relativePath}'.");

        string normalizedRel = relativePath.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
        if (normalizedRel.StartsWith(Path.DirectorySeparatorChar))
            throw new InvalidDataException($"Invalid chunk file path: '{relativePath}'.");

        string combinedFull = Path.GetFullPath(Path.Combine(baseDirFull, normalizedRel));
        string baseWithSep = baseDirFull.EndsWith(Path.DirectorySeparatorChar)
            ? baseDirFull
            : baseDirFull + Path.DirectorySeparatorChar;

        StringComparison cmp = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (!combinedFull.StartsWith(baseWithSep, cmp))
            throw new InvalidDataException($"Chunk file path escapes HTML directory: '{relativePath}'.");

        return combinedFull;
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
}
