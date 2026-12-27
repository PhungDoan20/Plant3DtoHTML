using Plant3DtoHTML.Core.Geometry;
using Plant3DtoHTML.Core.Models;
using Plant3DtoHTML.Core.Packaging;
using Plant3DtoHTML.Core.Serialization;
using Xunit;

namespace Plant3DtoHTML.Tests;

public class GeometryAndInsulationUpgradeTests
{
    [Fact]
    public void PolygonTriangulator_ConcaveNotchedGratingDeck_WithMultipleHolesAndArcs_ExtrudesWatertightSlab()
    {
        // Concave L-shaped floor grating deck: 4000x3000 mm with a 2000x1500 mm cutout corner (true area = 9,000,000 mm^2)
        var outerCw = new List<Vec2d>
        {
            new(0, 0),
            new(0, 3000),
            new(2000, 3000),
            new(2000, 1500), // concave reflex notch!
            new(4000, 1500),
            new(4000, 0)
        };

        // Hole 1: 400x400 mm square pipe penetration inside lower-left quadrant (area = 160,000 mm^2)
        var rectHole = new List<Vec2d>
        {
            new(400, 400),
            new(800, 400),
            new(800, 800),
            new(400, 800)
        };

        // Hole 2: Circular vessel penetration (radius = 250 mm) built from 2 semicircle bulge arcs (bulge = 1.0)
        var circleHole = new List<Vec2d>();
        var c0 = new Vec2d(3000, 500);
        var c1 = new Vec2d(3000, 1000); // diameter = 500 -> radius = 250
        circleHole.Add(c0);
        PolygonTriangulator.AppendBulgeArcInteriorPoints(c0, c1, 1.0, circleHole, maxSegments: 16);
        circleHole.Add(c1);
        PolygonTriangulator.AppendBulgeArcInteriorPoints(c1, c0, 1.0, circleHole, maxSegments: 16);

        // Organize nested loops (handles mixed CW/CCW input winding automatically)
        var shells = PolygonTriangulator.OrganizeNestedLoops(new IReadOnlyList<Vec2d>[] { rectHole, outerCw, circleHole });
        Assert.Single(shells);
        Assert.Equal(2, shells[0].Holes.Count);

        double expected2dArea =
            Math.Abs(PolygonTriangulator.SignedArea(shells[0].Outer)) -
            Math.Abs(PolygonTriangulator.SignedArea(shells[0].Holes[0])) -
            Math.Abs(PolygonTriangulator.SignedArea(shells[0].Holes[1]));
        Assert.InRange(expected2dArea, 8_630_000, 8_660_000); // 9,000,000 - 160,000 - pi*250^2 (~196,350)

        var pos = new List<double>();
        var idx = new List<int>();
        const double zLow = 4962.0; // BOS
        const double zHigh = 5000.0; // TOS (38mm bar grating)
        bool ok = PolygonTriangulator.BuildExtrudedSlabMesh(shells[0].Outer, shells[0].Holes, zLow, zHigh, pos, idx);
        Assert.True(ok);
        Assert.True(idx.Count >= 30);

        double topArea = 0, botArea = 0, sideArea = 0;
        double minZ = double.MaxValue, maxZ = double.MinValue;

        for (int i = 0; i + 2 < idx.Count; i += 3)
        {
            int p0 = idx[i] * 3, p1 = idx[i + 1] * 3, p2 = idx[i + 2] * 3;
            double x0 = pos[p0], y0 = pos[p0 + 1], zz0 = pos[p0 + 2];
            double x1 = pos[p1], y1 = pos[p1 + 1], zz1 = pos[p1 + 2];
            double x2 = pos[p2], y2 = pos[p2 + 1], zz2 = pos[p2 + 2];

            minZ = Math.Min(minZ, Math.Min(zz0, Math.Min(zz1, zz2)));
            maxZ = Math.Max(maxZ, Math.Max(zz0, Math.Max(zz1, zz2)));

            double ux = x1 - x0, uy = y1 - y0, uz = zz1 - zz0;
            double vx = x2 - x0, vy = y2 - y0, vz = zz2 - zz0;
            double nx = uy * vz - uz * vy;
            double ny = uz * vx - ux * vz;
            double nz = ux * vy - uy * vx;
            double area = 0.5 * Math.Sqrt(nx * nx + ny * ny + nz * nz);
            Assert.True(area > 1e-6, "Degenerate zero-area grating triangle emitted.");

            if (Math.Abs(zz0 - zHigh) < 1e-4 && Math.Abs(zz1 - zHigh) < 1e-4 && Math.Abs(zz2 - zHigh) < 1e-4)
            {
                Assert.True(nz > 0, "Top grating face normal must point +Z upward.");
                topArea += area;
            }
            else if (Math.Abs(zz0 - zLow) < 1e-4 && Math.Abs(zz1 - zLow) < 1e-4 && Math.Abs(zz2 - zLow) < 1e-4)
            {
                Assert.True(nz < 0, "Bottom grating face normal must point -Z downward.");
                botArea += area;
            }
            else
            {
                Assert.True(Math.Abs(nz) < 1e-3 * area, "Side wall normal should be horizontal.");
                sideArea += area;
            }
        }

        Assert.Equal(zLow, minZ, 4);
        Assert.Equal(zHigh, maxZ, 4);
        Assert.InRange(topArea / expected2dArea, 0.999, 1.001);
        Assert.InRange(botArea / expected2dArea, 0.999, 1.001);
        Assert.True(sideArea > 500_000, "Expected outer + hole vertical side walls.");
    }

    [Fact]
    public void PolygonTriangulator_OrganizeNestedLoops_HandlesIslandInsideHole()
    {
        var outer = new List<Vec2d> { new(0, 0), new(1000, 0), new(1000, 1000), new(0, 1000) };
        var hole = new List<Vec2d> { new(200, 200), new(800, 200), new(800, 800), new(200, 800) };
        var island = new List<Vec2d> { new(400, 400), new(600, 400), new(600, 600), new(400, 600) };

        var shells = PolygonTriangulator.OrganizeNestedLoops(new IReadOnlyList<Vec2d>[] { island, outer, hole });
        Assert.Equal(2, shells.Count);
        Assert.Single(shells[0].Holes);
        Assert.Empty(shells[1].Holes);
    }

