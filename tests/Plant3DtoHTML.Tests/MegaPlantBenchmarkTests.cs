using Plant3DtoHTML.Core.Models;
using Plant3DtoHTML.Core.Packaging;
using Xunit;
using Xunit.Abstractions;

namespace Plant3DtoHTML.Tests;

public class MegaPlantBenchmarkTests
{
    private readonly ITestOutputHelper _output;

    public MegaPlantBenchmarkTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public void MegaPlant_50000Components_ExportsAllModes_FastAndCompact()
    {
        const int totalPipes = 20_000;
        const int totalInstancedFittings = 26_000;
        const int totalUniqueEquipmentAndSteel = 4_000;
        const int expectedTotal = totalPipes + totalInstancedFittings + totalUniqueEquipmentAndSteel; // 50,000

        var raw = GenerateSyntheticMegaPlant(totalPipes, totalInstancedFittings, totalUniqueEquipmentAndSteel);
        Assert.Equal(expectedTotal, raw.Components.Count);

        string samplesDir = @"d:\Plant3DtoHTML\samples";
        Directory.CreateDirectory(samplesDir);

        // 1. Export Single Offline HTML (50,000 components!)
        string singleHtmlPath = Path.Combine(samplesDir, "MegaPlant_50k_Single.html");
        var singleOpts = new ExportOptions
        {
            Mode = OutputMode.SingleHtml,
            Quality = QualityPreset.Balanced,
            IncludeInsulation = true,
            EnableInstancing = true,
            OutputPath = singleHtmlPath,
            ModelTitle = "Refinery Unit 100 — 50,000 Components Mega-Model"
        };

        ExportResult resSingle = HtmlPackager.Export(raw, singleOpts);
        _output.WriteLine($"[Single HTML 50k] Time: {resSingle.ElapsedMs} ms | Size: {resSingle.OutputBytes / (1024.0 * 1024.0):F2} MB | " +
                          $"Tris: {resSingle.TotalTriangles:N0} | Protos: {resSingle.UniquePrototypes} | Batches: {resSingle.TotalBatches} | " +
                          $"Compression: {resSingle.CompressionRatio:F1}x");

        Assert.True(File.Exists(resSingle.MainOutputPath));
        Assert.Equal(expectedTotal, resSingle.TotalComponents);
        Assert.Equal(totalPipes, resSingle.ParametricPipes);
        Assert.True(resSingle.UniquePrototypes >= 20 && resSingle.UniquePrototypes <= 120);

        // 2. Export Chunked Offline Folder
        string chunkedFolderPath = Path.Combine(samplesDir, "MegaPlant_50k_Chunked_Viewer");
        var chunkedOpts = new ExportOptions
        {
            Mode = OutputMode.ChunkedFolder,
            Quality = QualityPreset.Balanced,
            IncludeInsulation = true,
            EnableInstancing = true,
            ChunkMaxBytes = 2 * 1024 * 1024,
            OutputPath = chunkedFolderPath,
            ModelTitle = "Refinery Unit 100 — Chunked Offline Project"
        };

        ExportResult resChunked = HtmlPackager.Export(raw, chunkedOpts);
        _output.WriteLine($"[Chunked Folder 50k] Time: {resChunked.ElapsedMs} ms | Total Size: {resChunked.OutputBytes / (1024.0 * 1024.0):F2} MB | Path: {resChunked.MainOutputPath}");
        Assert.True(File.Exists(resChunked.MainOutputPath));

        // 3. Export an Appendable Area Package (.p3dweb) representing an Advance Steel / Equipment Expansion Unit at adjacent UTM coordinates
        var expansionRaw = GenerateAdvanceSteelAndEquipmentExpansionUnit();
        string areaPkgPath = Path.Combine(samplesDir, "Unit200_AdvanceSteel_Expansion.p3dweb");
        var areaOpts = new ExportOptions
        {
            Mode = OutputMode.AreaPackage,
            Quality = QualityPreset.Balanced,
            EnableInstancing = true,
            OutputPath = areaPkgPath,
            ModelTitle = "Unit 200 — Advance Steel & Equipment Expansion (XREF)"
        };

        ExportResult resArea = HtmlPackager.Export(expansionRaw, areaOpts);
        _output.WriteLine($"[Area Package .p3dweb] Time: {resArea.ElapsedMs} ms | Size: {resArea.OutputBytes / 1024.0:F1} KB | Path: {resArea.MainOutputPath}");
        Assert.True(File.Exists(resArea.MainOutputPath));
    }

