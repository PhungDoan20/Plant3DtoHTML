using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Plant3DtoHTML.Core.Geometry;
using Plant3DtoHTML.Core.Links;
using Plant3DtoHTML.Core.Models;
using Plant3DtoHTML.Core.Packaging;
using Plant3DtoHTML.Core.Serialization;
using Plant3DtoHTML.Desktop.Services;
using Xunit;

namespace Plant3DtoHTML.Tests;

public sealed class IncrementalBackgroundRefreshTests : IDisposable
{
    private readonly string _tempDir;

    public IncrementalBackgroundRefreshTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "P3D_IncrBgRefreshTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                BackgroundAcCoreRefreshRunner.DeleteShadowDirectory(_tempDir);
        }
        catch
        {
            // Ignore transient cleanup lock races (e.g. headless Chrome profile files)
        }
    }

    private static string GetRepoRoot() =>
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));

    private static string CreateDummyFile(string dir, string relPath, string content, DateTime? lastWriteUtc = null)
    {
        string full = Path.Combine(dir, relPath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content, Encoding.UTF8);
        if (lastWriteUtc.HasValue)
            File.SetLastWriteTimeUtc(full, lastWriteUtc.Value);
        return full;
    }

    private static string CreateDummySqliteFile(string dir, string fileName, string extraPayload = "FAKE-SQLITE-BODY", DateTime? lastWriteUtc = null)
    {
        Directory.CreateDirectory(dir);
        string full = Path.Combine(dir, fileName);
        byte[] header = "SQLite format 3\0"u8.ToArray();
        byte[] body = Encoding.UTF8.GetBytes(extraPayload);
        byte[] all = new byte[header.Length + body.Length];
        Buffer.BlockCopy(header, 0, all, 0, header.Length);
        Buffer.BlockCopy(body, 0, all, header.Length, body.Length);
        File.WriteAllBytes(full, all);
        if (lastWriteUtc.HasValue)
            File.SetLastWriteTimeUtc(full, lastWriteUtc.Value);
        return full;
    }

    private static LayeredRawScene BuildPipeLayer(
        string layerKey,
        string sourceName,
        string sourceDwgPath,
        bool isHost,
        DateTime lastWriteUtc,
        long fileSizeBytes,
        double baseXmm,
        int pipeCount,
        string handlePrefix,
        double[]? xrefTransform = null,
        List<DwgFileStamp>? childXrefs = null,
        string? lineNumber = null,
        string? service = null,
        string? spec = null)
    {
        var raw = new RawSceneData
        {
            ModelTitle = sourceName,
            SourceUnit = DrawingUnit.Millimeters,
            MetersPerUnit = 0.001
        };

        for (int i = 1; i <= pipeCount; i++)
        {
            var rec = new ComponentRecord
            {
                CompId = i,
                SourceModel = sourceName,
                Category = "Piping",
                LineNumber = lineNumber ?? $"100-{sourceName}-{i:D2}",
                Size = "200",
                Spec = spec ?? "CS150",
                Service = service ?? "Process",
                PartType = "Pipe",
                Tag = $"{sourceName}-P{i}"
            };
            rec.Properties["Handle"] = $"{handlePrefix}{i:X2}";
            raw.Components.Add(rec);
            raw.Pipes.Add(new ParametricPipeRecord
            {
                CompId = i,
                StartCad = new Vec3d(baseXmm + i * 2000.0, 20_000.0, 3_000.0),
                EndCad = new Vec3d(baseXmm + i * 2000.0 + 1500.0, 20_000.0, 3_000.0),
                OuterRadiusCad = 109.55,
                InsulationRadiusCad = 159.55
            });
        }

        return new LayeredRawScene
        {
            LayerKey = layerKey,
            SourceName = sourceName,
            SourceDwgPath = sourceDwgPath,
            IsHost = isHost,
            LastWriteUtc = lastWriteUtc,
            FileSizeBytes = fileSizeBytes,
            XrefTransform4x4 = xrefTransform,
            ChildXrefs = childXrefs,
            RawScene = raw
        };
    }

    private static byte[] CreateSingleChunkAppendedPackage(string title, Vec3d lockedOrigin)
    {
        var raw = new RawSceneData
        {
            ModelTitle = title,
            SourceUnit = DrawingUnit.Millimeters,
            MetersPerUnit = 0.001
        };
        var comp = new ComponentRecord
        {
            CompId = 1,
            SourceModel = title,
            Category = "Equipment",
            LineNumber = "Equipment",
            PartType = "Vessel",
            Tag = "V-901"
        };
        comp.Properties["Handle"] = "APP901";
        raw.Components.Add(comp);
        raw.Pipes.Add(new ParametricPipeRecord
        {
            CompId = 1,
            StartCad = new Vec3d(lockedOrigin.X + 5000, lockedOrigin.Y, lockedOrigin.Z),
            EndCad = new Vec3d(lockedOrigin.X + 8000, lockedOrigin.Y, lockedOrigin.Z),
            OuterRadiusCad = 300.0
        });
        CompiledScene compiled = SceneCompiler.Compile(raw, new ExportOptions
        {
            FixedWorldOriginCad = lockedOrigin,
            ModelTitle = title
        });
        return P3dwSerializer.WriteFullPackage(compiled);
    }

    // =========================================================================
    // 1. IncrementalRefreshPlanner Tests
    // =========================================================================

    [Fact]
    public void IncrementalRefreshPlanner_Covers_UpToDate_SingleOf9Xrefs_NestedChildXref_FullWithLayerReuse_AndFullUpgrade()
    {
        string projDir = Path.Combine(_tempDir, "PlannerProj", "Plant_3D_Models");
        DateTime t0 = new(2026, 8, 1, 12, 0, 0, DateTimeKind.Utc);

        string masterPath = CreateDummyFile(projDir, "Master.dwg", "MASTER-V1", t0);
        string[] xrefRelPaths =
        [
            "Grade.dwg",
            Path.Combine("Area_1", "1-PE-001.dwg"),
            Path.Combine("Area_1", "1-ST-001.dwg"),
            Path.Combine("Area_2", "2-P-001.dwg"),
            Path.Combine("Area_2", "2-ST-01.dwg"),
            Path.Combine("Area_2", "2-ST-02.dwg"),
            Path.Combine("Area_6", "6-B-1000_Steel.dwg"),
            Path.Combine("Area_6", "6-B-1000_Equip.dwg"),
            Path.Combine("Area_6", "6-B-1000_Piping.dwg")
        ];
        string nestedChildPath = CreateDummyFile(projDir, Path.Combine("Area_2", "Sub", "ValveSkid.dwg"), "SKID-V1", t0);

        var masterStamp = DwgLinkTracker.CaptureFileStamp(masterPath, "Master.dwg", isXref: false);
        var nestedChildStamp = DwgLinkTracker.CaptureFileStamp(nestedChildPath, "ValveSkid.dwg", isXref: true);

        var sourceLayers = new List<P3dViewSourceLayer>
        {
            new()
            {
                LayerKey = IncrementalRefreshPlanner.HostLayerKey,
                SourceName = "Master",
                SourceDwgPath = masterPath,
                IsHost = true,
                LastWriteUtc = masterStamp.LastWriteUtc,
                FileSizeBytes = masterStamp.FileSizeBytes,
                FirstChunkIndex = 0,
                ChunkCount = 0
            }
        };

        var xrefStamps = new List<DwgFileStamp>();
        var xrefPaths = new List<string>();
        for (int i = 0; i < xrefRelPaths.Length; i++)
        {
            string full = CreateDummyFile(projDir, xrefRelPaths[i], $"XREF-{i}-V1", t0);
            xrefPaths.Add(full);
            var st = DwgLinkTracker.CaptureFileStamp(full, Path.GetFileName(full), isXref: true);
            xrefStamps.Add(st);

            string stem = Path.GetFileNameWithoutExtension(full);
            sourceLayers.Add(new P3dViewSourceLayer
            {
                LayerKey = IncrementalRefreshPlanner.BuildLayerKey(false, stem, null),
                SourceName = stem,
                SourceDwgPath = full,
                IsHost = false,
                LastWriteUtc = st.LastWriteUtc,
                FileSizeBytes = st.FileSizeBytes,
                ChildXrefs = stem.Equals("2-P-001", StringComparison.OrdinalIgnoreCase)
                    ? [nestedChildStamp]
                    : null,
                FirstChunkIndex = i,
                ChunkCount = 1,
                ComponentCount = 100,
                TriangleCount = 1000
            });
        }

        var sourceLink = new DwgSourceLinkMetadata
        {
            MasterDwg = masterStamp,
            Xrefs = xrefStamps,
            LastExportUtc = t0.ToString("O")
        };

        // 1) UpToDate (including within 2.0s SMB timestamp tolerance)
        File.SetLastWriteTimeUtc(xrefPaths[1], t0.AddSeconds(1.5));
        IncrementalRefreshPlan planUpToDate = IncrementalRefreshPlanner.PlanRefresh(sourceLayers, sourceLink);
        Assert.Equal(IncrementalRefreshPlanKind.UpToDate, planUpToDate.Kind);
        Assert.False(planUpToDate.RequiresWork);
        Assert.True(planUpToDate.HasAccessibleSource);
        Assert.Empty(planUpToDate.ModifiedLayers);
        Assert.Equal(10, planUpToDate.ReusableLayers.Count);

        // 2) IncrementalXrefsOnly: modify ONLY Area_1\1-PE-001.dwg out of 9 XREFs -> skips Master + 8 unchanged!
        File.SetLastWriteTimeUtc(xrefPaths[1], t0.AddSeconds(30));
        IncrementalRefreshPlan planOneXref = IncrementalRefreshPlanner.PlanRefresh(sourceLayers, sourceLink);
        Assert.Equal(IncrementalRefreshPlanKind.IncrementalXrefsOnly, planOneXref.Kind);
        Assert.True(planOneXref.RequiresWork);
        Assert.Single(planOneXref.ModifiedLayers);
        Assert.Equal("1-PE-001", planOneXref.ModifiedLayers[0].SourceName);
        Assert.Equal(9, planOneXref.ReusableLayers.Count); // Host + 8 unchanged XREFs
        Assert.DoesNotContain(planOneXref.ModifiedLayers, l => l.IsHost);

        // Restore 1-PE-001; modify ONLY nested ChildXref (Area_2\Sub\ValveSkid.dwg) -> marks parent 2-P-001 dirty!
        File.SetLastWriteTimeUtc(xrefPaths[1], t0);
        File.WriteAllText(nestedChildPath, "SKID-V2-MODIFIED-SIZE", Encoding.UTF8);
        File.SetLastWriteTimeUtc(nestedChildPath, t0); // size-only change
        IncrementalRefreshPlan planChild = IncrementalRefreshPlanner.PlanRefresh(sourceLayers, sourceLink);
        Assert.Equal(IncrementalRefreshPlanKind.IncrementalXrefsOnly, planChild.Kind);
        Assert.Single(planChild.ModifiedLayers);
        Assert.Equal("2-P-001", planChild.ModifiedLayers[0].SourceName);
        Assert.Contains("ValveSkid.dwg", planChild.ModifiedFileNames);
        Assert.Equal(9, planChild.ReusableLayers.Count);

        // 3) FullWithLayerReuse: restore nested child, modify Master host + 1 XREF (Grade.dwg) -> reuses 8 unchanged XREFs!
        File.WriteAllText(nestedChildPath, "SKID-V1", Encoding.UTF8);
        File.SetLastWriteTimeUtc(nestedChildPath, t0);
        File.SetLastWriteTimeUtc(masterPath, t0.AddSeconds(45));
        File.SetLastWriteTimeUtc(xrefPaths[0], t0.AddSeconds(45));
        IncrementalRefreshPlan planHostReuse = IncrementalRefreshPlanner.PlanRefresh(sourceLayers, sourceLink);
        Assert.Equal(IncrementalRefreshPlanKind.FullWithLayerReuse, planHostReuse.Kind);
        Assert.Equal(2, planHostReuse.ModifiedLayers.Count); // Master + Grade
        Assert.Equal(8, planHostReuse.ReusableLayers.Count); // 8 unchanged XREFs
        Assert.Equal(masterPath, planHostReuse.MasterDwgPath);

        // 4) FullUpgrade: legacy single-blob manifest (SourceLayers == null)
        var legacyManifest = new P3dViewManifest
        {
            ExportId = "legacy-exp",
            SourceLink = sourceLink,
            SourceLayers = null
        };
        IncrementalRefreshPlan planUpgrade = IncrementalRefreshPlanner.PlanRefresh(legacyManifest);
        Assert.Equal(IncrementalRefreshPlanKind.FullUpgrade, planUpgrade.Kind);
        Assert.True(planUpgrade.RequiresWork);
        Assert.True(planUpgrade.HasAccessibleSource);
        Assert.Equal(masterPath, planUpgrade.MasterDwgPath);

        // 5) Transform normalization & LayerKey determinism
        Assert.Equal("HOST", IncrementalRefreshPlanner.BuildLayerKey(true, "Master", null));
        Assert.Equal("XREF:1-PE-001:IDENTITY", IncrementalRefreshPlanner.BuildLayerKey(false, "1-PE-001", null));
        double[] identity = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];
        Assert.Equal("XREF:1-PE-001:IDENTITY", IncrementalRefreshPlanner.BuildLayerKey(false, "1-PE-001", identity));
        Assert.True(IncrementalRefreshPlanner.AreTransformsEqual(null, identity));

        double[] shiftedA = [1, 0, 0, 1000.0, 0, 1, 0, -0.0, 0, 0, 1, 500.0, 0, 0, 0, 1];
        double[] shiftedB = [1, 0, 0, 1000.0000001, 0, 1, 0, 0.0, 0, 0, 1, 500.0, 0, 0, 0, 1];
        Assert.True(IncrementalRefreshPlanner.AreTransformsEqual(shiftedA, shiftedB));
        Assert.Equal(
            IncrementalRefreshPlanner.BuildLayerKey(false, "Skid", shiftedA),
            IncrementalRefreshPlanner.BuildLayerKey(false, "Skid", shiftedB));
        Assert.NotEqual(
            "XREF:Skid:IDENTITY",
            IncrementalRefreshPlanner.BuildLayerKey(false, "Skid", shiftedA));
    }

    // =========================================================================
    // 2. BackgroundAcCoreRefreshRunner Zero-Touch Sandbox Safety Tests
    // =========================================================================

    [Fact]
    public void BackgroundAcCoreRefreshRunner_PathGuard_RejectsAnyLiveOrEscapingPath()
    {
        string shadowRoot = Path.Combine(_tempDir, "shadow", "job123");
        string liveDir = Path.Combine(_tempDir, "LivePlantProject");
        Directory.CreateDirectory(shadowRoot);
        Directory.CreateDirectory(liveDir);

        string validDwg = Path.Combine(shadowRoot, "model", "Master.dwg");
        string validScr = Path.Combine(shadowRoot, "w0", "run.scr");
        string validWork = Path.Combine(shadowRoot, "w0");
        string validDcf = Path.Combine(shadowRoot, "dcf", "Piping.dcf");
        string validStage = Path.Combine(shadowRoot, "w0", "stage.p3dstage");
        string validResult = Path.Combine(shadowRoot, "w0", "result.json");
        string liveDwg = Path.Combine(liveDir, "Master.dwg");

        // Valid shadow paths pass
        BackgroundAcCoreRefreshRunner.AssertPathsStrictlyInsideShadowRoot(
            shadowRoot, validDwg, validScr, validWork, validDcf, liveDwg, validStage, validResult);

        // Live DWG passed as /i -> MUST throw
        Assert.Throws<InvalidOperationException>(() =>
            BackgroundAcCoreRefreshRunner.AssertPathsStrictlyInsideShadowRoot(
                shadowRoot, liveDwg, validScr, validWork, validDcf, liveDwg, validStage, validResult));

        // Traversal escaping shadowRoot -> MUST throw
        string traversalDwg = Path.Combine(shadowRoot, "..", "..", "LivePlantProject", "Master.dwg");
        Assert.Throws<InvalidOperationException>(() =>
            BackgroundAcCoreRefreshRunner.AssertPathsStrictlyInsideShadowRoot(
                shadowRoot, traversalDwg, validScr, validWork, validDcf, liveDwg, validStage, validResult));

        // Prefix-collision directory (job123_evil) -> MUST throw
        string prefixSiblingDwg = Path.Combine(_tempDir, "shadow", "job123_evil", "Master.dwg");
        Assert.Throws<InvalidOperationException>(() =>
            BackgroundAcCoreRefreshRunner.AssertPathsStrictlyInsideShadowRoot(
                shadowRoot, prefixSiblingDwg, validScr, validWork, validDcf, liveDwg, validStage, validResult));

        // WorkingDirectory pointing to live project -> MUST throw
        Assert.Throws<InvalidOperationException>(() =>
            BackgroundAcCoreRefreshRunner.AssertPathsStrictlyInsideShadowRoot(
                shadowRoot, validDwg, validScr, liveDir, validDcf, liveDwg, validStage, validResult));

        // ShadowPipingDcfPath pointing to live Piping.dcf -> MUST throw
        string liveDcf = Path.Combine(liveDir, "Piping.dcf");
        Assert.Throws<InvalidOperationException>(() =>
            BackgroundAcCoreRefreshRunner.AssertPathsStrictlyInsideShadowRoot(
                shadowRoot, validDwg, validScr, validWork, liveDcf, liveDwg, validStage, validResult));

        // OutputStagingPath / ResultJsonPath escaping shadowRoot -> MUST throw
        Assert.Throws<InvalidOperationException>(() =>
            BackgroundAcCoreRefreshRunner.AssertPathsStrictlyInsideShadowRoot(
                shadowRoot, validDwg, validScr, validWork, validDcf, liveDwg, Path.Combine(liveDir, "stage.p3dstage"), validResult));
        Assert.Throws<InvalidOperationException>(() =>
            BackgroundAcCoreRefreshRunner.AssertPathsStrictlyInsideShadowRoot(
                shadowRoot, validDwg, validScr, validWork, validDcf, liveDwg, validStage, Path.Combine(liveDir, "result.json")));
    }

    [Fact]
    public void BackgroundAcCoreRefreshRunner_CreateShadowWorkspace_CopiesOnlyNeededFiles_ExcludesProjectXml_MarksReadOnly_AndWipesCleanly()
    {
        DateTime t0 = new(2026, 9, 10, 8, 30, 0, DateTimeKind.Utc);
        string liveProj = Path.Combine(_tempDir, "LiveProj");
        string modelsDir = Path.Combine(liveProj, "Plant_3D_Models");

        // Plant 3D project files: Piping.dcf (+ -wal/-shm), Project.xml (forbidden!), Master + Area_1 XREF + unrelated DWG
        string liveDcf = CreateDummySqliteFile(liveProj, "Piping.dcf", "PIPING-SQLITE-DATA", t0);
        string liveWal = CreateDummyFile(liveProj, "Piping.dcf-wal", "WAL-BYTES", t0);
        string liveShm = CreateDummyFile(liveProj, "Piping.dcf-shm", "SHM-BYTES", t0);
        string liveProjXml = CreateDummyFile(liveProj, "Project.xml", "<Project>LIVE-DO-NOT-COPY</Project>", t0);

        string masterDwg = CreateDummyFile(modelsDir, "Master.dwg", "MASTER-DWG-CONTENT", t0);
        string area1Xref = CreateDummyFile(modelsDir, Path.Combine("Area_1", "1-PE-001.dwg"), "AREA1-XREF-CONTENT", t0);
        string unrelatedDwg = CreateDummyFile(modelsDir, Path.Combine("Area_9", "Unrelated.dwg"), "UNRELATED-DWG", t0);

        byte[] origMasterHash = SHA256.HashData(File.ReadAllBytes(masterDwg));
        byte[] origDcfHash = SHA256.HashData(File.ReadAllBytes(liveDcf));

        string shadowBase = Path.Combine(_tempDir, "ShadowRoot");
        ShadowWorkspaceInfo ws;

        // Hold open handles with ReadWrite|Delete sharing (simulating AutoCAD Plant 3D having files open)
        using (var liveDwgLock = new FileStream(masterDwg, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
        using (var liveDcfLock = new FileStream(liveDcf, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
        {
            ws = BackgroundAcCoreRefreshRunner.CreateShadowWorkspace(
                primaryDwgPath: masterDwg,
                additionalDwgPaths: [area1Xref, liveProjXml], // Even if Project.xml is passed, it MUST be rejected!
                shadowBaseRoot: shadowBase,
                includePipingDcf: true);
        }

        Assert.True(Directory.Exists(ws.ShadowJobDir));
        Assert.True(File.Exists(ws.PrimaryShadowDwgPath));
        Assert.NotNull(ws.ShadowPipingDcfPath);
        Assert.True(File.Exists(ws.ShadowPipingDcfPath!));

        // Verify relative subdirectory layout preserved (Area_1\1-PE-001.dwg)
        string expectedShadowArea1 = Path.Combine(ws.ShadowModelDir, "Area_1", "1-PE-001.dwg");
        Assert.True(File.Exists(expectedShadowArea1), $"Expected subdirectory shadow XREF at {expectedShadowArea1}");
        Assert.Equal(masterDwg, ws.ShadowToOriginalPathMap[ws.PrimaryShadowDwgPath], ignoreCase: true);
        Assert.Equal(area1Xref, ws.ShadowToOriginalPathMap[expectedShadowArea1], ignoreCase: true);

        // Verify -wal and -shm sidecars copied alongside Piping.dcf
        string shadowWal = ws.ShadowPipingDcfPath + "-wal";
        string shadowShm = ws.ShadowPipingDcfPath + "-shm";
        Assert.True(File.Exists(shadowWal));
        Assert.True(File.Exists(shadowShm));

        // Verify Project.xml and Unrelated.dwg were NEVER copied anywhere into shadowJobDir
        string[] allShadowFiles = Directory.GetFiles(ws.ShadowJobDir, "*", SearchOption.AllDirectories);
        Assert.DoesNotContain(allShadowFiles, f => Path.GetFileName(f).Equals("Project.xml", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(allShadowFiles, f => Path.GetFileName(f).Equals("Unrelated.dwg", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(5, allShadowFiles.Length); // Master.dwg, Area_1\1-PE-001.dwg, Piping.dcf, -wal, -shm

        // Verify every shadowed file is marked FileAttributes.ReadOnly
        foreach (string sf in allShadowFiles)
        {
            Assert.True((File.GetAttributes(sf) & FileAttributes.ReadOnly) != 0,
                $"Expected shadow file to be ReadOnly: {sf}");
        }

        // Verify live files remained 100% untouched (SHA-256 & LastWriteTimeUtc)
        Assert.Equal(origMasterHash, SHA256.HashData(File.ReadAllBytes(masterDwg)));
        Assert.Equal(origDcfHash, SHA256.HashData(File.ReadAllBytes(liveDcf)));
        Assert.Equal(t0, File.GetLastWriteTimeUtc(masterDwg));
        Assert.Equal(t0, File.GetLastWriteTimeUtc(liveDcf));
        Assert.Equal(t0, File.GetLastWriteTimeUtc(liveWal));
        Assert.Equal(t0, File.GetLastWriteTimeUtc(liveShm));
        Assert.Equal(t0, File.GetLastWriteTimeUtc(unrelatedDwg));

        // Verify DeleteShadowDirectory cleanly wipes ReadOnly shadow tree
        BackgroundAcCoreRefreshRunner.DeleteShadowDirectory(ws.ShadowJobDir);
        Assert.False(Directory.Exists(ws.ShadowJobDir));

        // Verify XML SQL Server Piping.dcf pointer is cleanly skipped (returns null)
        string xmlProj = Path.Combine(_tempDir, "SqlServerProj");
        CreateDummyFile(xmlProj, "Piping.dcf", "<?xml version=\"1.0\"?><Database>SQLServer</Database>", t0);
        string sqlDwg = CreateDummyFile(Path.Combine(xmlProj, "Plant_3D_Models"), "Master.dwg", "SQL-MASTER", t0);
        Assert.Null(BackgroundAcCoreRefreshRunner.FindProjectPipingDcf(sqlDwg));
    }

    // =========================================================================
    // 3. SpliceLayers / SpliceOrderedLayers & DesktopSessionHost Atomic Commit
    // =========================================================================

    [Fact]
    public void P3dViewContainer_SpliceLayers_And_SpliceOrderedLayers_PreserveUnchangedBytesBitForBit()
    {
        DateTime t0 = new(2026, 10, 1, 9, 0, 0, DateTimeKind.Utc);
        Vec3d lockedOrigin = new(50_000, 80_000, 5_000);

        var layer0 = BuildPipeLayer("HOST", "Master", @"C:\Proj\Master.dwg", true, t0, 1000, 50_000, 1, "H");
        var layer1 = BuildPipeLayer("XREF:1-PE-001:IDENTITY", "1-PE-001", @"C:\Proj\Area_1\1-PE-001.dwg", false, t0, 2000, 55_000, 2, "A");
        var layer2 = BuildPipeLayer("XREF:Grade:IDENTITY", "Grade", @"C:\Proj\Grade.dwg", false, t0, 1500, 60_000, 1, "G");
        var layer3 = BuildPipeLayer("XREF:2-P-001:IDENTITY", "2-P-001", @"C:\Proj\Area_2\2-P-001.dwg", false, t0, 3000, 65_000, 3, "B");

        var compileOpts = new ExportOptions
        {
            Mode = OutputMode.DesktopPackage,
            FixedWorldOriginCad = lockedOrigin,
            LinkToSourceDwg = true
        };

        CompiledLayeredScene initial = HtmlPackager.CompileLayered([layer0, layer1, layer2, layer3], compileOpts);
        Assert.Equal(4, initial.SourceLayers.Count);
        Assert.Equal(4, initial.AllChunks.Count);

        // 1) SpliceLayers: replace ONLY layer1 (1-PE-001) with 2 chunks (simulating chunk count growth!)
        var freshLayer1Raw = BuildPipeLayer("XREF:1-PE-001:IDENTITY", "1-PE-001", @"C:\Proj\Area_1\1-PE-001.dwg", false, t0.AddMinutes(5), 2500, 55_000, 4, "A2");
        CompiledLayeredScene freshLayer1Compiled = HtmlPackager.CompileLayered([freshLayer1Raw], compileOpts);
        byte[] freshChunkA = freshLayer1Compiled.AllChunks[0];
        byte[] freshChunkB = (byte[])freshChunkA.Clone(); // simulate 2-chunk slice
        P3dViewSourceLayer freshLayer1Meta = freshLayer1Compiled.SourceLayers[0].Clone();

        var replacements = new Dictionary<string, (List<byte[]> NewChunks, P3dViewSourceLayer NewLayer)>(StringComparer.OrdinalIgnoreCase)
        {
            ["XREF:1-PE-001:IDENTITY"] = ([freshChunkA, freshChunkB], freshLayer1Meta)
        };

        var spliced = P3dViewContainer.SpliceLayers(initial.AllChunks, initial.SourceLayers, replacements, initial.SourceLink);
        Assert.Equal(5, spliced.Chunks.Count); // 1 + 2 + 1 + 1
        Assert.Equal(4, spliced.Layers.Count);

        // Unchanged layers MUST keep exact byte[] references bit-for-bit untouched
        Assert.Same(initial.AllChunks[0], spliced.Chunks[0]); // HOST
        Assert.Same(freshChunkA, spliced.Chunks[1]);          // 1-PE-001 chunk 0
        Assert.Same(freshChunkB, spliced.Chunks[2]);          // 1-PE-001 chunk 1
        Assert.Same(initial.AllChunks[2], spliced.Chunks[3]); // Grade
        Assert.Same(initial.AllChunks[3], spliced.Chunks[4]); // 2-P-001

        Assert.Equal(0, spliced.Layers[0].FirstChunkIndex);
        Assert.Equal(1, spliced.Layers[0].ChunkCount);
        Assert.Equal(1, spliced.Layers[1].FirstChunkIndex);
        Assert.Equal(2, spliced.Layers[1].ChunkCount);
        Assert.Equal(3, spliced.Layers[2].FirstChunkIndex);
        Assert.Equal(1, spliced.Layers[2].ChunkCount);
        Assert.Equal(4, spliced.Layers[3].FirstChunkIndex);
        Assert.Equal(1, spliced.Layers[3].ChunkCount);
        Assert.Equal(1 + 4 + 1 + 3, spliced.TotalComponents);

        // 2) SpliceOrderedLayers: simulate FullWithLayerReuse where HOST becomes empty (0 chunks),
        //    Grade is removed, 1-PE-001 & 2-P-001 are Reused=true, and a new XREF Area_3 is added!
        var emptyHostLayer = new P3dViewSourceLayer
        {
            LayerKey = "HOST",
            SourceName = "Master",
            SourceDwgPath = @"C:\Proj\Master.dwg",
            IsHost = true,
            LastWriteUtc = t0.AddMinutes(10),
            FileSizeBytes = 1024,
            ComponentCount = 0,
            TriangleCount = 0
        };
        var area3Raw = BuildPipeLayer("XREF:Area_3:IDENTITY", "Area_3", @"C:\Proj\Area_3\Area_3.dwg", false, t0.AddMinutes(10), 4000, 75_000, 2, "C");
        CompiledLayeredScene area3Compiled = HtmlPackager.CompileLayered([area3Raw], compileOpts);

        var orderedEntries = new List<LayeredStagingEntry>
        {
            new() { Layer = emptyHostLayer, Reused = false, Chunks = [] },
            new() { Layer = spliced.Layers[1].Clone(), Reused = true },
            new() { Layer = spliced.Layers[3].Clone(), Reused = true },
            new() { Layer = area3Compiled.SourceLayers[0].Clone(), Reused = false, Chunks = area3Compiled.AllChunks }
        };

        var respliced = P3dViewContainer.SpliceOrderedLayers(spliced.Chunks, spliced.Layers, orderedEntries, spliced.UpdatedSourceLink);
        Assert.Equal(4, respliced.Layers.Count); // HOST(0) + 1-PE-001(2) + 2-P-001(1) + Area_3(1)
        Assert.Equal(4, respliced.Chunks.Count);
        Assert.Equal(0, respliced.Layers[0].ChunkCount);
        Assert.Same(freshChunkA, respliced.Chunks[0]);          // 1-PE-001 reused bit-for-bit
        Assert.Same(freshChunkB, respliced.Chunks[1]);          // 1-PE-001 reused bit-for-bit
        Assert.Same(initial.AllChunks[3], respliced.Chunks[2]); // 2-P-001 reused bit-for-bit
        Assert.Same(area3Compiled.AllChunks[0], respliced.Chunks[3]); // new Area_3
        Assert.Equal(4 + 3 + 2, respliced.TotalComponents);

        // 3) Regression test: CompileLayered(..., allowEmptyFallbackChunk: false) emits 0 chunks for empty HOST
        //    and round-trips cleanly through DwgStagingPayload with Reused=true sibling layers
        var emptyHostRaw = new LayeredRawScene
        {
            LayerKey = "HOST",
            SourceName = "Master",
            SourceDwgPath = @"C:\Proj\Master.dwg",
            IsHost = true,
            LastWriteUtc = t0.AddMinutes(12),
            FileSizeBytes = 1024,
            RawScene = new RawSceneData { ModelTitle = "Master", SourceUnit = DrawingUnit.Millimeters, MetersPerUnit = 0.001 }
        };
        CompiledLayeredScene emptyNoFallback = HtmlPackager.CompileLayered(
            [emptyHostRaw], compileOpts, sourceLink: null, allowEmptyFallbackChunk: false);
        Assert.Empty(emptyNoFallback.AllChunks);
        Assert.Single(emptyNoFallback.SourceLayers);
        Assert.Equal(0, emptyNoFallback.SourceLayers[0].ChunkCount);

        CompiledLayeredScene emptyWithFallback = HtmlPackager.CompileLayered(
            [emptyHostRaw], compileOpts, sourceLink: null, allowEmptyFallbackChunk: true);
        Assert.Single(emptyWithFallback.AllChunks);

        string stagePath = Path.Combine(_tempDir, "zero_chunk_reuse.p3dstage");
        DwgStagingPayload zeroChunkStage = DwgStagingPayload.CreateFromLayered(
            "Master",
            "mm",
            [lockedOrigin.X, lockedOrigin.Y, lockedOrigin.Z],
            [
                new LayeredStagingEntry { Layer = emptyNoFallback.SourceLayers[0], Reused = false, Chunks = [] },
                new LayeredStagingEntry { Layer = spliced.Layers[1].Clone(), Reused = true }
            ]);
        DwgStagingPayload.WriteToExactPath(zeroChunkStage, stagePath);
        DwgStagingPayload reloadedStage = DwgStagingPayload.ReadFromFile(stagePath);
        Assert.Empty(reloadedStage.Chunks);
        Assert.Equal(2, reloadedStage.Layers!.Count);
        Assert.False(reloadedStage.Layers[0].Reused);
        Assert.True(reloadedStage.Layers[1].Reused);
    }

    [Fact]
    public void DesktopSessionHost_ApplyBackgroundRefreshAtomic_FullUpgrade_And_FullWithLayerReuse_PreserveEncryptionReviewsAndOrigin()
    {
        DateTime t0 = new(2026, 10, 7, 10, 0, 0, DateTimeKind.Utc);
        string cadDir = Path.Combine(_tempDir, "UpgradeCad");
        string masterDwg = CreateDummyFile(cadDir, "Master.dwg", "UM-V1", t0);
        string xref1Dwg = CreateDummyFile(cadDir, Path.Combine("Area_1", "1-PE-001.dwg"), "UX1-V1", t0);
        string xref2Dwg = CreateDummyFile(cadDir, Path.Combine("Area_2", "2-P-001.dwg"), "UX2-V1", t0);

        Vec3d lockedOrigin = new(9_000.0, 18_000.0, 2_500.0);
        const string password = "Upgrade!Secret#2027";
        string p3dPath = Path.Combine(_tempDir, "LegacyToLayered.p3dview");
        string regPath = Path.Combine(_tempDir, "upgrade_reg.json");

        byte[] appendedBytes = CreateSingleChunkAppendedPackage("Legacy_Appended_Unit", lockedOrigin);
        string appendedHash = Convert.ToHexString(SHA256.HashData(appendedBytes));
        const string reviewJson = """{"version":2,"updatedAt":1762000005000,"reviewPins":[{"id":1,"title":"Legacy Pin"}],"viewpoints":[{"id":"vp-leg","name":"Legacy View"}]}""";

        // Start from a legacy single-chunk encrypted .p3dview (SourceLayers == null)
        byte[] legacyChunk = CreateSingleChunkAppendedPackage("LegacyMaster", lockedOrigin);
        P3dViewContainer.Write(p3dPath, new P3dViewWriteInput
        {
            ExportId = "legacy-enc-v1",
            ModelTitle = "LegacyMaster",
            Unit = "mm",
            WorldOriginCad = [lockedOrigin.X, lockedOrigin.Y, lockedOrigin.Z],
            SourceLink = new DwgSourceLinkMetadata
            {
                MasterDwg = DwgLinkTracker.CaptureFileStamp(masterDwg, "Master.dwg", isXref: false),
                Xrefs =
                [
                    DwgLinkTracker.CaptureFileStamp(xref1Dwg, "1-PE-001.dwg", isXref: true),
                    DwgLinkTracker.CaptureFileStamp(xref2Dwg, "2-P-001.dwg", isXref: true)
                ],
                LastExportUtc = t0.ToString("O")
            },
            SourceLayers = null,
            Chunks = [legacyChunk],
            AppendedPackages = [new P3dViewAppendedPackage("Legacy_Appended_Unit", appendedBytes)],
            ReviewJson = reviewJson,
            ReviewUpdatedAt = 1762000005000L,
            ReviewPinsCount = 1,
            ReviewViewpointsCount = 1,
            TotalComponents = 1,
            TotalTriangles = 40
        }, password);

        using var host = new DesktopSessionHost(new DwgLinkRegistry(regPath));
        Assert.True(host.OpenFile(p3dPath, password).Ok);
        Assert.Null(host.SourceLayers);

        // 1) FullUpgrade: empty HOST + 2 XREFs
        var emptyHost = new LayeredRawScene
        {
            LayerKey = "HOST",
            SourceName = "Master",
            SourceDwgPath = masterDwg,
            IsHost = true,
            LastWriteUtc = t0,
            FileSizeBytes = 5,
            RawScene = new RawSceneData { ModelTitle = "Master", SourceUnit = DrawingUnit.Millimeters, MetersPerUnit = 0.001 }
        };
        var xref1 = BuildPipeLayer("XREF:1-PE-001:IDENTITY", "1-PE-001", xref1Dwg, false, t0, 6, 9_000, 2, "U1");
        var xref2 = BuildPipeLayer("XREF:2-P-001:IDENTITY", "2-P-001", xref2Dwg, false, t0, 6, 15_000, 3, "U2");

        CompiledLayeredScene upgraded = HtmlPackager.CompileLayered([emptyHost, xref1, xref2], new ExportOptions
        {
            Mode = OutputMode.DesktopPackage,
            FixedWorldOriginCad = lockedOrigin,
            LinkToSourceDwg = true
        });
        Assert.Equal(2, upgraded.AllChunks.Count); // HOST emits 0 chunks!
        Assert.Equal(0, upgraded.SourceLayers[0].ChunkCount);

        DesktopRefreshApplyResult upRes = host.ApplyBackgroundRefreshAtomic(new BackgroundRefreshRunResult
        {
            Ok = true,
            PlanKind = IncrementalRefreshPlanKind.FullUpgrade,
            IsFullLayerSet = true,
            FullUpgradeChunks = upgraded.AllChunks,
            FullUpgradeLayers = upgraded.SourceLayers,
            WorldOriginCad = [lockedOrigin.X, lockedOrigin.Y, lockedOrigin.Z],
            TotalComponents = upgraded.TotalComponents,
            TotalTriangles = upgraded.TotalTriangles
        });
        Assert.True(upRes.Ok, upRes.Message);
        Assert.Equal(3, host.SourceLayers!.Count);

        string x1Hash = Convert.ToHexString(SHA256.HashData(upgraded.AllChunks[0]));
        string x2Hash = Convert.ToHexString(SHA256.HashData(upgraded.AllChunks[1]));

        // 2) FullWithLayerReuse: empty HOST refreshed with 0 chunks, BOTH XREFs Reused=true -> totalChunks stays 2!
        var hostUpdatedMeta = upgraded.SourceLayers[0].Clone();
        hostUpdatedMeta.LastWriteUtc = t0.AddMinutes(5);
        DesktopRefreshApplyResult reuseRes = host.ApplyBackgroundRefreshAtomic(new BackgroundRefreshRunResult
        {
            Ok = true,
            PlanKind = IncrementalRefreshPlanKind.FullWithLayerReuse,
            IsFullLayerSet = true,
            WorldOriginCad = [lockedOrigin.X, lockedOrigin.Y, lockedOrigin.Z],
            OrderedLayers =
            [
                new LayeredStagingEntry { Layer = hostUpdatedMeta, Reused = false, Chunks = [] },
                new LayeredStagingEntry { Layer = upgraded.SourceLayers[1].Clone(), Reused = true },
                new LayeredStagingEntry { Layer = upgraded.SourceLayers[2].Clone(), Reused = true }
            ]
        });
        Assert.True(reuseRes.Ok, reuseRes.Message);

        P3dViewOpenResult finalOpen = P3dViewContainer.OpenFull(p3dPath, password);
        try
        {
            Assert.True(finalOpen.Manifest.Encrypted);
            Assert.Equal(2, finalOpen.Chunks.Count);
            Assert.Equal(3, finalOpen.Manifest.SourceLayers!.Count);
            Assert.Equal(0, finalOpen.Manifest.SourceLayers[0].ChunkCount);
            Assert.Equal(x1Hash, Convert.ToHexString(SHA256.HashData(finalOpen.Chunks[0])));
            Assert.Equal(x2Hash, Convert.ToHexString(SHA256.HashData(finalOpen.Chunks[1])));
            Assert.NotNull(finalOpen.Manifest.WorldOriginCad);
            Assert.Equal([lockedOrigin.X, lockedOrigin.Y, lockedOrigin.Z], finalOpen.Manifest.WorldOriginCad!);
            Assert.Contains("Legacy Pin", finalOpen.ReviewJson);
            Assert.Contains("Legacy View", finalOpen.ReviewJson);
            Assert.Single(finalOpen.AppendedPackages);
            Assert.Equal(appendedHash, Convert.ToHexString(SHA256.HashData(finalOpen.AppendedPackages[0].PayloadBytes)));
        }
        finally
        {
            P3dViewContainer.ZeroKey(finalOpen.DerivedKey);
        }
    }

    [Fact]
    public void DesktopSessionHost_ApplyBackgroundRefreshAtomic_EncryptedP3dView_PreservesUnchangedChunks_Origin_Appended_AndFresherTeammateReviews()
    {
        DateTime t0 = new(2026, 10, 5, 10, 0, 0, DateTimeKind.Utc);
        string cadDir = Path.Combine(_tempDir, "EncCad");
        string masterDwg = CreateDummyFile(cadDir, "Master.dwg", "M-V1", t0);
        string xref1Dwg = CreateDummyFile(cadDir, Path.Combine("Area_1", "1-PE-001.dwg"), "X1-V1", t0);
        string xref2Dwg = CreateDummyFile(cadDir, Path.Combine("Area_2", "2-P-001.dwg"), "X2-V1", t0);

        Vec3d lockedOrigin = new(12_345.0, 67_890.0, 1_234.0);
        const string password = "ZeroFreeze!Secret#2027";
        string p3dViewPath = Path.Combine(_tempDir, "Unit_Encrypted.p3dview");
        string regPath = Path.Combine(_tempDir, "enc_registry.json");

        var layers = new List<LayeredRawScene>
        {
            BuildPipeLayer("HOST", "Master", masterDwg, true, t0, 4, 12_000, 1, "M"),
            BuildPipeLayer("XREF:1-PE-001:IDENTITY", "1-PE-001", xref1Dwg, false, t0, 5, 15_000, 2, "P"),
            BuildPipeLayer("XREF:2-P-001:IDENTITY", "2-P-001", xref2Dwg, false, t0, 5, 18_000, 2, "Q")
        };

        byte[] appendedBytes = CreateSingleChunkAppendedPackage("Vendor_Skid", lockedOrigin);
        string expectedAppendedHash = Convert.ToHexString(SHA256.HashData(appendedBytes));
        const string initialReview = """{"version":2,"updatedAt":1760000001000,"reviewPins":[{"id":1,"title":"User A Pin"}],"viewpoints":[{"id":"v1","name":"View A"}]}""";

        HtmlPackager.ExportLayered(layers, new ExportOptions
        {
            Mode = OutputMode.DesktopPackage,
            OutputPath = p3dViewPath,
            ModelTitle = "Encrypted Plant",
            EncryptionPassword = password,
            FixedWorldOriginCad = lockedOrigin,
            LinkToSourceDwg = true,
            PreservedReviewJson = initialReview,
            PreservedReviewUpdatedAt = 1760000001000L,
            PreservedReviewPinsCount = 1,
            PreservedReviewViewpointsCount = 1,
            PreservedAppendedPackages = [new P3dViewAppendedPackage("Vendor_Skid", appendedBytes)],
            OpenAfterExport = false
        });

        P3dViewOpenResult beforeOpen = P3dViewContainer.OpenFull(p3dViewPath, password);
        string hostChunkHashBefore = Convert.ToHexString(SHA256.HashData(beforeOpen.Chunks[0]));
        string xref2ChunkHashBefore = Convert.ToHexString(SHA256.HashData(beforeOpen.Chunks[2]));
        P3dViewContainer.ZeroKey(beforeOpen.DerivedKey);

        // User A opens encrypted .p3dview in DesktopSessionHost
        using var hostA = new DesktopSessionHost(new DwgLinkRegistry(regPath));
        DesktopOpenOutcome openA = hostA.OpenFile(p3dViewPath, password);
        Assert.True(openA.Ok);
        Assert.True(openA.IsEncrypted);
        Assert.Equal(3, hostA.SourceLayers!.Count);

        // While User A's background refresh runs, Teammate B saves a FRESHER review to the shared-folder encrypted .p3dview!
        using (var hostB = new DesktopSessionHost(new DwgLinkRegistry(regPath)))
        {
            Assert.True(hostB.OpenFile(p3dViewPath, password).Ok);
            const string teammateReview = """{"version":2,"updatedAt":1760000099000,"reviewPins":[{"id":1,"title":"User A Pin"},{"id":2,"title":"Teammate B Fresh Clash"}],"viewpoints":[{"id":"v1","name":"View A"},{"id":"v2","name":"Teammate View"}]}""";
            DesktopSaveResult saveB = hostB.HandleSave(new DesktopSaveRequest
            {
                ReviewJson = teammateReview,
                ReviewUpdatedAt = 1760000099000L,
                ReviewPinsCount = 2,
                ReviewViewpointsCount = 2,
                SaveAs = false
            });
            Assert.True(saveB.Ok);
        }

        // Prepare fresh replacement for ONLY 1-PE-001 (with 3 pipes now, +50m distant pipe to prove origin stays locked!)
        var freshXref1 = BuildPipeLayer("XREF:1-PE-001:IDENTITY", "1-PE-001", xref1Dwg, false, t0.AddMinutes(5), 99, 65_000, 3, "PF");
        CompiledLayeredScene freshCompiled = HtmlPackager.CompileLayered([freshXref1], new ExportOptions
        {
            Mode = OutputMode.DesktopPackage,
            FixedWorldOriginCad = lockedOrigin,
            LinkToSourceDwg = true
        });
        string freshXref1Hash = Convert.ToHexString(SHA256.HashData(freshCompiled.AllChunks[0]));

        var runResult = new BackgroundRefreshRunResult
        {
            Ok = true,
            PlanKind = IncrementalRefreshPlanKind.IncrementalXrefsOnly,
            IsFullLayerSet = false,
            WorldOriginCad = [lockedOrigin.X, lockedOrigin.Y, lockedOrigin.Z],
            LayerReplacements = new Dictionary<string, (List<byte[]> Chunks, P3dViewSourceLayer Layer)>(StringComparer.OrdinalIgnoreCase)
            {
                ["XREF:1-PE-001:IDENTITY"] = (freshCompiled.AllChunks, freshCompiled.SourceLayers[0])
            },
            TotalComponents = freshCompiled.TotalComponents,
            TotalTriangles = freshCompiled.TotalTriangles
        };

        // Commit on User A with ZERO password prompt!
        DesktopRefreshApplyResult apply = hostA.ApplyBackgroundRefreshAtomic(runResult);
        Assert.True(apply.Ok, apply.Message);
        Assert.NotEqual(openA.ExportId, apply.NewExportId);

        // Verify disk file: still AES-256 encrypted, opens with same password, 0.0 mm origin drift,
        // unchanged Host & 2-P-001 chunks preserved bit-for-bit, 1-PE-001 updated,
        // Appended .p3dweb preserved bit-for-bit, AND Teammate B's fresher review survived!
        P3dViewOpenResult afterOpen = P3dViewContainer.OpenFull(p3dViewPath, password);
        try
        {
            Assert.True(afterOpen.Manifest.Encrypted);
            Assert.Equal(3, afterOpen.Chunks.Count);
            Assert.Equal(hostChunkHashBefore, Convert.ToHexString(SHA256.HashData(afterOpen.Chunks[0])));
            Assert.Equal(freshXref1Hash, Convert.ToHexString(SHA256.HashData(afterOpen.Chunks[1])));
            Assert.Equal(xref2ChunkHashBefore, Convert.ToHexString(SHA256.HashData(afterOpen.Chunks[2])));
            Assert.Equal(6, afterOpen.Manifest.TotalComponents); // 1 + 3 + 2

            Assert.NotNull(afterOpen.Manifest.WorldOriginCad);
            Assert.Equal([lockedOrigin.X, lockedOrigin.Y, lockedOrigin.Z], afterOpen.Manifest.WorldOriginCad!);
            Assert.Contains("Teammate B Fresh Clash", afterOpen.ReviewJson);
            Assert.Contains("Teammate View", afterOpen.ReviewJson);
            Assert.Equal(2, afterOpen.Manifest.ReviewPinsCount);
            Assert.Equal(2, afterOpen.Manifest.ReviewViewpointsCount);

            Assert.Single(afterOpen.AppendedPackages);
            Assert.Equal("Vendor_Skid", afterOpen.AppendedPackages[0].Title);
            Assert.Equal(expectedAppendedHash, Convert.ToHexString(SHA256.HashData(afterOpen.AppendedPackages[0].PayloadBytes)));
        }
        finally
        {
            P3dViewContainer.ZeroKey(afterOpen.DerivedKey);
        }

        // Verify clean abort if file on disk was re-encrypted with a DIFFERENT key (different password)
        using var hostC = new DesktopSessionHost(new DwgLinkRegistry(regPath));
        Assert.True(hostC.OpenFile(p3dViewPath, password).Ok);
        P3dViewContainer.Write(p3dViewPath, new P3dViewWriteInput
        {
            ExportId = hostC.ExportId,
            ModelTitle = "ReEncrypted",
            Chunks = afterOpen.Chunks,
            ReviewJson = """{"version":2,"updatedAt":1999999999000,"reviewPins":[{"id":99}],"viewpoints":[]}""",
            ReviewUpdatedAt = 1999999999000L,
            ReviewPinsCount = 1,
            SourceLayers = afterOpen.Manifest.SourceLayers
        }, password: "CompletelyDifferentPassword!");

        DesktopRefreshApplyResult abortRes = hostC.ApplyBackgroundRefreshAtomic(runResult);
        Assert.False(abortRes.Ok);
        Assert.Contains("different key", abortRes.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(OutputMode.SingleHtml)]
    [InlineData(OutputMode.ChunkedFolder)]
    public void DesktopSessionHost_ApplyBackgroundRefreshAtomic_LegacyHtml_PreservesReviews_Appended_SourceLink_SourceLayers_AndOrigin(OutputMode mode)
    {
        DateTime t0 = new(2026, 10, 6, 14, 0, 0, DateTimeKind.Utc);
        string cadDir = Path.Combine(_tempDir, $"HtmlCad_{mode}");
        string masterDwg = CreateDummyFile(cadDir, "Master.dwg", "HM-V1", t0);
        string xref1Dwg = CreateDummyFile(cadDir, Path.Combine("Area_1", "1-PE-001.dwg"), "HX1-V1", t0);
        string xref2Dwg = CreateDummyFile(cadDir, Path.Combine("Area_2", "2-P-001.dwg"), "HX2-V1", t0);

        Vec3d lockedOrigin = new(40_000.0, 25_000.0, 2_000.0);
        string outTarget = mode == OutputMode.SingleHtml
            ? Path.Combine(_tempDir, "LayeredSingle.html")
            : Path.Combine(_tempDir, "LayeredChunkedFolder");

        var layers = new List<LayeredRawScene>
        {
            BuildPipeLayer("HOST", "Master", masterDwg, true, t0, 5, 40_000, 1, "HM"),
            BuildPipeLayer("XREF:1-PE-001:IDENTITY", "1-PE-001", xref1Dwg, false, t0, 6, 43_000, 2, "HP"),
            BuildPipeLayer("XREF:2-P-001:IDENTITY", "2-P-001", xref2Dwg, false, t0, 6, 46_000, 2, "HQ")
        };

        byte[] appBytes = CreateSingleChunkAppendedPackage("Appended_Rack", lockedOrigin);
        string appHash = Convert.ToHexString(SHA256.HashData(appBytes));
        const string initialReview = """{"version":2,"updatedAt":1761000001000,"reviewPins":[{"id":1,"title":"HTML Pin"}],"viewpoints":[{"id":"vp1","name":"HTML View"}]}""";

        ExportResult exp = HtmlPackager.ExportLayered(layers, new ExportOptions
        {
            Mode = mode,
            OutputPath = outTarget,
            ModelTitle = "Legacy HTML Layered",
            FixedWorldOriginCad = lockedOrigin,
            LinkToSourceDwg = true,
            PreservedReviewJson = initialReview,
            PreservedReviewUpdatedAt = 1761000001000L,
            PreservedReviewPinsCount = 1,
            PreservedReviewViewpointsCount = 1,
            PreservedAppendedPackages = [new P3dViewAppendedPackage("Appended_Rack", appBytes)],
            OpenAfterExport = false
        });

        string htmlPath = exp.MainOutputPath;
        using var host = new DesktopSessionHost(new DwgLinkRegistry(Path.Combine(_tempDir, $"reg_{mode}.json")));
        DesktopOpenOutcome opened = host.OpenFile(htmlPath);
        Assert.True(opened.Ok);
        Assert.Equal(DesktopFileKind.LegacyHtml, opened.FileKind);
        Assert.NotNull(host.SourceLayers);
        Assert.Equal(3, host.SourceLayers!.Count);

        string unchangedHostHash = Convert.ToHexString(SHA256.HashData(host.GetSnapshot().Chunks[0]));
        string unchangedXref2Hash = Convert.ToHexString(SHA256.HashData(host.GetSnapshot().Chunks[2]));

        // Simulate incremental replacement of ONLY 1-PE-001
        var freshXref1 = BuildPipeLayer("XREF:1-PE-001:IDENTITY", "1-PE-001", xref1Dwg, false, t0.AddMinutes(10), 120, 43_000, 4, "HP2");
        CompiledLayeredScene freshCompiled = HtmlPackager.CompileLayered([freshXref1], new ExportOptions
        {
            Mode = mode,
            FixedWorldOriginCad = lockedOrigin,
            LinkToSourceDwg = true
        });
        string freshHash = Convert.ToHexString(SHA256.HashData(freshCompiled.AllChunks[0]));

        DesktopRefreshApplyResult apply = host.ApplyBackgroundRefreshAtomic(new BackgroundRefreshRunResult
        {
            Ok = true,
            PlanKind = IncrementalRefreshPlanKind.IncrementalXrefsOnly,
            IsFullLayerSet = false,
            WorldOriginCad = [lockedOrigin.X, lockedOrigin.Y, lockedOrigin.Z],
            LayerReplacements = new Dictionary<string, (List<byte[]> Chunks, P3dViewSourceLayer Layer)>(StringComparer.OrdinalIgnoreCase)
            {
                ["XREF:1-PE-001:IDENTITY"] = (freshCompiled.AllChunks, freshCompiled.SourceLayers[0])
            },
            TotalComponents = freshCompiled.TotalComponents,
            TotalTriangles = freshCompiled.TotalTriangles
        });
        Assert.True(apply.Ok, apply.Message);

        // Re-extract refreshed HTML from disk and verify full preservation
        P3dViewOpenResult reloaded = P3dViewContainer.ExtractFromLegacyHtml(htmlPath);
        Assert.Equal(mode == OutputMode.ChunkedFolder ? "html-chunked" : "html-single", reloaded.SourceFormat);
        Assert.Equal(3, reloaded.Chunks.Count);
        Assert.Equal(unchangedHostHash, Convert.ToHexString(SHA256.HashData(reloaded.Chunks[0])));
        Assert.Equal(freshHash, Convert.ToHexString(SHA256.HashData(reloaded.Chunks[1])));
        Assert.Equal(unchangedXref2Hash, Convert.ToHexString(SHA256.HashData(reloaded.Chunks[2])));
        Assert.NotNull(reloaded.Manifest.SourceLayers);
        Assert.Equal(3, reloaded.Manifest.SourceLayers!.Count);
        Assert.NotNull(reloaded.Manifest.SourceLink);
        Assert.Equal(masterDwg, reloaded.Manifest.SourceLink!.MasterDwg!.Path, ignoreCase: true);
        Assert.NotNull(reloaded.Manifest.WorldOriginCad);
        Assert.Equal([lockedOrigin.X, lockedOrigin.Y, lockedOrigin.Z], reloaded.Manifest.WorldOriginCad!);
        Assert.Contains("HTML Pin", reloaded.ReviewJson);
        Assert.Contains("HTML View", reloaded.ReviewJson);
        Assert.Single(reloaded.AppendedPackages);
        Assert.Equal("Appended_Rack", reloaded.AppendedPackages[0].Title);
        Assert.Equal(appHash, Convert.ToHexString(SHA256.HashData(reloaded.AppendedPackages[0].PayloadBytes)));
    }

    // =========================================================================
    // 4. Multi-Layer Viewer JS Headless Chrome E2E Test
    // =========================================================================

    [Fact]
    public async Task ViewerMultiLayer_HeadlessChromeE2E_PreservesPerLayerTitles_Fallback_AppendedOverride_AndHandlePinRemap()
    {
        string[] browserCandidates =
        [
            @"C:\Program Files\Google\Chrome\Application\chrome.exe",
            @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
            @"C:\Program Files\Microsoft\Edge\Application\msedge.exe"
        ];
        string? browserExe = browserCandidates.FirstOrDefault(File.Exists);
        if (browserExe is null)
            return; // Skip gracefully when no Chromium/Edge binary is installed

        Vec3d lockedOrigin = new(10_000, 20_000, 3_000);
        DateTime t0 = new(2026, 10, 12, 8, 0, 0, DateTimeKind.Utc);

        // Layer 0: Master (1 component, Handle="M_01")
        // Layer 1: 1-PE-001 (multi-chunk! forced via small ChunkMaxBytes + unique mesh batches -> HeaderAndCore + Continuation chunks,
        //          components include Handle="PE_SHIFTED" and Handle="SHARED_DEL" to verify cross-layer non-theft)
        // Layer 2: Grade (1 component, Handle="GR_01")
        var masterLayer = BuildPipeLayer("HOST", "Master", @"C:\Proj\Master.dwg", true, t0, 100, 10_000, 1, "M_");
        masterLayer.RawScene.Components[0].Properties["Handle"] = "M_01";

        var peLayer = BuildPipeLayer("XREF:1-PE-001:IDENTITY", "1-PE-001", @"C:\Proj\Area_1\1-PE-001.dwg", false, t0, 200, 15_000, 3, "PE_");
        peLayer.RawScene.Components[0].Properties["Handle"] = "PE_NEW_00";
        peLayer.RawScene.Components[1].Properties["Handle"] = "PE_SHIFTED";
        peLayer.RawScene.Components[2].Properties["Handle"] = "SHARED_DEL";

        var gradeLayer = BuildPipeLayer("XREF:Grade:IDENTITY", "Grade", @"C:\Proj\Grade.dwg", false, t0, 150, 25_000, 1, "GR_");
        gradeLayer.RawScene.Components[0].Properties["Handle"] = "GR_01";

        byte[] appendedAreaBytes = CreateSingleChunkAppendedPackage("OriginalInternalAreaTitle", lockedOrigin);

        // Build Multi-Layer SingleHtml where boot.modelTitle = "OverallPlantTitle"
        // (MUST NOT clobber chunk 0's header.modelTitle = "Master"!)
        string htmlPath = Path.Combine(_tempDir, "multilayer_viewer_e2e.html");
        const string embeddedReview = """
        {
          "version": 2,
          "updatedAt": 1762000001000,
          "viewpoints": [],
          "reviewPins": [
            {
              "id": 1,
              "title": "Pin on Master",
              "severity": "Info",
              "author": "QA",
              "note": "Remap to Master M_01",
              "compId": 99,
              "cadHandle": "M_01",
              "sourceModel": "Master",
              "pointGl": [1.0, 0.0, 0.0],
              "redlines": []
            },
            {
              "id": 2,
              "title": "Pin on 1-PE-001 shifted",
              "severity": "Warning",
              "author": "QA",
              "note": "Remap across layers to 1-PE-001 PE_SHIFTED",
              "compId": 1,
              "cadHandle": "PE_SHIFTED",
              "sourceModel": "1-PE-001",
              "pointGl": [7.0, 0.0, 0.0],
              "redlines": []
            },
            {
              "id": 3,
              "title": "Deleted Master handle must not steal 1-PE-001",
              "severity": "Clash",
              "author": "QA",
              "note": "SHARED_DEL deleted from Master; exists in 1-PE-001 -> must NOT steal",
              "compId": 1,
              "cadHandle": "SHARED_DEL",
              "sourceModel": "Master",
              "pointGl": [2.25, 1.5, -0.75],
              "redlines": []
            }
          ]
        }
        """;

        HtmlPackager.ExportLayered([masterLayer, peLayer, gradeLayer], new ExportOptions
        {
            Mode = OutputMode.SingleHtml,
            OutputPath = htmlPath,
            ModelTitle = "OverallPlantTitle",
            FixedWorldOriginCad = lockedOrigin,
            LinkToSourceDwg = true,
            PreservedReviewJson = embeddedReview,
            PreservedReviewUpdatedAt = 1762000001000L,
            PreservedReviewPinsCount = 3,
            PreservedAppendedPackages = [new P3dViewAppendedPackage("ExplicitAppendedOverride", appendedAreaBytes)],
            OpenAfterExport = false
        });

        // Also build a tiny empty-header-title chunk (header.modelTitle = "") to verify fallbackOnly in-browser
        var emptyTitleRaw = new RawSceneData { ModelTitle = "", SourceUnit = DrawingUnit.Millimeters, MetersPerUnit = 0.001 };
        var emptyComp = new ComponentRecord { CompId = 1, SourceModel = "", Category = "Piping", PartType = "Pipe" };
        emptyComp.Properties["Handle"] = "FB_01";
        emptyTitleRaw.Components.Add(emptyComp);
        emptyTitleRaw.Pipes.Add(new ParametricPipeRecord
        {
            CompId = 1,
            StartCad = lockedOrigin,
            EndCad = new Vec3d(lockedOrigin.X + 1000, lockedOrigin.Y, lockedOrigin.Z),
            OuterRadiusCad = 100
        });
        byte[] emptyTitleChunk = P3dwSerializer.WriteFullPackage(
            SceneCompiler.Compile(emptyTitleRaw, new ExportOptions { FixedWorldOriginCad = lockedOrigin }));
        string emptyTitleB64 = Convert.ToBase64String(emptyTitleChunk);

        string html = File.ReadAllText(htmlPath, Encoding.UTF8);
        string verifyScript = $$"""
        <script>
        (async function runMultiLayerE2E() {
          const deadline = Date.now() + 12000;
          while ((!window.P3D || !window.P3D.app || !window.P3D.app.ui || window.P3D.app.store.models.length < 4 || window.P3D.app.ui.reviewPins.length < 3) && Date.now() < deadline) {
            await new Promise(r => setTimeout(r, 50));
          }
          try {
            const { store, ui, sceneMgr } = window.P3D.app;

            // 1) Verify per-layer header.modelTitle preserved & appended .p3dweb override intact
            const titles = store.models.map(m => m.title);
            const expectedTitles = ["Master", "1-PE-001", "Grade", "ExplicitAppendedOverride"];
            if (JSON.stringify(titles) !== JSON.stringify(expectedTitles)) {
              throw new Error("Unexpected model titles: " + JSON.stringify(titles));
            }

            // 2) Verify strict [0, 0, 0] offsetGl (no -0) across all same-origin layers
            for (const m of store.models) {
              for (let k = 0; k < 3; k++) {
                if (!Object.is(m.offsetGl[k], 0)) {
                  throw new Error("Non-zero or -0 offsetGl on " + m.title + ": " + JSON.stringify(m.offsetGl));
                }
              }
            }

            // 3) Verify fallbackOnly applies fallback title ONLY when header.modelTitle is empty
            const fallbackStore = new window.P3D.ModelStore();
            const dFallback = await fallbackStore.loadBase64Chunk("{{emptyTitleB64}}", "FallbackBootTitle", { fallbackOnly: true });
            if (!dFallback.model || dFallback.model.title !== "FallbackBootTitle") {
              throw new Error("Fallback title failed: " + JSON.stringify(dFallback.model && dFallback.model.title));
            }

            // 4) Verify Handle-based Pin remapping across multi-layer chunks
            const byId = (id) => ui.reviewPins.find(p => p.id === id);
            const p1 = byId(1);
            const p2 = byId(2);
            const p3 = byId(3);

            // Global compIds: Master=1 (M_01), 1-PE-001=2 (PE_NEW_00), 3 (PE_SHIFTED), 4 (SHARED_DEL), Grade=5 (GR_01)
            if (!p1 || p1.compId !== 1) {
              throw new Error("Pin 1 failed Master remap: " + JSON.stringify(p1));
            }
            if (!p2 || p2.compId !== 3) {
              throw new Error("Pin 2 failed 1-PE-001 remap (expected compId=3): " + JSON.stringify(p2));
            }
            ui.activateReviewPin(2);
            const sel = Array.from(sceneMgr.selectedCompIds);
            if (sel.length !== 1 || sel[0] !== 3) {
              throw new Error("Activating Pin 2 selected wrong compId: " + JSON.stringify(sel));
            }
            if (!p3 || p3.compId !== 0) {
              throw new Error("Pin 3 stole cross-layer SHARED_DEL component: compId=" + (p3 && p3.compId));
            }

            document.title = "MULTILAYER_E2E_PASS";
          } catch (err) {
            document.title = "MULTILAYER_E2E_FAIL:" + (err && err.message ? err.message : String(err));
          }
        })();
        </script>
        """;

        int bodyEnd = html.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
        Assert.True(bodyEnd > 0);
        html = html.Insert(bodyEnd, verifyScript);
        File.WriteAllText(htmlPath, html, Encoding.UTF8);

        string profileDir = Path.Combine(_tempDir, "chrome_profile_multilayer");
        var psi = new ProcessStartInfo
        {
            FileName = browserExe,
            Arguments = $"--headless=new --use-gl=angle --use-angle=swiftshader --enable-unsafe-swiftshader --window-size=1280,800 --allow-file-access-from-files --user-data-dir=\"{profileDir}\" --virtual-time-budget=12000 --dump-dom \"{new Uri(htmlPath).AbsoluteUri}\"",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        using var proc = Process.Start(psi)!;
        Task<string> outTask = proc.StandardOutput.ReadToEndAsync();
        Task<string> errTask = proc.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            await proc.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { /* ignore */ }
            throw new TimeoutException("Headless Chrome timed out during multi-layer viewer E2E test.");
        }

        string domOut = await outTask;
        string errOut = await errTask;
        int titleStart = domOut.IndexOf("<title>", StringComparison.OrdinalIgnoreCase);
        int titleEnd = titleStart >= 0 ? domOut.IndexOf("</title>", titleStart, StringComparison.OrdinalIgnoreCase) : -1;
        string titleTag = (titleStart >= 0 && titleEnd > titleStart)
            ? domOut[titleStart..(titleEnd + 8)]
            : $"NO_TITLE (len={domOut.Length}, err={errOut})";

        Assert.Contains("MULTILAYER_E2E_PASS", titleTag);
    }

    // =========================================================================
    // 5. Static Safety & Registration Guard Tests
    // =========================================================================

    [Fact]
    public void StaticGuards_HeadlessCommandRegistered_ShadowReaderStrictlyReadOnly_ZeroForbiddenPluginApis_AndNoBrokenFormatStrings()
    {
        string repoRoot = GetRepoRoot();

        // 1) scripts\PackageContents.xml registers P3D2HTMLHEADLESS for BOTH AutoCAD 2026 (R25.1) and 2027 (R26.0)
        string pkgXml = File.ReadAllText(Path.Combine(repoRoot, "scripts", "PackageContents.xml"), Encoding.UTF8);
        int headlessCmdCount = Regex.Matches(pkgXml, @"Local=""P3D2HTMLHEADLESS""\s+Global=""P3D2HTMLHEADLESS""").Count;
        Assert.Equal(2, headlessCmdCount);
        Assert.Contains(@"SeriesMin=""R25.1""", pkgXml);
        Assert.Contains(@"SeriesMin=""R26.0""", pkgXml);

        // 2) ShadowPipingDcfReader strictly read-only (SQLITE_OPEN_READONLY, SELECT only, closes native handle in finally)
        string shadowReaderPath = Path.Combine(repoRoot, "src", "Plant3DtoHTML.Plugin", "Extraction", "ShadowPipingDcfReader.cs");
        Assert.True(File.Exists(shadowReaderPath));
        string shadowReaderCs = File.ReadAllText(shadowReaderPath, Encoding.UTF8);
        Assert.Contains("SqliteOpenReadOnly = 0x00000001", shadowReaderCs);
        Assert.Contains("mode=ro&immutable=1", shadowReaderCs);
        Assert.Contains("CloseV2(db)", shadowReaderCs);
        Assert.DoesNotContain("SQLITE_OPEN_READWRITE", shadowReaderCs, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SQLITE_OPEN_CREATE", shadowReaderCs, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotMatch(new Regex(@"\b(INSERT\s+INTO|UPDATE\s+\w+\s+SET|DELETE\s+FROM|CREATE\s+TABLE|DROP\s+TABLE|ALTER\s+TABLE)\b", RegexOptions.IgnoreCase), shadowReaderCs);

        // 3) HeadlessRefreshCommand strictly uses accoremgd/acdbmgd (zero GUI/WPF references)
        string headlessCmdCs = File.ReadAllText(Path.Combine(repoRoot, "src", "Plant3DtoHTML.Plugin", "Links", "HeadlessRefreshCommand.cs"), Encoding.UTF8);
        Assert.Contains("P3D2HTMLHEADLESS", File.ReadAllText(Path.Combine(repoRoot, "src", "Plant3DtoHTML.Core", "Links", "DwgLinkModels.cs"), Encoding.UTF8));
        Assert.Contains("HeadlessRefreshJobSpec.CommandName", headlessCmdCs);
        Assert.DoesNotContain("Autodesk.Windows", headlessCmdCs);
        Assert.DoesNotContain("System.Windows", headlessCmdCs);
        Assert.DoesNotContain("DocumentCollectionExtension", headlessCmdCs);

        // 4) Zero forbidden Plant 3D DB mutation APIs anywhere across src\Plant3DtoHTML.Plugin\**\*.cs
        string pluginRoot = Path.Combine(repoRoot, "src", "Plant3DtoHTML.Plugin");
        string[] pluginCsFiles = Directory.GetFiles(pluginRoot, "*.cs", SearchOption.AllDirectories)
            .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) &&
                        !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        Assert.NotEmpty(pluginCsFiles);

        string[] forbiddenTokens =
        [
            "EnlistDrawing",
            "UnenlistDrawing",
            "OpenMode.ForWrite",
            "BeginSave",
            "SaveComplete",
            "AcceptChanges",
            "SaveAs"
        ];
        foreach (string file in pluginCsFiles)
        {
            string text = File.ReadAllText(file, Encoding.UTF8);
            foreach (string token in forbiddenTokens)
            {
                Assert.False(
                    Regex.IsMatch(text, $@"\b{Regex.Escape(token)}\b", RegexOptions.CultureInvariant),
                    $"Forbidden Plant 3D DB mutation API '{token}' found in {Path.GetRelativePath(repoRoot, file)}");
            }
        }

        // 5) BackgroundAcCoreRefreshRunner hard zero-touch invariants & no broken :0.1 format strings
        string runnerCs = File.ReadAllText(Path.Combine(repoRoot, "src", "Plant3DtoHTML.Core", "Links", "BackgroundAcCoreRefreshRunner.cs"), Encoding.UTF8);
        Assert.Contains("AssertPathsStrictlyInsideShadowRoot(", runnerCs);
        Assert.Contains("FileShare.ReadWrite | FileShare.Delete", runnerCs);
        Assert.Contains("FileAttributes.ReadOnly", runnerCs);
        Assert.Contains("Project.xml", runnerCs);
        Assert.Contains("ProcessPriorityClass.BelowNormal", runnerCs);
        Assert.Contains("entireProcessTree: true", runnerCs);
        Assert.Contains("DeleteShadowDirectory(shadowJobDir)", runnerCs);
        Assert.DoesNotMatch(new Regex(@":0\.[1-9]", RegexOptions.CultureInvariant), runnerCs);

        string mainWinCs = File.ReadAllText(Path.Combine(repoRoot, "src", "Plant3DtoHTML.Desktop", "MainWindow.xaml.cs"), Encoding.UTF8);
        Assert.DoesNotMatch(new Regex(@":0\.[1-9]", RegexOptions.CultureInvariant), mainWinCs);
        Assert.Contains("BtnCancelRefresh", mainWinCs);
        Assert.Contains("BackgroundAcCoreRefreshRunner.RunAsync", mainWinCs);
    }
}