    [Fact]
    public void MeshWindingFixer_RepairsDownward3dFace_AndInvertedClosedOrOpenRoadSubDMesh()
    {
        // 1. Downward-facing clockwise 3DFACE at Z = 100mm (like 20/23 ground sheets in Grade.dwg)
        var fPos = new List<double>();
        var fIdx = new List<int>();
        bool added = MeshWindingFixer.AppendDoubleSidedZeroThicknessFace(
            fPos, fIdx,
            0, 0, 100,
            0, 5000, 100,
            5000, 5000, 100,
            hasQuadVertex: true,
            5000, 0, 100,
            flipWinding: false,
            backOffsetCad: 0.2);

        Assert.True(added);
        Assert.Equal(8, fPos.Count / 3); // 4 front + 4 separate back vertices (no normal cancellation!)
        Assert.Equal(12, fIdx.Count);    // 2 front tris + 2 back tris

        // Front vertices sit at exact top-of-grade Z = 100; back vertices sit at Z = 99.8 (0.2mm below)
        for (int v = 0; v < 4; v++) Assert.Equal(100.0, fPos[v * 3 + 2], 4);
        for (int v = 4; v < 8; v++) Assert.Equal(99.8, fPos[v * 3 + 2], 4);

        // Verify WebGL normals via MeshNormalBuilder: front = +Y (up), back = -Y (down), zero cancellation!
        float[] glPos = new float[fPos.Count];
        for (int v = 0; v < 8; v++)
        {
            var gl = CoordinateConverter.CadLocalToWebGlMeters(fPos[v * 3], fPos[v * 3 + 1], fPos[v * 3 + 2], 0.001);
            glPos[v * 3] = gl.X; glPos[v * 3 + 1] = gl.Y; glPos[v * 3 + 2] = gl.Z;
        }
        sbyte[] oct = MeshNormalBuilder.ComputeOctNormalsGl(glPos, fIdx.ToArray(), null, 0.001, false);
        for (int v = 0; v < 4; v++)
        {
            var n = CoordinateConverter.OctDecodeNormal(oct[v * 2], oct[v * 2 + 1]);
            Assert.True(n.Y > 0.99f, $"Front face vertex {v} should have upward +Y normal, got {n}");
        }
        for (int v = 4; v < 8; v++)
        {
            var n = CoordinateConverter.OctDecodeNormal(oct[v * 2], oct[v * 2 + 1]);
            Assert.True(n.Y < -0.99f, $"Back face vertex {v} should have downward -Y normal, got {n}");
        }

        // 2. Inverted (inside-out) closed SubDMesh road slab -> flipped outward, same vertex/triangle count
        RawMesh box = CoordinateAndSerializationTests.CreateBoxMesh(4000f, 8000f, 200f);
        var invPos = new List<double>(box.Positions.Select(p => (double)p));
        var invIdx = new List<int>(box.Indices);
        // Flip every triangle inside-out
        for (int i = 0; i + 2 < invIdx.Count; i += 3)
            (invIdx[i + 1], invIdx[i + 2]) = (invIdx[i + 2], invIdx[i + 1]);

        int origVertCount = invPos.Count / 3;
        int origIdxCount = invIdx.Count;
        MeshWindingFixer.FixSubMeshWindingOrMakeDoubleSided(invPos, invIdx, 0, backOffsetCad: 0.2);

        Assert.Equal(origVertCount, invPos.Count / 3); // closed solid flipped in place, no duplication
        Assert.Equal(origIdxCount, invIdx.Count);
        Assert.True(ComputeSignedVolume6(invPos, invIdx) > 0, "Inside-out closed road slab must be flipped to positive outward volume.");

        // 3. Open horizontal downward SubDMesh road sheet -> oriented upward + double-sided
        var openPos = new List<double>
        {
            0, 0, 50,
            0, 6000, 50,
            6000, 6000, 50,
            6000, 0, 50
        };
        var openIdx = new List<int> { 0, 1, 2, 0, 2, 3 }; // CW => downward -Z normal
        MeshWindingFixer.FixSubMeshWindingOrMakeDoubleSided(openPos, openIdx, 0, backOffsetCad: 0.2);
        Assert.Equal(8, openPos.Count / 3);
        Assert.Equal(12, openIdx.Count);
        // Primary triangle (indices 0..2) must now face upward +Z
        double primaryNz = ComputeTriNormalZ(openPos, openIdx[0], openIdx[1], openIdx[2]);
        Assert.True(primaryNz > 0, "Open downward road sheet primary face must be flipped upward +Z.");

        // 4. Zero-thickness coplanar insulation duplicate detection (prevents Z-fighting when InsDia == BareOD)
        RawMesh bareElbow = CoordinateAndSerializationTests.CreateBoxMesh(323.85f, 619.125f, 619.125f);
        RawMesh zeroThickInsul = CoordinateAndSerializationTests.CreateBoxMesh(323.85f, 619.125f, 619.125f);
        RawMesh realThickInsul = CoordinateAndSerializationTests.CreateBoxMesh(425.45f, 669.925f, 669.925f);
        RawMesh flangedBareElbow = CoordinateAndSerializationTests.CreateBoxMesh(482.6f, 619.125f, 619.125f);
        Assert.True(MeshWindingFixer.IsCoplanarZeroThicknessDuplicate(bareElbow, zeroThickInsul, toleranceCad: 0.5));
        Assert.False(MeshWindingFixer.IsCoplanarZeroThicknessDuplicate(bareElbow, realThickInsul, toleranceCad: 0.5));
        Assert.False(MeshWindingFixer.IsCoplanarZeroThicknessDuplicate(flangedBareElbow, realThickInsul, toleranceCad: 0.5));
    }

    [Fact]
    public void MeshDecimator_ProtectsSlenderLadderAndCurvedHandrail_FromVoxelShredding()
    {
        // Build a realistic 6m Plant 3D steel ladder: 2 vertical Ø42.2mm rails + 20 Ø26.7mm rungs (~4,600 tris)
        RawMesh ladder = BuildSyntheticLadderMesh(heightMm: 6000f, widthMm: 460f, rungCount: 20, radialSegs: 12);
        Assert.True(ladder.TriangleCount > 3_500, $"Expected > 3500 ladder tris, got {ladder.TriangleCount}");

        double origArea = ComputeTotalMeshArea(ladder);
        RawMesh afterProtoBudget = MeshDecimator.DecimateIfNeeded(ladder, maxTriangles: 2_500);
        double afterArea = ComputeTotalMeshArea(afterProtoBudget);

        // Slender ladder MUST NOT be shredded (must retain >= 90% surface area & full 6m height)
        Assert.True(afterArea / origArea >= 0.90,
            $"Ladder was shredded! Surface area dropped from {origArea:F0} to {afterArea:F0} ({100 * afterArea / origArea:F1}%)");
        Assert.True(afterProtoBudget.TriangleCount >= ladder.TriangleCount * 0.80,
            $"Ladder lost too many triangles: {ladder.TriangleCount} -> {afterProtoBudget.TriangleCount}");

        // Build an 8m curved circular handrail around a vessel platform (Ø42.2mm rails + 16 posts)
        RawMesh handrail = BuildSyntheticCurvedHandrailMesh(radiusMm: 4000f, railHeightMm: 1100f, postCount: 16);
        Assert.True(handrail.TriangleCount > 3_000);

        double hrOrigArea = ComputeTotalMeshArea(handrail);
        RawMesh hrResult = MeshDecimator.DecimateIfNeeded(handrail, maxTriangles: 2_500);
        double hrAfterArea = ComputeTotalMeshArea(hrResult);

        Assert.True(hrAfterArea / hrOrigArea >= 0.90,
            $"Curved handrail was shredded! Surface area dropped to {100 * hrAfterArea / hrOrigArea:F1}%");
    }