    private static RawSceneData GenerateSyntheticMegaPlant(int pipeCount, int fittingCount, int uniqueCount)
    {
        // Use realistic UTM Plant coordinates in millimeters (E = 450,000,000 mm, N = 2,150,000,000 mm, EL = 100,000 mm)
        const double baseE = 450_000_000.0;
        const double baseN = 2_150_000_000.0;
        const double baseEL = 100_000.0;

        var raw = new RawSceneData
        {
            ModelTitle = "Refinery Unit 100 — 50,000 Components",
            SourceUnit = DrawingUnit.Millimeters,
            MetersPerUnit = 0.001
        };

        string[] specs = { "CS150", "CS300", "SS150", "SS300", "A106-B", "LTCS150" };
        string[] services = { "Process Gas", "Cooling Water", "High Pressure Steam", "Crude Oil", "Flare Header", "Fuel Gas" };
        string[] sizes = { "50", "80", "100", "150", "200", "250", "300", "400" };
        double[] radii = { 30.1, 44.4, 57.1, 84.1, 109.5, 136.5, 161.9, 203.2 };
        string[] xrefs = { "P3D-PIPING-AREA100.dwg", "P3D-PIPING-AREA101.dwg", "P3D-EQUIP-MAIN.dwg", "ADVSTEEL-RACK-01.dwg", "REVIT-CIVIL-FDN.dwg" };
        uint[] palette = { 0x3B82F6, 0x10B981, 0xF59E0B, 0xEF4444, 0x8B5CF6, 0x06B6D4, 0xEC4899, 0x94A3B8 };

        int nextCompId = 1;

        // 1. 20,000 Straight Pipes arranged in multi-tier pipe racks across a 240m x 160m refinery unit
        for (int i = 0; i < pipeCount; i++)
        {
            int cid = nextCompId++;
            int lineNum = (i % 160) + 1001;
            int sizeIdx = i % sizes.Length;
            int specIdx = i % specs.Length;
            int srvIdx = i % services.Length;
            string lineTag = $"{sizes[sizeIdx]}\"-{services[srvIdx].Substring(0, 2).ToUpper()}-{lineNum}-{specs[specIdx]}";

            int bay = i / 200; // 0..99 along Easting
            int tier = (i / 40) % 5; // 5 elevation tiers
            int lane = i % 40; // 40 parallel pipe lanes

            double x0 = baseE + bay * 2400.0;
            double x1 = x0 + 2350.0;
            double y = baseN + lane * 1800.0;
            double z = baseEL + 4500.0 + tier * 1600.0;
            double outerR = radii[sizeIdx];
            double insulR = (srvIdx == 2 || srvIdx == 3) ? outerR + 50.0 : 0.0;

            var comp = new ComponentRecord
            {
                CompId = cid,
                SourceModel = xrefs[i % 2],
                Category = "Piping",
                LineNumber = lineTag,
                Size = sizes[sizeIdx],
                Spec = specs[specIdx],
                Service = services[srvIdx],
                PartType = "Pipe",
                Tag = $"PIPE-{cid:D5}",
                Layer = $"P-{lineTag}",
                ColorRgb = palette[srvIdx % palette.Length]
            };
            comp.Properties["Material"] = specIdx < 2 ? "ASTM A106 Gr.B" : "ASTM A312 TP316L";
            comp.Properties["Schedule"] = "STD / 40";
            comp.Properties["DesignPressure"] = "19.6 bar";
            comp.Properties["DesignTemp"] = srvIdx == 2 ? "320 C" : "85 C";
            comp.Properties["TestPack"] = $"TP-{100 + (bay / 10)}";
            comp.Properties["IsoSheet"] = $"ISO-{lineNum}-{(bay % 4) + 1:D2}";
            if (insulR > outerR) comp.Properties["InsulationType"] = "Mineral Wool 50mm";

            raw.Components.Add(comp);
            raw.Pipes.Add(new ParametricPipeRecord
            {
                CompId = cid,
                StartCad = new Vec3d(x0, y, z),
                EndCad = new Vec3d(x1, y, z),
                OuterRadiusCad = outerR,
                InsulationRadiusCad = insulR
            });
        }

        // 2. 26,000 Instanced Fittings (Elbows, Flanges, Gate Valves, Control Valves, Tees, Pipe Supports) across 32 unique prototypes
        string[] fittingTypes = { "Elbow 90 LR", "Weld Neck Flange", "Gate Valve", "Control Valve", "Equal Tee", "Pipe Shoe Support" };
        var prototypes = new RawMesh[32];
        for (int p = 0; p < prototypes.Length; p++)
        {
            float scale = 180f + (p % 8) * 55f;
            prototypes[p] = CoordinateAndSerializationTests.CreateBoxMesh(scale, scale * 0.85f, scale * 1.15f);
        }

        for (int i = 0; i < fittingCount; i++)
        {
            int cid = nextCompId++;
            int protoIdx = i % prototypes.Length;
            int sizeIdx = protoIdx % sizes.Length;
            int specIdx = i % specs.Length;
            int srvIdx = i % services.Length;
            int lineNum = (i % 160) + 1001;
            string fType = fittingTypes[i % fittingTypes.Length];
            bool isSupport = fType == "Pipe Shoe Support";
            string lineTag = $"{sizes[sizeIdx]}\"-{services[srvIdx].Substring(0, 2).ToUpper()}-{lineNum}-{specs[specIdx]}";

            int bay = i / 260;
            int tier = (i / 52) % 5;
            int lane = i % 52;

            double tx = baseE + bay * 2400.0;
            double ty = baseN + lane * 1400.0;
            double tz = baseEL + 4500.0 + tier * 1600.0;

            var comp = new ComponentRecord
            {
                CompId = cid,
                SourceModel = isSupport ? xrefs[3] : xrefs[i % 2],
                Category = isSupport ? "Support" : "Piping",
                LineNumber = lineTag,
                Size = sizes[sizeIdx],
                Spec = specs[specIdx],
                Service = services[srvIdx],
                PartType = fType,
                Tag = $"{fType.Substring(0, 3).ToUpper()}-{cid:D5}",
                Layer = isSupport ? "S-PIPE-SUPP" : $"P-{lineTag}",
                ColorRgb = isSupport ? 0xF97316u : palette[(srvIdx + 2) % palette.Length]
            };
            comp.Properties["ShortDescription"] = $"{fType}, Class 150, ASME B16.5";
            comp.Properties["Manufacturer"] = "Velan / Bonney Forge";
            comp.Properties["Weight"] = $"{(12.5 + sizeIdx * 8.4):F1} kg";

            raw.Components.Add(comp);
            raw.PartGeometries.Add(new CandidatePartGeometry
            {
                CompId = cid,
                ExplicitPrototypeKey = $"PROTO:{protoIdx}",
                MeshCad = prototypes[protoIdx],
                TransformCadRowMajor4x4 = new double[]
                {
                    1, 0, 0, tx,
                    0, 1, 0, ty,
                    0, 0, 1, tz,
                    0, 0, 0, 1
                }
            });
        }

        // 3. 4,000 Unique Equipment Vessels, Pumps, Heat Exchangers, Structural Columns/Beams & Civil Foundations (Batched Stream)
        string[] uniqueTypes = { "Vertical Vessel", "Centrifugal Pump", "Shell & Tube Exchanger", "Advance Steel W-Column", "Advance Steel Portal Beam", "Concrete Pedestal" };
        for (int i = 0; i < uniqueCount; i++)
        {
            int cid = nextCompId++;
            int uTypeIdx = i % uniqueTypes.Length;
            string uType = uniqueTypes[uTypeIdx];
            string cat = uTypeIdx < 3 ? "Equipment" : "Structure";
            string src = uTypeIdx < 3 ? xrefs[2] : (uTypeIdx < 5 ? xrefs[3] : xrefs[4]);

            int gx = i / 50; // 0..79
            int gy = i % 50; // 0..49
            double cx = baseE + gx * 3000.0;
            double cy = baseN + gy * 1500.0;
            double cz = baseEL + (uTypeIdx == 5 ? 750.0 : 4000.0);

            float sx = uTypeIdx < 3 ? 1400f : (uTypeIdx == 3 ? 350f : 2400f);
            float sy = uTypeIdx < 3 ? 1400f : 350f;
            float sz = uTypeIdx == 0 ? 5500f : (uTypeIdx == 3 ? 8000f : 900f);

            var localBox = CoordinateAndSerializationTests.CreateBoxMesh(sx, sy, sz);
            // Offset directly into CAD world coordinates so it goes through SpatialMeshBatcher
            for (int v = 0; v < localBox.Positions.Length; v += 3)
            {
                localBox.Positions[v] += (float)cx;
                localBox.Positions[v + 1] += (float)cy;
                localBox.Positions[v + 2] += (float)cz;
            }

            var comp = new ComponentRecord
            {
                CompId = cid,
                SourceModel = src,
                Category = cat,
                LineNumber = cat == "Equipment" ? $"EQ-AREA-{100 + (gx / 20)}" : "STEEL-RACK-100",
                Size = $"{sx:F0}x{sy:F0}x{sz:F0}",
                Spec = cat == "Equipment" ? "ASME-VIII" : "AISC-A992",
                Service = cat == "Equipment" ? "Process Equipment" : "Primary Structure",
                PartType = uType,
                Tag = cat == "Equipment" ? $"V-{1000 + i}" : $"STL-{cid}",
                Layer = cat == "Equipment" ? "E-EQUIP-3D" : "S-STEEL-3D",
                ColorRgb = cat == "Equipment" ? 0x38BDF8u : 0x64748Bu
            };
            comp.Properties["DesignCode"] = cat == "Equipment" ? "ASME Sec. VIII Div.1" : "AISC 360-22";
            comp.Properties["SourceApplication"] = uTypeIdx >= 3 && uTypeIdx <= 4 ? "Autodesk Advance Steel (ProxyEntity)" : "AutoCAD Plant 3D 2027";

            raw.Components.Add(comp);
            raw.PartGeometries.Add(new CandidatePartGeometry
            {
                CompId = cid,
                MeshCad = localBox,
                TransformCadRowMajor4x4 = null // Unique world-space mesh -> SpatialMeshBatcher
            });
        }

        return raw;
    }

