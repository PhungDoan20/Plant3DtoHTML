using System.Collections.Specialized;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.ProcessPower.DataLinks;
using Autodesk.ProcessPower.DataObjects;
using Autodesk.ProcessPower.P3dProjectParts;
using Autodesk.ProcessPower.PlantInstance;
using Autodesk.ProcessPower.PnP3dObjects;
using Autodesk.ProcessPower.PnP3dStructureObjects;
using Autodesk.ProcessPower.ProjectManager;
using Plant3DtoHTML.Core.Models;

namespace Plant3DtoHTML.Plugin.Extraction;

/// <summary>
/// 3-tier resilient Plant 3D property & engineering metadata extractor:
/// Tier 1: Active Plant 3D Project DataLinksManager (GetAllProperties + P3dLineGroup relationship for Service/Line properties + Custom Project Properties)
/// Tier 2: Direct entity-level Plant 3D properties (Part.PartSizeProperties, StructureMember, StructurePlate, StructureFooting, Equipment)
/// Tier 3: Generic AutoCAD & 3rd-party ProxyEntity (Advance Steel, Revit, Inventor) properties
/// </summary>
public sealed class PlantMetadataExtractor
{
    private readonly DataLinksManager? _dlm;
    private readonly ShadowPipingDcfReader? _shadowDcfReader;
    private readonly string? _overrideDrawingFileName;
    private readonly Dictionary<IntPtr, bool> _enlistedDbs = new();
    private readonly Dictionary<int, Dictionary<string, string>> _lineGroupPropsCache = new();

