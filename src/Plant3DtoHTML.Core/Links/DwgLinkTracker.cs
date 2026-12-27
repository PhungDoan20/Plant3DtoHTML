using System.Text;
using System.Text.Json;
using Plant3DtoHTML.Core.Packaging;
using Plant3DtoHTML.Core.Serialization;

namespace Plant3DtoHTML.Core.Links;

/// <summary>
/// Strictly passive OS-metadata tracker for linked source .dwg / XREF .dwg files.
/// Uses File.Exists + FileInfo (LastWriteTimeUtc, Length) only — never opens or locks .dwg files.
/// </summary>
public static class DwgLinkTracker
{
    /// <summary>
    /// 2-second timestamp tolerance prevents false positives across SMB/UNC and FAT file systems.
    /// </summary>
    public const double TimestampToleranceSeconds = 2.0;

    /// <summary>
    /// Captures a passive OS file stamp without opening the file.
    /// </summary>
    public static DwgFileStamp CaptureFileStamp(string path, string? name = null, bool isXref = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        string fullPath = SafeFullPath(path);
        string displayName = string.IsNullOrWhiteSpace(name) ? Path.GetFileName(fullPath) : name.Trim();

        DateTime lastWriteUtc = default;
        long sizeBytes = 0;

        try
        {
            if (File.Exists(fullPath))
            {
                var fi = new FileInfo(fullPath);
                lastWriteUtc = fi.LastWriteTimeUtc;
                sizeBytes = fi.Length;
            }
        }
        catch
        {
            // Keep default stamp if OS metadata cannot be queried
        }

        return new DwgFileStamp(displayName, fullPath, lastWriteUtc, sizeBytes, isXref);
    }

    /// <summary>
    /// Passively checks whether any linked master .dwg, XREF .dwg, or appended area source .dwg
    /// has newer OS metadata on disk. Unreachable paths are silently marked Missing with zero false alarms.
    /// </summary>
    public static DwgChangeCheckResult CheckLinkStatus(
        DwgSourceLinkMetadata? link,
        IReadOnlyList<DwgFileStamp>? appendedSources = null)
    {
        var allFiles = new List<DwgFileChangeDetail>();
        var indexByPath = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        void EvaluateStamp(DwgFileStamp? stamp, bool isAppendedSource)
        {
            if (stamp == null || string.IsNullOrWhiteSpace(stamp.Path))
                return;

            string key = NormalizePathKey(stamp.Path);
            if (indexByPath.TryGetValue(key, out int existingIdx))
            {
                // Already flagged Modified -> no need to re-check duplicate reference
                if (allFiles[existingIdx].Status == DwgFileChangeStatus.Modified)
                    return;

                DwgFileChangeDetail duplicateCheck = CheckSingleStamp(stamp, isAppendedSource);
                if (duplicateCheck.Status == DwgFileChangeStatus.Modified)
                    allFiles[existingIdx] = duplicateCheck;
                return;
            }

            DwgFileChangeDetail detail = CheckSingleStamp(stamp, isAppendedSource);
            indexByPath[key] = allFiles.Count;
            allFiles.Add(detail);
        }

        if (link != null)
        {
            EvaluateStamp(link.MasterDwg, isAppendedSource: false);
            if (link.Xrefs != null)
            {
                foreach (var xref in link.Xrefs)
                {
                    EvaluateStamp(xref, isAppendedSource: false);
                }
            }
        }

        if (appendedSources != null)
        {
            foreach (var appStamp in appendedSources)
            {
                EvaluateStamp(appStamp, isAppendedSource: true);
            }
        }

        var modifiedFiles = new List<DwgFileChangeDetail>();
        bool hasAnyAccessible = false;

        foreach (var item in allFiles)
        {
            if (item.Status != DwgFileChangeStatus.Missing)
                hasAnyAccessible = true;
            if (item.Status == DwgFileChangeStatus.Modified)
                modifiedFiles.Add(item);
        }

        DwgFileChangeStatus overallStatus = modifiedFiles.Count > 0
            ? DwgFileChangeStatus.Modified
            : (hasAnyAccessible ? DwgFileChangeStatus.UpToDate : DwgFileChangeStatus.Missing);

        bool isPureFederated = link != null &&
            link.IsFederated &&
            (link.MasterDwg == null || string.IsNullOrWhiteSpace(link.MasterDwg.Path));
        int nonAppendedCount = allFiles.Count(f => !f.IsAppendedSource);
        string summaryText = BuildSummaryText(
            overallStatus,
            allFiles.Count,
            modifiedFiles,
            hasAnyAccessible,
            isPureFederated,
            nonAppendedCount);

        return new DwgChangeCheckResult
        {
            OverallStatus = overallStatus,
            ModifiedFiles = modifiedFiles,
            AllFiles = allFiles,
            HasAnyAccessibleSource = hasAnyAccessible,
            SummaryText = summaryText
        };
    }