    [Fact]
    public void SceneCompiler_FoldsSmallLowInstancePrototypes_AndCompilesCurvedFittingInsulation()
    {
        var raw = new RawSceneData
        {
            ModelTitle = "Batch Fold & Fitting Insulation Test",
            SourceUnit = DrawingUnit.Millimeters,
            MetersPerUnit = 0.001
        };

        int nextCid = 1;

        // A. 3 identical small pipe brackets (n = 3 <= 4, 12 tris each) -> MUST fold into SpatialMeshBatcher (0 prototypes!)
        RawMesh bracketMesh = CoordinateAndSerializationTests.CreateBoxMesh(120f, 80f, 60f);
        for (int i = 0; i < 3; i++)
        {
            int cid = nextCid++;
            raw.Components.Add(new ComponentRecord { CompId = cid, Category = "Support", PartType = "Bracket" });
            raw.PartGeometries.Add(new CandidatePartGeometry
            {
                CompId = cid,
                ExplicitPrototypeKey = "SYM:SMALL_BRACKET",
                MeshCad = bracketMesh,
                TransformCadRowMajor4x4 = TranslationMatrix(i * 1000.0, 0, 3000.0)
            });
        }

        // B. 6 identical insulated 90-deg Elbows (n = 6 > 4) -> 1 bare proto + 6 bare instances AND 1 insul proto + 6 insul instances
        RawMesh elbowBare = CoordinateAndSerializationTests.CreateBoxMesh(250f, 250f, 250f);
        RawMesh elbowInsul = CoordinateAndSerializationTests.CreateBoxMesh(350f, 350f, 350f);
        var elbowCompIds = new List<int>();
        for (int i = 0; i < 6; i++)
        {
            int cid = nextCid++;
            elbowCompIds.Add(cid);
            raw.Components.Add(new ComponentRecord { CompId = cid, Category = "Piping", PartType = "Elbow 90 LR" });
            var mat = TranslationMatrix(5000.0 + i * 1500.0, 2000.0, 3500.0);
            raw.PartGeometries.Add(new CandidatePartGeometry
            {
                CompId = cid,
                MeshCad = elbowBare,
                TransformCadRowMajor4x4 = mat
            });
            raw.InsulationPartGeometries.Add(new CandidatePartGeometry
            {
                CompId = cid,
                MeshCad = elbowInsul,
                TransformCadRowMajor4x4 = mat
            });
        }

        // C. 2 identical insulated Reducers (n = 2 <= 4) -> folded into bare batch + insulation batch!
        RawMesh redBare = CoordinateAndSerializationTests.CreateBoxMesh(220f, 180f, 300f);
        RawMesh redInsul = CoordinateAndSerializationTests.CreateBoxMesh(320f, 280f, 320f);
        for (int i = 0; i < 2; i++)
        {
            int cid = nextCid++;
            raw.Components.Add(new ComponentRecord { CompId = cid, Category = "Piping", PartType = "Concentric Reducer" });
            var mat = TranslationMatrix(20000.0 + i * 2000.0, 4000.0, 3500.0);
            raw.PartGeometries.Add(new CandidatePartGeometry { CompId = cid, MeshCad = redBare, TransformCadRowMajor4x4 = mat });
            raw.InsulationPartGeometries.Add(new CandidatePartGeometry { CompId = cid, MeshCad = redInsul, TransformCadRowMajor4x4 = mat });
        }

        var options = new ExportOptions { IncludeInsulation = true, EnableInstancing = true };
        CompiledScene compiled = SceneCompiler.Compile(raw, options);

        // Only the 6 elbows should be instanced (3 brackets + 2 reducers folded into batches!)
        Assert.Single(compiled.Prototypes);
        Assert.Equal(6, compiled.Instances.Count);
        Assert.Single(compiled.Batches);

        // Insulation stream: 1 elbow insul prototype (6 instances) + 1 insul batch (2 reducers)
        Assert.Single(compiled.InsulationPrototypes);
        Assert.Equal(6, compiled.InsulationInstances.Count);
        Assert.Single(compiled.InsulationBatches);

        // Every elbow insulation instance shares exact CompId with its bare elbow component
        Assert.Equal(elbowCompIds, compiled.InsulationInstances.Select(x => x.CompId).ToList());

        // When IncludeInsulation = false, insulation streams must be empty
        CompiledScene noInsul = SceneCompiler.Compile(raw, new ExportOptions { IncludeInsulation = false, EnableInstancing = true });
        Assert.Empty(noInsul.InsulationPrototypes);
        Assert.Empty(noInsul.InsulationInstances);
        Assert.Empty(noInsul.InsulationBatches);
    }

    [Fact]
    public void P3dwSerializer_RoundTripsFittingInsulation_FullAndChunked_BackwardCompatibleWithV1()
    {
        var raw = new RawSceneData
        {
            ModelTitle = "P3DW Insulation Compat Test",
            SourceUnit = DrawingUnit.Millimeters,
            MetersPerUnit = 0.001
        };

        RawMesh elbowBare = CoordinateAndSerializationTests.CreateBoxMesh(200f, 200f, 200f);
        RawMesh elbowInsul = CoordinateAndSerializationTests.CreateBoxMesh(300f, 300f, 300f);
        RawMesh teeBare = CoordinateAndSerializationTests.CreateBoxMesh(260f, 260f, 180f);
        RawMesh teeInsul = CoordinateAndSerializationTests.CreateBoxMesh(360f, 360f, 280f);

        for (int i = 0; i < 6; i++)
        {
            int cid = i + 1;
            raw.Components.Add(new ComponentRecord { CompId = cid, Category = "Piping", PartType = "Elbow" });
            var mat = TranslationMatrix(i * 1000.0, 0, 2000.0);
            raw.PartGeometries.Add(new CandidatePartGeometry { CompId = cid, MeshCad = elbowBare, TransformCadRowMajor4x4 = mat });
            raw.InsulationPartGeometries.Add(new CandidatePartGeometry { CompId = cid, MeshCad = elbowInsul, TransformCadRowMajor4x4 = mat });
        }
        // Single unique Tee (batched)
        raw.Components.Add(new ComponentRecord { CompId = 7, Category = "Piping", PartType = "Tee" });
        raw.PartGeometries.Add(new CandidatePartGeometry { CompId = 7, MeshCad = teeBare, TransformCadRowMajor4x4 = TranslationMatrix(9000, 0, 2000) });
        raw.InsulationPartGeometries.Add(new CandidatePartGeometry { CompId = 7, MeshCad = teeInsul, TransformCadRowMajor4x4 = TranslationMatrix(9000, 0, 2000) });

        // 1. Bare-only scene -> flags == 0 (identical to legacy P3DW v1)
        CompiledScene bareScene = SceneCompiler.Compile(raw, new ExportOptions { IncludeInsulation = false });
        byte[] barePkg = P3dwSerializer.WriteFullPackage(bareScene);
        var bareInfo = P3dwSerializer.InspectChunkExtended(barePkg);
        Assert.Equal((byte)0, bareInfo.Flags);
        Assert.Equal(0, bareInfo.InsulProtoCount);
        Assert.Equal(0, bareInfo.InsulInstCount);
        Assert.Equal(0, bareInfo.InsulBatchCount);

        // 2. Insulated scene full package -> flags == 0x01, both legacy InspectChunk AND extended succeed
        CompiledScene insScene = SceneCompiler.Compile(raw, new ExportOptions { IncludeInsulation = true });
        byte[] fullPkg = P3dwSerializer.WriteFullPackage(insScene);

        var legacyInfo = P3dwSerializer.InspectChunk(fullPkg);
        Assert.Equal(7, legacyInfo.CompCount);
        Assert.Equal(1, legacyInfo.ProtoCount);
        Assert.Equal(6, legacyInfo.InstCount);
        Assert.Equal(1, legacyInfo.BatchCount);

        var extInfo = P3dwSerializer.InspectChunkExtended(fullPkg);
        Assert.Equal(P3dwSerializer.FlagHasInsulationMeshes, extInfo.Flags);
        Assert.Equal(1, extInfo.InsulProtoCount);
        Assert.Equal(6, extInfo.InsulInstCount);
        Assert.Equal(1, extInfo.InsulBatchCount);
        Assert.NotNull(extInfo.Header);
        Assert.Equal(1, extInfo.Header!.totalInsulPrototypes);
        Assert.Equal(6, extInfo.Header.totalInsulInstances);
        Assert.Equal(1, extInfo.Header.totalInsulBatches);

        // 3. Multi-chunk streaming (force chunking with tiny byte limit)
        var chunks = P3dwSerializer.WriteChunkedPayloads(insScene, targetUncompressedChunkBytes: 1);
        Assert.True(chunks.Count >= 4, $"Expected >= 4 chunks, got {chunks.Count}");

        int sumInsProtos = 0, sumInsInsts = 0, sumInsBatches = 0;
        foreach (byte[] ch in chunks)
        {
            var ci = P3dwSerializer.InspectChunkExtended(ch);
            sumInsProtos += ci.InsulProtoCount;
            sumInsInsts += ci.InsulInstCount;
            sumInsBatches += ci.InsulBatchCount;
        }
        Assert.Equal(1, sumInsProtos);
        Assert.Equal(6, sumInsInsts);
        Assert.Equal(1, sumInsBatches);
    }

