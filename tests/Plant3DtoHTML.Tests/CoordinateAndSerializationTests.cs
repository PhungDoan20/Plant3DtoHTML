using Plant3DtoHTML.Core.Geometry;
using Plant3DtoHTML.Core.Models;
using Plant3DtoHTML.Core.Packaging;
using Plant3DtoHTML.Core.Serialization;
using Xunit;

namespace Plant3DtoHTML.Tests;

public class CoordinateAndSerializationTests
{
    [Fact]
    public void LargeUtmCoordinate_Recentering_PreservesSubMillimeterPrecision()
    {
        // Typical Plant Survey UTM Coordinates in millimeters: E = 450,000,000 mm, N = 2,150,000,000 mm, EL = 15,240 mm
        Vec3d originCad = new(450_000_000.0, 2_150_000_000.0, 15_000.0);
        Vec3d testPointCad = new(450_012_345.6, 2_149_985_432.1, 18_750.4);
        double metersPerUnit = 0.001; // mm

        Vec3f glPt = CoordinateConverter.CadToWebGlPoint(testPointCad, originCad, metersPerUnit);
        Vec3d roundTripCad = CoordinateConverter.WebGlToCadPoint(glPt, originCad, metersPerUnit);

        Assert.True(Math.Abs(testPointCad.X - roundTripCad.X) < 0.15, $"X error too large: {testPointCad.X} vs {roundTripCad.X}");
        Assert.True(Math.Abs(testPointCad.Y - roundTripCad.Y) < 0.15, $"Y error too large: {testPointCad.Y} vs {roundTripCad.Y}");
        Assert.True(Math.Abs(testPointCad.Z - roundTripCad.Z) < 0.15, $"Z error too large: {testPointCad.Z} vs {roundTripCad.Z}");
    }

    [Fact]
    public void OctahedralNormal_RoundTrip_HasSubDegreeAccuracy()
    {
        Vec3f[] testNormals =
        {
            new(1f, 0f, 0f),
            new(0f, 1f, 0f),
            new(0f, 0f, -1f),
            new(0.57735f, 0.57735f, 0.57735f),
            new(-0.40825f, 0.81650f, -0.40825f)
        };

        foreach (var n in testNormals)
        {
            var (bx, by) = CoordinateConverter.OctEncodeNormal(n.X, n.Y, n.Z);
            Vec3f dec = CoordinateConverter.OctDecodeNormal(bx, by);
            float dot = n.X * dec.X + n.Y * dec.Y + n.Z * dec.Z;
            Assert.True(dot > 0.998f, $"Normal dot product too low: {dot}");
        }
    }

    [Fact]
    public void SceneCompiler_ComputesPipeCopBopTop_AndDeduplicatesPrototypes()
    {
        var raw = new RawSceneData
        {
            ModelTitle = "Unit Test Plant",
            SourceUnit = DrawingUnit.Millimeters,
            MetersPerUnit = 0.001
        };

        // 1. Add a horizontal DN200 pipe (OD = 219.1 mm, Radius = 109.55 mm) at Elevation Z = 3500 mm
        raw.Components.Add(new ComponentRecord
        {
            CompId = 1,
            Category = "Piping",
            LineNumber = "8\"-P-1001-CS150",
            Size = "200",
            Spec = "CS150",
            Service = "Process Water",
            PartType = "Pipe",
            Tag = "P-1001"
        });
        raw.Pipes.Add(new ParametricPipeRecord
        {
            CompId = 1,
            StartCad = new Vec3d(1000, 2000, 3500),
            EndCad = new Vec3d(6000, 2000, 3500),
            OuterRadiusCad = 109.55,
            InsulationRadiusCad = 159.55
        });

        // 2. Add 5 identical flange instances sharing prototype key "SYM:FLANGE_200"
        RawMesh flangeMesh = CreateBoxMesh(340f, 340f, 45f);
        for (int i = 0; i < 5; i++)
        {
            int cid = 2 + i;
            raw.Components.Add(new ComponentRecord
            {
                CompId = cid,
                Category = "Piping",
                LineNumber = "8\"-P-1001-CS150",
                Size = "200",
                Spec = "CS150",
                PartType = "Flange",
                Tag = $"FLG-{i + 1}"
            });
            raw.PartGeometries.Add(new CandidatePartGeometry
            {
                CompId = cid,
                ExplicitPrototypeKey = "SYM:FLANGE_200",
                MeshCad = flangeMesh,
                TransformCadRowMajor4x4 = new double[]
                {
                    1, 0, 0, 1000 + i * 1000,
                    0, 1, 0, 2000,
                    0, 0, 1, 3500,
                    0, 0, 0, 1
                }
            });
        }

        var options = new ExportOptions { IncludeInsulation = true, EnableInstancing = true };
        CompiledScene compiled = SceneCompiler.Compile(raw, options);

        // Verify COP / BOP / TOP / PipeLength
        var pipeComp = compiled.Components[0];
        Assert.Equal(3500.0, pipeComp.CopElevation, 2);
        Assert.Equal(3500.0 - 109.55, pipeComp.BopElevation, 2);
        Assert.Equal(3500.0 + 109.55, pipeComp.TopElevation, 2);
        Assert.Equal(5000.0, pipeComp.PipeLength, 2);

        // Verify 5 flanges collapsed into 1 prototype + 5 instances
        Assert.Single(compiled.Prototypes);
        Assert.Equal(5, compiled.Instances.Count);

        // Verify P3DW binary serialization & inspection
        byte[] pkg = P3dwSerializer.WriteFullPackage(compiled);
        var info = P3dwSerializer.InspectChunk(pkg);
        Assert.Equal(P3dwSerializer.ChunkTypeFull, info.ChunkType);
        Assert.NotNull(info.Header);
        Assert.Equal(6, info.CompCount);
        Assert.Equal(1, info.PipeCount);
        Assert.Equal(1, info.ProtoCount);
        Assert.Equal(5, info.InstCount);
    }

    [Fact]
    public void ExportOptions_FaceterNormalDeviation_UsesDegreesAndBoundedGrid()
    {
        var ultra = new ExportOptions { Quality = QualityPreset.UltraLight };
        var balanced = new ExportOptions { Quality = QualityPreset.Balanced };
        var high = new ExportOptions { Quality = QualityPreset.HighDetail };

        Assert.Equal(36.0, ultra.GetNormalDeviationDegrees(), 3);
        Assert.Equal(24.0, balanced.GetNormalDeviationDegrees(), 3);
        Assert.Equal(15.0, high.GetNormalDeviationDegrees(), 3);

        // Radians for BRep Mesh2dControl must match degrees * pi / 180
        Assert.Equal(24.0 * Math.PI / 180.0, balanced.GetNormalDeviationRadians(), 6);

        // MaxGrid must be bounded (> 0 and <= 64)
        Assert.Equal(24, ultra.GetFaceterMaxGrid());
        Assert.Equal(32, balanced.GetFaceterMaxGrid());
        Assert.Equal(48, high.GetFaceterMaxGrid());
    }

    [Fact]
    public void MeshDecimator_CapsHighPolySolid_AndHandlesEdgeCases()
    {
        // 1. Empty mesh edge case
        var empty = new RawMesh();
        Assert.Same(empty, MeshDecimator.DecimateIfNeeded(empty, 500));

        // 2. Mesh already within budget is returned untouched
        var box = CreateBoxMesh(200f, 200f, 200f);
        Assert.Same(box, MeshDecimator.DecimateIfNeeded(box, 100));

        // 3. Over-tessellated 65,536-triangle sphere/elbow mesh -> capped to <= 2,500 triangles
        RawMesh denseSphere = CreateSphereMesh(radius: 500f, latSegments: 128, lonSegments: 256);
        Assert.Equal(65_536, denseSphere.TriangleCount);

        RawMesh decimated = MeshDecimator.DecimateIfNeeded(denseSphere, 2_500);
        Assert.False(decimated.IsEmpty);
        Assert.True(decimated.TriangleCount <= 2_500, $"Expected <= 2500 triangles, got {decimated.TriangleCount}");
        Assert.True(decimated.TriangleCount >= 100, $"Expected >= 100 triangles, got {decimated.TriangleCount}");

        // Verify all triangle indices are valid, non-degenerate, and outward-facing (dot(normal, centroid) > 0)
        int vCnt = decimated.VertexCount;
        float[] dPos = decimated.Positions;
        for (int i = 0; i + 2 < decimated.Indices.Length; i += 3)
        {
            int i0 = decimated.Indices[i], i1 = decimated.Indices[i + 1], i2 = decimated.Indices[i + 2];
            Assert.True(i0 >= 0 && i0 < vCnt);
            Assert.True(i1 >= 0 && i1 < vCnt);
            Assert.True(i2 >= 0 && i2 < vCnt);
            Assert.True(i0 != i1 && i1 != i2 && i2 != i0);

            int p0 = i0 * 3, p1 = i1 * 3, p2 = i2 * 3;
            float ux = dPos[p1] - dPos[p0], uy = dPos[p1 + 1] - dPos[p0 + 1], uz = dPos[p1 + 2] - dPos[p0 + 2];
            float vx = dPos[p2] - dPos[p0], vy = dPos[p2 + 1] - dPos[p0 + 1], vz = dPos[p2 + 2] - dPos[p0 + 2];
            float nx = uy * vz - uz * vy;
            float ny = uz * vx - ux * vz;
            float nz = ux * vy - uy * vx;
            float cx = (dPos[p0] + dPos[p1] + dPos[p2]) / 3f;
            float cy = (dPos[p0 + 1] + dPos[p1 + 1] + dPos[p2 + 1]) / 3f;
            float cz = (dPos[p0 + 2] + dPos[p1 + 2] + dPos[p2 + 2]) / 3f;
            Assert.True(nx * cx + ny * cy + nz * cz > 0f, "Decimated sphere triangle flipped inward!");
        }

        // 4. Disconnected / overlapping multi-shell mesh with duplicate vertex coordinates falls back cleanly
        var multiShellPos = new List<float>();
        var multiShellIdx = new List<int>();
        for (int s = 0; s < 30; s++)
        {
            int baseV = multiShellPos.Count / 3;
            multiShellPos.AddRange(box.Positions);
            foreach (int idx in box.Indices) multiShellIdx.Add(baseV + idx);
        }
        var overlappingMultiShell = new RawMesh { Positions = multiShellPos.ToArray(), Indices = multiShellIdx.ToArray() };
        Assert.Equal(360, overlappingMultiShell.TriangleCount);
        RawMesh cappedMulti = MeshDecimator.DecimateIfNeeded(overlappingMultiShell, 50);
        Assert.False(cappedMulti.IsEmpty);
        Assert.True(cappedMulti.TriangleCount <= 50);
    }

    [Fact]
    public void ComputeGeometricSignature_DistinguishesOrientations_AndSubMeterUnits_WhileAbsorbingRandomVertexJitter()
    {
        // 1. Sub-meter parts in a Meters drawing (0.15m elbow vs 0.45m valve) must NOT collide in bucket 0
        RawMesh smallMetersPart = CreateBoxMesh(0.15f, 0.15f, 0.15f);
        RawMesh mediumMetersPart = CreateBoxMesh(0.45f, 0.30f, 0.60f);
        Assert.NotEqual(
            SceneCompiler.ComputeGeometricSignature(smallMetersPart),
            SceneCompiler.ComputeGeometricSignature(mediumMetersPart));

        // 2. Two diagonal X-braces with identical bounding boxes and vertex counts but opposite diagonals (+X/+Y vs +X/-Y)
        RawMesh bracePosXY = CreateBoxMesh(100f, 100f, 2000f);
        RawMesh braceNegXY = CreateBoxMesh(100f, 100f, 2000f);
        for (int i = 0; i + 2 < bracePosXY.Positions.Length; i += 3)
        {
            float zRatio = bracePosXY.Positions[i + 2] / 1000f; // -1..+1
            bracePosXY.Positions[i] += zRatio * 800f;
            bracePosXY.Positions[i + 1] += zRatio * 800f;

            braceNegXY.Positions[i] += zRatio * 800f;
            braceNegXY.Positions[i + 1] -= zRatio * 800f;
        }
        Assert.NotEqual(
            SceneCompiler.ComputeGeometricSignature(bracePosXY),
            SceneCompiler.ComputeGeometricSignature(braceNegXY));

        // 3. Half-integer dimension (487.5mm) with independent per-vertex random jitter in [-0.015mm, +0.015mm] must match
        RawMesh baseHalfInt = CreateBoxMesh(320f, 240f, 487.5f);
        string expectedSig = SceneCompiler.ComputeGeometricSignature(baseHalfInt);
        var rng = new Random(42);
        for (int trial = 0; trial < 20; trial++)
        {
            float[] jittered = (float[])baseHalfInt.Positions.Clone();
            for (int k = 0; k < jittered.Length; k++)
            {
                jittered[k] += (float)((rng.NextDouble() * 2.0 - 1.0) * 0.015);
            }
            var meshJittered = new RawMesh { Positions = jittered, Indices = baseHalfInt.Indices };
            Assert.Equal(expectedSig, SceneCompiler.ComputeGeometricSignature(meshJittered));
        }
    }

    [Fact]
    public void SceneCompiler_DeduplicatesUniqueSymbolIdValves_WithFloatJitter_AndWorldMeshes()
    {
        var raw = new RawSceneData
        {
            ModelTitle = "Deduplication & Decimation Test",
            SourceUnit = DrawingUnit.Millimeters,
            MetersPerUnit = 0.001
        };

        RawMesh baseValve = CreateBoxMesh(320f, 240f, 480f);
        int nextCid = 1;

        // 1. 10 parametric valves each assigned a DIFFERENT singleton SymbolId key and +-0.01mm float jitter
        for (int i = 0; i < 10; i++)
        {
            int cid = nextCid++;
            float jitter = (i % 2 == 0 ? 0.008f : -0.008f);
            float[] jitteredPos = (float[])baseValve.Positions.Clone();
            for (int k = 0; k < jitteredPos.Length; k++)
            {
                jitteredPos[k] += jitter;
            }

            raw.Components.Add(new ComponentRecord { CompId = cid, Category = "Piping", PartType = "Gate Valve" });
            raw.PartGeometries.Add(new CandidatePartGeometry
            {
                CompId = cid,
                ExplicitPrototypeKey = $"SYM:DB_{i}:UNIQUE_SYM_{1000 + i}", // unique per instance!
                MeshCad = new RawMesh { Positions = jitteredPos, Indices = (int[])baseValve.Indices.Clone() },
                TransformCadRowMajor4x4 = new double[]
                {
                    1, 0, 0, 450_000_000.0 + i * 1500.0,
                    0, 1, 0, 2_150_000_000.0,
                    0, 0, 1, 10_000.0,
                    0, 0, 0, 1
                }
            });
        }

        // 2. 6 repeated world-space ladders (TransformCadRowMajor4x4 == null) at different world coordinates
        RawMesh ladderTemplate = CreateBoxMesh(600f, 180f, 4500f);
        for (int i = 0; i < 6; i++)
        {
            int cid = nextCid++;
            float wx = 450_000_000f + i * 4000f;
            float wy = 2_150_010_000f;
            float wz = 12_000f;

            float[] worldPos = (float[])ladderTemplate.Positions.Clone();
            for (int v = 0; v + 2 < worldPos.Length; v += 3)
            {
                worldPos[v] += wx;
                worldPos[v + 1] += wy;
                worldPos[v + 2] += wz;
            }

            raw.Components.Add(new ComponentRecord { CompId = cid, Category = "Structure", PartType = "Ladder" });
            raw.PartGeometries.Add(new CandidatePartGeometry
            {
                CompId = cid,
                ExplicitPrototypeKey = null,
                MeshCad = new RawMesh { Positions = worldPos, Indices = (int[])ladderTemplate.Indices.Clone() },
                TransformCadRowMajor4x4 = null
            });
        }

        // 3. 1 oversized unique separator vessel with 32,768 triangles -> must be decimated to <= 15,000 triangles
        int vesselCid = nextCid++;
        RawMesh hugeVessel = CreateSphereMesh(radius: 1800f, latSegments: 64, lonSegments: 256);
        Assert.Equal(32_768, hugeVessel.TriangleCount);
        raw.Components.Add(new ComponentRecord { CompId = vesselCid, Category = "Equipment", PartType = "Separator", Tag = "U-101" });
        raw.PartGeometries.Add(new CandidatePartGeometry
        {
            CompId = vesselCid,
            MeshCad = hugeVessel,
            TransformCadRowMajor4x4 = new double[]
            {
                1, 0, 0, 450_020_000.0,
                0, 1, 0, 2_150_020_000.0,
                0, 0, 1, 14_000.0,
                0, 0, 0, 1
            }
        });

        var options = new ExportOptions { Quality = QualityPreset.Balanced, EnableInstancing = true };
        CompiledScene compiled = SceneCompiler.Compile(raw, options);

        // 10 valves + 6 ladders should collapse into 2 prototypes with 16 total instances
        Assert.Equal(2, compiled.Prototypes.Count);
        Assert.Equal(16, compiled.Instances.Count);

        // Single huge vessel should be in 1 batch and decimated to <= 15,000 triangles
        Assert.Single(compiled.Batches);
        Assert.True(compiled.Batches[0].TriangleCount <= 15_000,
            $"Expected vessel batch <= 15,000 triangles, got {compiled.Batches[0].TriangleCount}");
    }

    [Fact]
    public void HtmlPackager_EmbedsThreeLevelFpsLockSelector_AndRenderOptimizations()
    {
        var raw = new RawSceneData
        {
            ModelTitle = "FPS Lock Test",
            SourceUnit = DrawingUnit.Millimeters,
            MetersPerUnit = 0.001
        };
        raw.Components.Add(new ComponentRecord { CompId = 1, Category = "Piping", PartType = "Pipe" });
        raw.Pipes.Add(new ParametricPipeRecord
        {
            CompId = 1,
            StartCad = new Vec3d(0, 0, 0),
            EndCad = new Vec3d(2000, 0, 0),
            OuterRadiusCad = 100
        });

        string tmpPath = Path.Combine(Path.GetTempPath(), $"p3d_fps_test_{Guid.NewGuid():N}.html");
        try
        {
            var res = HtmlPackager.Export(raw, new ExportOptions
            {
                Mode = OutputMode.SingleHtml,
                OutputPath = tmpPath,
                ModelTitle = "FPS Lock Test"
            });

            string html = File.ReadAllText(res.MainOutputPath);
            Assert.Contains("id=\"select-fps-cap\"", html);
            Assert.Contains("<option value=\"15\" selected>FPS Lock: 15 FPS</option>", html);
            Assert.Contains("<option value=\"30\">FPS Lock: 30 FPS</option>", html);
            Assert.Contains("<option value=\"60\">FPS Lock: 60 FPS</option>", html);
            Assert.Contains("preserveDrawingBuffer: false", html);
            Assert.Contains("decimatePrototypeIfOversized", html);
            Assert.Contains("adjustAdaptiveQuality", html);
        }
        finally
        {
            if (File.Exists(tmpPath)) File.Delete(tmpPath);
        }
    }

    [Fact]
    public void HtmlPackager_EmbedsNavisworksUiUpgrades_AndRemovesTopbarStats()
    {
        var raw = new RawSceneData
        {
            ModelTitle = "Navisworks UI Upgrade Test",
            SourceUnit = DrawingUnit.Millimeters,
            MetersPerUnit = 0.001
        };
        raw.Components.Add(new ComponentRecord { CompId = 1, Category = "Piping", PartType = "Pipe" });
        raw.Pipes.Add(new ParametricPipeRecord
        {
            CompId = 1,
            StartCad = new Vec3d(0, 0, 0),
            EndCad = new Vec3d(2000, 0, 0),
            OuterRadiusCad = 100
        });

        string tmpPath = Path.Combine(Path.GetTempPath(), $"p3d_navis_ui_test_{Guid.NewGuid():N}.html");
        try
        {
            var res = HtmlPackager.Export(raw, new ExportOptions
            {
                Mode = OutputMode.SingleHtml,
                OutputPath = tmpPath,
                ModelTitle = "Navisworks UI Upgrade Test"
            });

            string html = File.ReadAllText(res.MainOutputPath);

            // 1. Numeric walk speed input (no range slider)
            Assert.Contains("id=\"walk-speed-input\"", html);
            Assert.DoesNotContain("id=\"walk-speed-slider\"", html);

            // 2. Navisworks Measure (Axis Lock + live rubber-band preview) & Section (Box + 6 Planes + 3D Gizmo + Align to Surface + numeric inputs)
            Assert.Contains("SectionGizmoController", html);
            Assert.Contains("id=\"btn-sec-mode-box\"", html);
            Assert.Contains("id=\"btn-sec-mode-planes\"", html);
            Assert.Contains("id=\"btn-sec-align-surface\"", html);
            Assert.Contains("id=\"num-box-xmin\"", html);
            Assert.Contains("id=\"slider-gizmo-opacity\"", html);
            Assert.DoesNotContain("id=\"num-plane-x\"", html);
            Assert.DoesNotContain("id=\"sec-active-plane-title\"", html);
            Assert.Contains("id=\"btn-meas-lock-x\"", html);
            Assert.Contains("id=\"btn-meas-lock-y\"", html);
            Assert.Contains("id=\"btn-meas-lock-z\"", html);
            Assert.Contains("_updateMeasurePreview", html);

            // 3. Walk button renamed from "Walk (WASD)" to "Walk"
            Assert.Contains(">Walk</button>", html);
            Assert.DoesNotContain(">Walk (WASD)</button>", html);

            // 4. Resizable Left & Right panels
            Assert.Contains("id=\"resizer-left\"", html);
            Assert.Contains("id=\"resizer-right\"", html);

            // 5. Customizable Selection Highlight Color
            Assert.Contains("id=\"input-selection-color\"", html);
            Assert.Contains("uSelectionColor", html);

            // 6. Walk mode persistence fix (never force-exits walk mode on flyToState)
            Assert.DoesNotContain("if (this.mode === \"walk\") this.setMode(\"orbit\")", html);

            // 7. All 5 topbar stat pills removed, while FPS Lock selector remains
            Assert.DoesNotContain("id=\"stat-comps\"", html);
            Assert.DoesNotContain("id=\"stat-pipes\"", html);
            Assert.DoesNotContain("id=\"stat-draws\"", html);
            Assert.DoesNotContain("id=\"stat-tris\"", html);
            Assert.DoesNotContain("id=\"stat-fps\"", html);
            Assert.Contains("id=\"select-fps-cap\"", html);

            // 8. Regression guards: ResizeObserver sync, clipped pipe surface picking, gizmo tool-yield, and raw sRGB selection color
            Assert.Contains("ResizeObserver", html);
            Assert.Contains("_intersectClippedPipe", html);
            Assert.Contains("isInteractionAllowed", html);
            Assert.Contains("uSelectionColor.value.setRGB", html);
        }
        finally
        {
            if (File.Exists(tmpPath)) File.Delete(tmpPath);
        }
    }

    [Fact]
    public void StraightPipeLengthCheck_ScalesToleranceAcrossAllDrawingUnits()
    {
        // 90-degree curved pipe bend: arc = R * pi/2, chord = R * sqrt(2) -> diff = R * 0.1566
        foreach (DrawingUnit unit in new[] { DrawingUnit.Millimeters, DrawingUnit.Centimeters, DrawingUnit.Meters, DrawingUnit.Inches, DrawingUnit.Feet })
        {
            double mpu = CoordinateConverter.GetMetersPerUnit(unit);
            double radiusCad = 1.0 / mpu; // 1.0 m bend radius in drawing units
            double arcLen = radiusCad * (Math.PI * 0.5);
            double chord = radiusCad * Math.Sqrt(2.0);
            Assert.False(CoordinateConverter.IsStraightPipeLength(arcLen, chord, mpu),
                $"90-deg 1m bend in {unit} must NOT be flattened to a straight pipe");

            // Straight pipe with 1 mm measurement noise -> must pass in every unit
            double straightChord = 3.0 / mpu; // 3 m straight pipe
            double noise1mm = 0.001 / mpu;
            Assert.True(CoordinateConverter.IsStraightPipeLength(straightChord + noise1mm, straightChord, mpu),
                $"Straight 3m pipe with 1mm noise in {unit} should pass");
        }
    }

    [Fact]
    public void CadLocalToWebGlMeters_PreservesSubTenthMillimeterFeaturesForScaledBlocks()
    {
        // Meter-authored block inserted at 1000x into a mm drawing (metersPerUnit = 0.001):
        // A 0.04 unit feature in local coords = 0.00004 m pre-scale -> 40 mm post-scale!
        // Early 0.1 mm rounding would collapse 0.00004 m to 0.0f.
        Vec3f local = CoordinateConverter.CadLocalToWebGlMeters(0.04, 0.03, 0.02, 0.001);
        Assert.InRange(local.X, 0.000039f, 0.000041f);
        Assert.InRange(local.Y, 0.000019f, 0.000021f);
        Assert.InRange(local.Z, -0.000031f, -0.000029f);
    }

    [Fact]
    public void DrawingUnitCentimeters_RoundTripsUnitNameAndScaleInP3dwHeader()
    {
        Assert.Equal(0.01, CoordinateConverter.GetMetersPerUnit(DrawingUnit.Centimeters), 9);
        Assert.Equal("cm", CoordinateConverter.GetUnitShortName(DrawingUnit.Centimeters));

        var raw = new RawSceneData
        {
            ModelTitle = "Centimeter Plant",
            SourceUnit = DrawingUnit.Centimeters,
            MetersPerUnit = 0.01
        };
        raw.Components.Add(new ComponentRecord { CompId = 1, Category = "Piping", PartType = "Pipe", PipeLength = 250.0 });
        raw.Pipes.Add(new ParametricPipeRecord
        {
            CompId = 1,
            StartCad = new Vec3d(0, 0, 0),
            EndCad = new Vec3d(250, 0, 0),
            OuterRadiusCad = 10
        });

        CompiledScene compiled = SceneCompiler.Compile(raw, new ExportOptions());
        byte[] pkg = P3dwSerializer.WriteFullPackage(compiled);
        var info = P3dwSerializer.InspectChunk(pkg);

        Assert.NotNull(info.Header);
        Assert.Equal("cm", info.Header!.sourceUnit);
        Assert.Equal(0.01, info.Header.metersPerUnit, 6);
    }