    /// <summary>
    /// Inspects embedded appended .p3dweb packages and collects any source DWG stamps stored in their P3DW headers.
    /// </summary>
    public static List<DwgFileStamp> ExtractAppendedSourceStamps(IEnumerable<P3dViewAppendedPackage>? appendedPackages)
    {
        var stamps = new List<DwgFileStamp>();
        if (appendedPackages == null)
            return stamps;

        foreach (var pkg in appendedPackages)
        {
            if (pkg?.PayloadBytes is not { Length: > 0 })
                continue;

            try
            {
                var inspected = P3dwSerializer.InspectChunk(pkg.PayloadBytes);
                DwgSourceLinkMetadata? src = inspected.Header?.sourceLink;
                if (src == null)
                    continue;

                if (src.MasterDwg != null && !string.IsNullOrWhiteSpace(src.MasterDwg.Path))
                    stamps.Add(src.MasterDwg);

                if (src.Xrefs != null)
                {
                    foreach (var xref in src.Xrefs)
                    {
                        if (xref != null && !string.IsNullOrWhiteSpace(xref.Path))
                            stamps.Add(xref);
                    }
                }
            }
            catch
            {
                // Ignore non-P3DW or unreadable payloads
            }
        }

        return stamps;
    }

    private static DwgFileChangeDetail CheckSingleStamp(DwgFileStamp stamp, bool isAppendedSource)
    {
        string displayName = string.IsNullOrWhiteSpace(stamp.Name)
            ? Path.GetFileName(stamp.Path)
            : stamp.Name;

        DateTime recordedUtc = NormalizeUtc(stamp.LastWriteUtc);

        try
        {
            if (!File.Exists(stamp.Path))
            {
                return new DwgFileChangeDetail
                {
                    Name = displayName,
                    Path = stamp.Path,
                    IsXref = stamp.IsXref,
                    IsAppendedSource = isAppendedSource,
                    Status = DwgFileChangeStatus.Missing,
                    RecordedLastWriteUtc = recordedUtc,
                    RecordedFileSizeBytes = stamp.FileSizeBytes
                };
            }

            var fi = new FileInfo(stamp.Path);
            DateTime diskUtc = fi.LastWriteTimeUtc;
            long diskSize = fi.Length;

            bool timeChanged = Math.Abs((diskUtc - recordedUtc).TotalSeconds) > TimestampToleranceSeconds;
            bool sizeChanged = diskSize != stamp.FileSizeBytes;

            return new DwgFileChangeDetail
            {
                Name = displayName,
                Path = stamp.Path,
                IsXref = stamp.IsXref,
                IsAppendedSource = isAppendedSource,
                Status = (timeChanged || sizeChanged) ? DwgFileChangeStatus.Modified : DwgFileChangeStatus.UpToDate,
                RecordedLastWriteUtc = recordedUtc,
                CurrentLastWriteUtc = diskUtc,
                RecordedFileSizeBytes = stamp.FileSizeBytes,
                CurrentFileSizeBytes = diskSize
            };
        }
        catch
        {
            return new DwgFileChangeDetail
            {
                Name = displayName,
                Path = stamp.Path,
                IsXref = stamp.IsXref,
                IsAppendedSource = isAppendedSource,
                Status = DwgFileChangeStatus.Missing,
                RecordedLastWriteUtc = recordedUtc,
                RecordedFileSizeBytes = stamp.FileSizeBytes
            };
        }
    }