    [Fact]
    public void HtmlPackager_EmbedsUpgradedInsulationModes_WebGl2Optimizations_AndSyncedPicking()
    {
        var raw = new RawSceneData
        {
            ModelTitle = "Upgrade Viewer Contract Test",
            SourceUnit = DrawingUnit.Millimeters,
            MetersPerUnit = 0.001
        };
        raw.Components.Add(new ComponentRecord { CompId = 1, Category = "Piping", PartType = "Pipe" });
        raw.Pipes.Add(new ParametricPipeRecord
        {
            CompId = 1,
            StartCad = new Vec3d(0, 0, 0),
            EndCad = new Vec3d(3000, 0, 0),
            OuterRadiusCad = 109.5,
            InsulationRadiusCad = 159.5
        });

        string tmpPath = Path.Combine(Path.GetTempPath(), $"p3d_upgrade_test_{Guid.NewGuid():N}.html");
        try
        {
            var res = HtmlPackager.Export(raw, new ExportOptions
            {
                Mode = OutputMode.SingleHtml,
                OutputPath = tmpPath,
                ModelTitle = "Upgrade Viewer Contract Test"
            });

            string html = File.ReadAllText(res.MainOutputPath);

            // 1. 3-mode insulation selector + opacity slider + 2-pass depth pre-pass + solid cladding + capped ends
            Assert.Contains("id=\"select-insulation-mode\"", html);
            Assert.Contains("value=\"off\"", html);
            Assert.Contains("value=\"translucent\"", html);
            Assert.Contains("value=\"solid\"", html);
            Assert.Contains("id=\"slider-insulation-opacity\"", html);
            Assert.Contains("insulationDepthMaterial", html);
            Assert.Contains("insulationSolidMaterial", html);
            Assert.Contains("uInsulationOpacity", html);
            Assert.Contains("stencil: true", html);
            Assert.Contains("new THREE.CylinderGeometry(1, 1, 1, segs, 1, false)", html);

            // 2. Auto (VSync) alongside 15/30/60 FPS lock + On-Demand Idle-Aware Rendering
            Assert.Contains("<option value=\"0\">FPS: Auto (VSync)</option>", html);
            Assert.Contains("requestRender()", html);
            Assert.Contains("scheduleSettleRender", html);

            // 3. Motion culling nearby-popping fix (worldRadius) & synced pickingMaterial.side
            Assert.Contains("ud.worldRadius", html);
            Assert.Contains("this.pickingMaterial", html);

            // 4. Destructive client-side 3000-tri decimation removed
            Assert.DoesNotContain("decimatePrototypeIfOversized(rawPositions, rawNormals, rawIndices, 3000)", html);

            // 5. Fitting insulation binary decoder hooks & regression guards
            Assert.Contains("FLAG_HAS_INSULATION_MESHES", html);
            Assert.Contains("newInsulPrototypes", html);
            Assert.Contains("_flushPendingInsulInstances", html);
            Assert.Contains("cofactor3", html);
            Assert.Contains("onInteractionEnd", html);
            Assert.Contains("_allBackToBackInWindow", html);
            Assert.Contains("_insulInstByCompId", html);
        }
        finally
        {
            if (File.Exists(tmpPath)) File.Delete(tmpPath);
        }
    }

