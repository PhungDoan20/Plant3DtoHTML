using System.IO;
using System.Runtime.CompilerServices;
using Autodesk.ProcessPower.PlantInstance;
using Autodesk.ProcessPower.ProjectManager;

namespace Plant3DtoHTML.Plugin.Extraction;

/// <summary>
/// Passive read-only metadata record for a discovered project or folder .dwg file.
/// </summary>
public sealed class DiscoveredProjectDwg
{
    public string FullPath { get; init; } = string.Empty;
    public string RelativeDisplayPath { get; init; } = string.Empty;
    public string FileName { get; init; } = string.Empty;
    public string FolderGroup { get; init; } = string.Empty;
    public long FileSizeBytes { get; init; }
    public DateTime LastWriteUtc { get; init; }
    public bool IsActiveDrawing { get; init; }
    public bool IsFromProject { get; init; }
}

/// <summary>
/// Strictly read-only project and folder .dwg discoverer.
/// Queries the active Plant 3D Piping project metadata passively or scans a directory with passive FileInfo stat only.
/// Never opens, locks, or modifies any .dwg file or project database.
/// </summary>
public static class PlantProjectDwgDiscoverer
{
    private const int MaxFolderScanDwgs = 500;
    private const int MaxFolderScanDepth = 4;

    private static readonly HashSet<string> SkippedDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git",
        ".vs",
        "bin",
        "obj",
        "temp",
        "tmp",
        "backup",
        "backups",
        "bak",
        "$recycle.bin",
        "system volume information"
    };

    /// <summary>
    /// Discovers 3D .dwg files from the active Plant 3D Piping project, falling back to passively
    /// scanning the active drawing's directory when AutoCAD is not inside a Plant 3D project.
    /// </summary>
    public static List<DiscoveredProjectDwg> DiscoverProjectDwgs(string? activeDwgPath = null)
    {
        return DiscoverProjectDwgs(activeDwgPath, out _, out _);
    }

    /// <summary>
    /// Discovers 3D .dwg files from the active Plant 3D Piping project (or falls back to the active
    /// drawing's directory) and reports the discovered project name and source origin.
    /// </summary>
    public static List<DiscoveredProjectDwg> DiscoverProjectDwgs(
        string? activeDwgPath,
        out string? projectName,
        out bool isFromPlantProject)
    {
        projectName = null;
        isFromPlantProject = false;

        string? normalizedActive = NormalizePathOrNull(activeDwgPath);

        try
        {
            List<DiscoveredProjectDwg> projectDwgs = TryDiscoverFromActivePlantProject(
                normalizedActive,
                out string? detectedProjectName);

            if (!string.IsNullOrWhiteSpace(detectedProjectName))
                projectName = detectedProjectName;

            if (projectDwgs.Count > 0)
            {
                isFromPlantProject = true;
                return projectDwgs;
            }
        }
        catch
        {
            // Fall through to passive folder scan when Plant 3D project API is unavailable
        }

        if (!string.IsNullOrWhiteSpace(normalizedActive))
        {
            string? activeDir = Path.GetDirectoryName(normalizedActive);
            if (!string.IsNullOrWhiteSpace(activeDir) && Directory.Exists(activeDir))
            {
                return DiscoverFromFolderInternal(activeDir, normalizedActive, isFromProject: false);
            }
        }

        return new List<DiscoveredProjectDwg>();
    }

    /// <summary>
    /// Passively scans <paramref name="folderPath"/> (and non-hidden subdirectories up to bounded depth)
    /// for existing .dwg files using FileInfo stat only. Never opens or locks any .dwg file.
    /// </summary>
    public static List<DiscoveredProjectDwg> DiscoverFromFolder(string folderPath, string? activeDwgPath = null)
    {
        if (string.IsNullOrWhiteSpace(folderPath))
            return new List<DiscoveredProjectDwg>();

        string fullFolder;
        try
        {
            fullFolder = Path.GetFullPath(folderPath.Trim());
        }
        catch
        {
            return new List<DiscoveredProjectDwg>();
        }

        if (!Directory.Exists(fullFolder))
            return new List<DiscoveredProjectDwg>();

        string? normalizedActive = NormalizePathOrNull(activeDwgPath);
        return DiscoverFromFolderInternal(fullFolder, normalizedActive, isFromProject: false);
    }

    /// <summary>
    /// Builds a passive metadata entry for a single existing .dwg file path (used by "+ Add DWG...").
    /// Returns null if the path is invalid, non-.dwg, or does not exist on disk.
    /// </summary>
    public static DiscoveredProjectDwg? CreateFromFilePath(
        string dwgPath,
        string? activeDwgPath = null,
        string? baseRootDir = null,
        bool isFromProject = false)
    {
        if (string.IsNullOrWhiteSpace(dwgPath))
            return null;

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(dwgPath.Trim());
        }
        catch
        {
            return null;
        }

        if (!IsValidDwgFileName(fullPath) || !SafeFileExists(fullPath))
            return null;

        string? normalizedActive = NormalizePathOrNull(activeDwgPath);
        string relativeDisplay = ComputeRelativeDisplayPath(fullPath, explicitRelative: null, baseRootDir);
        return BuildDiscoveredItem(fullPath, relativeDisplay, normalizedActive, isFromProject);
    }

    /// <summary>
    /// Returns the active Plant 3D project name if available (strictly read-only).
    /// </summary>
    public static string? TryGetActiveProjectName()
    {
        try
        {
            return TryGetActiveProjectNameCore();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Formats a file byte count as a compact human-readable label (e.g. "1.8 MB", "420 KB").
    /// </summary>
    public static string FormatFileSize(long bytes)
    {
        if (bytes < 0) bytes = 0;
        if (bytes >= 1024L * 1024L)
            return $"{bytes / (1024.0 * 1024.0):F1} MB";
        if (bytes >= 1024L)
            return $"{bytes / 1024.0:F0} KB";
        return $"{bytes} B";
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string? TryGetActiveProjectNameCore()
    {
        PlantProject? currentProj = PlantApplication.CurrentProject;
        string? name = currentProj?.Name;
        return string.IsNullOrWhiteSpace(name) ? null : name.Trim();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static List<DiscoveredProjectDwg> TryDiscoverFromActivePlantProject(
        string? normalizedActiveDwg,
        out string? projectName)
    {
        projectName = null;
        var results = new List<DiscoveredProjectDwg>();

        PlantProject? currentProj = PlantApplication.CurrentProject;
        if (currentProj == null)
            return results;

        if (!string.IsNullOrWhiteSpace(currentProj.Name))
            projectName = currentProj.Name.Trim();

        ProjectPartCollection? parts = currentProj.ProjectParts;
        if (parts == null || !parts.Contains("Piping"))
            return results;

        Project? pipingPart = parts["Piping"];
        if (pipingPart == null)
            return results;

        string? baseRootDir = FirstExistingDirectory(
            TryGetString(() => pipingPart.ResolvedProjectDwgDirectory),
            TryGetString(() => pipingPart.ProjectDwgDirectory),
            TryGetString(() => currentProj.ProjectFolderPath));

        var rawDrawings = pipingPart.GetPnPDrawingFiles();
        if (rawDrawings == null)
            return results;

        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (PnPProjectDrawing? dwg in rawDrawings)
        {
            if (dwg == null)
                continue;

            string? candidatePath = FirstNonEmpty(
                TryGetString(() => dwg.ResolvedFilePath),
                TryGetString(() => dwg.AbsoluteFileName));

            if (string.IsNullOrWhiteSpace(candidatePath))
                continue;

            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(candidatePath.Trim());
            }
            catch
            {
                continue;
            }

            if (!IsValidDwgFileName(fullPath) || !SafeFileExists(fullPath))
                continue;

            string normKey = DrawingTraverser.NormalizePathKey(fullPath);
            if (!seenPaths.Add(normKey))
                continue;

            string? relFromProject = TryGetString(() => dwg.RelativeFileName);
            string relativeDisplay = ComputeRelativeDisplayPath(fullPath, relFromProject, baseRootDir);

            DiscoveredProjectDwg? item = BuildDiscoveredItem(
                fullPath,
                relativeDisplay,
                normalizedActiveDwg,
                isFromProject: true);
            if (item != null)
                results.Add(item);
        }

        SortDiscoveredDwgs(results);
        return results;
    }

    private static List<DiscoveredProjectDwg> DiscoverFromFolderInternal(
        string fullRootDir,
        string? normalizedActiveDwg,
        bool isFromProject)
    {
        var results = new List<DiscoveredProjectDwg>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visitedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<(string Dir, int Depth)>();

        string normalizedRoot = DrawingTraverser.NormalizePathKey(fullRootDir);
        visitedDirs.Add(normalizedRoot);
        queue.Enqueue((fullRootDir, 0));

        while (queue.Count > 0 && results.Count < MaxFolderScanDwgs)
        {
            var (currentDir, depth) = queue.Dequeue();

            try
            {
                foreach (string file in Directory.EnumerateFiles(currentDir, "*.dwg", SearchOption.TopDirectoryOnly))
                {
                    if (results.Count >= MaxFolderScanDwgs)
                        break;

                    string fullFile;
                    try
                    {
                        fullFile = Path.GetFullPath(file);
                    }
                    catch
                    {
                        continue;
                    }

                    if (!IsValidDwgFileName(fullFile))
                        continue;

                    try
                    {
                        FileAttributes attrs = File.GetAttributes(fullFile);
                        if ((attrs & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint)) != 0)
                            continue;
                    }
                    catch
                    {
                        continue;
                    }

                    string normKey = DrawingTraverser.NormalizePathKey(fullFile);
                    if (!seenPaths.Add(normKey))
                        continue;

                    string relDisplay = ComputeRelativeDisplayPath(fullFile, explicitRelative: null, fullRootDir);
                    DiscoveredProjectDwg? item = BuildDiscoveredItem(
                        fullFile,
                        relDisplay,
                        normalizedActiveDwg,
                        isFromProject);
                    if (item != null)
                        results.Add(item);
                }
            }
            catch
            {
                // Ignore inaccessible files in this folder
            }

            if (depth >= MaxFolderScanDepth || results.Count >= MaxFolderScanDwgs)
                continue;

            try
            {
                foreach (string subDir in Directory.EnumerateDirectories(currentDir))
                {
                    if (ShouldSkipDirectory(subDir))
                        continue;

                    string normSub = DrawingTraverser.NormalizePathKey(subDir);
                    if (visitedDirs.Add(normSub))
                        queue.Enqueue((subDir, depth + 1));
                }
            }
            catch
            {
                // Ignore inaccessible subdirectories
            }
        }

        SortDiscoveredDwgs(results);
        return results;
    }

    private static DiscoveredProjectDwg? BuildDiscoveredItem(
        string fullPath,
        string relativeDisplayPath,
        string? normalizedActiveDwg,
        bool isFromProject)
    {
        try
        {
            var fi = new FileInfo(fullPath);
            if (!fi.Exists)
                return null;

            string fileName = fi.Name;
            string cleanRelative = string.IsNullOrWhiteSpace(relativeDisplayPath)
                ? fileName
                : relativeDisplayPath.Replace('/', '\\').TrimStart('\\');

            string folderGroup = Path.GetDirectoryName(cleanRelative) ?? string.Empty;
            string normFull = DrawingTraverser.NormalizePathKey(fullPath);
            bool isActive = !string.IsNullOrWhiteSpace(normalizedActiveDwg) &&
                            string.Equals(normFull, normalizedActiveDwg, StringComparison.OrdinalIgnoreCase);

            return new DiscoveredProjectDwg
            {
                FullPath = fullPath,
                RelativeDisplayPath = cleanRelative,
                FileName = fileName,
                FolderGroup = folderGroup,
                FileSizeBytes = fi.Length,
                LastWriteUtc = fi.LastWriteTimeUtc,
                IsActiveDrawing = isActive,
                IsFromProject = isFromProject
            };
        }
        catch
        {
            return null;
        }
    }

    private static string ComputeRelativeDisplayPath(string fullPath, string? explicitRelative, string? baseRootDir)
    {
        if (!string.IsNullOrWhiteSpace(explicitRelative))
        {
            string rel = explicitRelative.Trim().Replace('/', '\\');
            while (rel.StartsWith(".\\", StringComparison.Ordinal))
                rel = rel[2..];
            rel = rel.TrimStart('\\');

            if (rel.StartsWith("Plant 3D Models\\", StringComparison.OrdinalIgnoreCase) && rel.Length > 16)
                rel = rel[16..];
            else if (rel.StartsWith("Plant_3D_Models\\", StringComparison.OrdinalIgnoreCase) && rel.Length > 16)
                rel = rel[16..];

            if (!string.IsNullOrWhiteSpace(rel) && !Path.IsPathRooted(rel))
                return rel;
        }

        if (!string.IsNullOrWhiteSpace(baseRootDir))
        {
            try
            {
                string rel = Path.GetRelativePath(baseRootDir, fullPath);
                if (!string.IsNullOrWhiteSpace(rel) &&
                    !Path.IsPathRooted(rel) &&
                    !rel.StartsWith("..", StringComparison.Ordinal))
                {
                    return rel.Replace('/', '\\');
                }
            }
            catch
            {
                // Ignore cross-drive relative path computation failures
            }
        }

        return Path.GetFileName(fullPath);
    }

    private static bool ShouldSkipDirectory(string dirPath)
    {
        try
        {
            string name = Path.GetFileName(dirPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.IsNullOrWhiteSpace(name))
                return true;

            if (name.StartsWith(".", StringComparison.Ordinal) || SkippedDirectoryNames.Contains(name))
                return true;

            FileAttributes attrs = File.GetAttributes(dirPath);
            if ((attrs & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint)) != 0)
                return true;

            return false;
        }
        catch
        {
            return true;
        }
    }

    private static bool IsValidDwgFileName(string fullPath)
    {
        string fileName = Path.GetFileName(fullPath);
        if (string.IsNullOrWhiteSpace(fileName))
            return false;

        if (fileName.StartsWith("~", StringComparison.Ordinal) ||
            fileName.StartsWith(".", StringComparison.Ordinal))
        {
            return false;
        }

        return fileName.EndsWith(".dwg", StringComparison.OrdinalIgnoreCase);
    }

    private static void SortDiscoveredDwgs(List<DiscoveredProjectDwg> items)
    {
        items.Sort((a, b) =>
        {
            int grpCmp = StringComparer.OrdinalIgnoreCase.Compare(a.FolderGroup, b.FolderGroup);
            if (grpCmp != 0)
                return grpCmp;
            int nameCmp = StringComparer.OrdinalIgnoreCase.Compare(a.FileName, b.FileName);
            if (nameCmp != 0)
                return nameCmp;
            return StringComparer.OrdinalIgnoreCase.Compare(a.FullPath, b.FullPath);
        });
    }

    private static string? NormalizePathOrNull(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        return DrawingTraverser.NormalizePathKey(path);
    }

    private static bool SafeFileExists(string path)
    {
        try { return File.Exists(path); }
        catch { return false; }
    }

    private static string? FirstExistingDirectory(params string?[] candidates)
    {
        foreach (string? c in candidates)
        {
            if (string.IsNullOrWhiteSpace(c))
                continue;
            try
            {
                string full = Path.GetFullPath(c.Trim());
                if (Directory.Exists(full))
                    return full;
            }
            catch
            {
                // Ignore malformed paths
            }
        }
        return null;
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

    private static string? TryGetString(Func<string?> getter)
    {
        try
        {
            return getter();
        }
        catch
        {
            return null;
        }
    }
}