    private static string BuildSummaryText(
        DwgFileChangeStatus overallStatus,
        int totalFiles,
        List<DwgFileChangeDetail> modifiedFiles,
        bool hasAnyAccessible,
        bool isPureFederated = false,
        int federatedSourceCount = 0)
    {
        if (totalFiles == 0)
            return "No linked DWG sources";

        if (overallStatus == DwgFileChangeStatus.Modified)
        {
            if (modifiedFiles.Count == 1)
            {
                var m = modifiedFiles[0];
                return m.CurrentLastWriteUtc.HasValue
                    ? $"Modified: {m.Name} ({m.CurrentLastWriteUtc.Value.ToLocalTime():HH:mm:ss})"
                    : $"Modified: {m.Name}";
            }

            string preview = string.Join(", ", modifiedFiles.Take(2).Select(m => m.Name));
            if (modifiedFiles.Count > 2)
                preview += $" +{modifiedFiles.Count - 2} more";
            return $"Modified ({modifiedFiles.Count}): {preview}";
        }

        if (!hasAnyAccessible)
            return "Source DWG not accessible on this PC";

        if (isPureFederated && federatedSourceCount > 0)
            return $"{federatedSourceCount} federated DWG{(federatedSourceCount == 1 ? "" : "s")} — Up to date";

        return "Up to date";
    }

    private static DateTime NormalizeUtc(DateTime dt) => dt.Kind switch
    {
        DateTimeKind.Utc => dt,
        DateTimeKind.Local => dt.ToUniversalTime(),
        _ => DateTime.SpecifyKind(dt, DateTimeKind.Utc)
    };

    internal static string NormalizePathKey(string path)
    {
        return SafeFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    internal static string SafeFullPath(string path)
    {
        string trimmed = path.Trim();
        try
        {
            return Path.GetFullPath(trimmed);
        }
        catch
        {
            return trimmed;
        }
    }
}

/// <summary>
/// Atomic JSON registry at %LOCALAPPDATA%\Plant3DtoHTML\dwg-links.json tracking exported models
/// and their source DWG / XREF links with case-insensitive full-path keys.
/// </summary>
public sealed class DwgLinkRegistry
{
    private readonly object _sync = new();

    private static readonly JsonSerializerOptions RegistryJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    private sealed class RegistryFileDto
    {
        public int Version { get; set; } = 1;
        public List<DwgLinkEntry> Entries { get; set; } = new();
    }

    public string RegistryFilePath { get; }

    public DwgLinkRegistry()
        : this(GetDefaultRegistryPath())
    {
    }

    public DwgLinkRegistry(string registryFilePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(registryFilePath);
        RegistryFilePath = Path.GetFullPath(registryFilePath);
    }

