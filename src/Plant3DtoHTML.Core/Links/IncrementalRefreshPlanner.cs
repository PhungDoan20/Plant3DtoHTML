using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Plant3DtoHTML.Core.Packaging;

namespace Plant3DtoHTML.Core.Links;

public enum IncrementalRefreshPlanKind
{
    UpToDate = 0,
    IncrementalXrefsOnly = 1,
    FullWithLayerReuse = 2,
    FullUpgrade = 3
}

public sealed class IncrementalRefreshPlan
{
    public IncrementalRefreshPlanKind Kind { get; init; }
    public string? MasterDwgPath { get; init; }
    public List<P3dViewSourceLayer> ModifiedLayers { get; init; } = new();
    public List<P3dViewSourceLayer> ReusableLayers { get; init; } = new();
    public List<P3dViewSourceLayer> MissingLayers { get; init; } = new();
    public List<string> ModifiedFileNames { get; init; } = new();
    public bool HasAccessibleSource { get; init; }
    public string SummaryText { get; init; } = string.Empty;

    public bool RequiresWork => Kind != IncrementalRefreshPlanKind.UpToDate;
}

/// <summary>
/// Passive OS-stat planner deciding whether a refresh can skip unchanged XREF layers,
/// re-extract only 1..N modified XREF drawings, run a host-level refresh with layer reuse,
/// or upgrade a legacy single-chunk container into multi-layer format.
/// Never opens or locks any .dwg file.
/// </summary>
public static class IncrementalRefreshPlanner
{
    public const string HostLayerKey = "HOST";
    public const string FederatedLayerPrefix = "DWG:";

    public static IncrementalRefreshPlan PlanRefresh(
        P3dViewManifest? manifest,
        DwgSourceLinkMetadata? fallbackLink = null)
    {
        return PlanRefresh(manifest?.SourceLayers, manifest?.SourceLink ?? fallbackLink);
    }

