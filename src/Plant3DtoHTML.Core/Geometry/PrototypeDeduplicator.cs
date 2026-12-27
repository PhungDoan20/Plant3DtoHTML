using Plant3DtoHTML.Core.Models;

namespace Plant3DtoHTML.Core.Geometry;

/// <summary>
/// Compiles a RawSceneData into a normalized, origin-recentered CompiledScene:
/// - Computes global double-precision WorldOriginCad and component bounding boxes / COP / BOP / TOP
/// - Deduplicates repeated parts by explicit symbol/block key AND geometric signature hash
/// - Separates single-use meshes into spatially coherent batches via SpatialMeshBatcher
/// </summary>
public static class SceneCompiler
{
    public static CompiledScene Compile(RawSceneData raw, ExportOptions options)
    {
        double metersPerUnit = raw.MetersPerUnit > 0
            ? raw.MetersPerUnit
            : CoordinateConverter.GetMetersPerUnit(raw.SourceUnit);

        var compById = new Dictionary<int, ComponentRecord>(raw.Components.Count);
        foreach (var c in raw.Components)
        {
            compById[c.CompId] = c;
        }

        // 1. Update component CAD bounding boxes and pipe metrics (COP, BOP, TOP, Length)
        BBox3d globalBBoxCad = BBox3d.CreateEmpty();

        foreach (var pipe in raw.Pipes)
        {
            double r = Math.Max(pipe.OuterRadiusCad, options.IncludeInsulation ? pipe.InsulationRadiusCad : 0.0);
            BBox3d pipeBox = BBox3d.CreateEmpty();
            pipeBox.Expand(pipe.StartCad.X - r, pipe.StartCad.Y - r, pipe.StartCad.Z - r);
            pipeBox.Expand(pipe.StartCad.X + r, pipe.StartCad.Y + r, pipe.StartCad.Z + r);
            pipeBox.Expand(pipe.EndCad.X - r, pipe.EndCad.Y - r, pipe.EndCad.Z - r);
            pipeBox.Expand(pipe.EndCad.X + r, pipe.EndCad.Y + r, pipe.EndCad.Z + r);
            globalBBoxCad.Merge(in pipeBox);

            if (compById.TryGetValue(pipe.CompId, out var comp))
            {
                var merged = comp.WorldBBoxCad;
                merged.Merge(in pipeBox);
                comp.WorldBBoxCad = merged;

                double minZ = Math.Min(pipe.StartCad.Z, pipe.EndCad.Z);
                double maxZ = Math.Max(pipe.StartCad.Z, pipe.EndCad.Z);
                comp.CopElevation = 0.5 * (pipe.StartCad.Z + pipe.EndCad.Z);
                comp.BopElevation = minZ - pipe.OuterRadiusCad;
                comp.TopElevation = maxZ + pipe.OuterRadiusCad;
                comp.PipeLength = pipe.StartCad.DistanceTo(pipe.EndCad);
            }
        }

        foreach (var part in raw.PartGeometries)
        {
            if (part.MeshCad.IsEmpty) continue;
            BBox3d partBox = ComputePartWorldBBoxCad(part);
            globalBBoxCad.Merge(in partBox);

            if (compById.TryGetValue(part.CompId, out var comp))
            {
                var merged = comp.WorldBBoxCad;
                merged.Merge(in partBox);
                comp.WorldBBoxCad = merged;
            }
        }

        if (options.IncludeInsulation)
        {
            foreach (var insPart in raw.InsulationPartGeometries)
            {
                if (insPart.MeshCad.IsEmpty) continue;
                BBox3d insBox = ComputePartWorldBBoxCad(insPart);
                globalBBoxCad.Merge(in insBox);
            }
        }

        foreach (var comp in raw.Components)
        {
            if (comp.WorldBBoxCad.IsValid)
            {
                globalBBoxCad.Merge(comp.WorldBBoxCad);
                if (double.IsNaN(comp.CopElevation) &&
                    string.Equals(comp.Category, "Piping", StringComparison.OrdinalIgnoreCase))
                {
                    comp.CopElevation = comp.WorldBBoxCad.Center.Z;
                    comp.BopElevation = comp.WorldBBoxCad.MinZ;
                    comp.TopElevation = comp.WorldBBoxCad.MaxZ;
                }
            }
        }

        bool hasValidFixedOrigin = options.FixedWorldOriginCad.HasValue &&
            double.IsFinite(options.FixedWorldOriginCad.Value.X) &&
            double.IsFinite(options.FixedWorldOriginCad.Value.Y) &&
            double.IsFinite(options.FixedWorldOriginCad.Value.Z);

        Vec3d originCad = hasValidFixedOrigin
            ? options.FixedWorldOriginCad!.Value
            : (globalBBoxCad.IsValid
                ? new Vec3d(
                    Math.Round(globalBBoxCad.Center.X),
                    Math.Round(globalBBoxCad.Center.Y),
                    Math.Round(globalBBoxCad.Center.Z))
                : Vec3d.Zero);

        // Compute WebGL bounding box for each component
        foreach (var comp in raw.Components)
        {
            if (comp.WorldBBoxCad.IsValid)
            {
                Vec3f minGl = CoordinateConverter.CadToWebGlPoint(
                    new Vec3d(comp.WorldBBoxCad.MinX, comp.WorldBBoxCad.MaxY, comp.WorldBBoxCad.MinZ),
                    originCad, metersPerUnit);
                Vec3f maxGl = CoordinateConverter.CadToWebGlPoint(
                    new Vec3d(comp.WorldBBoxCad.MaxX, comp.WorldBBoxCad.MinY, comp.WorldBBoxCad.MaxZ),
                    originCad, metersPerUnit);
                comp.WebGlBBoxMeters = new float[]
                {
                    MathF.Min(minGl.X, maxGl.X),
                    MathF.Min(minGl.Y, maxGl.Y),
                    MathF.Min(minGl.Z, maxGl.Z),
                    MathF.Max(minGl.X, maxGl.X),
                    MathF.Max(minGl.Y, maxGl.Y),
                    MathF.Max(minGl.Z, maxGl.Z)
                };
            }
        }

        // 2. Compile Parametric Pipes
        var compiledPipes = new List<CompiledPipe>(raw.Pipes.Count);
        int cylSegs = options.GetCylinderSegments();
        long totalTriangles = 0;

        foreach (var p in raw.Pipes)
        {
            Vec3f p0 = CoordinateConverter.CadToWebGlPoint(p.StartCad, originCad, metersPerUnit);
            Vec3f p1 = CoordinateConverter.CadToWebGlPoint(p.EndCad, originCad, metersPerUnit);
            float outerR = (float)(p.OuterRadiusCad * metersPerUnit);
            float insulR = (options.IncludeInsulation && p.InsulationRadiusCad > p.OuterRadiusCad)
                ? (float)(p.InsulationRadiusCad * metersPerUnit)
                : 0f;

            if (outerR <= 1e-6f) continue;
            compiledPipes.Add(new CompiledPipe(p.CompId, p0, p1, outerR, insulR));
            totalTriangles += cylSegs * 2;
            if (insulR > outerR) totalTriangles += cylSegs * 2;
        }

        // 3. Deduplicate Prototypes vs Unique Meshes & Spatially Batch (Bare + Fitting Insulation)
        CompilePartStream(
            raw.PartGeometries,
            originCad,
            metersPerUnit,
            options,
            out var compiledPrototypes,
            out var compiledInstances,
            out var compiledBatches,
            out long bareStreamTris);
        totalTriangles += bareStreamTris;

        List<CompiledPrototype> insulPrototypes;
        List<CompiledInstance> insulInstances;
        List<CompiledBatch> insulBatches;
        if (options.IncludeInsulation && raw.InsulationPartGeometries.Count > 0)
        {
            CompilePartStream(
                raw.InsulationPartGeometries,
                originCad,
                metersPerUnit,
                options,
                out insulPrototypes,
                out insulInstances,
                out insulBatches,
                out long insulStreamTris);
            totalTriangles += insulStreamTris;
        }
        else
        {
            insulPrototypes = new List<CompiledPrototype>();
            insulInstances = new List<CompiledInstance>();
            insulBatches = new List<CompiledBatch>();
        }

        return new CompiledScene
        {
            ModelTitle = raw.ModelTitle,
            SourceUnit = raw.SourceUnit,
            MetersPerUnit = metersPerUnit,
            CylinderSegments = cylSegs,
            WorldOriginCad = originCad,
            WorldBBoxCad = globalBBoxCad,
            Components = raw.Components,
            Pipes = compiledPipes,
            Prototypes = compiledPrototypes,
            Instances = compiledInstances,
            Batches = compiledBatches,
            InsulationPrototypes = insulPrototypes,
            InsulationInstances = insulInstances,
            InsulationBatches = insulBatches,
            SkippedProxies = raw.SkippedProxies,
            Warnings = new List<string>(raw.Warnings),
            TotalTriangles = totalTriangles,
            SourceLink = options.SourceLink ?? raw.SourceLink
        };
    }

