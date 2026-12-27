using Plant3DtoHTML.Core.Models;

namespace Plant3DtoHTML.Core.Geometry;

public static class MeshNormalBuilder
{
    public static sbyte[] ComputeOctNormalsGl(
        float[] positionsGl,
        int[] indices,
        float[]? cadNormals,
        double metersPerUnit,
        bool flipWinding)
    {
        int vCount = positionsGl.Length / 3;
        sbyte[] oct = new sbyte[vCount * 2];

        if (cadNormals != null && cadNormals.Length == positionsGl.Length)
        {
            float sign = flipWinding ? -1f : 1f;
            for (int i = 0; i < vCount; i++)
            {
                int idx = i * 3;
                Vec3f nGl = CoordinateConverter.CadToWebGlDirection(
                    cadNormals[idx] * sign,
                    cadNormals[idx + 1] * sign,
                    cadNormals[idx + 2] * sign);
                var (bx, by) = CoordinateConverter.OctEncodeNormal(nGl.X, nGl.Y, nGl.Z);
                oct[i * 2] = bx;
                oct[i * 2 + 1] = by;
            }
            return oct;
        }

        // Accumulate area-weighted face normals in WebGL space
        float[] acc = new float[vCount * 3];
        for (int i = 0; i + 2 < indices.Length; i += 3)
        {
            int i0 = indices[i];
            int i1 = indices[i + 1];
            int i2 = indices[i + 2];
            if ((uint)i0 >= (uint)vCount || (uint)i1 >= (uint)vCount || (uint)i2 >= (uint)vCount)
                continue;

            int p0 = i0 * 3, p1 = i1 * 3, p2 = i2 * 3;
            float ax = positionsGl[p1] - positionsGl[p0];
            float ay = positionsGl[p1 + 1] - positionsGl[p0 + 1];
            float az = positionsGl[p1 + 2] - positionsGl[p0 + 2];

            float bx = positionsGl[p2] - positionsGl[p0];
            float by = positionsGl[p2 + 1] - positionsGl[p0 + 1];
            float bz = positionsGl[p2 + 2] - positionsGl[p0 + 2];

            float nx = ay * bz - az * by;
            float ny = az * bx - ax * bz;
            float nz = ax * by - ay * bx;

            acc[p0] += nx; acc[p0 + 1] += ny; acc[p0 + 2] += nz;
            acc[p1] += nx; acc[p1 + 1] += ny; acc[p1 + 2] += nz;
            acc[p2] += nx; acc[p2 + 1] += ny; acc[p2 + 2] += nz;
        }

        for (int i = 0; i < vCount; i++)
        {
            int idx = i * 3;
            var (bx, by) = CoordinateConverter.OctEncodeNormal(acc[idx], acc[idx + 1], acc[idx + 2]);
            oct[i * 2] = bx;
            oct[i * 2 + 1] = by;
        }

        return oct;
    }
}