    public static IncrementalRefreshPlan PlanRefresh(
        IReadOnlyList<P3dViewSourceLayer>? sourceLayers,
        DwgSourceLinkMetadata? sourceLink)
    {
        // Legacy single-blob model without per-source layers -> one-time background upgrade
        if (sourceLayers == null || sourceLayers.Count == 0)
        {
            DwgChangeCheckResult legacyCheck = DwgLinkTracker.CheckLinkStatus(sourceLink);
            string? masterPath = !string.IsNullOrWhiteSpace(sourceLink?.MasterDwg?.Path)
                ? sourceLink.MasterDwg.Path
                : null;
            bool masterAccessible = !string.IsNullOrWhiteSpace(masterPath) && SafeFileExists(masterPath);

            var modifiedNames = legacyCheck.ModifiedFiles
                .Select(m => string.IsNullOrWhiteSpace(m.Name) ? Path.GetFileName(m.Path) : m.Name)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            string summary = masterAccessible
                ? (modifiedNames.Count > 0
                    ? $"Upgrading to multi-layer format ({modifiedNames.Count} modified DWG{(modifiedNames.Count == 1 ? "" : "s")})"
                    : "Upgrading to multi-layer incremental format")
                : "Source master DWG not accessible on this PC";

            return new IncrementalRefreshPlan
            {
                Kind = IncrementalRefreshPlanKind.FullUpgrade,
                MasterDwgPath = masterPath,
                ModifiedFileNames = modifiedNames,
                HasAccessibleSource = masterAccessible || legacyCheck.HasAnyAccessibleSource,
                SummaryText = summary
            };
        }

        P3dViewSourceLayer? hostLayer = null;
        var xrefLayers = new List<P3dViewSourceLayer>(sourceLayers.Count);

        foreach (var layer in sourceLayers)
        {
            if (layer == null) continue;
            if (IsHostLayer(layer) && hostLayer == null)
                hostLayer = layer;
            else
                xrefLayers.Add(layer);
        }

        string? resolvedMasterPath = !string.IsNullOrWhiteSpace(hostLayer?.SourceDwgPath)
            ? hostLayer.SourceDwgPath
            : (!string.IsNullOrWhiteSpace(sourceLink?.MasterDwg?.Path) ? sourceLink.MasterDwg.Path : null);

        bool hasAnyAccessible = false;
        var modifiedFileNames = new List<string>();
        var missingLayers = new List<P3dViewSourceLayer>();

        // 1. Evaluate Host layer (or fallback sourceLink.MasterDwg stamp)
        DwgFileChangeStatus hostStatus = DwgFileChangeStatus.Missing;
        if (hostLayer != null)
        {
            hostStatus = EvaluateLayerStatus(hostLayer, modifiedFileNames);
            if (hostStatus != DwgFileChangeStatus.Missing)
                hasAnyAccessible = true;
            else
                missingLayers.Add(hostLayer.Clone());
        }
        else if (sourceLink?.MasterDwg != null && !string.IsNullOrWhiteSpace(sourceLink.MasterDwg.Path))
        {
            hostStatus = EvaluateStampStatus(
                sourceLink.MasterDwg.Path,
                sourceLink.MasterDwg.LastWriteUtc,
                sourceLink.MasterDwg.FileSizeBytes);
            if (hostStatus != DwgFileChangeStatus.Missing)
                hasAnyAccessible = true;
            if (hostStatus == DwgFileChangeStatus.Modified)
                AddUniqueFileName(modifiedFileNames, sourceLink.MasterDwg.Name, sourceLink.MasterDwg.Path);
        }

        // 2. Evaluate every XREF layer (and any nested ChildXrefs under it)
        var modifiedXrefs = new List<P3dViewSourceLayer>();
        var unchangedXrefs = new List<P3dViewSourceLayer>();

        foreach (var xrefLayer in xrefLayers)
        {
            DwgFileChangeStatus status = EvaluateLayerStatus(xrefLayer, modifiedFileNames);
            if (status != DwgFileChangeStatus.Missing)
                hasAnyAccessible = true;

            if (status == DwgFileChangeStatus.Modified)
                modifiedXrefs.Add(xrefLayer.Clone());
            else if (status == DwgFileChangeStatus.UpToDate)
                unchangedXrefs.Add(xrefLayer.Clone());
            else
                missingLayers.Add(xrefLayer.Clone());
        }

        // 3. Decide plan kind
        if (hostStatus == DwgFileChangeStatus.Modified)
        {
            var modifiedAll = new List<P3dViewSourceLayer>(1 + modifiedXrefs.Count);
            if (hostLayer != null)
                modifiedAll.Add(hostLayer.Clone());
            modifiedAll.AddRange(modifiedXrefs);

            string hostName = hostLayer != null
                ? DisplayLayerName(hostLayer)
                : (!string.IsNullOrWhiteSpace(resolvedMasterPath) ? Path.GetFileName(resolvedMasterPath) : "Master.dwg");
            string summary = unchangedXrefs.Count > 0
                ? $"Host modified ({hostName}); reusing {unchangedXrefs.Count} unchanged XREF{(unchangedXrefs.Count == 1 ? "" : "s")}"
                : $"Host modified ({hostName}); refreshing model";

            return new IncrementalRefreshPlan
            {
                Kind = IncrementalRefreshPlanKind.FullWithLayerReuse,
                MasterDwgPath = resolvedMasterPath,
                ModifiedLayers = modifiedAll,
                ReusableLayers = unchangedXrefs,
                MissingLayers = missingLayers,
                ModifiedFileNames = modifiedFileNames,
                HasAccessibleSource = true,
                SummaryText = summary
            };
        }

        if (modifiedXrefs.Count > 0)
        {
            var reusableAll = new List<P3dViewSourceLayer>((hostLayer != null ? 1 : 0) + unchangedXrefs.Count);
            if (hostLayer != null && hostStatus == DwgFileChangeStatus.UpToDate)
                reusableAll.Add(hostLayer.Clone());
            reusableAll.AddRange(unchangedXrefs);

            string preview = FormatNamePreview(modifiedXrefs.Select(DisplayLayerName).ToList());
            string itemLabel = (hostLayer == null || modifiedXrefs.All(IsFederatedLayer)) ? "DWG" : "XREF";
            string summary = $"Incremental refresh: {modifiedXrefs.Count} modified {itemLabel}{(modifiedXrefs.Count == 1 ? "" : "s")} ({preview})";

            return new IncrementalRefreshPlan
            {
                Kind = IncrementalRefreshPlanKind.IncrementalXrefsOnly,
                MasterDwgPath = resolvedMasterPath,
                ModifiedLayers = modifiedXrefs,
                ReusableLayers = reusableAll,
                MissingLayers = missingLayers,
                ModifiedFileNames = modifiedFileNames,
                HasAccessibleSource = true,
                SummaryText = summary
            };
        }

        var allReusable = new List<P3dViewSourceLayer>((hostLayer != null ? 1 : 0) + unchangedXrefs.Count);
        if (hostLayer != null && hostStatus == DwgFileChangeStatus.UpToDate)
            allReusable.Add(hostLayer.Clone());
        allReusable.AddRange(unchangedXrefs);

        return new IncrementalRefreshPlan
        {
            Kind = IncrementalRefreshPlanKind.UpToDate,
            MasterDwgPath = resolvedMasterPath,
            ReusableLayers = allReusable,
            MissingLayers = missingLayers,
            ModifiedFileNames = modifiedFileNames,
            HasAccessibleSource = hasAnyAccessible,
            SummaryText = hasAnyAccessible ? "Up to date" : "Source DWG not accessible on this PC"
        };
    }