    private static void CompilePartStream(
        List<CandidatePartGeometry> inputParts,
        Vec3d originCad,
        double metersPerUnit,
        ExportOptions options,
        out List<CompiledPrototype> compiledPrototypes,
        out List<CompiledInstance> compiledInstances,
        out List<CompiledBatch> compiledBatches,
        out long streamTriangles)
    {
        streamTriangles = 0;
        int maxProtoTris = options.GetMaxTrianglesPerPrototype();
        int maxCompTris = options.GetMaxTrianglesPerComponent();

        // Fold small low-instance prototype groups (n <= 4) into SpatialMeshBatcher to eliminate
        // hundreds of tiny WebGL2 InstancedMesh draw calls without bloating file size for large equipment.
        const int maxFoldInstances = 4;
        const long maxFoldTotalTriangles = 12_000;

        var explicitGroups = new Dictionary<string, List<(CandidatePartGeometry Part, Matrix4x3f TransformGl)>>(StringComparer.Ordinal);
        var geoStageCandidates = new List<(CandidatePartGeometry Part, Matrix4x3f TransformGl)>();
        var uniqueCandidates = new List<CandidatePartGeometry>();

        foreach (var rawPart in inputParts)
        {
            if (rawPart.MeshCad.IsEmpty) continue;

            if (!options.EnableInstancing)
            {
                uniqueCandidates.Add(rawPart);
                continue;
            }

            CandidatePartGeometry part = rawPart.TransformCadRowMajor4x4 != null
                ? rawPart
                : RecenterWorldPartToLocal(rawPart);

            if (part.TransformCadRowMajor4x4 == null)
            {
                uniqueCandidates.Add(part);
                continue;
            }

            Matrix4x3f matGl = CoordinateConverter.CadTransformToWebGl(
                part.TransformCadRowMajor4x4, originCad, metersPerUnit);
            bool isMirrored = matGl.Determinant3x3() < 0f;

            if (!string.IsNullOrEmpty(part.ExplicitPrototypeKey))
            {
                string expKey = isMirrored ? part.ExplicitPrototypeKey! + ":MIRROR" : part.ExplicitPrototypeKey!;
                if (!explicitGroups.TryGetValue(expKey, out var list))
                {
                    list = new List<(CandidatePartGeometry, Matrix4x3f)>();
                    explicitGroups[expKey] = list;
                }
                list.Add((part, matGl));
            }
            else
            {
                geoStageCandidates.Add((part, matGl));
            }
        }

        var confirmedProtoGroups = new List<List<(CandidatePartGeometry Part, Matrix4x3f TransformGl)>>();

        // Stage 1: Any explicit prototype key shared by >= 2 parts is kept directly;
        // singletons fall through to Stage 2 geometric signature deduplication.
        foreach (var kvp in explicitGroups)
        {
            if (kvp.Value.Count >= 2)
            {
                confirmedProtoGroups.Add(kvp.Value);
            }
            else
            {
                geoStageCandidates.Add(kvp.Value[0]);
            }
        }

        // Stage 2: Group remaining parts by float-jitter-resistant geometric signature
        var geoGroups = new Dictionary<string, List<(CandidatePartGeometry Part, Matrix4x3f TransformGl)>>(StringComparer.Ordinal);
        foreach (var item in geoStageCandidates)
        {
            bool isMirrored = item.TransformGl.Determinant3x3() < 0f;
            string geoKey = ComputeGeometricSignature(item.Part.MeshCad);
            if (isMirrored) geoKey += ":MIRROR";

            if (!geoGroups.TryGetValue(geoKey, out var list))
            {
                list = new List<(CandidatePartGeometry, Matrix4x3f)>();
                geoGroups[geoKey] = list;
            }
            list.Add(item);
        }

        foreach (var kvp in geoGroups)
        {
            if (kvp.Value.Count >= 2)
            {
                confirmedProtoGroups.Add(kvp.Value);
            }
            else
            {
                uniqueCandidates.Add(kvp.Value[0].Part);
            }
        }

        compiledPrototypes = new List<CompiledPrototype>(confirmedProtoGroups.Count);
        compiledInstances = new List<CompiledInstance>();

        foreach (var group in confirmedProtoGroups)
        {
            var samplePart = group[0].Part;

            // Fold small low-instance prototypes (n <= 4) into SpatialMeshBatcher
            if (group.Count <= maxFoldInstances &&
                (long)group.Count * samplePart.MeshCad.TriangleCount <= maxFoldTotalTriangles)
            {
                foreach (var item in group)
                {
                    uniqueCandidates.Add(item.Part);
                }
                continue;
            }

            RawMesh decimatedProtoMesh = MeshDecimator.DecimateIfNeeded(samplePart.MeshCad, maxProtoTris);
            bool isMirrored = group[0].TransformGl.Determinant3x3() < 0f;
            int protoId = compiledPrototypes.Count;
            CompiledPrototype proto = BuildCompiledPrototype(protoId, decimatedProtoMesh, metersPerUnit, isMirrored);
            compiledPrototypes.Add(proto);

            foreach (var item in group)
            {
                compiledInstances.Add(new CompiledInstance(protoId, item.Part.CompId, item.TransformGl));
                streamTriangles += proto.TriangleCount;
            }
        }

        // Enforce per-component triangle budget on unique meshes & Spatially Batch
        for (int i = 0; i < uniqueCandidates.Count; i++)
        {
            var up = uniqueCandidates[i];
            if (up.MeshCad.TriangleCount > maxCompTris)
            {
                uniqueCandidates[i] = new CandidatePartGeometry
                {
                    CompId = up.CompId,
                    ExplicitPrototypeKey = up.ExplicitPrototypeKey,
                    MeshCad = MeshDecimator.DecimateIfNeeded(up.MeshCad, maxCompTris),
                    TransformCadRowMajor4x4 = up.TransformCadRowMajor4x4
                };
            }
        }

        compiledBatches = SpatialMeshBatcher.BuildBatches(
            uniqueCandidates, originCad, metersPerUnit, options.MaxTrianglesPerBatch, out long batchTriangles);
        streamTriangles += batchTriangles;
    }

