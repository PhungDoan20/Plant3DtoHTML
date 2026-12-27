using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;
using Plant3DtoHTML.Core.Geometry;
using Plant3DtoHTML.Core.Links;
using Plant3DtoHTML.Core.Models;
using Plant3DtoHTML.Core.Packaging;
using Plant3DtoHTML.Plugin.Extraction;
using AcCoreApp = Autodesk.AutoCAD.ApplicationServices.Core.Application;

[assembly: CommandClass(typeof(Plant3DtoHTML.Plugin.Links.HeadlessRefreshCommand))]

namespace Plant3DtoHTML.Plugin.Links;

/// <summary>
/// Strictly headless AutoCAD Core Console command (P3D2HTMLHEADLESS) using ONLY accoremgd.dll + acdbmgd.dll
/// (zero acmgd.dll, zero AdWindows, zero WPF) so it runs cleanly inside accoreconsole.exe /product PLNT3D
/// for both AutoCAD 2026 and 2027. Never writes or modifies any DWG or live Piping.dcf.
/// </summary>
public sealed class HeadlessRefreshCommand
{
    [CommandMethod(HeadlessRefreshJobSpec.CommandName, CommandFlags.Modal)]
    public static void ExecuteHeadlessRefresh()
    {
        var sw = Stopwatch.StartNew();
        Document? doc = null;
        try { doc = AcCoreApp.DocumentManager?.MdiActiveDocument; } catch { /* ignore */ }

        string? jobJsonPath = Environment.GetEnvironmentVariable(HeadlessRefreshJobSpec.EnvVarName);
        if (string.IsNullOrWhiteSpace(jobJsonPath) || !File.Exists(jobJsonPath))
        {
            WriteConsole(doc, $"[Plant3DtoHTML] Missing {HeadlessRefreshJobSpec.EnvVarName} job specification.");
            return;
        }

        HeadlessRefreshJobSpec? spec;
        try
        {
            string rawJson = File.ReadAllText(jobJsonPath, Encoding.UTF8);
            spec = JsonSerializer.Deserialize<HeadlessRefreshJobSpec>(rawJson, DwgLinkProtocol.JsonOptions);
        }
        catch (System.Exception ex)
        {
            WriteConsole(doc, $"[Plant3DtoHTML] Failed to read headless job JSON: {ex.Message}");
            return;
        }

        if (spec == null)
        {
            WriteConsole(doc, "[Plant3DtoHTML] Headless job JSON was empty.");
            return;
        }

        if (doc == null)
        {
            WriteResultAtomic(spec.ResultJsonPath, new HeadlessRefreshJobResult
            {
                Ok = false,
                Mode = spec.Mode ?? string.Empty,
                Message = "No active drawing is open in AutoCAD Core Console.",
                ElapsedMs = sw.ElapsedMilliseconds
            });
            return;
        }

        ShadowPipingDcfReader? shadowDcfReader = null;
        try
        {
            ExportOptions options = BuildExportOptions(spec);
            bool isSingleLayer = string.Equals(
                spec.Mode,
                HeadlessRefreshJobSpec.ModeSingleLayer,
                StringComparison.OrdinalIgnoreCase);

            // Open optional read-only shadow Piping.dcf snapshot (silently skips if missing or SQL Server XML pointer)
            if (!string.IsNullOrWhiteSpace(spec.ShadowPipingDcfPath) && File.Exists(spec.ShadowPipingDcfPath))
            {
                IEnumerable<string>? targetDwgFilter = isSingleLayer ? BuildSingleLayerDwgFilter(spec) : null;
                shadowDcfReader = ShadowPipingDcfReader.TryOpen(spec.ShadowPipingDcfPath, targetDwgFilter);
            }

            if (isSingleLayer)
            {
                ExecuteSingleLayerJob(doc, spec, options, shadowDcfReader, sw);
            }
            else
            {
                ExecuteFullLayeredJob(doc, spec, options, shadowDcfReader, sw);
            }
        }
        catch (System.Exception ex)
        {
            WriteConsole(doc, $"[Plant3DtoHTML] Headless refresh error: {ex.Message}");
            WriteResultAtomic(spec.ResultJsonPath, new HeadlessRefreshJobResult
            {
                Ok = false,
                Mode = spec.Mode ?? string.Empty,
                Message = ex.Message,
                ElapsedMs = sw.ElapsedMilliseconds,
                UsedShadowPipingDcf = shadowDcfReader != null
            });
        }
        finally
        {
            try { shadowDcfReader?.Dispose(); } catch { /* ignore */ }
        }
    }

