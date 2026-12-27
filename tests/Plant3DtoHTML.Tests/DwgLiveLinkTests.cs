using System.Diagnostics;
using System.IO.Pipes;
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

public sealed class DwgLiveLinkTests : IDisposable
{
    private readonly string _tempDir;

    public DwgLiveLinkTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "P3D_DwgLiveLinkTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Ignore transient cleanup lock races (e.g. headless Chrome profile files)
        }
    }

    private static string GetRepoRoot() =>
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));

    private static string CreateDummyDwgFile(string dir, string fileName, string content, DateTime? lastWriteUtc = null)
    {
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, fileName);
        File.WriteAllText(path, content, Encoding.UTF8);
        if (lastWriteUtc.HasValue)
            File.SetLastWriteTimeUtc(path, lastWriteUtc.Value);
        return path;
    }

    private static RawSceneData CreateShiftedPlantScene(
        string title,
        double offsetXmm,
        double offsetYmm,
        double offsetZmm,
        DwgSourceLinkMetadata? sourceLink = null,
        bool includeExtraDistantPipe = false)
    {
        double mpu = CoordinateConverter.GetMetersPerUnit(DrawingUnit.Millimeters);
        var raw = new RawSceneData
        {
            ModelTitle = title,
            SourceUnit = DrawingUnit.Millimeters,
            MetersPerUnit = mpu,
            SourceLink = sourceLink
        };

        var c1 = new ComponentRecord
        {
            CompId = 1,
            SourceModel = "Master_Piping.dwg",
            Category = "Piping",
            LineNumber = "100-P-001",
            Size = "200",
            Spec = "CS150",
            Service = "Process",
            PartType = "Pipe",
            Tag = "P-1001"
        };
        c1.Properties["Handle"] = "A10F";
        raw.Components.Add(c1);
        raw.Pipes.Add(new ParametricPipeRecord
        {
            CompId = 1,
            StartCad = new Vec3d(10_000 + offsetXmm, 20_000 + offsetYmm, 3_000 + offsetZmm),
            EndCad = new Vec3d(16_000 + offsetXmm, 20_000 + offsetYmm, 3_000 + offsetZmm),
            OuterRadiusCad = 109.55,
            InsulationRadiusCad = 159.55
        });

        var c2 = new ComponentRecord
        {
            CompId = 2,
            SourceModel = "Xref_Steel.dwg",
            Category = "Structure",
            LineNumber = "Structure",
            Size = "W250x49",
            Spec = "A992",
            PartType = "Steel Beam",
            Tag = "B-201"
        };
        c2.Properties["Handle"] = "B20C";
        raw.Components.Add(c2);
        raw.Pipes.Add(new ParametricPipeRecord
        {
            CompId = 2,
            StartCad = new Vec3d(10_000 + offsetXmm, 22_000 + offsetYmm, 4_500 + offsetZmm),
            EndCad = new Vec3d(16_000 + offsetXmm, 22_000 + offsetYmm, 4_500 + offsetZmm),
            OuterRadiusCad = 80.0,
            InsulationRadiusCad = 0.0
        });

        if (includeExtraDistantPipe)
        {
            // Adds geometry +100 m away so the natural bounding-box center shifts by +50 m!
            var c3 = new ComponentRecord
            {
                CompId = 3,
                SourceModel = "Master_Piping.dwg",
                Category = "Piping",
                LineNumber = "100-P-099",
                Size = "300",
                Spec = "CS150",
                Service = "Steam",
                PartType = "Pipe",
                Tag = "P-1099"
            };
            c3.Properties["Handle"] = "C30D";
            raw.Components.Add(c3);
            raw.Pipes.Add(new ParametricPipeRecord
            {
                CompId = 3,
                StartCad = new Vec3d(110_000 + offsetXmm, 120_000 + offsetYmm, 53_000 + offsetZmm),
                EndCad = new Vec3d(116_000 + offsetXmm, 120_000 + offsetYmm, 53_000 + offsetZmm),
                OuterRadiusCad = 161.9,
                InsulationRadiusCad = 211.9
            });
        }

        return raw;
    }

    // =========================================================================
    // 1. DwgLinkTracker & DwgLinkRegistry Tests
    // =========================================================================

    [Fact]
    public void DwgLinkTracker_DetectsUpToDate_MasterXrefAppendedModified_Missing_And2sSmbTolerance()
    {
        DateTime baseUtc = new(2026, 6, 15, 10, 0, 0, DateTimeKind.Utc);
        string masterDwg = CreateDummyDwgFile(_tempDir, "Master_Unit100.dwg", "MASTER-DWG-V1", baseUtc);
        string xrefDwg = CreateDummyDwgFile(_tempDir, "Xref_Piping_A1.dwg", "XREF-DWG-V1", baseUtc);
        string appendedDwg = CreateDummyDwgFile(_tempDir, "Area200_Steel.dwg", "APPENDED-DWG-V1", baseUtc);

        // Build an appended .p3dweb carrying its own sourceLink in the P3DW header
        var appendedSourceLink = new DwgSourceLinkMetadata
        {
            MasterDwg = DwgLinkTracker.CaptureFileStamp(appendedDwg, "Area200_Steel.dwg", isXref: false),
            LastExportUtc = baseUtc.ToString("O")
        };
        RawSceneData appScene = CreateShiftedPlantScene("Area 200 Steel", 5_000, 0, 0, appendedSourceLink);
        string appP3dwebPath = Path.Combine(_tempDir, "Area200_Steel.p3dweb");
        HtmlPackager.Export(appScene, new ExportOptions
        {
            Mode = OutputMode.AreaPackage,
            OutputPath = appP3dwebPath,
            ModelTitle = "Area 200 Steel",
            LinkToSourceDwg = true,
            OpenAfterExport = false
        });
        var appendedPkg = new P3dViewAppendedPackage("Area 200 Steel", File.ReadAllBytes(appP3dwebPath));
        List<DwgFileStamp> appendedStamps = DwgLinkTracker.ExtractAppendedSourceStamps([appendedPkg]);
        Assert.Single(appendedStamps);
        Assert.Equal("Area200_Steel.dwg", appendedStamps[0].Name);

        var link = new DwgSourceLinkMetadata
        {
            MasterDwg = DwgLinkTracker.CaptureFileStamp(masterDwg, "Master_Unit100.dwg", isXref: false),
            Xrefs = [DwgLinkTracker.CaptureFileStamp(xrefDwg, "Xref_Piping_A1.dwg", isXref: true)],
            LastExportUtc = baseUtc.ToString("O")
        };

        // 1) All up to date
        DwgChangeCheckResult r0 = DwgLinkTracker.CheckLinkStatus(link, appendedStamps);
        Assert.Equal(DwgFileChangeStatus.UpToDate, r0.OverallStatus);
        Assert.False(r0.HasModifications);
        Assert.True(r0.HasAnyAccessibleSource);
        Assert.Equal(3, r0.AllFiles.Count);

        // 2) SMB/FAT <= 2.0s timestamp drift with identical file size -> MUST remain UpToDate!
        File.SetLastWriteTimeUtc(masterDwg, baseUtc.AddSeconds(1.8));
        File.SetLastWriteTimeUtc(xrefDwg, baseUtc.AddSeconds(-2.0));
        DwgChangeCheckResult rTol = DwgLinkTracker.CheckLinkStatus(link, appendedStamps);
        Assert.Equal(DwgFileChangeStatus.UpToDate, rTol.OverallStatus);
        Assert.False(rTol.HasModifications);

        // 3) > 2.0s timestamp change on Master DWG -> Modified
        File.SetLastWriteTimeUtc(masterDwg, baseUtc.AddSeconds(5.0));
        DwgChangeCheckResult rMasterMod = DwgLinkTracker.CheckLinkStatus(link, appendedStamps);
        Assert.Equal(DwgFileChangeStatus.Modified, rMasterMod.OverallStatus);
        Assert.True(rMasterMod.HasModifications);
        Assert.Single(rMasterMod.ModifiedFiles);
        Assert.Equal("Master_Unit100.dwg", rMasterMod.ModifiedFiles[0].Name);
        Assert.False(rMasterMod.ModifiedFiles[0].IsXref);
        Assert.False(rMasterMod.ModifiedFiles[0].IsAppendedSource);

        // Restore master, modify XREF DWG size only (same timestamp!) -> Modified
        File.SetLastWriteTimeUtc(masterDwg, baseUtc);
        File.WriteAllText(xrefDwg, "XREF-DWG-V2-LONGER-PAYLOAD", Encoding.UTF8);
        File.SetLastWriteTimeUtc(xrefDwg, baseUtc);
        DwgChangeCheckResult rXrefMod = DwgLinkTracker.CheckLinkStatus(link, appendedStamps);
        Assert.Equal(DwgFileChangeStatus.Modified, rXrefMod.OverallStatus);
        Assert.Single(rXrefMod.ModifiedFiles);
        Assert.Equal("Xref_Piping_A1.dwg", rXrefMod.ModifiedFiles[0].Name);
        Assert.True(rXrefMod.ModifiedFiles[0].IsXref);

        // Restore XREF, bump appended .p3dweb source DWG timestamp -> Modified with IsAppendedSource=true
        File.WriteAllText(xrefDwg, "XREF-DWG-V1", Encoding.UTF8);
        File.SetLastWriteTimeUtc(xrefDwg, baseUtc);
        File.SetLastWriteTimeUtc(appendedDwg, baseUtc.AddSeconds(10.0));
        DwgChangeCheckResult rAppMod = DwgLinkTracker.CheckLinkStatus(link, appendedStamps);
        Assert.Equal(DwgFileChangeStatus.Modified, rAppMod.OverallStatus);
        Assert.Single(rAppMod.ModifiedFiles);
        Assert.Equal("Area200_Steel.dwg", rAppMod.ModifiedFiles[0].Name);
        Assert.True(rAppMod.ModifiedFiles[0].IsAppendedSource);

        // 4) Unreachable paths on a colleague's PC -> Missing with ZERO false-positive modifications!
        var unreachableLink = new DwgSourceLinkMetadata
        {
            MasterDwg = new DwgFileStamp("RemoteMaster.dwg", Path.Combine(_tempDir, "NonExistent_Share", "RemoteMaster.dwg"), baseUtc, 1024, false),
            Xrefs = [new DwgFileStamp("RemoteXref.dwg", Path.Combine(_tempDir, "NonExistent_Share", "RemoteXref.dwg"), baseUtc, 2048, true)],
            LastExportUtc = baseUtc.ToString("O")
        };
        DwgChangeCheckResult rMissing = DwgLinkTracker.CheckLinkStatus(unreachableLink);
        Assert.Equal(DwgFileChangeStatus.Missing, rMissing.OverallStatus);
        Assert.False(rMissing.HasModifications);
        Assert.False(rMissing.HasAnyAccessibleSource);
        Assert.Empty(rMissing.ModifiedFiles);
        Assert.All(rMissing.AllFiles, f => Assert.Equal(DwgFileChangeStatus.Missing, f.Status));
    }

    [Fact]
    public void DwgLinkRegistry_AtomicCrud_CaseInsensitiveKeys_AndFindLinksForDwg()
    {
        string regPath = Path.Combine(_tempDir, "registry", "dwg-links.json");
        var registry = new DwgLinkRegistry(regPath);
        Assert.Empty(registry.GetAllLinks());

        string masterA = Path.Combine(_tempDir, "CAD", "Unit100.dwg");
        string xrefShared = Path.Combine(_tempDir, "CAD", "Common_Rack.dwg");
        string masterB = Path.Combine(_tempDir, "CAD", "Unit200.dwg");
        string outA = Path.Combine(_tempDir, "Out", "Unit100.p3dview");
        string outB = Path.Combine(_tempDir, "Out", "Unit200.html");

        DateTime ts = new(2026, 7, 1, 8, 0, 0, DateTimeKind.Utc);
        registry.UpsertLink(new DwgLinkEntry
        {
            TargetOutputPath = outA,
            WorldOriginCad = [100_000.0, 200_000.0, 5_000.0],
            SourceLink = new DwgSourceLinkMetadata
            {
                MasterDwg = new DwgFileStamp("Unit100.dwg", masterA, ts, 5000, false),
                Xrefs = [new DwgFileStamp("Common_Rack.dwg", xrefShared, ts, 8000, true)],
                LastExportUtc = ts.ToString("O")
            }
        });

        registry.UpsertLink(new DwgLinkEntry
        {
            TargetOutputPath = outB,
            WorldOriginCad = [300_000.0, 400_000.0, 5_000.0],
            SourceLink = new DwgSourceLinkMetadata
            {
                MasterDwg = new DwgFileStamp("Unit200.dwg", masterB, ts, 6000, false),
                Xrefs = [new DwgFileStamp("Common_Rack.dwg", xrefShared, ts, 8000, true)],
                LastExportUtc = ts.ToString("O")
            }
        });

        // Case-insensitive update replaces rather than duplicates
        registry.UpsertLink(new DwgLinkEntry
        {
            TargetOutputPath = outA.ToUpperInvariant(),
            WorldOriginCad = [100_000.0, 200_000.0, 5_000.0],
            SourceLink = new DwgSourceLinkMetadata
            {
                MasterDwg = new DwgFileStamp("Unit100.dwg", masterA, ts.AddMinutes(5), 5120, false),
                Xrefs = [new DwgFileStamp("Common_Rack.dwg", xrefShared, ts, 8000, true)],
                LastExportUtc = ts.AddMinutes(5).ToString("O")
            }
        });

        Assert.Equal(2, registry.GetAllLinks().Count);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(regPath)!, "*.tmp"));

        Assert.True(registry.TryGetLink(outA.ToLowerInvariant(), out DwgLinkEntry? fetchedA));
        Assert.NotNull(fetchedA);
        Assert.Equal(5120, fetchedA!.SourceLink!.MasterDwg!.FileSizeBytes);

        // FindLinksForDwg matches Master DWG and shared XREF DWG across multiple outputs
        Assert.Single(registry.FindLinksForDwg(masterA.ToUpperInvariant()));
        List<DwgLinkEntry> sharedMatches = registry.FindLinksForDwg(xrefShared.ToLowerInvariant());
        Assert.Equal(2, sharedMatches.Count);

        // RemoveLink removes cleanly and persists
        Assert.True(registry.RemoveLink(outB.ToUpperInvariant()));
        Assert.False(registry.RemoveLink(outB));
        Assert.Single(registry.GetAllLinks());
        Assert.Single(registry.FindLinksForDwg(xrefShared));
    }

    // =========================================================================
    // 2. FixedWorldOriginCad & Preservation Round-Trip Tests
    // =========================================================================

    [Fact]
    public void RefreshRoundTrip_PlainP3dView_EncryptedP3dViewStaging_LegacyHtml_AndUpdateReviewAtomic()
    {
        DateTime t0 = new(2026, 8, 1, 9, 0, 0, DateTimeKind.Utc);
        string masterDwg = CreateDummyDwgFile(_tempDir, "Master_Piping.dwg", "DWG-V1", t0);
        string xrefDwg = CreateDummyDwgFile(_tempDir, "Xref_Steel.dwg", "XREF-V1", t0);
        string appDwg = CreateDummyDwgFile(_tempDir, "Annex_Equip.dwg", "ANNEX-V1", t0);

        var v1SourceLink = new DwgSourceLinkMetadata
        {
            MasterDwg = DwgLinkTracker.CaptureFileStamp(masterDwg, "Master_Piping.dwg", false),
            Xrefs = [DwgLinkTracker.CaptureFileStamp(xrefDwg, "Xref_Steel.dwg", true)],
            LastExportUtc = t0.ToString("O")
        };

        // Create an appended .p3dweb package with its own source link
        string annexPath = Path.Combine(_tempDir, "Annex_Equip.p3dweb");
        HtmlPackager.Export(
            CreateShiftedPlantScene("Annex Equip", 0, 0, 0, new DwgSourceLinkMetadata
            {
                MasterDwg = DwgLinkTracker.CaptureFileStamp(appDwg, "Annex_Equip.dwg", false),
                LastExportUtc = t0.ToString("O")
            }),
            new ExportOptions
            {
                Mode = OutputMode.AreaPackage,
                OutputPath = annexPath,
                ModelTitle = "Annex Equip",
                LinkToSourceDwg = true,
                OpenAfterExport = false
            });
        byte[] annexBytes = File.ReadAllBytes(annexPath);
        var appendedPkg = new P3dViewAppendedPackage("Annex Equip", annexBytes);

        const string savedReviewV1 =
            """{"version":2,"updatedAt":1750000100000,"viewpoints":[{"id":1,"name":"Rack North","redlines":[{"id":1,"type":"cloud"}]}],"reviewPins":[{"id":1,"title":"Check Valve Clearance","severity":"Clash","compId":1,"cadHandle":"A10F","sourceModel":"Master_Piping.dwg","pointGl":[1.25,3.0,-2.5],"redlines":[{"id":2,"type":"arrow"}]}]}""";

        // ---- A) PLAIN .p3dview: v1 -> save reviews + appended -> v2 shifted +50 m with FixedWorldOriginCad ----
        string plainPath = Path.Combine(_tempDir, "Plant_Plain.p3dview");
        RawSceneData rawV1 = CreateShiftedPlantScene("Plant Unit 1", 0, 0, 0, v1SourceLink, includeExtraDistantPipe: false);
        ExportResult plainV1 = HtmlPackager.Export(rawV1, new ExportOptions
        {
            Mode = OutputMode.DesktopPackage,
            OutputPath = plainPath,
            ModelTitle = "Plant Unit 1",
            LinkToSourceDwg = true,
            OpenAfterExport = false
        });

        // Verify UpdateReviewAtomic preserves WorldOriginCad and SourceLink!
        P3dViewContainer.UpdateReviewAtomic(
            plainPath,
            savedReviewV1,
            reviewUpdatedAt: 1750000100000L,
            reviewPinsCount: 1,
            reviewViewpointsCount: 1,
            appendedPackages: [appendedPkg],
            derivedKey: null);

        P3dViewManifest afterAtomicUpdate = P3dViewContainer.ReadManifest(plainPath);
        Assert.NotNull(afterAtomicUpdate.WorldOriginCad);
        Assert.Equal(plainV1.WorldOriginCad.X, afterAtomicUpdate.WorldOriginCad![0], 6);
        Assert.Equal(plainV1.WorldOriginCad.Y, afterAtomicUpdate.WorldOriginCad[1], 6);
        Assert.Equal(plainV1.WorldOriginCad.Z, afterAtomicUpdate.WorldOriginCad[2], 6);
        Assert.NotNull(afterAtomicUpdate.SourceLink?.MasterDwg);
        Assert.Equal("Master_Piping.dwg", afterAtomicUpdate.SourceLink!.MasterDwg!.Name);

        // Open v1 in DesktopSessionHost so we can test CheckDiskModelChanged() after refresh!
        using var plainWatcherHost = new DesktopSessionHost(new DwgLinkRegistry(Path.Combine(_tempDir, "reg_plain.json")));
        Assert.True(plainWatcherHost.OpenFile(plainPath).Ok);
        Assert.False(plainWatcherHost.CheckDiskModelChanged().HasUpdate);

        // Bump DWG timestamp & build v2 with +100m distant geometry (+50m natural bbox center shift!)
        File.WriteAllText(masterDwg, "DWG-V2-UPDATED", Encoding.UTF8);
        File.SetLastWriteTimeUtc(masterDwg, t0.AddMinutes(5));
        var v2SourceLink = new DwgSourceLinkMetadata
        {
            MasterDwg = DwgLinkTracker.CaptureFileStamp(masterDwg, "Master_Piping.dwg", false),
            Xrefs = [DwgLinkTracker.CaptureFileStamp(xrefDwg, "Xref_Steel.dwg", true)],
            LastExportUtc = t0.AddMinutes(5).ToString("O")
        };

        ExistingModelState existingPlain = HtmlPackager.ReadExistingModelState(plainPath);
        Assert.True(existingPlain.Exists);
        Assert.False(existingPlain.IsEncrypted);
        Assert.Equal(plainV1.WorldOriginCad, existingPlain.WorldOriginCad);
        Assert.Single(existingPlain.AppendedPackages);
        Assert.Contains("Check Valve Clearance", existingPlain.ReviewJson);

        RawSceneData rawV2 = CreateShiftedPlantScene("Plant Unit 1", 0, 0, 0, v2SourceLink, includeExtraDistantPipe: true);
        // Sanity check: without FixedWorldOriginCad, v2 center would shift by ~50,000 mm!
        CompiledScene unlockedV2 = SceneCompiler.Compile(
            CreateShiftedPlantScene("Plant Unit 1", 0, 0, 0, v2SourceLink, includeExtraDistantPipe: true),
            new ExportOptions());
        Assert.True(Math.Abs(unlockedV2.WorldOriginCad.X - plainV1.WorldOriginCad.X) > 40_000.0);

        ExportResult plainV2 = HtmlPackager.Export(rawV2, new ExportOptions
        {
            Mode = OutputMode.DesktopPackage,
            OutputPath = plainPath,
            ModelTitle = "Plant Unit 1",
            LinkToSourceDwg = true,
            FixedWorldOriginCad = existingPlain.WorldOriginCad,
            PreservedReviewJson = existingPlain.ReviewJson,
            PreservedReviewUpdatedAt = existingPlain.ReviewUpdatedAt,
            PreservedReviewPinsCount = existingPlain.ReviewPinsCount,
            PreservedReviewViewpointsCount = existingPlain.ReviewViewpointsCount,
            PreservedAppendedPackages = existingPlain.AppendedPackages,
            OpenAfterExport = false
        });

        Assert.Equal(plainV1.WorldOriginCad.X, plainV2.WorldOriginCad.X, 6);
        Assert.Equal(plainV1.WorldOriginCad.Y, plainV2.WorldOriginCad.Y, 6);
        Assert.Equal(plainV1.WorldOriginCad.Z, plainV2.WorldOriginCad.Z, 6);
        Assert.NotEqual(plainV1.ExportId, plainV2.ExportId);

        // Verify CheckDiskModelChanged detects the external refresh cleanly
        var (hasUpdate, isNewModel, summary) = plainWatcherHost.CheckDiskModelChanged();
        Assert.True(hasUpdate);
        Assert.True(isNewModel);
        Assert.Contains("Sync", summary);

        P3dViewOpenResult plainV2Opened = P3dViewContainer.OpenFull(plainPath);
        Assert.Equal(3, plainV2Opened.Manifest.TotalComponents);
        Assert.Equal(plainV1.WorldOriginCad.X, plainV2Opened.Manifest.WorldOriginCad![0], 6);
        Assert.Contains("Check Valve Clearance", plainV2Opened.ReviewJson);
        Assert.Contains("Rack North", plainV2Opened.ReviewJson);
        Assert.Single(plainV2Opened.AppendedPackages);
        Assert.Equal(annexBytes, plainV2Opened.AppendedPackages[0].PayloadBytes);

        // ---- B) AES-256 ENCRYPTED .p3dview: Refresh via ApplyRefreshedStagingAtomic (0 password re-entry!) ----
        //         + Verify teammate's newer shared-folder review is preserved, not silently overwritten!
        const string encPassword = "SuperSecret#Plant3D!2026";
        string encPath = Path.Combine(_tempDir, "Plant_Encrypted.p3dview");
        string encRegPath = Path.Combine(_tempDir, "reg_enc.json");
        var encRegistry = new DwgLinkRegistry(encRegPath);

        ExportResult encV1 = HtmlPackager.Export(
            CreateShiftedPlantScene("Plant Encrypted", 0, 0, 0, v1SourceLink, includeExtraDistantPipe: false),
            new ExportOptions
            {
                Mode = OutputMode.DesktopPackage,
                OutputPath = encPath,
                ModelTitle = "Plant Encrypted",
                EncryptionPassword = encPassword,
                LinkToSourceDwg = true,
                PreservedReviewJson = savedReviewV1,
                PreservedReviewUpdatedAt = 1750000100000L,
                PreservedReviewPinsCount = 1,
                PreservedReviewViewpointsCount = 1,
                PreservedAppendedPackages = [appendedPkg],
                OpenAfterExport = false
            });

        encRegistry.UpsertLink(new DwgLinkEntry
        {
            TargetOutputPath = encPath,
            SourceLink = v1SourceLink,
            WorldOriginCad = [encV1.WorldOriginCad.X, encV1.WorldOriginCad.Y, encV1.WorldOriginCad.Z]
        });

        // Verify ReadExistingModelState on encrypted file: null password reads public manifest, wrong password throws, right password decrypts
        ExistingModelState encPublicOnly = HtmlPackager.ReadExistingModelState(encPath, password: null);
        Assert.True(encPublicOnly.Exists);
        Assert.True(encPublicOnly.IsEncrypted);
        Assert.Equal(encV1.WorldOriginCad, encPublicOnly.WorldOriginCad);
        Assert.ThrowsAny<CryptographicException>(() => HtmlPackager.ReadExistingModelState(encPath, "WrongPassword!"));
        ExistingModelState encFullState = HtmlPackager.ReadExistingModelState(encPath, encPassword);
        Assert.Contains("Check Valve Clearance", encFullState.ReviewJson);
        Assert.Single(encFullState.AppendedPackages);

        // User A opens encrypted v1; Teammate B opens same file and saves a NEW Pin #2 on disk!
        using var userAHost = new DesktopSessionHost(encRegistry);
        using var teammateBHost = new DesktopSessionHost(encRegistry);
        Assert.True(userAHost.OpenFile(encPath, encPassword).Ok);
        Assert.True(teammateBHost.OpenFile(encPath, encPassword).Ok);

        const string teammateReviewV2 =
            """{"version":2,"updatedAt":1750000999000,"viewpoints":[{"id":1,"name":"Rack North","redlines":[{"id":1,"type":"cloud"}]}],"reviewPins":[{"id":1,"title":"Check Valve Clearance","severity":"Clash","compId":1,"cadHandle":"A10F","sourceModel":"Master_Piping.dwg","pointGl":[1.25,3.0,-2.5],"redlines":[{"id":2,"type":"arrow"}]},{"id":2,"title":"Teammate B Insulation Check","severity":"Warning","compId":2,"cadHandle":"B20C","sourceModel":"Xref_Steel.dwg","pointGl":[2.0,4.5,-3.0],"redlines":[]}]}""";
        DesktopSaveResult saveB = teammateBHost.HandleSave(new DesktopSaveRequest
        {
            ReviewJson = teammateReviewV2,
            ReviewUpdatedAt = 1750000999000L,
            ReviewPinsCount = 2,
            ReviewViewpointsCount = 1,
            SaveAs = false
        });
        Assert.True(saveB.Ok);

        // AutoCAD compiles v2 with FixedWorldOriginCad = encV1.WorldOriginCad into a staging file
        CompiledScene stagedCompiled = SceneCompiler.Compile(
            CreateShiftedPlantScene("Plant Encrypted", 0, 0, 0, v2SourceLink, includeExtraDistantPipe: true),
            new ExportOptions
            {
                FixedWorldOriginCad = encV1.WorldOriginCad,
                LinkToSourceDwg = true
            });
        stagedCompiled.ExportId = Guid.NewGuid().ToString("N");
        List<byte[]> stagedChunks = P3dwSerializer.WriteChunkedPayloads(stagedCompiled);
        string stagingPath = DwgStagingPayload.WriteToFile(
            DwgStagingPayload.CreateFromCompiled(stagedCompiled, stagedChunks),
            Path.Combine(_tempDir, "staging"));
        Assert.True(File.Exists(stagingPath));

        // User A applies staging atomically with ZERO password prompt!
        DesktopRefreshApplyResult applyRes = userAHost.ApplyRefreshedStagingAtomic(stagingPath);
        Assert.True(applyRes.Ok, applyRes.Message);
        Assert.False(File.Exists(stagingPath)); // Staging file MUST be deleted in finally!
        Assert.Equal(stagedCompiled.ExportId, applyRes.NewExportId);
        Assert.NotEqual(encV1.ExportId, applyRes.NewExportId);

        // Reopen encrypted .p3dview from disk with ORIGINAL password -> verify 0.0 mm origin lock,
        // preserved Appended package, preserved Pin #1, AND preserved Teammate B's Pin #2!
        P3dViewOpenResult encReopened = P3dViewContainer.OpenFull(encPath, encPassword);
        try
        {
            Assert.True(encReopened.Manifest.Encrypted);
            Assert.Equal(stagedCompiled.ExportId, encReopened.Manifest.ExportId);
            Assert.Equal(3, encReopened.Manifest.TotalComponents);
            Assert.Equal(encV1.WorldOriginCad.X, encReopened.Manifest.WorldOriginCad![0], 6);
            Assert.Equal(encV1.WorldOriginCad.Y, encReopened.Manifest.WorldOriginCad[1], 6);
            Assert.Equal(encV1.WorldOriginCad.Z, encReopened.Manifest.WorldOriginCad[2], 6);
            Assert.Contains("Check Valve Clearance", encReopened.ReviewJson);
            Assert.Contains("Teammate B Insulation Check", encReopened.ReviewJson);
            Assert.Equal(2, encReopened.Manifest.ReviewPinsCount);
            Assert.Single(encReopened.AppendedPackages);
            Assert.Equal(annexBytes, encReopened.AppendedPackages[0].PayloadBytes);
            Assert.Equal(v2SourceLink.MasterDwg!.FileSizeBytes, encReopened.Manifest.SourceLink!.MasterDwg!.FileSizeBytes);
        }
        finally
        {
            P3dViewContainer.ZeroKey(encReopened.DerivedKey);
        }

        // Verify local registry entry was updated atomically with v2 source link
        Assert.True(encRegistry.TryGetLink(encPath, out DwgLinkEntry? updatedRegEntry));
        Assert.Equal(v2SourceLink.MasterDwg!.FileSizeBytes, updatedRegEntry!.SourceLink!.MasterDwg!.FileSizeBytes);

        // ---- C) LEGACY .html: v1 -> save review + appended -> refresh v2 preserving origin, reviews, appended & sourceLink ----
        string htmlPath = Path.Combine(_tempDir, "Plant_Legacy.html");
        ExportResult htmlV1 = HtmlPackager.Export(
            CreateShiftedPlantScene("Plant Legacy HTML", 0, 0, 0, v1SourceLink, includeExtraDistantPipe: false),
            new ExportOptions
            {
                Mode = OutputMode.SingleHtml,
                OutputPath = htmlPath,
                ModelTitle = "Plant Legacy HTML",
                LinkToSourceDwg = true,
                PreservedReviewJson = savedReviewV1,
                PreservedReviewUpdatedAt = 1750000100000L,
                PreservedReviewPinsCount = 1,
                PreservedReviewViewpointsCount = 1,
                PreservedAppendedPackages = [appendedPkg],
                OpenAfterExport = false
            });

        using var htmlHost = new DesktopSessionHost(new DwgLinkRegistry(Path.Combine(_tempDir, "reg_html.json")));
        Assert.True(htmlHost.OpenFile(htmlPath).Ok);
        Assert.True(htmlHost.HasLinkedDwg);
        Assert.NotNull(htmlHost.WorldOriginCad);
        Assert.Equal(htmlV1.WorldOriginCad.X, htmlHost.WorldOriginCad![0], 6);
        Assert.False(htmlHost.CheckDiskModelChanged().HasUpdate);

        ExistingModelState existingHtml = HtmlPackager.ReadExistingModelState(htmlPath);
        Assert.Equal(OutputMode.SingleHtml, existingHtml.Mode);
        Assert.Equal(htmlV1.WorldOriginCad, existingHtml.WorldOriginCad);
        Assert.Single(existingHtml.AppendedPackages);
        Assert.Contains("Check Valve Clearance", existingHtml.ReviewJson);

        ExportResult htmlV2 = HtmlPackager.Export(
            CreateShiftedPlantScene("Plant Legacy HTML", 0, 0, 0, v2SourceLink, includeExtraDistantPipe: true),
            new ExportOptions
            {
                Mode = OutputMode.SingleHtml,
                OutputPath = htmlPath,
                ModelTitle = "Plant Legacy HTML",
                LinkToSourceDwg = true,
                FixedWorldOriginCad = existingHtml.WorldOriginCad,
                PreservedReviewJson = existingHtml.ReviewJson,
                PreservedReviewUpdatedAt = existingHtml.ReviewUpdatedAt,
                PreservedReviewPinsCount = existingHtml.ReviewPinsCount,
                PreservedReviewViewpointsCount = existingHtml.ReviewViewpointsCount,
                PreservedAppendedPackages = existingHtml.AppendedPackages,
                OpenAfterExport = false
            });

        Assert.Equal(htmlV1.WorldOriginCad.X, htmlV2.WorldOriginCad.X, 6);
        Assert.Equal(htmlV1.WorldOriginCad.Y, htmlV2.WorldOriginCad.Y, 6);
        Assert.Equal(htmlV1.WorldOriginCad.Z, htmlV2.WorldOriginCad.Z, 6);
        Assert.NotEqual(htmlV1.ExportId, htmlV2.ExportId);

        var htmlDiskCheck = htmlHost.CheckDiskModelChanged();
        Assert.True(htmlDiskCheck.HasUpdate);
        Assert.True(htmlDiskCheck.IsNewModel);

        P3dViewOpenResult htmlV2Extracted = P3dViewContainer.ExtractFromLegacyHtml(htmlPath);
        Assert.Equal(3, htmlV2Extracted.Manifest.TotalComponents);
        Assert.Contains("Check Valve Clearance", htmlV2Extracted.ReviewJson);
        Assert.Single(htmlV2Extracted.AppendedPackages);
        Assert.Equal(annexBytes, htmlV2Extracted.AppendedPackages[0].PayloadBytes);
        Assert.Equal(v2SourceLink.MasterDwg!.FileSizeBytes, htmlV2Extracted.Manifest.SourceLink!.MasterDwg!.FileSizeBytes);
    }

    // =========================================================================
    // 3. Local Named Pipe IPC Round-Trip Tests
    // =========================================================================

    [Fact]
    public async Task LocalNamedPipeIpc_Ping_Refresh_AndOfflineTimeout_RoundTrip()
    {
        string pipeName = $"Plant3DtoHTML.TestPipe.{Guid.NewGuid():N}";
        var client = new DwgRefreshPipeClient(pipeName, connectTimeoutMs: 250, refreshTimeout: TimeSpan.FromSeconds(5));

        // 1) Offline server -> returns structured unavailable response cleanly (zero uncaught exception)
        DwgRefreshIpcResponse offlineResp = await client.PingAsync();
        Assert.False(offlineResp.Ok);
        Assert.True(DwgRefreshPipeClient.IsServerUnavailable(offlineResp));
        Assert.DoesNotContain("[IPC_UNAVAILABLE]", DwgRefreshPipeClient.GetDisplayMessage(offlineResp));

        // 2) Live local NamedPipeServerStream (CurrentUserOnly) handling ping + refresh
        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        DwgRefreshIpcRequest? capturedRefreshReq = null;

        Task serverTask = Task.Run(async () =>
        {
            for (int conn = 0; conn < 2; conn++)
            {
                await using var server = new NamedPipeServerStream(
                    pipeName,
                    PipeDirection.InOut,
                    maxNumberOfServerInstances: 2,
                    PipeTransmissionMode.Byte,
                    PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);

                await server.WaitForConnectionAsync(serverCts.Token);
                DwgRefreshIpcRequest? req = await DwgLinkProtocol.ReadMessageAsync<DwgRefreshIpcRequest>(server, serverCts.Token);
                Assert.NotNull(req);

                DwgRefreshIpcResponse resp;
                if (req!.Action == DwgLinkProtocol.ActionPing)
                {
                    resp = new DwgRefreshIpcResponse
                    {
                        Ok = true,
                        Message = "Ready",
                        AcadVersion = "AutoCAD Plant 3D 2027 (26.0)",
                        OpenDwgPaths = [@"D:\Project\Unit100.dwg"]
                    };
                }
                else
                {
                    capturedRefreshReq = req;
                    resp = new DwgRefreshIpcResponse
                    {
                        Ok = true,
                        Message = "Staged successfully",
                        AcadVersion = "AutoCAD Plant 3D 2027 (26.0)",
                        StagingFilePath = @"C:\Temp\stage_001.p3dstage",
                        NewExportId = "exp_new_999",
                        TotalComponents = 142,
                        TotalTriangles = 28500,
                        ElapsedMs = 312,
                        HadUnsavedEdits = true
                    };
                }

                await DwgLinkProtocol.WriteMessageAsync(server, resp, serverCts.Token);
                if (OperatingSystem.IsWindows())
                {
                    try { server.WaitForPipeDrain(); } catch { /* ignore */ }
                }
            }
        }, serverCts.Token);

        // Give server loop a brief moment to create pipe handle
        await Task.Delay(80);

        DwgRefreshIpcResponse pingResp = await client.PingAsync(serverCts.Token);
        Assert.True(pingResp.Ok, pingResp.Message);
        Assert.Equal("AutoCAD Plant 3D 2027 (26.0)", pingResp.AcadVersion);
        Assert.NotNull(pingResp.OpenDwgPaths);
        Assert.Single(pingResp.OpenDwgPaths!);

        var refreshReq = new DwgRefreshIpcRequest
        {
            Action = DwgLinkProtocol.ActionRefresh,
            TargetOutputPath = @"D:\Shared\Unit100.p3dview",
            SourceDwgPath = @"D:\Project\Unit100.dwg",
            FixedWorldOriginCad = [1000.0, 2000.0, 3000.0],
            StageOnlyForEncrypted = true,
            ExportProfile = new DwgExportProfileSnapshot
            {
                Mode = OutputMode.DesktopPackage,
                Quality = QualityPreset.HighDetail,
                IncludeXrefs = true,
                IncludeInsulation = true,
                ModelTitle = "Unit 100"
            }
        };

        DwgRefreshIpcResponse refreshResp = await client.SendRefreshAsync(refreshReq, serverCts.Token);
        await serverTask;

        Assert.True(refreshResp.Ok, refreshResp.Message);
        Assert.Equal(@"C:\Temp\stage_001.p3dstage", refreshResp.StagingFilePath);
        Assert.Equal("exp_new_999", refreshResp.NewExportId);
        Assert.Equal(142, refreshResp.TotalComponents);
        Assert.Equal(28500, refreshResp.TotalTriangles);
        Assert.True(refreshResp.HadUnsavedEdits);

        Assert.NotNull(capturedRefreshReq);
        Assert.True(capturedRefreshReq!.StageOnlyForEncrypted);
        Assert.NotNull(capturedRefreshReq.FixedWorldOriginCad);
        Assert.Equal(new[] { 1000.0, 2000.0, 3000.0 }, capturedRefreshReq.FixedWorldOriginCad!);
        Assert.Equal(QualityPreset.HighDetail, capturedRefreshReq.ExportProfile!.Quality);
    }

    [Fact]
    public void DwgLinkProtocol_PerProcessPipeNames_AndMatchingFilter_EdgeCases()
    {
        string baseName = DwgLinkProtocol.GetCurrentUserPipeName();
        string pidName = DwgLinkProtocol.GetCurrentUserPipeName(4242);
        Assert.Equal($"{baseName}.4242", pidName);
        Assert.Throws<ArgumentOutOfRangeException>(() => DwgLinkProtocol.GetCurrentUserPipeName(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => DwgLinkProtocol.GetCurrentUserPipeName(-5));

        Assert.True(DwgLinkProtocol.IsMatchingPipeName(baseName, baseName));
        Assert.True(DwgLinkProtocol.IsMatchingPipeName(pidName, baseName));
        Assert.True(DwgLinkProtocol.IsMatchingPipeName(pidName.ToUpperInvariant(), baseName));

        Assert.False(DwgLinkProtocol.IsMatchingPipeName("", baseName));
        Assert.False(DwgLinkProtocol.IsMatchingPipeName(baseName + "99", baseName));
        Assert.False(DwgLinkProtocol.IsMatchingPipeName(baseName + ".", baseName));
        Assert.False(DwgLinkProtocol.IsMatchingPipeName(baseName + ".0", baseName));
        Assert.False(DwgLinkProtocol.IsMatchingPipeName(baseName + ".-12", baseName));
        Assert.False(DwgLinkProtocol.IsMatchingPipeName(baseName + ".abc", baseName));
        Assert.False(DwgLinkProtocol.IsMatchingPipeName(baseName + ".123.456", baseName));
    }

    [Fact]
    public async Task LocalNamedPipeIpc_MultiInstance_RoutesToMatchingDwg_SurvivesSiblingExit_AndBypassesHungInstance()
    {
        string basePrefix = $"Plant3DtoHTML.MultiTest.{Guid.NewGuid():N}";
        string pipe2026 = $"{basePrefix}.1001";
        string pipe2027 = $"{basePrefix}.2002";
        string pipeDecoy = $"{basePrefix}Extra.3003";

        string masterDwg = Path.Combine(_tempDir, "SampleProject", "Plant_3D_Models", "Master.dwg");
        string xrefDwg = Path.Combine(_tempDir, "SampleProject", "Plant_3D_Models", "Area_1", "1-PE-001.dwg");
        string otherDwg = Path.Combine(_tempDir, "OtherProject", "Drawing1.dwg");

        var client = new DwgRefreshPipeClient(basePrefix, connectTimeoutMs: 400, refreshTimeout: TimeSpan.FromSeconds(5));

        using var cts2026 = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var cts2027 = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        int hits2026Refresh = 0;
        int hits2027Refresh = 0;

        static Task StartMockAcadServer(
            string pipeName,
            string acadVersion,
            Func<List<string>> getOpenDwgs,
            Action onRefresh,
            CancellationToken ct,
            int pingDelayMs = 0)
        {
            return Task.Run(async () =>
            {
                while (!ct.IsCancellationRequested)
                {
                    NamedPipeServerStream? pipe = null;
                    try
                    {
                        pipe = new NamedPipeServerStream(
                            pipeName,
                            PipeDirection.InOut,
                            maxNumberOfServerInstances: 4,
                            PipeTransmissionMode.Byte,
                            PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);

                        await pipe.WaitForConnectionAsync(ct);
                        NamedPipeServerStream connected = pipe;
                        pipe = null;

                        _ = Task.Run(async () =>
                        {
                            await using (connected)
                            {
                                try
                                {
                                    DwgRefreshIpcRequest? req = await DwgLinkProtocol.ReadMessageAsync<DwgRefreshIpcRequest>(connected, ct);
                                    if (req is null) return;

                                    DwgRefreshIpcResponse resp;
                                    if (req.Action == DwgLinkProtocol.ActionPing)
                                    {
                                        if (pingDelayMs > 0)
                                            await Task.Delay(pingDelayMs, ct);
                                        resp = new DwgRefreshIpcResponse
                                        {
                                            Ok = true,
                                            Message = "Ready",
                                            AcadVersion = acadVersion,
                                            OpenDwgPaths = getOpenDwgs()
                                        };
                                    }
                                    else
                                    {
                                        onRefresh();
                                        resp = new DwgRefreshIpcResponse
                                        {
                                            Ok = true,
                                            Message = $"Refreshed by {acadVersion}",
                                            AcadVersion = acadVersion,
                                            NewExportId = "exp_" + acadVersion.Replace(' ', '_'),
                                            TotalComponents = 10,
                                            TotalTriangles = 100
                                        };
                                    }

                                    await DwgLinkProtocol.WriteMessageAsync(connected, resp, ct);
                                    if (OperatingSystem.IsWindows())
                                    {
                                        try { connected.WaitForPipeDrain(); } catch { /* ignore */ }
                                    }
                                }
                                catch
                                {
                                    // Expected on cancellation/disconnect
                                }
                            }
                        }, CancellationToken.None);
                    }
                    catch (OperationCanceledException)
                    {
                        pipe?.Dispose();
                        break;
                    }
                    catch
                    {
                        pipe?.Dispose();
                    }
                }
            }, CancellationToken.None);
        }

        // Unrelated pipe sharing string prefix without valid .<pid> MUST NOT be enumerated
        await using var decoyPipe = new NamedPipeServerStream(
            pipeDecoy,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);

        List<string> openDwgs2027 = [masterDwg];
        Task srv2026 = StartMockAcadServer(pipe2026, "AutoCAD Plant 3D 2026 (25.1)", () => [otherDwg], () => Interlocked.Increment(ref hits2026Refresh), cts2026.Token);
        Task srv2027 = StartMockAcadServer(pipe2027, "AutoCAD Plant 3D 2027 (26.0)", () => openDwgs2027, () => Interlocked.Increment(ref hits2027Refresh), cts2027.Token);

        await Task.Delay(120);

        List<string> discovered = DwgLinkProtocol.EnumeratePipeNames(basePrefix);
        Assert.Equal(2, discovered.Count);
        Assert.Contains(pipe2026, discovered, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(pipe2027, discovered, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain(pipeDecoy, discovered, StringComparer.OrdinalIgnoreCase);

        // 1) Exact open-DWG match routes Refresh to 2027 (not 2026)
        DwgRefreshIpcResponse exactResp = await client.SendRefreshAsync(new DwgRefreshIpcRequest
        {
            Action = DwgLinkProtocol.ActionRefresh,
            TargetOutputPath = Path.Combine(_tempDir, "Master.p3dview"),
            SourceDwgPath = masterDwg
        });
        Assert.True(exactResp.Ok, exactResp.Message);
        Assert.Equal("AutoCAD Plant 3D 2027 (26.0)", exactResp.AcadVersion);
        Assert.Equal(0, Volatile.Read(ref hits2026Refresh));
        Assert.Equal(1, Volatile.Read(ref hits2027Refresh));

        // 2) Master closed, only child XREF open in 2027 -> directory-proximity routing still picks 2027
        openDwgs2027 = [xrefDwg];
        DwgRefreshIpcResponse xrefResp = await client.SendRefreshAsync(new DwgRefreshIpcRequest
        {
            Action = DwgLinkProtocol.ActionRefresh,
            TargetOutputPath = Path.Combine(_tempDir, "Master.p3dview"),
            SourceDwgPath = masterDwg
        });
        Assert.True(xrefResp.Ok, xrefResp.Message);
        Assert.Equal("AutoCAD Plant 3D 2027 (26.0)", xrefResp.AcadVersion);
        Assert.Equal(0, Volatile.Read(ref hits2026Refresh));
        Assert.Equal(2, Volatile.Read(ref hits2027Refresh));

        // 3) Simulate AutoCAD 2026 exiting (exact user scenario: 2026 opened first, then 2027, then 2026 closed!)
        cts2026.Cancel();
        await srv2026;
        await Task.Delay(80);

        List<string> afterClose = DwgLinkProtocol.EnumeratePipeNames(basePrefix);
        Assert.Single(afterClose);
        Assert.Equal(pipe2027, afterClose[0], ignoreCase: true);

        DwgRefreshIpcResponse afterSiblingCloseResp = await client.SendRefreshAsync(new DwgRefreshIpcRequest
        {
            Action = DwgLinkProtocol.ActionRefresh,
            TargetOutputPath = Path.Combine(_tempDir, "Master.p3dview"),
            SourceDwgPath = masterDwg
        });
        Assert.True(afterSiblingCloseResp.Ok, afterSiblingCloseResp.Message);
        Assert.Equal("AutoCAD Plant 3D 2027 (26.0)", afterSiblingCloseResp.AcadVersion);
        Assert.Equal(3, Volatile.Read(ref hits2027Refresh));

        // 4) Hung/modal sibling instance must not stall fast-path match on healthy instance
        openDwgs2027 = [masterDwg];
        using var ctsHung = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        string pipeHung = $"{basePrefix}.9999";
        Task srvHung = StartMockAcadServer(pipeHung, "AutoCAD Plant 3D 2027 (26.0)", () => [otherDwg], () => { }, ctsHung.Token, pingDelayMs: 6000);
        await Task.Delay(100);

        var sw = Stopwatch.StartNew();
        DwgRefreshIpcResponse fastResp = await client.SendRefreshAsync(new DwgRefreshIpcRequest
        {
            Action = DwgLinkProtocol.ActionRefresh,
            TargetOutputPath = Path.Combine(_tempDir, "Master.p3dview"),
            SourceDwgPath = masterDwg
        });
        sw.Stop();

        Assert.True(fastResp.Ok, fastResp.Message);
        Assert.Equal(4, Volatile.Read(ref hits2027Refresh));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2.5), $"Fast-path took too long ({sw.ElapsedMilliseconds} ms); likely blocked on hung sibling.");

        ctsHung.Cancel();
        cts2027.Cancel();
        await Task.WhenAll(srvHung, srv2027);
    }

    [Fact]
    public async Task LocalNamedPipeIpc_MultiInstance_RoutesAroundBusyActiveCommandInstance_AndSurfacesBusyErrorWhenAllBusy()
    {
        string basePrefix = $"Plant3DtoHTML.BusyRoute.{Guid.NewGuid():N}";
        string pipeBusy2027 = $"{basePrefix}.7777";
        string pipeIdle2026 = $"{basePrefix}.6666";

        var client = new DwgRefreshPipeClient(basePrefix, connectTimeoutMs: 400, refreshTimeout: TimeSpan.FromSeconds(5));
        using var ctsBusy = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var ctsIdle = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        int busyRefreshHits = 0;
        int idleRefreshHits = 0;

        static Task StartServer(
            string pipeName,
            Func<DwgRefreshIpcRequest, DwgRefreshIpcResponse> handle,
            CancellationToken ct)
        {
            return Task.Run(async () =>
            {
                while (!ct.IsCancellationRequested)
                {
                    NamedPipeServerStream? pipe = null;
                    try
                    {
                        pipe = new NamedPipeServerStream(
                            pipeName,
                            PipeDirection.InOut,
                            maxNumberOfServerInstances: 4,
                            PipeTransmissionMode.Byte,
                            PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
                        await pipe.WaitForConnectionAsync(ct);
                        NamedPipeServerStream connected = pipe;
                        pipe = null;
                        _ = Task.Run(async () =>
                        {
                            await using (connected)
                            {
                                try
                                {
                                    DwgRefreshIpcRequest? req = await DwgLinkProtocol.ReadMessageAsync<DwgRefreshIpcRequest>(connected, ct);
                                    if (req is null) return;
                                    await DwgLinkProtocol.WriteMessageAsync(connected, handle(req), ct);
                                    if (OperatingSystem.IsWindows())
                                    {
                                        try { connected.WaitForPipeDrain(); } catch { /* ignore */ }
                                    }
                                }
                                catch { /* ignore */ }
                            }
                        }, CancellationToken.None);
                    }
                    catch (OperationCanceledException)
                    {
                        pipe?.Dispose();
                        break;
                    }
                    catch
                    {
                        pipe?.Dispose();
                    }
                }
            }, CancellationToken.None);
        }

        Task srvBusy = StartServer(pipeBusy2027, req =>
        {
            if (req.Action == DwgLinkProtocol.ActionPing)
            {
                return new DwgRefreshIpcResponse
                {
                    Ok = true,
                    Message = "AutoCAD Plant 3D is currently busy with command 'LINE'.",
                    AcadVersion = "AutoCAD Plant 3D 2027 (26.0)",
                    OpenDwgPaths = null
                };
            }
            Interlocked.Increment(ref busyRefreshHits);
            return new DwgRefreshIpcResponse
            {
                Ok = false,
                AcadVersion = "AutoCAD Plant 3D 2027 (26.0)",
                Message = "AutoCAD Plant 3D is currently running command 'LINE'. Finish or cancel (Esc) the command in AutoCAD and click Refresh again."
            };
        }, ctsBusy.Token);

        Task srvIdle = StartServer(pipeIdle2026, req =>
        {
            if (req.Action == DwgLinkProtocol.ActionPing)
            {
                return new DwgRefreshIpcResponse
                {
                    Ok = true,
                    Message = "Ready",
                    AcadVersion = "AutoCAD Plant 3D 2026 (25.1)",
                    OpenDwgPaths = new List<string>()
                };
            }
            Interlocked.Increment(ref idleRefreshHits);
            return new DwgRefreshIpcResponse
            {
                Ok = true,
                AcadVersion = "AutoCAD Plant 3D 2026 (25.1)",
                Message = "Refreshed by idle 2026"
            };
        }, ctsIdle.Token);

        await Task.Delay(120);

        // 1) Busy newer 2027 + idle 2026 -> routes to idle 2026
        DwgRefreshIpcResponse resp1 = await client.SendRefreshAsync(new DwgRefreshIpcRequest
        {
            Action = DwgLinkProtocol.ActionRefresh,
            TargetOutputPath = Path.Combine(_tempDir, "Model.p3dview"),
            SourceDwgPath = Path.Combine(_tempDir, "Model.dwg")
        });
        Assert.True(resp1.Ok, resp1.Message);
        Assert.Equal("AutoCAD Plant 3D 2026 (25.1)", resp1.AcadVersion);
        Assert.Equal(0, Volatile.Read(ref busyRefreshHits));
        Assert.Equal(1, Volatile.Read(ref idleRefreshHits));

        // 2) Only busy 2027 remains -> returns explicit busy command message (NOT "[IPC_UNAVAILABLE]")
        ctsIdle.Cancel();
        await srvIdle;
        await Task.Delay(80);

        DwgRefreshIpcResponse resp2 = await client.SendRefreshAsync(new DwgRefreshIpcRequest
        {
            Action = DwgLinkProtocol.ActionRefresh,
            TargetOutputPath = Path.Combine(_tempDir, "Model.p3dview"),
            SourceDwgPath = Path.Combine(_tempDir, "Model.dwg")
        });
        Assert.False(resp2.Ok);
        Assert.False(DwgRefreshPipeClient.IsServerUnavailable(resp2));
        Assert.Contains("LINE", resp2.Message);
        Assert.Equal(1, Volatile.Read(ref busyRefreshHits));

        ctsBusy.Cancel();
        await srvBusy;
    }

    // =========================================================================
    // 4. DwgChangeMonitor Passive Detection & Suspend/Resume Tests
    // =========================================================================

    [Fact]
    public async Task DwgChangeMonitor_DetectsExternalDiskUpdate_AndSourceDwgBump_AndSuppressesSelfWritesWhenSuspended()
    {
        DateTime t0 = DateTime.UtcNow.AddMinutes(-10);
        string masterDwg = CreateDummyDwgFile(_tempDir, "Monitored_Master.dwg", "MON-DWG-V1", t0);
        string modelPath = Path.Combine(_tempDir, "Monitored_Model.p3dview");

        var linkV1 = new DwgSourceLinkMetadata
        {
            MasterDwg = DwgLinkTracker.CaptureFileStamp(masterDwg, "Monitored_Master.dwg", false),
            LastExportUtc = t0.ToString("O")
        };

        ExportResult expV1 = HtmlPackager.Export(
            CreateShiftedPlantScene("Monitored Model", 0, 0, 0, linkV1),
            new ExportOptions
            {
                Mode = OutputMode.DesktopPackage,
                OutputPath = modelPath,
                ModelTitle = "Monitored Model",
                LinkToSourceDwg = true,
                OpenAfterExport = false
            });

        using var host = new DesktopSessionHost(new DwgLinkRegistry(Path.Combine(_tempDir, "reg_mon.json")));
        Assert.True(host.OpenFile(modelPath).Ok);
        string initialExportId = host.ExportId;

        using var monitor = new DwgChangeMonitor(
            host,
            diskPollIntervalMs: 300,
            dwgPollIntervalMs: 300,
            fswDebounceMs: 80);

        var diskUpdatedTcs = new TaskCompletionSource<(bool IsNewModel, string Summary)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dwgModifiedTcs = new TaskCompletionSource<DwgChangeCheckResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        int diskEventCount = 0;

        monitor.DiskModelUpdated += (isNew, summary) =>
        {
            Interlocked.Increment(ref diskEventCount);
            diskUpdatedTcs.TrySetResult((isNew, summary));
        };
        monitor.SourceDwgStatusChanged += res =>
        {
            if (res.HasModifications)
                dwgModifiedTcs.TrySetResult(res);
        };

        monitor.Start();

        // Wait briefly for initial UpToDate DWG poll to settle
        await Task.Delay(350);
        Assert.Equal(0, Volatile.Read(ref diskEventCount));

        // 1) Self-write while Suspended MUST NOT fire DiskModelUpdated!
        monitor.Suspend();
        Assert.True(monitor.IsSuspended);
        DesktopSaveResult selfSave = host.HandleSave(new DesktopSaveRequest
        {
            ReviewJson = """{"version":2,"updatedAt":1750000500000,"reviewPins":[{"id":1,"title":"Self pin"}],"viewpoints":[]}""",
            ReviewUpdatedAt = 1750000500000L,
            ReviewPinsCount = 1,
            SaveAs = false
        });
        Assert.True(selfSave.Ok);
        await Task.Delay(250);
        monitor.Resume(refreshBaseline: true);
        Assert.False(monitor.IsSuspended);
        await Task.Delay(450);
        Assert.Equal(0, Volatile.Read(ref diskEventCount));

        // 2) Bump source DWG timestamp (+20s) -> SourceDwgStatusChanged MUST fire with Modified!
        File.SetLastWriteTimeUtc(masterDwg, t0.AddSeconds(20));
        Task dwgWait = await Task.WhenAny(dwgModifiedTcs.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(dwgModifiedTcs.Task, dwgWait);
        DwgChangeCheckResult dwgRes = await dwgModifiedTcs.Task;
        Assert.True(dwgRes.HasModifications);
        Assert.Contains(dwgRes.ModifiedFiles, f => f.Name == "Monitored_Master.dwg");

        // 3) External write of a newer model export on disk -> DiskModelUpdated MUST fire (without auto-reloading host!)
        HtmlPackager.Export(
            CreateShiftedPlantScene("Monitored Model", 0, 0, 0, linkV1, includeExtraDistantPipe: true),
            new ExportOptions
            {
                Mode = OutputMode.DesktopPackage,
                OutputPath = modelPath,
                ModelTitle = "Monitored Model",
                FixedWorldOriginCad = expV1.WorldOriginCad,
                LinkToSourceDwg = true,
                OpenAfterExport = false
            });

        Task diskWait = await Task.WhenAny(diskUpdatedTcs.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(diskUpdatedTcs.Task, diskWait);
        var (isNewModel, summary) = await diskUpdatedTcs.Task;
        Assert.True(isNewModel);
        Assert.Contains("Sync", summary);

        // User Preference A3: Monitor NEVER auto-reloads DesktopSessionHost behind the user's back!
        Assert.Equal(initialExportId, host.ExportId);
    }

    // =========================================================================
    // 5. Headless Chrome E2E Test for Handle-Based 3D Pin Remapping
    // =========================================================================

    [Fact]
    public async Task ViewerUiController_HeadlessChromeE2E_RemapsPinsByHandle_PreventsCrossXrefTheft_AndKeepsLegacyCompat()
    {
        string[] browserCandidates =
        [
            @"C:\Program Files\Google\Chrome\Application\chrome.exe",
            @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
            @"C:\Program Files\Microsoft\Edge\Application\msedge.exe"
        ];
        string? browserExe = browserCandidates.FirstOrDefault(File.Exists);
        if (browserExe is null)
            return; // Skip gracefully on CI without Chrome/Edge

        // Build a real SingleHtml viewer with 3 components across Master.dwg and XrefA.dwg:
        //   compId 1: Master.dwg, Handle="NEW_01" (newly inserted entity shifting old Handle="A10F" to compId 2!)
        //   compId 2: Master.dwg, Handle="A10F"   (was compId 1 before refresh!)
        //   compId 3: XrefA.dwg,  Handle="DEL_01" (same handle as an entity DELETED from Master.dwg — must NOT steal!)
        //   compId 4: XrefA.dwg,  Handle="UNIQ_9" (unique handle in XrefA.dwg)
        double mpu = CoordinateConverter.GetMetersPerUnit(DrawingUnit.Millimeters);
        var raw = new RawSceneData
        {
            ModelTitle = "Handle Remap E2E",
            SourceUnit = DrawingUnit.Millimeters,
            MetersPerUnit = mpu
        };

        void AddPipe(int compId, string sourceModel, string handle, string tag, double x0)
        {
            var rec = new ComponentRecord
            {
                CompId = compId,
                SourceModel = sourceModel,
                Category = "Piping",
                LineNumber = $"100-P-{compId:D2}",
                Size = "200",
                Spec = "CS150",
                PartType = "Pipe",
                Tag = tag
            };
            rec.Properties["Handle"] = handle;
            raw.Components.Add(rec);
            raw.Pipes.Add(new ParametricPipeRecord
            {
                CompId = compId,
                StartCad = new Vec3d(x0, 0, 3000),
                EndCad = new Vec3d(x0 + 2000, 0, 3000),
                OuterRadiusCad = 109.55
            });
        }

        AddPipe(1, "Master.dwg", "NEW_01", "P-NEW", 0);
        AddPipe(2, "Master.dwg", "A10F", "P-SHIFTED", 3000);
        AddPipe(3, "XrefA.dwg", "DEL_01", "P-XREF-COLLISION", 6000);
        AddPipe(4, "XrefA.dwg", "UNIQ_9", "P-XREF-UNIQUE", 9000);

        string htmlPath = Path.Combine(_tempDir, "pin_remap_e2e.html");
        HtmlPackager.Export(raw, new ExportOptions
        {
            Mode = OutputMode.SingleHtml,
            OutputPath = htmlPath,
            ModelTitle = "Handle Remap E2E",
            OpenAfterExport = false
        });

        // Inject an embedded review session exercising all 5 remapping cases + a verification harness
        const string initialReview = """
        {
          "version": 2,
          "updatedAt": 1750000123000,
          "viewpoints": [],
          "reviewPins": [
            {
              "id": 1,
              "title": "Shifted Pin",
              "severity": "Warning",
              "author": "QA",
              "note": "Should remap compId 1 -> 2",
              "compId": 1,
              "cadHandle": "A10F",
              "sourceModel": "Master.dwg",
              "pointGl": [1.5, 3.0, -0.5],
              "redlines": []
            },
            {
              "id": 2,
              "title": "Deleted Master Entity (Cross-XREF Collision)",
              "severity": "Clash",
              "author": "QA",
              "note": "DEL_01 deleted from Master.dwg; must NOT steal XrefA.dwg compId 3",
              "compId": 1,
              "cadHandle": "DEL_01",
              "sourceModel": "Master.dwg",
              "pointGl": [4.25, 2.75, -1.125],
              "redlines": []
            },
            {
              "id": 3,
              "title": "Deleted Nowhere Entity",
              "severity": "Info",
              "author": "QA",
              "note": "Handle GONE_99 does not exist anywhere -> compId 0, exact pointGl locked",
              "compId": 2,
              "cadHandle": "GONE_99",
              "sourceModel": "Master.dwg",
              "pointGl": [-2.5, 5.125, 0.75],
              "redlines": []
            },
            {
              "id": 4,
              "title": "Legacy Pin Without Handle",
              "severity": "Info",
              "author": "QA",
              "note": "Backward-compatible legacy pin keeps raw compId 4",
              "compId": 4,
              "pointGl": [7.0, 3.0, 0.0],
              "redlines": []
            }
          ]
        }
        """;

        string html = File.ReadAllText(htmlPath, Encoding.UTF8);
        html = html.Replace(
            "<script id=\"p3d-embedded-review-data\" type=\"application/json\">{}</script>",
            "<script id=\"p3d-embedded-review-data\" type=\"application/json\">" + initialReview + "</script>",
            StringComparison.Ordinal);

        const string testScript = """
        <script>
        (async function runHandleRemapE2E() {
          const deadline = Date.now() + 10000;
          while ((!window.P3D || !window.P3D.app || !window.P3D.app.ui || window.P3D.app.ui.reviewPins.length < 4) && Date.now() < deadline) {
            await new Promise(r => setTimeout(r, 50));
          }
          try {
            const { ui, sceneMgr, store } = window.P3D.app;
            const byId = (id) => ui.reviewPins.find(p => p.id === id);

            const p1 = byId(1);
            const p2 = byId(2);
            const p3 = byId(3);
            const p4 = byId(4);

            // 1) Shifted compId remapped from 1 -> 2 via (Master.dwg, A10F)
            if (!p1 || p1.compId !== 2 || p1.cadHandle !== "A10F" || p1.sourceModel !== "Master.dwg") {
              throw new Error("Pin 1 failed remap: " + JSON.stringify(p1));
            }
            // Activating Pin 1 selects compId 2 (P-SHIFTED), NOT compId 1 (P-NEW)!
            ui.activateReviewPin(1);
            const sel1 = Array.from(sceneMgr.selectedCompIds);
            if (sel1.length !== 1 || sel1[0] !== 2) {
              throw new Error("Pin 1 activate selected wrong compId: " + JSON.stringify(sel1));
            }

            // 2) Cross-XREF non-theft: DEL_01 deleted from Master.dwg MUST NOT steal XrefA.dwg compId 3!
            if (!p2 || p2.compId !== 0) {
              throw new Error("Pin 2 stole XREF component or failed: compId=" + (p2 && p2.compId));
            }
            if (Math.abs(p2.pointGl.x - 4.25) > 1e-6 || Math.abs(p2.pointGl.y - 2.75) > 1e-6 || Math.abs(p2.pointGl.z - (-1.125)) > 1e-6) {
              throw new Error("Pin 2 pointGl drifted: " + JSON.stringify(p2.pointGl));
            }

            // 3) Deleted entity -> compId 0 with exact pointGl preserved, does not select wrong component
            sceneMgr.setSelection([]);
            ui.activateReviewPin(3);
            if (!p3 || p3.compId !== 0 || sceneMgr.selectedCompIds.size !== 0) {
              throw new Error("Pin 3 failed deleted-entity check: compId=" + (p3 && p3.compId) + ", sel=" + sceneMgr.selectedCompIds.size);
            }
            if (Math.abs(p3.pointGl.x - (-2.5)) > 1e-6 || Math.abs(p3.pointGl.y - 5.125) > 1e-6 || Math.abs(p3.pointGl.z - 0.75) > 1e-6) {
              throw new Error("Pin 3 pointGl drifted: " + JSON.stringify(p3.pointGl));
            }

            // 4) Legacy pin without cadHandle preserves raw compId 4
            if (!p4 || p4.compId !== 4 || p4.cadHandle !== "") {
              throw new Error("Pin 4 legacy compat failed: " + JSON.stringify(p4));
            }

            // 5) Creating a new pin on compId 4 captures cadHandle + sourceModel and serializes them
            const created = ui._createReviewPinAt({ compId: 4, pointGl: new THREE.Vector3(9, 3, 0) });
            if (!created || created.cadHandle !== "UNIQ_9" || created.sourceModel !== "XrefA.dwg") {
              throw new Error("Created pin missing handle/sourceModel: " + JSON.stringify(created));
            }
            const payload = ui._buildReviewSessionPayload(1750000999000);
            const ser5 = payload.reviewPins.find(p => p.id === created.id);
            const ser4 = payload.reviewPins.find(p => p.id === 4);
            if (!ser5 || ser5.cadHandle !== "UNIQ_9" || ser5.sourceModel !== "XrefA.dwg") {
              throw new Error("Serialized pin 5 missing handle/sourceModel: " + JSON.stringify(ser5));
            }
            if (!ser4 || "cadHandle" in ser4 || "sourceModel" in ser4) {
              throw new Error("Legacy pin 4 should omit empty cadHandle/sourceModel: " + JSON.stringify(ser4));
            }

            document.title = "PIN_REMAP_E2E_PASS";
          } catch (err) {
            document.title = "PIN_REMAP_E2E_FAIL:" + (err && err.message ? err.message : String(err));
          }
        })();
        </script>
        """;

        int bodyEnd = html.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
        Assert.True(bodyEnd > 0);
        html = html.Insert(bodyEnd, testScript);
        File.WriteAllText(htmlPath, html, Encoding.UTF8);

        string profileDir = Path.Combine(_tempDir, "chrome_profile_remap");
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
            throw new TimeoutException("Headless Chrome timed out during Handle-based pin remapping E2E test.");
        }

        string domOut = await outTask;
        string errOut = await errTask;
        int titleStart = domOut.IndexOf("<title>", StringComparison.OrdinalIgnoreCase);
        int titleEnd = titleStart >= 0 ? domOut.IndexOf("</title>", titleStart, StringComparison.OrdinalIgnoreCase) : -1;
        string titleTag = (titleStart >= 0 && titleEnd > titleStart)
            ? domOut[titleStart..(titleEnd + 8)]
            : $"NO_TITLE (len={domOut.Length}, err={errOut})";

        Assert.Contains("PIN_REMAP_E2E_PASS", titleTag);
    }

    // =========================================================================
    // 6. Static Plant 3D Database Link Safety & Bundle Registration Guard Tests
    // =========================================================================

    [Fact]
    public void PluginSource_StaticGuard_ZeroForbiddenDatabaseMutationApis_AndReadOnlyInvariants()
    {
        string repoRoot = GetRepoRoot();
        string pluginRoot = Path.Combine(repoRoot, "src", "Plant3DtoHTML.Plugin");
        Assert.True(Directory.Exists(pluginRoot), $"Plugin source directory not found: {pluginRoot}");

        string[] csFiles = Directory.GetFiles(pluginRoot, "*.cs", SearchOption.AllDirectories)
            .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) &&
                        !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        Assert.NotEmpty(csFiles);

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

        var violations = new List<string>();
        foreach (string file in csFiles)
        {
            string text = File.ReadAllText(file, Encoding.UTF8);
            foreach (string token in forbiddenTokens)
            {
                if (Regex.IsMatch(text, $@"\b{Regex.Escape(token)}\b", RegexOptions.CultureInvariant))
                {
                    violations.Add($"{Path.GetRelativePath(repoRoot, file)} contains forbidden API '{token}'");
                }
            }
        }
        Assert.Empty(violations);

        // Verify PlantMetadataExtractor guards DataLinksManager queries with GetDrawingId(db) > 0
        string metaCs = File.ReadAllText(Path.Combine(pluginRoot, "Extraction", "PlantMetadataExtractor.cs"), Encoding.UTF8);
        Assert.Contains("GetDrawingId(db) > 0", metaCs);
        Assert.Contains("IsDatabaseAlreadyEnlisted(ent.Database)", metaCs);

        // Verify DwgRefreshService opens closed DWGs strictly read-only, calls CloseAndDiscard in finally,
        // restores HostApplicationServices.WorkingDatabase, and isolates GUI-only acmgd.dll open behind a headless host guard
        string refreshCs = File.ReadAllText(Path.Combine(pluginRoot, "Links", "DwgRefreshService.cs"), Encoding.UTF8);
        Assert.Contains("forReadOnly: true", refreshCs);
        Assert.Contains("CloseAndDiscard", refreshCs);
        Assert.Contains("IsHeadlessConsoleHost()", refreshCs);
        Assert.Contains("MethodImplOptions.NoInlining", refreshCs);
        Assert.Contains("NeedsCommandContextForIpcRefresh", refreshCs);
        Assert.Contains("HostApplicationServices.WorkingDatabase", refreshCs);

        // Verify PluginEntry zeroes session secrets in Terminate() and starts IPC server safely
        string entryCs = File.ReadAllText(Path.Combine(pluginRoot, "PluginEntry.cs"), Encoding.UTF8);
        Assert.Contains("DwgRefreshService.ClearSessionSecrets()", entryCs);
        Assert.Contains("P3D2HTMLREFRESH", entryCs);
        Assert.Contains("EnsurePipeServerStarted()", entryCs);

        // Verify DwgRefreshPipeServer uses per-process pipes (no blocking single-instance lock),
        // marshals onto AutoCAD's main STA thread Dispatcher, uses ExecuteInCommandContextAsync for closed DWGs,
        // and detects both modal dialogs and active commands via IsQuiescent / CommandInProgress
        string pipeServerCs = File.ReadAllText(Path.Combine(pluginRoot, "Links", "DwgRefreshPipeServer.cs"), Encoding.UTF8);
        Assert.Contains("Environment.ProcessId", pipeServerCs);
        Assert.DoesNotContain("TryAcquireSingleInstanceLock", pipeServerCs);
        Assert.Contains("CaptureMainThreadDispatcher()", pipeServerCs);
        Assert.Contains("dispatcher.BeginInvoke(", pipeServerCs);
        Assert.Contains("EnterModal", pipeServerCs);
        Assert.Contains("ExecuteInCommandContextAsync", pipeServerCs);
        Assert.Contains("IsQuiescent", pipeServerCs);
        Assert.Contains("CommandInProgress", pipeServerCs);

        // Verify PackageContents.xml registers P3D2HTMLREFRESH for both AutoCAD 2026 and 2027
        string pkgXml = File.ReadAllText(Path.Combine(repoRoot, "scripts", "PackageContents.xml"), Encoding.UTF8);
        int refreshCmdCount = Regex.Matches(pkgXml, @"Local=""P3D2HTMLREFRESH""\s+Global=""P3D2HTMLREFRESH""").Count;
        Assert.Equal(2, refreshCmdCount);
    }

    [Fact]
    public void CoreEmbeddedViewerResources_Sha256Parity_MatchesSourceViewerAssets()
    {
        string repoRoot = GetRepoRoot();
        string viewerDir = Path.Combine(repoRoot, "src", "Viewer");

        (string LogicalName, string RelPath)[] assets =
        [
            ("Viewer.template.html", "template.html"),
            ("Viewer.styles.css", "styles.css"),
            ("Viewer.vendor.three.bundle.js", Path.Combine("vendor", "three.bundle.js")),
            ("Viewer.js.binaryDecoder.js", Path.Combine("js", "binaryDecoder.js")),
            ("Viewer.js.sceneManager.js", Path.Combine("js", "sceneManager.js")),
            ("Viewer.js.pickingEngine.js", Path.Combine("js", "pickingEngine.js")),
            ("Viewer.js.cameraControls.js", Path.Combine("js", "cameraControls.js")),
            ("Viewer.js.sectionGizmo.js", Path.Combine("js", "sectionGizmo.js")),
            ("Viewer.js.uiController.js", Path.Combine("js", "uiController.js"))
        ];

        void AssertAssemblyParity(System.Reflection.Assembly asm, string label)
        {
            foreach (var (logicalName, relPath) in assets)
            {
                string diskPath = Path.Combine(viewerDir, relPath);
                Assert.True(File.Exists(diskPath), $"Source viewer asset missing: {diskPath}");

                using Stream? embedded = asm.GetManifestResourceStream(logicalName);
                Assert.True(embedded != null, $"Missing embedded resource '{logicalName}' in {label}");

                byte[] diskHash = SHA256.HashData(File.ReadAllBytes(diskPath));
                using var ms = new MemoryStream();
                embedded!.CopyTo(ms);
                byte[] embeddedHash = SHA256.HashData(ms.ToArray());

                Assert.Equal(Convert.ToHexString(diskHash), Convert.ToHexString(embeddedHash));
            }
        }

        AssertAssemblyParity(typeof(HtmlPackager).Assembly, "loaded Plant3DtoHTML.Core.dll");

        string distCoreDll = Path.Combine(repoRoot, "dist", "Plant3DViewer", "Plant3DtoHTML.Core.dll");
        if (File.Exists(distCoreDll))
        {
            var alc = new System.Runtime.Loader.AssemblyLoadContext("DistCoreParityCheck", isCollectible: true);
            try
            {
                using var dllStream = new MemoryStream(File.ReadAllBytes(distCoreDll));
                System.Reflection.Assembly distAsm = alc.LoadFromStream(dllStream);
                AssertAssemblyParity(distAsm, distCoreDll);
            }
            finally
            {
                alc.Unload();
            }
        }
    }
}
