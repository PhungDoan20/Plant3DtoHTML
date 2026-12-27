using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Autodesk.AutoCAD.DatabaseServices;
using Plant3DtoHTML.Core.Links;
using Plant3DtoHTML.Core.Models;

namespace Plant3DtoHTML.Plugin.Extraction;

/// <summary>
/// Strictly read-only SQLite reader operating ONLY on an isolated shadow copy of Plant 3D's Piping.dcf.
/// Uses direct C-API P/Invoke against AutoCAD's bundled e_sqlite3.dll (SQLITE_OPEN_READONLY, SELECT-only),
/// preloads drawing datalinks, full class inheritance properties (including custom project properties),
/// and P3dLineGroup relationships into memory, and immediately closes the native SQLite handle.
/// Never opens, locks, or modifies a live Plant 3D project database.
/// </summary>
public sealed class ShadowPipingDcfReader : IDisposable
{
    private const int SqliteOk = 0;
    private const int SqliteRow = 100;
    private const int SqliteDone = 101;
    private const int SqliteOpenReadOnly = 0x00000001;
    private const int SqliteOpenUri = 0x00000040;

    private const int SqliteTypeInteger = 1;
    private const int SqliteTypeFloat = 2;
    private const int SqliteTypeText = 3;
    private const int SqliteTypeBlob = 4;
    private const int SqliteTypeNull = 5;

    private static ReadOnlySpan<byte> SqliteHeaderPrefix => "SQLite format 3\0"u8;