    [Fact]
    public void HtmlPackager_PreservesDotsInFilenames_AndWritesChunkedFolderDirectly()
    {
        var raw = new RawSceneData
        {
            ModelTitle = "Unit100.Rev2",
            SourceUnit = DrawingUnit.Millimeters,
            MetersPerUnit = 0.001
        };
        raw.Components.Add(new ComponentRecord { CompId = 1, Category = "Piping", PartType = "Pipe" });
        raw.Pipes.Add(new ParametricPipeRecord
        {
            CompId = 1,
            StartCad = new Vec3d(0, 0, 0),
            EndCad = new Vec3d(1000, 0, 0),
            OuterRadiusCad = 50
        });

        string tmpRoot = Path.Combine(Path.GetTempPath(), $"p3d_dot_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpRoot);
        try
        {
            string noExtWithDot = Path.Combine(tmpRoot, "Unit100.Rev2");
            var htmlRes = HtmlPackager.Export(raw, new ExportOptions
            {
                Mode = OutputMode.SingleHtml,
                OutputPath = noExtWithDot,
                ModelTitle = "Unit100.Rev2"
            });
            Assert.Equal(Path.Combine(tmpRoot, "Unit100.Rev2.html"), htmlRes.MainOutputPath);
            Assert.True(File.Exists(htmlRes.MainOutputPath));

            var areaRes = HtmlPackager.Export(raw, new ExportOptions
            {
                Mode = OutputMode.AreaPackage,
                OutputPath = noExtWithDot,
                ModelTitle = "Unit100.Rev2"
            });
            Assert.Equal(Path.Combine(tmpRoot, "Unit100.Rev2.p3dweb"), areaRes.MainOutputPath);
            Assert.True(File.Exists(areaRes.MainOutputPath));

            // Replacing an existing .html with .p3dweb must keep .Rev2 intact
            var swapRes = HtmlPackager.Export(raw, new ExportOptions
            {
                Mode = OutputMode.AreaPackage,
                OutputPath = Path.Combine(tmpRoot, "Unit100.Rev2.html"),
                ModelTitle = "Unit100.Rev2"
            });
            Assert.Equal(Path.Combine(tmpRoot, "Unit100.Rev2.p3dweb"), swapRes.MainOutputPath);

            // ChunkedFolder with a folder path containing a dot writes index.html directly inside that folder
            string chunkDir = Path.Combine(tmpRoot, "Unit100.Rev2_Out");
            var chunkRes = HtmlPackager.Export(raw, new ExportOptions
            {
                Mode = OutputMode.ChunkedFolder,
                OutputPath = chunkDir,
                ModelTitle = "Unit100.Rev2"
            });
            Assert.Equal(Path.Combine(chunkDir, "index.html"), chunkRes.MainOutputPath);
            Assert.True(File.Exists(chunkRes.MainOutputPath));

            // Trailing directory separator in SingleHtml/AreaPackage must not produce a nameless ".html" file
            string dirWithSlash = Path.Combine(tmpRoot, "DirOnly") + Path.DirectorySeparatorChar;
            var slashRes = HtmlPackager.Export(raw, new ExportOptions
            {
                Mode = OutputMode.SingleHtml,
                OutputPath = dirWithSlash,
                ModelTitle = "Unit100.Rev2"
            });
            Assert.Equal(Path.Combine(tmpRoot, "DirOnly", "Plant3D_Export.html"), slashRes.MainOutputPath);
            Assert.True(File.Exists(slashRes.MainOutputPath));
        }
        finally
        {
            if (Directory.Exists(tmpRoot)) Directory.Delete(tmpRoot, true);
        }
    }

    [Fact]
    public async Task ViewerHtml_RunsEndToEndInHeadlessBrowser_ForXss_MixedUnitBom_AppendedModelSave_AndWalkSpeedSync()
    {
        string? browserExe = new[]
        {
            @"C:\Program Files\Google\Chrome\Application\chrome.exe",
            @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
            @"C:\Program Files\Microsoft\Edge\Application\msedge.exe"
        }.FirstOrDefault(File.Exists);

        if (browserExe == null)
            return; // Skip gracefully if neither Chrome nor Edge is installed on CI machine

        // 1. Base model in Millimeters with <None> / XSS payload in tags & line numbers
        var baseRaw = new RawSceneData
        {
            ModelTitle = "Base<script>window.__xss=1</script>Unit",
            SourceUnit = DrawingUnit.Millimeters,
            MetersPerUnit = 0.001
        };
        baseRaw.Components.Add(new ComponentRecord
        {
            CompId = 1,
            Category = "Piping<img src=x onerror=window.__xss=2>",
            LineNumber = "100-L-<None>",
            Size = "DN<100>",
            Spec = "CS150",
            PartType = "Pipe",
            Tag = "P-<101>"
        });
        baseRaw.Pipes.Add(new ParametricPipeRecord
        {
            CompId = 1,
            StartCad = new Vec3d(0, 0, 2000),
            EndCad = new Vec3d(4000, 0, 2000), // 4000 mm = 4.0 m
            OuterRadiusCad = 50
        });

        // 2. Appended .p3dweb model in Meters (1 unit = 1.0 m)
        var appendRaw = new RawSceneData
        {
            ModelTitle = "AppendedMeters<img src=x onerror=window.__xss=3>",
            SourceUnit = DrawingUnit.Meters,
            MetersPerUnit = 1.0
        };
        appendRaw.Components.Add(new ComponentRecord
        {
            CompId = 1,
            Category = "Piping",
            LineNumber = "200-M-LINE",
            Size = "200",
            Spec = "CS300",
            PartType = "Pipe",
            Tag = "P-202"
        });
        appendRaw.Pipes.Add(new ParametricPipeRecord
        {
            CompId = 1,
            StartCad = new Vec3d(0, 0, 5),
            EndCad = new Vec3d(10, 0, 5), // 10 m
            OuterRadiusCad = 0.1
        });

        string tmpDir = Path.Combine(Path.GetTempPath(), $"p3d_headless_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            string baseHtmlPath = Path.Combine(tmpDir, "base_viewer.html");
            HtmlPackager.Export(baseRaw, new ExportOptions
            {
                Mode = OutputMode.SingleHtml,
                OutputPath = baseHtmlPath,
                ModelTitle = baseRaw.ModelTitle
            });

            string appendPkgPath = Path.Combine(tmpDir, "appended_meters.p3dweb");
            HtmlPackager.Export(appendRaw, new ExportOptions
            {
                Mode = OutputMode.AreaPackage,
                OutputPath = appendPkgPath,
                ModelTitle = appendRaw.ModelTitle
            });

            string appendB64 = Convert.ToBase64String(File.ReadAllBytes(appendPkgPath));
            string html = File.ReadAllText(baseHtmlPath);

            // Inject automated browser verification script that runs after bootViewer completes
            string verifyScript = $$"""
<script>
window.addEventListener("error", (ev) => {
  document.title = "GLOBAL_ERR:" + (ev.message || ev);
});
window.addEventListener("unhandledrejection", (ev) => {
  document.title = "UNHANDLED_REJ:" + (ev.reason && ev.reason.message ? ev.reason.message : ev.reason);
});
(async function runVerify() {
  document.title = "SCRIPT_STARTED";
  for (let tick = 0; tick < 200; tick++) {
    await new Promise(r => setTimeout(r, 15));
    const app = window.P3D && window.P3D.app;
    const overlay = document.getElementById("loading-overlay");
    if (app && overlay && overlay.style.display === "none") break;
  }
  const app = window.P3D && window.P3D.app;
  if (!app) {
    document.title = "NO_APP:" + (document.getElementById("progress-text")?.textContent || "none");
    return;
  }
  if (true) {
    const errors = [];
    const assert = (cond, msg) => { if (!cond) errors.push(msg); };
    try {
      const { store, sceneMgr, cameraCtrl, ui } = app;

      // A. Walk speed 1:1 synchronization across WASD and Q/E + Shift sprint + wheel + input
      cameraCtrl.setMode("walk");
      const speedInput = document.getElementById("walk-speed-input");
      speedInput.value = "12.5";
      speedInput.dispatchEvent(new Event("change"));
      assert(Math.abs(cameraCtrl.walkSpeed - 12.5) < 1e-6, "Walk speed input did not update cameraCtrl.walkSpeed: " + cameraCtrl.walkSpeed);

      cameraCtrl.camera.position.set(0, 0, 0);
      cameraCtrl.walkPitch = 0;
      cameraCtrl.walkYaw = 0;
      cameraCtrl._applyWalkToCamera();

      // Move forward (KeyW) for 1.0s at 12.5 m/s
      cameraCtrl.keysPressed.clear();
      cameraCtrl.keysPressed.add("KeyW");
      cameraCtrl.update(1.0);
      const distW = cameraCtrl.camera.position.length();
      assert(Math.abs(distW - 12.5) < 1e-3, "KeyW 1s distance mismatch: " + distW);

      // Move up (KeyE) for 1.0s at 12.5 m/s -> must match KeyW 1:1
      cameraCtrl.camera.position.set(0, 0, 0);
      cameraCtrl.keysPressed.clear();
      cameraCtrl.keysPressed.add("KeyE");
      cameraCtrl.update(1.0);
      const distE = cameraCtrl.camera.position.y;
      assert(Math.abs(distE - 12.5) < 1e-3, "KeyE 1s vertical up distance mismatch: " + distE);

      // Move down (KeyQ) with Shift sprint (3x) for 1.0s -> -37.5 m
      cameraCtrl.camera.position.set(0, 0, 0);
      cameraCtrl.keysPressed.clear();
      cameraCtrl.keysPressed.add("KeyQ");
      cameraCtrl._shiftHeld = true;
      cameraCtrl.update(1.0);
      const distQ = cameraCtrl.camera.position.y;
      assert(Math.abs(distQ - (-37.5)) < 1e-3, "KeyQ+Shift 1s vertical down distance mismatch: " + distQ);
      cameraCtrl._shiftHeld = false;
      cameraCtrl.keysPressed.clear();

      // Wheel adjusts walkSpeed and syncs #walk-speed-input
      cameraCtrl.adjustWalkSpeedByWheel(-100);
      assert(Math.abs(cameraCtrl.walkSpeed - 12.5 * 1.18) < 1e-3, "Wheel walkSpeed mismatch: " + cameraCtrl.walkSpeed);
      assert(Math.abs(parseFloat(speedInput.value) - cameraCtrl.walkSpeed) < 0.05, "Speed input not synced after wheel: " + speedInput.value);

      // B. Append Meters .p3dweb model into Millimeters base model (#8, #9, #10)
      const binStr = atob("{{appendB64}}");
      const bytes = new Uint8Array(binStr.length);
      for (let i = 0; i < binStr.length; i++) bytes[i] = binStr.charCodeAt(i);
      const fileObj = new File([bytes.buffer], "appended_meters.p3dweb");
      await ui._appendFiles([fileObj]);

      assert(store.models.length === 2, "Expected 2 models after append, got " + store.models.length);
      assert(store.getModelMetersPerUnit(0) === 0.001, "Model 0 mpu mismatch");
      assert(store.getModelMetersPerUnit(1) === 1.0, "Model 1 mpu mismatch");

      // Check Inspector elevation & pipeLength on appended meter component (compId 2: Z=5m, Length=10m)
      ui.displayUnit = "m";
      sceneMgr.setSelection([2]);
      ui._refreshInspector();
      const copTxt = document.getElementById("metric-cop").textContent;
      const lenTxt = document.getElementById("metric-len").textContent;
      assert(copTxt.includes("5.000 m"), "Appended meter component COP wrong: " + copTxt);
      assert(lenTxt.includes("10.000 m"), "Appended meter component length wrong: " + lenTxt);
      sceneMgr.setSelection([]);

      // Check Quick BOM total length = 4.0m (model 0) + 10.0m (model 1) = 14.000 m
      ui._refreshQuickBom();
      const bomLenBoth = document.getElementById("bom-total-length").textContent;
      assert(bomLenBoth.includes("14.000 m"), "Quick BOM combined length wrong: " + bomLenBoth);

      // Uncheck model 1 visibility -> Quick BOM must exclude hidden model (#9) -> 4.000 m
      const modelCheckboxes = document.querySelectorAll("#models-container input[type='checkbox']");
      assert(modelCheckboxes.length === 2, "Expected 2 model checkboxes");
      modelCheckboxes[1].checked = false;
      modelCheckboxes[1].dispatchEvent(new Event("change"));
      const bomLenVis = document.getElementById("bom-total-length").textContent;
      assert(bomLenVis.includes("4.000 m"), "Quick BOM did not exclude hidden model: " + bomLenVis);
      modelCheckboxes[1].checked = true;
      modelCheckboxes[1].dispatchEvent(new Event("change"));

      // C. XSS & colorMode validation (#1)
      ui.importReviewSessionData({
        viewpoints: [{ id: 1, name: "<img src=x onerror=window.__xss=4>", colorMode: "<script>window.__xss=5<" + "/script>", camera: cameraCtrl.getCameraState() }],
        reviewPins: [{ id: 1, title: "<svg onload=window.__xss=6>", severity: "Critical\" onclick=\"window.__xss=7", author: "<b>Bob</b>", note: "<None>", pointGl: [0, 0, 0] }]
      });
      ui.activateViewpoint(1);
      assert(window.__xss === undefined, "XSS executed! window.__xss = " + window.__xss);
      assert(sceneMgr.colorMode === "original", "Invalid colorMode was not rejected: " + sceneMgr.colorMode);
      // Expand lazy-loaded category row in Model Tree before verifying <None> text renders intact
      const catLabel = document.querySelector("#tree-container .tree-label");
      if (catLabel) catLabel.click();
      assert(document.getElementById("tree-container").textContent.includes("100-L-<None>"), "<None> text missing in tree");

      // D. Save HTML with Markups embeds appended .p3dweb package (#10)
      const payload = ui._persistReviewSession(null, true);
      const savedHtml = ui._buildCleanSaveableHtml(payload);
      assert(savedHtml.includes("window.__P3D_APPENDED_BOOT__"), "Saved HTML did not embed appended .p3dweb package");
      assert(savedHtml.includes("appended_meters"), "Saved HTML missing appended package title");

      // E. Test budget overflow warning tracking (#10)
      ui.setBaseEmbeddedChars(30 * 1024 * 1024);
      ui.registerEmbeddedAppendedPackage("oversized_area", "AAAA");
      const omitted = ui._appendedPackages.filter(p => !p.embedded);
      assert(omitted.length === 1 && omitted[0].title === "oversized_area", "Over-budget appended package was not flagged as omitted");

      document.title = errors.length === 0 ? "PASS_ALL" : ("FAIL:" + errors.join(" | "));
      const resEl = document.createElement("pre");
      resEl.id = "headless-test-result";
      resEl.textContent = document.title;
      document.body.appendChild(resEl);
    } catch (e) {
      document.title = "FAIL_EX:" + (e && e.stack ? e.stack : e);
      const resEl = document.createElement("pre");
      resEl.id = "headless-test-result";
      resEl.textContent = document.title;
      document.body.appendChild(resEl);
    }
  }
})();
</script>
""";

            File.WriteAllText(baseHtmlPath, html.Replace("</body>", verifyScript + "\n</body>"));

            string profileDir = Path.Combine(tmpDir, "chrome_profile");
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = browserExe,
                Arguments = $"--headless --disable-gpu --allow-file-access-from-files --user-data-dir=\"{profileDir}\" --virtual-time-budget=8000 --dump-dom \"{new Uri(baseHtmlPath).AbsoluteUri}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var proc = System.Diagnostics.Process.Start(psi)!;
            Task<string> outTask = proc.StandardOutput.ReadToEndAsync();
            Task<string> errTask = proc.StandardError.ReadToEndAsync();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            try
            {
                await proc.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { /* ignore */ }
            }
            string domOut = await outTask;
            string errOut = await errTask;

            int titleStart = domOut.IndexOf("<title>", StringComparison.OrdinalIgnoreCase);
            int titleEnd = titleStart >= 0 ? domOut.IndexOf("</title>", titleStart, StringComparison.OrdinalIgnoreCase) : -1;
            string actualTitle = (titleStart >= 0 && titleEnd > titleStart)
                ? domOut[titleStart..(titleEnd + 8)]
                : $"NO_TITLE (len={domOut.Length}, err={errOut})";

            Assert.Equal("<title>PASS_ALL</title>", actualTitle);
        }
        finally
        {
            try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true); } catch { /* ignore locked chrome profile file cleanup */ }
        }
    }

    [Fact]
    public async Task ViewerHtml_RunsEndToEndInHeadlessBrowser_ForClassicThemeLayout_SameNameReexportIsolation_AndInPlaceSave()
    {
        string? browserExe = new[]
        {
            @"C:\Program Files\Google\Chrome\Application\chrome.exe",
            @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
            @"C:\Program Files\Microsoft\Edge\Application\msedge.exe"
        }.FirstOrDefault(File.Exists);

        if (browserExe == null)
            return;

        static RawSceneData BuildTestScene()
        {
            var raw = new RawSceneData
            {
                ModelTitle = "Unit100 Piping",
                SourceUnit = DrawingUnit.Millimeters,
                MetersPerUnit = 0.001
            };
            raw.Components.Add(new ComponentRecord
            {
                CompId = 1,
                Category = "Piping",
                LineNumber = "100-P-001",
                Size = "150",
                Spec = "CS150",
                PartType = "Pipe",
                Tag = "P-1001"
            });
            raw.Pipes.Add(new ParametricPipeRecord
            {
                CompId = 1,
                StartCad = new Vec3d(0, 0, 2000),
                EndCad = new Vec3d(4000, 0, 2000),
                OuterRadiusCad = 84
            });
            return raw;
        }

        async Task<(string Title, string Dom)> RunHeadlessPageFullAsync(string htmlPath, string profileDir, int width = 1440, int height = 900)
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = browserExe,
                Arguments = $"--headless=new --use-gl=angle --use-angle=swiftshader --enable-unsafe-swiftshader --window-size={width},{height} --allow-file-access-from-files --user-data-dir=\"{profileDir}\" --virtual-time-budget=15000 --dump-dom \"{new Uri(htmlPath).AbsoluteUri}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = System.Diagnostics.Process.Start(psi)!;
            Task<string> outTask = proc.StandardOutput.ReadToEndAsync();
            Task<string> errTask = proc.StandardError.ReadToEndAsync();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            try
            {
                await proc.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { /* ignore */ }
            }
            string domOut = await outTask;
            string errOut = await errTask;

            int titleStart = domOut.IndexOf("<title>", StringComparison.OrdinalIgnoreCase);
            int titleEnd = titleStart >= 0 ? domOut.IndexOf("</title>", titleStart, StringComparison.OrdinalIgnoreCase) : -1;
            string title = (titleStart >= 0 && titleEnd > titleStart)
                ? domOut[titleStart..(titleEnd + 8)]
                : $"NO_TITLE (len={domOut.Length}, err={errOut})";
            return (title, domOut);
        }

        async Task<string> RunHeadlessPageAsync(string htmlPath, string profileDir, int width = 1440, int height = 900) =>
            (await RunHeadlessPageFullAsync(htmlPath, profileDir, width, height)).Title;

        string tmpDir = Path.Combine(Path.GetTempPath(), $"p3d_cui_save_e2e_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            string sameFilePath = Path.Combine(tmpDir, "PlantModel.html");
            string profileDir = Path.Combine(tmpDir, "chrome_profile");

            // === STEP 1: Export #1 (same filename), test Classic theme + layout + stale pruning + create unsaved Pin draft + in-place Save & Save As ===
            HtmlPackager.Export(BuildTestScene(), new ExportOptions
            {
                Mode = OutputMode.SingleHtml,
                OutputPath = sameFilePath,
                ModelTitle = "Unit100 Piping"
            });
            string export1RawHtml = File.ReadAllText(sameFilePath);

            // Pre-seed stale legacy v2 + old same-path v3 + unrelated other-path v3 keys BEFORE bootViewer runs
            string preBootSeed = """
<script>
(function() {
  function fnv1a32(str, seed) {
    let h = seed >>> 0;
    for (let i = 0; i < str.length; i++) { h ^= str.charCodeAt(i); h = Math.imul(h, 16777619) >>> 0; }
    return h.toString(16).padStart(8, "0");
  }
  const pathNorm = decodeURIComponent(window.location.pathname || "").toLowerCase();
  const pathHash = fnv1a32(pathNorm, 2166136261);
  window.__TEST_OLD_SAME_PATH_KEY__ = "p3d_review_v3_" + pathHash + "_oldexport_stale";
  window.__TEST_OTHER_PATH_KEY__ = "p3d_review_v3_ffffffff_otherfile";
  localStorage.setItem("p3d_review_v2_deadbeef_cafebabe", JSON.stringify({ updatedAt: 9999999999999, reviewPins: [{ id: 99, title: "STALE_V2_PIN", pointGl: [0,0,0] }], viewpoints: [] }));
  localStorage.setItem(window.__TEST_OLD_SAME_PATH_KEY__, JSON.stringify({ updatedAt: 9999999999999, reviewPins: [{ id: 98, title: "STALE_V3_PIN", pointGl: [0,0,0] }], viewpoints: [] }));
  localStorage.setItem(window.__TEST_OTHER_PATH_KEY__, JSON.stringify({ updatedAt: 123, reviewPins: [{ id: 77, title: "OTHER_FILE_PIN", pointGl: [0,0,0] }], viewpoints: [] }));
})();
</script>
""";

            string step1Verify = """
<script>
window.addEventListener("error", (ev) => { document.title = "ERR:" + (ev.message || ev); });
window.addEventListener("unhandledrejection", (ev) => { document.title = "REJ:" + (ev.reason && ev.reason.message ? ev.reason.message : ev.reason); });
(async function runStep1() {
  document.title = "STEP1_BOOTING";
  for (let tick = 0; tick < 200; tick++) {
    await new Promise(r => setTimeout(r, 15));
    const app = window.P3D && window.P3D.app;
    const overlay = document.getElementById("loading-overlay");
    if (app && overlay && overlay.style.display === "none") break;
  }
  const app = window.P3D && window.P3D.app;
  if (!app) { document.title = "NO_APP"; return; }
  const errors = [];
  const assert = (cond, msg) => { if (!cond) errors.push(msg); };
  try {
    const { store, sceneMgr, ui } = app;

    // 1. AutoCAD CUI Classic default theme, Dark Mode toggle, no snapshot button, AutoCAD black viewport
    assert(document.documentElement.getAttribute("data-theme") === "classic", "Default theme must be classic");
    assert(!document.getElementById("btn-snapshot"), "btn-snapshot must be removed");
    assert(!!document.getElementById("btn-save-topbar"), "btn-save-topbar must exist");
    assert(!document.getElementById("btn-save-html-markups"), "Redundant panel Save button must be removed");
    assert(!document.getElementById("btn-save-as-html-markups"), "Redundant panel Save As button must be removed");
    assert(!document.getElementById("review-save-status"), "Redundant panel save status must be removed");

    // Verify 11 CSS/layout polish checks in Classic at 1440x900
    // (a) Single-row bottom toolbar
    const bottomBtns = Array.from(document.querySelectorAll(".bottom-toolbar .btn"));
    const top0 = bottomBtns[0].getBoundingClientRect().top;
    assert(bottomBtns.every(b => Math.abs(b.getBoundingClientRect().top - top0) <= 2), "Bottom toolbar wrapped onto multiple rows at 1440px");

    // (b) Non-truncating Views/Pins tab
    const vpTab = document.querySelector('.tab-btn[data-target="tab-viewpoints"]');
    assert(vpTab && vpTab.scrollWidth <= vpTab.clientWidth + 1, "Views/Pins tab is truncated: " + vpTab?.scrollWidth + " > " + vpTab?.clientWidth);

    // (c) No right-edge overflow inside .info-card for Props, Measure, Views/Pins, BOM
    sceneMgr.setSelection([1]);
    ui._refreshInspector();
    const checkInsideCard = (elId, label) => {
      const el = document.getElementById(elId);
      const card = el && el.closest(".info-card");
      if (!el || !card) { errors.push("Missing element/card for " + label); return; }
      const er = el.getBoundingClientRect();
      const cr = card.getBoundingClientRect();
      assert(er.right <= cr.right - 1, label + " overflows info-card right edge: " + er.right.toFixed(1) + " > " + cr.right.toFixed(1));
    };
    checkInsideCard("prop-search-input", "prop-search-input");

    document.querySelector('.tab-btn[data-target="tab-measure"]').click();
    checkInsideCard("btn-meas-clear", "btn-meas-clear");

    document.querySelector('.tab-btn[data-target="tab-bom"]').click();
    checkInsideCard("select-bom-scope", "select-bom-scope");
    const bomTh = document.querySelector("#tab-bom .prop-table thead th");
    const bomTbl = document.querySelector("#tab-bom .prop-table");
    assert(bomTh && bomTbl && bomTh.getBoundingClientRect().width < bomTbl.getBoundingClientRect().width * 0.35, "BOM thead th width too wide (inherited 44%?)");

    document.querySelector('.tab-btn[data-target="tab-viewpoints"]').click();
    checkInsideCard("btn-save-viewpoint", "btn-save-viewpoint");

    // (d) White redline swatch has visible border & btn-danger preserves red color
    const whiteSw = document.querySelector('.redline-swatch[data-redline-color="#ffffff"]');
    const whiteCs = getComputedStyle(whiteSw);
    assert(parseFloat(whiteCs.borderTopWidth) >= 1 && whiteCs.borderTopColor !== "rgba(0, 0, 0, 0)", "White swatch border invisible: " + whiteCs.borderTopColor);
    const dangerCs = getComputedStyle(document.getElementById("btn-redline-clear"));
    assert(dangerCs.color !== "rgb(30, 30, 30)", "btn-danger lost red color: " + dangerCs.color);

    // (e) Collapsed panel collapses to exact 0px width and 0px padding (no leftover CUI padding strip)
    const leftPanel = document.getElementById("left-panel");
    leftPanel.classList.add("resizing", "collapsed");
    const colCs = getComputedStyle(leftPanel);
    assert(parseFloat(colCs.paddingLeft) === 0 && parseFloat(colCs.paddingRight) === 0, "Collapsed panel padding not 0: " + colCs.paddingLeft);
    assert(leftPanel.getBoundingClientRect().width === 0, "Collapsed panel left strip: " + leftPanel.getBoundingClientRect().width);
    leftPanel.classList.remove("collapsed", "resizing");

    // (f) Theme toggle Classic <-> Dark + saved HTML always normalizes to classic
    document.getElementById("btn-theme-toggle").click();
    assert(document.documentElement.getAttribute("data-theme") === "dark", "Theme toggle did not switch to dark");
    const darkSavedHtml = ui._buildCleanSaveableHtml(ui._buildReviewSessionPayload(1));
    assert(darkSavedHtml.includes('data-theme="classic"'), "Saved HTML did not normalize dark mode back to classic");
    document.getElementById("btn-theme-toggle").click();
    assert(document.documentElement.getAttribute("data-theme") === "classic", "Theme toggle did not switch back to classic");

    // 2. Stale localStorage pruning & clean start (Item 4)
    assert(ui.reviewPins.length === 0, "Stale pins leaked into fresh export! count=" + ui.reviewPins.length);
    assert(localStorage.getItem("p3d_review_v2_deadbeef_cafebabe") === null, "Legacy v2 key was not pruned");
    assert(localStorage.getItem(window.__TEST_OLD_SAME_PATH_KEY__) === null, "Stale same-path v3 key was not pruned");
    assert(localStorage.getItem(window.__TEST_OTHER_PATH_KEY__) !== null, "Unrelated other-file v3 key was wrongly deleted");
    assert(ui._isReviewDirty === false, "Fresh export should start clean");
    assert(document.getElementById("btn-save-topbar").textContent === "Save", "Topbar Save should not show * when clean");

    // Capture clean initial disk HTML BEFORE adding unsaved pins so mock disk reflects actual disk file
    const initialDiskHtml = document.documentElement.outerHTML;

    // 3. Create Pin #1 -> dirty state, Save* indicator, clear Unsaved draft status, beforeunload warning
    const pin1 = ui._createReviewPinAt({ compId: 1, pointGl: new THREE.Vector3(1, 2, 0) }, { title: "Pin One", note: "Check clearance" });
    assert(ui.reviewPins.length === 1 && pin1.title === "Pin One", "Pin #1 not created");
    assert(ui._isReviewDirty === true, "Dirty flag must be true after creating pin");
    assert(document.getElementById("btn-save-topbar").textContent === "Save*", "Topbar button must show Save* when dirty");
    const draftStatus = document.getElementById("btn-save-topbar").title;
    assert(draftStatus.includes("Unsaved draft") && !draftStatus.includes("Auto-saved"), "Misleading save status: " + draftStatus);

    const unloadDirtyEv = new Event("beforeunload", { cancelable: true });
    window.dispatchEvent(unloadDirtyEv);
    assert(unloadDirtyEv.defaultPrevented === true, "beforeunload must preventDefault when dirty");

    // Storage key must remain stable (uses header.totalComponents, not store.components.length)
    const keyBefore = ui._computeReviewStorageKey();
    assert(keyBefore.startsWith("p3d_review_v3_"), "Storage key must use v3 format");
    assert(localStorage.getItem(keyBefore) !== null, "Unsaved draft must be persisted in localStorage");

    // 4. Mock File System Access API to test in-place Save (Ctrl+S), silent 2nd Save, exportId safety guard, write error handling, and Save As (Ctrl+Shift+S)
    let pickerCalls = [];
    let diskText = initialDiskHtml;
    let writableCreates = 0;
    let forceWriteError = false;
    let confirmCalls = 0;
    let confirmResult = false;
    let alertMessages = [];
    let downloadClicks = 0;

    const origCreateEl = document.createElement.bind(document);
    document.createElement = function(tag) {
      const el = origCreateEl(tag);
      if (String(tag).toLowerCase() === "a") {
        const origClick = el.click.bind(el);
        el.click = function() {
          if (el.hasAttribute("download") || el.download) { downloadClicks++; return; }
          return origClick();
        };
      }
      return el;
    };
    window.confirm = (msg) => { confirmCalls++; return confirmResult; };
    window.alert = (msg) => { alertMessages.push(String(msg)); };

    const makeMockHandle = (name, getDisk, setDisk) => ({
      name,
      async queryPermission() { return "granted"; },
      async requestPermission() { return "granted"; },
      async getFile() {
        const txt = getDisk();
        return {
          size: txt.length,
          slice(start, end) {
            const chunk = txt.slice(start, end);
            return { async text() { return chunk; } };
          }
        };
      },
      async createWritable() {
        writableCreates++;
        if (forceWriteError) throw new Error("Simulated disk full");
        let buf = "";
        return {
          async write(chunk) { buf += String(chunk); },
          async close() { setDisk(buf); },
          async abort() {}
        };
      }
    });

    let copyDiskText = "";
    const mainHandle = makeMockHandle("PlantModel.html", () => diskText, (v) => { diskText = v; });
    const copyHandle = makeMockHandle("PlantModel_Copy.html", () => copyDiskText, (v) => { copyDiskText = v; });

    window.showSaveFilePicker = async (opts) => {
      pickerCalls.push(opts);
      return pickerCalls.length === 1 ? mainHandle : copyHandle;
    };

    const origSave = ui._saveHtmlWithMarkups.bind(ui);
    let lastSavePromise = null;
    ui._saveHtmlWithMarkups = (...args) => {
      lastSavePromise = origSave(...args);
      return lastSavePromise;
    };

    // 4a. First Ctrl+S: preventDefault + prompts picker ONCE + writes in-place + clears dirty & localStorage draft
    document.title = "STEP1_4A";
    const ctrlS1 = new KeyboardEvent("keydown", { key: "s", ctrlKey: true, cancelable: true, bubbles: true });
    window.dispatchEvent(ctrlS1);
    assert(ctrlS1.defaultPrevented === true, "Ctrl+S must call preventDefault");
    await lastSavePromise;

    assert(pickerCalls.length === 1, "First Ctrl+S must prompt picker once, got " + pickerCalls.length);
    assert(pickerCalls[0].suggestedName === "PlantModel.html", "First Save suggestedName wrong: " + pickerCalls[0].suggestedName);
    assert(writableCreates === 1, "Expected 1 write on first Ctrl+S");
    assert(diskText.includes("Pin One"), "Saved HTML missing Pin One");
    assert(ui._isReviewDirty === false, "Dirty flag must clear after successful Save");
    assert(document.getElementById("btn-save-topbar").textContent === "Save", "Topbar Save* must clear after Save");
    assert(localStorage.getItem(keyBefore) === null, "localStorage draft must be cleared after in-place Save");

    const unloadCleanEv = new Event("beforeunload", { cancelable: true });
    window.dispatchEvent(unloadCleanEv);
    assert(unloadCleanEv.defaultPrevented === false, "beforeunload must NOT fire when clean");

    // 4b. Second Ctrl+S: adds Pin #2, overwrites silently with ZERO picker dialog!
    document.title = "STEP1_4B";
    ui._createReviewPinAt({ compId: 1, pointGl: new THREE.Vector3(2, 2, 0) }, { title: "Pin Two", note: "Second note" });
    assert(ui._isReviewDirty === true, "Dirty flag must be true after Pin Two");
    await ui._saveHtmlWithMarkups({ saveAs: false });
    assert(pickerCalls.length === 1, "Second Save MUST NOT prompt picker again! calls=" + pickerCalls.length);
    assert(writableCreates === 2, "Expected 2nd silent write");
    assert(diskText.includes("Pin One") && diskText.includes("Pin Two"), "2nd in-place Save missing pins");
    assert(ui._isReviewDirty === false, "Dirty flag must clear after 2nd Save");

    // 4c. Ctrl+Shift+S (Save As...): prompts picker for copy, clears scoped localStorage draft so original does not resurrect ghost drafts, and does NOT clobber cached _saveFileHandle
    document.title = "STEP1_4C";
    ui._createReviewPinAt({ compId: 1, pointGl: new THREE.Vector3(2.5, 2, 0) }, { title: "Pin Two B", note: "Save As note" });
    assert(localStorage.getItem(keyBefore) !== null, "Unsaved pin before Save As must be in localStorage");
    const ctrlShiftS = new KeyboardEvent("keydown", { key: "S", ctrlKey: true, shiftKey: true, cancelable: true, bubbles: true });
    window.dispatchEvent(ctrlShiftS);
    assert(ctrlShiftS.defaultPrevented === true, "Ctrl+Shift+S must call preventDefault");
    await lastSavePromise;
    assert(pickerCalls.length === 2, "Ctrl+Shift+S must open Save As picker, got " + pickerCalls.length);
    assert(copyDiskText.includes("Pin Two B"), "Save As copy missing Pin Two B");
    assert(ui._saveFileHandle === mainHandle, "Save As must not clobber cached in-place handle");
    assert(ui._isReviewDirty === false, "Dirty flag must clear after Save As");
    assert(localStorage.getItem(keyBefore) === null, "Save As must clear scoped localStorage draft so original does not resurrect ghost draft");

    // 4c2. showSaveFilePicker TypeError on 'id' option -> retries once without 'id' and succeeds in-place
    document.title = "STEP1_4C2";
    const origPicker = window.showSaveFilePicker;
    let idRetryCalls = [];
    window.showSaveFilePicker = async (opts) => {
      idRetryCalls.push(opts);
      if (opts && "id" in opts) throw new TypeError("id option unsupported");
      return mainHandle;
    };
    ui._saveFileHandle = null;
    await ui._saveHtmlWithMarkups({ saveAs: false });
    window.showSaveFilePicker = origPicker;
    assert(idRetryCalls.length === 2 && ("id" in idRetryCalls[0]) && !("id" in idRetryCalls[1]), "showSaveFilePicker TypeError did not retry cleanly without id");
    assert(ui._saveFileHandle === mainHandle, "Retry without id did not cache handle");

    // 4c3. Denied requestPermission on cached handle -> cancels cleanly, clears handle, NEVER falls back to Downloads
    document.title = "STEP1_4C3";
    const deniedHandle = {
      name: "PlantModel.html",
      async queryPermission() { return "prompt"; },
      async requestPermission() { return "denied"; }
    };
    ui._saveFileHandle = deniedHandle;
    const dlBeforeDeny = downloadClicks;
    const pickerCallsBeforeDeny = pickerCalls.length;
    await ui._saveHtmlWithMarkups({ saveAs: false });
    assert(ui._saveFileHandle === null, "Denied requestPermission must clear cached handle");
    assert(downloadClicks === dlBeforeDeny, "Denied requestPermission must NOT trigger fallback download");
    assert(pickerCalls.length === pickerCallsBeforeDeny, "Denied requestPermission must cancel instead of re-prompting picker");
    assert(document.getElementById("btn-save-topbar").title.includes("permission"), "Denied permission status missing");

    // 4c3b. Per-directory picker id + IDB-restored handle re-authorization & silent-reject fallback
    document.title = "STEP1_4C3B";
    assert(/^p3d_d_[0-9a-f]{8}$/.test(pickerCalls[0].id || ""), "Per-directory picker id invalid: " + pickerCalls[0].id);
    const idbGrantedHandle = {
      ...mainHandle,
      async queryPermission() { return "prompt"; },
      async requestPermission() { return "granted"; }
    };
    ui._saveFileHandle = idbGrantedHandle;
    ui._saveFileHandleFromIdb = true;
    const pickerBeforeIdbOk = pickerCalls.length;
    const writesBeforeIdbOk = writableCreates;
    await ui._saveHtmlWithMarkups({ saveAs: false });
    assert(pickerCalls.length === pickerBeforeIdbOk, "IDB handle with granted permission must NOT open Save picker");
    assert(writableCreates === writesBeforeIdbOk + 1 && ui._saveFileHandleFromIdb === false, "IDB handle did not overwrite directly and promote to session handle");

    const idbSilentRejectHandle = {
      name: "PlantModel.html",
      async queryPermission() { return "prompt"; },
      async requestPermission() { return "denied"; }
    };
    ui._saveFileHandle = idbSilentRejectHandle;
    ui._saveFileHandleFromIdb = true;
    const origPickerForIdb = window.showSaveFilePicker;
    let idbFallbackPicked = 0;
    window.showSaveFilePicker = async () => { idbFallbackPicked++; return mainHandle; };
    await ui._saveHtmlWithMarkups({ saveAs: false });
    assert(idbFallbackPicked === 1 && ui._saveFileHandle === mainHandle, "IDB handle silently rejected (<150ms) must fall through to showSaveFilePicker");

    ui._saveFileHandle = idbSilentRejectHandle;
    ui._saveFileHandleFromIdb = true;
    const dlBeforeIdbSecErr = downloadClicks;
    window.showSaveFilePicker = async () => { const e = new Error("User activation required"); e.name = "SecurityError"; throw e; };
    await ui._saveHtmlWithMarkups({ saveAs: false });
    window.showSaveFilePicker = origPickerForIdb;
    assert(downloadClicks === dlBeforeIdbSecErr, "IDB reject followed by picker SecurityError must NOT dump duplicate into Downloads");
    assert(document.getElementById("btn-save-topbar").title.includes("Click Save"), "Expected one-more-click guidance on IDB SecurityError");
    ui._saveFileHandle = mainHandle;
    ui._saveFileHandleFromIdb = false;

    // 4c4. Legacy pre-exportId check: legacy tab (no exportId meta) saving over legacy disk file does NOT false-positive warn,
    //      but legacy tab saving over a newer disk file WITH p3d-export-id DOES warn!
    document.title = "STEP1_4C4";
    const origGetIdentity = ui._getExportIdentity.bind(ui);
    ui._getExportIdentity = () => "utc:2025-01-01T00:00:00.000Z";
    const legacyDiskHandle = makeMockHandle("Legacy.html", () => "<!DOCTYPE html><html><head><title>Old</title></head><body></body></html>", () => {});
    const newerDiskHandle = makeMockHandle("Newer.html", () => '<!DOCTYPE html><html><head><meta name="p3d-export-id" content="abcdef0123456789abcdef0123456789"></head><body></body></html>', () => {});
    const confirmsBeforeLegacy = confirmCalls;
    const legacyOk = await ui._verifyTargetHandleMatchesExport(legacyDiskHandle);
    assert(legacyOk === true && confirmCalls === confirmsBeforeLegacy, "Legacy tab saving over legacy file should NOT false-positive warn");
    confirmResult = false;
    const legacyVsNewOk = await ui._verifyTargetHandleMatchesExport(newerDiskHandle);
    assert(legacyVsNewOk === false && confirmCalls === confirmsBeforeLegacy + 1, "Legacy tab saving over newer exportId file MUST warn");
    ui._getExportIdentity = origGetIdentity;

    // 4c5. Non-Chromium fallback download (showSaveFilePicker === undefined): downloads cleanly and clears localStorage draft
    document.title = "STEP1_4C5";
    const savedPickerRef = window.showSaveFilePicker;
    window.showSaveFilePicker = undefined;
    const dlBeforeFallback = downloadClicks;
    await ui._saveHtmlWithMarkups({ saveAs: false });
    window.showSaveFilePicker = savedPickerRef;
    assert(downloadClicks === dlBeforeFallback + 1, "Non-Chromium fallback did not trigger download");
    assert(ui._isReviewDirty === false && localStorage.getItem(keyBefore) === null, "Fallback download must mark clean and clear draft");

    // 4c6. Visual CSS polish checks: long active redline badge stays single-line, walk speed input stays dark in Classic
    const longBadge = document.getElementById("active-redline-target-badge");
    if (longBadge) {
      longBadge.style.display = "inline-block";
      longBadge.textContent = "Pin #99: Very Long Pipe Shoe Support Line-Number Title That Would Otherwise Wrap";
      const lbCs = getComputedStyle(longBadge);
      assert(lbCs.whiteSpace === "nowrap" && lbCs.textOverflow === "ellipsis", "active-redline-target-badge missing single-line ellipsis");
    }
    const walkInpCs = getComputedStyle(document.getElementById("walk-speed-input"));
    assert(walkInpCs.backgroundColor !== "rgb(255, 255, 255)", "Classic walk-speed-input accidentally turned white inside dark Walk HUD: " + walkInpCs.backgroundColor);

    // 4d. Pre-overwrite exportId safety check: disk file replaced by a newer export -> user cancels -> disk file NOT overwritten!
    document.title = "STEP1_4D";
    const savedDiskBefore4d = diskText;
    const newerDiskHtml = diskText.replace(/content="[a-f0-9]{16,}"/i, 'content="99999999999999999999999999999999"');
    diskText = newerDiskHtml;
    ui._createReviewPinAt({ compId: 1, pointGl: new THREE.Vector3(3, 2, 0) }, { title: "Pin Three", note: "Unsaved" });
    const writesBeforeMismatch = writableCreates;
    const confirmsBeforeMismatch = confirmCalls;
    confirmResult = false;
    await ui._saveHtmlWithMarkups({ saveAs: false });
    assert(confirmCalls === confirmsBeforeMismatch + 1, "ExportId mismatch must prompt user confirm");
    assert(writableCreates === writesBeforeMismatch, "Cancelled exportId mismatch must NOT write to disk");
    assert(diskText === newerDiskHtml, "Newer export on disk was corrupted!");
    assert(ui._saveFileHandle === null, "Cancelled mismatch must clear cached handle");
    assert(ui._isReviewDirty === true, "Dirty flag must stay true after cancelled mismatch");

    // 4e. Real write error: must surface error cleanly and NEVER silently trigger <a download> fallback!
    document.title = "STEP1_4E";
    diskText = savedDiskBefore4d; // restore matching saved disk HTML
    ui._saveFileHandle = mainHandle;
    forceWriteError = true;
    const dlBeforeErr = downloadClicks;
    await ui._saveHtmlWithMarkups({ saveAs: false });
    forceWriteError = false;
    assert(alertMessages.some(m => m.includes("Simulated disk full")), "Write error was not surfaced to user");
    assert(downloadClicks === dlBeforeErr, "Write error silently fell back to Downloads! clicks=" + (downloadClicks - dlBeforeErr));
    assert(ui._isReviewDirty === true, "Dirty flag must stay true after failed write");
    assert(localStorage.getItem(keyBefore) !== null, "Unsaved draft must remain intact after failed write (ready for Step 2 reload test)");

    document.title = errors.length === 0 ? "PASS_STEP1" : ("FAIL_STEP1:" + errors.join(" | "));
  } catch (e) {
    document.title = "FAIL_STEP1_EX:" + (e && e.stack ? e.stack : e);
  }
})();
</script>
""";

            File.WriteAllText(sameFilePath, export1RawHtml.Replace("<head>", "<head>\n" + preBootSeed).Replace("</body>", step1Verify + "\n</body>"));
            string res1 = await RunHeadlessPageAsync(sameFilePath, profileDir);
            Assert.True(res1 == "<title>PASS_STEP1</title>", res1);

            // === STEP 2: Reload SAME Export #1 (same exportId, same profile) -> unsaved draft MUST be recovered as dirty! ===
            string step2Verify = """
<script>
(async function runStep2() {
  for (let tick = 0; tick < 200; tick++) {
    await new Promise(r => setTimeout(r, 15));
    const app = window.P3D && window.P3D.app;
    const overlay = document.getElementById("loading-overlay");
    if (app && overlay && overlay.style.display === "none") break;
  }
  const app = window.P3D && window.P3D.app;
  if (!app) { document.title = "NO_APP"; return; }
  const errors = [];
  const assert = (cond, msg) => { if (!cond) errors.push(msg); };
  const { ui } = app;
  assert(ui.reviewPins.length === 4, "Expected 4 unsaved draft pins recovered on reload of same export, got " + ui.reviewPins.length);
  assert(ui._isReviewDirty === true, "Recovered draft must keep dirty flag true");
  assert(document.getElementById("btn-save-topbar").textContent === "Save*", "Recovered draft must show Save*");
  assert(document.getElementById("btn-save-topbar").title.includes("Unsaved draft restored"), "Status missing Unsaved draft restored");
  document.title = errors.length === 0 ? "PASS_STEP2" : ("FAIL_STEP2:" + errors.join(" | "));
})();
</script>
""";
            File.WriteAllText(sameFilePath, export1RawHtml.Replace("</body>", step2Verify + "\n</body>"));
            string res2 = await RunHeadlessPageAsync(sameFilePath, profileDir);
            Assert.True(res2 == "<title>PASS_STEP2</title>", res2);

            // === STEP 3: Re-export a BRAND NEW file from Plant 3D to the EXACT SAME PATH (PlantModel.html) -> MUST start 100% clean with ZERO leaked pins! ===
            HtmlPackager.Export(BuildTestScene(), new ExportOptions
            {
                Mode = OutputMode.SingleHtml,
                OutputPath = sameFilePath,
                ModelTitle = "Unit100 Piping"
            });
            string export2RawHtml = File.ReadAllText(sameFilePath);
            string step3Verify = """
<script>
(async function runStep3() {
  for (let tick = 0; tick < 200; tick++) {
    await new Promise(r => setTimeout(r, 15));
    const app = window.P3D && window.P3D.app;
    const overlay = document.getElementById("loading-overlay");
    if (app && overlay && overlay.style.display === "none") break;
  }
  const app = window.P3D && window.P3D.app;
  if (!app) { document.title = "NO_APP"; return; }
  const errors = [];
  const assert = (cond, msg) => { if (!cond) errors.push(msg); };
  const { ui } = app;
  assert(ui.reviewPins.length === 0, "Re-exported same-name HTML leaked old pins! count=" + ui.reviewPins.length);
  assert(ui.viewpoints.length === 0, "Re-exported same-name HTML leaked old viewpoints!");
  assert(ui._isReviewDirty === false, "Re-exported HTML must start clean");
  assert(document.getElementById("btn-save-topbar").textContent === "Save", "Re-exported HTML Save button should not have *");
  document.title = errors.length === 0 ? "PASS_STEP3" : ("FAIL_STEP3:" + errors.join(" | "));
})();
</script>
""";
            File.WriteAllText(sameFilePath, export2RawHtml.Replace("</body>", step3Verify + "\n</body>"));
            string res3 = await RunHeadlessPageAsync(sameFilePath, profileDir);
            Assert.True(res3 == "<title>PASS_STEP3</title>", res3);

            // === STEP 4 & 5: ChunkedFolder mode -> in-place Save (with appended .p3dweb + Pin) keeps mode:"chunked" & reloads cleanly,
            //                  Save As inlines chunks, and non-Chromium fallback download inlines small ChunkedFolder into standalone HTML ===
            string chunkDir = Path.Combine(tmpDir, "ChunkedModel");
            var chunkRes = HtmlPackager.Export(BuildTestScene(), new ExportOptions
            {
                Mode = OutputMode.ChunkedFolder,
                OutputPath = chunkDir,
                ModelTitle = "Unit100 Chunked"
            });
            var appendArea = BuildTestScene();
            appendArea.ModelTitle = "Unit200 Appended Area";
            appendArea.Components[0].Tag = "P-2002";
            string areaPkgPath = Path.Combine(tmpDir, "Unit200_Area.p3dweb");
            HtmlPackager.Export(appendArea, new ExportOptions
            {
                Mode = OutputMode.AreaPackage,
                OutputPath = areaPkgPath,
                ModelTitle = "Unit200 Appended Area"
            });
            string areaB64 = Convert.ToBase64String(File.ReadAllBytes(areaPkgPath));

            string chunkHtml = File.ReadAllText(chunkRes.MainOutputPath);
            string step4Verify = $$"""
<script id="test-step4-script">
(async function runStep4() {
  for (let tick = 0; tick < 200; tick++) {
    await new Promise(r => setTimeout(r, 15));
    const app = window.P3D && window.P3D.app;
    const overlay = document.getElementById("loading-overlay");
    if (app && overlay && overlay.style.display === "none") break;
  }
  const app = window.P3D && window.P3D.app;
  if (!app) { document.title = "NO_APP"; return; }
  const errors = [];
  const assert = (cond, msg) => { if (!cond) errors.push(msg); };
  const { store, ui } = app;

  // Append .p3dweb area package and create a Review Pin before saving
  const binStr = atob("{{areaB64}}");
  const bytes = new Uint8Array(binStr.length);
  for (let i = 0; i < binStr.length; i++) bytes[i] = binStr.charCodeAt(i);
  await ui._appendFiles([new File([bytes.buffer], "Unit200_Area.p3dweb")]);
  assert(store.models.length === 2, "Expected 2 models in ChunkedFolder after append, got " + store.models.length);
  ui._createReviewPinAt({ compId: 2, pointGl: new THREE.Vector3(1, 2, 0) }, { title: "Chunked Append Pin", note: "Reload check" });

  // 4a. Non-Chromium fallback download on small ChunkedFolder -> MUST inline chunks into standalone copy!
  let capturedDlName = "";
  let capturedBlob = null;
  const origCreateObjUrl = URL.createObjectURL.bind(URL);
  URL.createObjectURL = (blob) => { capturedBlob = blob; return origCreateObjUrl(blob); };
  const origCreateEl = document.createElement.bind(document);
  document.createElement = function(tag) {
    const el = origCreateEl(tag);
    if (String(tag).toLowerCase() === "a") {
      el.click = function() { capturedDlName = el.download || ""; };
    }
    return el;
  };
  const savedPicker = window.showSaveFilePicker;
  window.showSaveFilePicker = undefined;
  await ui._saveHtmlWithMarkups({ saveAs: false });
  window.showSaveFilePicker = savedPicker;
  assert(capturedDlName === "Unit100 Piping_3DViewer.html", "ChunkedFolder fallback download filename wrong: " + capturedDlName);
  const dlText = capturedBlob ? await capturedBlob.text() : "";
  assert((dlText.includes('"mode":"inline"') || dlText.includes('mode: "inline"')) && dlText.includes("p3d-boot-chunk"), "ChunkedFolder fallback download did not inline chunks into standalone HTML");

  // 4b. In-place Save on ChunkedFolder -> suggests index.html, keeps mode:"chunked", embeds appended .p3dweb + Pin
  const payload = ui._buildReviewSessionPayload(Date.now() + 10);
  const inPlaceName = ui._getSuggestedHtmlFilename({ saveAs: false, inlineChunks: false });
  assert(inPlaceName === "index.html", "ChunkedFolder in-place Save must suggest index.html, got " + inPlaceName);
  const inPlaceHtml = ui._buildCleanSaveableHtml(payload, { inlineChunks: false });
  const inPlaceDoc = new DOMParser().parseFromString(inPlaceHtml, "text/html");
  const inPlaceManifest = inPlaceDoc.querySelector("script#p3d-boot-manifest")?.textContent || "";
  assert(inPlaceManifest.includes('"mode":"chunked"') || inPlaceManifest.includes('mode: "chunked"'), "ChunkedFolder in-place Save must preserve chunked mode: " + inPlaceManifest);
  assert(inPlaceDoc.querySelectorAll("script.p3d-boot-chunk").length === 0, "ChunkedFolder in-place Save must NOT inline chunks");
  assert(inPlaceDoc.querySelectorAll("script.p3d-appended-pkg").length === 1, "ChunkedFolder in-place Save must embed appended .p3dweb");

  // 4c. Save As on ChunkedFolder (small model <= 22 MB -> standalone inline copy)
  const saveAsName = ui._getSuggestedHtmlFilename({ saveAs: true, inlineChunks: true });
  assert(saveAsName === "Unit100 Piping_3DViewer.html", "ChunkedFolder Save As suggestedName wrong: " + saveAsName);
  const saveAsHtml = ui._buildCleanSaveableHtml(payload, { inlineChunks: true });
  const saveAsDoc = new DOMParser().parseFromString(saveAsHtml, "text/html");
  const saveAsManifest = saveAsDoc.querySelector("script#p3d-boot-manifest")?.textContent || "";
  assert((saveAsManifest.includes('"mode":"inline"') || saveAsManifest.includes('mode: "inline"')) && saveAsDoc.querySelectorAll("script.p3d-boot-chunk").length > 0, "ChunkedFolder Save As did not inline chunks into standalone copy");

  // Export clean in-place saved HTML (without this test script) via Base64 data tag for Step 5 real reload test
  const cleanSavedNoScript = inPlaceHtml.replace(/<script id="test-step4-script">[\s\S]*?<\/script>/i, "");
  const outEl = origCreateEl("script");
  outEl.id = "test-saved-chunked-b64";
  outEl.type = "text/plain";
  const utf8 = new TextEncoder().encode(cleanSavedNoScript);
  let bin = "";
  for (let i = 0; i < utf8.length; i += 30720) {
    bin += btoa(String.fromCharCode.apply(null, utf8.subarray(i, Math.min(i + 30720, utf8.length))));
  }
  outEl.textContent = bin;
  document.body.appendChild(outEl);

  document.title = errors.length === 0 ? "PASS_STEP4" : ("FAIL_STEP4:" + errors.join(" | "));
})();
</script>
""";
            File.WriteAllText(chunkRes.MainOutputPath, chunkHtml.Replace("</body>", step4Verify + "\n</body>"));
            var (res4Title, res4Dom) = await RunHeadlessPageFullAsync(chunkRes.MainOutputPath, profileDir);
            Assert.True(res4Title == "<title>PASS_STEP4</title>", res4Title);

            // === STEP 5: Reload the in-place saved ChunkedFolder index.html and verify external chunks + embedded appended .p3dweb + Pin replay cleanly ===
            var savedB64Match = System.Text.RegularExpressions.Regex.Match(res4Dom, "<script[^>]*id=\"test-saved-chunked-b64\"[^>]*>([\\s\\S]*?)</script>", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            Assert.True(savedB64Match.Success, "Could not extract saved ChunkedFolder HTML from Step 4");
            string reloadedChunkHtml = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(savedB64Match.Groups[1].Value.Trim()));
            string step5Verify = """
<script>
(async function runStep5() {
  for (let tick = 0; tick < 200; tick++) {
    await new Promise(r => setTimeout(r, 15));
    const app = window.P3D && window.P3D.app;
    const overlay = document.getElementById("loading-overlay");
    if (app && overlay && overlay.style.display === "none") break;
  }
  const app = window.P3D && window.P3D.app;
  if (!app) { document.title = "NO_APP"; return; }
  const errors = [];
  const assert = (cond, msg) => { if (!cond) errors.push(msg); };
  const { store, ui } = app;
  assert(store.models.length === 2, "Reloaded ChunkedFolder expected 2 models (external chunk + embedded appended), got " + store.models.length);
  assert(ui.reviewPins.length === 1 && ui.reviewPins[0].title === "Chunked Append Pin", "Reloaded ChunkedFolder missing saved pin");
  assert(ui._isReviewDirty === false, "Reloaded saved ChunkedFolder must start clean");
  document.title = errors.length === 0 ? "PASS_STEP5" : ("FAIL_STEP5:" + errors.join(" | "));
})();
</script>
""";
            File.WriteAllText(chunkRes.MainOutputPath, reloadedChunkHtml.Replace("</body>", step5Verify + "\n</body>"));
            string res5 = await RunHeadlessPageAsync(chunkRes.MainOutputPath, profileDir);
            Assert.True(res5 == "<title>PASS_STEP5</title>", res5);
        }
        finally
        {
            try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public async Task ViewerHtml_RunsEndToEndInHeadlessBrowser_ForSharedFolderSync_ViewPreservation_AndSaveConflictGuard()
    {
        string? browserExe = new[]
        {
            @"C:\Program Files\Google\Chrome\Application\chrome.exe",
            @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
            @"C:\Program Files\Microsoft\Edge\Application\msedge.exe"
        }.FirstOrDefault(File.Exists);

        if (browserExe == null)
            return;

        static RawSceneData BuildScene(double originX = 0, double originY = 0, double originZ = 2000)
        {
            var raw = new RawSceneData
            {
                ModelTitle = "SharedFolder Sync Model",
                SourceUnit = DrawingUnit.Millimeters,
                MetersPerUnit = 0.001
            };
            raw.Components.Add(new ComponentRecord
            {
                CompId = 1,
                Category = "Piping",
                LineNumber = "200-P-101",
                Size = "200",
                Spec = "CS150",
                PartType = "Pipe",
                Tag = "P-2001"
            });
            raw.Pipes.Add(new ParametricPipeRecord
            {
                CompId = 1,
                StartCad = new Vec3d(originX, originY, originZ),
                EndCad = new Vec3d(originX + 4000, originY, originZ),
                OuterRadiusCad = 109.5,
                InsulationRadiusCad = 159.5
            });
            return raw;
        }

        async Task<string> RunHeadlessPageAsync(string htmlPath, string profileDir, int width = 1440, int height = 900)
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = browserExe,
                Arguments = $"--headless=new --use-gl=angle --use-angle=swiftshader --enable-unsafe-swiftshader --window-size={width},{height} --allow-file-access-from-files --user-data-dir=\"{profileDir}\" --virtual-time-budget=15000 --dump-dom \"{new Uri(htmlPath).AbsoluteUri}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = System.Diagnostics.Process.Start(psi)!;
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
            }
            string domOut = await outTask;
            string errOut = await errTask;
            int titleStart = domOut.IndexOf("<title>", StringComparison.OrdinalIgnoreCase);
            int titleEnd = titleStart >= 0 ? domOut.IndexOf("</title>", titleStart, StringComparison.OrdinalIgnoreCase) : -1;
            return (titleStart >= 0 && titleEnd > titleStart)
                ? domOut[titleStart..(titleEnd + 8)]
                : $"NO_TITLE (len={domOut.Length}, err={errOut})";
        }

        string tmpDir = Path.Combine(Path.GetTempPath(), $"p3d_sync_e2e_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            string sharedPath = Path.Combine(tmpDir, "SharedPlant.html");
            string profileDir = Path.Combine(tmpDir, "chrome_profile");

            HtmlPackager.Export(BuildScene(), new ExportOptions
            {
                Mode = OutputMode.SingleHtml,
                OutputPath = sharedPath,
                ModelTitle = "SharedFolder Sync Model"
            });
            string export1Html = File.ReadAllText(sharedPath);

            // === PHASE 1: Topbar layout (Sync beside Save, no wrapping at 1440x900), clean Sync, dirty Sync prompt, Save conflict guard ===
            string phase1Script = """
<script>
window.addEventListener("error", (ev) => { document.title = "ERR:" + (ev.message || ev); });
window.addEventListener("unhandledrejection", (ev) => { document.title = "REJ:" + (ev.reason && ev.reason.message ? ev.reason.message : ev.reason); });
(async function runPhase1() {
  for (let tick = 0; tick < 200; tick++) {
    await new Promise(r => setTimeout(r, 15));
    const app = window.P3D && window.P3D.app;
    const overlay = document.getElementById("loading-overlay");
    if (app && overlay && overlay.style.display === "none") break;
  }
  const app = window.P3D && window.P3D.app;
  if (!app) { document.title = "NO_APP"; return; }
  const errors = [];
  const assert = (cond, msg) => { if (!cond) errors.push(msg); };
  try {
    const { sceneMgr, cameraCtrl, ui } = app;
    const initialDiskHtml = document.documentElement.outerHTML;

    // 1. Topbar Sync button layout & absence of removed online-collab DOM
    const syncBtn = document.getElementById("btn-sync-topbar");
    const saveBtn = document.getElementById("btn-save-topbar");
    assert(!!syncBtn && !!saveBtn, "Sync and Save topbar buttons must exist");
    assert(!document.getElementById("online-collab-bar"), "online-collab-bar must be removed");
    assert(!document.getElementById("collab-release-dialog"), "collab-release-dialog must be removed");
    const syncRect = syncBtn.getBoundingClientRect();
    const saveRect = saveBtn.getBoundingClientRect();
    assert(syncRect.width > 20 && syncRect.height > 16, "Sync button must be visible");
    assert(syncRect.right <= saveRect.left + 1, "Sync button must sit directly before Save");
    const topControls = Array.from(document.querySelectorAll(".topbar-controls > *"))
      .filter(el => getComputedStyle(el).display !== "none");
    const topRowY = topControls[0].getBoundingClientRect().top;
    assert(topControls.every(el => Math.abs(el.getBoundingClientRect().top - topRowY) <= 4), "Topbar controls wrapped at 1440x900");
    assert(topControls.every(el => el.getBoundingClientRect().right <= window.innerWidth), "Topbar controls overflowed 1440px viewport");

    // 2. Customize full viewing state + seed stale localStorage draft -> click clean Sync -> zero prompts, snapshot saved, draft cleared
    cameraCtrl._anim = null;
    cameraCtrl.camera.position.set(11.25, 5.5, -7.75);
    cameraCtrl.target.set(1.5, 2.0, -0.5);
    cameraCtrl._syncSphericalFromCamera();
    cameraCtrl._applyOrbitToCamera();
    cameraCtrl._syncWalkFromCamera();
    cameraCtrl.setMode("walk");
    cameraCtrl.setWalkSpeed(14.5);

    sceneMgr.sectionEnabled = true;
    sceneMgr.sectionMode = "box";
    sceneMgr.sectionBoxCenter.set(2.0, 2.0, 0.0);
    sceneMgr.sectionBoxHalfSize.set(1.2, 0.8, 0.9);
    sceneMgr.syncSectionBoxMinMaxFromTransform();
    sceneMgr.updateClippingPlanes();
    ui._syncSectionUIFromScene(false);

    const colorSel = document.getElementById("select-color-by");
    colorSel.value = "line";
    colorSel.dispatchEvent(new Event("change"));
    const unitSel = document.getElementById("select-units");
    unitSel.value = "ft-in";
    unitSel.dispatchEvent(new Event("change"));
    const insSel = document.getElementById("select-insulation-mode");
    insSel.value = "translucent";
    insSel.dispatchEvent(new Event("change"));
    const opSlider = document.getElementById("slider-insulation-opacity");
    opSlider.value = "65";
    opSlider.dispatchEvent(new Event("change"));
    document.getElementById("btn-theme-toggle").click(); // dark
    document.querySelector('.tab-btn[data-target="tab-tree"]').click();
    document.querySelector('.tab-btn[data-target="tab-section"]').click();
    document.getElementById("btn-toggle-left").click(); // collapse left

    const reviewKey = ui._computeReviewStorageKey();
    localStorage.setItem(reviewKey, JSON.stringify({ updatedAt: 123, viewpoints: [], reviewPins: [{ id: 88, title: "STALE_DRAFT", pointGl: [0,0,0] }] }));

    let reloadCalls = 0;
    let confirmCalls = 0;
    let confirmMsg = "";
    let confirmResult = false;
    ui._reloadPageForSync = () => { reloadCalls++; };
    window.confirm = (msg) => { confirmCalls++; confirmMsg = String(msg); return confirmResult; };
    window.alert = () => {};

    syncBtn.click();
    assert(confirmCalls === 0, "Clean Sync must NOT prompt window.confirm");
    assert(reloadCalls === 1, "Clean Sync must invoke reload once");
    assert(localStorage.getItem(reviewKey) === null, "Clean Sync must remove stale localStorage draft");
    const savedSnap = JSON.parse(sessionStorage.getItem(ui._getSyncViewStorageKey()) || "null");
    assert(!!savedSnap && savedSnap.cameraMode === "walk" && savedSnap.walkSpeed === 14.5, "Sync snapshot missing walk cameraMode/walkSpeed");
    assert(savedSnap.colorMode === "line" && savedSnap.units === "ft-in" && savedSnap.insulOpacity === 65 && savedSnap.theme === "dark", "Sync snapshot missing display settings");
    assert(savedSnap.sectionBoxEnabled === true && savedSnap.leftTab === "tab-tree" && savedSnap.rightTab === "tab-section" && savedSnap.leftCollapsed === true, "Sync snapshot missing section/tabs/collapse");

    // 3. Dirty Sync (Save*): Cancel preserves draft & does NOT reload; OK clears dirty & draft & reloads
    ui._createReviewPinAt({ compId: 1, pointGl: new THREE.Vector3(1, 2, 0) }, { title: "Local Unsaved Pin", note: "Draft" });
    assert(ui._isReviewDirty === true && saveBtn.textContent === "Save*", "Must be dirty before dirty-Sync test");
    confirmResult = false;
    syncBtn.click();
    assert(confirmCalls === 1 && confirmMsg.includes("unsaved"), "Dirty Sync must prompt confirmation");
    assert(reloadCalls === 1, "Cancelled dirty Sync must NOT reload");
    assert(ui._isReviewDirty === true && ui.reviewPins.length === 1 && localStorage.getItem(reviewKey) !== null, "Cancelled dirty Sync must keep local draft");

    confirmResult = true;
    syncBtn.click();
    assert(confirmCalls === 2, "Confirmed dirty Sync must prompt confirmation");
    assert(reloadCalls === 2, "Confirmed dirty Sync must reload");
    assert(ui._isReviewDirty === false && localStorage.getItem(reviewKey) === null, "Confirmed dirty Sync must clear dirty flag and localStorage draft");

    // 3b. Sync must be blocked while an async Save write is in-flight
    ui._isSavingHtml = true;
    const syncBlocked = ui._syncFromDiskFile();
    ui._isSavingHtml = false;
    assert(syncBlocked === false && reloadCalls === 2, "Sync must not reload mid-save while _isSavingHtml is true");

    // 4. Save Overwrite-Conflict Guard (same-user consecutive saves silent; teammate newer updatedAt warns & aborts on Cancel; OK force-saves monotonically; >2MB embedded review tail widening works)
    let diskText = initialDiskHtml;
    let writableCreates = 0;
    let tailSliceCalls = 0;
    const mainHandle = {
      name: "SharedPlant.html",
      async queryPermission() { return "granted"; },
      async requestPermission() { return "granted"; },
      async getFile() {
        const txt = diskText;
        return {
          size: txt.length,
          slice(start, end) {
            if (end === txt.length) tailSliceCalls++;
            const chunk = txt.slice(start, end);
            return { async text() { return chunk; } };
          }
        };
      },
      async createWritable() {
        writableCreates++;
        let buf = "";
        return {
          async write(chunk) { buf += String(chunk); },
          async close() { diskText = buf; },
          async abort() {}
        };
      }
    };
    window.showSaveFilePicker = async () => mainHandle;

    // 4a. Two consecutive saves by same user -> 0 confirm prompts!
    const confirmsBeforeSaves = confirmCalls;
    await ui._saveHtmlWithMarkups({ saveAs: false });
    assert(writableCreates === 1 && confirmCalls === confirmsBeforeSaves, "First Save over unmodified disk file must proceed silently");
    const savedTs1 = ui._loadedDiskReviewUpdatedAt;
    assert(savedTs1 > 0, "_loadedDiskReviewUpdatedAt must update after in-place Save");

    ui._createReviewPinAt({ compId: 1, pointGl: new THREE.Vector3(2, 2, 0) }, { title: "Pin Two", note: "Same user 2nd save" });
    await ui._saveHtmlWithMarkups({ saveAs: false });
    assert(writableCreates === 2 && confirmCalls === confirmsBeforeSaves, "Consecutive Save by same user must proceed silently with 0 prompts");
    const savedTs2 = ui._loadedDiskReviewUpdatedAt;
    assert(savedTs2 > savedTs1, "_loadedDiskReviewUpdatedAt must advance on 2nd Save");

    // 4a2. Large (>2.5 MB) untouched file with empty {} review tag near EOF must finish in a single 2 MB tail read (no redundant widening)
    const untouchedLargeHtml = initialDiskHtml.replace(
      /<script id="p3d-embedded-review-data"[^>]*>[\s\S]*?<\/script>/i,
      "<!--" + "P".repeat(2_600_000) + '--><script id="p3d-embedded-review-data" type="application/json">{}</' + 'script>'
    );
    const savedDiskTmp = diskText;
    diskText = untouchedLargeHtml;
    tailSliceCalls = 0;
    const untouchedOk = await ui._verifyTargetHandleMatchesExport(mainHandle);
    assert(untouchedOk === true && tailSliceCalls === 1, "Untouched large HTML should match {} tag in 1 tail read, got slices=" + tailSliceCalls);
    diskText = savedDiskTmp;

    // 4b. Teammate saves a realistic >2.0 MB review payload (opening tag sits >2.35 MB before EOF, BEFORE uiController.js!) -> MUST widen 2MB -> 8MB and catch conflict!
    const teammateTs = savedTs2 + 5000;
    const teammateReviewJson = JSON.stringify({
      version: 2,
      updatedAt: teammateTs,
      viewpoints: [],
      reviewPins: [{ id: 1, title: "Teammate Heavy Redline Pin", severity: "Clash", author: "Alice", note: "R".repeat(1_950_000), compId: 1, pointGl: [1, 2, 0], redlines: [] }]
    });
    const teammateDiskHtml = diskText.replace(
      /<script id="p3d-embedded-review-data"[^>]*>[\s\S]*?<\/script>/i,
      '<script id="p3d-embedded-review-data" type="application/json">' + teammateReviewJson + "<" + "/script>"
    );
    const distFromEof = teammateDiskHtml.length - teammateDiskHtml.indexOf('<script id="p3d-embedded-review-data"');
    assert(distFromEof > 2 * 1024 * 1024, "Test setup error: review script opening tag must be >2MB from EOF, got " + distFromEof);
    diskText = teammateDiskHtml;
    ui._createReviewPinAt({ compId: 1, pointGl: new THREE.Vector3(3, 2, 0) }, { title: "Conflicting Pin", note: "Should be guarded" });

    confirmResult = false;
    const confirmsBeforeConflict = confirmCalls;
    tailSliceCalls = 0;
    await ui._saveHtmlWithMarkups({ saveAs: false });
    assert(tailSliceCalls >= 2, "Heavy >2MB review payload must widen tail slice beyond 2MB, got slices=" + tailSliceCalls);
    assert(confirmCalls === confirmsBeforeConflict + 1 && confirmMsg.includes("Sync"), "Newer disk updatedAt (>2MB review payload) must trigger Conflict Warning mentioning Sync");
    assert(writableCreates === 2, "Cancelled conflict Save must perform 0 writes");
    assert(diskText === teammateDiskHtml, "Teammate file on disk must remain completely untouched after Cancel");
    assert(saveBtn.title.includes("click Sync first"), "Save tooltip must advise clicking Sync first: " + saveBtn.title);
    assert(ui._isReviewDirty === true, "Dirty flag must stay true after cancelled conflict");
    assert(ui._saveFileHandle === mainHandle, "Conflict cancel should preserve linked file handle");

    // 4c. Force overwrite (OK) under teammate future clock skew (+5 min) -> succeeds with monotonic updatedAt > teammateFutureTs, and next save is silent!
    const futureTs = Date.now() + 300_000;
    diskText = diskText.replace(String(teammateTs), String(futureTs));
    confirmResult = true;
    await ui._saveHtmlWithMarkups({ saveAs: false });
    assert(writableCreates === 3, "Confirmed force overwrite must write to disk");
    assert(ui._loadedDiskReviewUpdatedAt > futureTs, "Force overwrite must emit monotonic updatedAt strictly greater than future disk timestamp");

    const confirmsAfterForce = confirmCalls;
    ui._createReviewPinAt({ compId: 1, pointGl: new THREE.Vector3(3.5, 2, 0) }, { title: "Follow-up Pin", note: "Post-force" });
    await ui._saveHtmlWithMarkups({ saveAs: false });
    assert(writableCreates === 4 && confirmCalls === confirmsAfterForce, "Save after force overwrite must proceed silently");

    // 5. Synchronous zero-transition collapsed panel restore check (prevents 150ms flash & stale canvas width)
    const leftPanelEl = document.getElementById("left-panel");
    leftPanelEl.classList.remove("collapsed");
    document.getElementById("resizer-left")?.classList.remove("hidden");
    void leftPanelEl.offsetWidth;
    sessionStorage.setItem(ui._getSyncViewStorageKey(), JSON.stringify({
      savedAt: Date.now(),
      exportId: ui._getExportIdentity(),
      baseOriginCad: ui.store.baseOriginCad,
      baseMetersPerUnit: ui.store.baseMetersPerUnit,
      leftCollapsed: true,
      rightCollapsed: false,
      theme: "classic"
    }));
    ui._restoreSyncViewStateIfPresent();
    assert(leftPanelEl.getBoundingClientRect().width === 0, "Sync restore must collapse left panel synchronously (0px), got " + leftPanelEl.getBoundingClientRect().width);
    assert(sceneMgr.canvas.parentElement.getBoundingClientRect().width > window.innerWidth - 420, "Viewport canvas width not immediately expanded after collapsed Sync restore");

    document.title = errors.length === 0 ? "PASS_PHASE1" : ("FAIL_PHASE1:" + errors.join(" | "));
  } catch (e) {
    document.title = "FAIL_PHASE1_EX:" + (e && e.stack ? e.stack : e);
  }
})();
</script>
""";
            File.WriteAllText(sharedPath, export1Html.Replace("</body>", phase1Script + "\n</body>"));
            string resPhase1 = await RunHeadlessPageAsync(sharedPath, profileDir);
            Assert.True(resPhase1 == "<title>PASS_PHASE1</title>", resPhase1);

            // === PHASE 2: Real in-tab window.location.reload() on file:/// via Chrome DevTools Protocol ===
            // Opens original V1 file (0 pins) in live headless Chrome, mutates camera/walk/section/color/units/insulation/theme/tabs/panels,
            // overwrites the .html file ON DISK with Teammate's V2 file (Pin #1 + Redline), clicks real #btn-sync-topbar,
            // and verifies Chrome reloads V2 from disk AND restores exact V1 viewing state!
            File.WriteAllText(sharedPath, export1Html);

            string teammatePayload = """{"version":2,"updatedAt":1770000000000,"viewpoints":[],"reviewPins":[{"id":1,"title":"Teammate Clash Pin","severity":"Clash","author":"Engineer1","note":"Raise pipe by 150mm","compId":1,"pointGl":[2,2,0],"cameraState":{"position":[5,5,5],"target":[2,2,0],"fov":45},"colorMode":"original","redlines":[{"id":1,"type":"cloud","color":"#ef4444","thickness":"medium","fontSize":"medium","x1":0.2,"y1":0.2,"x2":0.4,"y2":0.4,"text":""}]}]}""";
            string updatedDiskHtml = export1Html.Replace(
                "<script id=\"p3d-embedded-review-data\" type=\"application/json\">{}</script>",
                $"<script id=\"p3d-embedded-review-data\" type=\"application/json\">{teammatePayload}</script>");

            int debugPort;
            using (var portProbe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0))
            {
                portProbe.Start();
                debugPort = ((System.Net.IPEndPoint)portProbe.LocalEndpoint).Port;
            }

            string cdpProfileDir = Path.Combine(tmpDir, "chrome_cdp_profile");
            var cdpPsi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = browserExe,
                Arguments = $"--headless=new --remote-debugging-port={debugPort} --use-gl=angle --use-angle=swiftshader --enable-unsafe-swiftshader --window-size=1440,900 --allow-file-access-from-files --user-data-dir=\"{cdpProfileDir}\" \"{new Uri(sharedPath).AbsoluteUri}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var cdpProc = System.Diagnostics.Process.Start(cdpPsi)!;
            Task<string> cdpOutTask = cdpProc.StandardOutput.ReadToEndAsync();
            Task<string> cdpErrTask = cdpProc.StandardError.ReadToEndAsync();
            try
            {
                string? wsUrl = null;
                using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(5) };
                for (int attempt = 0; attempt < 60 && wsUrl == null; attempt++)
                {
                    await Task.Delay(150);
                    try
                    {
                        string targetsJson = await http.GetStringAsync($"http://127.0.0.1:{debugPort}/json/list");
                        using var doc = System.Text.Json.JsonDocument.Parse(targetsJson);
                        foreach (var t in doc.RootElement.EnumerateArray())
                        {
                            if (t.TryGetProperty("type", out var tp) && tp.GetString() == "page" &&
                                t.TryGetProperty("webSocketDebuggerUrl", out var wu))
                            {
                                wsUrl = wu.GetString();
                                break;
                            }
                        }
                    }
                    catch { /* Chrome still starting */ }
                }
                Assert.False(string.IsNullOrEmpty(wsUrl), "Failed to attach to headless Chrome DevTools WebSocket.");

                using var ws = new System.Net.WebSockets.ClientWebSocket();
                using var wsCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await ws.ConnectAsync(new Uri(wsUrl!), wsCts.Token);
                int nextCdpId = 1;

                async Task<string> CdpEvalAsync(string expression)
                {
                    int id = nextCdpId++;
                    string payload = System.Text.Json.JsonSerializer.Serialize(new
                    {
                        id,
                        method = "Runtime.evaluate",
                        @params = new { expression, returnByValue = true, awaitPromise = true }
                    });
                    byte[] sendBytes = System.Text.Encoding.UTF8.GetBytes(payload);
                    await ws.SendAsync(sendBytes, System.Net.WebSockets.WebSocketMessageType.Text, true, wsCts.Token);

                    var buf = new byte[64 * 1024];
                    while (true)
                    {
                        using var ms = new MemoryStream();
                        System.Net.WebSockets.WebSocketReceiveResult recv;
                        do
                        {
                            recv = await ws.ReceiveAsync(buf, wsCts.Token);
                            ms.Write(buf, 0, recv.Count);
                        } while (!recv.EndOfMessage);

                        string msg = System.Text.Encoding.UTF8.GetString(ms.ToArray());
                        using var jdoc = System.Text.Json.JsonDocument.Parse(msg);
                        if (jdoc.RootElement.TryGetProperty("id", out var respId) && respId.GetInt32() == id)
                        {
                            if (jdoc.RootElement.TryGetProperty("result", out var resObj) &&
                                resObj.TryGetProperty("result", out var inner) &&
                                inner.TryGetProperty("value", out var valEl))
                            {
                                return valEl.ValueKind == System.Text.Json.JsonValueKind.String
                                    ? (valEl.GetString() ?? "")
                                    : valEl.GetRawText();
                            }
                            return msg;
                        }
                    }
                }

                // Wait for V1 boot completion
                bool v1Ready = false;
                for (int i = 0; i < 100; i++)
                {
                    string ready = await CdpEvalAsync("Boolean(window.P3D && window.P3D.app && document.getElementById('loading-overlay')?.style.display === 'none')");
                    if (ready == "true") { v1Ready = true; break; }
                    await Task.Delay(100);
                }
                Assert.True(v1Ready, "V1 page did not finish booting in headless Chrome.");

                // Set custom V1 viewing state (and mark sentinel to prove real reload occurred!)
                string setupRes = await CdpEvalAsync("""
(() => {
  const { sceneMgr, cameraCtrl, ui } = window.P3D.app;
  if (ui.reviewPins.length !== 0) return "EXPECTED_0_PINS_IN_V1";
  window.__BEFORE_SYNC_RELOAD__ = true;

  cameraCtrl._anim = null;
  cameraCtrl.camera.position.set(13.5, 6.25, -9.5);
  cameraCtrl.target.set(2.0, 2.0, 0.0);
  cameraCtrl._syncSphericalFromCamera();
  cameraCtrl._applyOrbitToCamera();
  cameraCtrl._syncWalkFromCamera();
  cameraCtrl.setMode("walk");
  cameraCtrl.setWalkSpeed(16.25);

  sceneMgr.sectionEnabled = true;
  sceneMgr.sectionMode = "box";
  sceneMgr.sectionBoxCenter.set(2.0, 2.0, 0.0);
  sceneMgr.sectionBoxHalfSize.set(1.1, 0.75, 0.85);
  sceneMgr.syncSectionBoxMinMaxFromTransform();
  sceneMgr.updateClippingPlanes();
  ui._syncSectionUIFromScene(false);

  const colorSel = document.getElementById("select-color-by");
  colorSel.value = "spec";
  colorSel.dispatchEvent(new Event("change"));
  const unitSel = document.getElementById("select-units");
  unitSel.value = "m";
  unitSel.dispatchEvent(new Event("change"));
  const insSel = document.getElementById("select-insulation-mode");
  insSel.value = "solid";
  insSel.dispatchEvent(new Event("change"));
  document.getElementById("btn-theme-toggle").click();
  document.querySelector('.tab-btn[data-target="tab-models"]').click();
  document.querySelector('.tab-btn[data-target="tab-section"]').click();
  document.getElementById("btn-toggle-left").click();
  return "SETUP_OK";
})()
""");
                Assert.Equal("SETUP_OK", setupRes);

                // Simulate Teammate saving V2 (with Pin #1 + Redline) onto the shared folder ON DISK!
                File.WriteAllText(sharedPath, updatedDiskHtml);

                // Click REAL #btn-sync-topbar -> triggers real window.location.reload() from disk!
                await CdpEvalAsync("document.getElementById('btn-sync-topbar').click(); 'CLICKED'");

                // Wait until the real reload finishes and V2 boots cleanly (sentinel cleared!)
                bool v2Ready = false;
                for (int i = 0; i < 120; i++)
                {
                    await Task.Delay(100);
                    try
                    {
                        string ready = await CdpEvalAsync("Boolean(!window.__BEFORE_SYNC_RELOAD__ && window.P3D && window.P3D.app && document.getElementById('loading-overlay')?.style.display === 'none')");
                        if (ready == "true") { v2Ready = true; break; }
                    }
                    catch { /* Execution context momentarily torn down during reload */ }
                }
                Assert.True(v2Ready, "V2 page did not finish reloading after clicking real Sync button.");

                // Verify V2 loaded Teammate's Pin #1 + Redline AND restored exact V1 Camera/Walk/Section/Color/Units/Insulation/Theme/Tabs/Panels!
                string verifyPhase2 = await CdpEvalAsync("""
(() => {
  const { sceneMgr, cameraCtrl, ui } = window.P3D.app;
  const errors = [];
  const assert = (cond, msg) => { if (!cond) errors.push(msg); };

  assert(sessionStorage.getItem(ui._getSyncViewStorageKey()) === null, "Sync snapshot must be one-shot deleted on restore");
  assert(ui.reviewPins.length === 1 && ui.reviewPins[0].title === "Teammate Clash Pin", "Teammate pin not loaded from disk after Sync reload");
  assert(ui.reviewPins[0].redlines.length === 1, "Teammate pin redline missing after Sync reload");
  assert(ui._loadedDiskReviewUpdatedAt === 1770000000000, "_loadedDiskReviewUpdatedAt mismatch: " + ui._loadedDiskReviewUpdatedAt);
  assert(ui.redlineOverlayVisible === false, "Foreign pin redline overlay must NOT hijack preserved Sync camera view");

  assert(cameraCtrl._anim === null, "Sync camera restore must cancel initial fitToBounds animation");
  const pos = cameraCtrl.camera.position;
  assert(Math.abs(pos.x - 13.5) < 1e-3 && Math.abs(pos.y - 6.25) < 1e-3 && Math.abs(pos.z - (-9.5)) < 1e-3, "Camera position not restored: " + pos.toArray());
  assert(cameraCtrl.mode === "walk", "Walk mode not restored: " + cameraCtrl.mode);
  assert(Math.abs(cameraCtrl.walkSpeed - 16.25) < 1e-3, "Walk speed not restored: " + cameraCtrl.walkSpeed);
  assert(document.getElementById("walk-hud").classList.contains("visible"), "Walk HUD must be visible in walk mode");

  assert(sceneMgr.sectionEnabled === true && sceneMgr.sectionMode === "box", "Section Box enabled/mode not restored");
  assert(Math.abs(sceneMgr.sectionBoxHalfSize.x - 1.1) < 1e-3 && Math.abs(sceneMgr.sectionBoxHalfSize.y - 0.75) < 1e-3, "Section Box bounds not restored");
  assert(sceneMgr.colorMode === "spec" && document.getElementById("select-color-by").value === "spec", "Color By not restored");
  assert(ui.displayUnit === "m" && document.getElementById("select-units").value === "m", "Units not restored");
  assert(sceneMgr.insulationMode === "solid" && document.getElementById("select-insulation-mode").value === "solid", "Insulation mode not restored");
  assert(document.documentElement.getAttribute("data-theme") === "dark", "Dark theme not restored");
  assert(document.querySelector('.tab-btn.active[data-group="left"]')?.dataset.target === "tab-models", "Left tab not restored");
  assert(document.querySelector('.tab-btn.active[data-group="right"]')?.dataset.target === "tab-section", "Right tab not restored");
  assert(document.getElementById("left-panel").classList.contains("collapsed") === true, "Left collapsed panel state not restored");
  assert(document.getElementById("left-panel").getBoundingClientRect().width === 0, "Left collapsed panel must be 0px wide after Sync");
  assert(sceneMgr.canvas.parentElement.getBoundingClientRect().width > window.innerWidth - 420, "Canvas width did not expand for collapsed left panel after Sync");

  const syncBtn = document.getElementById("btn-sync-topbar");
  assert(syncBtn.textContent === "Synced ✓" && syncBtn.classList.contains("synced"), "Expected Synced ✓ transient badge, got " + syncBtn.textContent);
  const savedClone = ui._buildCleanSaveableHtml(ui._buildReviewSessionPayload(1));
  const savedDoc = new DOMParser().parseFromString(savedClone, "text/html");
  const savedSyncBtn = savedDoc.getElementById("btn-sync-topbar");
  assert(savedSyncBtn && savedSyncBtn.textContent === "Sync" && !savedSyncBtn.classList.contains("synced"), "Saved HTML clone must scrub transient Synced ✓ badge");

  return errors.length === 0 ? "PASS_PHASE2" : ("FAIL_PHASE2:" + errors.join(" | "));
})()
""");
                Assert.True(verifyPhase2 == "PASS_PHASE2", verifyPhase2);
            }
            finally
            {
                try { if (!cdpProc.HasExited) cdpProc.Kill(entireProcessTree: true); } catch { /* ignore */ }
                try { await Task.WhenAll(cdpOutTask, cdpErrTask).WaitAsync(TimeSpan.FromSeconds(5)); } catch { /* ignore */ }
            }

            // === PHASE 3: Re-export with SHIFTED origin (falls back to Fit All + shows "New Model") & Expired >60s TTL snapshot ignored ===
            HtmlPackager.Export(BuildScene(originX: 500_000, originY: 250_000, originZ: 10_000), new ExportOptions
            {
                Mode = OutputMode.SingleHtml,
                OutputPath = sharedPath,
                ModelTitle = "SharedFolder Shifted Reexport"
            });
            string shiftedHtml = File.ReadAllText(sharedPath);

            string phase3Seed = """
<script>
(function() {
  function fnv1a32(str, seed) {
    let h = seed >>> 0;
    for (let i = 0; i < str.length; i++) { h ^= str.charCodeAt(i); h = Math.imul(h, 16777619) >>> 0; }
    return h.toString(16).padStart(8, "0");
  }
  const pathNorm = decodeURIComponent(window.location.pathname || "").replace(/\\/g, "/").toLowerCase();
  const key = "p3d_sync_view_v1_" + fnv1a32(pathNorm, 2166136261) + "_" + fnv1a32(pathNorm, 3735928559);
  sessionStorage.setItem(key, JSON.stringify({
    savedAt: Date.now(),
    exportId: "00000000000000000000000000000000",
    baseOriginCad: [0, 0, 2000],
    camera: { position: [999, 999, 999], target: [900, 900, 900], fov: 45 },
    cameraMode: "orbit",
    sectionState: { enabled: true, mode: "box", boxCenter: [900, 900, 900], boxHalfSize: [1, 1, 1], boxQuat: [0, 0, 0, 1], activePlaneIndex: 0, planes: [] },
    colorMode: "category",
    theme: "dark"
  }));
})();
</script>
""";
            string phase3Verify = """
<script>
(async function runPhase3() {
  for (let tick = 0; tick < 200; tick++) {
    await new Promise(r => setTimeout(r, 15));
    const app = window.P3D && window.P3D.app;
    const overlay = document.getElementById("loading-overlay");
    if (app && overlay && overlay.style.display === "none") break;
  }
  const app = window.P3D && window.P3D.app;
  if (!app) { document.title = "NO_APP"; return; }
  const errors = [];
  const assert = (cond, msg) => { if (!cond) errors.push(msg); };
  const { sceneMgr, cameraCtrl, ui } = app;

  // Shifted origin + different exportId: MUST keep Fit All (camera NOT at [999,999,999]), keep section off, restore display settings, show "New Model"
  assert(Math.abs(cameraCtrl.camera.position.x - 999) > 10, "Shifted origin re-export wrongly applied stale camera coordinates!");
  assert(sceneMgr.sectionEnabled === false, "Shifted origin re-export wrongly applied stale section box!");
  assert(sceneMgr.colorMode === "category" && document.documentElement.getAttribute("data-theme") === "dark", "Display settings should still restore on New Model");
  const syncBtn = document.getElementById("btn-sync-topbar");
  assert(syncBtn.textContent === "New Model" && syncBtn.classList.contains("synced"), "Expected New Model badge, got " + syncBtn.textContent);

  // Expired TTL (>60s old) snapshot MUST be ignored and deleted
  sessionStorage.setItem(ui._getSyncViewStorageKey(), JSON.stringify({
    savedAt: Date.now() - 120_000,
    exportId: ui._getExportIdentity(),
    baseOriginCad: ui.store.baseOriginCad,
    theme: "classic",
    colorMode: "original"
  }));
  const restoredExpired = ui._restoreSyncViewStateIfPresent();
  assert(restoredExpired === false, "Expired (>60s) sync snapshot must be ignored");
  assert(sessionStorage.getItem(ui._getSyncViewStorageKey()) === null, "Expired sync snapshot must be deleted");
  assert(document.documentElement.getAttribute("data-theme") === "dark", "Expired snapshot must not alter active theme");

  document.title = errors.length === 0 ? "PASS_PHASE3" : ("FAIL_PHASE3:" + errors.join(" | "));
})();
</script>
""";
            File.WriteAllText(sharedPath, shiftedHtml.Replace("<head>", "<head>\n" + phase3Seed).Replace("</body>", phase3Verify + "\n</body>"));
            string resPhase3 = await RunHeadlessPageAsync(sharedPath, profileDir);
            Assert.True(resPhase3 == "<title>PASS_PHASE3</title>", resPhase3);

            // === PHASE 4: Real CDP in-tab Sync reload for ChunkedFolder (index.html + chunks/) + Section Planes (6) mode + racing draft ignored ===
            string chunkDir = Path.Combine(tmpDir, "SharedChunked");
            var chunkExport = HtmlPackager.Export(BuildScene(), new ExportOptions
            {
                Mode = OutputMode.ChunkedFolder,
                OutputPath = chunkDir,
                ModelTitle = "SharedChunked Planes Sync"
            });
            string chunkIndexHtml = File.ReadAllText(chunkExport.MainOutputPath);
            string chunkTeammatePayload = """{"version":2,"updatedAt":1770000123000,"viewpoints":[{"id":10,"name":"Deck Check","camera":{"position":[4,4,4],"target":[2,2,0],"fov":45},"colorMode":"original","redlines":[]}],"reviewPins":[{"id":2,"title":"Chunked Plane Pin","severity":"Warning","author":"Bob","note":"Check valve clearance","compId":1,"pointGl":[2,2,0],"cameraState":{"position":[5,5,5],"target":[2,2,0],"fov":45},"colorMode":"original","redlines":[]}]}""";
            string chunkUpdatedHtml = chunkIndexHtml.Replace(
                "<script id=\"p3d-embedded-review-data\" type=\"application/json\">{}</script>",
                $"<script id=\"p3d-embedded-review-data\" type=\"application/json\">{chunkTeammatePayload}</script>");

            int chunkDebugPort;
            using (var portProbe2 = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0))
            {
                portProbe2.Start();
                chunkDebugPort = ((System.Net.IPEndPoint)portProbe2.LocalEndpoint).Port;
            }

            string cdpChunkProfile = Path.Combine(tmpDir, "chrome_cdp_chunk_profile");
            var cdpChunkPsi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = browserExe,
                Arguments = $"--headless=new --remote-debugging-port={chunkDebugPort} --use-gl=angle --use-angle=swiftshader --enable-unsafe-swiftshader --window-size=1440,900 --allow-file-access-from-files --user-data-dir=\"{cdpChunkProfile}\" \"{new Uri(chunkExport.MainOutputPath).AbsoluteUri}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var cdpChunkProc = System.Diagnostics.Process.Start(cdpChunkPsi)!;
            Task<string> cdpChunkOut = cdpChunkProc.StandardOutput.ReadToEndAsync();
            Task<string> cdpChunkErr = cdpChunkProc.StandardError.ReadToEndAsync();
            try
            {
                string? wsUrl2 = null;
                using var http2 = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(5) };
                for (int attempt = 0; attempt < 60 && wsUrl2 == null; attempt++)
                {
                    await Task.Delay(150);
                    try
                    {
                        string targetsJson = await http2.GetStringAsync($"http://127.0.0.1:{chunkDebugPort}/json/list");
                        using var doc = System.Text.Json.JsonDocument.Parse(targetsJson);
                        foreach (var t in doc.RootElement.EnumerateArray())
                        {
                            if (t.TryGetProperty("type", out var tp) && tp.GetString() == "page" &&
                                t.TryGetProperty("webSocketDebuggerUrl", out var wu))
                            {
                                wsUrl2 = wu.GetString();
                                break;
                            }
                        }
                    }
                    catch { /* Chrome still starting */ }
                }
                Assert.False(string.IsNullOrEmpty(wsUrl2), "Failed to attach to headless Chrome CDP for Phase 4 ChunkedFolder.");

                using var ws2 = new System.Net.WebSockets.ClientWebSocket();
                using var wsCts2 = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await ws2.ConnectAsync(new Uri(wsUrl2!), wsCts2.Token);
                int nextId2 = 1;

                async Task<string> CdpEval2Async(string expression)
                {
                    int id = nextId2++;
                    string payload = System.Text.Json.JsonSerializer.Serialize(new
                    {
                        id,
                        method = "Runtime.evaluate",
                        @params = new { expression, returnByValue = true, awaitPromise = true }
                    });
                    byte[] sendBytes = System.Text.Encoding.UTF8.GetBytes(payload);
                    await ws2.SendAsync(sendBytes, System.Net.WebSockets.WebSocketMessageType.Text, true, wsCts2.Token);

                    var buf = new byte[64 * 1024];
                    while (true)
                    {
                        using var ms = new MemoryStream();
                        System.Net.WebSockets.WebSocketReceiveResult recv;
                        do
                        {
                            recv = await ws2.ReceiveAsync(buf, wsCts2.Token);
                            ms.Write(buf, 0, recv.Count);
                        } while (!recv.EndOfMessage);

                        string msg = System.Text.Encoding.UTF8.GetString(ms.ToArray());
                        using var jdoc = System.Text.Json.JsonDocument.Parse(msg);
                        if (jdoc.RootElement.TryGetProperty("id", out var respId) && respId.GetInt32() == id)
                        {
                            if (jdoc.RootElement.TryGetProperty("result", out var resObj) &&
                                resObj.TryGetProperty("result", out var inner) &&
                                inner.TryGetProperty("value", out var valEl))
                            {
                                return valEl.ValueKind == System.Text.Json.JsonValueKind.String
                                    ? (valEl.GetString() ?? "")
                                    : valEl.GetRawText();
                            }
                            return msg;
                        }
                    }
                }

                bool chunkV1Ready = false;
                for (int i = 0; i < 100; i++)
                {
                    string ready = await CdpEval2Async("Boolean(window.P3D && window.P3D.app && document.getElementById('loading-overlay')?.style.display === 'none')");
                    if (ready == "true") { chunkV1Ready = true; break; }
                    await Task.Delay(100);
                }
                Assert.True(chunkV1Ready, "ChunkedFolder V1 did not finish booting.");

                string chunkSetupRes = await CdpEval2Async("""
(() => {
  const { sceneMgr, sectionGizmo, ui } = window.P3D.app;
  if (window.__P3D_BOOT__?.mode !== "chunked") return "EXPECTED_CHUNKED_MODE";
  window.__BEFORE_CHUNK_SYNC__ = true;

  sceneMgr.sectionEnabled = true;
  sceneMgr.sectionMode = "planes";
  sceneMgr.sectionPlanes[0].enabled = true;
  sceneMgr.sectionPlanes[0].origin.set(1.5, 2.0, 0.0);
  sceneMgr.sectionPlanes[0].normal.set(0, -1, 0);
  sceneMgr.sectionPlanes[0].alignment = "Top";
  sceneMgr.sectionPlanes[2].enabled = true;
  sceneMgr.sectionPlanes[2].origin.set(2.5, 1.25, -0.5);
  sceneMgr.sectionPlanes[2].normal.set(0.6, 0.8, 0).normalize();
  sceneMgr.sectionPlanes[2].alignment = "Custom";
  sceneMgr.activeSectionPlaneIndex = 2;
  sceneMgr.sectionShowGizmo = false;
  sceneMgr.updateClippingPlanes();
  sectionGizmo.setGizmoMode("rotate");
  ui._syncSectionUIFromScene(false);
  return "CHUNK_SETUP_OK";
})()
""");
                Assert.Equal("CHUNK_SETUP_OK", chunkSetupRes);

                // Write teammate's updated ChunkedFolder index.html to disk and click real Sync
                File.WriteAllText(chunkExport.MainOutputPath, chunkUpdatedHtml);
                await CdpEval2Async("document.getElementById('btn-sync-topbar').click(); 'CLICKED'");

                bool chunkV2Ready = false;
                for (int i = 0; i < 120; i++)
                {
                    await Task.Delay(100);
                    try
                    {
                        string ready = await CdpEval2Async("Boolean(!window.__BEFORE_CHUNK_SYNC__ && window.P3D && window.P3D.app && document.getElementById('loading-overlay')?.style.display === 'none')");
                        if (ready == "true") { chunkV2Ready = true; break; }
                    }
                    catch { /* Execution context reloading */ }
                }
                Assert.True(chunkV2Ready, "ChunkedFolder V2 did not finish reloading after Sync.");

                string verifyPhase4 = await CdpEval2Async("""
(() => {
  const { store, sceneMgr, sectionGizmo, ui } = window.P3D.app;
  const errors = [];
  const assert = (cond, msg) => { if (!cond) errors.push(msg); };

  assert(window.__P3D_BOOT__?.mode === "chunked", "Expected chunked mode after Sync reload");
  assert(store.components.length >= 2, "External chunks did not reload after Sync: comps=" + store.components.length);
  assert(ui.reviewPins.length === 1 && ui.reviewPins[0].title === "Chunked Plane Pin", "Teammate pin missing after ChunkedFolder Sync");
  assert(ui.viewpoints.length === 1 && ui.viewpoints[0].name === "Deck Check", "Teammate viewpoint missing after ChunkedFolder Sync");

  assert(sceneMgr.sectionEnabled === true && sceneMgr.sectionMode === "planes", "Section Planes (6) mode not restored");
  assert(sceneMgr.sharedUniforms.uClipCount.value === 2, "Expected 2 active WebGL clipping planes, got " + sceneMgr.sharedUniforms.uClipCount.value);
  assert(sceneMgr.activeSectionPlaneIndex === 2, "Active section plane index not restored: " + sceneMgr.activeSectionPlaneIndex);
  const p2 = sceneMgr.sectionPlanes[2];
  assert(p2.enabled === true && Math.abs(p2.origin.x - 2.5) < 1e-3 && Math.abs(p2.normal.x - 0.6) < 1e-3 && Math.abs(p2.normal.y - 0.8) < 1e-3, "Plane 2 custom transform not restored");
  assert(sceneMgr.sectionShowGizmo === false && document.getElementById("cb-section-gizmo").checked === false, "sectionShowGizmo=false not restored");
  assert(sectionGizmo.gizmoMode === "rotate" && document.getElementById("btn-sec-gizmo-rotate").classList.contains("active"), "sectionGizmoMode=rotate not restored");
  assert(document.getElementById("btn-sec-mode-planes").classList.contains("active"), "Planes mode button not active");
  assert(document.getElementById("btn-tool-section").classList.contains("active"), "Bottom Section toolbar button not active");

  // Also confirm restorePersistedReviewSession({ preserveViewForSync: true }) ignores racing localStorage drafts
  const rKey = ui._computeReviewStorageKey();
  localStorage.setItem(rKey, JSON.stringify({ updatedAt: 9999999999999, viewpoints: [], reviewPins: [{ id: 99, title: "RACING_DRAFT", pointGl: [0,0,0], redlines: [] }] }));
  ui.restorePersistedReviewSession({ preserveViewForSync: true });
  assert(ui.reviewPins.length === 1 && ui.reviewPins[0].title === "Chunked Plane Pin", "preserveViewForSync must ignore racing localStorage draft and keep disk payload");
  assert(localStorage.getItem(rKey) === null, "preserveViewForSync must remove racing localStorage draft");

  return errors.length === 0 ? "PASS_PHASE4" : ("FAIL_PHASE4:" + errors.join(" | "));
})()
""");
                Assert.True(verifyPhase4 == "PASS_PHASE4", verifyPhase4);
            }
            finally
            {
                try { if (!cdpChunkProc.HasExited) cdpChunkProc.Kill(entireProcessTree: true); } catch { /* ignore */ }
                try { await Task.WhenAll(cdpChunkOut, cdpChunkErr).WaitAsync(TimeSpan.FromSeconds(5)); } catch { /* ignore */ }
            }
        }
        finally
        {
            try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public async Task ViewerHtml_RunsEndToEndInHeadlessBrowser_ForNavisworksSectioningSuite_AndMockDesktopBridge()
    {
        string? browserExe = new[]
        {
            @"C:\Program Files\Google\Chrome\Application\chrome.exe",
            @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
            @"C:\Program Files\Microsoft\Edge\Application\msedge.exe"
        }.FirstOrDefault(File.Exists);

        if (browserExe == null)
            return;

        static RawSceneData BuildNavisworksTestScene()
        {
            var raw = new RawSceneData
            {
                ModelTitle = "Navisworks Section E2E Plant",
                SourceUnit = DrawingUnit.Millimeters,
                MetersPerUnit = 0.001
            };

            // Horizontal main pipe along X at Z=3000mm
            raw.Components.Add(new ComponentRecord
            {
                CompId = 1,
                Category = "Piping",
                LineNumber = "300-P-101",
                Size = "250",
                Spec = "CS150",
                PartType = "Pipe",
                Tag = "P-3001"
            });
            raw.Pipes.Add(new ParametricPipeRecord
            {
                CompId = 1,
                StartCad = new Vec3d(0, 0, 3000),
                EndCad = new Vec3d(8000, 0, 3000),
                OuterRadiusCad = 136.5,
                InsulationRadiusCad = 186.5
            });

            // Skewed 3-4-5 riser pipe for Align to Line
            raw.Components.Add(new ComponentRecord
            {
                CompId = 2,
                Category = "Piping",
                LineNumber = "300-P-102",
                Size = "150",
                Spec = "CS150",
                PartType = "Pipe",
                Tag = "P-3002"
            });
            raw.Pipes.Add(new ParametricPipeRecord
            {
                CompId = 2,
                StartCad = new Vec3d(1000, 1000, 1000),
                EndCad = new Vec3d(4000, 1000, 5000),
                OuterRadiusCad = 84.15
            });

            // Vertical vessel box mesh for cut interior shading
            raw.Components.Add(new ComponentRecord
            {
                CompId = 3,
                Category = "Equipment",
                PartType = "Vessel",
                Tag = "V-101"
            });
            raw.PartGeometries.Add(new CandidatePartGeometry
            {
                CompId = 3,
                MeshCad = CreateBoxMesh(2000f, 2000f, 6000f),
                TransformCadRowMajor4x4 = new double[]
                {
                    1, 0, 0, 4000,
                    0, 1, 0, 2000,
                    0, 0, 1, 3000,
                    0, 0, 0, 1
                }
            });

            return raw;
        }

        async Task<string> RunHeadlessPageAsync(string htmlPath, string profileDir, int width = 1440, int height = 900)
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = browserExe,
                Arguments = $"--headless=new --use-gl=angle --use-angle=swiftshader --enable-unsafe-swiftshader --window-size={width},{height} --allow-file-access-from-files --user-data-dir=\"{profileDir}\" --virtual-time-budget=15000 --dump-dom \"{new Uri(htmlPath).AbsoluteUri}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = System.Diagnostics.Process.Start(psi)!;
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
            }
            string domOut = await outTask;
            string errOut = await errTask;
            int titleStart = domOut.IndexOf("<title>", StringComparison.OrdinalIgnoreCase);
            int titleEnd = titleStart >= 0 ? domOut.IndexOf("</title>", titleStart, StringComparison.OrdinalIgnoreCase) : -1;
            return (titleStart >= 0 && titleEnd > titleStart)
                ? domOut[titleStart..(titleEnd + 8)]
                : $"NO_TITLE (len={domOut.Length}, err={errOut})";
        }

        string tmpDir = Path.Combine(Path.GetTempPath(), $"p3d_navis_desktop_e2e_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            string navisHtmlPath = Path.Combine(tmpDir, "navis_section_e2e.html");
            string profile1 = Path.Combine(tmpDir, "chrome_profile_navis");

            HtmlPackager.Export(BuildNavisworksTestScene(), new ExportOptions
            {
                Mode = OutputMode.SingleHtml,
                OutputPath = navisHtmlPath,
                ModelTitle = "Navisworks Section E2E Plant"
            });
            string rawSingleHtml = File.ReadAllText(navisHtmlPath);

            // === PART 1: Full Navisworks Sectioning Suite E2E (Scale gizmo, W/D/H, XY/YZ/XZ planar drag, Link Planes move & pivot rotate, Offset Slider, 3D click-to-select plane, Align to Line, Cut Tint, Drag HUD, Save View, Clean Boot, Zero Layout Overflow) ===
            string part1Script = """
<script>
window.addEventListener("error", (ev) => { document.title = "ERR:" + (ev.message || ev); });
window.addEventListener("unhandledrejection", (ev) => { document.title = "REJ:" + (ev.reason && ev.reason.message ? ev.reason.message : ev.reason); });
(async function runNavisworksSectionE2E() {
  for (let tick = 0; tick < 200; tick++) {
    await new Promise(r => setTimeout(r, 15));
    const app = window.P3D && window.P3D.app;
    const overlay = document.getElementById("loading-overlay");
    if (app && overlay && overlay.style.display === "none") break;
  }
  const app = window.P3D && window.P3D.app;
  if (!app) { document.title = "NO_APP"; return; }

  const errors = [];
  const assert = (cond, msg) => { if (!cond) errors.push(msg); };
  const near = (a, b, tol = 1e-3) => Math.abs(a - b) <= tol;

  try {
    const { sceneMgr, sectionGizmo, picker, ui } = app;
    ui.displayUnit = "m";
    document.querySelector('.tab-btn[data-target="tab-section"]').click();
    const hud = document.getElementById("section-gizmo-hud");

    // 1. Cut Interior Tint shader uniform & checkbox toggle
    const cbCutTint = document.getElementById("cb-section-cut-tint");
    assert(cbCutTint && cbCutTint.checked === true, "cb-section-cut-tint must default checked");
    assert(sceneMgr.sectionCutTint === true && sceneMgr.sharedUniforms.uSectionCutTint.value === 1.0, "uSectionCutTint must default 1.0");
    cbCutTint.checked = false;
    cbCutTint.dispatchEvent(new Event("change"));
    assert(sceneMgr.sectionCutTint === false && sceneMgr.sharedUniforms.uSectionCutTint.value === 0.0, "uSectionCutTint did not turn off");
    cbCutTint.checked = true;
    cbCutTint.dispatchEvent(new Event("change"));
    assert(sceneMgr.sectionCutTint === true && sceneMgr.sharedUniforms.uSectionCutTint.value === 1.0, "uSectionCutTint did not turn back on");

    // 2. Box Mode: Scale Gizmo (axis cube + uniform center cube) + Live Drag HUD + W/D/H inputs on rotated box
    document.getElementById("btn-sec-mode-box").click();
    sceneMgr.sectionBoxCenter.set(4, 3, -1);
    sceneMgr.sectionBoxHalfSize.set(3, 2, 2.5);
    sceneMgr.sectionBoxQuaternion.identity();
    sceneMgr.updateClippingPlanes();
    ui._syncSectionUIFromScene(false);

    document.getElementById("btn-sec-gizmo-scale").click();
    assert(sectionGizmo.gizmoMode === "scale", "Scale gizmo mode not activated");
    assert(sectionGizmo.boxScaleGroup.visible === true, "boxScaleGroup must be visible in scale mode");
    assert(sectionGizmo.boxScaleHandles.length === 4, "Expected 4 scale handles (uniform + X/Y/Z), got " + sectionGizmo.boxScaleHandles.length);

    // 2a. Simulate scale-x axis drag -> symmetric half-size change + live Drag HUD visible, then cleared on mouseup
    const scaleXHandle = sectionGizmo.boxScaleHandles.find(h => h.id === "scale-x");
    assert(!!scaleXHandle, "Missing scale-x handle");
    sectionGizmo._dragState = {
      type: "linear",
      handle: scaleXHandle,
      origin: sceneMgr.sectionBoxCenter.clone(),
      worldAxis: new THREE.Vector3(1, 0, 0),
      maxRange: 500,
      startParam: null,
      screenAxis: { x: 1, y: 0, metersPerPx: 0.02 },
      startClientX: 500,
      startClientY: 400,
      startBoxCenter: sceneMgr.sectionBoxCenter.clone(),
      startBoxHalfSize: sceneMgr.sectionBoxHalfSize.clone(),
      startPlaneOrigin: new THREE.Vector3(),
      startPlanes: sectionGizmo._snapshotSectionPlanes()
    };
    sectionGizmo._onDragMove({ clientX: 550, clientY: 400, shiftKey: false }); // +50px * 0.02 = +1.0m half-size
    assert(near(sceneMgr.sectionBoxHalfSize.x, 4.0, 1e-3), "scale-x half-size expected 4.0, got " + sceneMgr.sectionBoxHalfSize.x);
    assert(near(sceneMgr.sectionBoxCenter.x, 4.0, 1e-3), "scale-x must preserve box center X");
    assert(hud.style.display === "block" && hud.textContent.includes("Scale Section Box") && hud.textContent.includes("Size:"), "Live Drag HUD missing scale readout: " + hud.textContent);

    // Shift-snap during scale-x (0.1m snap)
    sectionGizmo._onDragMove({ clientX: 513, clientY: 400, shiftKey: true }); // +0.26 -> snapped to 3.3
    assert(near(sceneMgr.sectionBoxHalfSize.x, 3.3, 1e-3) && hud.textContent.includes("Snap"), "scale-x Shift 0.1m snap failed: " + sceneMgr.sectionBoxHalfSize.x);
    window.dispatchEvent(new MouseEvent("mouseup"));
    assert(hud.style.display === "none", "Drag HUD did not hide on mouseup");

    // 2b. Simulate scale-uniform center cube drag -> proportional 3-axis scale
    const uniformHandle = sectionGizmo.boxScaleHandles.find(h => h.id === "scale-uniform");
    assert(!!uniformHandle, "Missing scale-uniform handle");
    sceneMgr.sectionBoxHalfSize.set(2, 1, 3);
    sectionGizmo._dragState = {
      type: "scale-uniform",
      handle: uniformHandle,
      origin: sceneMgr.sectionBoxCenter.clone(),
      startClientX: 500,
      startClientY: 400,
      startBoxHalfSize: sceneMgr.sectionBoxHalfSize.clone()
    };
    sectionGizmo._onDragMove({ clientX: 600, clientY: 400, shiftKey: false }); // factor = 1 + 100*0.005 = 1.5
    assert(near(sceneMgr.sectionBoxHalfSize.x, 3.0) && near(sceneMgr.sectionBoxHalfSize.y, 1.5) && near(sceneMgr.sectionBoxHalfSize.z, 4.5), "Uniform scale ratios wrong: " + sceneMgr.sectionBoxHalfSize.toArray());
    assert(hud.style.display === "block" && hud.textContent.includes("Uniform Scale Box"), "Uniform scale HUD wrong: " + hud.textContent);
    window.dispatchEvent(new MouseEvent("mouseup"));

    // 2c. Box Size (W x D x H) numeric inputs preserve rotation & center
    const rzEl = document.getElementById("num-box-rz");
    rzEl.value = "30";
    rzEl.dispatchEvent(new Event("change"));
    const rotQuatBefore = sceneMgr.sectionBoxQuaternion.clone();
    const centerBefore = sceneMgr.sectionBoxCenter.clone();
    document.getElementById("num-box-sx").value = "10";
    document.getElementById("num-box-sy").value = "6";
    document.getElementById("num-box-sz").value = "4";
    document.getElementById("num-box-sx").dispatchEvent(new Event("change"));
    assert(near(sceneMgr.sectionBoxHalfSize.x, 5.0) && near(sceneMgr.sectionBoxHalfSize.z, 3.0) && near(sceneMgr.sectionBoxHalfSize.y, 2.0), "Box WxDxH half-sizes wrong: " + sceneMgr.sectionBoxHalfSize.toArray());
    assert(sceneMgr.sectionBoxCenter.distanceTo(centerBefore) < 1e-4, "Box Size edit moved box center");
    assert(Math.abs(sceneMgr.sectionBoxQuaternion.dot(rotQuatBefore)) > 0.9999, "Box Size edit reset box rotation!");

    // 3. XY / YZ / XZ Planar Drag Squares in Move mode
    document.getElementById("btn-box-reset-rot").click();
    document.getElementById("btn-sec-gizmo-move").click();
    assert(sectionGizmo.boxMoveGroup.visible === true, "boxMoveGroup not visible");
    assert(sectionGizmo.boxMovePlaneHandles.length === 3, "Expected 3 planar drag handles (XY/YZ/XZ)");
    const xyHandle = sectionGizmo.boxMovePlaneHandles.find(h => h.id === "move-xy");
    assert(!!xyHandle, "Missing move-xy planar square handle");
    const boxCenterPrePlanar = sceneMgr.sectionBoxCenter.clone();
    sectionGizmo._dragState = {
      type: "planar",
      handle: xyHandle,
      origin: boxCenterPrePlanar.clone(),
      worldAxisA: new THREE.Vector3(1, 0, 0),
      worldAxisB: new THREE.Vector3(0, 0, -1),
      worldNormal: new THREE.Vector3(0, 1, 0),
      dragPlane: new THREE.Plane().setFromNormalAndCoplanarPoint(new THREE.Vector3(0, 1, 0), boxCenterPrePlanar),
      maxRange: 500,
      startHit: null,
      screenAxisA: { x: 1, y: 0, metersPerPx: 0.05 },
      screenAxisB: { x: 0, y: -1, metersPerPx: 0.05 },
      startClientX: 500,
      startClientY: 400,
      startBoxCenter: boxCenterPrePlanar.clone(),
      startPlanes: sectionGizmo._snapshotSectionPlanes()
    };
    sectionGizmo._onDragMove({ clientX: 540, clientY: 380, shiftKey: false }); // dA = +2.0m (+X), dB = +1.0m (-Z)
    assert(near(sceneMgr.sectionBoxCenter.x, boxCenterPrePlanar.x + 2.0, 1e-3), "Planar XY X delta wrong");
    assert(near(sceneMgr.sectionBoxCenter.z, boxCenterPrePlanar.z - 1.0, 1e-3), "Planar XY Z(Northing) delta wrong");
    assert(near(sceneMgr.sectionBoxCenter.y, boxCenterPrePlanar.y, 1e-4), "Planar XY should not alter EL (Y)");
    assert(hud.style.display === "block" && hud.textContent.includes("Planar Move Box"), "Planar Move HUD missing: " + hud.textContent);
    window.dispatchEvent(new MouseEvent("mouseup"));

    // Verify Box Mode Section tab layout zero overflow at 1440x900
    const checkInsideCard = (id) => {
      const el = document.getElementById(id);
      const card = el && el.closest(".info-card");
      assert(!!el && !!card, "Missing element/card: " + id);
      if (el && card) {
        const er = el.getBoundingClientRect();
        const cr = card.getBoundingClientRect();
        assert(er.right <= cr.right - 0.5, id + " overflows card right edge: " + er.right.toFixed(1) + " > " + cr.right.toFixed(1));
      }
    };
    ["btn-sec-gizmo-scale", "btn-sec-align-line", "btn-sec-save-vp", "btn-sec-reset", "num-box-sx", "num-box-sz"].forEach(checkInsideCard);

    // 4. Planes Mode (6) + Link Planes (rigid move & pivot rotate) + Reference Grid + Plane Offset Slider
    document.getElementById("btn-sec-mode-planes").click();
    assert(getComputedStyle(document.getElementById("btn-sec-gizmo-faces")).display === "none", "Faces button should hide in Planes mode");
    assert(getComputedStyle(document.getElementById("btn-sec-gizmo-scale")).display === "none", "Scale button should hide in Planes mode");

    // Set up 3.0m floor slab: Plane 1 (Top, y=4, n=(0,-1,0)) + Plane 4 (Bottom, y=1, n=(0,1,0))
    for (let i = 0; i < 6; i++) sceneMgr.sectionPlanes[i].enabled = false;
    sceneMgr.sectionPlanes[0].enabled = true;
    sceneMgr.sectionPlanes[0].origin.set(4, 4, -1);
    sceneMgr.sectionPlanes[0].normal.set(0, -1, 0);
    sceneMgr.sectionPlanes[0].alignment = "Top";
    sceneMgr.sectionPlanes[3].enabled = true;
    sceneMgr.sectionPlanes[3].origin.set(4, 1, -1);
    sceneMgr.sectionPlanes[3].normal.set(0, 1, 0);
    sceneMgr.sectionPlanes[3].alignment = "Bottom";
    sceneMgr.activeSectionPlaneIndex = 0;
    sceneMgr.updateClippingPlanes();
    ui._syncSectionUIFromScene(false);
    assert(sectionGizmo.planeVisuals[0].grid.visible === true && sectionGizmo.planeVisuals[3].grid.visible === false, "4x4 reference grid must show ONLY on active plane");

    // 4a. Link Planes OFF -> only active Plane 1 moves
    const cbLink = document.getElementById("cb-sec-link-planes");
    assert(cbLink && cbLink.checked === false && sceneMgr.sectionPlanesLinked === false, "Link Planes must default OFF");
    sceneMgr.translateSectionPlanes([0, 1.5, 0]);
    assert(near(sceneMgr.sectionPlanes[0].origin.y, 5.5) && near(sceneMgr.sectionPlanes[3].origin.y, 1.0), "Unlinked move must move only active plane");

    // 4b. Link Planes ON -> rigid move preserves 4.5m slab separation & shows Linked (2) HUD badge
    cbLink.checked = true;
    cbLink.dispatchEvent(new Event("change"));
    assert(sceneMgr.sectionPlanesLinked === true, "Link Planes checkbox did not enable sectionPlanesLinked");

    const pNormalHandle = sectionGizmo.planeMoveHandles.find(h => h.id === "plane-normal");
    sectionGizmo._dragState = {
      type: "linear",
      handle: pNormalHandle,
      origin: sceneMgr.sectionPlanes[0].origin.clone(),
      worldAxis: new THREE.Vector3(0, -1, 0),
      maxRange: 500,
      startParam: null,
      screenAxis: { x: 0, y: 1, metersPerPx: 0.05 },
      startClientX: 500,
      startClientY: 400,
      startBoxCenter: sceneMgr.sectionBoxCenter.clone(),
      startBoxHalfSize: sceneMgr.sectionBoxHalfSize.clone(),
      startPlaneOrigin: sceneMgr.sectionPlanes[0].origin.clone(),
      startPlanes: sectionGizmo._snapshotSectionPlanes()
    };
    sectionGizmo._onDragMove({ clientX: 500, clientY: 420, shiftKey: false }); // +1.0m along (0,-1,0) => y -= 1.0
    assert(near(sceneMgr.sectionPlanes[0].origin.y, 4.5) && near(sceneMgr.sectionPlanes[3].origin.y, 0.0), "Linked drag did not shift both planes rigidly: " + sceneMgr.sectionPlanes[0].origin.y + " / " + sceneMgr.sectionPlanes[3].origin.y);
    assert(hud.style.display === "block" && hud.textContent.includes("Linked (2)"), "Linked drag HUD missing Linked (2) badge: " + hud.textContent);
    window.dispatchEvent(new MouseEvent("mouseup"));

    // 4c. Link Planes ON -> rigid pivot rotate by 90 deg around Z axis pivoted on Plane 1 origin (4, 4.5, -1)
    const p1Pivot = sceneMgr.sectionPlanes[0].origin.clone();
    const q90z = new THREE.Quaternion().setFromAxisAngle(new THREE.Vector3(0, 0, 1), Math.PI * 0.5);
    sceneMgr.rotateSectionPlanes(q90z, p1Pivot, true);
    // Plane 1 normal (0,-1,0) -> (1,0,0), origin stays (4, 4.5, -1)
    // Plane 4 normal (0,1,0) -> (-1,0,0), origin (4,0,-1) - (4,4.5,-1) = (0,-4.5,0) -> rot90Z -> (4.5,0,0) + pivot = (8.5, 4.5, -1)
    assert(near(sceneMgr.sectionPlanes[0].normal.x, 1.0) && near(sceneMgr.sectionPlanes[3].normal.x, -1.0), "Linked pivot rotate normals wrong");
    assert(near(sceneMgr.sectionPlanes[0].origin.x, 4.0) && near(sceneMgr.sectionPlanes[3].origin.x, 8.5) && near(sceneMgr.sectionPlanes[3].origin.y, 4.5), "Linked pivot rotate did not orbit Plane 4 rigidly around Plane 1: " + sceneMgr.sectionPlanes[3].origin.toArray());
    const slabThickness = new THREE.Vector3().subVectors(sceneMgr.sectionPlanes[3].origin, sceneMgr.sectionPlanes[0].origin).dot(sceneMgr.sectionPlanes[0].normal);
    assert(near(slabThickness, 4.5, 1e-3), "Rigid pivot rotate distorted slab thickness: " + slabThickness);

    // 4d. Gizmo Opacity slider scales gizmo material alpha + World XYZ alignment check
    const gizmoOpSlider = document.getElementById("slider-gizmo-opacity");
    const gizmoOpVal = document.getElementById("val-gizmo-opacity");
    assert(!!gizmoOpSlider && !document.getElementById("slider-plane-offset") && !document.getElementById("sec-active-plane-title"), "Active Plane card must be removed and Gizmo Opacity slider present");
    gizmoOpSlider.value = "40";
    gizmoOpSlider.dispatchEvent(new Event("input"));
    assert(near(sectionGizmo.gizmoOpacity, 0.40, 1e-3) && gizmoOpVal.textContent === "40%", "Gizmo opacity slider did not update gizmoOpacity");
    assert(near(sectionGizmo.boxMoveHandles[0].visualMat.opacity, 0.40, 1e-3), "Arrow material opacity did not follow gizmoOpacity");
    assert(near(sectionGizmo.boxMovePlaneHandles[0].visualMat.opacity, 0.20, 1e-3), "Planar square opacity did not scale with gizmoOpacity");
    gizmoOpSlider.value = "85";
    gizmoOpSlider.dispatchEvent(new Event("input"));

    // Verify Active Plane offset API still works with Link Planes ON
    const x0Before = sceneMgr.sectionPlanes[0].origin.x;
    const x3Before = sceneMgr.sectionPlanes[3].origin.x;
    const curOff = sceneMgr.getActivePlaneOffsetRange().current;
    sceneMgr.setActivePlaneOffset(curOff + 1.25);
    assert(near(sceneMgr.sectionPlanes[0].origin.x - x0Before, 1.25, 1e-2), "setActivePlaneOffset did not move active plane");
    assert(near(sceneMgr.sectionPlanes[3].origin.x - x3Before, 1.25, 1e-2), "setActivePlaneOffset did not shift linked plane rigidly");

    ["cb-sec-link-planes"].forEach(checkInsideCard);

    // 5. Direct 3D Click-to-Select Inactive Cutting Plane
    sceneMgr.sectionPlanes[1].enabled = true;
    sceneMgr.sectionPlanes[1].origin.set(0, 0, 0);
    sceneMgr.sectionPlanes[1].normal.set(0, 0, 1);
    sceneMgr.sectionPlanes[1].alignment = "Back";
    sceneMgr.activeSectionPlaneIndex = 0;
    sceneMgr.sectionShowGizmo = false; // ensure plane quad is cleanly unobstructed
    sceneMgr.camera.position.set(0, 0, 10);
    sceneMgr.camera.lookAt(0, 0, 0);
    sceneMgr.camera.updateMatrixWorld();
    sceneMgr.camera.updateProjectionMatrix();
    sceneMgr.updateClippingPlanes();
    const rect = sceneMgr.canvas.getBoundingClientRect();
    const cx = rect.left + rect.width * 0.5;
    const cy = rect.top + rect.height * 0.5;
    const planeHit = sectionGizmo.hitTest(cx, cy);
    assert(planeHit && planeHit.kind === "plane-select" && planeHit.planeIndex === 1, "3D hitTest did not pick inactive Plane 2 quad: " + JSON.stringify(planeHit));
    const handled = sectionGizmo.onPointerDown({ button: 0, clientX: cx, clientY: cy });
    assert(handled === true && sceneMgr.activeSectionPlaneIndex === 1, "3D click-to-select did not switch active plane to index 1");
    assert(sectionGizmo.planeVisuals[1].grid.visible === true && sectionGizmo.planeVisuals[0].grid.visible === false, "4x4 grid did not follow newly clicked plane");
    assert(document.querySelectorAll("#sec-planes-list .sec-plane-row")[1]?.classList.contains("active"), "Plane 2 row not marked active after 3D click");
    sceneMgr.sectionShowGizmo = true;
    sceneMgr.updateClippingPlanes();

    // 6. Align to Line (2-point interactive skewed pipe cut)
    document.getElementById("btn-sec-align-line").click();
    assert(ui.activeTool === "section-align-line" && document.getElementById("btn-sec-align-line").classList.contains("active"), "Align to Line tool did not activate");
    const origPick3D = picker.pick3DPoint.bind(picker);
    const origClickNoDrag = app.cameraCtrl.wasClickWithoutDrag.bind(app.cameraCtrl);
    let pickStep = 0;
    picker.pick3DPoint = () => (pickStep++ === 0
      ? { pointGl: new THREE.Vector3(1, 1, -1), compId: 2, snapType: "centerline" }
      : { pointGl: new THREE.Vector3(4, 5, -1), compId: 2, snapType: "centerline" });
    app.cameraCtrl.wasClickWithoutDrag = () => true;
    sectionGizmo._lastDragEndTime = 0;
    ui._onCanvasClick({ clientX: cx, clientY: cy });
    assert(!!ui._alignLinePt1 && !!ui._alignLinePreviewGroup, "Align to Line Point 1 did not create preview");
    ui._onCanvasClick({ clientX: cx + 20, clientY: cy - 20 });
    picker.pick3DPoint = origPick3D;
    app.cameraCtrl.wasClickWithoutDrag = origClickNoDrag;

    const alignedPl = sceneMgr.sectionPlanes[sceneMgr.activeSectionPlaneIndex];
    assert(ui.activeTool === "select" && !ui._alignLinePreviewGroup, "Align to Line did not finish cleanly");
    assert(alignedPl.alignment === "Line", "Expected plane alignment 'Line', got " + alignedPl.alignment);
    assert(near(alignedPl.origin.x, 1) && near(alignedPl.origin.y, 1) && near(alignedPl.origin.z, -1), "Aligned plane origin wrong");
    assert(near(alignedPl.normal.x, 0.6) && near(alignedPl.normal.y, 0.8) && near(alignedPl.normal.z, 0), "Aligned plane normal wrong: " + alignedPl.normal.toArray());

    // 7. Save View shortcut + Snapshot Restore (including planesLinked & cutTint) + Clean Boot Sanitization
    const vpCountBefore = ui.viewpoints.length;
    sceneMgr.setSectionCutTint(false);
    document.getElementById("btn-sec-save-vp").click();
    assert(ui.viewpoints.length === vpCountBefore + 1, "Save View button did not add viewpoint");
    const savedVp = ui.viewpoints[ui.viewpoints.length - 1];
    assert(savedVp.sectionState && savedVp.sectionState.planesLinked === true && savedVp.sectionState.cutTint === false, "Saved section viewpoint missing planesLinked/cutTint");

    // Mutate section state then restore via activateViewpoint
    sceneMgr.sectionMode = "box";
    sceneMgr.sectionPlanesLinked = false;
    sceneMgr.setSectionCutTint(true);
    sceneMgr.updateClippingPlanes();
    ui.activateViewpoint(savedVp.id);
    assert(sceneMgr.sectionMode === "planes" && sceneMgr.sectionPlanesLinked === true && sceneMgr.sectionCutTint === false, "activateViewpoint did not restore planesLinked/cutTint");
    assert(document.getElementById("cb-sec-link-planes").checked === true && document.getElementById("cb-section-cut-tint").checked === false, "UI checkboxes not synced on viewpoint restore");

    // Verify Clean Boot Sanitization resets new section controls in saved HTML
    const cleanCloneHtml = ui._buildCleanSaveableHtml(ui._buildReviewSessionPayload(Date.now()));
    const cleanDoc = new DOMParser().parseFromString(cleanCloneHtml, "text/html");
    assert(cleanDoc.getElementById("section-gizmo-hud").style.display === "none", "Clean clone did not hide #section-gizmo-hud");
    assert(cleanDoc.getElementById("cb-section-cut-tint").hasAttribute("checked"), "Clean clone did not reset Cut Tint checked");
    assert(!cleanDoc.getElementById("cb-sec-link-planes").hasAttribute("checked"), "Clean clone did not reset Link Planes unchecked");
    assert(cleanDoc.getElementById("slider-gizmo-opacity").getAttribute("value") === "85", "Clean clone did not reset Gizmo Opacity slider to 85");
    assert(!cleanDoc.documentElement.classList.contains("desktop-host"), "Clean clone must strip desktop-host class");

    document.title = errors.length === 0 ? "PASS_NAVIS_SECTION" : ("FAIL_NAVIS:" + errors.join(" | "));
  } catch (e) {
    document.title = "FAIL_NAVIS_EX:" + (e && e.stack ? e.stack : e);
  }
})();
</script>
""";

            File.WriteAllText(navisHtmlPath, rawSingleHtml.Replace("</body>", part1Script + "\n</body>"));
            string part1Result = await RunHeadlessPageAsync(navisHtmlPath, profile1);
            Assert.True(part1Result == "<title>PASS_NAVIS_SECTION</title>", part1Result);

            // === PART 2: Mock Desktop Native Host Bridge (window.P3D_DESKTOP_BRIDGE) E2E ===
            // Boots template with window.__P3D_BOOT__ = { mode: "desktop", totalChunks: 1, ... },
            // mocking https://p3d.local/model/chunk/0, /model/appended/0, /model/review.json, and window.chrome.webview!
            CompiledScene compiled = SceneCompiler.Compile(BuildNavisworksTestScene(), new ExportOptions());
            byte[] mainChunkBytes = P3dwSerializer.WriteFullPackage(compiled);
            string mainChunkB64 = Convert.ToBase64String(mainChunkBytes);

            var areaScene = new RawSceneData
            {
                ModelTitle = "Appended Area B",
                SourceUnit = DrawingUnit.Millimeters,
                MetersPerUnit = 0.001
            };
            areaScene.Components.Add(new ComponentRecord { CompId = 1, Category = "Structure", PartType = "Column", Tag = "C-201" });
            areaScene.Pipes.Add(new ParametricPipeRecord
            {
                CompId = 1,
                StartCad = new Vec3d(0, 4000, 0),
                EndCad = new Vec3d(0, 4000, 6000),
                OuterRadiusCad = 120
            });
            byte[] appendChunkBytes = P3dwSerializer.WriteFullPackage(SceneCompiler.Compile(areaScene, new ExportOptions()));
            string appendChunkB64 = Convert.ToBase64String(appendChunkBytes);

            string desktopHtmlPath = Path.Combine(tmpDir, "desktop_bridge_e2e.html");
            string profile2 = Path.Combine(tmpDir, "chrome_profile_desktop");

            // Replace inline boot manifest + chunks with desktop boot manifest + pre-boot WebView2/fetch mock
            string preBootDesktopMock = $$"""
<script>
(function() {
  function b64ToBuf(b64) {
    const bin = atob(b64);
    const u8 = new Uint8Array(bin.length);
    for (let i = 0; i < bin.length; i++) u8[i] = bin.charCodeAt(i);
    return u8.buffer;
  }
  const chunk0Buf = b64ToBuf("{{mainChunkB64}}");
  const appended0Buf = b64ToBuf("{{appendChunkB64}}");
  window.__MOCK_DISK_REVIEW__ = {
    version: 2,
    updatedAt: 1730000001000,
    viewpoints: [],
    reviewPins: [{ id: 1, title: "Initial Desktop Pin", severity: "Info", author: "Host", note: "From .p3dview", compId: 1, pointGl: [2, 3, 0], redlines: [] }]
  };
  window.__MOCK_FETCH_URLS__ = [];
  window.__MOCK_POSTED__ = [];
  window.__MOCK_LISTENERS__ = [];
  window.__MOCK_SAVE_HANDLER__ = null;
  window.__MOCK_SYNC_HANDLER__ = null;
  window.__MOCK_DISPATCH_FROM_HOST__ = (msg) => {
    for (const fn of window.__MOCK_LISTENERS__) fn({ data: msg });
  };

  window.fetch = async (url) => {
    const u = String(url);
    window.__MOCK_FETCH_URLS__.push(u);
    if (u === "https://p3d.local/model/chunk/0") {
      return { ok: true, status: 200, headers: new Headers(), async arrayBuffer() { return chunk0Buf.slice(0); } };
    }
    if (u === "https://p3d.local/model/appended/0") {
      return { ok: true, status: 200, headers: new Headers({ "X-P3D-Title": "Area B Steel" }), async arrayBuffer() { return appended0Buf.slice(0); } };
    }
    if (u === "https://p3d.local/model/review.json") {
      return { ok: true, status: 200, headers: new Headers(), async text() { return JSON.stringify(window.__MOCK_DISK_REVIEW__); } };
    }
    return { ok: false, status: 403, headers: new Headers(), async text() { return "403 Forbidden"; } };
  };

  window.chrome = window.chrome || {};
  window.chrome.webview = {
    addEventListener(type, fn) {
      if (type === "message") window.__MOCK_LISTENERS__.push(fn);
    },
    postMessage(msg) {
      window.__MOCK_POSTED__.push(msg);
      if (msg && msg.type === "save" && window.__MOCK_SAVE_HANDLER__) {
        const resp = window.__MOCK_SAVE_HANDLER__(msg);
        setTimeout(() => window.__MOCK_DISPATCH_FROM_HOST__({ type: "save-result", reqId: msg.reqId, ...resp }), 5);
      } else if (msg && msg.type === "sync" && window.__MOCK_SYNC_HANDLER__) {
        const resp = window.__MOCK_SYNC_HANDLER__(msg);
        setTimeout(() => window.__MOCK_DISPATCH_FROM_HOST__({ type: "sync-result", reqId: msg.reqId, ...resp }), 5);
      }
    }
  };
})();
</script>
""";

            string desktopBootHtml = System.Text.RegularExpressions.Regex.Replace(
                rawSingleHtml,
                @"<script id=""p3d-boot-manifest"">[\s\S]*?</script>(?:\s*<script class=""p3d-boot-chunk"">[\s\S]*?</script>)*",
                """<script id="p3d-boot-manifest">window.__P3D_BOOT__ = { mode: "desktop", totalChunks: 1, appendedCount: 0, exportId: "exp_desktop_e2e_01", modelTitle: "Desktop Bridge E2E" };</script>""",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            string part2Script = """
<script>
window.addEventListener("error", (ev) => { document.title = "ERR:" + (ev.message || ev); });
window.addEventListener("unhandledrejection", (ev) => { document.title = "REJ:" + (ev.reason && ev.reason.message ? ev.reason.message : ev.reason); });
(async function runDesktopBridgeE2E() {
  for (let tick = 0; tick < 200; tick++) {
    await new Promise(r => setTimeout(r, 15));
    const app = window.P3D && window.P3D.app;
    const overlay = document.getElementById("loading-overlay");
    if (app && overlay && overlay.style.display === "none") break;
  }
  const app = window.P3D && window.P3D.app;
  if (!app) { document.title = "NO_APP"; return; }

  const errors = [];
  const assert = (cond, msg) => { if (!cond) errors.push(msg); };
  let confirmCalls = 0, confirmResult = true;
  let alerts = [];
  window.confirm = () => { confirmCalls++; return confirmResult; };
  window.alert = (m) => { alerts.push(String(m)); };

  try {
    const { store, ui, desktopBridge } = app;
    window.__DESKTOP_NO_RELOAD_SENTINEL__ = true;

    // 1. Desktop boot streamed binary chunk 0 + review.json via https://p3d.local/
    assert(window.P3D_DESKTOP_BRIDGE === desktopBridge && desktopBridge.isActive(), "P3D_DESKTOP_BRIDGE not active");
    assert(window.__MOCK_FETCH_URLS__.includes("https://p3d.local/model/chunk/0"), "Did not stream binary chunk 0");
    assert(window.__MOCK_FETCH_URLS__.includes("https://p3d.local/model/review.json"), "Did not fetch /model/review.json");
    assert(store.components.length >= 4, "Binary chunk did not decode components: " + store.components.length);
    assert(ui.reviewPins.length === 1 && ui.reviewPins[0].title === "Initial Desktop Pin", "Initial desktop review pin missing");
    assert(ui._isReviewDirty === false, "Desktop boot should start clean");

    // 2. Creating a pin notifies C# host via dirty-state: true
    ui._createReviewPinAt({ compId: 1, pointGl: new THREE.Vector3(3, 3, 0) }, { title: "Desktop Pin 2", note: "Zero-dialog save" });
    assert(ui._isReviewDirty === true, "Must be dirty after adding pin");
    assert(window.__MOCK_POSTED__.some(m => m.type === "dirty-state" && m.dirty === true), "Missing dirty-state:true postMessage");

    // 3. Zero-dialog in-place Save (Ctrl+S -> postMessage save)
    let saveCalls = [];
    window.__MOCK_SAVE_HANDLER__ = (req) => {
      saveCalls.push(req);
      const ts = Math.max(Date.now(), (req.payload?.updatedAt || 0) + 1);
      window.__MOCK_DISK_REVIEW__ = { ...req.payload, updatedAt: ts };
      return { ok: true, cancelled: false, conflict: false, message: "Saved directly", savedName: "Unit100.p3dview", updatedAt: ts };
    };
    await ui._saveHtmlWithMarkups({ saveAs: false });
    assert(saveCalls.length === 1 && saveCalls[0].saveAs === false, "Expected 1 in-place desktop save request");
    assert(ui._isReviewDirty === false && document.getElementById("btn-save-topbar").textContent === "Save", "Dirty flag did not clear after desktop save");
    assert(window.__MOCK_POSTED__.some(m => m.type === "dirty-state" && m.dirty === false), "Missing dirty-state:false postMessage after save");

    // 4. Save conflict -> retry with forceOverwrite, and export-mismatch blocks forceOverwrite
    ui._createReviewPinAt({ compId: 1, pointGl: new THREE.Vector3(4, 3, 0) }, { title: "Conflict Pin", note: "Test" });
    let conflictRound = 0;
    window.__MOCK_SAVE_HANDLER__ = (req) => {
      saveCalls.push(req);
      conflictRound++;
      if (conflictRound === 1) {
        return { ok: false, cancelled: false, conflict: true, conflictKind: "review-conflict", message: "Newer teammate review on disk" };
      }
      const ts = Date.now() + 5000;
      window.__MOCK_DISK_REVIEW__ = { ...req.payload, updatedAt: ts };
      return { ok: true, cancelled: false, conflict: false, message: "Force saved", savedName: "Unit100.p3dview", updatedAt: ts };
    };
    confirmResult = true;
    await ui._saveHtmlWithMarkups({ saveAs: false });
    assert(conflictRound === 2 && saveCalls[saveCalls.length - 1].forceOverwrite === true, "Confirmed review conflict did not retry with forceOverwrite:true");
    assert(ui._isReviewDirty === false, "Dirty flag did not clear after forceOverwrite");

    // Export-mismatch conflict MUST NOT retry with forceOverwrite
    ui._createReviewPinAt({ compId: 1, pointGl: new THREE.Vector3(4.5, 3, 0) }, { title: "Mismatch Pin", note: "Blocked" });
    const callsBeforeMismatch = saveCalls.length;
    window.__MOCK_SAVE_HANDLER__ = (req) => {
      saveCalls.push(req);
      return { ok: false, cancelled: false, conflict: true, conflictKind: "export-mismatch", message: "Different export on disk" };
    };
    await ui._saveHtmlWithMarkups({ saveAs: false });
    assert(saveCalls.length === callsBeforeMismatch + 1, "export-mismatch wrongly retried forceOverwrite");
    assert(ui._isReviewDirty === true, "Dirty flag must stay true when export-mismatch blocks Save");

    // Save As advances _loadedDiskReviewUpdatedAt & clears dirty
    const tsBeforeSaveAs = ui._loadedDiskReviewUpdatedAt;
    window.__MOCK_SAVE_HANDLER__ = (req) => {
      saveCalls.push(req);
      const ts = tsBeforeSaveAs + 9000;
      window.__MOCK_DISK_REVIEW__ = { ...req.payload, updatedAt: ts };
      return { ok: true, cancelled: false, conflict: false, message: "Saved copy", savedName: "Unit100_Copy.p3dview", updatedAt: ts };
    };
    await ui._saveHtmlWithMarkups({ saveAs: true });
    assert(ui._loadedDiskReviewUpdatedAt === tsBeforeSaveAs + 9000 && ui._isReviewDirty === false, "Save As did not advance disk timestamp or clear dirty");

    // 5. Fast in-place Sync ("updated" applies teammate review without reloading 3D)
    const teammateReview = {
      version: 2,
      updatedAt: ui._loadedDiskReviewUpdatedAt + 10000,
      viewpoints: [{ id: 101, name: "Teammate ISO", camera: app.cameraCtrl.getCameraState(), colorMode: "original", redlines: [] }],
      reviewPins: [{ id: 201, title: "Teammate Fast Sync Pin", severity: "Clash", author: "Alice", note: "10ms sync", compId: 1, pointGl: [2, 3, 0], redlines: [] }]
    };
    window.__MOCK_DISK_REVIEW__ = teammateReview;
    window.__MOCK_SYNC_HANDLER__ = () => ({
      status: "updated",
      reviewData: teammateReview,
      updatedAt: teammateReview.updatedAt,
      message: "Synced 1 pin in 6 ms"
    });
    const syncedUpdated = await ui._syncFromDiskFile();
    assert(syncedUpdated === true && window.__DESKTOP_NO_RELOAD_SENTINEL__ === true, "Desktop updated Sync must apply in-place without reload");
    assert(ui.reviewPins.length === 1 && ui.reviewPins[0].title === "Teammate Fast Sync Pin", "In-place Sync did not load teammate pin");
    assert(ui.viewpoints.length === 1 && ui.viewpoints[0].name === "Teammate ISO", "In-place Sync did not load teammate viewpoint");

    // 6. Dirty Sync + "error" preserves local edits & dirty flag
    ui._createReviewPinAt({ compId: 1, pointGl: new THREE.Vector3(5, 3, 0) }, { title: "Unsaved Local Pin", note: "Keep on error" });
    assert(ui._isReviewDirty === true && ui.reviewPins.length === 2, "Expected 2 pins before dirty Sync error test");
    confirmResult = true;
    window.__MOCK_SYNC_HANDLER__ = () => ({ status: "error", message: "Network share unreachable" });
    const errRes = await ui._syncFromDiskFile();
    assert(errRes === false && ui._isReviewDirty === true && ui.reviewPins.length === 2, "Dirty Sync error wrongly cleared dirty flag or lost local edits");

    // 7. Dirty Sync + "up-to-date" re-fetches /model/review.json and genuinely discards unsaved local edits!
    confirmResult = true;
    window.__MOCK_SYNC_HANDLER__ = () => ({ status: "up-to-date", reviewData: null, updatedAt: teammateReview.updatedAt, message: "Up to date" });
    const discardRes = await ui._syncFromDiskFile();
    assert(discardRes === true && ui._isReviewDirty === false, "Dirty Sync up-to-date did not clear dirty state");
    assert(ui.reviewPins.length === 1 && ui.reviewPins[0].title === "Teammate Fast Sync Pin", "Dirty Sync up-to-date did not discard unsaved local pin: count=" + ui.reviewPins.length);

    // 8. Host command "append-package" with url + markUnsaved:true loads Area B and marks Save*
    window.__MOCK_DISPATCH_FROM_HOST__({
      type: "cmd",
      action: "append-package",
      index: 0,
      url: "https://p3d.local/model/appended/0",
      title: "Area B Steel",
      markUnsaved: true
    });
    for (let t = 0; t < 40 && store.models.length < 2; t++) await new Promise(r => setTimeout(r, 20));
    assert(store.models.length === 2, "Host append-package cmd did not append Area B, models=" + store.models.length);
    assert(ui._isReviewDirty === true, "Host append-package with markUnsaved:true did not mark dirty");

    // 9. Sync "new-model" saves view snapshot & triggers reload
    let reloadCount = 0;
    ui._reloadPageForSync = () => { reloadCount++; };
    confirmResult = true;
    window.__MOCK_SYNC_HANDLER__ = () => ({ status: "new-model", message: "New export detected" });
    await ui._syncFromDiskFile();
    assert(reloadCount === 1 && ui._isReviewDirty === false, "Desktop new-model Sync did not trigger reload cleanly");
    assert(!!sessionStorage.getItem(ui._getSyncViewStorageKey()), "Desktop new-model Sync did not save view snapshot");

    document.title = errors.length === 0 ? "PASS_DESKTOP_BRIDGE" : ("FAIL_BRIDGE:" + errors.join(" | "));
  } catch (e) {
    document.title = "FAIL_BRIDGE_EX:" + (e && e.stack ? e.stack : e);
  }
})();
</script>
""";

            File.WriteAllText(
                desktopHtmlPath,
                desktopBootHtml
                    .Replace("<head>", "<head>\n" + preBootDesktopMock)
                    .Replace("</body>", part2Script + "\n</body>"));

            string part2Result = await RunHeadlessPageAsync(desktopHtmlPath, profile2);
            Assert.True(part2Result == "<title>PASS_DESKTOP_BRIDGE</title>", part2Result);
        }
        finally
        {
            try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public async Task ViewerHtml_RunsEndToEndInHeadlessBrowser_ForRgbGizmoAutoFollow_FacesGlide_PlaceGizmoPivot_AndFitToView()
    {
        string? browserExe = new[]
        {
            @"C:\Program Files\Google\Chrome\Application\chrome.exe",
            @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
            @"C:\Program Files\Microsoft\Edge\Application\msedge.exe"
        }.FirstOrDefault(File.Exists);

        if (browserExe == null)
            return;

        // 200 m x 60 m plant so zooming into a corner pushes the Section Box center far off-screen
        static RawSceneData BuildLargePlantScene()
        {
            var raw = new RawSceneData
            {
                ModelTitle = "Gizmo Anywhere Plant",
                SourceUnit = DrawingUnit.Millimeters,
                MetersPerUnit = 0.001
            };
            for (int j = 0; j < 7; j++)
            {
                int cid = j + 1;
                raw.Components.Add(new ComponentRecord
                {
                    CompId = cid,
                    Category = "Piping",
                    LineNumber = $"300-P-{500 + j}",
                    Size = "300",
                    Spec = "CS150",
                    PartType = "Pipe",
                    Tag = $"P-{5000 + j}"
                });
                raw.Pipes.Add(new ParametricPipeRecord
                {
                    CompId = cid,
                    StartCad = new Vec3d(0, j * 10_000, 3000),
                    EndCad = new Vec3d(200_000, j * 10_000, 3000),
                    OuterRadiusCad = 150
                });
            }
            foreach (var (cid, x, y) in new[] { (8, 4000.0, 4000.0), (9, 196_000.0, 56_000.0) })
            {
                raw.Components.Add(new ComponentRecord { CompId = cid, Category = "Equipment", PartType = "Vessel", Tag = $"V-{cid}" });
                raw.PartGeometries.Add(new CandidatePartGeometry
                {
                    CompId = cid,
                    MeshCad = CreateBoxMesh(3000f, 3000f, 8000f),
                    TransformCadRowMajor4x4 = new double[]
                    {
                        1, 0, 0, x,
                        0, 1, 0, y,
                        0, 0, 1, 4000,
                        0, 0, 0, 1
                    }
                });
            }
            return raw;
        }

        async Task<string> RunHeadlessPageAsync(string htmlPath, string profileDir, int width, int height)
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = browserExe,
                Arguments = $"--headless=new --use-gl=angle --use-angle=swiftshader --enable-unsafe-swiftshader --window-size={width},{height} --allow-file-access-from-files --user-data-dir=\"{profileDir}\" --virtual-time-budget=15000 --dump-dom \"{new Uri(htmlPath).AbsoluteUri}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = System.Diagnostics.Process.Start(psi)!;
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
            }
            string domOut = await outTask;
            string errOut = await errTask;
            int titleStart = domOut.IndexOf("<title>", StringComparison.OrdinalIgnoreCase);
            int titleEnd = titleStart >= 0 ? domOut.IndexOf("</title>", titleStart, StringComparison.OrdinalIgnoreCase) : -1;
            return (titleStart >= 0 && titleEnd > titleStart)
                ? domOut[titleStart..(titleEnd + 8)]
                : $"NO_TITLE (len={domOut.Length}, err={errOut})";
        }

        string tmpDir = Path.Combine(Path.GetTempPath(), $"p3d_gizmo_anywhere_e2e_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            string htmlPath = Path.Combine(tmpDir, "gizmo_anywhere_e2e.html");
            HtmlPackager.Export(BuildLargePlantScene(), new ExportOptions
            {
                Mode = OutputMode.SingleHtml,
                OutputPath = htmlPath,
                ModelTitle = "Gizmo Anywhere Plant"
            });
            string rawHtml = File.ReadAllText(htmlPath);

            string script = """
<script>
window.addEventListener("error", (ev) => { document.title = "ERR:" + (ev.message || ev); });
window.addEventListener("unhandledrejection", (ev) => { document.title = "REJ:" + (ev.reason && ev.reason.message ? ev.reason.message : ev.reason); });
(async function runGizmoAnywhereE2E() {
  for (let tick = 0; tick < 200; tick++) {
    await new Promise(r => setTimeout(r, 15));
    const app = window.P3D && window.P3D.app;
    const overlay = document.getElementById("loading-overlay");
    if (app && overlay && overlay.style.display === "none") break;
  }
  const app = window.P3D && window.P3D.app;
  if (!app) { document.title = "NO_APP"; return; }

  const errors = [];
  const assert = (cond, msg) => { if (!cond) errors.push(msg); };
  const near = (a, b, tol = 1e-3) => Math.abs(a - b) <= tol;
  const vnear = (a, b, tol = 1e-3) => !!a && !!b && a.distanceTo(b) <= tol;
  const fmt = (v) => v ? "[" + v.toArray().map(x => x.toFixed(3)).join(",") + "]" : "null";
  const vp = window.innerWidth + "x" + window.innerHeight;

  try {
    const { sceneMgr, sectionGizmo, cameraCtrl, picker, ui } = app;
    const cam = sceneMgr.camera;
    const byId = (id) => document.getElementById(id);
    document.querySelector('.tab-btn[data-target="tab-section"]').click();
    const hud = byId("section-gizmo-hud");

    // ---------- 0. Navisworks RGB defaults: Move first + active, Follow View ON, no custom pivot ----------
    assert(sectionGizmo.gizmoMode === "move", "Default gizmoMode must be move, got " + sectionGizmo.gizmoMode);
    assert(sectionGizmo.followView === true && sceneMgr.sectionFollowView === true, "followView must default true");
    assert(sectionGizmo.customPivotGl === null, "customPivotGl must default null");
    const moveBtn = byId("btn-sec-gizmo-move");
    const barIds = Array.from(moveBtn.parentElement.children).map(b => b.id).join(",");
    assert(barIds === "btn-sec-gizmo-move,btn-sec-gizmo-rotate,btn-sec-gizmo-scale,btn-sec-gizmo-faces", "Gizmo bar order wrong: " + barIds);
    assert(moveBtn.classList.contains("active") && !byId("btn-sec-gizmo-faces").classList.contains("active"), "Move (not Faces) must be the default active gizmo button");
    assert(byId("cb-sec-follow-view").checked === true, "#cb-sec-follow-view must default checked");
    assert(sectionGizmo.boxMoveHandles.map(h => h.visualMat.color.getHex()).join(",") === [0xe11d2a, 0x16c60c, 0x1d4ed8].join(","), "Box Move triad must use Navisworks RGB palette");
    assert(sectionGizmo.planeMoveHandles.filter(h => h.kind === "plane-move").map(h => h.id + ":" + h.visualMat.color.getHex()).join(",") === "plane-normal:" + 0x1d4ed8 + ",plane-u:" + 0xe11d2a + ",plane-v:" + 0x16c60c, "Planes triad must be Blue=normal, Red=U, Green=V");

    // ---------- Layout: zero overflow / clipping for Section tab controls (Classic + Dark) ----------
    const checkLayout = (label) => {
      const ids = ["btn-sec-gizmo-move", "btn-sec-gizmo-rotate", "btn-sec-gizmo-scale", "btn-sec-gizmo-faces",
        "btn-sec-align-surface", "btn-sec-align-line", "btn-sec-place-gizmo",
        "btn-sec-fit-view", "btn-sec-fit-sel", "btn-sec-save-vp", "btn-sec-reset"];
      for (const id of ids) {
        const el = byId(id);
        if (!el || el.offsetParent === null) continue;
        const card = el.closest(".info-card");
        const cr = card.getBoundingClientRect();
        const r = el.getBoundingClientRect();
        assert(r.width > 10 && r.left >= cr.left - 0.5 && r.right <= cr.right - 0.5, label + ": " + id + " overflows card (" + r.left.toFixed(1) + ".." + r.right.toFixed(1) + " vs " + cr.left.toFixed(1) + ".." + cr.right.toFixed(1) + ")");
        assert(el.scrollWidth <= el.clientWidth + 1, label + ": " + id + " text clipped (" + el.scrollWidth + " > " + el.clientWidth + ")");
      }
      const fvLabel = byId("cb-sec-follow-view").closest("label");
      const fvCard = fvLabel.closest(".info-card");
      assert(fvLabel.getBoundingClientRect().right <= fvCard.getBoundingClientRect().right - 0.5, label + ": Follow View label overflows card");
      assert(fvCard.scrollWidth <= fvCard.clientWidth + 1, label + ": Section header card horizontal overflow");
      const rowTops = (rowIds) => rowIds.map(id => byId(id)).filter(el => el.offsetParent !== null).map(el => el.getBoundingClientRect().top);
      const r1 = rowTops(["btn-sec-align-surface", "btn-sec-align-line", "btn-sec-place-gizmo"]);
      const r2 = rowTops(["btn-sec-fit-view", "btn-sec-fit-sel", "btn-sec-save-vp", "btn-sec-reset"]);
      assert(r1.every(t => Math.abs(t - r1[0]) <= 2), label + ": Quick Actions row 1 wrapped");
      assert(r2.every(t => Math.abs(t - r2[0]) <= 2), label + ": Quick Actions row 2 wrapped");
    };
    checkLayout(vp + " Classic Box");
    byId("btn-theme-toggle").click();
    checkLayout(vp + " Dark Box");
    byId("btn-theme-toggle").click();

    // ---------- Helpers ----------
    const setOrbit = (pos, target) => {
      if (cameraCtrl.mode !== "orbit") cameraCtrl.setMode("orbit");
      cameraCtrl._anim = null;
      cam.position.copy(pos);
      cameraCtrl.target.copy(target);
      cameraCtrl._syncSphericalFromCamera();
      cameraCtrl._applyOrbitToCamera();
      cam.updateMatrixWorld();
      sectionGizmo.updateScaleForCamera();
    };
    const viewInfo = (pt) => {
      cam.updateMatrixWorld();
      const depth = -pt.clone().applyMatrix4(cam.matrixWorldInverse).z;
      const n = pt.clone().project(cam);
      return { depth: +depth.toFixed(3), x: +n.x.toFixed(3), y: +n.y.toFixed(3) };
    };
    const inView = (pt, lim) => { const v = viewInfo(pt); return v.depth > 0 && Math.abs(v.x) <= lim && Math.abs(v.y) <= lim; };
    const offScreen = (pt) => { const v = viewInfo(pt); return v.depth <= 0 || Math.abs(v.x) > 1.5 || Math.abs(v.y) > 1.5; };
    const toClient = (pt) => {
      const rect = sceneMgr.canvas.getBoundingClientRect();
      const n = pt.clone().project(cam);
      return { clientX: rect.left + (n.x * 0.5 + 0.5) * rect.width, clientY: rect.top + (-n.y * 0.5 + 0.5) * rect.height };
    };
    const endDrag = () => window.dispatchEvent(new MouseEvent("mouseup"));

    const bmin = sceneMgr.sceneBoundsGl.min.clone();
    const bmax = sceneMgr.sceneBoundsGl.max.clone();
    const bsize = bmax.clone().sub(bmin);
    const center = bmin.clone().add(bmax).multiplyScalar(0.5);
    assert(bsize.x > 150, "Test plant must span > 150 m in X, got " + bsize.x.toFixed(1));
    const focus = new THREE.Vector3(bmin.x + 6, center.y, bmin.z + 6); // tight zoom on far plant corner
    const camOffset = new THREE.Vector3(4, 3, 4);
    const zoomCam = focus.clone().add(camOffset);

    // ---------- 1. Box Mode Auto-Follow (Orbit): box center off-screen -> gizmo stays inside NDC frustum ----------
    sceneMgr.sectionEnabled = true;
    sceneMgr.sectionMode = "box";
    sceneMgr.sectionShowGizmo = true;
    sceneMgr.resetSectionBox(true);
    ui._syncSectionUIFromScene(false);
    setOrbit(zoomCam, focus);
    const boxCenter0 = sceneMgr.sectionBoxCenter.clone();
    assert(offScreen(boxCenter0), "Setup: sectionBoxCenter must be off-screen when zoomed into corner: " + JSON.stringify(viewInfo(boxCenter0)));
    const gp = sectionGizmo._activeGizmoPos.clone();
    assert(inView(gp, 0.85), "Box Auto-Follow: _activeGizmoPos outside NDC 0.85: " + JSON.stringify(viewInfo(gp)));
    assert(sectionGizmo.boxMoveGroup.visible && vnear(sectionGizmo.boxMoveGroup.position, gp, 1e-6), "boxMoveGroup must be visible at _activeGizmoPos");
    const gpLocal = gp.clone().sub(boxCenter0).applyQuaternion(sceneMgr.sectionBoxQuaternion.clone().invert());
    const hs0 = sceneMgr.sectionBoxHalfSize.clone();
    assert(Math.abs(gpLocal.x) <= hs0.x + 1e-4 && Math.abs(gpLocal.y) <= hs0.y + 1e-4 && Math.abs(gpLocal.z) <= hs0.z + 1e-4, "Box anchor must lie inside Section Box bounds: " + fmt(gpLocal));
    assert(sectionGizmo._tetherLine.visible === false, "Tether must stay hidden while anchor lies inside visible box region");

    // 1b. Real ray-picked Red X arrow drag translates box 1:1 with zero gizmo jump (render frame mid-drag stays frozen)
    const moveX = sectionGizmo.boxMoveHandles.find(h => h.id === "move-x");
    const sBox = sectionGizmo.boxMoveGroup.scale.x;
    const axX = new THREE.Vector3(1, 0, 0).applyQuaternion(sceneMgr.sectionBoxQuaternion);
    const p0 = gp.clone().addScaledVector(axX, 0.6 * sBox);
    const c0 = toClient(p0);
    assert(sectionGizmo.hitTest(c0.clientX, c0.clientY) === moveX, "hitTest did not pick Red move-x arrow at projected shaft point");
    assert(sectionGizmo.onPointerDown({ button: 0, clientX: c0.clientX, clientY: c0.clientY }) === true && sectionGizmo.isDragging(), "onPointerDown on move-x did not start drag");
    const c1 = toClient(p0.clone().addScaledVector(axX, 1.5));
    sectionGizmo._onDragMove({ clientX: c1.clientX, clientY: c1.clientY, shiftKey: false });
    sectionGizmo.updateScaleForCamera();
    const dBox = sceneMgr.sectionBoxCenter.clone().sub(boxCenter0);
    const dGizmo = sectionGizmo._activeGizmoPos.clone().sub(gp);
    assert(vnear(dBox, axX.clone().multiplyScalar(1.5), 0.02), "Box X arrow drag translated wrong: " + fmt(dBox));
    assert(vnear(dGizmo, dBox, 1e-5), "Gizmo jumped during drag: gizmo " + fmt(dGizmo) + " vs box " + fmt(dBox));
    assert(vnear(sectionGizmo.boxMoveGroup.position, sectionGizmo._activeGizmoPos, 1e-6), "boxMoveGroup lagged behind _activeGizmoPos during drag");
    assert(hud.style.display === "block", "Drag HUD must show during box move");
    endDrag();
    assert(!sectionGizmo.isDragging() && hud.style.display === "none", "Box move drag did not end cleanly");
    sectionGizmo.updateScaleForCamera();
    assert(inView(sectionGizmo._activeGizmoPos, 0.85), "Gizmo left zoomed view after drag release: " + JSON.stringify(viewInfo(sectionGizmo._activeGizmoPos)));

    // 1c. Walk Mode Auto-Follow (focus = camera + forward * clamp(walkSpeed*1.2, 2, 12))
    cameraCtrl.setMode("walk");
    cam.updateMatrixWorld();
    sectionGizmo.updateScaleForCamera();
    const walkFocus = sectionGizmo._getLookFocusPoint();
    const expWalkDist = Math.max(2.0, Math.min(12.0, cameraCtrl.walkSpeed * 1.2));
    assert(near(walkFocus.distanceTo(cam.position), expWalkDist, 1e-3), "Walk focus distance wrong: " + walkFocus.distanceTo(cam.position).toFixed(3) + " vs " + expWalkDist);
    assert(offScreen(sceneMgr.sectionBoxCenter), "Walk setup: box center must be off-screen");
    assert(inView(sectionGizmo._activeGizmoPos, 0.85), "Walk Mode Auto-Follow: gizmo out of view: " + JSON.stringify(viewInfo(sectionGizmo._activeGizmoPos)));
    cameraCtrl.setMode("orbit");

    // ---------- 2. Planes Mode Auto-Follow: gizmo flush on cutting plane at projected view focus ----------
    byId("btn-sec-mode-planes").click();
    for (let i = 0; i < 6; i++) sceneMgr.sectionPlanes[i].enabled = false;
    const pl0 = sceneMgr.sectionPlanes[0];
    pl0.enabled = true;
    pl0.origin.set(center.x, focus.y, center.z);
    pl0.normal.set(0, -1, 0);
    pl0.alignment = "Top";
    sceneMgr.activeSectionPlaneIndex = 0;
    sceneMgr.sectionPlanesLinked = false;
    sceneMgr.updateClippingPlanes();
    ui._syncSectionUIFromScene(false);
    sectionGizmo.setGizmoMode("move");
    setOrbit(zoomCam, focus);
    const nW = pl0.normal.clone().normalize();
    assert(offScreen(pl0.origin), "Planes setup: plane origin must be off-screen: " + JSON.stringify(viewInfo(pl0.origin)));
    const gpP = sectionGizmo._activeGizmoPos.clone();
    assert(inView(gpP, 0.85), "Planes Auto-Follow: gizmo outside NDC 0.85: " + JSON.stringify(viewInfo(gpP)));
    assert(Math.abs(gpP.clone().sub(pl0.origin).dot(nW)) < 1e-4, "Planes Auto-Follow: gizmo not flush on cutting plane");
    assert(vnear(gpP, focus, 1e-3), "Planes Auto-Follow: expected orthogonal projection of view focus, got " + fmt(gpP));
    assert(sectionGizmo.planeMoveGroup.visible && vnear(sectionGizmo.planeMoveGroup.position, gpP, 1e-6), "planeMoveGroup not at anchor");
    assert(sectionGizmo._tetherLine.visible === false, "Tether must be hidden when anchor is flush on a visible plane");

    // 2b. Blue World +Z (EL) arrow drag in Planes Mode: ALWAYS aligned to absolute WCS (+Y in WebGL)
    const idQ = new THREE.Quaternion();
    assert(sectionGizmo.planeMoveGroup.quaternion.angleTo(idQ) < 1e-6, "planeMoveGroup must stay aligned to absolute World XYZ");
    const pWorldZ = sectionGizmo.planeMoveHandles.find(h => h.id === "plane-normal");
    const sP = sectionGizmo.planeMoveGroup.scale.x;
    const worldZDir = new THREE.Vector3(0, 1, 0);
    const q0 = gpP.clone().addScaledVector(worldZDir, 0.6 * sP);
    const qc0 = toClient(q0);
    assert(sectionGizmo.hitTest(qc0.clientX, qc0.clientY) === pWorldZ, "hitTest did not pick Blue World +Z arrow");
    sectionGizmo.onPointerDown({ button: 0, clientX: qc0.clientX, clientY: qc0.clientY });
    const planeOrigin0 = pl0.origin.clone();
    const qc1 = toClient(q0.clone().addScaledVector(worldZDir, 0.8));
    sectionGizmo._onDragMove({ clientX: qc1.clientX, clientY: qc1.clientY, shiftKey: false });
    sectionGizmo.updateScaleForCamera();
    const dPl = pl0.origin.clone().sub(planeOrigin0);
    const dGp = sectionGizmo._activeGizmoPos.clone().sub(gpP);
    assert(vnear(dPl, worldZDir.clone().multiplyScalar(0.8), 0.02), "World +Z arrow drag wrong: " + fmt(dPl));
    assert(vnear(dGp, dPl, 1e-5), "Planes gizmo jumped during drag: " + fmt(dGp) + " vs " + fmt(dPl));
    assert(Math.abs(sectionGizmo._activeGizmoPos.clone().sub(pl0.origin).dot(nW)) < 1e-4, "Gizmo left cutting plane during drag");
    endDrag();
    sectionGizmo.updateScaleForCamera();
    assert(inView(sectionGizmo._activeGizmoPos, 0.85) && Math.abs(sectionGizmo._activeGizmoPos.clone().sub(pl0.origin).dot(nW)) < 1e-4, "Planes gizmo after drag must remain on plane and in view");

    // 2b2. Desktop-host class hides top-right Save & Sync buttons (native WPF toolbar on top-left owns them)
    document.documentElement.classList.add("desktop-host");
    assert(getComputedStyle(document.getElementById("btn-save-topbar")).display === "none", "desktop-host must hide top-right Save");
    assert(getComputedStyle(document.getElementById("btn-sync-topbar")).display === "none", "desktop-host must hide top-right Sync");
    document.documentElement.classList.remove("desktop-host");

    // 2b3. Rotated Section Box still keeps Move & Rotate gizmos strictly aligned to absolute World XYZ
    sceneMgr.sectionMode = "box";
    sceneMgr.sectionBoxQuaternion.setFromAxisAngle(new THREE.Vector3(0, 1, 0), Math.PI * 0.25);
    sectionGizmo.setGizmoMode("move");
    sceneMgr.updateClippingPlanes();
    assert(sectionGizmo.boxMoveGroup.quaternion.angleTo(idQ) < 1e-6, "boxMoveGroup must stay aligned to absolute World XYZ even when Box is rotated");
    sectionGizmo.setGizmoMode("rotate");
    sceneMgr.updateClippingPlanes();
    assert(sectionGizmo.rotateGroup.quaternion.angleTo(idQ) < 1e-6, "rotateGroup must stay aligned to absolute World XYZ even when Box is rotated");
    sceneMgr.sectionMode = "planes";
    sectionGizmo.setGizmoMode("move");
    sceneMgr.updateClippingPlanes();

    // 2c. Plane far off-screen -> gizmo floats at view focus proxy + dashed tether to projected plane point
    pl0.origin.set(center.x, focus.y + 250, center.z);
    sceneMgr.updateClippingPlanes();
    sectionGizmo.updateScaleForCamera();
    assert(vnear(sectionGizmo._activeGizmoPos, focus, 1e-3), "Off-screen plane: gizmo must float at view focus, got " + fmt(sectionGizmo._activeGizmoPos));
    assert(sectionGizmo._tetherLine.visible === true, "Off-screen plane: dashed tether must be visible");
    const tAttr = sectionGizmo._tetherLine.geometry.getAttribute("position");
    assert(near(tAttr.getX(1), focus.x, 1e-3) && near(tAttr.getY(1), focus.y + 250, 1e-3) && near(tAttr.getZ(1), focus.z, 1e-3), "Tether must end at projected plane point");

    // 2d. Unlinked plane rotate revolves origin around off-plane pivot (normal + origin rigidly)
    const pivotPl = focus.clone();
    pl0.origin.copy(focus).add(new THREE.Vector3(0, 0, 3));
    pl0.normal.set(0, -1, 0);
    const qx90 = new THREE.Quaternion().setFromAxisAngle(new THREE.Vector3(1, 0, 0), Math.PI / 2);
    sceneMgr.rotateSectionPlanes(qx90, pivotPl, false);
    assert(vnear(pl0.origin, focus.clone().add(new THREE.Vector3(0, -3, 0)), 1e-4), "Unlinked plane rotate did not revolve origin around pivot: " + fmt(pl0.origin));
    assert(vnear(pl0.normal, new THREE.Vector3(0, 0, -1), 1e-4), "Unlinked plane rotate normal wrong: " + fmt(pl0.normal));
    checkLayout(vp + " Classic Planes");

    // ---------- 3. Faces (6) tangential glide toward cameraCtrl.target, strictly on each face plane ----------
    byId("btn-sec-mode-box").click();
    byId("btn-sec-gizmo-faces").click();
    assert(sectionGizmo.gizmoMode === "faces" && sectionGizmo.boxFacesGroup.visible, "Faces (6) mode not active");
    const C = focus.clone().add(new THREE.Vector3(79, 6, -5));
    sceneMgr.sectionBoxCenter.copy(C);
    sceneMgr.sectionBoxHalfSize.set(80, 15, 15);
    sceneMgr.sectionBoxQuaternion.identity();
    sceneMgr.syncSectionBoxMinMaxFromTransform();
    sceneMgr.updateClippingPlanes();
    sectionGizmo.syncFromScene();
    setOrbit(zoomCam, focus);
    assert(offScreen(C), "Faces setup: box center must be off-screen");
    assert(vnear(sectionGizmo._getLookFocusPoint(), cameraCtrl.target, 1e-6), "Orbit look focus must equal cameraCtrl.target");
    const hsF = sceneMgr.sectionBoxHalfSize.clone();
    const lf = cameraCtrl.target.clone().sub(C);
    const clampT = (v, h) => Math.max(-0.85 * h, Math.min(0.85 * h, v));
    for (const h of sectionGizmo.boxFaceHandles) {
      const loc = h.group.position.clone().sub(C);
      const ax = h.axis;
      assert(near(loc[ax], h.sign * hsF[ax], 1e-4), h.id + " left its face plane: " + loc[ax].toFixed(4) + " vs " + (h.sign * hsF[ax]));
      for (const t of ["x", "y", "z"]) {
        if (t === ax) continue;
        assert(near(loc[t], clampT(lf[t], hsF[t]), 1e-4), h.id + " tangential " + t + " not glided toward target: " + loc[t].toFixed(3) + " vs " + clampT(lf[t], hsF[t]).toFixed(3));
        assert(Math.abs(loc[t]) <= 0.85 * hsF[t] + 1e-4, h.id + " tangential " + t + " exceeds 85% face extent");
      }
      const faceCenter = C.clone();
      faceCenter[ax] += h.sign * hsF[ax];
      assert(h.group.position.distanceTo(cameraCtrl.target) < faceCenter.distanceTo(cameraCtrl.target) - 1e-3, h.id + " did not glide toward view focus");
    }
    const faceNegX = sectionGizmo.boxFaceHandles.find(h => h.id === "face-x");
    assert(vnear(faceNegX.group.position, focus.clone().add(new THREE.Vector3(-1, 0, 0)), 1e-3), "face-x handle should sit 1 m beside zoomed focus: " + fmt(faceNegX.group.position));
    assert(inView(faceNegX.group.position, 0.85), "Nearby face-x handle must stay on-screen while zoomed in");

    // 3b. Drag face-x outward 0.5 m: handle tracks cursor 1:1 (tangential frozen), stays on its face plane
    const sF = faceNegX.group.scale.x;
    const dirF = new THREE.Vector3(-1, 0, 0);
    const hStart = faceNegX.group.position.clone();
    const f0 = hStart.clone().addScaledVector(dirF, 0.45 * sF);
    const fc0 = toClient(f0);
    assert(sectionGizmo.hitTest(fc0.clientX, fc0.clientY) === faceNegX, "hitTest did not pick face-x arrow");
    sectionGizmo.onPointerDown({ button: 0, clientX: fc0.clientX, clientY: fc0.clientY });
    const fc1 = toClient(f0.clone().addScaledVector(dirF, 0.5));
    sectionGizmo._onDragMove({ clientX: fc1.clientX, clientY: fc1.clientY, shiftKey: false });
    sectionGizmo.updateScaleForCamera();
    assert(near(sceneMgr.sectionBoxHalfSize.x, 80.25, 0.01) && near(sceneMgr.sectionBoxCenter.x, C.x - 0.25, 0.01), "Face-x resize wrong: hs.x=" + sceneMgr.sectionBoxHalfSize.x.toFixed(3) + " cx=" + sceneMgr.sectionBoxCenter.x.toFixed(3));
    assert(vnear(faceNegX.group.position, hStart.clone().addScaledVector(dirF, 0.5), 0.01), "Face-x handle jumped during drag: " + fmt(faceNegX.group.position));
    assert(near(faceNegX.group.position.x - sceneMgr.sectionBoxCenter.x, -sceneMgr.sectionBoxHalfSize.x, 1e-4), "Dragged face handle left its face plane");
    endDrag();

    // ---------- 4. Place Gizmo button + Ctrl+Click pivot + 90-degree Box rotation around the placed pivot ----------
    byId("btn-sec-gizmo-move").click();
    const C0 = focus.clone().add(new THREE.Vector3(3, 0, 0));
    sceneMgr.sectionBoxCenter.copy(C0);
    sceneMgr.sectionBoxHalfSize.set(2, 2, 2);
    sceneMgr.sectionBoxQuaternion.identity();
    sceneMgr.syncSectionBoxMinMaxFromTransform();
    sceneMgr.updateClippingPlanes();
    ui._syncSectionUIFromScene(false);
    setOrbit(zoomCam, focus);

    const origPick = picker.pick3DPoint.bind(picker);
    const origNoDrag = cameraCtrl.wasClickWithoutDrag.bind(cameraCtrl);
    cameraCtrl.wasClickWithoutDrag = () => true;

    // 4a. Place Gizmo button -> section-place-gizmo pick tool
    byId("btn-sec-place-gizmo").click();
    assert(ui.activeTool === "section-place-gizmo" && byId("btn-sec-place-gizmo").classList.contains("active"), "Place Gizmo tool did not activate");
    const Ppre = focus.clone().add(new THREE.Vector3(-0.4, 0, 0.2));
    picker.pick3DPoint = () => ({ pointGl: Ppre.clone(), compId: 1, snapType: "vertex" });
    sectionGizmo._lastDragEndTime = 0;
    const pcPre = toClient(Ppre);
    ui._onCanvasClick({ clientX: pcPre.clientX, clientY: pcPre.clientY, ctrlKey: false, metaKey: false, shiftKey: false, altKey: false });
    assert(vnear(sectionGizmo.customPivotGl, Ppre, 1e-6), "Place Gizmo tool did not pin custom pivot");
    assert(ui.activeTool === "select" && !byId("btn-sec-place-gizmo").classList.contains("active"), "Place Gizmo tool must return to select after placement");

    // 4b. Ctrl+Click shortcut re-pins pivot without toggling selection
    const P = focus.clone().add(new THREE.Vector3(0, 0.5, 1));
    const selBefore = JSON.stringify(Array.from(sceneMgr.selectedCompIds || []));
    picker.pick3DPoint = () => ({ pointGl: P.clone(), compId: 1, snapType: "surface" });
    sectionGizmo._lastDragEndTime = 0;
    const pc = toClient(P);
    ui._onCanvasClick({ clientX: pc.clientX, clientY: pc.clientY, ctrlKey: true, metaKey: false, shiftKey: false, altKey: false });
    picker.pick3DPoint = origPick;
    cameraCtrl.wasClickWithoutDrag = origNoDrag;
    assert(vnear(sectionGizmo.customPivotGl, P, 1e-6), "Ctrl+Click did not place custom pivot: " + fmt(sectionGizmo.customPivotGl));
    assert(JSON.stringify(Array.from(sceneMgr.selectedCompIds || [])) === selBefore, "Ctrl+Click gizmo placement must not toggle selection");
    assert(hud.textContent.includes("Gizmo Pivot Placed"), "Ctrl+Click confirmation toast missing: " + hud.textContent);
    sectionGizmo.updateScaleForCamera();
    assert(vnear(sectionGizmo._activeGizmoPos, P, 1e-6) && vnear(sectionGizmo.boxMoveGroup.position, P, 1e-6), "Move triad not anchored at placed pivot");

    // 4c. Rotate rings centered on pivot; real ray-picked rot-z (CAD Z = WebGL +Y) ring drag 90 deg (Shift 5-deg snap)
    byId("btn-sec-gizmo-rotate").click();
    sectionGizmo.updateScaleForCamera();
    assert(sectionGizmo.gizmoMode === "rotate" && vnear(sectionGizmo.rotateGroup.position, P, 1e-6), "Rotate rings not centered on placed pivot");
    const rotZ = sectionGizmo.rotateHandles.find(h => h.id === "rot-z");
    const sR = sectionGizmo.rotateGroup.scale.x;
    const axY = new THREE.Vector3(0, 1, 0);
    const d0 = new THREE.Vector3(Math.SQRT1_2, 0, Math.SQRT1_2);
    const rc0 = toClient(P.clone().addScaledVector(d0, sR));
    assert(sectionGizmo.hitTest(rc0.clientX, rc0.clientY) === rotZ, "hitTest did not pick rot-z ring");
    sectionGizmo.onPointerDown({ button: 0, clientX: rc0.clientX, clientY: rc0.clientY });
    const d1 = d0.clone().applyAxisAngle(axY, Math.PI / 2);
    const rc1 = toClient(P.clone().addScaledVector(d1, sR));
    sectionGizmo._onDragMove({ clientX: rc1.clientX, clientY: rc1.clientY, shiftKey: true });
    sectionGizmo.updateScaleForCamera();
    const q90 = new THREE.Quaternion().setFromAxisAngle(axY, Math.PI / 2);
    const expC = C0.clone().sub(P).applyQuaternion(q90).add(P);
    assert(vnear(sceneMgr.sectionBoxCenter, expC, 1e-3), "Box center did not revolve around placed pivot: " + fmt(sceneMgr.sectionBoxCenter) + " expected " + fmt(expC));
    assert(Math.abs(Math.abs(sceneMgr.sectionBoxQuaternion.dot(q90)) - 1) < 1e-5, "Box quaternion not rotated 90 deg about CAD Z");
    assert(near(sceneMgr.sectionBoxCenter.distanceTo(P), C0.distanceTo(P), 1e-4), "Pivot rotation changed box-to-pivot radius");
    assert(vnear(sectionGizmo._activeGizmoPos, P, 1e-6) && vnear(sectionGizmo.customPivotGl, P, 1e-6), "Pivot / gizmo moved during rotation");
    assert(hud.style.display === "block" && hud.textContent.length > 0, "Rotate drag HUD missing");
    endDrag();

    // 4d. Reset clears custom pivot
    byId("btn-sec-reset").click();
    assert(sectionGizmo.customPivotGl === null, "Reset must clear custom pivot");
    byId("btn-sec-gizmo-move").click();

    // ---------- 5. Fit to View: Box wraps tight cube around zoomed view focus; Planes snaps active plane to focus ----------
    sceneMgr.resetSectionBox(true);
    ui._syncSectionUIFromScene(false);
    sectionGizmo.setCustomPivot(focus.clone().add(new THREE.Vector3(0.3, 0, 0)));
    setOrbit(zoomCam, focus);
    const fullHalf = sceneMgr.sectionBoxHalfSize.clone();
    byId("btn-sec-fit-view").click();
    const radiusF = cam.position.distanceTo(focus) * Math.tan((cam.fov * Math.PI) / 360);
    const expHalf = Math.max(1.5, Math.min(Math.max(1.5, Math.max(2.0, bsize.length()) * 0.45), radiusF * 0.65));
    const hsFit = sceneMgr.sectionBoxHalfSize;
    assert(vnear(sceneMgr.sectionBoxCenter, focus, 1e-4), "Fit to View box center must equal view focus: " + fmt(sceneMgr.sectionBoxCenter));
    assert(near(hsFit.x, expHalf, 1e-4) && near(hsFit.y, expHalf, 1e-4) && near(hsFit.z, expHalf, 1e-4), "Fit to View half-size wrong: " + fmt(hsFit) + " expected " + expHalf.toFixed(4));
    assert(hsFit.x < fullHalf.x * 0.1, "Fit to View must shrink box around zoomed region: " + fmt(hsFit) + " vs full " + fmt(fullHalf));
    assert(Math.abs(sceneMgr.sectionBoxQuaternion.w) > 0.999999, "Fit to View must reset box rotation");
    assert(sceneMgr.sectionEnabled === true && byId("cb-section-enabled").checked === true, "Fit to View must enable sectioning (+UI)");
    assert(sectionGizmo.customPivotGl === null, "Fit to View must clear stale custom pivot");
    sectionGizmo.updateScaleForCamera();
    assert(vnear(sectionGizmo._activeGizmoPos, focus, 1e-4) && inView(sectionGizmo._activeGizmoPos, 0.85), "After Fit to View gizmo must sit at fitted box center in view");

    byId("btn-sec-mode-planes").click();
    const plA = sceneMgr.sectionPlanes[sceneMgr.activeSectionPlaneIndex];
    plA.origin.copy(center);
    plA.normal.set(0, 0, -1);
    plA.alignment = "Front";
    sceneMgr.updateClippingPlanes();
    setOrbit(zoomCam, focus);
    byId("btn-sec-fit-view").click();
    assert(vnear(plA.origin, focus, 1e-4), "Planes Fit to View must snap active plane origin to view focus: " + fmt(plA.origin));
    assert(vnear(plA.normal, new THREE.Vector3(0, 0, -1), 1e-6) && plA.enabled === true, "Planes Fit to View must keep normal and enable plane");

    // ---------- 6. Follow View toggle, natural anchor, and snapshot persistence ----------
    byId("btn-sec-mode-box").click();
    sceneMgr.resetSectionBox(true);
    ui._syncSectionUIFromScene(false);
    const cbFollow = byId("cb-sec-follow-view");
    cbFollow.checked = false;
    cbFollow.dispatchEvent(new Event("change"));
    assert(sectionGizmo.followView === false && sceneMgr.sectionFollowView === false, "Follow View checkbox did not disable followView");
    setOrbit(zoomCam, focus);
    assert(vnear(sectionGizmo._activeGizmoPos, sceneMgr.sectionBoxCenter, 1e-6), "Follow View OFF must anchor at natural sectionBoxCenter");
    const snap = sceneMgr.getSectionStateSnapshot();
    assert(snap.followView === false, "Snapshot must persist followView=false");
    snap.followView = true;
    sceneMgr.restoreSectionStateSnapshot(snap);
    ui._syncSectionUIFromScene(false);
    sectionGizmo.updateScaleForCamera();
    assert(sectionGizmo.followView === true && cbFollow.checked === true, "restoreSectionStateSnapshot did not restore followView (+checkbox)");
    assert(inView(sectionGizmo._activeGizmoPos, 0.85), "Restored followView must re-anchor gizmo in view");

    // ---------- 7. Clean-boot sanitization of new gizmo UI state ----------
    byId("btn-sec-gizmo-faces").click();
    cbFollow.checked = false;
    cbFollow.dispatchEvent(new Event("change"));
    byId("btn-sec-place-gizmo").click();
    const cleanDoc = new DOMParser().parseFromString(ui._buildCleanSaveableHtml(ui._buildReviewSessionPayload(Date.now())), "text/html");
    assert(cleanDoc.getElementById("btn-sec-gizmo-move").classList.contains("active"), "Clean clone must reset Move as active gizmo");
    assert(!cleanDoc.getElementById("btn-sec-gizmo-faces").classList.contains("active"), "Clean clone leaked active Faces gizmo");
    assert(cleanDoc.getElementById("cb-sec-follow-view").hasAttribute("checked"), "Clean clone must reset Follow View checked");
    assert(!cleanDoc.getElementById("btn-sec-place-gizmo").classList.contains("active"), "Clean clone leaked active Place Gizmo tool");
    byId("btn-sec-place-gizmo").click();
    assert(ui.activeTool === "select", "Place Gizmo toggle did not return to select");

    document.title = errors.length === 0 ? "PASS_GIZMO_ANYWHERE" : ("FAIL_GIZMO[" + vp + "]:" + errors.join(" | "));
  } catch (e) {
    document.title = "FAIL_GIZMO_EX[" + vp + "]:" + (e && e.stack ? e.stack : e);
  }
})();
</script>
""";

            File.WriteAllText(htmlPath, rawHtml.Replace("</body>", script + "\n</body>"));

            foreach (var (w, h) in new[] { (1440, 900), (1280, 800) })
            {
                string result = await RunHeadlessPageAsync(htmlPath, Path.Combine(tmpDir, $"chrome_profile_{w}x{h}"), w, h);
                Assert.True(result == "<title>PASS_GIZMO_ANYWHERE</title>", $"{w}x{h}: {result}");
            }
        }
        finally
        {
            try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true); } catch { /* ignore */ }
        }
    }

    internal static RawMesh CreateSphereMesh(float radius, int latSegments, int lonSegments)
    {
        int vCount = (latSegments + 1) * (lonSegments + 1);
        float[] pos = new float[vCount * 3];
        int p = 0;

        for (int lat = 0; lat <= latSegments; lat++)
        {
            float theta = lat * MathF.PI / latSegments;
            float sinTheta = MathF.Sin(theta);
            float cosTheta = MathF.Cos(theta);

            for (int lon = 0; lon <= lonSegments; lon++)
            {
                float phi = lon * 2f * MathF.PI / lonSegments;
                pos[p++] = radius * sinTheta * MathF.Cos(phi);
                pos[p++] = radius * sinTheta * MathF.Sin(phi);
                pos[p++] = radius * cosTheta;
            }
        }

        var indices = new List<int>(latSegments * lonSegments * 6);
        int stride = lonSegments + 1;
        for (int lat = 0; lat < latSegments; lat++)
        {
            for (int lon = 0; lon < lonSegments; lon++)
            {
                int first = lat * stride + lon;
                int second = first + stride;
                indices.Add(first);
                indices.Add(second);
                indices.Add(first + 1);

                indices.Add(second);
                indices.Add(second + 1);
                indices.Add(first + 1);
            }
        }

        return new RawMesh { Positions = pos, Indices = indices.ToArray() };
    }

    internal static RawMesh CreateBoxMesh(float sx, float sy, float sz)
    {
        float hx = sx * 0.5f, hy = sy * 0.5f, hz = sz * 0.5f;
        float[] pos =
        {
            -hx, -hy, -hz,   hx, -hy, -hz,   hx,  hy, -hz,  -hx,  hy, -hz,
            -hx, -hy,  hz,   hx, -hy,  hz,   hx,  hy,  hz,  -hx,  hy,  hz
        };
        int[] idx =
        {
            0, 2, 1,  0, 3, 2, // bottom
            4, 5, 6,  4, 6, 7, // top
            0, 1, 5,  0, 5, 4, // front
            2, 3, 7,  2, 7, 6, // back
            0, 4, 7,  0, 7, 3, // left
            1, 2, 6,  1, 6, 5  // right
        };
        return new RawMesh { Positions = pos, Indices = idx };
    }
}