    public static bool IsHostLayer(P3dViewSourceLayer layer)
    {
        ArgumentNullException.ThrowIfNull(layer);
        return layer.IsHost || string.Equals(layer.LayerKey, HostLayerKey, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Returns true if <paramref name="layer"/> is an independent federated DWG layer ("DWG:...").
    /// </summary>
    public static bool IsFederatedLayer(P3dViewSourceLayer layer)
    {
        if (layer == null || layer.IsHost)
            return false;
        return !string.IsNullOrWhiteSpace(layer.LayerKey) &&
               layer.LayerKey.StartsWith(FederatedLayerPrefix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Builds a deterministic collision-free federated layer key ("DWG:{safeStem}:{8-hex uppercase sha256}")
    /// from the normalized full DWG path so identically named DWGs in different folders never collide.
    /// </summary>
    public static string BuildFederatedLayerKey(string fullDwgPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fullDwgPath);

        string normalized = DwgLinkTracker.NormalizePathKey(fullDwgPath);
        string safeStem = SanitizeFederatedStem(Path.GetFileNameWithoutExtension(normalized));
        string hashInput = OperatingSystem.IsWindows()
            ? normalized.ToUpperInvariant()
            : normalized;
        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(hashInput));
        string hex8 = Convert.ToHexString(digest.AsSpan(0, 4));
        return $"{FederatedLayerPrefix}{safeStem}:{hex8}";
    }

    private static string SanitizeFederatedStem(string? stem)
    {
        if (string.IsNullOrWhiteSpace(stem))
            return "DWG";

        var sb = new StringBuilder(stem.Length);
        foreach (char c in stem.Trim())
        {
            if (char.IsLetterOrDigit(c) || c == '-' || c == '_' || c == '.')
                sb.Append(c);
            else
                sb.Append('_');
        }

        string cleaned = sb.ToString().Trim('_');
        if (cleaned.Length > 48)
            cleaned = cleaned[..48];
        return string.IsNullOrEmpty(cleaned) ? "DWG" : cleaned;
    }

    /// <summary>
    /// Compares two row-major 4x4 XREF transforms (null treated as identity) within tolerance.
    /// </summary>
    public static bool AreTransformsEqual(double[]? a, double[]? b, double tolerance = 1e-6)
    {
        ReadOnlySpan<double> identity = stackalloc double[16]
        {
            1, 0, 0, 0,
            0, 1, 0, 0,
            0, 0, 1, 0,
            0, 0, 0, 1
        };

        ReadOnlySpan<double> sa = a is { Length: 16 } ? a : identity;
        ReadOnlySpan<double> sb = b is { Length: 16 } ? b : identity;

        for (int i = 0; i < 16; i++)
        {
            if (Math.Abs(sa[i] - sb[i]) > tolerance)
                return false;
        }
        return true;
    }

    /// <summary>
    /// Builds a deterministic normalized LayerKey ("HOST" or "XREF:{name}:{xformHash}").
    /// </summary>
    public static string BuildLayerKey(bool isHost, string sourceName, double[]? xrefTransform4x4)
    {
        if (isHost)
            return HostLayerKey;

        string cleanName = string.IsNullOrWhiteSpace(sourceName) ? "XREF" : sourceName.Trim();
        string hash = ComputeTransformHash(xrefTransform4x4);
        return $"XREF:{cleanName}:{hash}";
    }

    public static string ComputeTransformHash(double[]? xrefTransform4x4)
    {
        if (xrefTransform4x4 is not { Length: 16 })
            return "IDENTITY";

        bool isIdentity = AreTransformsEqual(xrefTransform4x4, null, 1e-6);
        if (isIdentity)
            return "IDENTITY";

        var sb = new StringBuilder(16 * 12);
        for (int i = 0; i < 16; i++)
        {
            if (i > 0) sb.Append(',');
            double rounded = Math.Round(xrefTransform4x4[i], 4);
            if (rounded == 0.0) rounded = 0.0; // avoid -0
            sb.Append(rounded.ToString("G12", CultureInfo.InvariantCulture));
        }

        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(digest.AsSpan(0, 4)).ToLowerInvariant();
    }

    private static DwgFileChangeStatus EvaluateLayerStatus(
        P3dViewSourceLayer layer,
        List<string> modifiedFileNames)
    {
        DwgFileChangeStatus primaryStatus = string.IsNullOrWhiteSpace(layer.SourceDwgPath)
            ? DwgFileChangeStatus.Missing
            : EvaluateStampStatus(layer.SourceDwgPath, layer.LastWriteUtc, layer.FileSizeBytes);

        if (primaryStatus == DwgFileChangeStatus.Modified)
            AddUniqueFileName(modifiedFileNames, layer.SourceName, layer.SourceDwgPath);

        bool childModified = false;
        bool anyChildAccessible = false;

        if (layer.ChildXrefs is { Count: > 0 })
        {
            foreach (var child in layer.ChildXrefs)
            {
                if (child == null || string.IsNullOrWhiteSpace(child.Path))
                    continue;

                DwgFileChangeStatus childStatus = EvaluateStampStatus(
                    child.Path,
                    child.LastWriteUtc,
                    child.FileSizeBytes);

                if (childStatus != DwgFileChangeStatus.Missing)
                    anyChildAccessible = true;

                if (childStatus == DwgFileChangeStatus.Modified)
                {
                    childModified = true;
                    AddUniqueFileName(modifiedFileNames, child.Name, child.Path);
                }
            }
        }

        if (primaryStatus == DwgFileChangeStatus.Modified || childModified)
            return DwgFileChangeStatus.Modified;

        if (primaryStatus == DwgFileChangeStatus.UpToDate || anyChildAccessible)
            return DwgFileChangeStatus.UpToDate;

        return DwgFileChangeStatus.Missing;
    }

    private static DwgFileChangeStatus EvaluateStampStatus(string path, DateTime recordedUtcRaw, long recordedSizeBytes)
    {
        try
        {
            if (!File.Exists(path))
                return DwgFileChangeStatus.Missing;

            var fi = new FileInfo(path);
            DateTime diskUtc = fi.LastWriteTimeUtc;
            long diskSize = fi.Length;
            DateTime recordedUtc = NormalizeUtc(recordedUtcRaw);

            bool timeChanged = Math.Abs((diskUtc - recordedUtc).TotalSeconds) > DwgLinkTracker.TimestampToleranceSeconds;
            bool sizeChanged = diskSize != recordedSizeBytes;

            return (timeChanged || sizeChanged)
                ? DwgFileChangeStatus.Modified
                : DwgFileChangeStatus.UpToDate;
        }
        catch
        {
            return DwgFileChangeStatus.Missing;
        }
    }

    private static bool SafeFileExists(string path)
    {
        try { return File.Exists(path); }
        catch { return false; }
    }

    private static DateTime NormalizeUtc(DateTime dt) => dt.Kind switch
    {
        DateTimeKind.Utc => dt,
        DateTimeKind.Local => dt.ToUniversalTime(),
        _ => DateTime.SpecifyKind(dt, DateTimeKind.Utc)
    };

    private static string DisplayLayerName(P3dViewSourceLayer layer)
    {
        if (!string.IsNullOrWhiteSpace(layer.SourceName))
            return layer.SourceName.Trim();
        if (!string.IsNullOrWhiteSpace(layer.SourceDwgPath))
            return Path.GetFileName(layer.SourceDwgPath);
        return string.IsNullOrWhiteSpace(layer.LayerKey) ? "Layer" : layer.LayerKey;
    }

    private static void AddUniqueFileName(List<string> list, string? name, string? path)
    {
        string display = !string.IsNullOrWhiteSpace(name)
            ? name.Trim()
            : (!string.IsNullOrWhiteSpace(path) ? Path.GetFileName(path) : string.Empty);

        if (string.IsNullOrWhiteSpace(display))
            return;

        if (!list.Any(existing => string.Equals(existing, display, StringComparison.OrdinalIgnoreCase)))
            list.Add(display);
    }

    private static string FormatNamePreview(List<string> names)
    {
        if (names.Count == 0) return string.Empty;
        if (names.Count <= 2) return string.Join(", ", names);
        return $"{names[0]}, {names[1]} +{names.Count - 2} more";
    }
}

public sealed record AcCoreConsoleInstallation(
    string AcadVersion,
    string AcCoreConsolePath,
    string? PluginDllPath,
    bool HasPlant3DProduct);

/// <summary>
/// Auto-discovers installed AutoCAD Plant 3D 2027 / 2026 accoreconsole.exe binaries
/// paired with the matching versioned Plant3DtoHTML.dll plugin.
/// </summary>
public static class AcCoreConsoleLocator
{
    public const string OverrideEnvVar = "P3D2HTML_ACCORECONSOLE";

    private static readonly (string Year, string ReleaseKey)[] SupportedVersions =
    {
        ("2027", "R26.0"),
        ("2026", "R25.1")
    };

    public static AcCoreConsoleInstallation? FindBest(
        string? preferredVersion = null,
        IEnumerable<string>? additionalSearchRoots = null)
    {
        List<AcCoreConsoleInstallation> all = FindAll(additionalSearchRoots);
        if (all.Count == 0)
            return null;

        string? normalizedPreferred = NormalizeYear(preferredVersion);

        return all
            .OrderByDescending(i => normalizedPreferred != null &&
                                    string.Equals(i.AcadVersion, normalizedPreferred, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(i => !string.IsNullOrWhiteSpace(i.PluginDllPath))
            .ThenByDescending(i => i.HasPlant3DProduct)
            .ThenByDescending(i => int.TryParse(i.AcadVersion, out int y) ? y : 0)
            .First();
    }

    public static List<AcCoreConsoleInstallation> FindAll(IEnumerable<string>? additionalSearchRoots = null)
    {
        var results = new List<AcCoreConsoleInstallation>();
        var seenExe = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Optional explicit env var override for custom installations or test harnesses
        string? envExe = Environment.GetEnvironmentVariable(OverrideEnvVar);
        if (!string.IsNullOrWhiteSpace(envExe) && SafeFileExists(envExe))
        {
            string fullExe = Path.GetFullPath(envExe.Trim());
            string year = GuessYearFromPath(fullExe) ?? "2027";
            string? plugin = FindPluginDll(year, additionalSearchRoots);
            bool hasPlant3d = HasPlant3DFolder(Path.GetDirectoryName(fullExe));
            if (seenExe.Add(fullExe))
                results.Add(new AcCoreConsoleInstallation(year, fullExe, plugin, hasPlant3d));
        }

        foreach (var (year, releaseKey) in SupportedVersions)
        {
            var candidateDirs = new List<string>();

            if (OperatingSystem.IsWindows())
            {
                candidateDirs.AddRange(QueryRegistryAcadLocations(releaseKey));
            }

            string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (!string.IsNullOrWhiteSpace(programFiles))
                candidateDirs.Add(Path.Combine(programFiles, "Autodesk", $"AutoCAD {year}"));

            candidateDirs.Add($@"C:\Program Files\Autodesk\AutoCAD {year}");

            foreach (string rawDir in candidateDirs)
            {
                if (string.IsNullOrWhiteSpace(rawDir))
                    continue;

                string exePath;
                try
                {
                    exePath = Path.GetFullPath(Path.Combine(rawDir.Trim(), "accoreconsole.exe"));
                }
                catch
                {
                    continue;
                }

                if (!SafeFileExists(exePath) || !seenExe.Add(exePath))
                    continue;

                string? pluginDll = FindPluginDll(year, additionalSearchRoots);
                bool hasPlant3d = HasPlant3DFolder(Path.GetDirectoryName(exePath));
                results.Add(new AcCoreConsoleInstallation(year, exePath, pluginDll, hasPlant3d));
            }
        }

        return results;
    }

    public static string? FindPluginDll(string acadYear, IEnumerable<string>? additionalSearchRoots = null)
    {
        if (string.IsNullOrWhiteSpace(acadYear))
            return null;

        string year = acadYear.Trim();
        var candidates = new List<string>();

        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrWhiteSpace(appData))
            candidates.Add(Path.Combine(appData, "Autodesk", "ApplicationPlugins", "Plant3DtoHTML.bundle", "Contents", year, "Plant3DtoHTML.dll"));

        string commonAppData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        if (!string.IsNullOrWhiteSpace(commonAppData))
            candidates.Add(Path.Combine(commonAppData, "Autodesk", "ApplicationPlugins", "Plant3DtoHTML.bundle", "Contents", year, "Plant3DtoHTML.dll"));

        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!string.IsNullOrWhiteSpace(programFiles))
            candidates.Add(Path.Combine(programFiles, "Autodesk", "ApplicationPlugins", "Plant3DtoHTML.bundle", "Contents", year, "Plant3DtoHTML.dll"));

        var searchRoots = new List<string>();
        if (additionalSearchRoots != null)
        {
            foreach (string root in additionalSearchRoots)
            {
                if (!string.IsNullOrWhiteSpace(root))
                    searchRoots.Add(root);
            }
        }

        if (!string.IsNullOrWhiteSpace(AppContext.BaseDirectory))
            searchRoots.Add(AppContext.BaseDirectory);

        string? asmDir = Path.GetDirectoryName(typeof(AcCoreConsoleLocator).Assembly.Location);
        if (!string.IsNullOrWhiteSpace(asmDir))
            searchRoots.Add(asmDir);

        foreach (string root in searchRoots)
        {
            AddRelativePluginCandidates(candidates, root, year);
        }

        foreach (string candidate in candidates)
        {
            try
            {
                string full = Path.GetFullPath(candidate);
                if (SafeFileExists(full))
                    return full;
            }
            catch
            {
                // Ignore malformed paths
            }
        }

        return null;
    }

    private static void AddRelativePluginCandidates(List<string> candidates, string startDir, string year)
    {
        try
        {
            string? current = Path.GetFullPath(startDir);
            for (int depth = 0; depth < 7 && !string.IsNullOrWhiteSpace(current); depth++)
            {
                // Sibling inside Plant3DtoHTML.bundle\Contents\{ViewerApp|{year}}
                candidates.Add(Path.Combine(current, year, "Plant3DtoHTML.dll"));
                candidates.Add(Path.Combine(current, "Contents", year, "Plant3DtoHTML.dll"));
                candidates.Add(Path.Combine(current, "Plant3DtoHTML.bundle", "Contents", year, "Plant3DtoHTML.dll"));
                candidates.Add(Path.Combine(current, "dist", "Plant3DtoHTML.bundle", "Contents", year, "Plant3DtoHTML.dll"));
                candidates.Add(Path.Combine(current, "src", "Plant3DtoHTML.Plugin", "bin", "Release", "net10.0-windows", $"acad{year}", "Plant3DtoHTML.dll"));

                current = Path.GetDirectoryName(current);
            }
        }
        catch
        {
            // Ignore directory walk errors
        }
    }

    private static bool HasPlant3DFolder(string? acadDir)
    {
        if (string.IsNullOrWhiteSpace(acadDir))
            return false;
        try
        {
            return Directory.Exists(Path.Combine(acadDir, "PLNT3D"));
        }
        catch
        {
            return false;
        }
    }

    private static string? NormalizeYear(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
            return null;
        if (version.Contains("2027", StringComparison.Ordinal))
            return "2027";
        if (version.Contains("2026", StringComparison.Ordinal))
            return "2026";
        return version.Trim();
    }

    private static string? GuessYearFromPath(string path)
    {
        if (path.Contains("2027", StringComparison.Ordinal)) return "2027";
        if (path.Contains("2026", StringComparison.Ordinal)) return "2026";
        return null;
    }

    private static bool SafeFileExists(string path)
    {
        try { return File.Exists(path); }
        catch { return false; }
    }

    // Minimal zero-dependency Win32 Registry query for HKLM\SOFTWARE\Autodesk\AutoCAD\{R26.0|R25.1}\*\AcadLocation
    private static readonly nint HkeyLocalMachine = unchecked((nint)0x80000002);
    private const uint KeyRead = 0x20019;
    private const uint KeyWow6464Key = 0x0100;
    private const uint RegSz = 1;
    private const uint RegExpandSz = 2;

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegOpenKeyExW(
        nint hKey,
        string lpSubKey,
        uint ulOptions,
        uint samDesired,
        out nint phkResult);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegEnumKeyExW(
        nint hKey,
        uint dwIndex,
        char[] lpName,
        ref uint lpcchName,
        nint lpReserved,
        nint lpClass,
        nint lpcchClass,
        nint lpftLastWriteTime);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegQueryValueExW(
        nint hKey,
        string lpValueName,
        nint lpReserved,
        out uint lpType,
        byte[]? lpData,
        ref uint lpcbData);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern int RegCloseKey(nint hKey);

    private static List<string> QueryRegistryAcadLocations(string releaseKey)
    {
        var locations = new List<string>();
        string baseSubKey = $@"SOFTWARE\Autodesk\AutoCAD\{releaseKey}";

        if (RegOpenKeyExW(HkeyLocalMachine, baseSubKey, 0, KeyRead | KeyWow6464Key, out nint releaseHKey) != 0)
            return locations;

        try
        {
            char[] nameBuf = new char[256];
            for (uint index = 0; ; index++)
            {
                uint nameLen = (uint)nameBuf.Length;
                int enumRes = RegEnumKeyExW(releaseHKey, index, nameBuf, ref nameLen, 0, 0, 0, 0);
                if (enumRes != 0)
                    break;

                string subName = new(nameBuf, 0, (int)nameLen);
                if (RegOpenKeyExW(releaseHKey, subName, 0, KeyRead | KeyWow6464Key, out nint subHKey) != 0)
                    continue;

                try
                {
                    string? loc = QueryRegistryStringValue(subHKey, "AcadLocation");
                    if (!string.IsNullOrWhiteSpace(loc))
                        locations.Add(loc.Trim());
                }
                finally
                {
                    _ = RegCloseKey(subHKey);
                }
            }
        }
        catch
        {
            // Registry discovery is best-effort
        }
        finally
        {
            _ = RegCloseKey(releaseHKey);
        }

        return locations;
    }

    private static string? QueryRegistryStringValue(nint hKey, string valueName)
    {
        uint byteLen = 0;
        if (RegQueryValueExW(hKey, valueName, 0, out uint valueType, null, ref byteLen) != 0 ||
            byteLen == 0 ||
            (valueType != RegSz && valueType != RegExpandSz))
        {
            return null;
        }

        byte[] data = new byte[byteLen];
        if (RegQueryValueExW(hKey, valueName, 0, out valueType, data, ref byteLen) != 0)
            return null;

        string raw = Encoding.Unicode.GetString(data, 0, (int)byteLen).TrimEnd('\0');
        return valueType == RegExpandSz ? Environment.ExpandEnvironmentVariables(raw) : raw;
    }
}