    private static readonly HashSet<string> IgnoredPropertyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "PnPID", "PnPGuid", "PnPStatus", "PnPRevision", "PnPTimestamp", "RowId", "ExecutionMode"
    };

    public PlantMetadataExtractor(
        ShadowPipingDcfReader? shadowDcfReader = null,
        string? overrideDrawingFileName = null)
    {
        _dlm = TryGetActivePipingDataLinksManager();
        _shadowDcfReader = shadowDcfReader;
        _overrideDrawingFileName = string.IsNullOrWhiteSpace(overrideDrawingFileName)
            ? null
            : overrideDrawingFileName.Trim();
    }

    public static DataLinksManager? TryGetActivePipingDataLinksManager()
    {
        try
        {
            PlantProject? currentProj = PlantApplication.CurrentProject;
            if (currentProj == null) return null;

            ProjectPartCollection? parts = currentProj.ProjectParts;
            if (parts != null && parts.Contains("Piping"))
            {
                Project pipingPart = parts["Piping"];
                if (pipingPart?.DataLinksManager != null)
                {
                    return pipingPart.DataLinksManager;
                }
            }
        }
        catch
        {
            // Drawing opened outside an active Plant 3D project
        }
        return null;
    }

    /// <summary>
    /// Strictly read-only check verifying whether Plant 3D has already enlisted this database
    /// in the active project DataLinksManager. Never mutates DataLinks state.
    /// </summary>
    public bool IsDatabaseAlreadyEnlisted(Database? db)
    {
        if (_dlm == null || db == null) return false;
        IntPtr ptr = db.UnmanagedObject;
        if (ptr == IntPtr.Zero) return false;

        if (_enlistedDbs.TryGetValue(ptr, out bool cached))
            return cached;

        bool alreadyEnlisted = false;
        try
        {
            alreadyEnlisted = _dlm.GetDrawingId(db) > 0;
        }
        catch
        {
            alreadyEnlisted = false;
        }

        _enlistedDbs[ptr] = alreadyEnlisted;
        return alreadyEnlisted;
    }

    public ComponentRecord ExtractComponentRecord(
        int compId,
        Entity ent,
        string sourceModelName,
        string resolvedLayer,
        uint resolvedColorRgb,
        string? sourceDrawingPathHint = null)
    {
        var rec = new ComponentRecord
        {
            CompId = compId,
            SourceModel = sourceModelName,
            Layer = resolvedLayer,
            ColorRgb = resolvedColorRgb,
            Category = ClassifyCategory(ent),
            PartType = ClassifyInitialPartType(ent)
        };

        // Tier 1: Query active Plant 3D DataLinksManager only for databases Plant 3D already enlisted.
        // In headless accoreconsole.exe (_dlm == null) or unenlisted XREFs, fall back cleanly to
        // read-only shadow Piping.dcf before Tier 2 + Tier 3 with zero DataLinks mutation.
        bool populatedTier1 = false;
        if (_dlm != null && !ent.ObjectId.IsNull && IsDatabaseAlreadyEnlisted(ent.Database))
        {
            populatedTier1 = TryPopulateFromDataLinks(_dlm, ent.ObjectId, rec);
        }

        if (!populatedTier1 && _shadowDcfReader != null)
        {
            TryPopulateFromShadowDcf(ent, sourceModelName, sourceDrawingPathHint, rec);
        }

        // Tier 2: Direct Plant 3D entity properties (fills any missing fields or standalone XREF drawings)
        TryPopulateFromPlantEntity(ent, rec);

        // Tier 3: Generic AutoCAD / ProxyEntity (Advance Steel, Revit, Inventor) fallback
        PopulateGenericAndProxyProperties(ent, rec);

        // Normalize primary filter fields from gathered properties
        FinalizePrimaryFilterFields(rec);

        return rec;
    }

    private void TryPopulateFromShadowDcf(
        Entity ent,
        string sourceModelName,
        string? sourceDrawingPathHint,
        ComponentRecord rec)
    {
        if (_shadowDcfReader == null)
            return;

        try
        {
            ulong handleVal = unchecked((ulong)ent.Handle.Value);
            if (handleVal == 0)
                return;

            if (!string.IsNullOrWhiteSpace(sourceDrawingPathHint) &&
                _shadowDcfReader.TryPopulateProperties(sourceDrawingPathHint, handleVal, rec))
            {
                return;
            }

            string? dbFile = ent.Database?.Filename;
            if (!string.IsNullOrWhiteSpace(dbFile) &&
                !string.Equals(dbFile, sourceDrawingPathHint, StringComparison.OrdinalIgnoreCase) &&
                _shadowDcfReader.TryPopulateProperties(dbFile, handleVal, rec))
            {
                return;
            }

            if (!string.IsNullOrWhiteSpace(sourceModelName) &&
                _shadowDcfReader.TryPopulateProperties(sourceModelName, handleVal, rec))
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(sourceDrawingPathHint) &&
                !string.IsNullOrWhiteSpace(_overrideDrawingFileName))
            {
                _shadowDcfReader.TryPopulateProperties(_overrideDrawingFileName, handleVal, rec);
            }
        }
        catch
        {
            // Ignore shadow DCF lookup failures and proceed to Tier 2 + Tier 3
        }
    }

    private bool TryPopulateFromDataLinks(DataLinksManager dlm, ObjectId objId, ComponentRecord rec)
    {
        try
        {
            int rowId = dlm.FindAcPpRowId(objId);
            if (rowId <= 0) return false;

            string? className = null;
            try { className = dlm.GetObjectClassname(objId); } catch { /* ignore */ }
            if (!string.IsNullOrWhiteSpace(className))
            {
                rec.Properties["Plant3DClass"] = className!;
                if (rec.PartType is "Part" or "PipeInlineAsset" or "InlineAsset")
                    rec.PartType = FormatFriendlyClassName(className!);
            }

            // Read all properties of the component row (includes custom project properties!)
            List<KeyValuePair<string, string>>? allProps = dlm.GetAllProperties(rowId, true);
            if (allProps != null)
            {
                foreach (var kv in allProps)
                {
                    if (string.IsNullOrWhiteSpace(kv.Key) || string.IsNullOrWhiteSpace(kv.Value))
                        continue;
                    if (IgnoredPropertyNames.Contains(kv.Key))
                        continue;
                    rec.Properties[kv.Key] = kv.Value.Trim();
                }
            }

            // Also read parent P3dLineGroup properties (Service, LineNumberTag, InsulationType, Tracing, DesignPressure, Custom Line Group Props)
            TryMergeParentLineGroupProperties(dlm, rowId, rec);
            return true;
        }
        catch
        {
            // Ignore DataLinks lookup failures for non-Plant entities or external XREFs
            return false;
        }
    }

    private void TryMergeParentLineGroupProperties(DataLinksManager dlm, int partRowId, ComponentRecord rec)
    {
        try
        {
            PnPRowIdArray? lineGroupIds = dlm.GetRelatedRowIds("P3dLineGroupPartRelationship", "Part", partRowId, "LineGroup");
            if (lineGroupIds == null || lineGroupIds.Count == 0 || lineGroupIds.First == null) return;

            int lgRowId = lineGroupIds.First.Value;
            if (lgRowId <= 0) return;

            if (!_lineGroupPropsCache.TryGetValue(lgRowId, out var lgProps))
            {
                lgProps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var rawList = dlm.GetAllProperties(lgRowId, true);
                if (rawList != null)
                {
                    foreach (var kv in rawList)
                    {
                        if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value) &&
                            !IgnoredPropertyNames.Contains(kv.Key))
                        {
                            lgProps[kv.Key] = kv.Value.Trim();
                        }
                    }
                }
                _lineGroupPropsCache[lgRowId] = lgProps;
            }

            foreach (var kv in lgProps)
            {
                // Merge LineGroup properties if component doesn't already override them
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
        catch
        {
            // No line group relationship
        }
    }

    private static void TryPopulateFromPlantEntity(Entity ent, ComponentRecord rec)
    {
        try
        {
            if (ent is Part part)
            {
                PartSizeProperties? psp = part.PartSizeProperties;
                if (psp != null)
                {
                    if (!string.IsNullOrWhiteSpace(psp.Spec) && !rec.Properties.ContainsKey("Spec"))
                        rec.Properties["Spec"] = psp.Spec;

                    if (!string.IsNullOrWhiteSpace(psp.Type) && (rec.PartType == "Part" || rec.PartType == "PipeInlineAsset"))
                        rec.PartType = psp.Type;

                    StringCollection? propNames = psp.PropNames;
                    if (propNames != null)
                    {
                        foreach (string? pName in propNames)
                        {
                            if (string.IsNullOrWhiteSpace(pName) || rec.Properties.ContainsKey(pName))
                                continue;
                            try
                            {
                                object? val = psp.PropValue(pName);
                                string? sVal = val?.ToString()?.Trim();
                                if (!string.IsNullOrWhiteSpace(sVal))
                                    rec.Properties[pName] = sVal!;
                            }
                            catch { /* skip unreadable catalog property */ }
                        }
                    }
                }

                if (ent is Pipe pipe)
                {
                    rec.PartType = "Pipe";
                    if (pipe.OuterDiameter > 0)
                        rec.Properties["OuterDiameter"] = pipe.OuterDiameter.ToString("0.##");
                    if (pipe.InsulationDiameter > pipe.OuterDiameter)
                        rec.Properties["InsulationDiameter"] = pipe.InsulationDiameter.ToString("0.##");
                }
                else if (ent is InlineAsset ia && ia.InsulationDiameter > 0)
                {
                    if (!rec.Properties.ContainsKey("InsulationDiameter"))
                        rec.Properties["InsulationDiameter"] = ia.InsulationDiameter.ToString("0.##");
                }
                else if (ent is Connector conn && conn.InsulationDiameter > 0)
                {
                    if (!rec.Properties.ContainsKey("InsulationDiameter"))
                        rec.Properties["InsulationDiameter"] = conn.InsulationDiameter.ToString("0.##");
                }
            }
            else if (ent is StructureMember sm)
            {
                rec.Category = "Structure";
                rec.PartType = !string.IsNullOrWhiteSpace(sm.ShapeType) ? $"Steel {sm.ShapeType}" : "StructureMember";
                if (!string.IsNullOrWhiteSpace(sm.ShapeSize))
                {
                    rec.Size = sm.ShapeSize;
                    rec.Properties["ShapeSize"] = sm.ShapeSize;
                }
                if (!string.IsNullOrWhiteSpace(sm.ShapeType))
                    rec.Properties["ShapeType"] = sm.ShapeType;
                if (!string.IsNullOrWhiteSpace(sm.MaterialCode))
                {
                    rec.Spec = sm.MaterialCode;
                    rec.Properties["Material"] = sm.MaterialCode;
                }
            }
#if ACAD_2027
            else if (ent is StructureGrating sg)
            {
                rec.Category = "Structure";
                rec.PartType = "StructureGrating";
                if (sg.Thickness > 0)
                {
                    rec.Size = $"{sg.Thickness:0.#}";
                    rec.Properties["Thickness"] = sg.Thickness.ToString("0.##");
                }
                if (!string.IsNullOrWhiteSpace(sg.MaterialCode))
                {
                    rec.Spec = sg.MaterialCode;
                    rec.Properties["Material"] = sg.MaterialCode;
                }
                if (!string.IsNullOrWhiteSpace(sg.PatternName))
                    rec.Properties["PatternName"] = sg.PatternName;
            }
            else if (ent is StructurePlate sp)
            {
                rec.Category = "Structure";
                // AutoCAD 2027 subclasses (e.g. StructureStep) inherit from StructurePlate; preserve specific RXClass name
                string rxName = ent.GetRXClass()?.Name ?? ent.GetType().Name;
                if (rxName.Contains("StructureStep", StringComparison.OrdinalIgnoreCase))
                    rec.PartType = "StructureStep";
                else if (string.IsNullOrWhiteSpace(rec.PartType) || rec.PartType == "Part")
                    rec.PartType = "StructurePlate";
                rec.Size = $"{sp.Thickness:0.#}";
                rec.Properties["Thickness"] = sp.Thickness.ToString("0.##");
                if (!string.IsNullOrWhiteSpace(sp.MaterialCode))
                {
                    rec.Spec = sp.MaterialCode;
                    rec.Properties["Material"] = sp.MaterialCode;
                }
            }
            else if (ent is StructureFooting sf)
            {
                rec.Category = "Structure";
                rec.PartType = "StructureFooting";
                rec.Size = $"{sf.Length:0}x{sf.Width:0}x{sf.Depth:0}";
            }
#endif
            else if (ent is Structure st)
            {
                rec.Category = "Structure";
                ClassifyStructurePartTypeByRxName(ent, rec);
                if (!string.IsNullOrWhiteSpace(st.MaterialCode))
                {
                    rec.Spec = st.MaterialCode;
                    rec.Properties["Material"] = st.MaterialCode;
                }
            }
            else if (GeometryExtractor.IsPlantStructureEntity(ent))
            {
                rec.Category = "Structure";
                ClassifyStructurePartTypeByRxName(ent, rec);
            }
        }
        catch
        {
            // Safely ignore any property getter exceptions on corrupted CAD objects
        }
    }

    private static void PopulateGenericAndProxyProperties(Entity ent, ComponentRecord rec)
    {
        try
        {
            rec.Properties["Handle"] = ent.Handle.ToString();

            if (ent is ProxyEntity proxy)
            {
                string origClass = proxy.OriginalClassName ?? "ProxyEntity";
                string appDesc = proxy.ApplicationDescription ?? "";
                rec.Properties["OriginalClass"] = origClass;
                if (!string.IsNullOrWhiteSpace(appDesc))
                    rec.Properties["SourceApplication"] = appDesc;

                if (origClass.StartsWith("Ast", StringComparison.OrdinalIgnoreCase) ||
                    appDesc.Contains("Advance Steel", StringComparison.OrdinalIgnoreCase))
                {
                    rec.Category = "Structure";
                    rec.PartType = FormatFriendlyClassName(origClass);
                }
                else
                {
                    rec.PartType = FormatFriendlyClassName(origClass);
                }
            }
            else if (ent is BlockReference br)
            {
                try
                {
                    string blkName = br.Name ?? "Block";
                    if (!blkName.StartsWith("*"))
                    {
                        rec.Properties["BlockName"] = blkName;
                        if (rec.PartType == "BlockReference")
                            rec.PartType = blkName;
                    }
                }
                catch { /* ignore */ }
            }
        }
        catch
        {
            // ignore
        }
    }

    private static void FinalizePrimaryFilterFields(ComponentRecord rec)
    {
        rec.LineNumber = FirstNonEmpty(rec.Properties,
            "LineNumberTag", "LineGroupTag", "PipelineTag", "LineNumber", "Line") ??
            (rec.Category == "Piping" ? ExtractLineFromLayer(rec.Layer) : rec.Category);

        rec.Size = FirstNonEmpty(rec.Properties,
            "NominalDiameter", "Size", "ShapeSize", "Thickness") ?? rec.Size;

        rec.Spec = FirstNonEmpty(rec.Properties,
            "Spec", "PartFamilyLongDesc", "MaterialCode", "Material") ?? rec.Spec;

        rec.Service = FirstNonEmpty(rec.Properties,
            "Service", "FluidCode", "System", "ProcessService") ?? rec.Service;

        rec.Tag = FirstNonEmpty(rec.Properties,
            "Tag", "EquipmentTag", "ValveTag", "NozzleTag", "ItemCode") ?? rec.Tag;

        string? shortDesc = FirstNonEmpty(rec.Properties,
            "PartCategory", "ShortDescription", "PartSizeLongDesc");
        if (rec.PartType is "Part" or "PipeInlineAsset" or "InlineAsset" && !string.IsNullOrWhiteSpace(shortDesc))
        {
            rec.PartType = shortDesc!;
        }
    }

    private static string? FirstNonEmpty(Dictionary<string, string> dict, params string[] keys)
    {
        foreach (string k in keys)
        {
            if (dict.TryGetValue(k, out string? val) && !string.IsNullOrWhiteSpace(val) && val != "?")
                return val.Trim();
        }
        return null;
    }

    private static string ExtractLineFromLayer(string layerName)
    {
        if (string.IsNullOrWhiteSpace(layerName) || layerName == "0")
            return "Unassigned";
        int pipeBar = layerName.LastIndexOf('|');
        return pipeBar >= 0 && pipeBar + 1 < layerName.Length
            ? layerName.Substring(pipeBar + 1)
            : layerName;
    }

    private static string ClassifyCategory(Entity ent)
    {
        if (ent is Equipment) return "Equipment";
        if (ent is Support) return "Support";
        if (ent is Connector) return "Fastener";
        if (ent is Pipe or InlineAsset or Part) return "Piping";
        if (GeometryExtractor.IsPlantStructureEntity(ent)) return "Structure";
        return "Generic3D";
    }

    private static string ClassifyInitialPartType(Entity ent)
    {
        if (ent is Pipe) return "Pipe";
        if (ent is Equipment) return "Equipment";
        if (ent is Support) return "Pipe Support";
        if (ent is Connector) return "Connection / Fastener";
        string rxName = ent.GetRXClass()?.Name ?? ent.GetType().Name;
        return FormatFriendlyClassName(rxName);
    }

    private static void ClassifyStructurePartTypeByRxName(Entity ent, ComponentRecord rec)
    {
        string rxName = ent.GetRXClass()?.Name ?? ent.GetType().Name;
        if (rxName.Contains("StructureGrating", StringComparison.OrdinalIgnoreCase))
            rec.PartType = "StructureGrating";
        else if (rxName.Contains("StructurePlate", StringComparison.OrdinalIgnoreCase))
            rec.PartType = "StructurePlate";
        else if (rxName.Contains("StructureAnchorage", StringComparison.OrdinalIgnoreCase) ||
                 rxName.Contains("StructureFooting", StringComparison.OrdinalIgnoreCase))
            rec.PartType = "StructureFooting";
    }

    internal static string FormatFriendlyClassName(string rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName)) return "Part";
        string s = rawName;
        if (s.StartsWith("AcPpDb3d", StringComparison.OrdinalIgnoreCase))
            s = s.Substring(8);
        else if (s.StartsWith("AcDb", StringComparison.OrdinalIgnoreCase))
            s = s.Substring(4);
        else if (s.StartsWith("Ast", StringComparison.OrdinalIgnoreCase) && s.Length > 3)
            s = "AdvanceSteel " + s.Substring(3);
        return string.IsNullOrWhiteSpace(s) ? rawName : s;
    }
}