    private static void ExecuteSingleLayerJob(
        Document doc,
        HeadlessRefreshJobSpec spec,
        ExportOptions options,
        ShadowPipingDcfReader? shadowDcfReader,
        Stopwatch sw)
    {
        Matrix3d xrefMat = DrawingTraverser.RowMajor16ToMatrix3d(spec.XrefTransform4x4);
        string sourceName = !string.IsNullOrWhiteSpace(spec.SourceName)
            ? spec.SourceName.Trim()
            : Path.GetFileNameWithoutExtension(
                !string.IsNullOrWhiteSpace(spec.OriginalDwgPath) ? spec.OriginalDwgPath : doc.Name);
        if (string.IsNullOrWhiteSpace(sourceName))
            sourceName = "XREF";

        string layerKey = !string.IsNullOrWhiteSpace(spec.LayerKey)
            ? spec.LayerKey.Trim()
            : IncrementalRefreshPlanner.BuildLayerKey(spec.IsHost, sourceName, spec.XrefTransform4x4);

        LayeredRawScene rawLayer = DrawingTraverser.ExtractSingleDwgLayer(
            doc,
            options,
            xrefMat,
            sourceName,
            layerKey,
            spec.OriginalDwgPath,
            shadowDcfReader,
            CancellationToken.None,
            spec.ShadowToOriginalPathMap);
        rawLayer.IsHost = spec.IsHost;

        CompiledLayeredScene compiled = HtmlPackager.CompileLayered(new[] { rawLayer }, options);
        CompiledLayerEntry compiledEntry = compiled.Layers[0];

        var stagingEntry = new LayeredStagingEntry
        {
            Layer = compiledEntry.Layer.Clone(),
            Reused = false,
            Chunks = compiledEntry.Chunks
        };

        double[] worldOriginArr =
        {
            compiled.WorldOriginCad.X,
            compiled.WorldOriginCad.Y,
            compiled.WorldOriginCad.Z
        };
        string unit = CoordinateConverter.GetUnitShortName(compiled.SourceUnit);

        DwgStagingPayload payload = DwgStagingPayload.CreateFromLayered(
            compiled.ModelTitle,
            unit,
            worldOriginArr,
            new[] { stagingEntry },
            compiled.SourceLink,
            compiled.ExportId);

        DwgStagingPayload.WriteToExactPath(payload, spec.OutputStagingPath);
        sw.Stop();

        var result = new HeadlessRefreshJobResult
        {
            Ok = true,
            Mode = HeadlessRefreshJobSpec.ModeSingleLayer,
            OutputStagingPath = spec.OutputStagingPath,
            ExportId = payload.ExportId,
            ModelTitle = payload.ModelTitle,
            Unit = payload.Unit,
            WorldOriginCad = worldOriginArr,
            SourceLink = payload.SourceLink,
            SourceLayers = payload.SourceLayers,
            Layers = payload.Layers,
            TotalComponents = compiled.TotalComponents,
            TotalTriangles = compiled.TotalTriangles,
            ElapsedMs = sw.ElapsedMilliseconds,
            Warnings = compiled.Warnings.Count > 0 ? compiled.Warnings : null,
            UsedShadowPipingDcf = shadowDcfReader != null,
            Message = $"Extracted single layer '{sourceName}' ({compiled.TotalComponents:N0} components, {compiled.TotalTriangles:N0} triangles) in {sw.ElapsedMilliseconds} ms."
        };

        WriteResultAtomic(spec.ResultJsonPath, result);
        WriteConsole(doc, $"[Plant3DtoHTML] {result.Message}");
    }