    internal static BBox3d ComputeSceneWorldBBoxCad(RawSceneData raw, bool includeInsulation)
    {
        BBox3d globalBBoxCad = BBox3d.CreateEmpty();

        foreach (var pipe in raw.Pipes)
        {
            double r = Math.Max(pipe.OuterRadiusCad, includeInsulation ? pipe.InsulationRadiusCad : 0.0);
            globalBBoxCad.Expand(pipe.StartCad.X - r, pipe.StartCad.Y - r, pipe.StartCad.Z - r);
            globalBBoxCad.Expand(pipe.StartCad.X + r, pipe.StartCad.Y + r, pipe.StartCad.Z + r);
            globalBBoxCad.Expand(pipe.EndCad.X - r, pipe.EndCad.Y - r, pipe.EndCad.Z - r);
            globalBBoxCad.Expand(pipe.EndCad.X + r, pipe.EndCad.Y + r, pipe.EndCad.Z + r);
        }

        foreach (var part in raw.PartGeometries)
        {
            if (part.MeshCad.IsEmpty) continue;
            BBox3d partBox = ComputePartWorldBBoxCad(part);
            globalBBoxCad.Merge(in partBox);
        }

        if (includeInsulation)
        {
            foreach (var insPart in raw.InsulationPartGeometries)
            {
                if (insPart.MeshCad.IsEmpty) continue;
                BBox3d insBox = ComputePartWorldBBoxCad(insPart);
                globalBBoxCad.Merge(in insBox);
            }
        }

        foreach (var comp in raw.Components)
        {
            if (comp.WorldBBoxCad.IsValid)
                globalBBoxCad.Merge(comp.WorldBBoxCad);
        }

        return globalBBoxCad;
    }