    [Fact]
    public void HtmlPackager_EmbedsNavisworksRedlineMarkupSuite_SnapshotComposite_AndCameraAutoHide()
    {
        var raw = new RawSceneData
        {
            ModelTitle = "Navisworks Redline Suite Test",
            SourceUnit = DrawingUnit.Millimeters,
            MetersPerUnit = 0.001
        };
        raw.Components.Add(new ComponentRecord { CompId = 1, Category = "Piping", PartType = "Pipe" });
        raw.Pipes.Add(new ParametricPipeRecord
        {
            CompId = 1,
            StartCad = new Vec3d(0, 0, 0),
            EndCad = new Vec3d(3000, 0, 0),
            OuterRadiusCad = 109.5
        });

        string tmpPath = Path.Combine(Path.GetTempPath(), $"p3d_redline_test_{Guid.NewGuid():N}.html");
        try
        {
            var res = HtmlPackager.Export(raw, new ExportOptions
            {
                Mode = OutputMode.SingleHtml,
                OutputPath = tmpPath,
                ModelTitle = "Navisworks Redline Suite Test"
            });

            string html = File.ReadAllText(res.MainOutputPath);

            // 1. 2D Redline Canvas Overlay + Inline Text Editor + Active HUD Badge
            Assert.Contains("id=\"redline-canvas\"", html);
            Assert.Contains("id=\"redline-inline-editor-wrap\"", html);
            Assert.Contains("id=\"redline-inline-textarea\"", html);
            Assert.Contains("id=\"redline-active-badge\"", html);

            // 2. Full Navisworks Redline Toolset (Cloud, Arrow, Callout, Text, Freehand, Box, Ellipse, Erase)
            Assert.Contains("data-redline-tool=\"redline-cloud\"", html);
            Assert.Contains("data-redline-tool=\"redline-arrow\"", html);
            Assert.Contains("data-redline-tool=\"redline-callout\"", html);
            Assert.Contains("data-redline-tool=\"redline-text\"", html);
            Assert.Contains("data-redline-tool=\"redline-freehand\"", html);
            Assert.Contains("data-redline-tool=\"redline-box\"", html);
            Assert.Contains("data-redline-tool=\"redline-ellipse\"", html);
            Assert.Contains("data-redline-tool=\"redline-erase\"", html);

            // 3. Redline Style & Editing Controls (Color picker, 8 quick swatches, thickness, font size, undo, clear all)
            Assert.Contains("id=\"input-redline-color\"", html);
            Assert.Contains("data-redline-color=\"#ef4444\"", html);
            Assert.Contains("id=\"select-redline-thickness\"", html);
            Assert.Contains("id=\"select-redline-fontsize\"", html);
            Assert.Contains("id=\"btn-redline-undo\"", html);
            Assert.Contains("id=\"btn-redline-clear\"", html);

            // 4. Scalloped Revision Cloud, Directional Arrow, Leader Callout, Topbar Save & Camera Auto-Hide
            Assert.Contains("_drawRevisionCloud2D", html);
            Assert.Contains("_drawArrow2D", html);
            Assert.Contains("_drawTextBox2D", html);
            Assert.DoesNotContain("id=\"btn-snapshot\"", html);
            Assert.Contains("id=\"btn-save-topbar\"", html);
            Assert.Contains("onUserCameraManipulate", html);
            Assert.Contains("_onUserCameraMovedAwayFromRedline", html);
            Assert.Contains("_syncExistingRedlineOwnerForCurrentView", html);
            Assert.Contains("_settleCameraTransitionIfActive", html);
            Assert.Contains("_normalizeImportedRedlineList", html);
            Assert.Contains("_getShapeAnchorClientCoords", html);
            Assert.Contains("activateReviewPin", html);
            Assert.Contains("activateViewpoint", html);
            Assert.Contains("importReviewSessionData", html);
        }
        finally
        {
            if (File.Exists(tmpPath)) File.Delete(tmpPath);
        }
    }

    [Fact]
    public void HtmlPackager_EmbedsReviewMarkupPersistenceSuite_SingleAndChunked()
    {
        var raw = new RawSceneData
        {
            ModelTitle = "Review Persistence Contract Test",
            SourceUnit = DrawingUnit.Millimeters,
            MetersPerUnit = 0.001
        };
        raw.Components.Add(new ComponentRecord { CompId = 1, Category = "Piping", PartType = "Pipe", Tag = "P-101" });
        raw.Pipes.Add(new ParametricPipeRecord
        {
            CompId = 1,
            StartCad = new Vec3d(0, 0, 0),
            EndCad = new Vec3d(3000, 0, 0),
            OuterRadiusCad = 109.5
        });

        string tmpHtml = Path.Combine(Path.GetTempPath(), $"p3d_persist_single_{Guid.NewGuid():N}.html");
        string tmpChunkDir = Path.Combine(Path.GetTempPath(), $"p3d_persist_chunk_{Guid.NewGuid():N}");
        try
        {
            var resSingle = HtmlPackager.Export(raw, new ExportOptions
            {
                Mode = OutputMode.SingleHtml,
                OutputPath = tmpHtml,
                ModelTitle = "Review Persistence Contract Test"
            });
            string singleHtml = File.ReadAllText(resSingle.MainOutputPath);

            // Embedded JSON container, ExportId meta, AutoCAD CUI Classic default theme, Save & Save As buttons, and scoped persistence hooks
            Assert.Contains("data-theme=\"classic\"", singleHtml);
            Assert.Contains("name=\"p3d-export-id\"", singleHtml);
            Assert.DoesNotContain("__EXPORT_ID__", singleHtml);
            Assert.Contains("id=\"p3d-embedded-review-data\"", singleHtml);
            Assert.Contains("id=\"btn-sync-topbar\"", singleHtml);
            Assert.Contains("id=\"btn-save-topbar\"", singleHtml);
            Assert.DoesNotContain("id=\"online-collab-bar\"", singleHtml);
            Assert.DoesNotContain("id=\"collab-release-dialog\"", singleHtml);
            Assert.DoesNotContain("initOnlineCollaboration", singleHtml);
            Assert.DoesNotContain("id=\"btn-save-html-markups\"", singleHtml);
            Assert.DoesNotContain("id=\"btn-save-as-html-markups\"", singleHtml);
            Assert.DoesNotContain("id=\"btn-snapshot\"", singleHtml);
            Assert.DoesNotContain("id=\"review-save-status\"", singleHtml);
            Assert.Contains("id=\"p3d-boot-manifest\"", singleHtml);
            Assert.Contains("class=\"p3d-boot-chunk\"", singleHtml);
            Assert.Contains("serializeJsonForScriptTag", singleHtml);
            Assert.Contains("sanitizeHtmlDomTreeForCleanBoot", singleHtml);
            Assert.Contains("_persistReviewSession", singleHtml);
            Assert.Contains("restorePersistedReviewSession", singleHtml);
            Assert.Contains("_syncFromDiskFile", singleHtml);
            Assert.Contains("_restoreSyncViewStateIfPresent", singleHtml);
            Assert.Contains("_extractEmbeddedReviewFromHtmlTail", singleHtml);
            Assert.Contains("_pruneStaleReviewStorageKeys", singleHtml);
            Assert.Contains("_verifyTargetHandleMatchesExport", singleHtml);
            Assert.Contains("p3d_review_v3_", singleHtml);
            Assert.Contains("_buildCleanSaveableHtml", singleHtml);
            Assert.Contains("_saveHtmlWithMarkups", singleHtml);
            Assert.Contains("worldOriginCad", singleHtml);
            Assert.Contains("\"btn-tool-pins\"", singleHtml);
            Assert.Contains("_requiresExternalChunksOnSave", singleHtml);

            // Re-exporting the exact same scene to the same filename MUST emit a brand-new unique p3d-export-id
            var m1 = System.Text.RegularExpressions.Regex.Match(singleHtml, "name=\"p3d-export-id\"\\s+content=\"([^\"]+)\"");
            Assert.True(m1.Success && m1.Groups[1].Value.Length >= 16);

            var resSingleReexport = HtmlPackager.Export(raw, new ExportOptions
            {
                Mode = OutputMode.SingleHtml,
                OutputPath = tmpHtml,
                ModelTitle = "Review Persistence Contract Test"
            });
            string reexportHtml = File.ReadAllText(resSingleReexport.MainOutputPath);
            var m2 = System.Text.RegularExpressions.Regex.Match(reexportHtml, "name=\"p3d-export-id\"\\s+content=\"([^\"]+)\"");
            Assert.True(m2.Success && m2.Groups[1].Value.Length >= 16);
            Assert.NotEqual(m1.Groups[1].Value, m2.Groups[1].Value);

            var resChunked = HtmlPackager.Export(raw, new ExportOptions
            {
                Mode = OutputMode.ChunkedFolder,
                OutputPath = tmpChunkDir,
                ModelTitle = "Review Persistence Chunked Test"
            });
            string chunkedHtml = File.ReadAllText(resChunked.MainOutputPath);
            Assert.Contains("id=\"p3d-boot-manifest\"", chunkedHtml);
            Assert.Contains("name=\"p3d-export-id\"", chunkedHtml);
            Assert.Contains("id=\"p3d-embedded-review-data\"", chunkedHtml);
            Assert.Contains("id=\"btn-sync-topbar\"", chunkedHtml);
            Assert.Contains("id=\"btn-save-topbar\"", chunkedHtml);
            Assert.DoesNotContain("id=\"online-collab-bar\"", chunkedHtml);
            Assert.DoesNotContain("initOnlineCollaboration", chunkedHtml);
            Assert.DoesNotContain("id=\"btn-save-html-markups\"", chunkedHtml);
            Assert.DoesNotContain("id=\"btn-save-as-html-markups\"", chunkedHtml);
            Assert.Contains("__P3D_INLINE_SAVE_CHUNKS__", chunkedHtml);

            // Verify HTML meta exportId matches P3DW binary header exportId inside ChunkedFolder package
            var mChunk = System.Text.RegularExpressions.Regex.Match(chunkedHtml, "name=\"p3d-export-id\"\\s+content=\"([^\"]+)\"");
            Assert.True(mChunk.Success);
            string p3dwebPath = Directory.GetFiles(tmpChunkDir, "*.p3dweb").Single();
            var p3dwInfo = P3dwSerializer.InspectChunk(File.ReadAllBytes(p3dwebPath));
            Assert.NotNull(p3dwInfo.Header);
            Assert.Equal(mChunk.Groups[1].Value, p3dwInfo.Header!.exportId);
        }
        finally
        {
            if (File.Exists(tmpHtml)) File.Delete(tmpHtml);
            if (Directory.Exists(tmpChunkDir)) Directory.Delete(tmpChunkDir, recursive: true);
        }
    }