public static class SpatialMeshBatcher
{
    public static List<CompiledBatch> BuildBatches(
        List<CandidatePartGeometry> parts,
        Vec3d originCad,
        double metersPerUnit,
        int maxTrianglesPerBatch,
        out long totalTriangles)
    {
        totalTriangles = 0;
        var batches = new List<CompiledBatch>();
        if (parts.Count == 0) return batches;

        // Transform each unique part into WebGL world-relative coordinates and compute its centroid for spatial sorting
        var transformedParts = new List<(int CompId, float[] PosGl, sbyte[] OctNorm, int[] Indices, Vec3f Centroid)>(parts.Count);

        foreach (var part in parts)
        {
            var mesh = part.MeshCad;
            if (mesh.IsEmpty) continue;

            int vCount = mesh.VertexCount;
            float[] posGl = new float[vCount * 3];
            float[] cadPos = mesh.Positions;
            double[]? m = part.TransformCadRowMajor4x4;
            bool flipWinding = false;

            float sumX = 0f, sumY = 0f, sumZ = 0f;

            if (m == null)
            {
                for (int i = 0; i < vCount; i++)
                {
                    int idx = i * 3;
                    Vec3f p = CoordinateConverter.CadToWebGlPoint(
                        new Vec3d(cadPos[idx], cadPos[idx + 1], cadPos[idx + 2]),
                        originCad, metersPerUnit);
                    posGl[idx] = p.X;
                    posGl[idx + 1] = p.Y;
                    posGl[idx + 2] = p.Z;
                    sumX += p.X; sumY += p.Y; sumZ += p.Z;
                }
            }
            else
            {
                Matrix4x3f matGl = CoordinateConverter.CadTransformToWebGl(m, originCad, metersPerUnit);
                flipWinding = matGl.Determinant3x3() < 0f;

                for (int i = 0; i < vCount; i++)
                {
                    int idx = i * 3;
                    Vec3f localGl = CoordinateConverter.CadLocalToWebGlMeters(
                        cadPos[idx], cadPos[idx + 1], cadPos[idx + 2], metersPerUnit);
                    Vec3f worldGl = matGl.TransformPoint(localGl.X, localGl.Y, localGl.Z);
                    posGl[idx] = CoordinateConverter.QuantizeMeters(worldGl.X);
                    posGl[idx + 1] = CoordinateConverter.QuantizeMeters(worldGl.Y);
                    posGl[idx + 2] = CoordinateConverter.QuantizeMeters(worldGl.Z);
                    sumX += posGl[idx]; sumY += posGl[idx + 1]; sumZ += posGl[idx + 2];
                }
            }

            int[] indices = (int[])mesh.Indices.Clone();
            if (flipWinding)
            {
                for (int i = 0; i + 2 < indices.Length; i += 3)
                {
                    (indices[i + 1], indices[i + 2]) = (indices[i + 2], indices[i + 1]);
                }
            }

            sbyte[] octNorm = MeshNormalBuilder.ComputeOctNormalsGl(
                posGl, indices, null, metersPerUnit, false);

            float invV = 1.0f / vCount;
            transformedParts.Add((
                part.CompId,
                posGl,
                octNorm,
                indices,
                new Vec3f(sumX * invV, sumY * invV, sumZ * invV)));
        }

        // Sort parts spatially along coarse 16m grid cells so nearby parts share batches (improves GPU frustum culling)
        transformedParts.Sort((a, b) =>
        {
            int gxA = (int)MathF.Floor(a.Centroid.X * 0.0625f);
            int gxB = (int)MathF.Floor(b.Centroid.X * 0.0625f);
            int cmp = gxA.CompareTo(gxB);
            if (cmp != 0) return cmp;

            int gzA = (int)MathF.Floor(a.Centroid.Z * 0.0625f);
            int gzB = (int)MathF.Floor(b.Centroid.Z * 0.0625f);
            cmp = gzA.CompareTo(gzB);
            if (cmp != 0) return cmp;

            return a.Centroid.Y.CompareTo(b.Centroid.Y);
        });

        var curPos = new List<float>();
        var curNorm = new List<sbyte>();
        var curCompIds = new List<uint>();
        var curIndices = new List<uint>();
        int curTriangles = 0;

        void FlushBatch()
        {
            if (curIndices.Count == 0) return;
            batches.Add(new CompiledBatch
            {
                BatchId = batches.Count,
                Positions = curPos.ToArray(),
                OctNormals = curNorm.ToArray(),
                VertexCompIds = curCompIds.ToArray(),
                Indices = curIndices.ToArray()
            });
            curPos.Clear();
            curNorm.Clear();
            curCompIds.Clear();
            curIndices.Clear();
            curTriangles = 0;
        }

        foreach (var item in transformedParts)
        {
            int partTriCount = item.Indices.Length / 3;
            if (curTriangles > 0 && curTriangles + partTriCount > maxTrianglesPerBatch)
            {
                FlushBatch();
            }

            uint baseVertex = (uint)(curPos.Count / 3);
            int vCount = item.PosGl.Length / 3;

            curPos.AddRange(item.PosGl);
            curNorm.AddRange(item.OctNorm);
            uint cid = (uint)item.CompId;
            for (int v = 0; v < vCount; v++)
            {
                curCompIds.Add(cid);
            }

            foreach (int idx in item.Indices)
            {
                curIndices.Add(baseVertex + (uint)idx);
            }

            curTriangles += partTriCount;
            totalTriangles += partTriCount;
        }

        FlushBatch();
        return batches;
    }
}
