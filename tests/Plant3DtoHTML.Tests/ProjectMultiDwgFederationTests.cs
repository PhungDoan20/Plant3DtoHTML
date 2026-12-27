using System.Diagnostics;
using System.Globalization;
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

public sealed class ProjectMultiDwgFederationTests : IDisposable
{
    private readonly string _tempDir;

    public ProjectMultiDwgFederationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "P3D_FedTests_" + Guid.NewGuid().ToString("N"));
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

    private static RawMesh CreateUnitCubeMeshCad(double halfSizeCad, Vec3d offsetCad)
    {
        float hs = (float)halfSizeCad;
        float ox = (float)offsetCad.X;
        float oy = (float)offsetCad.Y;
        float oz = (float)offsetCad.Z;

        float[] pos =
        [
            ox - hs, oy - hs, oz - hs,
            ox + hs, oy - hs, oz - hs,
            ox + hs, oy + hs, oz - hs,
            ox - hs, oy + hs, oz - hs,
            ox - hs, oy - hs, oz + hs,
            ox + hs, oy - hs, oz + hs,
            ox + hs, oy + hs, oz + hs,
            ox - hs, oy + hs, oz + hs
        ];

        int[] idx =
        [
            0, 2, 1, 0, 3, 2,
            4, 5, 6, 4, 6, 7,
            0, 1, 5, 0, 5, 4,
            2, 3, 7, 2, 7, 6,
            1, 2, 6, 1, 6, 5,
            3, 0, 4, 3, 4, 7
        ];

        return new RawMesh
        {
            Positions = pos,
            Indices = idx
        };
    }

    private static (LayeredStagingEntry Entry, byte[] ChunkBytes, double[] LocalOriginCad) BuildIndependentFederatedLayer(
        string dwgPath,
        string sourceName,
        DrawingUnit unit,
        Vec3d baseCadPoint,
        DateTime lastWriteUtc,
        long fileSizeBytes,
        int pipeCount = 2,
        bool includeInstanceAndBatch = false)
    {
        double mpu = CoordinateConverter.GetMetersPerUnit(unit);
        var raw = new RawSceneData
        {
            ModelTitle = sourceName,
            SourceUnit = unit,
            MetersPerUnit = mpu
        };

        double pipeStep = unit == DrawingUnit.Inches ? 40.0 : 1000.0;
        double pipeLen = unit == DrawingUnit.Inches ? 60.0 : 1500.0;
        double pipeRad = unit == DrawingUnit.Inches ? 4.0 : 100.0;

        int nextId = 1;
        for (int i = 0; i < pipeCount; i++)
        {
            int cid = nextId++;
            var comp = new ComponentRecord
            {
                CompId = cid,
                SourceModel = sourceName,
                Category = "Piping",
                LineNumber = $"100-{sourceName}-{cid:D2}",
                Size = unit == DrawingUnit.Inches ? "8\"" : "200",
                Spec = "CS150",
                Service = "Process",
                PartType = "Pipe",
                Tag = $"{sourceName}-P{cid}"
            };
            comp.Properties["Handle"] = $"{sourceName}_H{cid:X2}";
            raw.Components.Add(comp);

            Vec3d p0 = new(baseCadPoint.X + i * pipeStep, baseCadPoint.Y, baseCadPoint.Z);
            Vec3d p1 = new(p0.X + pipeLen, p0.Y, p0.Z);
            raw.Pipes.Add(new ParametricPipeRecord
            {
                CompId = cid,
                StartCad = p0,
                EndCad = p1,
                OuterRadiusCad = pipeRad,
                InsulationRadiusCad = pipeRad * 1.4
            });
        }

        if (includeInstanceAndBatch)
        {
            double boxHalf = unit == DrawingUnit.Inches ? 6.0 : 150.0;
            RawMesh localProtoMesh = CreateUnitCubeMeshCad(boxHalf, Vec3d.Zero);

            // Six instanced valves (> maxFoldInstances=4) sharing ExplicitPrototypeKey so SceneCompiler emits real Prototype + Instances
            for (int v = 0; v < 6; v++)
            {
                int cid = nextId++;
                double tx = baseCadPoint.X + (v + 1) * pipeStep * 2.0;
                double ty = baseCadPoint.Y + pipeStep;
                double tz = baseCadPoint.Z + pipeStep * 0.5;
                var valve = new ComponentRecord
                {
                    CompId = cid,
                    SourceModel = sourceName,
                    Category = "Valves",
                    LineNumber = $"100-{sourceName}-V",
                    PartType = "GateValve",
                    Tag = $"{sourceName}-V{v + 1}"
                };
                valve.Properties["Handle"] = $"{sourceName}_V{v + 1}";
                raw.Components.Add(valve);
                raw.PartGeometries.Add(new CandidatePartGeometry
                {
                    CompId = cid,
                    ExplicitPrototypeKey = $"VALVE_PROTO_{sourceName}",
                    MeshCad = localProtoMesh,
                    TransformCadRowMajor4x4 =
                    [
                        1, 0, 0, tx,
                        0, 1, 0, ty,
                        0, 0, 1, tz,
                        0, 0, 0, 1
                    ]
                });
            }

            // One unique batched solid mesh (no transform / unique geometry)
            int batchCid = nextId++;
            Vec3d batchCenter = new(baseCadPoint.X + pipeStep * 3.0, baseCadPoint.Y - pipeStep, baseCadPoint.Z);
            var equip = new ComponentRecord
            {
                CompId = batchCid,
                SourceModel = sourceName,
                Category = "Equipment",
                LineNumber = "Equipment",
                PartType = "Pump",
                Tag = $"{sourceName}-EQ1"
            };
            equip.Properties["Handle"] = $"{sourceName}_EQ1";
            raw.Components.Add(equip);
            raw.PartGeometries.Add(new CandidatePartGeometry
            {
                CompId = batchCid,
                ExplicitPrototypeKey = null,
                MeshCad = CreateUnitCubeMeshCad(boxHalf * 1.5, batchCenter),
                TransformCadRowMajor4x4 = null
            });
        }

        // Compile around this DWG's OWN local origin (just like ExtractDwgBatchAsync parallel workers!)
        CompiledScene compiled = SceneCompiler.Compile(raw, new ExportOptions
        {
            Mode = OutputMode.DesktopPackage,
            ModelTitle = sourceName,
            FixedWorldOriginCad = null,
            EnableInstancing = true,
            IncludeInsulation = true
        });
        byte[] chunk = P3dwSerializer.WriteFullPackage(compiled);

        string layerKey = IncrementalRefreshPlanner.BuildFederatedLayerKey(dwgPath);
        var layer = new P3dViewSourceLayer
        {
            LayerKey = layerKey,
            SourceName = sourceName,
            SourceDwgPath = dwgPath,
            IsHost = false,
            LastWriteUtc = lastWriteUtc,
            FileSizeBytes = fileSizeBytes,
            FirstChunkIndex = 0,
            ChunkCount = 1,
            ComponentCount = compiled.Components.Count,
            TriangleCount = compiled.TotalTriangles
        };

        var entry = new LayeredStagingEntry
        {
            Layer = layer,
            Reused = false,
            Chunks = [chunk]
        };

        return (entry, chunk, [compiled.WorldOriginCad.X, compiled.WorldOriginCad.Y, compiled.WorldOriginCad.Z]);
    }

    private static byte[] CreateAppendedAreaPackage(string title, Vec3d lockedOriginCad)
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
            Tag = "V-701"
        };
        comp.Properties["Handle"] = "APP701";
        raw.Components.Add(comp);
        raw.Pipes.Add(new ParametricPipeRecord
        {
            CompId = 1,
            StartCad = new Vec3d(lockedOriginCad.X + 2000, lockedOriginCad.Y, lockedOriginCad.Z),
            EndCad = new Vec3d(lockedOriginCad.X + 4500, lockedOriginCad.Y, lockedOriginCad.Z),
            OuterRadiusCad = 250.0
        });
        CompiledScene compiled = SceneCompiler.Compile(raw, new ExportOptions
        {
            FixedWorldOriginCad = lockedOriginCad,
            ModelTitle = title
        });
        return P3dwSerializer.WriteFullPackage(compiled);
    }

    // =========================================================================
    // 1. BuildFederatedLayerKey Determinism & Same-Filename Collision Safety
    // =========================================================================

    [Fact]
    public void BuildFederatedLayerKey_IsDeterministic_NormalizesPaths_AndPreventsSameFilenameCollision()
    {
        string pathArea1 = Path.Combine(_tempDir, "ProjectA", "Area_1", "Piping.dwg");
        string pathArea2 = Path.Combine(_tempDir, "ProjectA", "Area_2", "Piping.dwg");
        string pathArea1AltCase = Path.Combine(_tempDir, "projecta", "AREA_1", ".", "PIPING.DWG");

        string key1 = IncrementalRefreshPlanner.BuildFederatedLayerKey(pathArea1);
        string key2 = IncrementalRefreshPlanner.BuildFederatedLayerKey(pathArea2);
        string key1Repeat = IncrementalRefreshPlanner.BuildFederatedLayerKey(pathArea1);
        string key1Alt = IncrementalRefreshPlanner.BuildFederatedLayerKey(pathArea1AltCase);

        Assert.StartsWith("DWG:Piping:", key1, StringComparison.Ordinal);
        Assert.StartsWith("DWG:Piping:", key2, StringComparison.Ordinal);
        Assert.Matches(@"^DWG:Piping:[0-9A-F]{8}$", key1);
        Assert.Matches(@"^DWG:Piping:[0-9A-F]{8}$", key2);

        // Same filename in different folders MUST produce distinct layer keys
        Assert.NotEqual(key1, key2);

        // Determinism + Windows case/relative normalization
        Assert.Equal(key1, key1Repeat);
        if (OperatingSystem.IsWindows())
            Assert.Equal(key1.ToUpperInvariant(), key1Alt.ToUpperInvariant());

        // IsFederatedLayer predicate
        Assert.True(IncrementalRefreshPlanner.IsFederatedLayer(new P3dViewSourceLayer { LayerKey = key1, IsHost = false }));
        Assert.False(IncrementalRefreshPlanner.IsFederatedLayer(new P3dViewSourceLayer { LayerKey = key1, IsHost = true }));
        Assert.False(IncrementalRefreshPlanner.IsFederatedLayer(new P3dViewSourceLayer { LayerKey = "HOST", IsHost = true }));
        Assert.False(IncrementalRefreshPlanner.IsFederatedLayer(new P3dViewSourceLayer { LayerKey = "XREF:Piping:IDENTITY", IsHost = false }));
    }

    // =========================================================================
    // 2. Pure Federated IncrementalRefreshPlanner + DwgLinkTracker + Registry
    // =========================================================================

    [Fact]
    public void PureFederatedModel_IncrementalRefreshPlanner_LinkTracker_AndRegistry_WorkWithNullMasterDwg()
    {
        DateTime t0 = new(2026, 11, 1, 9, 0, 0, DateTimeKind.Utc);
        string projDir = Path.Combine(_tempDir, "FedPlannerProj", "Plant_3D_Models");

        string dwg1 = CreateDummyFile(projDir, Path.Combine("Area_1", "1-PE-001.dwg"), "DWG1-V1", t0);
        string dwg2 = CreateDummyFile(projDir, Path.Combine("Area_2", "2-P-001.dwg"), "DWG2-V1", t0);
        string dwg3 = CreateDummyFile(projDir, "Grade.dwg", "DWG3-V1", t0);

        DwgFileStamp s1 = DwgLinkTracker.CaptureFileStamp(dwg1, "1-PE-001.dwg", isXref: true);
        DwgFileStamp s2 = DwgLinkTracker.CaptureFileStamp(dwg2, "2-P-001.dwg", isXref: true);
        DwgFileStamp s3 = DwgLinkTracker.CaptureFileStamp(dwg3, "Grade.dwg", isXref: true);

        var sourceLayers = new List<P3dViewSourceLayer>
        {
            new()
            {
                LayerKey = IncrementalRefreshPlanner.BuildFederatedLayerKey(dwg1),
                SourceName = "1-PE-001",
                SourceDwgPath = dwg1,
                IsHost = false,
                LastWriteUtc = s1.LastWriteUtc,
                FileSizeBytes = s1.FileSizeBytes,
                FirstChunkIndex = 0,
                ChunkCount = 1,
                ComponentCount = 120,
                TriangleCount = 4000
            },
            new()
            {
                LayerKey = IncrementalRefreshPlanner.BuildFederatedLayerKey(dwg2),
                SourceName = "2-P-001",
                SourceDwgPath = dwg2,
                IsHost = false,
                LastWriteUtc = s2.LastWriteUtc,
                FileSizeBytes = s2.FileSizeBytes,
                FirstChunkIndex = 1,
                ChunkCount = 1,
                ComponentCount = 85,
                TriangleCount = 2600
            },
            new()
            {
                LayerKey = IncrementalRefreshPlanner.BuildFederatedLayerKey(dwg3),
                SourceName = "Grade",
                SourceDwgPath = dwg3,
                IsHost = false,
                LastWriteUtc = s3.LastWriteUtc,
                FileSizeBytes = s3.FileSizeBytes,
                FirstChunkIndex = 2,
                ChunkCount = 1,
                ComponentCount = 15,
                TriangleCount = 300
            }
        };

        var sourceLink = new DwgSourceLinkMetadata
        {
            MasterDwg = null,
            IsFederated = true,
            Xrefs = [s1, s2, s3],
            ExportProfile = new DwgExportProfileSnapshot { IncludeXrefs = false },
            LastExportUtc = t0.ToString("O")
        };

        Assert.True(sourceLink.HasAnySourceLink());

        // 1) All 3 up to date
        IncrementalRefreshPlan upToDatePlan = IncrementalRefreshPlanner.PlanRefresh(sourceLayers, sourceLink);
        Assert.Equal(IncrementalRefreshPlanKind.UpToDate, upToDatePlan.Kind);
        Assert.False(upToDatePlan.RequiresWork);
        Assert.True(upToDatePlan.HasAccessibleSource);
        Assert.Null(upToDatePlan.MasterDwgPath);
        Assert.Equal(3, upToDatePlan.ReusableLayers.Count);

        DwgChangeCheckResult upToDateCheck = DwgLinkTracker.CheckLinkStatus(sourceLink);
        Assert.Equal(DwgFileChangeStatus.UpToDate, upToDateCheck.OverallStatus);
        Assert.True(upToDateCheck.HasAnyAccessibleSource);
        Assert.Contains("3 federated DWGs", upToDateCheck.SummaryText);
        Assert.Contains("Up to date", upToDateCheck.SummaryText);

        // 2) Modify ONLY 2-P-001.dwg -> IncrementalXrefsOnly with 1 modified + 2 reusable
        File.WriteAllText(dwg2, "DWG2-V2-UPDATED", Encoding.UTF8);
        File.SetLastWriteTimeUtc(dwg2, t0.AddMinutes(5));

        IncrementalRefreshPlan modPlan = IncrementalRefreshPlanner.PlanRefresh(sourceLayers, sourceLink);
        Assert.Equal(IncrementalRefreshPlanKind.IncrementalXrefsOnly, modPlan.Kind);
        Assert.True(modPlan.RequiresWork);
        Assert.Null(modPlan.MasterDwgPath);
        Assert.Single(modPlan.ModifiedLayers);
        Assert.Equal("2-P-001", modPlan.ModifiedLayers[0].SourceName);
        Assert.Equal(2, modPlan.ReusableLayers.Count);
        Assert.Contains("DWG", modPlan.SummaryText);

        DwgChangeCheckResult modCheck = DwgLinkTracker.CheckLinkStatus(sourceLink);
        Assert.Equal(DwgFileChangeStatus.Modified, modCheck.OverallStatus);
        Assert.Single(modCheck.ModifiedFiles);
        Assert.Equal("2-P-001.dwg", modCheck.ModifiedFiles[0].Name);
        Assert.Contains("Modified", modCheck.SummaryText);

        // 3) DwgLinkRegistry.FindLinksForDwg matches federated models with MasterDwg == null
        string regPath = Path.Combine(_tempDir, "fed_registry.json");
        string modelPath = Path.Combine(_tempDir, "FederatedPlant.p3dview");
        var registry = new DwgLinkRegistry(regPath);
        registry.UpsertLink(new DwgLinkEntry
        {
            TargetOutputPath = modelPath,
            SourceLink = sourceLink,
            WorldOriginCad = [10_000, 20_000, 3_000],
            Enabled = true
        });

        foreach (string dwg in new[] { dwg1, dwg2, dwg3 })
        {
            List<DwgLinkEntry> found = registry.FindLinksForDwg(dwg);
            Assert.Single(found);
            Assert.Equal(Path.GetFullPath(modelPath), found[0].TargetOutputPath, ignoreCase: true);
            Assert.True(found[0].SourceLink!.IsFederated);
            Assert.Null(found[0].SourceLink!.MasterDwg);
        }
    }

    // =========================================================================
    // 3. Encrypted .p3dview ApplyLayerMutations + DesktopSessionHost Layer 0 Removal
    // =========================================================================

    [Fact]
    public void EncryptedFederatedP3dView_AddNewLayerAndRemoveLayer0_PreservesBytesOriginReviewsAppendedEncryptionAndBootOrigin()
    {
        DateTime t0 = new(2026, 11, 5, 10, 0, 0, DateTimeKind.Utc);
        string cadDir = Path.Combine(_tempDir, "EncFedCad");
        string dwg0 = CreateDummyFile(cadDir, Path.Combine("Area_1", "1-PE-001.dwg"), "L0-V1", t0);
        string dwg1 = CreateDummyFile(cadDir, Path.Combine("Area_2", "2-P-001.dwg"), "L1-V1", t0);
        string dwg2 = CreateDummyFile(cadDir, "Grade.dwg", "L2-V1", t0);
        string dwg3 = CreateDummyFile(cadDir, Path.Combine("Area_3", "3-ST-001.dwg"), "L3-V1", t0);

        var (entry0, chunk0, origin0) = BuildIndependentFederatedLayer(
            dwg0, "1-PE-001", DrawingUnit.Millimeters, new Vec3d(100_000, 200_000, 5_000), t0, 5);
        var (entry1, chunk1, _) = BuildIndependentFederatedLayer(
            dwg1, "2-P-001", DrawingUnit.Millimeters, new Vec3d(140_000, 220_000, 6_000), t0, 5);
        var (entry2, chunk2, _) = BuildIndependentFederatedLayer(
            dwg2, "Grade", DrawingUnit.Millimeters, new Vec3d(180_000, 240_000, 0), t0, 5);
        var (entry3, chunk3, _) = BuildIndependentFederatedLayer(
            dwg3, "3-ST-001", DrawingUnit.Millimeters, new Vec3d(220_000, 260_000, 8_000), t0, 5);

        Vec3d lockedOrigin = new(origin0[0], origin0[1], origin0[2]);
        const string password = "Fed!Navis#2027_AES256";
        string p3dPath = Path.Combine(_tempDir, "Federated_Encrypted.p3dview");
        string regPath = Path.Combine(_tempDir, "enc_fed_reg.json");

        byte[] appendedBytes = CreateAppendedAreaPackage("Vendor_Compressor_Skid", lockedOrigin);
        const string initialReview = """{"version":2,"updatedAt":1770000001000,"reviewPins":[{"id":1,"title":"User A Pin 1"},{"id":2,"title":"User A Pin 2"}],"viewpoints":[{"id":"vp1","name":"Unit Overview"}]}""";

        var initialBatch = new BackgroundDwgBatchResult
        {
            Ok = true,
            ExportId = "fed-enc-init-v1",
            ModelTitle = "Plant Federated Enc",
            Unit = "mm",
            WorldOriginCad = origin0,
            Layers = [entry0, entry1, entry2],
            SourceLayers =
            [
                CloneWithSlice(entry0.Layer, 0, 1),
                CloneWithSlice(entry1.Layer, 1, 1),
                CloneWithSlice(entry2.Layer, 2, 1)
            ],
            AllChunks = [chunk0, chunk1, chunk2],
            TotalComponents = entry0.Layer.ComponentCount + entry1.Layer.ComponentCount + entry2.Layer.ComponentCount,
            TotalTriangles = entry0.Layer.TriangleCount + entry1.Layer.TriangleCount + entry2.Layer.TriangleCount,
            SucceededDwgCount = 3
        };

        HtmlPackager.ExportFederatedLayers(initialBatch, new ExportOptions
        {
            Mode = OutputMode.DesktopPackage,
            OutputPath = p3dPath,
            ModelTitle = "Plant Federated Enc",
            EncryptionPassword = password,
            FixedWorldOriginCad = lockedOrigin,
            LinkToSourceDwg = true,
            PreservedReviewJson = initialReview,
            PreservedReviewUpdatedAt = 1770000001000L,
            PreservedReviewPinsCount = 2,
            PreservedReviewViewpointsCount = 1,
            PreservedAppendedPackages = [new P3dViewAppendedPackage("Vendor_Compressor_Skid", appendedBytes)],
            OpenAfterExport = false
        });

        // Open in User A's DesktopSessionHost
        using var hostA = new DesktopSessionHost(new DwgLinkRegistry(regPath));
        DesktopOpenOutcome openA = hostA.OpenFile(p3dPath, password);
        Assert.True(openA.Ok, openA.ErrorMessage);
        Assert.True(openA.IsEncrypted);
        Assert.True(hostA.HasLinkedDwg);
        Assert.False(hostA.HasUnsavedLayerChanges);
        Assert.False(hostA.HasUnsavedStructuralChanges);
        Assert.Equal(3, hostA.SourceLayers!.Count);

        // Teammate B saves a FRESHER review directly to disk while User A has the model open
        using (var hostB = new DesktopSessionHost(new DwgLinkRegistry(regPath)))
        {
            Assert.True(hostB.OpenFile(p3dPath, password).Ok);
            const string teammateReview = """{"version":2,"updatedAt":1770000099000,"reviewPins":[{"id":1,"title":"User A Pin 1"},{"id":2,"title":"User A Pin 2"},{"id":3,"title":"Teammate B Fresh Pin"}],"viewpoints":[{"id":"vp1","name":"Unit Overview"},{"id":"vp2","name":"Teammate Piping View"}]}""";
            DesktopSaveResult saveB = hostB.HandleSave(new DesktopSaveRequest
            {
                ReviewJson = teammateReview,
                ReviewUpdatedAt = 1770000099000L,
                ReviewPinsCount = 3,
                ReviewViewpointsCount = 2,
                SaveAs = false
            });
            Assert.True(saveB.Ok, saveB.Message);
        }

        string diskShaBeforeMutate = ComputeFileSha256(p3dPath);

        // Phase 1 (In-Memory Unsaved): User A adds Layer 3 AND removes Layer 0 with ZERO disk writes and ZERO password prompts!
        DesktopRefreshApplyResult mutate = hostA.ApplyFederatedLayerMutationsAtomic(
            addedOrReplacedLayers: [entry3],
            removedLayerKeys: [entry0.Layer.LayerKey]);
        Assert.True(mutate.Ok, mutate.Message);
        Assert.NotEqual(openA.ExportId, mutate.NewExportId);
        Assert.True(hostA.HasLinkedDwg);
        Assert.True(hostA.IsEncrypted);
        Assert.True(hostA.HasUnsavedLayerChanges);
        Assert.True(hostA.HasUnsavedStructuralChanges);
        Assert.Equal(origin0, hostA.WorldOriginCad);

        // Original encrypted .p3dview on disk MUST remain 100% untouched until Save!
        Assert.Equal(diskShaBeforeMutate, ComputeFileSha256(p3dPath));

        // Verify in-memory snapshot & layers immediately reflect the unsaved mutation
        Assert.Equal(3, hostA.SourceLayers!.Count);
        Assert.DoesNotContain(hostA.SourceLayers, l => l.LayerKey == entry0.Layer.LayerKey);
        Assert.Equal(entry1.Layer.LayerKey, hostA.SourceLayers[0].LayerKey);
        Assert.Equal(entry2.Layer.LayerKey, hostA.SourceLayers[1].LayerKey);
        Assert.Equal(entry3.Layer.LayerKey, hostA.SourceLayers[2].LayerKey);
        DesktopModelSnapshot unsavedSnap = hostA.GetSnapshot();
        Assert.True(chunk1.SequenceEqual(unsavedSnap.Chunks[0]), "In-memory Layer 1 chunk must be preserved bit-for-bit.");
        Assert.True(chunk2.SequenceEqual(unsavedSnap.Chunks[1]), "In-memory Layer 2 chunk must be preserved bit-for-bit.");
        Assert.True(chunk3.SequenceEqual(unsavedSnap.Chunks[2]), "In-memory Layer 3 chunk must match newly added layer.");

        // Verify AirGapResourceProvider emits locked worldOriginCad & sourceUnit in window.__P3D_BOOT__
        var provider = new AirGapResourceProvider(hostA);
        AirGapResponse indexResp = provider.ResolveRequest("https://p3d.local/index.html");
        Assert.Equal(200, indexResp.StatusCode);
        string indexHtml = Encoding.UTF8.GetString(indexResp.Body);
        string expectedOriginJson = $"\"worldOriginCad\":[{origin0[0].ToString(CultureInfo.InvariantCulture)},{origin0[1].ToString(CultureInfo.InvariantCulture)},{origin0[2].ToString(CultureInfo.InvariantCulture)}]";
        Assert.Contains(expectedOriginJson, indexHtml);
        Assert.Contains("\"sourceUnit\":\"mm\"", indexHtml);

        // Phase 2 (Conflict Detection + Tail Sync + Save): HandleSave detects Teammate B's fresher review (NOT export-mismatch!)
        DesktopSaveResult conflictSave = hostA.HandleSave(new DesktopSaveRequest
        {
            ReviewJson = initialReview,
            ReviewUpdatedAt = 1770000001000L,
            ReviewPinsCount = 2,
            ReviewViewpointsCount = 1,
            ForceOverwrite = false
        });
        Assert.False(conflictSave.Ok);
        Assert.True(conflictSave.Conflict);
        Assert.Equal("review-conflict", conflictSave.ConflictKind);
        Assert.Equal(diskShaBeforeMutate, ComputeFileSha256(p3dPath));
        Assert.True(hostA.HasUnsavedLayerChanges);

        // Sync pulls Teammate B's fresher review WITHOUT wiping User A's unsaved layer mutations
        DesktopSyncResult syncRes = hostA.HandleSync();
        Assert.Equal("updated", syncRes.Status);
        Assert.Contains("Teammate B Fresh Pin", syncRes.ReviewJson);
        Assert.True(hostA.HasUnsavedLayerChanges);
        Assert.Equal(3, hostA.SourceLayers!.Count);
        Assert.Equal(entry3.Layer.LayerKey, hostA.SourceLayers[2].LayerKey);

        // Save now persists both the synced review AND the layer mutations atomically with 0 password prompts!
        DesktopSaveResult finalSave = hostA.HandleSave(new DesktopSaveRequest
        {
            ReviewJson = hostA.GetSnapshot().ReviewJson,
            ReviewUpdatedAt = syncRes.UpdatedAt,
            ReviewPinsCount = 3,
            ReviewViewpointsCount = 2,
            ForceOverwrite = false
        });
        Assert.True(finalSave.Ok, finalSave.Message);
        Assert.False(finalSave.Conflict);
        Assert.False(hostA.HasUnsavedLayerChanges);
        Assert.False(hostA.HasUnsavedStructuralChanges);
        Assert.NotEqual(diskShaBeforeMutate, ComputeFileSha256(p3dPath));

        // Re-open encrypted .p3dview from disk with same password and verify EVERY invariant
        P3dViewOpenResult after = P3dViewContainer.OpenFull(p3dPath, password);
        try
        {
            Assert.True(after.Manifest.Encrypted);
            Assert.Equal(3, after.Chunks.Count);
            Assert.NotNull(after.Manifest.SourceLayers);
            Assert.Equal(3, after.Manifest.SourceLayers!.Count);

            // Layer 0 removed; Layers 1 & 2 preserved bit-for-bit; Layer 3 appended
            Assert.DoesNotContain(after.Manifest.SourceLayers, l => l.LayerKey == entry0.Layer.LayerKey);
            Assert.Equal(entry1.Layer.LayerKey, after.Manifest.SourceLayers[0].LayerKey);
            Assert.Equal(entry2.Layer.LayerKey, after.Manifest.SourceLayers[1].LayerKey);
            Assert.Equal(entry3.Layer.LayerKey, after.Manifest.SourceLayers[2].LayerKey);

            Assert.True(chunk1.SequenceEqual(after.Chunks[0]), "Layer 1 chunk must be preserved bit-for-bit.");
            Assert.True(chunk2.SequenceEqual(after.Chunks[1]), "Layer 2 chunk must be preserved bit-for-bit.");
            Assert.True(chunk3.SequenceEqual(after.Chunks[2]), "Layer 3 chunk must match newly added layer.");

            // Locked WorldOriginCad unchanged (0.0 mm drift even after Layer 0 removed!)
            Assert.NotNull(after.Manifest.WorldOriginCad);
            Assert.Equal(origin0, after.Manifest.WorldOriginCad!);
            Assert.Equal("mm", after.Manifest.Unit);

            // Fresher teammate review survived
            Assert.Contains("Teammate B Fresh Pin", after.ReviewJson);
            Assert.Contains("Teammate Piping View", after.ReviewJson);
            Assert.Equal(3, after.Manifest.ReviewPinsCount);
            Assert.Equal(2, after.Manifest.ReviewViewpointsCount);

            // Appended .p3dweb survived bit-for-bit
            Assert.Single(after.AppendedPackages);
            Assert.Equal("Vendor_Compressor_Skid", after.AppendedPackages[0].Title);
            Assert.True(appendedBytes.SequenceEqual(after.AppendedPackages[0].PayloadBytes));

            // SourceLink stays pure federated
            Assert.NotNull(after.Manifest.SourceLink);
            Assert.True(after.Manifest.SourceLink!.IsFederated);
            Assert.Null(after.Manifest.SourceLink.MasterDwg);
            Assert.Equal(3, after.Manifest.SourceLink.Xrefs.Count);

            // Removing ALL remaining geometry layers MUST throw InvalidOperationException in Core
            string[] allRemainingKeys = after.Manifest.SourceLayers.Select(l => l.LayerKey).ToArray();
            Assert.Throws<InvalidOperationException>(() =>
                P3dViewContainer.ApplyLayerMutations(
                    after.Chunks,
                    after.Manifest.SourceLayers,
                    addedOrReplacedLayers: null,
                    layerKeysToRemove: allRemainingKeys,
                    existingSourceLink: after.Manifest.SourceLink));

            // DesktopSessionHost also refuses removing all remaining geometry layers cleanly
            DesktopRefreshApplyResult removeAllRes = hostA.ApplyFederatedLayerMutationsAtomic(
                addedOrReplacedLayers: null,
                removedLayerKeys: allRemainingKeys);
            Assert.False(removeAllRes.Ok);
            Assert.Equal(3, hostA.ChunkCount);
        }
        finally
        {
            P3dViewContainer.ZeroKey(after.DerivedKey);
        }
    }

    // =========================================================================
    // 4. Legacy Single-Blob Soft Upgrade (With & Without Existing Master+Xrefs)
    // =========================================================================

    [Fact]
    public void LegacySingleBlob_SoftUpgrade_AppendingFederatedDwg_PreservesBaseGeometryAndExistingXrefTracking()
    {
        DateTime t0 = new(2026, 11, 6, 12, 0, 0, DateTimeKind.Utc);
        string cadDir = Path.Combine(_tempDir, "LegacyUpgradeCad");
        string masterDwg = CreateDummyFile(cadDir, "Master.dwg", "M-V1", t0);
        string origXrefDwg = CreateDummyFile(cadDir, Path.Combine("Area_1", "1-PE-001.dwg"), "X1-V1", t0);
        string addedFedDwg = CreateDummyFile(cadDir, Path.Combine("Area_2", "2-P-001.dwg"), "FED2-V1", t0);

        Vec3d legacyOrigin = new(50_000, 60_000, 1_500);
        byte[] legacyBaseChunk = CreateAppendedAreaPackage("Legacy_Single_Blob", legacyOrigin);
        var (addedEntry, addedChunk, _) = BuildIndependentFederatedLayer(
            addedFedDwg, "2-P-001", DrawingUnit.Millimeters, new Vec3d(70_000, 60_000, 1_500), t0, 7);

        // Subcase A: Legacy .p3dview with SourceLayers == null and SourceLink == null
        string legacyUnlinkedPath = Path.Combine(_tempDir, "LegacyUnlinked.p3dview");
        P3dViewContainer.Write(legacyUnlinkedPath, new P3dViewWriteInput
        {
            ExportId = "legacy-unlinked-1",
            ModelTitle = "Legacy Unit",
            Unit = "mm",
            WorldOriginCad = [legacyOrigin.X, legacyOrigin.Y, legacyOrigin.Z],
            SourceLink = null,
            SourceLayers = null,
            Chunks = [legacyBaseChunk],
            TotalComponents = 1,
            TotalTriangles = 24
        }, password: null);

        string legacyDiskShaBefore = ComputeFileSha256(legacyUnlinkedPath);
        using (var host = new DesktopSessionHost(new DwgLinkRegistry(Path.Combine(_tempDir, "leg_reg_a.json"))))
        {
            Assert.True(host.OpenFile(legacyUnlinkedPath).Ok);
            Assert.Null(host.SourceLayers);
            Assert.False(host.HasLinkedDwg);
            Assert.False(host.HasUnsavedLayerChanges);

            DesktopRefreshApplyResult appendRes = host.ApplyFederatedLayerMutationsAtomic([addedEntry], null);
            Assert.True(appendRes.Ok, appendRes.Message);
            Assert.True(host.HasLinkedDwg);
            Assert.True(host.HasUnsavedLayerChanges);
            Assert.True(host.HasUnsavedStructuralChanges);
            Assert.Equal(legacyDiskShaBefore, ComputeFileSha256(legacyUnlinkedPath));
            Assert.Equal(2, host.SourceLayers!.Count);
            Assert.Equal(P3dViewContainer.LegacyBaseLayerKey, host.SourceLayers[0].LayerKey);
            Assert.Equal(addedEntry.Layer.LayerKey, host.SourceLayers[1].LayerKey);
            Assert.True(legacyBaseChunk.SequenceEqual(host.GetSnapshot().Chunks[0]));
            Assert.True(addedChunk.SequenceEqual(host.GetSnapshot().Chunks[1]));
            Assert.NotNull(host.WorldOriginCad);
            Assert.Equal([legacyOrigin.X, legacyOrigin.Y, legacyOrigin.Z], host.WorldOriginCad!);

            // Independently remove the appended DWG -> LEGACY_BASE geometry stays intact and disk still untouched!
            DesktopRefreshApplyResult removeRes = host.ApplyFederatedLayerMutationsAtomic(null, [addedEntry.Layer.LayerKey]);
            Assert.True(removeRes.Ok, removeRes.Message);
            Assert.True(host.HasUnsavedLayerChanges);
            Assert.Equal(legacyDiskShaBefore, ComputeFileSha256(legacyUnlinkedPath));
            Assert.Single(host.SourceLayers!);
            Assert.Equal(P3dViewContainer.LegacyBaseLayerKey, host.SourceLayers![0].LayerKey);
            Assert.True(legacyBaseChunk.SequenceEqual(host.GetSnapshot().Chunks[0]));
        }

        // Subcase B: Legacy single-blob with MasterDwg + Xrefs -> appending federated DWG wraps into HOST
        //            and preserves original Master + Xref tracking in UpdatedSourceLink!
        var legacyMasterLink = new DwgSourceLinkMetadata
        {
            MasterDwg = DwgLinkTracker.CaptureFileStamp(masterDwg, "Master.dwg", isXref: false),
            Xrefs = [DwgLinkTracker.CaptureFileStamp(origXrefDwg, "1-PE-001.dwg", isXref: true)],
            LastExportUtc = t0.ToString("O")
        };

        var upgraded = P3dViewContainer.ApplyLayerMutations(
            existingChunks: [legacyBaseChunk],
            existingLayers: null,
            addedOrReplacedLayers: [addedEntry],
            layerKeysToRemove: null,
            existingSourceLink: legacyMasterLink,
            existingTotalComponents: 1,
            existingTotalTriangles: 24,
            legacyBaseTitle: "Master");

        Assert.Equal(2, upgraded.Chunks.Count);
        Assert.True(legacyBaseChunk.SequenceEqual(upgraded.Chunks[0]));
        Assert.True(addedChunk.SequenceEqual(upgraded.Chunks[1]));
        Assert.Equal(IncrementalRefreshPlanner.HostLayerKey, upgraded.Layers[0].LayerKey);
        Assert.True(upgraded.Layers[0].IsHost);
        Assert.NotNull(upgraded.UpdatedSourceLink);
        Assert.Equal(masterDwg, upgraded.UpdatedSourceLink!.MasterDwg!.Path, ignoreCase: true);
        Assert.Contains(upgraded.UpdatedSourceLink.Xrefs, x => string.Equals(x.Path, origXrefDwg, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(upgraded.UpdatedSourceLink.Xrefs, x => string.Equals(x.Path, addedFedDwg, StringComparison.OrdinalIgnoreCase));
    }

    // =========================================================================
    // 5. Welcome-Screen Live Unsaved Federated Session + .p3dweb Promotion
    // =========================================================================

    [Fact]
    public void WelcomeScreen_LiveUnsavedFederatedSession_AndDiskP3dWebPromotion_SaveAsValidP3dView()
    {
        DateTime t0 = new(2026, 11, 7, 8, 0, 0, DateTimeKind.Utc);
        string cadDir = Path.Combine(_tempDir, "WelcomeCad");
        string dwgA = CreateDummyFile(cadDir, "Area_A.dwg", "A-V1", t0);
        string dwgB = CreateDummyFile(cadDir, "Area_B.dwg", "B-V1", t0);

        var (entryA, chunkA, originA) = BuildIndependentFederatedLayer(
            dwgA, "Area_A", DrawingUnit.Millimeters, new Vec3d(10_000, 15_000, 2_000), t0, 4);
        var (entryB, chunkB, _) = BuildIndependentFederatedLayer(
            dwgB, "Area_B", DrawingUnit.Millimeters, new Vec3d(25_000, 15_000, 2_000), t0, 4);

        string regPath = Path.Combine(_tempDir, "welcome_reg.json");
        using (var host = new DesktopSessionHost(new DwgLinkRegistry(regPath)))
        {
            Assert.False(host.HasOpenModel);
            Assert.False(host.HasLinkedDwg);

            DesktopRefreshApplyResult openLive = host.ApplyFederatedLayerMutationsAtomic(
                addedOrReplacedLayers: [entryA, entryB],
                removedLayerKeys: null,
                fallbackOriginCad: originA,
                fallbackUnit: "mm",
                fallbackModelTitle: "Live Navisworks Session");

            Assert.True(openLive.Ok, openLive.Message);
            Assert.True(host.HasOpenModel);
            Assert.True(host.HasLinkedDwg);
            Assert.True(host.HasUnsavedLayerChanges);
            Assert.True(host.HasUnsavedStructuralChanges);
            Assert.Null(host.CurrentFilePath);
            Assert.Equal(2, host.ChunkCount);
            Assert.Equal(2, host.SourceLayers!.Count);
            Assert.Equal(originA, host.WorldOriginCad);

            // AirGapResourceProvider serves live unsaved session with locked boot origin
            var provider = new AirGapResourceProvider(host);
            AirGapResponse idxResp = provider.ResolveRequest("https://p3d.local/");
            Assert.Equal(200, idxResp.StatusCode);
            string html = Encoding.UTF8.GetString(idxResp.Body);
            Assert.Contains("\"totalChunks\":2", html);
            Assert.Contains("\"sourceUnit\":\"mm\"", html);
            Assert.Contains("\"worldOriginCad\":[", html);
            Assert.Equal(chunkA, provider.ResolveRequest("https://p3d.local/model/chunk/0").Body);
            Assert.Equal(chunkB, provider.ResolveRequest("https://p3d.local/model/chunk/1").Body);

            // Save As... writes a valid encrypted .p3dview preserving layers, sourceLink, and origin
            string savedP3d = Path.Combine(_tempDir, "SavedFromWelcome.p3dview");
            DesktopSaveResult saveRes = host.HandleSave(new DesktopSaveRequest
            {
                ReviewJson = """{"version":2,"updatedAt":1770000010000,"reviewPins":[{"id":1,"title":"Welcome Pin"}],"viewpoints":[]}""",
                ReviewUpdatedAt = 1770000010000L,
                ReviewPinsCount = 1,
                SaveAs = true,
                TargetPath = savedP3d,
                NewPassword = "WelcomeSaveAs!2027"
            });

            Assert.True(saveRes.Ok, saveRes.Message);
            Assert.False(host.HasUnsavedLayerChanges);
            Assert.False(host.HasUnsavedStructuralChanges);
            Assert.True(File.Exists(savedP3d));
            Assert.Equal(DesktopFileKind.P3dView, host.CurrentFileKind);
            Assert.True(host.IsEncrypted);

            P3dViewOpenResult reopened = P3dViewContainer.OpenFull(savedP3d, "WelcomeSaveAs!2027");
            try
            {
                Assert.True(reopened.Manifest.Encrypted);
                Assert.Equal(2, reopened.Chunks.Count);
                Assert.Equal(2, reopened.Manifest.SourceLayers!.Count);
                Assert.Equal(originA, reopened.Manifest.WorldOriginCad);
                Assert.True(reopened.Manifest.SourceLink!.IsFederated);
                Assert.Null(reopened.Manifest.SourceLink.MasterDwg);
                Assert.Contains("Welcome Pin", reopened.ReviewJson);
            }
            finally
            {
                P3dViewContainer.ZeroKey(reopened.DerivedKey);
            }
        }

        // Disk-backed .p3dweb + Append DWG promotes cleanly to unsaved federated session (no false Sync alert!)
        string areaPath = Path.Combine(_tempDir, "BaseArea.p3dweb");
        File.WriteAllBytes(areaPath, chunkA);
        using (var hostArea = new DesktopSessionHost(new DwgLinkRegistry(Path.Combine(_tempDir, "area_prom_reg.json"))))
        {
            Assert.True(hostArea.OpenFile(areaPath).Ok);
            Assert.Equal(DesktopFileKind.AreaPackage, hostArea.CurrentFileKind);
            Assert.NotNull(hostArea.CurrentFilePath);

            DesktopRefreshApplyResult appendRes = hostArea.ApplyFederatedLayerMutationsAtomic([entryB], null);
            Assert.True(appendRes.Ok, appendRes.Message);
            Assert.Null(hostArea.CurrentFilePath);
            Assert.Equal(2, hostArea.ChunkCount);
            Assert.False(hostArea.CheckDiskModelChanged().HasUpdate);
        }
    }

    // =========================================================================
    // 6. HtmlPackager.ExportFederatedLayers (SingleHtml / ChunkedFolder / Guard)
    //    & HeadlessRefreshJobSpec.ExcludedXrefPaths JSON Round-Trip
    // =========================================================================

    [Theory]
    [InlineData(OutputMode.SingleHtml)]
    [InlineData(OutputMode.ChunkedFolder)]
    public void HtmlPackager_ExportFederatedLayers_EmitsBootOriginAndUnit_AndRoundTripsViaExtractFromLegacyHtml(OutputMode mode)
    {
        DateTime t0 = new(2026, 11, 8, 10, 0, 0, DateTimeKind.Utc);
        string cadDir = Path.Combine(_tempDir, $"FedHtml_{mode}");
        string dwg1 = CreateDummyFile(cadDir, "Unit1.dwg", "U1", t0);
        string dwg2 = CreateDummyFile(cadDir, "Unit2.dwg", "U2", t0);

        var (entry1, chunk1, origin1) = BuildIndependentFederatedLayer(
            dwg1, "Unit1", DrawingUnit.Inches, new Vec3d(4_000, 8_000, 120), t0, 2);
        var (entry2, chunk2, _) = BuildIndependentFederatedLayer(
            dwg2, "Unit2", DrawingUnit.Inches, new Vec3d(5_000, 9_000, 150), t0, 2);

        var batch = new BackgroundDwgBatchResult
        {
            Ok = true,
            ExportId = $"fed-html-{mode}",
            ModelTitle = "Imperial Federated Plant",
            Unit = "in",
            WorldOriginCad = origin1,
            Layers = [entry1, entry2],
            SourceLayers = [CloneWithSlice(entry1.Layer, 0, 1), CloneWithSlice(entry2.Layer, 1, 1)],
            AllChunks = [chunk1, chunk2],
            TotalComponents = entry1.Layer.ComponentCount + entry2.Layer.ComponentCount,
            TotalTriangles = entry1.Layer.TriangleCount + entry2.Layer.TriangleCount,
            SucceededDwgCount = 2
        };

        string outPath = mode == OutputMode.SingleHtml
            ? Path.Combine(_tempDir, "FedSingle.html")
            : Path.Combine(_tempDir, "FedChunked");

        ExportResult exp = HtmlPackager.ExportFederatedLayers(batch, new ExportOptions
        {
            Mode = mode,
            OutputPath = outPath,
            ModelTitle = "Imperial Federated Plant",
            LinkToSourceDwg = true,
            OpenAfterExport = false
        });

        Assert.True(File.Exists(exp.MainOutputPath));
        string html = File.ReadAllText(exp.MainOutputPath, Encoding.UTF8);
        Assert.Contains("\"worldOriginCad\":[", html);
        Assert.Contains("\"sourceUnit\":\"in\"", html);

        P3dViewOpenResult extracted = P3dViewContainer.ExtractFromLegacyHtml(exp.MainOutputPath);
        Assert.Equal(mode == OutputMode.ChunkedFolder ? "html-chunked" : "html-single", extracted.SourceFormat);
        Assert.Equal(2, extracted.Chunks.Count);
        Assert.True(chunk1.SequenceEqual(extracted.Chunks[0]));
        Assert.True(chunk2.SequenceEqual(extracted.Chunks[1]));
        Assert.Equal("in", extracted.Manifest.Unit);
        Assert.NotNull(extracted.Manifest.WorldOriginCad);
        Assert.Equal(origin1, extracted.Manifest.WorldOriginCad!);
        Assert.NotNull(extracted.Manifest.SourceLayers);
        Assert.Equal(2, extracted.Manifest.SourceLayers!.Count);
        Assert.NotNull(extracted.Manifest.SourceLink);
        Assert.True(extracted.Manifest.SourceLink!.IsFederated);
        Assert.Null(extracted.Manifest.SourceLink.MasterDwg);
    }

    [Fact]
    public void HtmlPackager_ExportFederatedLayers_RejectsMultiChunkAreaPackage_AndJobSpecExcludedXrefsRoundTrips()
    {
        DateTime t0 = new(2026, 11, 8, 11, 0, 0, DateTimeKind.Utc);
        string cadDir = Path.Combine(_tempDir, "AreaGuardCad");
        string dwg1 = CreateDummyFile(cadDir, "A1.dwg", "1", t0);
        string dwg2 = CreateDummyFile(cadDir, "A2.dwg", "2", t0);

        var (entry1, chunk1, origin1) = BuildIndependentFederatedLayer(
            dwg1, "A1", DrawingUnit.Millimeters, new Vec3d(1000, 2000, 0), t0, 1);
        var (entry2, chunk2, _) = BuildIndependentFederatedLayer(
            dwg2, "A2", DrawingUnit.Millimeters, new Vec3d(3000, 2000, 0), t0, 1);

        var multiBatch = new BackgroundDwgBatchResult
        {
            Ok = true,
            Unit = "mm",
            WorldOriginCad = origin1,
            Layers = [entry1, entry2],
            SourceLayers = [CloneWithSlice(entry1.Layer, 0, 1), CloneWithSlice(entry2.Layer, 1, 1)],
            AllChunks = [chunk1, chunk2],
            TotalComponents = entry1.Layer.ComponentCount + entry2.Layer.ComponentCount,
            TotalTriangles = entry1.Layer.TriangleCount + entry2.Layer.TriangleCount,
            SucceededDwgCount = 2
        };

        // Exporting > 1 chunks to single-chunk .p3dweb MUST throw instead of silently dropping chunks 1..N-1
        Assert.Throws<InvalidOperationException>(() =>
            HtmlPackager.ExportFederatedLayers(multiBatch, new ExportOptions
            {
                Mode = OutputMode.AreaPackage,
                OutputPath = Path.Combine(_tempDir, "ShouldFail.p3dweb"),
                OpenAfterExport = false
            }));

        // HeadlessRefreshJobSpec.ExcludedXrefPaths JSON round-trip (non-null preserved, null omitted)
        var specWithExcluded = new HeadlessRefreshJobSpec
        {
            Mode = HeadlessRefreshJobSpec.ModeSingleLayer,
            ShadowDwgPath = @"C:\shadow\w0\Area1.dwg",
            OriginalDwgPath = @"C:\proj\Area_1\Area1.dwg",
            ExcludedXrefPaths = [@"C:\proj\Area_2\Area2.dwg", @"C:\proj\Grade.dwg"],
            OutputStagingPath = @"C:\shadow\w0\stage.p3dstage",
            ResultJsonPath = @"C:\shadow\w0\result.json"
        };

        string jsonWith = JsonSerializer.Serialize(specWithExcluded, DwgLinkProtocol.JsonOptions);
        Assert.Contains("excludedXrefPaths", jsonWith);
        HeadlessRefreshJobSpec? roundTripped = JsonSerializer.Deserialize<HeadlessRefreshJobSpec>(jsonWith, DwgLinkProtocol.JsonOptions);
        Assert.NotNull(roundTripped);
        Assert.NotNull(roundTripped!.ExcludedXrefPaths);
        Assert.Equal(specWithExcluded.ExcludedXrefPaths, roundTripped.ExcludedXrefPaths);

        var specWithoutExcluded = new HeadlessRefreshJobSpec
        {
            Mode = HeadlessRefreshJobSpec.ModeSingleLayer,
            ShadowDwgPath = @"C:\shadow\w0\Area1.dwg",
            OriginalDwgPath = @"C:\proj\Area_1\Area1.dwg",
            ExcludedXrefPaths = null
        };
        string jsonWithout = JsonSerializer.Serialize(specWithoutExcluded, DwgLinkProtocol.JsonOptions);
        Assert.DoesNotContain("excludedXrefPaths", jsonWithout);
    }

    // =========================================================================
    // 7. Headless Chrome WebGL2 E2E: Locked Boot Origin + Mixed Units (mm + in)
    //    Verifies 0.0 mm Drift (< 1e-5 m) When Layer 0 Is Removed!
    // =========================================================================

    [Fact]
    public async Task HeadlessChromeWebGL2E2E_LockedBootOriginAndMixedUnits_ZeroDriftWhenLayer0Removed()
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

        DateTime t0 = new(2026, 11, 10, 9, 0, 0, DateTimeKind.Utc);
        string cadDir = Path.Combine(_tempDir, "ChromeFedE2E");
        string dwgMm = CreateDummyFile(cadDir, Path.Combine("Area_1", "Metric_Base.dwg"), "MM", t0);
        string dwgIn = CreateDummyFile(cadDir, Path.Combine("Area_2", "Imperial_Unit.dwg"), "IN", t0);

        // Layer 0 (mm): local origin near [100_000, 200_000, 5_000] mm (= [100, 200, 5] m)
        var (layer0Entry, layer0Chunk, lockedOriginMm) = BuildIndependentFederatedLayer(
            dwgMm, "Metric_Base", DrawingUnit.Millimeters,
            new Vec3d(100_000.0, 200_000.0, 5_000.0), t0, 2, pipeCount: 1, includeInstanceAndBatch: false);

        // Layer 1 (inches!): DIFFERENT local origin near [5_000, 10_000, 200] in (= [127.0, 254.0, 5.08] m)
        // Includes parametric pipes + 2 instanced valves + 1 batched equipment mesh!
        var (layer1Entry, layer1Chunk, imperialLocalOrigin) = BuildIndependentFederatedLayer(
            dwgIn, "Imperial_Unit", DrawingUnit.Inches,
            new Vec3d(5_000.0, 10_000.0, 200.0), t0, 2, pipeCount: 2, includeInstanceAndBatch: true);

        // Ensure Layer 1's own local origin truly differs from lockedOriginMm
        Assert.NotEqual(lockedOriginMm[0], imperialLocalOrigin[0]);

        // Page A: BOTH Layer 0 (mm) + Layer 1 (in) present, boot locked to lockedOriginMm + "mm"
        string htmlWithLayer0 = Path.Combine(_tempDir, "fed_with_layer0.html");
        HtmlPackager.ExportFederatedLayers(new BackgroundDwgBatchResult
        {
            Ok = true,
            ExportId = "e2e-with-l0",
            ModelTitle = "Fed Mixed With L0",
            Unit = "mm",
            WorldOriginCad = lockedOriginMm,
            Layers = [layer0Entry, layer1Entry],
            SourceLayers = [CloneWithSlice(layer0Entry.Layer, 0, 1), CloneWithSlice(layer1Entry.Layer, 1, 1)],
            AllChunks = [layer0Chunk, layer1Chunk],
            TotalComponents = layer0Entry.Layer.ComponentCount + layer1Entry.Layer.ComponentCount,
            TotalTriangles = layer0Entry.Layer.TriangleCount + layer1Entry.Layer.TriangleCount,
            SucceededDwgCount = 2
        }, new ExportOptions
        {
            Mode = OutputMode.SingleHtml,
            OutputPath = htmlWithLayer0,
            ModelTitle = "Fed Mixed With L0",
            FixedWorldOriginCad = new Vec3d(lockedOriginMm[0], lockedOriginMm[1], lockedOriginMm[2]),
            OpenAfterExport = false
        });

        // Page B: Layer 0 REMOVED — ONLY Layer 1 (in) present, boot STILL locked to lockedOriginMm + "mm"
        string htmlWithoutLayer0 = Path.Combine(_tempDir, "fed_without_layer0.html");
        HtmlPackager.ExportFederatedLayers(new BackgroundDwgBatchResult
        {
            Ok = true,
            ExportId = "e2e-without-l0",
            ModelTitle = "Fed Mixed Without L0",
            Unit = "mm",
            WorldOriginCad = lockedOriginMm,
            Layers = [layer1Entry],
            SourceLayers = [CloneWithSlice(layer1Entry.Layer, 0, 1)],
            AllChunks = [layer1Chunk],
            TotalComponents = layer1Entry.Layer.ComponentCount,
            TotalTriangles = layer1Entry.Layer.TriangleCount,
            SucceededDwgCount = 1
        }, new ExportOptions
        {
            Mode = OutputMode.SingleHtml,
            OutputPath = htmlWithoutLayer0,
            ModelTitle = "Fed Mixed Without L0",
            FixedWorldOriginCad = new Vec3d(lockedOriginMm[0], lockedOriginMm[1], lockedOriginMm[2]),
            OpenAfterExport = false
        });

        JsonDocument snapWithL0 = await RunChromeProbeAndParseJsonAsync(browserExe, htmlWithLayer0, expectedModelCount: 2, "probe_with_l0");
        JsonDocument snapWithoutL0 = await RunChromeProbeAndParseJsonAsync(browserExe, htmlWithoutLayer0, expectedModelCount: 1, "probe_without_l0");

        using (snapWithL0)
        using (snapWithoutL0)
        {
            JsonElement a = snapWithL0.RootElement;
            JsonElement b = snapWithoutL0.RootElement;

            // Both pages locked to exact same baseOriginCad & mm unit
            AssertDoubleArrayClose(ReadDoubleArray(a, "baseOriginCad"), lockedOriginMm, 1e-9, "baseOriginCad with L0");
            AssertDoubleArrayClose(ReadDoubleArray(b, "baseOriginCad"), lockedOriginMm, 1e-9, "baseOriginCad without L0");
            Assert.Equal("mm", a.GetProperty("baseSourceUnit").GetString());
            Assert.Equal("mm", b.GetProperty("baseSourceUnit").GetString());
            Assert.True(Math.Abs(a.GetProperty("baseMetersPerUnit").GetDouble() - 0.001) < 1e-12);
            Assert.True(Math.Abs(b.GetProperty("baseMetersPerUnit").GetDouble() - 0.001) < 1e-12);

            // Compare EVERY world-space metric of Layer 1 ("Imperial_Unit"): WITH Layer 0 vs WITHOUT Layer 0 -> 0.0 mm drift (< 1e-5 m)!
            AssertDoubleArrayClose(ReadDoubleArray(a, "offsetGl"), ReadDoubleArray(b, "offsetGl"), 1e-5, "offsetGl");
            AssertDoubleArrayClose(ReadDoubleArray(a, "pipeStart"), ReadDoubleArray(b, "pipeStart"), 1e-5, "pipeStart");
            AssertDoubleArrayClose(ReadDoubleArray(a, "pipeEnd"), ReadDoubleArray(b, "pipeEnd"), 1e-5, "pipeEnd");
            AssertDoubleArrayClose(ReadDoubleArray(a, "bboxGl"), ReadDoubleArray(b, "bboxGl"), 1e-5, "bboxGl");
            AssertDoubleArrayClose(ReadDoubleArray(a, "instTx"), ReadDoubleArray(b, "instTx"), 1e-5, "instance translations");
            AssertDoubleArrayClose(ReadDoubleArray(a, "batchV0"), ReadDoubleArray(b, "batchV0"), 1e-5, "batch vertex 0");
            AssertDoubleArrayClose(ReadDoubleArray(a, "pipeStartCadIn"), ReadDoubleArray(b, "pipeStartCadIn"), 1e-4, "webGlToCadPoint(in)");
            AssertDoubleArrayClose(ReadDoubleArray(a, "pipeStartCadMm"), ReadDoubleArray(b, "pipeStartCadMm"), 1e-2, "webGlToCadPoint(mm)");

            // Also verify analytical ground truth: Imperial pipe start was at CAD (5000 in, 10000 in, 200 in)
            double[] cadIn = ReadDoubleArray(b, "pipeStartCadIn");
            AssertDoubleArrayClose(cadIn, [5_000.0, 10_000.0, 200.0], 0.02, "analytical CAD inches");
        }
    }

    private async Task<JsonDocument> RunChromeProbeAndParseJsonAsync(
        string browserExe,
        string htmlPath,
        int expectedModelCount,
        string profileTag)
    {
        string html = File.ReadAllText(htmlPath, Encoding.UTF8);
        string probeScript = $$"""
        <script>
        (async function runFedOriginProbe() {
          const deadline = Date.now() + 12000;
          while ((!window.P3D || !window.P3D.app || !window.P3D.app.store || window.P3D.app.store.models.length < {{expectedModelCount}}) && Date.now() < deadline) {
            await new Promise(r => setTimeout(r, 50));
          }
          try {
            const { store } = window.P3D.app;
            const imp = store.models.find(m => m.title === "Imperial_Unit");
            if (!imp) throw new Error("Imperial_Unit model not found in store: " + JSON.stringify(store.models.map(m => m.title)));

            const impComps = [];
            for (let cid = imp.compIdStart; cid <= imp.compIdEnd; cid++) {
              const c = store.components[cid];
              if (c) impComps.push(c);
            }
            const firstPipeComp = impComps.find(c => c.partType === "Pipe");
            const firstPipe = store.pipes.find(p => p.compId === firstPipeComp.compId);
            const firstValveComp = impComps.find(c => c.partType === "GateValve");
            const firstInst = store.instances.find(inst => inst.compId === firstValveComp.compId);
            const eqComp = impComps.find(c => c.partType === "Pump");
            const eqBatch = store.batches.find(bt => {
              for (let i = 0; i < bt.vertexCompIds.length; i++) {
                if (bt.vertexCompIds[i] === eqComp.compId) return true;
              }
              return false;
            });
            if (!firstPipe || !firstInst || !eqBatch) {
              throw new Error("Missing expected pipe/instance/batch on Imperial_Unit");
            }

            const payload = {
              baseOriginCad: store.baseOriginCad,
              baseSourceUnit: store.baseSourceUnit,
              baseMetersPerUnit: store.baseMetersPerUnit,
              offsetGl: imp.offsetGl,
              pipeStart: firstPipe.start,
              pipeEnd: firstPipe.end,
              bboxGl: firstPipeComp.bboxGl,
              instTx: [firstInst.mat12[3], firstInst.mat12[7], firstInst.mat12[11]],
              batchV0: [eqBatch.positions[0], eqBatch.positions[1], eqBatch.positions[2]],
              pipeStartCadIn: store.webGlToCadPoint(firstPipe.start, "in"),
              pipeStartCadMm: store.webGlToCadPoint(firstPipe.start, "mm")
            };

            const outDiv = document.createElement("div");
            outDiv.id = "p3d-fed-probe-json";
            outDiv.textContent = JSON.stringify(payload);
            document.body.appendChild(outDiv);
            document.title = "FED_E2E_PASS";
          } catch (err) {
            document.title = "FED_E2E_FAIL:" + (err && err.message ? err.message : String(err));
          }
        })();
        </script>
        """;

        int bodyEnd = html.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
        Assert.True(bodyEnd > 0);
        File.WriteAllText(htmlPath, html.Insert(bodyEnd, probeScript), Encoding.UTF8);

        string profileDir = Path.Combine(_tempDir, $"chrome_{profileTag}");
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
            throw new TimeoutException($"Headless Chrome timed out during federation E2E test ({profileTag}).");
        }

        string domOut = await outTask;
        string errOut = await errTask;
        Match titleMatch = Regex.Match(domOut, @"<title>(.*?)</title>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        string title = titleMatch.Success ? titleMatch.Groups[1].Value : $"NO_TITLE (len={domOut.Length}, err={errOut})";
        Assert.Equal("FED_E2E_PASS", title);

        Match jsonMatch = Regex.Match(domOut, @"<div\s+id=""p3d-fed-probe-json"">(.*?)</div>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        Assert.True(jsonMatch.Success, "Probe JSON div was not emitted by headless Chrome.");
        string rawJson = System.Net.WebUtility.HtmlDecode(jsonMatch.Groups[1].Value);
        return JsonDocument.Parse(rawJson);
    }

    // =========================================================================
    // 8. Static Cross-File Federation Safety & Contract Guards
    // =========================================================================

    [Fact]
    public void StaticGuards_FederationReadOnlyDiscoverer_CrossXrefDedup_LockedBootOrigin_AndZeroForbiddenApis()
    {
        string repoRoot = GetRepoRoot();

        // 1) PlantProjectDwgDiscoverer uses read-only Plant 3D API only
        string discovererPath = Path.Combine(repoRoot, "src", "Plant3DtoHTML.Plugin", "Extraction", "PlantProjectDwgDiscoverer.cs");
        Assert.True(File.Exists(discovererPath));
        string discovererCs = File.ReadAllText(discovererPath, Encoding.UTF8);
        Assert.Contains("GetPnPDrawingFiles()", discovererCs);
        Assert.Contains("PlantApplication.CurrentProject", discovererCs);

        // 2) Cross-XREF path deduplication wired end-to-end (Core -> HeadlessRefreshCommand -> DrawingTraverser)
        string headlessCs = File.ReadAllText(Path.Combine(repoRoot, "src", "Plant3DtoHTML.Plugin", "Links", "HeadlessRefreshCommand.cs"), Encoding.UTF8);
        Assert.Contains("spec.ExcludedXrefPaths", headlessCs);
        Assert.Contains("options.ExcludedXrefPaths", headlessCs);

        string traverserCs = File.ReadAllText(Path.Combine(repoRoot, "src", "Plant3DtoHTML.Plugin", "Extraction", "DrawingTraverser.cs"), Encoding.UTF8);
        Assert.Contains("options.ExcludedXrefPaths", traverserCs);
        Assert.Contains("Skipped cross-XREF", traverserCs);

        // 3) Locked boot origin wired across Viewer JS, Desktop AirGapResourceProvider, and HtmlPackager
        string decoderJs = File.ReadAllText(Path.Combine(repoRoot, "src", "Viewer", "js", "binaryDecoder.js"), Encoding.UTF8);
        Assert.Contains("setFixedBaseOrigin(", decoderJs);
        Assert.Contains("_hasFixedBaseOrigin", decoderJs);

        string uiJs = File.ReadAllText(Path.Combine(repoRoot, "src", "Viewer", "js", "uiController.js"), Encoding.UTF8);
        Assert.Contains("store.setFixedBaseOrigin(boot.worldOriginCad, boot.sourceUnit)", uiJs);

        string airGapCs = File.ReadAllText(Path.Combine(repoRoot, "src", "Plant3DtoHTML.Desktop", "Services", "AirGapResourceProvider.cs"), Encoding.UTF8);
        Assert.Contains("worldOriginCad", airGapCs);
        Assert.Contains("sourceUnit", airGapCs);

        // 4) BackgroundAcCoreRefreshRunner strict shadow guard inside ExtractDwgBatchAsync
        string runnerCs = File.ReadAllText(Path.Combine(repoRoot, "src", "Plant3DtoHTML.Core", "Links", "BackgroundAcCoreRefreshRunner.cs"), Encoding.UTF8);
        Assert.Contains("ExtractDwgBatchAsync(", runnerCs);
        Assert.Contains("IsAllowedShadowDwgPath(", runnerCs);
        Assert.Contains("AssertPathsStrictlyInsideShadowRoot(", runnerCs);

        // 5) Zero forbidden write/enlist APIs across ALL src\Plant3DtoHTML.Plugin files
        string pluginRoot = Path.Combine(repoRoot, "src", "Plant3DtoHTML.Plugin");
        string[] pluginFiles = Directory.GetFiles(pluginRoot, "*.cs", SearchOption.AllDirectories)
            .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) &&
                        !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        string[] forbidden = ["EnlistDrawing", "UnenlistDrawing", "OpenMode.ForWrite", "BeginSave", "SaveComplete", "AcceptChanges", "SaveAs"];
        foreach (string f in pluginFiles)
        {
            string txt = File.ReadAllText(f, Encoding.UTF8);
            foreach (string token in forbidden)
            {
                Assert.False(
                    Regex.IsMatch(txt, $@"\b{Regex.Escape(token)}\b", RegexOptions.CultureInvariant),
                    $"Forbidden API '{token}' found in {Path.GetRelativePath(repoRoot, f)}");
            }
        }
    }

    // =========================================================================
    // 9. Preserve Unsaved Appended DWGs Across Refresh & Sync (6 Regressions)
    // =========================================================================

    [Fact]
    public void PreserveUnsavedDwgs_Scenario1_EncryptedMasterWithXref_FullWithLayerReuseRefresh_AndSaveWithZeroPasswordPrompt()
    {
        DateTime t0 = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);
        string cadDir = Path.Combine(_tempDir, "Scen1Cad");
        string masterDwg = CreateDummyFile(cadDir, "Master.dwg", "MASTER-V1", t0);
        string xrefDwg = CreateDummyFile(cadDir, Path.Combine("Area_1", "Xref1.dwg"), "XREF1-V1", t0);
        string extra1Dwg = CreateDummyFile(cadDir, Path.Combine("Area_2", "Extra1.dwg"), "EXTRA1-V1", t0);
        string extra2Dwg = CreateDummyFile(cadDir, "Extra2.dwg", "EXTRA2-V1", t0);

        Vec3d lockedOrigin = new(120_000, 240_000, 3_500);
        double[] lockedOriginArr = [lockedOrigin.X, lockedOrigin.Y, lockedOrigin.Z];
        const string password = "MasterEnc!2027_Preserve";

        var (hostEntryV1, hostChunkV1) = BuildLockedLayer(
            IncrementalRefreshPlanner.HostLayerKey, "Master", masterDwg, isHost: true,
            lockedOrigin, new Vec3d(120_000, 240_000, 3_500), t0, new FileInfo(masterDwg).Length, pipeCount: 2);
        var (xrefEntryV1, xrefChunkV1) = BuildLockedLayer(
            IncrementalRefreshPlanner.BuildLayerKey(false, "Xref1", null), "Xref1", xrefDwg, isHost: false,
            lockedOrigin, new Vec3d(125_000, 240_000, 3_500), t0, new FileInfo(xrefDwg).Length, pipeCount: 2);

        List<P3dViewSourceLayer> initLayers =
        [
            CloneWithSlice(hostEntryV1.Layer, 0, 1),
            CloneWithSlice(xrefEntryV1.Layer, 1, 1)
        ];
        DwgSourceLinkMetadata initLink = P3dViewContainer.BuildSourceLinkFromLayers(initLayers, new DwgSourceLinkMetadata
        {
            ExportProfile = new DwgExportProfileSnapshot { IncludeXrefs = true, Mode = OutputMode.DesktopPackage, ModelTitle = "Master Plant" }
        })!;

        byte[] appendedSkid = CreateAppendedAreaPackage("Skid_P3dWeb", lockedOrigin);
        const string initReview = """{"version":2,"updatedAt":1770001000000,"reviewPins":[{"id":1,"title":"Master Pin 1"}],"viewpoints":[{"id":"vp1","name":"Main Rack"}]}""";

        string masterP3d = Path.Combine(_tempDir, "Master.p3dview");
        P3dViewContainer.Write(masterP3d, new P3dViewWriteInput
        {
            ExportId = "master-enc-v1",
            ModelTitle = "Master Plant",
            Unit = "mm",
            WorldOriginCad = lockedOriginArr,
            SourceLink = initLink,
            SourceLayers = initLayers,
            Chunks = [hostChunkV1, xrefChunkV1],
            AppendedPackages = [new P3dViewAppendedPackage("Skid_P3dWeb", appendedSkid)],
            ReviewJson = initReview,
            ReviewUpdatedAt = 1770001000000L,
            ReviewPinsCount = 1,
            ReviewViewpointsCount = 1,
            TotalComponents = hostEntryV1.Layer.ComponentCount + xrefEntryV1.Layer.ComponentCount,
            TotalTriangles = hostEntryV1.Layer.TriangleCount + xrefEntryV1.Layer.TriangleCount
        }, password);

        string origDiskSha = ComputeFileSha256(masterP3d);
        string regPath = Path.Combine(_tempDir, "scen1_reg.json");
        using var host = new DesktopSessionHost(new DwgLinkRegistry(regPath));
        DesktopOpenOutcome openRes = host.OpenFile(masterP3d, password);
        Assert.True(openRes.Ok, openRes.ErrorMessage);
        Assert.False(host.HasUnsavedLayerChanges);
        Assert.False(host.HasUnsavedStructuralChanges);

        // Append Extra1.dwg & Extra2.dwg with NO Save!
        var (extra1V1, extra1ChunkV1, _) = BuildIndependentFederatedLayer(
            extra1Dwg, "Extra1", DrawingUnit.Millimeters, new Vec3d(150_000, 240_000, 3_500), t0, new FileInfo(extra1Dwg).Length, pipeCount: 2);
        var (extra2V1, extra2ChunkV1, _) = BuildIndependentFederatedLayer(
            extra2Dwg, "Extra2", DrawingUnit.Millimeters, new Vec3d(180_000, 240_000, 3_500), t0, new FileInfo(extra2Dwg).Length, pipeCount: 2);

        DesktopRefreshApplyResult appendRes = host.ApplyFederatedLayerMutationsAtomic([extra1V1, extra2V1], null);
        Assert.True(appendRes.Ok, appendRes.Message);
        Assert.True(host.HasUnsavedLayerChanges);
        Assert.True(host.HasUnsavedStructuralChanges);
        Assert.Equal(4, host.SourceLayers!.Count);
        Assert.Equal(origDiskSha, ComputeFileSha256(masterP3d)); // Disk bytes 100% untouched!

        // Modify BOTH Master.dwg AND Extra1.dwg on disk while Xref1.dwg & Extra2.dwg stay unchanged
        DateTime t1 = t0.AddMinutes(10);
        File.WriteAllText(masterDwg, "MASTER-V2-UPDATED", Encoding.UTF8);
        File.SetLastWriteTimeUtc(masterDwg, t1);
        File.WriteAllText(extra1Dwg, "EXTRA1-V2-UPDATED", Encoding.UTF8);
        File.SetLastWriteTimeUtc(extra1Dwg, t1);

        IncrementalRefreshPlan plan = IncrementalRefreshPlanner.PlanRefresh(host.SourceLayers, host.SourceLink);
        Assert.Equal(IncrementalRefreshPlanKind.FullWithLayerReuse, plan.Kind);
        Assert.Contains(plan.ModifiedLayers, l => l.LayerKey == IncrementalRefreshPlanner.HostLayerKey);
        Assert.Contains(plan.ModifiedLayers, l => l.LayerKey == extra1V1.Layer.LayerKey);
        Assert.Contains(plan.ReusableLayers, l => l.LayerKey == xrefEntryV1.Layer.LayerKey);
        Assert.Contains(plan.ReusableLayers, l => l.LayerKey == extra2V1.Layer.LayerKey);

        // Simulate BackgroundAcCoreRefreshRunner FullWithLayerReuse updating Master + Extra1 while reusing Xref1 + Extra2
        var (hostEntryV2, hostChunkV2) = BuildLockedLayer(
            IncrementalRefreshPlanner.HostLayerKey, "Master", masterDwg, isHost: true,
            lockedOrigin, new Vec3d(120_500, 240_000, 3_500), t1, new FileInfo(masterDwg).Length, pipeCount: 3);
        var (extra1V2, extra1ChunkV2, _) = BuildIndependentFederatedLayer(
            extra1Dwg, "Extra1", DrawingUnit.Millimeters, new Vec3d(150_500, 240_000, 3_500), t1, new FileInfo(extra1Dwg).Length, pipeCount: 3);

        var runResult = new BackgroundRefreshRunResult
        {
            Ok = true,
            PlanKind = IncrementalRefreshPlanKind.FullWithLayerReuse,
            IsFullLayerSet = true,
            ExportId = "bg-reuse-v2",
            ModelTitle = "Master Plant",
            Unit = "mm",
            WorldOriginCad = lockedOriginArr,
            OrderedLayers =
            [
                hostEntryV2,
                new LayeredStagingEntry { Layer = xrefEntryV1.Layer.Clone(), Reused = true },
                extra1V2,
                new LayeredStagingEntry { Layer = extra2V1.Layer.Clone(), Reused = true }
            ]
        };

        DesktopRefreshApplyResult applyRefresh = host.ApplyBackgroundRefreshAtomic(runResult);
        Assert.True(applyRefresh.Ok, applyRefresh.Message);

        // ALL 4 layers present in RAM; XREF & Extra2 bit-for-bit; disk STILL untouched; _layersDirty STILL true!
        Assert.Equal(origDiskSha, ComputeFileSha256(masterP3d));
        Assert.True(host.HasUnsavedLayerChanges);
        Assert.True(host.HasUnsavedStructuralChanges);
        Assert.Equal(lockedOriginArr, host.WorldOriginCad);
        Assert.Equal(4, host.SourceLayers!.Count);

        DesktopModelSnapshot snapAfterRefresh = host.GetSnapshot();
        Assert.Equal(4, snapAfterRefresh.Chunks.Count);
        Assert.True(hostChunkV2.SequenceEqual(snapAfterRefresh.Chunks[0]));
        Assert.True(xrefChunkV1.SequenceEqual(snapAfterRefresh.Chunks[1]));
        Assert.True(extra1ChunkV2.SequenceEqual(snapAfterRefresh.Chunks[2]));
        Assert.True(extra2ChunkV1.SequenceEqual(snapAfterRefresh.Chunks[3]));

        // Call HandleSave (0 password prompt!) -> persists all 4 layers + Reviews + .p3dweb + AES-256 + WorldOriginCad
        DesktopSaveResult saveRes = host.HandleSave(new DesktopSaveRequest
        {
            ReviewJson = initReview,
            ReviewUpdatedAt = 1770001000000L,
            ReviewPinsCount = 1,
            ReviewViewpointsCount = 1,
            ForceOverwrite = false
        });
        Assert.True(saveRes.Ok, saveRes.Message);
        Assert.False(saveRes.Conflict);
        Assert.False(host.HasUnsavedLayerChanges);
        Assert.False(host.HasUnsavedStructuralChanges);
        Assert.NotEqual(origDiskSha, ComputeFileSha256(masterP3d));

        P3dViewOpenResult reopened = P3dViewContainer.OpenFull(masterP3d, password);
        try
        {
            Assert.True(reopened.Manifest.Encrypted);
            Assert.Equal(lockedOriginArr, reopened.Manifest.WorldOriginCad);
            Assert.Equal(4, reopened.Chunks.Count);
            Assert.Equal(4, reopened.Manifest.SourceLayers!.Count);
            Assert.Equal(IncrementalRefreshPlanner.HostLayerKey, reopened.Manifest.SourceLayers[0].LayerKey);
            Assert.Equal(xrefEntryV1.Layer.LayerKey, reopened.Manifest.SourceLayers[1].LayerKey);
            Assert.Equal(extra1V2.Layer.LayerKey, reopened.Manifest.SourceLayers[2].LayerKey);
            Assert.Equal(extra2V1.Layer.LayerKey, reopened.Manifest.SourceLayers[3].LayerKey);
            Assert.True(hostChunkV2.SequenceEqual(reopened.Chunks[0]));
            Assert.True(xrefChunkV1.SequenceEqual(reopened.Chunks[1]));
            Assert.True(extra1ChunkV2.SequenceEqual(reopened.Chunks[2]));
            Assert.True(extra2ChunkV1.SequenceEqual(reopened.Chunks[3]));
            Assert.Contains("Master Pin 1", reopened.ReviewJson);
            Assert.Single(reopened.AppendedPackages);
            Assert.True(appendedSkid.SequenceEqual(reopened.AppendedPackages[0].PayloadBytes));
            Assert.NotNull(reopened.Manifest.SourceLink?.MasterDwg);
            Assert.Equal(masterDwg, reopened.Manifest.SourceLink!.MasterDwg!.Path, ignoreCase: true);
            Assert.Equal(3, reopened.Manifest.SourceLink.Xrefs.Count);
        }
        finally
        {
            P3dViewContainer.ZeroKey(reopened.DerivedKey);
        }
    }

    [Fact]
    public void PreserveUnsavedDwgs_Scenario2_SpliceOrderedLayers_DefenseInDepth_PreservesUnlistedFederated_AndDeduplicatesAttachedXref()
    {
        DateTime t0 = new(2026, 12, 2, 9, 0, 0, DateTimeKind.Utc);
        string cadDir = Path.Combine(_tempDir, "Scen2Cad");
        string masterDwg = CreateDummyFile(cadDir, "Master.dwg", "M-V1", t0);
        string xref1Dwg = CreateDummyFile(cadDir, "Xref1.dwg", "X1-V1", t0);
        string extra1Dwg = CreateDummyFile(cadDir, Path.Combine("Sub", "Extra1.dwg"), "E1-V1", t0);
        string extra2Dwg = CreateDummyFile(cadDir, Path.Combine("Sub", "Extra2.dwg"), "E2-V1", t0);

        Vec3d origin = new(10_000, 20_000, 0);
        var (hostV1, hostChunkV1) = BuildLockedLayer(IncrementalRefreshPlanner.HostLayerKey, "Master", masterDwg, true, origin, origin, t0, 4, 2);
        var (xref1V1, xref1ChunkV1) = BuildLockedLayer("XREF:Xref1:IDENTITY", "Xref1", xref1Dwg, false, origin, new Vec3d(12_000, 20_000, 0), t0, 5, 2);
        var (extra1V1, extra1ChunkV1, _) = BuildIndependentFederatedLayer(extra1Dwg, "Extra1", DrawingUnit.Millimeters, new Vec3d(14_000, 20_000, 0), t0, 5, 2);
        var (extra2V1, extra2ChunkV1, _) = BuildIndependentFederatedLayer(extra2Dwg, "Extra2", DrawingUnit.Millimeters, new Vec3d(16_000, 20_000, 0), t0, 5, 2);

        List<byte[]> existingChunks = [hostChunkV1, xref1ChunkV1, extra1ChunkV1, extra2ChunkV1];
        List<P3dViewSourceLayer> existingLayers =
        [
            CloneWithSlice(hostV1.Layer, 0, 1),
            CloneWithSlice(xref1V1.Layer, 1, 1),
            CloneWithSlice(extra1V1.Layer, 2, 1),
            CloneWithSlice(extra2V1.Layer, 3, 1)
        ];

        var (hostV2, hostChunkV2) = BuildLockedLayer(IncrementalRefreshPlanner.HostLayerKey, "Master", masterDwg, true, origin, origin, t0.AddMinutes(5), 8, 3);

        // A) Default preserveUnlistedFederatedLayers: true -> unlisted DWG:Extra1 & DWG:Extra2 preserved bit-for-bit!
        var spliced = P3dViewContainer.SpliceOrderedLayers(
            existingChunks,
            existingLayers,
            orderedEntries:
            [
                hostV2,
                new LayeredStagingEntry { Layer = xref1V1.Layer.Clone(), Reused = true }
            ],
            baseSourceLink: null);

        Assert.Equal(4, spliced.Chunks.Count);
        Assert.Equal(4, spliced.Layers.Count);
        Assert.Same(hostChunkV2, spliced.Chunks[0]);
        Assert.Same(xref1ChunkV1, spliced.Chunks[1]);
        Assert.Same(extra1ChunkV1, spliced.Chunks[2]);
        Assert.Same(extra2ChunkV1, spliced.Chunks[3]);
        Assert.Equal(extra1V1.Layer.LayerKey, spliced.Layers[2].LayerKey);
        Assert.Equal(extra2V1.Layer.LayerKey, spliced.Layers[3].LayerKey);
        Assert.Equal(
            hostV2.Layer.ComponentCount + xref1V1.Layer.ComponentCount + extra1V1.Layer.ComponentCount + extra2V1.Layer.ComponentCount,
            spliced.TotalComponents);
        Assert.Equal(masterDwg, spliced.UpdatedSourceLink!.MasterDwg!.Path, ignoreCase: true);
        Assert.Equal(3, spliced.UpdatedSourceLink.Xrefs.Count);

        // B) Deduplication: Master newly XREF-attaches Extra1.dwg (different case + relative path segment!) -> NO duplicate Extra1, Extra2 still preserved!
        string altCaseExtra1 = Path.Combine(cadDir, "SUB", ".", "EXTRA1.DWG");
        var (newlyAttachedExtra1, attachedExtra1Chunk) = BuildLockedLayer(
            "XREF:Extra1:IDENTITY", "Extra1", altCaseExtra1, false, origin, new Vec3d(14_000, 20_000, 0), t0.AddMinutes(5), 6, 4);

        var deduped = P3dViewContainer.SpliceOrderedLayers(
            existingChunks,
            existingLayers,
            orderedEntries:
            [
                hostV2,
                new LayeredStagingEntry { Layer = xref1V1.Layer.Clone(), Reused = true },
                newlyAttachedExtra1
            ],
            baseSourceLink: null,
            preserveUnlistedFederatedLayers: true);

        Assert.Equal(4, deduped.Layers.Count);
        Assert.Equal("XREF:Extra1:IDENTITY", deduped.Layers[2].LayerKey);
        Assert.DoesNotContain(deduped.Layers, l => l.LayerKey == extra1V1.Layer.LayerKey);
        Assert.Equal(extra2V1.Layer.LayerKey, deduped.Layers[3].LayerKey);
        Assert.Same(attachedExtra1Chunk, deduped.Chunks[2]);
        Assert.Same(extra2ChunkV1, deduped.Chunks[3]);

        // C) Explicit preserveUnlistedFederatedLayers: false omits unlisted federated layers
        var omitted = P3dViewContainer.SpliceOrderedLayers(
            existingChunks,
            existingLayers,
            orderedEntries:
            [
                hostV2,
                new LayeredStagingEntry { Layer = xref1V1.Layer.Clone(), Reused = true }
            ],
            baseSourceLink: null,
            preserveUnlistedFederatedLayers: false);
        Assert.Equal(2, omitted.Layers.Count);
    }

    [Fact]
    public void PreserveUnsavedDwgs_Scenario3_TeammateSync_IgnoresChunkMismatch_PullsFresherPin_AndOverlaysOnNewerBaseExport()
    {
        DateTime t0 = new(2026, 12, 3, 10, 0, 0, DateTimeKind.Utc);
        string cadDir = Path.Combine(_tempDir, "Scen3Cad");
        string masterDwg = CreateDummyFile(cadDir, "Master.dwg", "M-V1", t0);
        string xrefDwg = CreateDummyFile(cadDir, "Xref1.dwg", "X-V1", t0);
        string extraDwg = CreateDummyFile(cadDir, "Extra1.dwg", "E-V1", t0);

        Vec3d origin = new(40_000, 50_000, 1_000);
        double[] originArr = [origin.X, origin.Y, origin.Z];

        var (hostV1, hostChunkV1) = BuildLockedLayer(IncrementalRefreshPlanner.HostLayerKey, "Master", masterDwg, true, origin, origin, t0, 4, 2);
        var (xrefV1, xrefChunkV1) = BuildLockedLayer("XREF:Xref1:IDENTITY", "Xref1", xrefDwg, false, origin, new Vec3d(44_000, 50_000, 1_000), t0, 4, 2);
        var (extraV1, extraChunkV1, _) = BuildIndependentFederatedLayer(extraDwg, "Extra1", DrawingUnit.Millimeters, new Vec3d(48_000, 50_000, 1_000), t0, 4, 2);

        List<P3dViewSourceLayer> baseV1Layers = [CloneWithSlice(hostV1.Layer, 0, 1), CloneWithSlice(xrefV1.Layer, 1, 1)];
        string p3dPath = Path.Combine(_tempDir, "SharedModel.p3dview");
        const string pin1Review = """{"version":2,"updatedAt":1770002000000,"reviewPins":[{"id":1,"title":"Pin 1"}],"viewpoints":[]}""";

        P3dViewContainer.Write(p3dPath, new P3dViewWriteInput
        {
            ExportId = "base-export-v1",
            ModelTitle = "Shared Plant",
            Unit = "mm",
            WorldOriginCad = originArr,
            SourceLink = P3dViewContainer.BuildSourceLinkFromLayers(baseV1Layers, null),
            SourceLayers = baseV1Layers,
            Chunks = [hostChunkV1, xrefChunkV1],
            ReviewJson = pin1Review,
            ReviewUpdatedAt = 1770002000000L,
            ReviewPinsCount = 1,
            TotalComponents = hostV1.Layer.ComponentCount + xrefV1.Layer.ComponentCount,
            TotalTriangles = hostV1.Layer.TriangleCount + xrefV1.Layer.TriangleCount
        }, password: null);

        string regPath = Path.Combine(_tempDir, "scen3_reg.json");
        using var hostA = new DesktopSessionHost(new DwgLinkRegistry(regPath));
        Assert.True(hostA.OpenFile(p3dPath).Ok);

        // User A appends Extra1.dwg without saving (_layersDirty = true; 3 chunks in RAM vs 2 on disk)
        DesktopRefreshApplyResult appendRes = hostA.ApplyFederatedLayerMutationsAtomic([extraV1], null);
        Assert.True(appendRes.Ok, appendRes.Message);
        Assert.True(hostA.HasUnsavedLayerChanges);

        // 1) CheckDiskModelChanged MUST ignore ChunkCount mismatch while _layersDirty == true!
        var noChange = hostA.CheckDiskModelChanged();
        Assert.False(noChange.HasUpdate, $"Unexpected disk update banner: {noChange.Summary}");

        // 2) Teammate saves fresher Pin 2 to disk (same base exportId)
        using (var hostB = new DesktopSessionHost(new DwgLinkRegistry(regPath)))
        {
            Assert.True(hostB.OpenFile(p3dPath).Ok);
            const string pin2Review = """{"version":2,"updatedAt":1770002050000,"reviewPins":[{"id":1,"title":"Pin 1"},{"id":2,"title":"Teammate Pin 2"}],"viewpoints":[]}""";
            DesktopSaveResult saveB = hostB.HandleSave(new DesktopSaveRequest
            {
                ReviewJson = pin2Review,
                ReviewUpdatedAt = 1770002050000L,
                ReviewPinsCount = 2
            });
            Assert.True(saveB.Ok, saveB.Message);
        }

        var revCheck = hostA.CheckDiskModelChanged();
        Assert.True(revCheck.HasUpdate);
        Assert.False(revCheck.IsNewModel);

        // HandleSync pulls Teammate Pin 2 via tail-only read WITHOUT wiping unsaved Extra1.dwg!
        DesktopSyncResult revSync = hostA.HandleSync();
        Assert.Equal("updated", revSync.Status);
        Assert.Contains("Teammate Pin 2", revSync.ReviewJson);
        Assert.True(hostA.HasUnsavedLayerChanges);
        Assert.Equal(3, hostA.SourceLayers!.Count);
        Assert.Equal(extraV1.Layer.LayerKey, hostA.SourceLayers[2].LayerKey);
        Assert.True(extraChunkV1.SequenceEqual(hostA.GetSnapshot().Chunks[2]));

        // 3) Disk gets a genuinely newer unencrypted base export (diskExportId != _baseDiskExportId)
        DateTime t1 = t0.AddMinutes(15);
        var (hostV2, hostChunkV2) = BuildLockedLayer(IncrementalRefreshPlanner.HostLayerKey, "Master", masterDwg, true, origin, new Vec3d(40_500, 50_000, 1_000), t1, 9, 3);
        var (xrefV2, xrefChunkV2) = BuildLockedLayer("XREF:Xref1:IDENTITY", "Xref1", xrefDwg, false, origin, new Vec3d(44_500, 50_000, 1_000), t1, 9, 3);
        List<P3dViewSourceLayer> baseV2Layers = [CloneWithSlice(hostV2.Layer, 0, 1), CloneWithSlice(xrefV2.Layer, 1, 1)];
        const string pin3Review = """{"version":2,"updatedAt":1770002090000,"reviewPins":[{"id":1,"title":"Pin 1"},{"id":2,"title":"Teammate Pin 2"},{"id":3,"title":"Base V2 Pin 3"}],"viewpoints":[]}""";

        P3dViewContainer.Write(p3dPath, new P3dViewWriteInput
        {
            ExportId = "base-export-v2",
            ModelTitle = "Shared Plant",
            Unit = "mm",
            WorldOriginCad = originArr,
            SourceLink = P3dViewContainer.BuildSourceLinkFromLayers(baseV2Layers, null),
            SourceLayers = baseV2Layers,
            Chunks = [hostChunkV2, xrefChunkV2],
            ReviewJson = pin3Review,
            ReviewUpdatedAt = 1770002090000L,
            ReviewPinsCount = 3,
            TotalComponents = hostV2.Layer.ComponentCount + xrefV2.Layer.ComponentCount,
            TotalTriangles = hostV2.Layer.TriangleCount + xrefV2.Layer.TriangleCount
        }, password: null);

        var newBaseCheck = hostA.CheckDiskModelChanged();
        Assert.True(newBaseCheck.HasUpdate);
        Assert.True(newBaseCheck.IsNewModel);

        // HandleSync reloads new base V2 AND preserves unsaved Extra1.dwg on top (_layersDirty stays true!)
        DesktopSyncResult newBaseSync = hostA.HandleSync();
        Assert.Equal("new-model", newBaseSync.Status);
        Assert.True(hostA.HasUnsavedLayerChanges);
        Assert.False(hostA.CheckDiskModelChanged().HasUpdate); // Updated _baseDiskExportId -> no infinite sync loop!
        Assert.Equal(3, hostA.SourceLayers!.Count);
        Assert.Equal(extraV1.Layer.LayerKey, hostA.SourceLayers[2].LayerKey);
        DesktopModelSnapshot mergedSnap = hostA.GetSnapshot();
        Assert.True(hostChunkV2.SequenceEqual(mergedSnap.Chunks[0]));
        Assert.True(xrefChunkV2.SequenceEqual(mergedSnap.Chunks[1]));
        Assert.True(extraChunkV1.SequenceEqual(mergedSnap.Chunks[2]));
        Assert.Contains("Base V2 Pin 3", mergedSnap.ReviewJson);

        // Subsequent Save succeeds without export-mismatch and writes V2 base + Extra1.dwg atomically
        DesktopSaveResult saveMerged = hostA.HandleSave(new DesktopSaveRequest
        {
            ReviewJson = mergedSnap.ReviewJson,
            ReviewUpdatedAt = newBaseSync.UpdatedAt,
            ReviewPinsCount = 3
        });
        Assert.True(saveMerged.Ok, saveMerged.Message);
        Assert.False(saveMerged.Conflict);
        Assert.False(hostA.HasUnsavedLayerChanges);

        P3dViewOpenResult persisted = P3dViewContainer.OpenFull(p3dPath);
        Assert.Equal(3, persisted.Chunks.Count);
        Assert.True(hostChunkV2.SequenceEqual(persisted.Chunks[0]));
        Assert.True(xrefChunkV2.SequenceEqual(persisted.Chunks[1]));
        Assert.True(extraChunkV1.SequenceEqual(persisted.Chunks[2]));
    }

    [Fact]
    public void PreserveUnsavedDwgs_Scenario4_AutoCadIpcStagingFallback_PreservesFederatedDwgs_AndKeepsDiskUntouchedWhenDirty()
    {
        DateTime t0 = new(2026, 12, 4, 11, 0, 0, DateTimeKind.Utc);
        string cadDir = Path.Combine(_tempDir, "Scen4Cad");
        string masterDwg = CreateDummyFile(cadDir, "Master.dwg", "M-V1", t0);
        string xrefDwg = CreateDummyFile(cadDir, "Xref1.dwg", "X-V1", t0);
        string extraDwg = CreateDummyFile(cadDir, "Extra1.dwg", "E-V1", t0);

        Vec3d origin = new(60_000, 70_000, 2_000);
        double[] originArr = [origin.X, origin.Y, origin.Z];
        const string password = "IpcFallback!2027";

        var (hostV1, hostChunkV1) = BuildLockedLayer(IncrementalRefreshPlanner.HostLayerKey, "Master", masterDwg, true, origin, origin, t0, 4, 2);
        var (xrefV1, xrefChunkV1) = BuildLockedLayer("XREF:Xref1:IDENTITY", "Xref1", xrefDwg, false, origin, new Vec3d(63_000, 70_000, 2_000), t0, 4, 2);
        var (extraV1, extraChunkV1, _) = BuildIndependentFederatedLayer(extraDwg, "Extra1", DrawingUnit.Millimeters, new Vec3d(66_000, 70_000, 2_000), t0, 4, 2);

        List<P3dViewSourceLayer> initLayers = [CloneWithSlice(hostV1.Layer, 0, 1), CloneWithSlice(xrefV1.Layer, 1, 1)];
        string p3dPath = Path.Combine(_tempDir, "IpcMaster.p3dview");
        P3dViewContainer.Write(p3dPath, new P3dViewWriteInput
        {
            ExportId = "ipc-master-v1",
            ModelTitle = "IPC Master",
            Unit = "mm",
            WorldOriginCad = originArr,
            SourceLink = P3dViewContainer.BuildSourceLinkFromLayers(initLayers, null),
            SourceLayers = initLayers,
            Chunks = [hostChunkV1, xrefChunkV1],
            ReviewJson = """{"version":2,"updatedAt":1770003000000,"reviewPins":[{"id":1,"title":"IPC Pin"}],"viewpoints":[]}""",
            ReviewUpdatedAt = 1770003000000L,
            ReviewPinsCount = 1,
            TotalComponents = hostV1.Layer.ComponentCount + xrefV1.Layer.ComponentCount,
            TotalTriangles = hostV1.Layer.TriangleCount + xrefV1.Layer.TriangleCount
        }, password);

        string diskShaBefore = ComputeFileSha256(p3dPath);
        using var host = new DesktopSessionHost(new DwgLinkRegistry(Path.Combine(_tempDir, "scen4_reg.json")));
        Assert.True(host.OpenFile(p3dPath, password).Ok);

        // Append Extra1.dwg (NO Save -> _layersDirty = true)
        Assert.True(host.ApplyFederatedLayerMutationsAtomic([extraV1], null).Ok);
        Assert.True(host.HasUnsavedLayerChanges);
        Assert.Equal(diskShaBefore, ComputeFileSha256(p3dPath));

        // Build IPC staging file (SourceLayers == null, just like FinalizeIpcRefresh StageOnlyForEncrypted)
        var (hostV2, hostChunkV2) = BuildLockedLayer(IncrementalRefreshPlanner.HostLayerKey, "Master", masterDwg, true, origin, new Vec3d(60_500, 70_000, 2_000), t0.AddMinutes(5), 8, 4);
        var stagingPayload = new DwgStagingPayload
        {
            ExportId = "ipc-staged-v2",
            ModelTitle = "IPC Master",
            Unit = "mm",
            WorldOriginCad = originArr,
            SourceLink = new DwgSourceLinkMetadata
            {
                MasterDwg = DwgLinkTracker.CaptureFileStamp(masterDwg, "Master.dwg", isXref: false),
                Xrefs = [DwgLinkTracker.CaptureFileStamp(xrefDwg, "Xref1.dwg", isXref: true)]
            },
            SourceLayers = null,
            Chunks = [hostChunkV2],
            TotalComponents = hostV2.Layer.ComponentCount,
            TotalTriangles = hostV2.Layer.TriangleCount
        };
        string stagingPath = DwgStagingPayload.WriteToFile(stagingPayload);

        DesktopRefreshApplyResult ipcApply = host.ApplyRefreshedStagingAtomic(stagingPath);
        Assert.True(ipcApply.Ok, ipcApply.Message);
        Assert.False(File.Exists(stagingPath)); // Staging file always cleaned up in finally

        // Unsaved Extra1.dwg preserved bit-for-bit AND disk STILL untouched while _layersDirty == true!
        Assert.Equal(diskShaBefore, ComputeFileSha256(p3dPath));
        Assert.True(host.HasUnsavedLayerChanges);
        Assert.Equal(2, host.SourceLayers!.Count);
        Assert.Equal(IncrementalRefreshPlanner.HostLayerKey, host.SourceLayers[0].LayerKey);
        Assert.Equal(extraV1.Layer.LayerKey, host.SourceLayers[1].LayerKey);
        DesktopModelSnapshot snap = host.GetSnapshot();
        Assert.True(hostChunkV2.SequenceEqual(snap.Chunks[0]));
        Assert.True(extraChunkV1.SequenceEqual(snap.Chunks[1]));
        Assert.Contains(host.SourceLink!.Xrefs, x => string.Equals(x.Path, extraDwg, StringComparison.OrdinalIgnoreCase));

        // Save commits IPC refreshed Master + preserved Extra1.dwg to encrypted .p3dview with 0 password prompts
        DesktopSaveResult saveRes = host.HandleSave(new DesktopSaveRequest
        {
            ReviewJson = snap.ReviewJson,
            ReviewUpdatedAt = 1770003000000L,
            ReviewPinsCount = 1
        });
        Assert.True(saveRes.Ok, saveRes.Message);
        Assert.False(host.HasUnsavedLayerChanges);

        P3dViewOpenResult reopened = P3dViewContainer.OpenFull(p3dPath, password);
        try
        {
            Assert.True(reopened.Manifest.Encrypted);
            Assert.Equal(2, reopened.Chunks.Count);
            Assert.True(hostChunkV2.SequenceEqual(reopened.Chunks[0]));
            Assert.True(extraChunkV1.SequenceEqual(reopened.Chunks[1]));
            Assert.Equal(extraV1.Layer.LayerKey, reopened.Manifest.SourceLayers![1].LayerKey);
        }
        finally
        {
            P3dViewContainer.ZeroKey(reopened.DerivedKey);
        }
    }

    [Fact]
    public void PreserveUnsavedDwgs_Scenario5_LegacySingleBlobP3dView_UnsavedAppendDwg_FullWithLayerReuseRefresh_PreservesBoth()
    {
        DateTime t0 = new(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc);
        string cadDir = Path.Combine(_tempDir, "Scen5Cad");
        string masterDwg = CreateDummyFile(cadDir, "LegacyMaster.dwg", "LM-V1", t0);
        string xrefDwg = CreateDummyFile(cadDir, "LegacyXref.dwg", "LX-V1", t0);
        string extraDwg = CreateDummyFile(cadDir, "ExtraFed.dwg", "EF-V1", t0);

        Vec3d origin = new(80_000, 90_000, 500);
        double[] originArr = [origin.X, origin.Y, origin.Z];
        byte[] legacyBaseChunk = CreateAppendedAreaPackage("Legacy_Master_Blob", origin);
        var (extraEntry, extraChunk, _) = BuildIndependentFederatedLayer(
            extraDwg, "ExtraFed", DrawingUnit.Millimeters, new Vec3d(95_000, 90_000, 500), t0, new FileInfo(extraDwg).Length, pipeCount: 2);

        // Legacy single-blob .p3dview (SourceLayers == null, linked to LegacyMaster.dwg + LegacyXref.dwg)
        string legacyPath = Path.Combine(_tempDir, "LegacySingleBlob.p3dview");
        P3dViewContainer.Write(legacyPath, new P3dViewWriteInput
        {
            ExportId = "legacy-single-v1",
            ModelTitle = "Legacy Plant",
            Unit = "mm",
            WorldOriginCad = originArr,
            SourceLink = new DwgSourceLinkMetadata
            {
                MasterDwg = DwgLinkTracker.CaptureFileStamp(masterDwg, "LegacyMaster.dwg", isXref: false),
                Xrefs = [DwgLinkTracker.CaptureFileStamp(xrefDwg, "LegacyXref.dwg", isXref: true)]
            },
            SourceLayers = null,
            Chunks = [legacyBaseChunk],
            TotalComponents = 1,
            TotalTriangles = 24
        }, password: null);

        string legacySha = ComputeFileSha256(legacyPath);
        using var host = new DesktopSessionHost(new DwgLinkRegistry(Path.Combine(_tempDir, "scen5_reg.json")));
        Assert.True(host.OpenFile(legacyPath).Ok);
        Assert.Null(host.SourceLayers);

        // Unsaved append ExtraFed.dwg -> soft-upgrades in-memory to [HOST, DWG:ExtraFed], disk still legacy single-blob!
        Assert.True(host.ApplyFederatedLayerMutationsAtomic([extraEntry], null).Ok);
        Assert.True(host.HasUnsavedLayerChanges);
        Assert.Equal(legacySha, ComputeFileSha256(legacyPath));
        Assert.Equal(2, host.SourceLayers!.Count);
        Assert.Equal(IncrementalRefreshPlanner.HostLayerKey, host.SourceLayers[0].LayerKey);
        Assert.Equal(extraEntry.Layer.LayerKey, host.SourceLayers[1].LayerKey);

        // Modify LegacyMaster.dwg -> FullWithLayerReuse upgrades Master into [HOST, XREF:LegacyXref] while preserving ExtraFed!
        DateTime t1 = t0.AddMinutes(8);
        File.WriteAllText(masterDwg, "LM-V2-UPDATED", Encoding.UTF8);
        File.SetLastWriteTimeUtc(masterDwg, t1);

        IncrementalRefreshPlan plan = IncrementalRefreshPlanner.PlanRefresh(host.SourceLayers, host.SourceLink);
        Assert.Equal(IncrementalRefreshPlanKind.FullWithLayerReuse, plan.Kind);
        Assert.Contains(plan.ReusableLayers, l => l.LayerKey == extraEntry.Layer.LayerKey);

        var (hostUpgraded, hostUpgradedChunk) = BuildLockedLayer(
            IncrementalRefreshPlanner.HostLayerKey, "LegacyMaster", masterDwg, true, origin, origin, t1, new FileInfo(masterDwg).Length, 3);
        var (xrefUpgraded, xrefUpgradedChunk) = BuildLockedLayer(
            "XREF:LegacyXref:IDENTITY", "LegacyXref", xrefDwg, false, origin, new Vec3d(84_000, 90_000, 500), t0, new FileInfo(xrefDwg).Length, 2);

        // Even if OrderedLayers omits ExtraFed, SpliceOrderedLayers defense-in-depth preserves ExtraFed bit-for-bit!
        DesktopRefreshApplyResult refreshRes = host.ApplyBackgroundRefreshAtomic(new BackgroundRefreshRunResult
        {
            Ok = true,
            PlanKind = IncrementalRefreshPlanKind.FullWithLayerReuse,
            IsFullLayerSet = true,
            ExportId = "legacy-upgraded-v2",
            ModelTitle = "Legacy Plant",
            Unit = "mm",
            WorldOriginCad = originArr,
            OrderedLayers = [hostUpgraded, xrefUpgraded]
        });
        Assert.True(refreshRes.Ok, refreshRes.Message);
        Assert.Equal(legacySha, ComputeFileSha256(legacyPath)); // Disk STILL untouched until Save!
        Assert.True(host.HasUnsavedLayerChanges);
        Assert.Equal(3, host.SourceLayers!.Count);
        Assert.Equal(IncrementalRefreshPlanner.HostLayerKey, host.SourceLayers[0].LayerKey);
        Assert.Equal("XREF:LegacyXref:IDENTITY", host.SourceLayers[1].LayerKey);
        Assert.Equal(extraEntry.Layer.LayerKey, host.SourceLayers[2].LayerKey);

        DesktopModelSnapshot snap = host.GetSnapshot();
        Assert.True(hostUpgradedChunk.SequenceEqual(snap.Chunks[0]));
        Assert.True(xrefUpgradedChunk.SequenceEqual(snap.Chunks[1]));
        Assert.True(extraChunk.SequenceEqual(snap.Chunks[2]));

        // Save persists the upgraded multi-layer model + appended DWG to disk
        DesktopSaveResult saveRes = host.HandleSave(new DesktopSaveRequest { ReviewJson = "{}" });
        Assert.True(saveRes.Ok, saveRes.Message);
        Assert.False(host.HasUnsavedLayerChanges);

        P3dViewOpenResult persisted = P3dViewContainer.OpenFull(legacyPath);
        Assert.Equal(3, persisted.Chunks.Count);
        Assert.Equal(3, persisted.Manifest.SourceLayers!.Count);
        Assert.True(hostUpgradedChunk.SequenceEqual(persisted.Chunks[0]));
        Assert.True(xrefUpgradedChunk.SequenceEqual(persisted.Chunks[1]));
        Assert.True(extraChunk.SequenceEqual(persisted.Chunks[2]));
    }

    [Fact]
    public void PreserveUnsavedDwgs_Scenario6_WelcomeScreenUnsavedFederatedSession_RefreshModifiedDwg_KeepsBothIntact()
    {
        DateTime t0 = new(2026, 12, 6, 14, 0, 0, DateTimeKind.Utc);
        string cadDir = Path.Combine(_tempDir, "Scen6Cad");
        string dwgA = CreateDummyFile(cadDir, "Area_A.dwg", "A-V1", t0);
        string dwgB = CreateDummyFile(cadDir, "Area_B.dwg", "B-V1", t0);

        var (entryAV1, chunkAV1, originA) = BuildIndependentFederatedLayer(
            dwgA, "Area_A", DrawingUnit.Millimeters, new Vec3d(15_000, 25_000, 1_200), t0, new FileInfo(dwgA).Length, pipeCount: 2);
        var (entryBV1, chunkBV1, _) = BuildIndependentFederatedLayer(
            dwgB, "Area_B", DrawingUnit.Millimeters, new Vec3d(30_000, 25_000, 1_200), t0, new FileInfo(dwgB).Length, pipeCount: 2);

        using var host = new DesktopSessionHost(new DwgLinkRegistry(Path.Combine(_tempDir, "scen6_reg.json")));
        Assert.False(host.HasOpenModel);

        // Open 2 DWGs directly from Welcome screen (_currentFilePath == null)
        DesktopRefreshApplyResult openRes = host.ApplyFederatedLayerMutationsAtomic(
            addedOrReplacedLayers: [entryAV1, entryBV1],
            removedLayerKeys: null,
            fallbackOriginCad: originA,
            fallbackUnit: "mm",
            fallbackModelTitle: "Welcome Multi-DWG");
        Assert.True(openRes.Ok, openRes.Message);
        Assert.Null(host.CurrentFilePath);
        Assert.True(host.HasUnsavedLayerChanges);
        Assert.True(host.HasUnsavedStructuralChanges);

        // Modify ONLY Area_A.dwg on disk -> planner picks IncrementalXrefsOnly (Area_A modified, Area_B reusable)
        DateTime t1 = t0.AddMinutes(6);
        File.WriteAllText(dwgA, "A-V2-MODIFIED", Encoding.UTF8);
        File.SetLastWriteTimeUtc(dwgA, t1);

        IncrementalRefreshPlan plan = IncrementalRefreshPlanner.PlanRefresh(host.SourceLayers, host.SourceLink);
        Assert.Equal(IncrementalRefreshPlanKind.IncrementalXrefsOnly, plan.Kind);
        Assert.Single(plan.ModifiedLayers);
        Assert.Equal(entryAV1.Layer.LayerKey, plan.ModifiedLayers[0].LayerKey);
        Assert.Single(plan.ReusableLayers);
        Assert.Equal(entryBV1.Layer.LayerKey, plan.ReusableLayers[0].LayerKey);

        // Apply IncrementalXrefsOnly background refresh to unsaved session (_currentFilePath == null)
        var (entryAV2, chunkAV2, _) = BuildIndependentFederatedLayer(
            dwgA, "Area_A", DrawingUnit.Millimeters, new Vec3d(15_500, 25_000, 1_200), t1, new FileInfo(dwgA).Length, pipeCount: 4);

        var runResult = new BackgroundRefreshRunResult
        {
            Ok = true,
            PlanKind = IncrementalRefreshPlanKind.IncrementalXrefsOnly,
            IsFullLayerSet = false,
            WorldOriginCad = originA,
            LayerReplacements = new Dictionary<string, (List<byte[]> Chunks, P3dViewSourceLayer Layer)>(StringComparer.OrdinalIgnoreCase)
            {
                [entryAV2.Layer.LayerKey] = ([chunkAV2], entryAV2.Layer)
            }
        };

        DesktopRefreshApplyResult refreshRes = host.ApplyBackgroundRefreshAtomic(runResult);
        Assert.True(refreshRes.Ok, refreshRes.Message);
        Assert.Null(host.CurrentFilePath);
        Assert.True(host.HasUnsavedLayerChanges);
        Assert.True(host.HasUnsavedStructuralChanges);
        Assert.Equal(originA, host.WorldOriginCad);
        Assert.Equal(2, host.SourceLayers!.Count);
        Assert.Equal(entryAV2.Layer.LayerKey, host.SourceLayers[0].LayerKey);
        Assert.Equal(entryBV1.Layer.LayerKey, host.SourceLayers[1].LayerKey);

        DesktopModelSnapshot snap = host.GetSnapshot();
        Assert.Equal(2, snap.Chunks.Count);
        Assert.True(chunkAV2.SequenceEqual(snap.Chunks[0]), "Modified Area_A must be updated.");
        Assert.True(chunkBV1.SequenceEqual(snap.Chunks[1]), "Unchanged Area_B must be preserved bit-for-bit.");

        // Save As persists both updated Area_A and unchanged Area_B into a valid .p3dview
        string outP3d = Path.Combine(_tempDir, "WelcomeRefreshed.p3dview");
        DesktopSaveResult saveAsRes = host.HandleSave(new DesktopSaveRequest
        {
            ReviewJson = "{}",
            SaveAs = true,
            TargetPath = outP3d
        });
        Assert.True(saveAsRes.Ok, saveAsRes.Message);
        Assert.False(host.HasUnsavedLayerChanges);
        Assert.False(host.HasUnsavedStructuralChanges);

        P3dViewOpenResult reopened = P3dViewContainer.OpenFull(outP3d);
        Assert.Equal(2, reopened.Chunks.Count);
        Assert.True(chunkAV2.SequenceEqual(reopened.Chunks[0]));
        Assert.True(chunkBV1.SequenceEqual(reopened.Chunks[1]));
        Assert.Equal(originA, reopened.Manifest.WorldOriginCad);
    }

    private static string ComputeFileSha256(string filePath)
    {
        byte[] bytes = File.ReadAllBytes(filePath);
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    private static (LayeredStagingEntry Entry, byte[] ChunkBytes) BuildLockedLayer(
        string layerKey,
        string sourceName,
        string dwgPath,
        bool isHost,
        Vec3d lockedOriginCad,
        Vec3d baseCadPoint,
        DateTime lastWriteUtc,
        long fileSizeBytes,
        int pipeCount = 2)
    {
        var raw = new RawSceneData
        {
            ModelTitle = sourceName,
            SourceUnit = DrawingUnit.Millimeters,
            MetersPerUnit = 0.001
        };

        for (int i = 0; i < pipeCount; i++)
        {
            int cid = i + 1;
            var comp = new ComponentRecord
            {
                CompId = cid,
                SourceModel = sourceName,
                Category = "Piping",
                LineNumber = $"200-{sourceName}-{cid:D2}",
                Size = "200",
                Spec = "CS150",
                Service = "Process",
                PartType = "Pipe",
                Tag = $"{sourceName}-L{cid}"
            };
            comp.Properties["Handle"] = $"{sourceName}_LH{cid:X2}";
            raw.Components.Add(comp);

            Vec3d p0 = new(baseCadPoint.X + i * 1000.0, baseCadPoint.Y, baseCadPoint.Z);
            Vec3d p1 = new(p0.X + 1500.0, p0.Y, p0.Z);
            raw.Pipes.Add(new ParametricPipeRecord
            {
                CompId = cid,
                StartCad = p0,
                EndCad = p1,
                OuterRadiusCad = 100.0
            });
        }

        CompiledScene compiled = SceneCompiler.Compile(raw, new ExportOptions
        {
            Mode = OutputMode.DesktopPackage,
            ModelTitle = sourceName,
            FixedWorldOriginCad = lockedOriginCad
        });
        byte[] chunk = P3dwSerializer.WriteFullPackage(compiled);

        var layer = new P3dViewSourceLayer
        {
            LayerKey = layerKey,
            SourceName = sourceName,
            SourceDwgPath = dwgPath,
            IsHost = isHost,
            LastWriteUtc = lastWriteUtc,
            FileSizeBytes = fileSizeBytes,
            FirstChunkIndex = 0,
            ChunkCount = 1,
            ComponentCount = compiled.Components.Count,
            TriangleCount = compiled.TotalTriangles
        };

        return (new LayeredStagingEntry { Layer = layer, Reused = false, Chunks = [chunk] }, chunk);
    }

    private static P3dViewSourceLayer CloneWithSlice(P3dViewSourceLayer src, int firstChunkIndex, int chunkCount)
    {
        P3dViewSourceLayer clone = src.Clone();
        clone.FirstChunkIndex = firstChunkIndex;
        clone.ChunkCount = chunkCount;
        return clone;
    }

    private static double[] ReadDoubleArray(JsonElement obj, string propName)
    {
        JsonElement arr = obj.GetProperty(propName);
        var vals = new double[arr.GetArrayLength()];
        int i = 0;
        foreach (JsonElement item in arr.EnumerateArray())
            vals[i++] = item.GetDouble();
        return vals;
    }

    private static void AssertDoubleArrayClose(double[] actual, double[] expected, double tolerance, string label)
    {
        Assert.Equal(expected.Length, actual.Length);
        for (int i = 0; i < expected.Length; i++)
        {
            double diff = Math.Abs(actual[i] - expected[i]);
            Assert.True(
                diff <= tolerance,
                $"{label}[{i}] drift exceeded tolerance {tolerance}: actual={actual[i]}, expected={expected[i]}, diff={diff}");
        }
    }
}