    [Fact]
    public void HtmlPackager_EmbedsNavisworksSectioningUpgrade_DesktopBridge_AndExportDialogContracts()
    {
        var raw = new RawSceneData
        {
            ModelTitle = "Navisworks Section & Desktop Contract Test",
            SourceUnit = DrawingUnit.Millimeters,
            MetersPerUnit = 0.001
        };
        raw.Components.Add(new ComponentRecord { CompId = 1, Category = "Piping", PartType = "Pipe", Tag = "P-301" });
        raw.Pipes.Add(new ParametricPipeRecord
        {
            CompId = 1,
            StartCad = new Vec3d(0, 0, 2000),
            EndCad = new Vec3d(4000, 0, 2000),
            OuterRadiusCad = 109.5,
            InsulationRadiusCad = 159.5
        });

        string tmpHtml = Path.Combine(Path.GetTempPath(), $"p3d_navis_sec_contract_{Guid.NewGuid():N}.html");
        string tmpP3dv = Path.Combine(Path.GetTempPath(), $"p3d_navis_sec_contract_{Guid.NewGuid():N}.p3dview");
        try
        {
            var resHtml = HtmlPackager.Export(raw, new ExportOptions
            {
                Mode = OutputMode.SingleHtml,
                OutputPath = tmpHtml,
                ModelTitle = raw.ModelTitle
            });
            string html = File.ReadAllText(resHtml.MainOutputPath);

            // 1. Cut Interior Shading shader uniform + minClipDist rim + sceneManager helpers
            Assert.Contains("uniform float uSectionCutTint;", html);
            Assert.Contains("minClipDist", html);
            Assert.Contains("setSectionCutTint", html);
            Assert.Contains("sectionPlanesLinked", html);
            Assert.Contains("translateSectionPlanes", html);
            Assert.Contains("rotateSectionPlanes", html);
            Assert.Contains("alignActivePlaneToLine", html);
            Assert.Contains("getActivePlaneOffsetRange", html);
            Assert.Contains("setActivePlaneOffset", html);

            // 2. Navisworks SectionGizmoController: Scale gizmo, planar drag squares, reference grid, 3D plane select, Drag HUD
            Assert.Contains("this.boxScaleGroup", html);
            Assert.Contains("this.boxMovePlaneHandles", html);
            Assert.Contains("\"scale-uniform\"", html);
            Assert.Contains("\"plane-select\"", html);
            Assert.Contains("onPlaneSelected", html);
            Assert.Contains("onDragHud", html);

            // 3. Section tab DOM controls & floating HUD
            Assert.Contains("id=\"section-gizmo-hud\"", html);
            Assert.Contains("id=\"cb-section-cut-tint\"", html);
            Assert.Contains("id=\"btn-sec-gizmo-scale\"", html);
            Assert.Contains("id=\"btn-sec-align-line\"", html);
            Assert.Contains("id=\"btn-sec-save-vp\"", html);
            Assert.Contains("id=\"num-box-sx\"", html);
            Assert.Contains("id=\"num-box-sy\"", html);
            Assert.Contains("id=\"num-box-sz\"", html);
            Assert.Contains("id=\"cb-sec-link-planes\"", html);
            Assert.Contains("id=\"slider-gizmo-opacity\"", html);
            Assert.Contains("id=\"val-gizmo-opacity\"", html);
            Assert.DoesNotContain("id=\"slider-plane-offset\"", html);
            Assert.DoesNotContain("id=\"sec-active-plane-title\"", html);

            // 4. Desktop Native Host Bridge (window.P3D_DESKTOP_BRIDGE)
            Assert.Contains("window.P3D_DESKTOP_BRIDGE", html);
            Assert.Contains("DesktopHostBridge", html);
            Assert.Contains("_saveViaDesktopBridge", html);
            Assert.Contains("_syncFromDesktopHost", html);
            Assert.Contains("https://p3d.local/model/chunk/", html);
            Assert.Contains("https://p3d.local/model/review.json", html);
            Assert.Contains("\"dirty-state\"", html);

            // 5. DesktopPackage (.p3dview) export with AES-256-GCM encryption
            var resP3dv = HtmlPackager.Export(raw, new ExportOptions
            {
                Mode = OutputMode.DesktopPackage,
                OutputPath = tmpP3dv,
                ModelTitle = raw.ModelTitle,
                EncryptionPassword = "ContractPassword#2026"
            });
            Assert.True(File.Exists(resP3dv.MainOutputPath));
            P3dViewManifest manifest = P3dViewContainer.ReadManifest(resP3dv.MainOutputPath);
            Assert.True(manifest.Encrypted);
            Assert.True(manifest.ChunkCount >= 1);
            P3dViewOpenResult opened = P3dViewContainer.OpenFull(resP3dv.MainOutputPath, "ContractPassword#2026");
            Assert.Equal(manifest.ExportId, opened.Manifest.ExportId);
            P3dViewContainer.ZeroKey(opened.DerivedKey);

            // 6. AutoCAD Plant 3D Plugin ExportDialog & PluginEntry .p3dview default contracts
            string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
            string exportDialogXaml = File.ReadAllText(Path.Combine(repoRoot, "src", "Plant3DtoHTML.Plugin", "UI", "ExportDialog.xaml"));
            string exportDialogCs = File.ReadAllText(Path.Combine(repoRoot, "src", "Plant3DtoHTML.Plugin", "UI", "ExportDialog.xaml.cs"));
            string pluginEntryCs = File.ReadAllText(Path.Combine(repoRoot, "src", "Plant3DtoHTML.Plugin", "PluginEntry.cs"));

            int desktopIdx = exportDialogXaml.IndexOf("Tag=\"DesktopPackage\"", StringComparison.Ordinal);
            int singleIdx = exportDialogXaml.IndexOf("Tag=\"SingleHtml\"", StringComparison.Ordinal);
            Assert.True(desktopIdx > 0 && singleIdx > desktopIdx, "DesktopPackage (.p3dview) must be the first packaging mode in ExportDialog.xaml");
            Assert.Contains("x:Name=\"PwdExportPassword\"", exportDialogXaml);
            Assert.Contains("LaunchDesktopViewer", exportDialogCs);
            Assert.Contains("Plant3DViewer.exe", exportDialogCs);
            Assert.Contains("OutputMode.DesktopPackage", pluginEntryCs);
            Assert.Contains("ExportDialog.LaunchDesktopViewer", pluginEntryCs);
        }
        finally
        {
            if (File.Exists(tmpHtml)) File.Delete(tmpHtml);
            if (File.Exists(tmpP3dv)) File.Delete(tmpP3dv);
        }
    }