    public static string GetDefaultRegistryPath()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData))
            localAppData = Path.GetTempPath();
        return Path.Combine(localAppData, "Plant3DtoHTML", "dwg-links.json");
    }

    public void UpsertLink(DwgLinkEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (string.IsNullOrWhiteSpace(entry.TargetOutputPath))
            throw new ArgumentException("TargetOutputPath is required.", nameof(entry));

        string normalizedKey = DwgLinkTracker.NormalizePathKey(entry.TargetOutputPath);
        entry.TargetOutputPath = normalizedKey;

        lock (_sync)
        {
            List<DwgLinkEntry> entries = LoadEntriesUnlocked();
            int existingIdx = entries.FindIndex(e =>
                string.Equals(DwgLinkTracker.NormalizePathKey(e.TargetOutputPath), normalizedKey, StringComparison.OrdinalIgnoreCase));

            if (existingIdx >= 0)
                entries[existingIdx] = entry;
            else
                entries.Add(entry);

            SaveEntriesUnlocked(entries);
        }
    }

    public bool RemoveLink(string targetOutputPath)
    {
        if (string.IsNullOrWhiteSpace(targetOutputPath))
            return false;

        string normalizedKey = DwgLinkTracker.NormalizePathKey(targetOutputPath);
        lock (_sync)
        {
            List<DwgLinkEntry> entries = LoadEntriesUnlocked();
            int removed = entries.RemoveAll(e =>
                string.Equals(DwgLinkTracker.NormalizePathKey(e.TargetOutputPath), normalizedKey, StringComparison.OrdinalIgnoreCase));
            if (removed == 0)
                return false;

            SaveEntriesUnlocked(entries);
            return true;
        }
    }

    public List<DwgLinkEntry> GetAllLinks()
    {
        lock (_sync)
        {
            return LoadEntriesUnlocked();
        }
    }

    public bool TryGetLink(string targetOutputPath, out DwgLinkEntry? entry)
    {
        entry = null;
        if (string.IsNullOrWhiteSpace(targetOutputPath))
            return false;

        string normalizedKey = DwgLinkTracker.NormalizePathKey(targetOutputPath);
        lock (_sync)
        {
            List<DwgLinkEntry> entries = LoadEntriesUnlocked();
            foreach (var item in entries)
            {
                if (string.Equals(DwgLinkTracker.NormalizePathKey(item.TargetOutputPath), normalizedKey, StringComparison.OrdinalIgnoreCase))
                {
                    entry = item;
                    return true;
                }
            }
            return false;
        }
    }

    public List<DwgLinkEntry> FindLinksForDwg(string dwgPath)
    {
        var matches = new List<DwgLinkEntry>();
        if (string.IsNullOrWhiteSpace(dwgPath))
            return matches;

        string normalizedDwg = DwgLinkTracker.NormalizePathKey(dwgPath);
        lock (_sync)
        {
            foreach (var item in LoadEntriesUnlocked())
            {
                DwgSourceLinkMetadata? src = item.SourceLink;
                if (src == null) continue;

                bool matched = false;
                if (src.MasterDwg != null &&
                    !string.IsNullOrWhiteSpace(src.MasterDwg.Path) &&
                    string.Equals(DwgLinkTracker.NormalizePathKey(src.MasterDwg.Path), normalizedDwg, StringComparison.OrdinalIgnoreCase))
                {
                    matched = true;
                }
                else if (src.Xrefs != null)
                {
                    foreach (var xref in src.Xrefs)
                    {
                        if (xref != null &&
                            !string.IsNullOrWhiteSpace(xref.Path) &&
                            string.Equals(DwgLinkTracker.NormalizePathKey(xref.Path), normalizedDwg, StringComparison.OrdinalIgnoreCase))
                        {
                            matched = true;
                            break;
                        }
                    }
                }

                if (matched)
                    matches.Add(item);
            }
        }

        return matches;
    }

    private List<DwgLinkEntry> LoadEntriesUnlocked()
    {
        if (!File.Exists(RegistryFilePath))
            return new List<DwgLinkEntry>();

        try
        {
            using var fs = new FileStream(RegistryFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            string json = sr.ReadToEnd();
            if (string.IsNullOrWhiteSpace(json))
                return new List<DwgLinkEntry>();

            var dto = JsonSerializer.Deserialize<RegistryFileDto>(json, RegistryJsonOptions);
            if (dto?.Entries == null)
                return new List<DwgLinkEntry>();

            // Deduplicate case-insensitively on load in case edited manually
            var result = new List<DwgLinkEntry>(dto.Entries.Count);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in dto.Entries)
            {
                if (e == null || string.IsNullOrWhiteSpace(e.TargetOutputPath))
                    continue;
                string key = DwgLinkTracker.NormalizePathKey(e.TargetOutputPath);
                if (seen.Add(key))
                {
                    e.TargetOutputPath = key;
                    result.Add(e);
                }
            }
            return result;
        }
        catch
        {
            return new List<DwgLinkEntry>();
        }
    }

    private void SaveEntriesUnlocked(List<DwgLinkEntry> entries)
    {
        string dir = Path.GetDirectoryName(RegistryFilePath) ?? ".";
        Directory.CreateDirectory(dir);
        string tempPath = Path.Combine(dir, $".{Path.GetFileName(RegistryFilePath)}.{Guid.NewGuid():N}.tmp");

        var dto = new RegistryFileDto
        {
            Version = 1,
            Entries = entries
        };
        string json = JsonSerializer.Serialize(dto, RegistryJsonOptions);

        try
        {
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var sw = new StreamWriter(fs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
            {
                sw.Write(json);
                sw.Flush();
                fs.Flush(flushToDisk: true);
            }

            MoveAtomicWithRetry(tempPath, RegistryFilePath);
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
}