    private static readonly HashSet<string> IgnoredColumnNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "PnPID", "PnPGuid", "PnPStatus", "PnPRevision", "PnPTimestamp",
        "RowId", "ExecutionMode", "PnPTimestampGuid", "AcquisitionProperties"
    };

    private static readonly string[] FallbackKnownTables =
    {
        "EngineeringItems",
        "PipeRunComponent",
        "Pipe",
        "Equipment",
        "Fasteners",
        "SteelStructure",
        "StructureMember",
        "StructurePlate",
        "StructureGrating",
        "StructureAnchor",
        "StructureRailing",
        "StructureLadder",
        "StructureStair",
        "Elbow",
        "Flange",
        "BlindFlange",
        "Valve",
        "Tee",
        "Reducer",
        "Cap",
        "Olet",
        "Plug",
        "Nipple",
        "Swage",
        "Support",
        "Nozzle",
        "InlineInstrument",
        "Instrument",
        "OrificePlate",
        "SpectacleBlind",
        "Pump",
        "Tank",
        "Vessel",
        "HeatExchanger",
        "Columns",
        "MiscEquipment",
        "P3dConnector"
    };

    private sealed class DrawingEntry
    {
        public long DwgId { get; init; }
        public string FileName { get; init; } = string.Empty;
        public string Stem { get; init; } = string.Empty;
        public string Title { get; init; } = string.Empty;
        public string NormalizedRelPath { get; init; } = string.Empty;
    }

    private sealed class EntityEntry
    {
        public long RowId { get; init; }
        public long DwgId { get; init; }
        public ulong Handle { get; init; }
        public string ClassName { get; set; } = string.Empty;
        public long LineGroupId { get; set; }
        public Dictionary<string, string> Properties { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private readonly List<DrawingEntry> _drawings = new();
    private readonly Dictionary<string, List<DrawingEntry>> _drawingsByFileName = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<DrawingEntry>> _drawingsByStem = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<DrawingEntry>> _drawingsByTitle = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(long DwgId, ulong Handle), EntityEntry> _entitiesByKey = new();
    private readonly Dictionary<long, Dictionary<string, string>> _lineGroupProps = new();
    private bool _disposed;

    public string ShadowDcfPath { get; }
    public int LoadedDrawingCount => _drawings.Count;
    public int LoadedEntityCount => _entitiesByKey.Count;
    public long PreloadElapsedMs { get; }

    public static string? TryFindProjectPipingDcf(string? dwgPath) =>
        BackgroundAcCoreRefreshRunner.FindProjectPipingDcf(dwgPath);

    public static bool IsSqliteFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        try
        {
            if (!File.Exists(path))
                return false;

            using var fs = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);

            if (fs.Length < SqliteHeaderPrefix.Length)
                return false;

            Span<byte> header = stackalloc byte[16];
            fs.ReadExactly(header);
            return header.SequenceEqual(SqliteHeaderPrefix);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Best-effort factory returning null cleanly if the path is missing, not SQLite (e.g. SQL Server XML pointer),
    /// or e_sqlite3.dll cannot be loaded.
    /// </summary>
    public static ShadowPipingDcfReader? TryOpen(
        string? shadowPipingDcfPath,
        IEnumerable<string>? targetDwgNames = null)
    {
        if (string.IsNullOrWhiteSpace(shadowPipingDcfPath) || !IsSqliteFile(shadowPipingDcfPath))
            return null;

        try
        {
            return new ShadowPipingDcfReader(shadowPipingDcfPath, targetDwgNames);
        }
        catch
        {
            return null;
        }
    }

    public ShadowPipingDcfReader(
        string shadowPipingDcfPath,
        IEnumerable<string>? targetDwgNames = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(shadowPipingDcfPath);
        string fullPath = Path.GetFullPath(shadowPipingDcfPath.Trim());
        if (!File.Exists(fullPath))
            throw new FileNotFoundException("Shadow Piping.dcf file was not found.", fullPath);
        if (!IsSqliteFile(fullPath))
            throw new InvalidDataException($"File is not a SQLite database: {fullPath}");

        ShadowDcfPath = fullPath;
        var sw = Stopwatch.StartNew();

        Sqlite3Api api = Sqlite3Api.GetRequired();
        nint db = OpenReadOnlyConnection(api, fullPath);
        try
        {
            PreloadAll(api, db, targetDwgNames);
        }
        finally
        {
            _ = api.CloseV2(db);
        }

        sw.Stop();
        PreloadElapsedMs = sw.ElapsedMilliseconds;
    }

    public bool TryPopulateProperties(
        string? drawingNameOrPath,
        Handle entityHandle,
        ComponentRecord rec)
    {
        return TryPopulateProperties(drawingNameOrPath, unchecked((ulong)entityHandle.Value), rec);
    }

    public bool TryPopulateProperties(
        string? drawingNameOrPath,
        ulong entityHandle,
        ComponentRecord rec)
    {
        ArgumentNullException.ThrowIfNull(rec);
        if (_disposed || entityHandle == 0 || _entitiesByKey.Count == 0)
            return false;

        EntityEntry? entry = FindEntityEntry(drawingNameOrPath, entityHandle);
        if (entry == null)
            return false;

        if (!string.IsNullOrWhiteSpace(entry.ClassName))
        {
            rec.Properties["Plant3DClass"] = entry.ClassName;
            if (rec.PartType is "Part" or "PipeInlineAsset" or "InlineAsset")
                rec.PartType = PlantMetadataExtractor.FormatFriendlyClassName(entry.ClassName);
        }

        foreach (var kv in entry.Properties)
        {
            if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                rec.Properties[kv.Key] = kv.Value;
        }

        if (entry.LineGroupId > 0 &&
            _lineGroupProps.TryGetValue(entry.LineGroupId, out Dictionary<string, string>? lgProps))
        {
            foreach (var kv in lgProps)
            {
                if (!rec.Properties.ContainsKey(kv.Key))
                {
                    rec.Properties[kv.Key] = kv.Value;
                }
                else if (kv.Key.Equals("Tag", StringComparison.OrdinalIgnoreCase) &&
                         !rec.Properties.ContainsKey("LineGroupTag"))
                {
                    rec.Properties["LineGroupTag"] = kv.Value;
                }
            }
        }

        return true;
    }

    public bool TryGetProperties(
        string? drawingNameOrPath,
        ulong entityHandle,
        out string? plant3DClassName,
        out IReadOnlyDictionary<string, string>? properties)
    {
        plant3DClassName = null;
        properties = null;
        if (_disposed || entityHandle == 0 || _entitiesByKey.Count == 0)
            return false;

        EntityEntry? entry = FindEntityEntry(drawingNameOrPath, entityHandle);
        if (entry == null)
            return false;

        var merged = new Dictionary<string, string>(entry.Properties, StringComparer.OrdinalIgnoreCase);
        if (entry.LineGroupId > 0 &&
            _lineGroupProps.TryGetValue(entry.LineGroupId, out Dictionary<string, string>? lgProps))
        {
            foreach (var kv in lgProps)
            {
                if (!merged.ContainsKey(kv.Key))
                {
                    merged[kv.Key] = kv.Value;
                }
                else if (kv.Key.Equals("Tag", StringComparison.OrdinalIgnoreCase) &&
                         !merged.ContainsKey("LineGroupTag"))
                {
                    merged["LineGroupTag"] = kv.Value;
                }
            }
        }

        plant3DClassName = entry.ClassName;
        properties = merged;
        return true;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _entitiesByKey.Clear();
        _lineGroupProps.Clear();
        _drawings.Clear();
        _drawingsByFileName.Clear();
        _drawingsByStem.Clear();
        _drawingsByTitle.Clear();
    }

    private EntityEntry? FindEntityEntry(string? drawingNameOrPath, ulong entityHandle)
    {
        if (!string.IsNullOrWhiteSpace(drawingNameOrPath))
        {
            List<DrawingEntry>? candidates = ResolveCandidateDrawings(drawingNameOrPath);
            if (candidates != null)
            {
                for (int i = 0; i < candidates.Count; i++)
                {
                    if (_entitiesByKey.TryGetValue((candidates[i].DwgId, entityHandle), out EntityEntry? found))
                        return found;
                }
            }
            return null;
        }

        // Only allow drawing-agnostic fallback when exactly one drawing was preloaded
        if (_drawings.Count == 1 &&
            _entitiesByKey.TryGetValue((_drawings[0].DwgId, entityHandle), out EntityEntry? single))
        {
            return single;
        }

        return null;
    }

    private List<DrawingEntry>? ResolveCandidateDrawings(string drawingNameOrPath)
    {
        string normalized = NormalizePathSlashes(drawingNameOrPath);
        if (string.IsNullOrEmpty(normalized))
            return null;

        string fileName = ExtractLastSegment(normalized);
        string stem = StripDwgExtension(fileName);

        if (_drawingsByFileName.TryGetValue(fileName, out List<DrawingEntry>? byFile))
        {
            return byFile.Count == 1 ? byFile : OrderByPathOverlap(byFile, normalized);
        }

        if (_drawingsByStem.TryGetValue(stem, out List<DrawingEntry>? byStem))
        {
            return byStem.Count == 1 ? byStem : OrderByPathOverlap(byStem, normalized);
        }

        if (_drawingsByTitle.TryGetValue(stem, out List<DrawingEntry>? byTitle))
        {
            return byTitle.Count == 1 ? byTitle : OrderByPathOverlap(byTitle, normalized);
        }

        return null;
    }

    private static List<DrawingEntry> OrderByPathOverlap(List<DrawingEntry> candidates, string normalizedQueryPath)
    {
        if (!normalizedQueryPath.Contains('/', StringComparison.Ordinal))
            return candidates;

        return candidates
            .OrderByDescending(d => ComputeSuffixOverlapLength(normalizedQueryPath, d.NormalizedRelPath))
            .ToList();
    }

    private static int ComputeSuffixOverlapLength(string a, string b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b))
            return 0;

        int ia = a.Length - 1;
        int ib = b.Length - 1;
        int matched = 0;
        while (ia >= 0 && ib >= 0)
        {
            if (char.ToUpperInvariant(a[ia]) != char.ToUpperInvariant(b[ib]))
                break;
            matched++;
            ia--;
            ib--;
        }
        return matched;
    }

    // -------------------------------------------------------------------------
    // Strictly SELECT-only Preload Pipeline
    // -------------------------------------------------------------------------

    private void PreloadAll(Sqlite3Api api, nint db, IEnumerable<string>? targetDwgNames)
    {
        // 1. Discover physical SQLite tables
        var existingTables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        ExecuteSelect(api, db, "SELECT name FROM sqlite_master WHERE type='table'", stmt =>
        {
            string? name = ReadColumnText(api, stmt, 0);
            if (!string.IsNullOrWhiteSpace(name))
                existingTables[name] = name;
        });

        if (!existingTables.TryGetValue("PnPDrawings", out string? drawingsTable) ||
            !existingTables.TryGetValue("PnPDataLinks", out string? dataLinksTable))
        {
            return;
        }

        // 2. Load PnPDrawings
        LoadDrawings(api, db, drawingsTable);
        if (_drawings.Count == 0)
            return;

        // Optional DWG filter for fast single-layer loads
        HashSet<long>? targetDwgIds = ResolveTargetDwgIds(targetDwgNames);
        if (targetDwgIds != null && targetDwgIds.Count == 0)
            return;

        // 3. Load PnPDataLinks (DwgSubIndex = 0)
        var rowIdToEntry = new Dictionary<long, EntityEntry>();
        var classesPresent = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool anyMissingClassName = false;

        LoadDataLinks(api, db, dataLinksTable, targetDwgIds, rowIdToEntry, classesPresent, ref anyMissingClassName);
        if (rowIdToEntry.Count == 0)
            return;

        // 4. Backfill missing RowClassName from PnPBase only when needed
        if (anyMissingClassName && existingTables.TryGetValue("PnPBase", out string? pnpBaseTable))
        {
            BackfillClassNamesFromPnPBase(api, db, pnpBaseTable, rowIdToEntry, classesPresent);
        }

        // 5. Load PnPTables inheritance graph (TableName -> BaseTable)
        var baseTableMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var physicalTableMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (existingTables.TryGetValue("PnPTables", out string? pnpTablesName))
        {
            LoadTableHierarchy(api, db, pnpTablesName, baseTableMap, physicalTableMap);
        }

        // 6. Determine ordered tables (base -> derived) for all linked classes
        List<string> tablesToRead = ResolveTablesToRead(classesPresent, existingTables, baseTableMap, physicalTableMap);
        foreach (string tableName in tablesToRead)
        {
            LoadComponentTableProperties(api, db, tableName, rowIdToEntry);
        }

        // 7. Load P3dLineGroupPartRelationship -> P3dLineGroup
        if (existingTables.TryGetValue("P3dLineGroupPartRelationship", out string? relTable) &&
            existingTables.TryGetValue("P3dLineGroup", out string? lgTable))
        {
            LoadLineGroups(api, db, relTable, lgTable, rowIdToEntry);
        }
    }

    private void LoadDrawings(Sqlite3Api api, nint db, string drawingsTable)
    {
        string sql = $"SELECT * FROM {QuoteIdent(drawingsTable)}";
        int idxId = -1, idxName = -1, idxTitle = -1, idxPath = -1, idxRel = -1, idxType = -1;
        bool colsResolved = false;

        ExecuteSelect(api, db, sql, stmt =>
        {
            if (!colsResolved)
            {
                int colCount = api.ColumnCount(stmt);
                for (int i = 0; i < colCount; i++)
                {
                    string col = ReadColumnName(api, stmt, i);
                    if (col.Equals("PnPID", StringComparison.OrdinalIgnoreCase)) idxId = i;
                    else if (col.Equals("Dwg Name", StringComparison.OrdinalIgnoreCase) ||
                             col.Equals("DwgName", StringComparison.OrdinalIgnoreCase)) idxName = i;
                    else if (col.Equals("Title", StringComparison.OrdinalIgnoreCase)) idxTitle = i;
                    else if (col.Equals("Path", StringComparison.OrdinalIgnoreCase)) idxPath = i;
                    else if (col.Equals("PnPRelativePath", StringComparison.OrdinalIgnoreCase)) idxRel = i;
                    else if (col.Equals("PnPType", StringComparison.OrdinalIgnoreCase)) idxType = i;
                }
                colsResolved = true;
            }

            if (idxId < 0)
                return;

            if (idxType >= 0)
            {
                string? pnpType = ReadColumnText(api, stmt, idxType);
                if (!string.IsNullOrWhiteSpace(pnpType) &&
                    !pnpType.Equals("DWG", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }

            long dwgId = api.ColumnInt64(stmt, idxId);
            if (dwgId <= 0)
                return;

            string? rawName = idxName >= 0 ? ReadColumnText(api, stmt, idxName) : null;
            string? rawTitle = idxTitle >= 0 ? ReadColumnText(api, stmt, idxTitle) : null;
            string? rawPath = idxPath >= 0 ? ReadColumnText(api, stmt, idxPath) : null;
            string? rawRel = idxRel >= 0 ? ReadColumnText(api, stmt, idxRel) : null;

            string fileName = !string.IsNullOrWhiteSpace(rawName)
                ? ExtractLastSegment(NormalizePathSlashes(rawName))
                : (!string.IsNullOrWhiteSpace(rawPath)
                    ? ExtractLastSegment(NormalizePathSlashes(rawPath))
                    : (!string.IsNullOrWhiteSpace(rawRel) ? ExtractLastSegment(NormalizePathSlashes(rawRel)) : string.Empty));

            if (string.IsNullOrWhiteSpace(fileName))
                return;

            string stem = StripDwgExtension(fileName);
            string normalizedRel = !string.IsNullOrWhiteSpace(rawRel)
                ? NormalizePathSlashes(rawRel)
                : (!string.IsNullOrWhiteSpace(rawPath) ? NormalizePathSlashes(rawPath) : fileName);

            var entry = new DrawingEntry
            {
                DwgId = dwgId,
                FileName = fileName,
                Stem = stem,
                Title = rawTitle?.Trim() ?? string.Empty,
                NormalizedRelPath = normalizedRel
            };

            _drawings.Add(entry);
            AddDrawingIndex(_drawingsByFileName, entry.FileName, entry);
            if (!string.IsNullOrWhiteSpace(entry.Stem))
                AddDrawingIndex(_drawingsByStem, entry.Stem, entry);
            if (!string.IsNullOrWhiteSpace(entry.Title))
                AddDrawingIndex(_drawingsByTitle, entry.Title, entry);
        });
    }

    private HashSet<long>? ResolveTargetDwgIds(IEnumerable<string>? targetDwgNames)
    {
        if (targetDwgNames == null)
            return null;

        var requested = new List<string>();
        foreach (string raw in targetDwgNames)
        {
            if (!string.IsNullOrWhiteSpace(raw))
                requested.Add(raw.Trim());
        }

        if (requested.Count == 0)
            return null;

        var ids = new HashSet<long>();
        foreach (string q in requested)
        {
            List<DrawingEntry>? matches = ResolveCandidateDrawings(q);
            if (matches == null) continue;
            foreach (DrawingEntry d in matches)
                ids.Add(d.DwgId);
        }

        return ids;
    }

    private void LoadDataLinks(
        Sqlite3Api api,
        nint db,
        string dataLinksTable,
        HashSet<long>? targetDwgIds,
        Dictionary<long, EntityEntry> rowIdToEntry,
        HashSet<string> classesPresent,
        ref bool anyMissingClassName)
    {
        string sql = $"SELECT * FROM {QuoteIdent(dataLinksTable)}";
        int idxRowId = -1, idxDwgId = -1, idxHLow = -1, idxHHigh = -1, idxHandle = -1, idxSub = -1, idxClass = -1;
        bool colsResolved = false;
        bool missingClassLocal = false;

        ExecuteSelect(api, db, sql, stmt =>
        {
            if (!colsResolved)
            {
                int colCount = api.ColumnCount(stmt);
                for (int i = 0; i < colCount; i++)
                {
                    string col = ReadColumnName(api, stmt, i);
                    if (col.Equals("RowId", StringComparison.OrdinalIgnoreCase)) idxRowId = i;
                    else if (col.Equals("DwgId", StringComparison.OrdinalIgnoreCase)) idxDwgId = i;
                    else if (col.Equals("DwgHandleLow", StringComparison.OrdinalIgnoreCase)) idxHLow = i;
                    else if (col.Equals("DwgHandleHigh", StringComparison.OrdinalIgnoreCase)) idxHHigh = i;
                    else if (col.Equals("DwgHandle", StringComparison.OrdinalIgnoreCase)) idxHandle = i;
                    else if (col.Equals("DwgSubIndex", StringComparison.OrdinalIgnoreCase)) idxSub = i;
                    else if (col.Equals("RowClassName", StringComparison.OrdinalIgnoreCase)) idxClass = i;
                }
                colsResolved = true;
            }

            if (idxRowId < 0 || idxDwgId < 0)
                return;

            long dwgId = api.ColumnInt64(stmt, idxDwgId);
            if (targetDwgIds != null && !targetDwgIds.Contains(dwgId))
                return;

            if (idxSub >= 0 && api.ColumnType(stmt, idxSub) != SqliteTypeNull)
            {
                long subIdx = api.ColumnInt64(stmt, idxSub);
                if (subIdx != 0)
                    return;
            }

            ulong handle = 0;
            if (idxHLow >= 0)
            {
                uint lo = unchecked((uint)api.ColumnInt64(stmt, idxHLow));
                uint hi = idxHHigh >= 0 && api.ColumnType(stmt, idxHHigh) != SqliteTypeNull
                    ? unchecked((uint)api.ColumnInt64(stmt, idxHHigh))
                    : 0u;
                handle = (((ulong)hi) << 32) | lo;
            }
            else if (idxHandle >= 0)
            {
                handle = ParseFlexibleHandle(api, stmt, idxHandle);
            }

            if (handle == 0)
                return;

            long rowId = api.ColumnInt64(stmt, idxRowId);
            if (rowId <= 0)
                return;

            string className = idxClass >= 0 ? (ReadColumnText(api, stmt, idxClass) ?? string.Empty) : string.Empty;
            if (string.IsNullOrWhiteSpace(className))
                missingClassLocal = true;
            else
                classesPresent.Add(className);

            var entry = new EntityEntry
            {
                RowId = rowId,
                DwgId = dwgId,
                Handle = handle,
                ClassName = className
            };

            _entitiesByKey[(dwgId, handle)] = entry;
            rowIdToEntry[rowId] = entry;
        });

        anyMissingClassName = missingClassLocal;
    }

    private static void BackfillClassNamesFromPnPBase(
        Sqlite3Api api,
        nint db,
        string pnpBaseTable,
        Dictionary<long, EntityEntry> rowIdToEntry,
        HashSet<string> classesPresent)
    {
        string sql = $"SELECT PnPID, PnPClassName FROM {QuoteIdent(pnpBaseTable)}";
        ExecuteSelect(api, db, sql, stmt =>
        {
            long id = api.ColumnInt64(stmt, 0);
            if (!rowIdToEntry.TryGetValue(id, out EntityEntry? entry))
                return;

            if (string.IsNullOrWhiteSpace(entry.ClassName))
            {
                string? cls = ReadColumnText(api, stmt, 1);
                if (!string.IsNullOrWhiteSpace(cls))
                {
                    entry.ClassName = cls;
                    classesPresent.Add(cls);
                }
            }
        });
    }

    private static void LoadTableHierarchy(
        Sqlite3Api api,
        nint db,
        string pnpTablesName,
        Dictionary<string, string> baseTableMap,
        Dictionary<string, string> physicalTableMap)
    {
        string sql = $"SELECT * FROM {QuoteIdent(pnpTablesName)}";
        int idxTable = -1, idxBase = -1, idxPhys = -1;
        bool colsResolved = false;

        ExecuteSelect(api, db, sql, stmt =>
        {
            if (!colsResolved)
            {
                int colCount = api.ColumnCount(stmt);
                for (int i = 0; i < colCount; i++)
                {
                    string col = ReadColumnName(api, stmt, i);
                    if (col.Equals("TableName", StringComparison.OrdinalIgnoreCase)) idxTable = i;
                    else if (col.Equals("BaseTable", StringComparison.OrdinalIgnoreCase)) idxBase = i;
                    else if (col.Equals("PhysicalName", StringComparison.OrdinalIgnoreCase)) idxPhys = i;
                }
                colsResolved = true;
            }

            if (idxTable < 0)
                return;

            string? tableName = ReadColumnText(api, stmt, idxTable);
            if (string.IsNullOrWhiteSpace(tableName))
                return;

            if (idxBase >= 0)
            {
                string? baseName = ReadColumnText(api, stmt, idxBase);
                if (!string.IsNullOrWhiteSpace(baseName))
                    baseTableMap[tableName] = baseName;
            }

            if (idxPhys >= 0)
            {
                string? physName = ReadColumnText(api, stmt, idxPhys);
                if (!string.IsNullOrWhiteSpace(physName))
                    physicalTableMap[tableName] = physName;
            }
        });
    }

    private static List<string> ResolveTablesToRead(
        HashSet<string> classesPresent,
        Dictionary<string, string> existingTables,
        Dictionary<string, string> baseTableMap,
        Dictionary<string, string> physicalTableMap)
    {
        var depthByPhysical = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        void RecordTableWithDepth(string logicalName, int depth)
        {
            string physicalLookup = physicalTableMap.TryGetValue(logicalName, out string? mapped) && !string.IsNullOrWhiteSpace(mapped)
                ? mapped
                : logicalName;

            if (!existingTables.TryGetValue(physicalLookup, out string? actualSqlTable))
                return;

            if (actualSqlTable.Equals("PnPBase", StringComparison.OrdinalIgnoreCase) ||
                actualSqlTable.Equals("PnPDataLinks", StringComparison.OrdinalIgnoreCase) ||
                actualSqlTable.Equals("PnPDrawings", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (!depthByPhysical.TryGetValue(actualSqlTable, out int existingDepth) || depth > existingDepth)
                depthByPhysical[actualSqlTable] = depth;
        }

        if (baseTableMap.Count > 0)
        {
            foreach (string cls in classesPresent)
            {
                var chain = new List<string>();
                var guard = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                string? cursor = cls;
                while (!string.IsNullOrWhiteSpace(cursor) &&
                       !cursor.Equals("PnPBase", StringComparison.OrdinalIgnoreCase) &&
                       guard.Add(cursor))
                {
                    chain.Add(cursor);
                    baseTableMap.TryGetValue(cursor, out cursor);
                }

                // chain[last] is shallowest base (e.g. EngineeringItems -> depth 0); chain[0] is most derived
                for (int i = chain.Count - 1, depth = 0; i >= 0; i--, depth++)
                {
                    RecordTableWithDepth(chain[i], depth);
                }
            }
        }
        else
        {
            // Minimal SQLite fixture without PnPTables: read known base tables first, then concrete class tables
            for (int i = 0; i < FallbackKnownTables.Length; i++)
                RecordTableWithDepth(FallbackKnownTables[i], i);

            foreach (string cls in classesPresent)
                RecordTableWithDepth(cls, FallbackKnownTables.Length + 1);
        }

        return depthByPhysical
            .OrderBy(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv => kv.Key)
            .ToList();
    }

    private static void LoadComponentTableProperties(
        Sqlite3Api api,
        nint db,
        string tableName,
        Dictionary<long, EntityEntry> rowIdToEntry)
    {
        string sql = $"SELECT * FROM {QuoteIdent(tableName)}";
        int pnpIdCol = -1;
        string[]? colNames = null;
        bool[]? colIncluded = null;

        ExecuteSelect(api, db, sql, stmt =>
        {
            if (colNames == null)
            {
                int colCount = api.ColumnCount(stmt);
                colNames = new string[colCount];
                colIncluded = new bool[colCount];
                for (int i = 0; i < colCount; i++)
                {
                    string name = ReadColumnName(api, stmt, i);
                    colNames[i] = name;
                    if (name.Equals("PnPID", StringComparison.OrdinalIgnoreCase))
                    {
                        pnpIdCol = i;
                        colIncluded[i] = false;
                    }
                    else
                    {
                        colIncluded[i] = !string.IsNullOrWhiteSpace(name) && !IgnoredColumnNames.Contains(name);
                    }
                }
            }

            if (pnpIdCol < 0)
                return;

            long pnpId = api.ColumnInt64(stmt, pnpIdCol);
            if (!rowIdToEntry.TryGetValue(pnpId, out EntityEntry? entry))
                return;

            for (int i = 0; i < colNames.Length; i++)
            {
                if (!colIncluded![i])
                    continue;

                string? val = ReadScalarColumnAsString(api, stmt, i);
                if (!string.IsNullOrWhiteSpace(val))
                {
                    entry.Properties[colNames[i]] = val;
                }
            }
        });
    }

    private void LoadLineGroups(
        Sqlite3Api api,
        nint db,
        string relTable,
        string lgTable,
        Dictionary<long, EntityEntry> rowIdToEntry)
    {
        var neededLineGroups = new HashSet<long>();
        string relSql = $"SELECT * FROM {QuoteIdent(relTable)}";
        int idxPart = -1, idxLg = -1;
        bool relColsResolved = false;

        ExecuteSelect(api, db, relSql, stmt =>
        {
            if (!relColsResolved)
            {
                int colCount = api.ColumnCount(stmt);
                for (int i = 0; i < colCount; i++)
                {
                    string col = ReadColumnName(api, stmt, i);
                    if (col.Equals("Part", StringComparison.OrdinalIgnoreCase)) idxPart = i;
                    else if (col.Equals("LineGroup", StringComparison.OrdinalIgnoreCase)) idxLg = i;
                }
                relColsResolved = true;
            }

            if (idxPart < 0 || idxLg < 0)
                return;

            long partId = api.ColumnInt64(stmt, idxPart);
            if (!rowIdToEntry.TryGetValue(partId, out EntityEntry? entry))
                return;

            long lgId = api.ColumnInt64(stmt, idxLg);
            if (lgId > 0 && entry.LineGroupId == 0)
            {
                entry.LineGroupId = lgId;
                neededLineGroups.Add(lgId);
            }
        });

        if (neededLineGroups.Count == 0)
            return;

        string lgSql = $"SELECT * FROM {QuoteIdent(lgTable)}";
        int pnpIdCol = -1;
        string[]? colNames = null;
        bool[]? colIncluded = null;

        ExecuteSelect(api, db, lgSql, stmt =>
        {
            if (colNames == null)
            {
                int colCount = api.ColumnCount(stmt);
                colNames = new string[colCount];
                colIncluded = new bool[colCount];
                for (int i = 0; i < colCount; i++)
                {
                    string name = ReadColumnName(api, stmt, i);
                    colNames[i] = name;
                    if (name.Equals("PnPID", StringComparison.OrdinalIgnoreCase))
                    {
                        pnpIdCol = i;
                        colIncluded[i] = false;
                    }
                    else
                    {
                        colIncluded[i] = !string.IsNullOrWhiteSpace(name) && !IgnoredColumnNames.Contains(name);
                    }
                }
            }

            if (pnpIdCol < 0)
                return;

            long lgId = api.ColumnInt64(stmt, pnpIdCol);
            if (!neededLineGroups.Contains(lgId))
                return;

            var props = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < colNames.Length; i++)
            {
                if (!colIncluded![i])
                    continue;

                string? val = ReadScalarColumnAsString(api, stmt, i);
                if (!string.IsNullOrWhiteSpace(val))
                    props[colNames[i]] = val;
            }

            if (props.Count > 0)
                _lineGroupProps[lgId] = props;
        });
    }

    // -------------------------------------------------------------------------
    // Native SQLite3 Read-Only Helpers
    // -------------------------------------------------------------------------

    private static nint OpenReadOnlyConnection(Sqlite3Api api, string fullPath)
    {
        byte[] pathBytes = ToNullTerminatedUtf8(fullPath);
        int rc = api.OpenV2(pathBytes, out nint db, SqliteOpenReadOnly, nint.Zero);
        if (rc == SqliteOk && db != nint.Zero)
        {
            if (CanRunProbeSelect(api, db))
                return db;

            _ = api.CloseV2(db);
            db = nint.Zero;
        }
        else if (db != nint.Zero)
        {
            _ = api.CloseV2(db);
            db = nint.Zero;
        }

        // Fallback for ReadOnly WAL-mode shadow copies: immutable=1 prevents SQLite from attempting -shm creation
        string uriPath = BuildReadOnlyImmutableUri(fullPath);
        byte[] uriBytes = ToNullTerminatedUtf8(uriPath);
        rc = api.OpenV2(uriBytes, out db, SqliteOpenReadOnly | SqliteOpenUri, nint.Zero);
        if (rc != SqliteOk || db == nint.Zero)
        {
            string err = db != nint.Zero ? ReadErrMsg(api, db) : $"SQLite error code {rc}";
            if (db != nint.Zero)
                _ = api.CloseV2(db);
            throw new IOException($"Failed to open shadow Piping.dcf read-only: {err}");
        }

        return db;
    }

    private static bool CanRunProbeSelect(Sqlite3Api api, nint db)
    {
        byte[] sqlBytes = ToNullTerminatedUtf8("SELECT 1 FROM sqlite_master LIMIT 1");
        int rc = api.PrepareV2(db, sqlBytes, sqlBytes.Length - 1, out nint stmt, out _);
        if (rc != SqliteOk || stmt == nint.Zero)
            return false;

        try
        {
            int stepRc = api.Step(stmt);
            return stepRc == SqliteRow || stepRc == SqliteDone;
        }
        finally
        {
            _ = api.FinalizeStmt(stmt);
        }
    }

    private static void ExecuteSelect(Sqlite3Api api, nint db, string sql, Action<nint> onRow)
    {
        byte[] sqlBytes = ToNullTerminatedUtf8(sql);
        int rc = api.PrepareV2(db, sqlBytes, sqlBytes.Length - 1, out nint stmt, out _);
        if (rc != SqliteOk || stmt == nint.Zero)
            return;

        try
        {
            while (true)
            {
                int stepRc = api.Step(stmt);
                if (stepRc == SqliteRow)
                {
                    onRow(stmt);
                }
                else
                {
                    break;
                }
            }
        }
        finally
        {
            _ = api.FinalizeStmt(stmt);
        }
    }

    private static string ReadColumnName(Sqlite3Api api, nint stmt, int col)
    {
        nint ptr = api.ColumnName(stmt, col);
        return ptr == nint.Zero ? string.Empty : (Marshal.PtrToStringUTF8(ptr) ?? string.Empty);
    }

    private static string? ReadColumnText(Sqlite3Api api, nint stmt, int col)
    {
        if (api.ColumnType(stmt, col) == SqliteTypeNull)
            return null;
        nint ptr = api.ColumnText(stmt, col);
        return ptr == nint.Zero ? null : Marshal.PtrToStringUTF8(ptr)?.Trim();
    }

    private static string? ReadScalarColumnAsString(Sqlite3Api api, nint stmt, int col)
    {
        int colType = api.ColumnType(stmt, col);
        switch (colType)
        {
            case SqliteTypeNull:
            case SqliteTypeBlob:
                return null;

            case SqliteTypeText:
                return ReadColumnText(api, stmt, col);

            case SqliteTypeInteger:
                return api.ColumnInt64(stmt, col).ToString(CultureInfo.InvariantCulture);

            case SqliteTypeFloat:
                double d = api.ColumnDouble(stmt, col);
                if (!double.IsFinite(d))
                    return null;
                return d.ToString("0.######", CultureInfo.InvariantCulture);

            default:
                return null;
        }
    }

    private static ulong ParseFlexibleHandle(Sqlite3Api api, nint stmt, int col)
    {
        int colType = api.ColumnType(stmt, col);
        if (colType == SqliteTypeInteger)
            return unchecked((ulong)api.ColumnInt64(stmt, col));

        if (colType == SqliteTypeText)
        {
            string? text = ReadColumnText(api, stmt, col);
            if (string.IsNullOrWhiteSpace(text))
                return 0;
            if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                text = text[2..];
            if (ulong.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong hexVal))
                return hexVal;
            if (ulong.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong decVal))
                return decVal;
        }

        return 0;
    }

    private static string ReadErrMsg(Sqlite3Api api, nint db)
    {
        nint ptr = api.ErrMsg(db);
        return ptr == nint.Zero ? "Unknown SQLite error" : (Marshal.PtrToStringUTF8(ptr) ?? "Unknown SQLite error");
    }

    private static byte[] ToNullTerminatedUtf8(string value)
    {
        int byteCount = Encoding.UTF8.GetByteCount(value);
        byte[] buf = new byte[byteCount + 1];
        Encoding.UTF8.GetBytes(value, 0, value.Length, buf, 0);
        buf[byteCount] = 0;
        return buf;
    }

    private static string BuildReadOnlyImmutableUri(string fullPath)
    {
        string normalized = fullPath.Replace('\\', '/');
        var sb = new StringBuilder(normalized.Length + 32);
        sb.Append("file:///");
        for (int i = 0; i < normalized.Length; i++)
        {
            char c = normalized[i];
            if (c == '%') sb.Append("%25");
            else if (c == '?') sb.Append("%3F");
            else if (c == '#') sb.Append("%23");
            else sb.Append(c);
        }
        sb.Append("?mode=ro&immutable=1");
        return sb.ToString();
    }

    private static string QuoteIdent(string ident) => "\"" + ident.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    private static void AddDrawingIndex(
        Dictionary<string, List<DrawingEntry>> dict,
        string key,
        DrawingEntry entry)
    {
        if (!dict.TryGetValue(key, out List<DrawingEntry>? list))
        {
            list = new List<DrawingEntry>(1);
            dict[key] = list;
        }
        list.Add(entry);
    }

    private static string NormalizePathSlashes(string path) =>
        path.Trim().Replace('\\', '/').TrimEnd('/');

    private static string ExtractLastSegment(string normalizedPath)
    {
        int slash = normalizedPath.LastIndexOf('/');
        return slash >= 0 && slash + 1 < normalizedPath.Length
            ? normalizedPath[(slash + 1)..]
            : normalizedPath;
    }

    private static string StripDwgExtension(string fileName)
    {
        return fileName.EndsWith(".dwg", StringComparison.OrdinalIgnoreCase)
            ? fileName[..^4]
            : fileName;
    }

    // -------------------------------------------------------------------------
    // Dynamic NativeLibrary Loader for AutoCAD's Bundled e_sqlite3.dll
    // -------------------------------------------------------------------------

    private sealed class Sqlite3Api
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int OpenV2Delegate(byte[] filenameUtf8, out nint ppDb, int flags, nint zVfs);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int CloseV2Delegate(nint db);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int PrepareV2Delegate(nint db, byte[] zSqlUtf8, int nByte, out nint ppStmt, out nint pzTail);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int StepDelegate(nint stmt);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int FinalizeDelegate(nint stmt);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int ColumnCountDelegate(nint stmt);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate nint ColumnNameDelegate(nint stmt, int iCol);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int ColumnTypeDelegate(nint stmt, int iCol);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate nint ColumnTextDelegate(nint stmt, int iCol);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate long ColumnInt64Delegate(nint stmt, int iCol);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate double ColumnDoubleDelegate(nint stmt, int iCol);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate nint ErrMsgDelegate(nint db);

        private static readonly object InitLock = new();
        private static Sqlite3Api? _cached;

        internal readonly OpenV2Delegate OpenV2;
        internal readonly CloseV2Delegate CloseV2;
        internal readonly PrepareV2Delegate PrepareV2;
        internal readonly StepDelegate Step;
        internal readonly FinalizeDelegate FinalizeStmt;
        internal readonly ColumnCountDelegate ColumnCount;
        internal readonly ColumnNameDelegate ColumnName;
        internal readonly ColumnTypeDelegate ColumnType;
        internal readonly ColumnTextDelegate ColumnText;
        internal readonly ColumnInt64Delegate ColumnInt64;
        internal readonly ColumnDoubleDelegate ColumnDouble;
        internal readonly ErrMsgDelegate ErrMsg;

        private Sqlite3Api(nint libHandle)
        {
            OpenV2 = GetExport<OpenV2Delegate>(libHandle, "sqlite3_open_v2");
            CloseV2 = GetExport<CloseV2Delegate>(libHandle, "sqlite3_close_v2");
            PrepareV2 = GetExport<PrepareV2Delegate>(libHandle, "sqlite3_prepare_v2");
            Step = GetExport<StepDelegate>(libHandle, "sqlite3_step");
            FinalizeStmt = GetExport<FinalizeDelegate>(libHandle, "sqlite3_finalize");
            ColumnCount = GetExport<ColumnCountDelegate>(libHandle, "sqlite3_column_count");
            ColumnName = GetExport<ColumnNameDelegate>(libHandle, "sqlite3_column_name");
            ColumnType = GetExport<ColumnTypeDelegate>(libHandle, "sqlite3_column_type");
            ColumnText = GetExport<ColumnTextDelegate>(libHandle, "sqlite3_column_text");
            ColumnInt64 = GetExport<ColumnInt64Delegate>(libHandle, "sqlite3_column_int64");
            ColumnDouble = GetExport<ColumnDoubleDelegate>(libHandle, "sqlite3_column_double");
            ErrMsg = GetExport<ErrMsgDelegate>(libHandle, "sqlite3_errmsg");
        }

        internal static Sqlite3Api GetRequired()
        {
            Sqlite3Api? current = Volatile.Read(ref _cached);
            if (current != null)
                return current;

            lock (InitLock)
            {
                if (_cached != null)
                    return _cached;

                nint handle = LoadNativeSqliteHandle();
                if (handle == nint.Zero)
                    throw new DllNotFoundException("Could not load AutoCAD's bundled e_sqlite3.dll.");

                _cached = new Sqlite3Api(handle);
                return _cached;
            }
        }

        private static T GetExport<T>(nint handle, string symbol) where T : Delegate
        {
            nint ptr = NativeLibrary.GetExport(handle, symbol);
            return Marshal.GetDelegateForFunctionPointer<T>(ptr);
        }

        private static nint LoadNativeSqliteHandle()
        {
            // 1. Default process/application directory (instant hit inside acad.exe and accoreconsole.exe)
            if (NativeLibrary.TryLoad("e_sqlite3.dll", out nint handle))
                return handle;

            var candidates = new List<string>();

            if (!string.IsNullOrWhiteSpace(AppContext.BaseDirectory))
                candidates.Add(Path.Combine(AppContext.BaseDirectory, "e_sqlite3.dll"));

            string? asmDir = Path.GetDirectoryName(typeof(ShadowPipingDcfReader).Assembly.Location);
            if (!string.IsNullOrWhiteSpace(asmDir))
                candidates.Add(Path.Combine(asmDir, "e_sqlite3.dll"));

            try
            {
                foreach (var install in AcCoreConsoleLocator.FindAll())
                {
                    string? acadDir = Path.GetDirectoryName(install.AcCoreConsolePath);
                    if (!string.IsNullOrWhiteSpace(acadDir))
                        candidates.Add(Path.Combine(acadDir, "e_sqlite3.dll"));
                }
            }
            catch
            {
                // Ignore discovery errors
            }

            candidates.Add(@"C:\Program Files\Autodesk\AutoCAD 2027\e_sqlite3.dll");
            candidates.Add(@"C:\Program Files\Autodesk\AutoCAD 2026\e_sqlite3.dll");

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string path in candidates)
            {
                if (string.IsNullOrWhiteSpace(path) || !seen.Add(path))
                    continue;
                try
                {
                    if (File.Exists(path) && NativeLibrary.TryLoad(path, out handle))
                        return handle;
                }
                catch
                {
                    // Try next candidate
                }
            }

            return nint.Zero;
        }
    }
}