    [Fact]
    public void HtmlPackager_EmbedsNavisworksRgbGizmoAlwaysInView_FollowView_PlaceGizmo_AndFitToViewContracts()
    {
        var raw = new RawSceneData
        {
            ModelTitle = "RGB Gizmo Always-In-View Contract Test",
            SourceUnit = DrawingUnit.Millimeters,
            MetersPerUnit = 0.001
        };
        raw.Components.Add(new ComponentRecord { CompId = 1, Category = "Piping", PartType = "Pipe", Tag = "P-401" });
        raw.Pipes.Add(new ParametricPipeRecord
        {
            CompId = 1,
            StartCad = new Vec3d(0, 0, 2000),
            EndCad = new Vec3d(4000, 0, 2000),
            OuterRadiusCad = 109.5
        });

        string tmpHtml = Path.Combine(Path.GetTempPath(), $"p3d_rgb_gizmo_contract_{Guid.NewGuid():N}.html");
        try
        {
            var res = HtmlPackager.Export(raw, new ExportOptions
            {
                Mode = OutputMode.SingleHtml,
                OutputPath = tmpHtml,
                ModelTitle = raw.ModelTitle
            });
            string html = File.ReadAllText(res.MainOutputPath);

            // 1. Navisworks RGB palette + Move (RGB triad) default gizmo
            Assert.Contains("COLOR_X = 0xe11d2a", html);
            Assert.Contains("COLOR_Y = 0x16c60c", html);
            Assert.Contains("COLOR_Z = 0x1d4ed8", html);
            Assert.Contains("this.gizmoMode = \"move\";", html);
            Assert.DoesNotContain("this.gizmoMode = \"faces\";", html);

            // 2. Auto-Follow View + Custom Pivot + tether engine
            Assert.Contains("this.followView = true;", html);
            Assert.Contains("this.customPivotGl = null;", html);
            Assert.Contains("this._tetherLine", html);
            Assert.Contains("_getLookFocusPoint()", html);
            Assert.Contains("_isPointInViewFrustum(", html);
            Assert.Contains("_computeDisplayAnchor()", html);
            Assert.Contains("setFollowView(", html);
            Assert.Contains("setCustomPivot(", html);
            Assert.Contains("clearCustomPivot()", html);
            Assert.Contains("startFaceLocals", html);

            // 3. Fit to View helper defined exactly once (duplicate-definition regression guard) + followView snapshot
            int fitDefs = System.Text.RegularExpressions.Regex.Matches(html, @"\bfitSectionToView\(focusPointGl, viewRadiusMeters\)\s*\{").Count;
            Assert.Equal(1, fitDefs);
            Assert.Contains("followView: this.sectionGizmo", html);
            Assert.Contains("snap.followView", html);

            // 4. Section tab DOM: Follow View checkbox, Move-first gizmo bar (Move active), Place Gizmo, Fit to View
            Assert.Contains("id=\"cb-sec-follow-view\" checked", html);
            Assert.Contains("id=\"btn-sec-place-gizmo\"", html);
            Assert.Contains("id=\"btn-sec-fit-view\"", html);
            Assert.Contains("\"section-place-gizmo\"", html);
            Assert.Matches("id=\"btn-sec-gizmo-move\" class=\"btn btn-sm active\"", html);
            Assert.DoesNotMatch("id=\"btn-sec-gizmo-faces\" class=\"[^\"]*\\bactive\\b", html);
            int iMove = html.IndexOf("id=\"btn-sec-gizmo-move\"", StringComparison.Ordinal);
            int iRotate = html.IndexOf("id=\"btn-sec-gizmo-rotate\"", StringComparison.Ordinal);
            int iScale = html.IndexOf("id=\"btn-sec-gizmo-scale\"", StringComparison.Ordinal);
            int iFaces = html.IndexOf("id=\"btn-sec-gizmo-faces\"", StringComparison.Ordinal);
            Assert.True(iMove > 0 && iMove < iRotate && iRotate < iScale && iScale < iFaces, "Gizmo bar order must be Move | Rotate | Scale | Faces (6)");
            int iPlace = html.IndexOf("id=\"btn-sec-place-gizmo\"", StringComparison.Ordinal);
            int iFitView = html.IndexOf("id=\"btn-sec-fit-view\"", StringComparison.Ordinal);
            int iFitSel = html.IndexOf("id=\"btn-sec-fit-sel\"", StringComparison.Ordinal);
            Assert.True(iPlace > 0 && iPlace < iFitView && iFitView < iFitSel, "Quick Actions must be Row 1 (... Place Gizmo) then Row 2 (Fit to View | Fit to Selection ...)");
        }
        finally
        {
            if (File.Exists(tmpHtml)) File.Delete(tmpHtml);
        }
    }

    private static double[] TranslationMatrix(double tx, double ty, double tz) => new double[]
    {
        1, 0, 0, tx,
        0, 1, 0, ty,
        0, 0, 1, tz,
        0, 0, 0, 1
    };