    private static BBox3d ComputePartWorldBBoxCad(CandidatePartGeometry part)
    {
        BBox3d box = BBox3d.CreateEmpty();
        float[] pos = part.MeshCad.Positions;
        double[]? m = part.TransformCadRowMajor4x4;

        if (m == null)
        {
            for (int i = 0; i + 2 < pos.Length; i += 3)
            {
                box.Expand(pos[i], pos[i + 1], pos[i + 2]);
            }
        }
        else
        {
            // Compute local bbox first, then transform 8 corners for speed on high-poly parts
            BBox3d local = BBox3d.CreateEmpty();
            for (int i = 0; i + 2 < pos.Length; i += 3)
            {
                local.Expand(pos[i], pos[i + 1], pos[i + 2]);
            }
            if (!local.IsValid) return box;

            ReadOnlySpan<double> xs = stackalloc double[2] { local.MinX, local.MaxX };
            ReadOnlySpan<double> ys = stackalloc double[2] { local.MinY, local.MaxY };
            ReadOnlySpan<double> zs = stackalloc double[2] { local.MinZ, local.MaxZ };

            foreach (double x in xs)
            {
                foreach (double y in ys)
                {
                    foreach (double z in zs)
                    {
                        double wx = m[0] * x + m[1] * y + m[2] * z + m[3];
                        double wy = m[4] * x + m[5] * y + m[6] * z + m[7];
                        double wz = m[8] * x + m[9] * y + m[10] * z + m[11];
                        box.Expand(wx, wy, wz);
                    }
                }
            }
        }
        return box;
    }

