using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Plant3DtoHTML.Core.Geometry;
using Plant3DtoHTML.Core.Models;
using Plant3DtoHTML.Core.Packaging;
using Plant3DtoHTML.Core.Serialization;
using Plant3DtoHTML.Desktop.Services;
using Xunit;

namespace Plant3DtoHTML.Tests;

public sealed class DesktopHostTests : IDisposable
{
    private readonly string _tempDir;

    public DesktopHostTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "P3D_DesktopHostTests_" + Guid.NewGuid().ToString("N"));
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
            // Ignore cleanup lock races
        }
    }

    [Theory]
    [InlineData("https://p3d.local/")]
    [InlineData("https://p3d.local/index.html")]
    [InlineData("https://p3d.local/index.html?load=3")]
    [InlineData("https://p3d.local/styles.css")]
    [InlineData("https://p3d.local/vendor/three.bundle.js")]
    [InlineData("https://p3d.local/js/uiController.js")]
    [InlineData("https://p3d.local/model/chunk/0")]
    [InlineData("https://p3d.local/model/appended/2")]
    [InlineData("https://p3d.local/model/review.json")]
    public void AirGap_IsAllowedUri_AllowsStrictVirtualHostOnly(string uri)
    {
        Assert.True(AirGapResourceProvider.IsAllowedUri(uri));
        Assert.True(AirGapResourceProvider.IsAllowedUri(new Uri(uri)));
    }

    [Theory]
    [InlineData("https://google.com/")]
    [InlineData("https://www.google.com/search?q=plant3d")]
    [InlineData("http://192.168.1.1/api")]
    [InlineData("http://p3d.local/index.html")]
    [InlineData("https://p3d.local:8443/index.html")]
    [InlineData("https://p3d.local.evil.com/index.html")]
    [InlineData("https://sub.p3d.local/index.html")]
    [InlineData("https://user@p3d.local/index.html")]
    [InlineData("ws://p3d.local/socket")]
    [InlineData("wss://p3d.local/socket")]
    [InlineData("file:///C:/Windows/win.ini")]
    [InlineData("javascript:alert(1)")]
    [InlineData("data:text/html,<script>alert(1)</script>")]
    [InlineData("blob:https://p3d.local/1234-5678")]
    [InlineData("https://p3d.local/../secret.txt")]
    [InlineData("https://p3d.local/js/%2e%2e/styles.css")]
    [InlineData("https://p3d.local/js\\uiController.js")]
    [InlineData("")]
    public void AirGap_IsAllowedUri_BlocksAllExternalAndTraversalUris(string uri)
    {
        Assert.False(AirGapResourceProvider.IsAllowedUri(uri));

        var provider = new AirGapResourceProvider();
        AirGapResponse resp = provider.ResolveRequest(uri);
        Assert.Equal(403, resp.StatusCode);
    }

    [Fact]
    public void AirGap_ResolveRequest_ServesEmbeddedAssetsChunksAppendedAndReviewJson()
    {
        byte[] fakeChunk0 = Encoding.UTF8.GetBytes("P3DW_CHUNK_0_BINARY");
        byte[] fakeChunk1 = Encoding.UTF8.GetBytes("P3DW_CHUNK_1_BINARY");
        byte[] fakeAppended = Encoding.UTF8.GetBytes("P3DW_APPENDED_AREA");
        const string reviewJson = """{"version":2,"updatedAt":1735000001000,"reviewPins":[{"id":"p1"}],"viewpoints":[]}""";

        var provider = new AirGapResourceProvider();
        provider.SetSnapshot(new DesktopModelSnapshot(
            HasModel: true,
            ExportId: "exp-abc-123",
            ModelTitle: "Unit 100 <Piping>",
            IsEncrypted: true,
            SourceFileName: "Unit100.p3dview",
            Chunks: [fakeChunk0, fakeChunk1],
            AppendedPackages: [new P3dViewAppendedPackage("Area 200 Steel", fakeAppended)],
            ReviewJson: reviewJson));

        AirGapResponse indexResp = provider.ResolveRequest("https://p3d.local/");
        Assert.Equal(200, indexResp.StatusCode);
        Assert.StartsWith("text/html", indexResp.ContentType);
        string html = Encoding.UTF8.GetString(indexResp.Body);
        Assert.Contains("\"mode\":\"desktop\"", html);
        Assert.Contains("\"totalChunks\":2", html);
        Assert.Contains("\"appendedCount\":1", html);
        Assert.Contains("\"exportId\":\"exp-abc-123\"", html);
        Assert.DoesNotContain("<Piping>", html); // HTML/JS escaped
        Assert.Contains("https://p3d.local/styles.css", html);
        Assert.Contains("https://p3d.local/vendor/three.bundle.js", html);
        Assert.Contains("https://p3d.local/js/uiController.js", html);
        Assert.NotNull(indexResp.ExtraHeaders);
        Assert.True(indexResp.ExtraHeaders!.ContainsKey("Content-Security-Policy"));

        foreach (string assetPath in new[]
        {
            "/styles.css",
            "/vendor/three.bundle.js",
            "/js/binaryDecoder.js",
            "/js/sceneManager.js",
            "/js/pickingEngine.js",
            "/js/cameraControls.js",
            "/js/sectionGizmo.js",
            "/js/uiController.js"
        })
        {
            AirGapResponse asset = provider.ResolveRequest("https://p3d.local" + assetPath);
            Assert.Equal(200, asset.StatusCode);
            Assert.True(asset.Body.Length > 100, $"Expected embedded asset {assetPath} to be non-empty.");
        }

        AirGapResponse chunk0 = provider.ResolveRequest("https://p3d.local/model/chunk/0");
        Assert.Equal(200, chunk0.StatusCode);
        Assert.Equal("application/octet-stream", chunk0.ContentType);
        Assert.Equal(fakeChunk0, chunk0.Body);

        AirGapResponse chunk1 = provider.ResolveRequest("https://p3d.local/model/chunk/1");
        Assert.Equal(200, chunk1.StatusCode);
        Assert.Equal(fakeChunk1, chunk1.Body);

        AirGapResponse chunkOob = provider.ResolveRequest("https://p3d.local/model/chunk/2");
        Assert.Equal(404, chunkOob.StatusCode);

        AirGapResponse app0 = provider.ResolveRequest("https://p3d.local/model/appended/0");
        Assert.Equal(200, app0.StatusCode);
        Assert.Equal("application/octet-stream", app0.ContentType);
        Assert.Equal(fakeAppended, app0.Body);
        Assert.Equal("Area 200 Steel", app0.ExtraHeaders!["X-P3D-Title"]);

        AirGapResponse revResp = provider.ResolveRequest("https://p3d.local/model/review.json");
        Assert.Equal(200, revResp.StatusCode);
        Assert.StartsWith("application/json", revResp.ContentType);
        Assert.Equal(reviewJson, Encoding.UTF8.GetString(revResp.Body));

        AirGapResponse missing = provider.ResolveRequest("https://p3d.local/unknown/path");
        Assert.Equal(404, missing.StatusCode);
    }

    [Fact]
    public void DesktopSessionHost_PlainAndEncrypted_SaveInPlace_SyncAndConflictDetection()
    {
        string p3dPath = Path.Combine(_tempDir, "Unit100_Enc.p3dview");
        const string password = "Plant3D!Secure#2026";
        byte[] chunkBytes = CreateSampleP3dwChunk("Unit 100");
        byte[] originalChunkHash = SHA256.HashData(chunkBytes);

        var initialInput = new P3dViewWriteInput
        {
            ExportId = "exp-unit100-v1",
            ModelTitle = "Unit 100",
            Chunks = [chunkBytes],
            AppendedPackages = [],
            ReviewJson = """{"version":2,"exportId":"exp-unit100-v1","updatedAt":1700000001000,"reviewPins":[],"viewpoints":[]}""",
            ReviewUpdatedAt = 1700000001000,
            ReviewPinsCount = 0,
            ReviewViewpointsCount = 0
        };
        P3dViewContainer.Write(p3dPath, initialInput, password);

        // Wrong password must fail cleanly
        using (var wrongHost = new DesktopSessionHost())
        {
            DesktopOpenOutcome fail = wrongHost.OpenFile(p3dPath, "WrongPassword");
            Assert.False(fail.Ok);
            Assert.True(fail.WrongPassword);
            Assert.False(wrongHost.HasOpenModel);
        }

        // Open same encrypted shared-folder file in two independent reviewer sessions (User A & User B)
        using var hostA = new DesktopSessionHost();
        using var hostB = new DesktopSessionHost();

        DesktopOpenOutcome openA = hostA.OpenFile(p3dPath, password);
        DesktopOpenOutcome openB = hostB.OpenFile(p3dPath, password);
        Assert.True(openA.Ok);
        Assert.True(openA.IsEncrypted);
        Assert.Equal(1, openA.ChunkCount);
        Assert.True(openB.Ok);

        // User A performs zero-dialog in-place Save with 1 new pin
        const string reviewA = """{"version":2,"exportId":"exp-unit100-v1","updatedAt":1700000005000,"reviewPins":[{"id":"pin-A","title":"Valve clash"}],"viewpoints":[]}""";
        DesktopSaveResult saveA = hostA.HandleSave(new DesktopSaveRequest
        {
            ReviewJson = reviewA,
            ReviewUpdatedAt = 1700000005000,
            ReviewPinsCount = 1,
            ReviewViewpointsCount = 0,
            SaveAs = false
        });
        Assert.True(saveA.Ok);
        Assert.False(saveA.Conflict);
        Assert.Equal("Unit100_Enc.p3dview", saveA.SavedName);
        Assert.True(saveA.UpdatedAt >= 1700000005000);

        // User B tries to save WITHOUT syncing first -> must trigger review-conflict guard!
        const string reviewB = """{"version":2,"exportId":"exp-unit100-v1","updatedAt":1700000006000,"reviewPins":[{"id":"pin-B","title":"Ladder check"}],"viewpoints":[]}""";
        DesktopSaveResult conflictB = hostB.HandleSave(new DesktopSaveRequest
        {
            ReviewJson = reviewB,
            ReviewUpdatedAt = 1700000006000,
            ReviewPinsCount = 1,
            ReviewViewpointsCount = 0,
            SaveAs = false
        });
        Assert.False(conflictB.Ok);
        Assert.True(conflictB.Conflict);
        Assert.Equal("review-conflict", conflictB.ConflictKind);
        Assert.Equal(1, conflictB.DiskPinsCount);

        // User B runs Sync (~10 ms tail-only read without reloading geometry) -> receives User A's pin!
        DesktopSyncResult syncB = hostB.HandleSync();
        Assert.Equal("updated", syncB.Status);
        Assert.NotNull(syncB.ReviewJson);
        Assert.Contains("pin-A", syncB.ReviewJson!);
        Assert.Equal(saveA.UpdatedAt, syncB.UpdatedAt);

        // Second Sync immediately returns up-to-date
        DesktopSyncResult syncB2 = hostB.HandleSync();
        Assert.Equal("up-to-date", syncB2.Status);

        // Verify immutable 3D geometry bytes were preserved bit-for-bit after atomic review update
        P3dViewOpenResult verifyDisk = P3dViewContainer.OpenFull(p3dPath, password);
        Assert.Equal(originalChunkHash, SHA256.HashData(verifyDisk.Chunks[0]));
        Assert.Contains("pin-A", verifyDisk.ReviewJson);

        // Re-export new unencrypted model with a NEW exportId to the same path -> Sync signals "new-model"
        byte[] chunkV2 = CreateSampleP3dwChunk("Unit 100 Rev 2");
        P3dViewContainer.Write(
            p3dPath,
            new P3dViewWriteInput
            {
                ExportId = "exp-unit100-v2",
                ModelTitle = "Unit 100 Rev 2",
                Chunks = [chunkV2],
                AppendedPackages = [],
                ReviewJson = "{}",
                ReviewUpdatedAt = 0,
                ReviewPinsCount = 0,
                ReviewViewpointsCount = 0
            },
            password: null);

        // Saving stale exportId before Sync must trigger export-mismatch conflict EVEN WITH ForceOverwrite=true
        DesktopSaveResult mismatchSave = hostA.HandleSave(new DesktopSaveRequest
        {
            ReviewJson = reviewA,
            ReviewUpdatedAt = saveA.UpdatedAt + 1000,
            ReviewPinsCount = 1,
            SaveAs = false,
            ForceOverwrite = true
        });
        Assert.False(mismatchSave.Ok);
        Assert.True(mismatchSave.Conflict);
        Assert.Equal("export-mismatch", mismatchSave.ConflictKind);

        // Sync detects new-model and reloads new chunks into DesktopSessionHost seamlessly
        DesktopSyncResult syncNewModel = hostA.HandleSync();
        Assert.Equal("new-model", syncNewModel.Status);
        Assert.Equal("exp-unit100-v2", syncNewModel.ExportId);
        Assert.Equal("exp-unit100-v2", hostA.ExportId);
        Assert.Equal(SHA256.HashData(chunkV2), SHA256.HashData(hostA.GetSnapshot().Chunks[0]));
    }

    [Fact]
    public void DesktopSessionHost_SyncDetectsTeammateAppendedPackageAndEncryptionToggle()
    {
        string p3dPath = Path.Combine(_tempDir, "SharedUnit.p3dview");
        byte[] baseChunk = CreateSampleP3dwChunk("Shared Unit");
        P3dViewContainer.Write(
            p3dPath,
            new P3dViewWriteInput
            {
                ExportId = "exp-shared-1",
                ModelTitle = "Shared Unit",
                Chunks = [baseChunk],
                AppendedPackages = [],
                ReviewJson = """{"version":2,"exportId":"exp-shared-1","updatedAt":1700000001000,"reviewPins":[],"viewpoints":[]}""",
                ReviewUpdatedAt = 1700000001000
            },
            password: null);

        using var userA = new DesktopSessionHost();
        using var userB = new DesktopSessionHost();
        Assert.True(userA.OpenFile(p3dPath).Ok);
        Assert.True(userB.OpenFile(p3dPath).Ok);

        // User A appends a .p3dweb area package and saves in-place (same exportId!)
        byte[] areaBytes = CreateSampleP3dwChunk("Area 900 Pipe Rack");
        DesktopSaveResult saveA = userA.HandleSave(new DesktopSaveRequest
        {
            ReviewJson = """{"version":2,"exportId":"exp-shared-1","updatedAt":1700000005000,"reviewPins":[],"viewpoints":[]}""",
            ReviewUpdatedAt = 1700000005000,
            SaveAs = false,
            AppendedPackages = [new P3dViewAppendedPackage("Area 900 Pipe Rack", areaBytes)]
        });
        Assert.True(saveA.Ok);

        // User B syncs -> MUST detect AppendedCount change and return "new-model" + reload appended package!
        DesktopSyncResult syncB = userB.HandleSync();
        Assert.Equal("new-model", syncB.Status);
        Assert.False(syncB.RequiresPassword);
        Assert.Equal(1, userB.AppendedCount);
        Assert.Equal("Area 900 Pipe Rack", userB.GetSnapshot().AppendedPackages[0].Title);

        // Now file on disk toggles to encrypted (same exportId) -> Sync MUST signal new-model + RequiresPassword
        P3dViewContainer.Write(
            p3dPath,
            new P3dViewWriteInput
            {
                ExportId = "exp-shared-1",
                ModelTitle = "Shared Unit",
                Chunks = [baseChunk],
                AppendedPackages = [new P3dViewAppendedPackage("Area 900 Pipe Rack", areaBytes)],
                ReviewJson = """{"version":2,"exportId":"exp-shared-1","updatedAt":1700000009000,"reviewPins":[],"viewpoints":[]}""",
                ReviewUpdatedAt = 1700000009000
            },
            password: "ToggledPassword!99");

        DesktopSyncResult syncEncrypted = userB.HandleSync();
        Assert.Equal("new-model", syncEncrypted.Status);
        Assert.True(syncEncrypted.RequiresPassword);
    }

    [Fact]
    public void DesktopSessionHost_SaveAs_And_LegacyHtml_OpenSaveSync()
    {
        // Export a real SingleHtml file via HtmlPackager, open in DesktopSessionHost, Save in-place, and Save As .p3dview
        string htmlPath = Path.Combine(_tempDir, "LegacyUnit.html");
        RawSceneData scene = CreateSampleRawScene("Legacy Unit");
        ExportResult exp = HtmlPackager.Export(scene, new ExportOptions
        {
            Mode = OutputMode.SingleHtml,
            OutputPath = htmlPath,
            ModelTitle = "Legacy Unit",
            OpenAfterExport = false
        });
        Assert.True(File.Exists(exp.MainOutputPath));

        using var host = new DesktopSessionHost();
        DesktopOpenOutcome openHtml = host.OpenFile(exp.MainOutputPath);
        Assert.True(openHtml.Ok);
        Assert.Equal(DesktopFileKind.LegacyHtml, openHtml.FileKind);
        Assert.True(openHtml.ChunkCount >= 1);

        // Append an area package and save in-place back to legacy HTML -> must embed p3d-appended-pkg!
        string areaPath = Path.Combine(_tempDir, "LegacyArea.p3dweb");
        HtmlPackager.Export(CreateSampleRawScene("Legacy Area 2"), new ExportOptions
        {
            Mode = OutputMode.AreaPackage,
            OutputPath = areaPath,
            ModelTitle = "Legacy Area 2",
            OpenAfterExport = false
        });
        host.AppendAreaPackage(areaPath);

        const string rev1 = """{"version":2,"updatedAt":1710000001000,"reviewPins":[{"id":"hp1","title":"Check flange"}],"viewpoints":[]}""";
        DesktopSaveResult saveHtml = host.HandleSave(new DesktopSaveRequest
        {
            ReviewJson = rev1,
            ReviewUpdatedAt = 1710000001000,
            ReviewPinsCount = 1,
            SaveAs = false
        });
        Assert.True(saveHtml.Ok);
        string savedHtmlContent = File.ReadAllText(exp.MainOutputPath);
        Assert.Contains("Check flange", savedHtmlContent);
        Assert.Contains("p3d-appended-pkg", savedHtmlContent);

        // Re-extracting the legacy HTML must round-trip both the review pin and the appended package!
        P3dViewOpenResult reExtracted = P3dViewContainer.ExtractFromLegacyHtml(exp.MainOutputPath);
        Assert.Single(reExtracted.AppendedPackages);
        Assert.Contains("Check flange", reExtracted.ReviewJson);

        // Save As encrypted .p3dview
        string p3dOut = Path.Combine(_tempDir, "Converted.p3dview");
        DesktopSaveResult saveAsRes = host.HandleSave(new DesktopSaveRequest
        {
            ReviewJson = rev1,
            ReviewUpdatedAt = saveHtml.UpdatedAt + 1000,
            ReviewPinsCount = 1,
            SaveAs = true,
            TargetPath = p3dOut,
            NewPassword = "ConvertPassword123!"
        });
        Assert.True(saveAsRes.Ok);
        Assert.True(File.Exists(p3dOut));
        Assert.Equal(DesktopFileKind.P3dView, host.CurrentFileKind);
        Assert.True(host.IsEncrypted);

        P3dViewManifest m = P3dViewContainer.ReadManifest(p3dOut);
        Assert.True(m.Encrypted);
        Assert.Equal(1, m.ReviewPinsCount);
    }

    [Fact]
    public void DesktopSessionHost_RegisterFileAssociation_HkcuRoundTrip()
    {
        if (!OperatingSystem.IsWindows())
            return;

        string testPrefix = $@"Software\Plant3DViewer_Test_{Guid.NewGuid():N}";
        string fakeExe = Path.Combine(_tempDir, "Plant3DViewer.exe");

        try
        {
            FileAssociationResult reg = DesktopSessionHost.RegisterFileAssociation(fakeExe, testPrefix);
            Assert.True(reg.Ok, reg.Message);

            string? progId = DesktopSessionHost.ReadHkcuDefaultValue($@"{testPrefix}\.p3dview");
            string? cmd = DesktopSessionHost.ReadHkcuDefaultValue($@"{testPrefix}\{DesktopSessionHost.ProgId}\shell\open\command");
            Assert.Equal(DesktopSessionHost.ProgId, progId);
            Assert.Equal($"\"{fakeExe}\" \"%1\"", cmd);
        }
        finally
        {
            FileAssociationResult unreg = DesktopSessionHost.UnregisterFileAssociation(testPrefix);
            Assert.True(unreg.Ok, unreg.Message);
            Assert.Null(DesktopSessionHost.ReadHkcuDefaultValue($@"{testPrefix}\.p3dview"));
        }
    }

    [Fact]
    public void DesktopHost_WebView2SecurityLockdown_ContractAudit()
    {
        string mainWindowCs = Path.GetFullPath(
            Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "Plant3DtoHTML.Desktop", "MainWindow.xaml.cs"));
        Assert.True(File.Exists(mainWindowCs), $"Expected MainWindow.xaml.cs at {mainWindowCs}");

        string code = File.ReadAllText(mainWindowCs);
        string[] requiredFlags =
        [
            "AreDevToolsEnabled = false",
            "AreDefaultContextMenusEnabled = false",
            "AreBrowserAcceleratorKeysEnabled = false",
            "IsStatusBarEnabled = false",
            "IsBuiltInErrorPageEnabled = false",
            "IsZoomControlEnabled = false",
            "IsGeneralAutofillEnabled = false",
            "IsPasswordAutosaveEnabled = false",
            "--disable-background-networking",
            "--disable-sync",
            "--no-first-run",
            "NewWindowRequested",
            "NavigationStarting",
            "WebResourceRequested"
        ];

        foreach (string flag in requiredFlags)
        {
            Assert.Contains(flag, code);
        }
    }

    [Fact]
    public void DesktopSessionHost_AppendAreaPackage_PersistsOnInPlaceSave()
    {
        string mainPath = Path.Combine(_tempDir, "MainUnit.p3dview");
        string areaPath = Path.Combine(_tempDir, "Area200.p3dweb");

        HtmlPackager.Export(CreateSampleRawScene("Main Unit"), new ExportOptions
        {
            Mode = OutputMode.DesktopPackage,
            OutputPath = mainPath,
            ModelTitle = "Main Unit",
            OpenAfterExport = false
        });
        HtmlPackager.Export(CreateSampleRawScene("Area 200 Steel"), new ExportOptions
        {
            Mode = OutputMode.AreaPackage,
            OutputPath = areaPath,
            ModelTitle = "Area 200 Steel",
            OpenAfterExport = false
        });

        using var host = new DesktopSessionHost();
        DesktopOpenOutcome open = host.OpenFile(mainPath);
        Assert.True(open.Ok);
        Assert.Equal(0, open.AppendedCount);

        var (idx, title, byteLen) = host.AppendAreaPackage(areaPath);
        Assert.Equal(0, idx);
        Assert.False(string.IsNullOrWhiteSpace(title));
        Assert.True(byteLen > 0);
        Assert.Equal(1, host.AppendedCount);

        // AirGapResourceProvider immediately serves the appended package on /model/appended/0
        var provider = new AirGapResourceProvider(host);
        AirGapResponse appResp = provider.ResolveRequest("https://p3d.local/model/appended/0");
        Assert.Equal(200, appResp.StatusCode);
        Assert.Equal(byteLen, appResp.Body.Length);

        // In-place Save persists the appended package into the .p3dview container
        DesktopSaveResult save = host.HandleSave(new DesktopSaveRequest
        {
            ReviewJson = """{"version":2,"updatedAt":1720000001000,"reviewPins":[],"viewpoints":[]}""",
            ReviewUpdatedAt = 1720000001000,
            SaveAs = false
        });
        Assert.True(save.Ok);

        // Saving a second delta appended package from JS appends (does not overwrite existing Area 200)
        byte[] area300Bytes = CreateSampleP3dwChunk("Area 300 Equipment");
        DesktopSaveResult save2 = host.HandleSave(new DesktopSaveRequest
        {
            ReviewJson = """{"version":2,"updatedAt":1720000005000,"reviewPins":[],"viewpoints":[]}""",
            ReviewUpdatedAt = 1720000005000,
            SaveAs = false,
            AppendedPackages = [new P3dViewAppendedPackage("Area 300 Equipment", area300Bytes)]
        });
        Assert.True(save2.Ok);

        P3dViewOpenResult reopened = P3dViewContainer.OpenFull(mainPath);
        Assert.Equal(2, reopened.AppendedPackages.Count);
        Assert.Equal(byteLen, reopened.AppendedPackages[0].PayloadBytes.Length);
        Assert.Equal("Area 300 Equipment", reopened.AppendedPackages[1].Title);
        Assert.Equal(area300Bytes, reopened.AppendedPackages[1].PayloadBytes);
    }

    private static RawSceneData CreateSampleRawScene(string title)
    {
        double mpu = CoordinateConverter.GetMetersPerUnit(DrawingUnit.Millimeters);
        var raw = new RawSceneData
        {
            ModelTitle = title,
            SourceUnit = DrawingUnit.Millimeters,
            MetersPerUnit = mpu
        };

        raw.Components.Add(new ComponentRecord
        {
            CompId = 1,
            Tag = "P-1001",
            LineNumber = "100-P-001",
            Service = "Process",
            Spec = "CS150",
            Size = "200",
            Category = "Piping",
            PartType = "Pipe"
        });

        raw.Pipes.Add(new ParametricPipeRecord
        {
            CompId = 1,
            StartCad = new Vec3d(0, 0, 1000),
            EndCad = new Vec3d(5000, 0, 1000),
            OuterRadiusCad = 114.3,
            InsulationRadiusCad = 164.3
        });

        return raw;
    }

    private static byte[] CreateSampleP3dwChunk(string title)
    {
        RawSceneData raw = CreateSampleRawScene(title);
        CompiledScene compiled = SceneCompiler.Compile(raw, new ExportOptions { ModelTitle = title });
        List<byte[]> chunks = P3dwSerializer.WriteChunkedPayloads(compiled);
        return chunks[0];
    }
}