    private static void ExecuteFullLayeredJob(
        Document doc,
        HeadlessRefreshJobSpec spec,
        ExportOptions options,
        ShadowPipingDcfReader? shadowDcfReader,
        Stopwatch sw)
    {
        Dictionary<string, P3dViewSourceLayer>? reusableMap = null;
        if (spec.ReusableLayers is { Count: > 0 })
        {
            reusableMap = new Dictionary<string, P3dViewSourceLayer>(StringComparer.OrdinalIgnoreCase);
            foreach (var layer in spec.ReusableLayers)
            {
                if (layer != null && !string.IsNullOrWhiteSpace(layer.LayerKey))
                    reusableMap[layer.LayerKey] = layer;
            }
        }

        LayeredExtractionResult extracted = DrawingTraverser.ExtractLayeredScenes(
            doc,
            options,
            preselectedIds: null,
            reusableLayers: reusableMap,
            shadowToOriginalPathMap: spec.ShadowToOriginalPathMap,
            shadowDcfReader: shadowDcfReader,
            progress: null,
            ct: CancellationToken.None);

        if (extracted.TotalExtractedComponents == 0 && extracted.ReusedLayerCount == 0)
        {
            WriteResultAtomic(spec.ResultJsonPath, new HeadlessRefreshJobResult
            {
                Ok = false,
                Mode = HeadlessRefreshJobSpec.ModeFullLayered,
                Message = "No visible 3D components were found in the source drawing.",
                ElapsedMs = sw.ElapsedMilliseconds,
                Warnings = extracted.Warnings.Count > 0 ? extracted.Warnings : null,
                UsedShadowPipingDcf = shadowDcfReader != null
            });
            return;
        }

        bool allowEmptyFallbackChunk = extracted.ReusedLayerCount == 0 ||
            !extracted.OrderedSlots.Any(s => s.Reused && (s.ReusedLayer?.ChunkCount ?? 0) > 0);

        CompiledLayeredScene compiled = HtmlPackager.CompileLayered(
            extracted.ExtractedLayers,
            options,
            extracted.SourceLink,
            allowEmptyFallbackChunk);

        var compiledByKey = new Dictionary<string, CompiledLayerEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in compiled.Layers)
        {
            if (!string.IsNullOrWhiteSpace(entry.Layer.LayerKey))
                compiledByKey[entry.Layer.LayerKey] = entry;
        }

        var orderedEntries = new List<LayeredStagingEntry>(extracted.OrderedSlots.Count);
        int aggregateComponents = 0;
        long aggregateTriangles = 0;

        foreach (var slot in extracted.OrderedSlots)
        {
            if (slot.Reused && slot.ReusedLayer != null)
            {
                P3dViewSourceLayer reusedClone = slot.ReusedLayer.Clone();
                orderedEntries.Add(new LayeredStagingEntry
                {
                    Layer = reusedClone,
                    Reused = true,
                    Chunks = new List<byte[]>()
                });
                aggregateComponents += reusedClone.ComponentCount;
                aggregateTriangles += reusedClone.TriangleCount;
            }
            else if (compiledByKey.TryGetValue(slot.LayerKey, out CompiledLayerEntry? compiledEntry))
            {
                P3dViewSourceLayer freshClone = compiledEntry.Layer.Clone();
                orderedEntries.Add(new LayeredStagingEntry
                {
                    Layer = freshClone,
                    Reused = false,
                    Chunks = compiledEntry.Chunks
                });
                aggregateComponents += freshClone.ComponentCount;
                aggregateTriangles += freshClone.TriangleCount;
            }
        }

        double[] worldOriginArr =
        {
            compiled.WorldOriginCad.X,
            compiled.WorldOriginCad.Y,
            compiled.WorldOriginCad.Z
        };
        string unit = CoordinateConverter.GetUnitShortName(compiled.SourceUnit);

        DwgStagingPayload payload = DwgStagingPayload.CreateFromLayered(
            compiled.ModelTitle,
            unit,
            worldOriginArr,
            orderedEntries,
            extracted.SourceLink,
            compiled.ExportId);

        DwgStagingPayload.WriteToExactPath(payload, spec.OutputStagingPath);
        sw.Stop();

        var allWarnings = new List<string>(extracted.Warnings.Count + compiled.Warnings.Count);
        allWarnings.AddRange(extracted.Warnings);
        allWarnings.AddRange(compiled.Warnings);