    private static RawSceneData GenerateAdvanceSteelAndEquipmentExpansionUnit()
    {
        // Adjacent UTM coordinates (E = 450,250,000 mm -> 250 meters East of Unit 100!)
        const double baseE = 450_250_000.0;
        const double baseN = 2_150_020_000.0;
        const double baseEL = 100_000.0;

        var raw = new RawSceneData
        {
            ModelTitle = "Unit 200 — Advance Steel & Equipment Expansion",
            SourceUnit = DrawingUnit.Millimeters,
            MetersPerUnit = 0.001
        };

        int nextId = 1;
        for (int i = 0; i < 400; i++)
        {
            int cid = nextId++;
            double x0 = baseE + (i / 20) * 3000.0;
            double y0 = baseN + (i % 20) * 2000.0;
            double z0 = baseEL + 6000.0;

            raw.Components.Add(new ComponentRecord
            {
                CompId = cid,
                SourceModel = "UNIT200-PIPING.dwg",
                Category = "Piping",
                LineNumber = $"10\"-CW-{2001 + (i % 15)}-CS150",
                Size = "250",
                Spec = "CS150",
                Service = "Cooling Water",
                PartType = "Pipe",
                Tag = $"U200-P-{cid}",
                Layer = "P-UNIT200",
                ColorRgb = 0x22C55E
            });
            raw.Pipes.Add(new ParametricPipeRecord
            {
                CompId = cid,
                StartCad = new Vec3d(x0, y0, z0),
                EndCad = new Vec3d(x0 + 2900.0, y0, z0),
                OuterRadiusCad = 136.5,
                InsulationRadiusCad = 0
            });
        }

        return raw;
    }
}