    private static double ComputeSignedVolume6(List<double> pos, List<int> idx)
    {
        double vol6 = 0;
        for (int i = 0; i + 2 < idx.Count; i += 3)
        {
            int p0 = idx[i] * 3, p1 = idx[i + 1] * 3, p2 = idx[i + 2] * 3;
            double ax = pos[p0], ay = pos[p0 + 1], az = pos[p0 + 2];
            double bx = pos[p1], by = pos[p1 + 1], bz = pos[p1 + 2];
            double cx = pos[p2], cy = pos[p2 + 1], cz = pos[p2 + 2];
            vol6 += ax * (by * cz - bz * cy) + ay * (bz * cx - bx * cz) + az * (bx * cy - by * cx);
        }
        return vol6;
    }

    private static double ComputeTriNormalZ(List<double> pos, int i0, int i1, int i2)
    {
        int p0 = i0 * 3, p1 = i1 * 3, p2 = i2 * 3;
        double ux = pos[p1] - pos[p0], uy = pos[p1 + 1] - pos[p0 + 1];
        double vx = pos[p2] - pos[p0], vy = pos[p2 + 1] - pos[p0 + 1];
        return ux * vy - uy * vx;
    }

    private static double ComputeTotalMeshArea(RawMesh mesh)
    {
        double area = 0;
        float[] pos = mesh.Positions;
        int[] idx = mesh.Indices;
        for (int i = 0; i + 2 < idx.Length; i += 3)
        {
            int p0 = idx[i] * 3, p1 = idx[i + 1] * 3, p2 = idx[i + 2] * 3;
            double ux = pos[p1] - pos[p0], uy = pos[p1 + 1] - pos[p0 + 1], uz = pos[p1 + 2] - pos[p0 + 2];
            double vx = pos[p2] - pos[p0], vy = pos[p2 + 1] - pos[p0 + 1], vz = pos[p2 + 2] - pos[p0 + 2];
            double nx = uy * vz - uz * vy, ny = uz * vx - ux * vz, nz = ux * vy - uy * vx;
            area += 0.5 * Math.Sqrt(nx * nx + ny * ny + nz * nz);
        }
        return area;
    }

    private static void AppendCylinder(
        List<float> pos,
        List<int> idx,
        Vec3f p0,
        Vec3f p1,
        float radius,
        int radialSegs,
        int axialSegs)
    {
        float dx = p1.X - p0.X, dy = p1.Y - p0.Y, dz = p1.Z - p0.Z;
        float len = MathF.Sqrt(dx * dx + dy * dy + dz * dz);
        if (len < 1e-4f) return;
        float ax = dx / len, ay = dy / len, az = dz / len;

        // Orthonormal basis (u, v) perpendicular to axis
        float refX = MathF.Abs(az) < 0.9f ? 0f : 1f;
        float refY = 0f;
        float refZ = MathF.Abs(az) < 0.9f ? 1f : 0f;
        float ux = ay * refZ - az * refY, uy = az * refX - ax * refZ, uz = ax * refY - ay * refX;
        float uLen = MathF.Sqrt(ux * ux + uy * uy + uz * uz);
        ux /= uLen; uy /= uLen; uz /= uLen;
        float vx = ay * uz - az * uy, vy = az * ux - ax * uz, vz = ax * uy - ay * ux;

        int baseV = pos.Count / 3;
        for (int a = 0; a <= axialSegs; a++)
        {
            float t = (float)a / axialSegs;
            float cx = p0.X + dx * t, cy = p0.Y + dy * t, cz = p0.Z + dz * t;
            for (int r = 0; r < radialSegs; r++)
            {
                float ang = r * 2f * MathF.PI / radialSegs;
                float ca = MathF.Cos(ang) * radius, sa = MathF.Sin(ang) * radius;
                pos.Add(cx + ux * ca + vx * sa);
                pos.Add(cy + uy * ca + vy * sa);
                pos.Add(cz + uz * ca + vz * sa);
            }
        }

        for (int a = 0; a < axialSegs; a++)
        {
            int row0 = baseV + a * radialSegs;
            int row1 = baseV + (a + 1) * radialSegs;
            for (int r = 0; r < radialSegs; r++)
            {
                int rn = (r + 1) % radialSegs;
                idx.Add(row0 + r); idx.Add(row0 + rn); idx.Add(row1 + rn);
                idx.Add(row0 + r); idx.Add(row1 + rn); idx.Add(row1 + r);
            }
        }
    }

    private static RawMesh BuildSyntheticLadderMesh(float heightMm, float widthMm, int rungCount, int radialSegs)
    {
        var pos = new List<float>();
        var idx = new List<int>();

        // 2 vertical Ø42.2mm side rails
        AppendCylinder(pos, idx, new Vec3f(-widthMm * 0.5f, 0, 0), new Vec3f(-widthMm * 0.5f, 0, heightMm), 21.1f, radialSegs, 20);
        AppendCylinder(pos, idx, new Vec3f(widthMm * 0.5f, 0, 0), new Vec3f(widthMm * 0.5f, 0, heightMm), 21.1f, radialSegs, 20);

        // 20 horizontal Ø26.7mm rungs spaced evenly along height
        for (int i = 0; i < rungCount; i++)
        {
            float z = (i + 0.5f) * (heightMm / rungCount);
            AppendCylinder(pos, idx, new Vec3f(-widthMm * 0.5f, 0, z), new Vec3f(widthMm * 0.5f, 0, z), 13.35f, radialSegs, 6);
        }

        return new RawMesh { Positions = pos.ToArray(), Indices = idx.ToArray() };
    }

    private static RawMesh BuildSyntheticCurvedHandrailMesh(float radiusMm, float railHeightMm, int postCount)
    {
        var pos = new List<float>();
        var idx = new List<int>();
        const int arcSteps = 24;
        const float arcSweep = MathF.PI; // 180-deg curved platform handrail

        for (int i = 0; i < arcSteps; i++)
        {
            float a0 = i * arcSweep / arcSteps;
            float a1 = (i + 1) * arcSweep / arcSteps;
            float x0 = radiusMm * MathF.Cos(a0), y0 = radiusMm * MathF.Sin(a0);
            float x1 = radiusMm * MathF.Cos(a1), y1 = radiusMm * MathF.Sin(a1);
            // Top rail & mid rail (Ø42.2mm)
            AppendCylinder(pos, idx, new Vec3f(x0, y0, railHeightMm), new Vec3f(x1, y1, railHeightMm), 21.1f, 10, 2);
            AppendCylinder(pos, idx, new Vec3f(x0, y0, railHeightMm * 0.5f), new Vec3f(x1, y1, railHeightMm * 0.5f), 21.1f, 10, 2);
        }

        for (int i = 0; i <= postCount; i++)
        {
            float a = i * arcSweep / postCount;
            float x = radiusMm * MathF.Cos(a), y = radiusMm * MathF.Sin(a);
            AppendCylinder(pos, idx, new Vec3f(x, y, 0), new Vec3f(x, y, railHeightMm), 21.1f, 10, 4);
        }

        return new RawMesh { Positions = pos.ToArray(), Indices = idx.ToArray() };
    }
}