        var result = new HeadlessRefreshJobResult
        {
            Ok = true,
            Mode = HeadlessRefreshJobSpec.ModeFullLayered,
            OutputStagingPath = spec.OutputStagingPath,
            ExportId = payload.ExportId,
            ModelTitle = payload.ModelTitle,
            Unit = payload.Unit,
            WorldOriginCad = worldOriginArr,
            SourceLink = extracted.SourceLink,
            SourceLayers = payload.SourceLayers,
            Layers = payload.Layers,
            TotalComponents = aggregateComponents,
            TotalTriangles = aggregateTriangles,
            ElapsedMs = sw.ElapsedMilliseconds,
            Warnings = allWarnings.Count > 0 ? allWarnings : null,
            UsedShadowPipingDcf = shadowDcfReader != null,
            Message = $"Extracted {orderedEntries.Count} layer(s) ({extracted.ReusedLayerCount} reused, {aggregateComponents:N0} components) in {sw.ElapsedMilliseconds} ms."
        };

        WriteResultAtomic(spec.ResultJsonPath, result);
        WriteConsole(doc, $"[Plant3DtoHTML] {result.Message}");
    }

    private static ExportOptions BuildExportOptions(HeadlessRefreshJobSpec spec)
    {
        ExportOptions options = spec.ExportProfile != null
            ? spec.ExportProfile.ToExportOptions(spec.OutputStagingPath)
            : new ExportOptions
            {
                Scope = ExportScope.FullDrawing,
                Mode = OutputMode.DesktopPackage,
                Quality = QualityPreset.Balanced,
                IncludeXrefs = true,
                IncludeInsulation = true,
                IncludeFasteners = false,
                IncludeGenericAndProxy = true,
                EnableInstancing = true,
                ModelTitle = !string.IsNullOrWhiteSpace(spec.SourceName)
                    ? spec.SourceName.Trim()
                    : Path.GetFileNameWithoutExtension(spec.OriginalDwgPath),
                OutputPath = spec.OutputStagingPath,
                LinkToSourceDwg = true,
                OpenAfterExport = false
            };

        options.Scope = ExportScope.FullDrawing;
        options.LinkToSourceDwg = true;
        options.OpenAfterExport = false;

        if (spec.FixedWorldOriginCad is { Length: 3 } fo &&
            double.IsFinite(fo[0]) && double.IsFinite(fo[1]) && double.IsFinite(fo[2]))
        {
            options.FixedWorldOriginCad = new Vec3d(fo[0], fo[1], fo[2]);
        }

        if (spec.ExcludedXrefPaths is { Count: > 0 })
        {
            var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string rawPath in spec.ExcludedXrefPaths)
            {
                if (!string.IsNullOrWhiteSpace(rawPath))
                    excluded.Add(DrawingTraverser.NormalizePathKey(rawPath));
            }
            if (excluded.Count > 0)
                options.ExcludedXrefPaths = excluded;
        }

        return options;
    }

    private static List<string> BuildSingleLayerDwgFilter(HeadlessRefreshJobSpec spec)
    {
        var names = new List<string>();
        if (!string.IsNullOrWhiteSpace(spec.OriginalDwgPath))
            names.Add(spec.OriginalDwgPath);
        if (!string.IsNullOrWhiteSpace(spec.SourceName))
            names.Add(spec.SourceName);
        if (spec.ShadowToOriginalPathMap != null)
        {
            foreach (string orig in spec.ShadowToOriginalPathMap.Values)
            {
                if (!string.IsNullOrWhiteSpace(orig))
                    names.Add(orig);
            }
        }
        return names;
    }

    private static void WriteResultAtomic(string resultJsonPath, HeadlessRefreshJobResult result)
    {
        if (string.IsNullOrWhiteSpace(resultJsonPath))
            return;

        string fullPath = Path.GetFullPath(resultJsonPath);
        string dir = Path.GetDirectoryName(fullPath) ?? ".";
        Directory.CreateDirectory(dir);
        string tempPath = Path.Combine(dir, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");

        string json = JsonSerializer.Serialize(result, DwgLinkProtocol.JsonOptions);
        try
        {
            File.WriteAllText(tempPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tempPath, fullPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { /* ignore */ }
            throw;
        }
    }

    private static void WriteConsole(Document? doc, string message)
    {
        try
        {
            doc?.Editor?.WriteMessage($"\n{message}\n");
        }
        catch
        {
            // Ignore console write errors
        }
    }
}