    private static CandidatePartGeometry RecenterWorldPartToLocal(CandidatePartGeometry part)
    {
        float[] pos = part.MeshCad.Positions;
        float minX = float.MaxValue, minY = float.MaxValue, minZ = float.MaxValue;
        float maxX = float.MinValue, maxY = float.MinValue, maxZ = float.MinValue;

        for (int i = 0; i + 2 < pos.Length; i += 3)
        {
            float x = pos[i], y = pos[i + 1], z = pos[i + 2];
            if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z)) continue;
            if (x < minX) minX = x;
            if (y < minY) minY = y;
            if (z < minZ) minZ = z;
            if (x > maxX) maxX = x;
            if (y > maxY) maxY = y;
            if (z > maxZ) maxZ = z;
        }

        if (minX > maxX)
            return part;

        float cx = 0.5f * (minX + maxX);
        float cy = 0.5f * (minY + maxY);
        float cz = 0.5f * (minZ + maxZ);

        float[] localPos = new float[pos.Length];
        for (int i = 0; i + 2 < pos.Length; i += 3)
        {
            localPos[i] = pos[i] - cx;
            localPos[i + 1] = pos[i + 1] - cy;
            localPos[i + 2] = pos[i + 2] - cz;
        }

        return new CandidatePartGeometry
        {
            CompId = part.CompId,
            ExplicitPrototypeKey = part.ExplicitPrototypeKey,
            MeshCad = new RawMesh
            {
                Positions = localPos,
                Normals = part.MeshCad.Normals,
                Indices = part.MeshCad.Indices
            },
            TransformCadRowMajor4x4 = new double[]
            {
                1, 0, 0, cx,
                0, 1, 0, cy,
                0, 0, 1, cz,
                0, 0, 0, 1
            }
        };
    }

    public static string ComputeGeometricSignature(RawMesh mesh)
    {
        int vCount = mesh.VertexCount;
        int iCount = mesh.Indices.Length;
        float[] pos = mesh.Positions;

        float minX = float.MaxValue, minY = float.MaxValue, minZ = float.MaxValue;
        float maxX = float.MinValue, maxY = float.MinValue, maxZ = float.MinValue;

        for (int i = 0; i + 2 < pos.Length; i += 3)
        {
            float x = pos[i], y = pos[i + 1], z = pos[i + 2];
            if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z)) continue;
            if (x < minX) minX = x;
            if (y < minY) minY = y;
            if (z < minZ) minZ = z;
            if (x > maxX) maxX = x;
            if (y > maxY) maxY = y;
            if (z > maxZ) maxZ = z;
        }

        if (minX > maxX)
            return $"GEO:{vCount}:{iCount}:EMPTY";

        float dx = maxX - minX;
        float dy = maxY - minY;
        float dz = maxZ - minZ;
        float cx = 0.5f * (minX + maxX);
        float cy = 0.5f * (minY + maxY);
        float cz = 0.5f * (minZ + maxZ);
        float maxDim = MathF.Max(1e-5f, MathF.Max(dx, MathF.Max(dy, dz)));

        double sumX = 0.0, sumY = 0.0, sumZ = 0.0;
        double sumR2 = 0.0;
        double sumXY = 0.0, sumYZ = 0.0, sumXZ = 0.0;

        for (int i = 0; i + 2 < pos.Length; i += 3)
        {
            double rx = pos[i] - cx;
            double ry = pos[i + 1] - cy;
            double rz = pos[i + 2] - cz;
            sumX += rx;
            sumY += ry;
            sumZ += rz;
            sumR2 += rx * rx + ry * ry + rz * rz;
            sumXY += rx * ry;
            sumYZ += ry * rz;
            sumXZ += rx * rz;
        }

        double invN = 1.0 / Math.Max(1, vCount);
        float mx = (float)(sumX * invN);
        float my = (float)(sumY * invN);
        float mz = (float)(sumZ * invN);
        float rms = (float)Math.Sqrt(sumR2 * invN);
        float cxy = (float)(Math.Sign(sumXY) * Math.Sqrt(Math.Abs(sumXY) * invN));
        float cyz = (float)(Math.Sign(sumYZ) * Math.Sqrt(Math.Abs(sumYZ) * invN));
        float cxz = (float)(Math.Sign(sumXZ) * Math.Sqrt(Math.Abs(sumXZ) * invN));

        // Power-of-2 quantization step scaled to part size (works across mm, in, ft, and m without 1.0 clamping)
        // with irrational phase shift (0.173205) so dyadic/decimal CAD fractions never sit on rounding boundaries.
        float refScale = MathF.Max(1e-5f, rms > 1e-5f ? rms : maxDim * 0.5f);
        int log2Step = (int)MathF.Floor(MathF.Log2(MathF.Max(1e-6f, refScale * 0.05f)) + 0.173205f);
        float qStep = MathF.Pow(2f, log2Step);

        static int Q(float val, float step) => (int)MathF.Floor(val / step + 0.673205f);

        int qDx = Q(dx, qStep);
        int qDy = Q(dy, qStep);
        int qDz = Q(dz, qStep);
        int qCx = Q(cx, qStep);
        int qCy = Q(cy, qStep);
        int qCz = Q(cz, qStep);
        int qMx = Q(mx, qStep);
        int qMy = Q(my, qStep);
        int qMz = Q(mz, qStep);
        int qRms = Q(rms, qStep);
        int qCxy = Q(cxy, qStep);
        int qCyz = Q(cyz, qStep);
        int qCxz = Q(cxz, qStep);

        return $"GEO:{vCount}:{iCount}:S{log2Step}:{qDx}x{qDy}x{qDz}:{qCx},{qCy},{qCz}:M{qMx},{qMy},{qMz}:R{qRms}:C{qCxy},{qCyz},{qCxz}";
    }

    private static CompiledPrototype BuildCompiledPrototype(
        int protoId, RawMesh meshCad, double metersPerUnit, bool flipWinding)
    {
        int vCount = meshCad.VertexCount;
        float[] posGl = new float[vCount * 3];
        float[] cadPos = meshCad.Positions;

        for (int i = 0; i < vCount; i++)
        {
            int idx = i * 3;
            Vec3f p = CoordinateConverter.CadLocalToWebGlMeters(
                cadPos[idx], cadPos[idx + 1], cadPos[idx + 2], metersPerUnit);
            posGl[idx] = p.X;
            posGl[idx + 1] = p.Y;
            posGl[idx + 2] = p.Z;
        }

        int[] indices = (int[])meshCad.Indices.Clone();
        if (flipWinding)
        {
            for (int i = 0; i + 2 < indices.Length; i += 3)
            {
                (indices[i + 1], indices[i + 2]) = (indices[i + 2], indices[i + 1]);
            }
        }

        sbyte[] octNormals = MeshNormalBuilder.ComputeOctNormalsGl(
            posGl, indices, meshCad.Normals, metersPerUnit, flipWinding);

        return new CompiledPrototype
        {
            ProtoId = protoId,
            Positions = posGl,
            OctNormals = octNormals,
            Indices = indices
        };
    }
}
