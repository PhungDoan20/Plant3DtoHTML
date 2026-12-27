using Plant3DtoHTML.Core.Models;

namespace Plant3DtoHTML.Core.Geometry;

/// <summary>
/// Fast O(V + T) 3D spatial vertex-clustering mesh decimator with unique-surface-area
/// and bounding-box preservation guards.
/// Prevents over-tessellated dense BRep solids from blowing up triangle counts while protecting
/// slender multi-subsolid structural assemblies (ladders, railings, curved handrails, pipe supports)
/// from isotropic voxel shredding.
/// </summary>
public static class MeshDecimator
{
    private const double MinAreaRetention = 0.88;
    private const double MaxAreaRetention = 1.12;
    private const double MinAxisRetention = 0.88;

    public static RawMesh DecimateIfNeeded(RawMesh mesh, int maxTriangles)
    {
        if (mesh == null || mesh.IsEmpty || maxTriangles <= 0 || mesh.TriangleCount <= maxTriangles)
            return mesh!;

        float[] pos = mesh.Positions;
        int vCount = mesh.VertexCount;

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
            return mesh;

        float dx = maxX - minX;
        float dy = maxY - minY;
        float dz = maxZ - minZ;
        float maxDim = MathF.Max(1e-5f, MathF.Max(dx, MathF.Max(dy, dz)));

        double origUniqueArea = ComputeUniqueSurfaceArea(mesh, minX, minY, minZ, maxDim);
        if (origUniqueArea <= 1e-12)
            return mesh;

        int gridRes = Math.Clamp((int)MathF.Sqrt(maxTriangles * 1.6f), 4, 256);
        RawMesh bestValid = mesh;
        bool anySafeReduction = false;
        bool triedFiner = false;

        for (int iter = 0; iter < 6; iter++)
        {
            RawMesh candidate = ClusterPass(
                mesh, minX, minY, minZ, maxDim, gridRes,
                out double candArea, out float cDx, out float cDy, out float cDz);

            bool fidelityOk = !candidate.IsEmpty &&
                              IsFidelityPreserved(origUniqueArea, candArea, dx, dy, dz, cDx, cDy, cDz, maxDim);

            if (!fidelityOk)
            {
                // Current voxel cell (maxDim / gridRes) collapsed thin geometry (e.g. ladder rungs / handrail tubes).
                // Try a finer grid if we haven't found any safe reduction yet; never step coarser!
                if (!anySafeReduction && !triedFiner && gridRes < 256)
                {
                    int finerRes = Math.Min(256, Math.Max(gridRes * 2, gridRes + 48));
                    if (finerRes > gridRes)
                    {
                        gridRes = finerRes;
                        if (gridRes >= 256) triedFiner = true;
                        continue;
                    }
                }
                break;
            }

            if (candidate.TriangleCount < bestValid.TriangleCount)
            {
                bestValid = candidate;
                anySafeReduction = true;
            }

            if (candidate.TriangleCount <= maxTriangles)
                return candidate;

            if (gridRes <= 3)
                break;

            // If we stepped finer to protect thin features, stop stepping coarser back into the failed zone
            if (triedFiner)
                break;

            float ratio = MathF.Sqrt((float)maxTriangles / candidate.TriangleCount) * 0.85f;
            int nextRes = Math.Clamp((int)MathF.Floor(gridRes * ratio), 3, gridRes - 1);
            gridRes = nextRes;
        }

        // Only invoke area-cap emergency safeguard on truly pathological meshes (> 120k tris and > 8x budget),
        // never punching holes into normal ladders, handrails, valves, or equipment.
        int hardEmergencyCap = Math.Max(maxTriangles * 8, 120_000);
        if (bestValid.TriangleCount > hardEmergencyCap)
        {
            return CapTrianglesByArea(bestValid, Math.Max(maxTriangles, 30_000));
        }

        return bestValid;
    }

    private static bool IsFidelityPreserved(
        double origUniqueArea,
        double candArea,
        float dx, float dy, float dz,
        float cDx, float cDy, float cDz,
        float maxDim)
    {
        double areaRatio = candArea / origUniqueArea;
        if (areaRatio < MinAreaRetention || areaRatio > MaxAreaRetention)
            return false;

        float sigThresh = maxDim * 0.015f;
        if (dx >= sigThresh && cDx < dx * MinAxisRetention) return false;
        if (dy >= sigThresh && cDy < dy * MinAxisRetention) return false;
        if (dz >= sigThresh && cDz < dz * MinAxisRetention) return false;

        return true;
    }

    private static double ComputeUniqueSurfaceArea(
        RawMesh mesh,
        float minX, float minY, float minZ,
        float maxDim)
    {
        float[] pos = mesh.Positions;
        int[] idx = mesh.Indices;
        int vCount = mesh.VertexCount;
        double invQ = 10000.0 / maxDim;

        // Deduplicate exact coincident triangles (e.g. stacked multi-shell duplicates) while counting
        // distinct geometric surfaces (such as individual ladder rungs or handrail segments) in full.
        var seenUniqueTris = new HashSet<(long, long, long)>(Math.Min(mesh.TriangleCount, 65536));
        double totalArea = 0.0;

        static long PackVertex(float x, float y, float z, float mx, float my, float mz, double invQuant)
        {
            long qx = Math.Clamp((long)Math.Round((x - mx) * invQuant), 0, 0xFFFFF);
            long qy = Math.Clamp((long)Math.Round((y - my) * invQuant), 0, 0xFFFFF);
            long qz = Math.Clamp((long)Math.Round((z - mz) * invQuant), 0, 0xFFFFF);
            return (qx << 40) | (qy << 20) | qz;
        }

        for (int i = 0; i + 2 < idx.Length; i += 3)
        {
            int i0 = idx[i], i1 = idx[i + 1], i2 = idx[i + 2];
            if ((uint)i0 >= (uint)vCount || (uint)i1 >= (uint)vCount || (uint)i2 >= (uint)vCount)
                continue;

            int p0 = i0 * 3, p1 = i1 * 3, p2 = i2 * 3;
            long k0 = PackVertex(pos[p0], pos[p0 + 1], pos[p0 + 2], minX, minY, minZ, invQ);
            long k1 = PackVertex(pos[p1], pos[p1 + 1], pos[p1 + 2], minX, minY, minZ, invQ);
            long k2 = PackVertex(pos[p2], pos[p2 + 1], pos[p2 + 2], minX, minY, minZ, invQ);

            if (k0 == k1 || k1 == k2 || k2 == k0) continue;

            if (k0 > k1) (k0, k1) = (k1, k0);
            if (k1 > k2) (k1, k2) = (k2, k1);
            if (k0 > k1) (k0, k1) = (k1, k0);

            if (!seenUniqueTris.Add((k0, k1, k2)))
                continue;

            double ux = pos[p1] - pos[p0], uy = pos[p1 + 1] - pos[p0 + 1], uz = pos[p1 + 2] - pos[p0 + 2];
            double vx = pos[p2] - pos[p0], vy = pos[p2 + 1] - pos[p0 + 1], vz = pos[p2 + 2] - pos[p0 + 2];
            double nx = uy * vz - uz * vy;
            double ny = uz * vx - ux * vz;
            double nz = ux * vy - uy * vx;
            totalArea += 0.5 * Math.Sqrt(nx * nx + ny * ny + nz * nz);
        }

        return totalArea;
    }

    private static RawMesh ClusterPass(
        RawMesh mesh,
        float minX,
        float minY,
        float minZ,
        float maxDim,
        int gridRes,
        out double candArea,
        out float candDx,
        out float candDy,
        out float candDz)
    {
        candArea = 0.0;
        candDx = 0f; candDy = 0f; candDz = 0f;

        float[] inPos = mesh.Positions;
        float[]? inNorm = mesh.Normals;
        int[] inIdx = mesh.Indices;
        int vCount = mesh.VertexCount;
        bool hasNormals = inNorm != null && inNorm.Length == inPos.Length;

        float invCell = gridRes / maxDim;
        var cellToCluster = new Dictionary<long, int>(Math.Min(vCount, gridRes * gridRes * 2));
        var vertexCluster = new int[vCount];

        var sumX = new List<double>();
        var sumY = new List<double>();
        var sumZ = new List<double>();
        var counts = new List<int>();

        List<float>? sumNx = hasNormals ? new List<float>() : null;
        List<float>? sumNy = hasNormals ? new List<float>() : null;
        List<float>? sumNz = hasNormals ? new List<float>() : null;

        for (int v = 0; v < vCount; v++)
        {
            int p = v * 3;
            float x = inPos[p];
            float y = inPos[p + 1];
            float z = inPos[p + 2];

            int gx = Math.Clamp((int)MathF.Floor((x - minX) * invCell), 0, gridRes);
            int gy = Math.Clamp((int)MathF.Floor((y - minY) * invCell), 0, gridRes);
            int gz = Math.Clamp((int)MathF.Floor((z - minZ) * invCell), 0, gridRes);

            long key = ((long)gx << 40) | ((long)gy << 20) | (uint)gz;
            if (!cellToCluster.TryGetValue(key, out int cid))
            {
                cid = sumX.Count;
                cellToCluster[key] = cid;
                sumX.Add(x);
                sumY.Add(y);
                sumZ.Add(z);
                counts.Add(1);
                if (hasNormals)
                {
                    sumNx!.Add(inNorm![p]);
                    sumNy!.Add(inNorm[p + 1]);
                    sumNz!.Add(inNorm[p + 2]);
                }
            }
            else
            {
                sumX[cid] += x;
                sumY[cid] += y;
                sumZ[cid] += z;
                counts[cid]++;
                if (hasNormals)
                {
                    sumNx![cid] += inNorm![p];
                    sumNy![cid] += inNorm[p + 1];
                    sumNz![cid] += inNorm[p + 2];
                }
            }
            vertexCluster[v] = cid;
        }

        int clusterCount = sumX.Count;
        if (clusterCount < 3)
            return new RawMesh();

        float[] outPos = new float[clusterCount * 3];
        float[]? outNorm = hasNormals ? new float[clusterCount * 3] : null;

        for (int c = 0; c < clusterCount; c++)
        {
            double inv = 1.0 / counts[c];
            int p = c * 3;
            outPos[p] = (float)(sumX[c] * inv);
            outPos[p + 1] = (float)(sumY[c] * inv);
            outPos[p + 2] = (float)(sumZ[c] * inv);

            if (hasNormals)
            {
                float nx = sumNx![c], ny = sumNy![c], nz = sumNz![c];
                float len = MathF.Sqrt(nx * nx + ny * ny + nz * nz);
                if (len > 1e-8f)
                {
                    outNorm![p] = nx / len;
                    outNorm[p + 1] = ny / len;
                    outNorm[p + 2] = nz / len;
                }
                else
                {
                    outNorm![p] = 0f;
                    outNorm[p + 1] = 0f;
                    outNorm[p + 2] = 1f;
                }
            }
        }

        var outIndices = new List<int>(Math.Min(inIdx.Length, clusterCount * 6));
        var seenFaces = new HashSet<(int, int, int)>();
        float cMinX = float.MaxValue, cMinY = float.MaxValue, cMinZ = float.MaxValue;
        float cMaxX = float.MinValue, cMaxY = float.MinValue, cMaxZ = float.MinValue;

        void ExpandBounds(int p)
        {
            float x = outPos[p], y = outPos[p + 1], z = outPos[p + 2];
            if (x < cMinX) cMinX = x; if (y < cMinY) cMinY = y; if (z < cMinZ) cMinZ = z;
            if (x > cMaxX) cMaxX = x; if (y > cMaxY) cMaxY = y; if (z > cMaxZ) cMaxZ = z;
        }

        for (int i = 0; i + 2 < inIdx.Length; i += 3)
        {
            int i0 = inIdx[i];
            int i1 = inIdx[i + 1];
            int i2 = inIdx[i + 2];
            if ((uint)i0 >= (uint)vCount || (uint)i1 >= (uint)vCount || (uint)i2 >= (uint)vCount)
                continue;

            int c0 = vertexCluster[i0];
            int c1 = vertexCluster[i1];
            int c2 = vertexCluster[i2];

            // Skip degenerate triangles where two or more vertices collapsed into the same cell
            if (c0 == c1 || c1 == c2 || c2 == c0)
                continue;

            // Canonical sorted face tuple to eliminate duplicate/overlapping collapsed triangles
            int a = c0, b = c1, c = c2;
            if (a > b) (a, b) = (b, a);
            if (b > c) (b, c) = (c, b);
            if (a > b) (a, b) = (b, a);

            if (!seenFaces.Add((a, b, c)))
                continue;

            // Check non-zero geometric area and preserve original outward face winding for FrontSide culling
            int p0 = c0 * 3, p1 = c1 * 3, p2 = c2 * 3;
            float ux = outPos[p1] - outPos[p0];
            float uy = outPos[p1 + 1] - outPos[p0 + 1];
            float uz = outPos[p1 + 2] - outPos[p0 + 2];
            float vx = outPos[p2] - outPos[p0];
            float vy = outPos[p2 + 1] - outPos[p0 + 1];
            float vz = outPos[p2 + 2] - outPos[p0 + 2];
            float nx = uy * vz - uz * vy;
            float ny = uz * vx - ux * vz;
            float nz = ux * vy - uy * vx;
            float area2Sq = nx * nx + ny * ny + nz * nz;
            if (area2Sq <= 1e-16f)
                continue;

            int op0 = i0 * 3, op1 = i1 * 3, op2 = i2 * 3;
            float oux = inPos[op1] - inPos[op0];
            float ouy = inPos[op1 + 1] - inPos[op0 + 1];
            float ouz = inPos[op1 + 2] - inPos[op0 + 2];
            float ovx = inPos[op2] - inPos[op0];
            float ovy = inPos[op2 + 1] - inPos[op0 + 1];
            float ovz = inPos[op2 + 2] - inPos[op0 + 2];
            float onx = ouy * ovz - ouz * ovy;
            float ony = ouz * ovx - oux * ovz;
            float onz = oux * ovy - ouy * ovx;

            if (nx * onx + ny * ony + nz * onz < 0f)
            {
                (c1, c2) = (c2, c1);
            }

            candArea += 0.5 * Math.Sqrt(area2Sq);
            ExpandBounds(p0);
            ExpandBounds(p1);
            ExpandBounds(p2);

            outIndices.Add(c0);
            outIndices.Add(c1);
            outIndices.Add(c2);
        }

        if (outIndices.Count < 3 || cMinX > cMaxX)
            return new RawMesh();

        candDx = cMaxX - cMinX;
        candDy = cMaxY - cMinY;
        candDz = cMaxZ - cMinZ;

        return new RawMesh
        {
            Positions = outPos,
            Normals = outNorm,
            Indices = outIndices.ToArray()
        };
    }

    private static RawMesh CapTrianglesByArea(RawMesh mesh, int maxTriangles)
    {
        int triCount = mesh.TriangleCount;
        if (triCount <= maxTriangles) return mesh;

        float[] pos = mesh.Positions;
        float[]? norm = mesh.Normals;
        int[] idx = mesh.Indices;
        bool hasNorm = norm != null && norm.Length == pos.Length;

        var triAreas = new (float AreaSq, int TriIndex)[triCount];
        for (int t = 0; t < triCount; t++)
        {
            int baseIdx = t * 3;
            int p0 = idx[baseIdx] * 3;
            int p1 = idx[baseIdx + 1] * 3;
            int p2 = idx[baseIdx + 2] * 3;

            float ux = pos[p1] - pos[p0];
            float uy = pos[p1 + 1] - pos[p0 + 1];
            float uz = pos[p1 + 2] - pos[p0 + 2];
            float vx = pos[p2] - pos[p0];
            float vy = pos[p2 + 1] - pos[p0 + 1];
            float vz = pos[p2 + 2] - pos[p0 + 2];

            float nx = uy * vz - uz * vy;
            float ny = uz * vx - ux * vz;
            float nz = ux * vy - uy * vx;
            triAreas[t] = (nx * nx + ny * ny + nz * nz, t);
        }

        Array.Sort(triAreas, (a, b) => b.AreaSq.CompareTo(a.AreaSq));

        var oldToNewVertex = new Dictionary<int, int>(maxTriangles * 2);
        var newPos = new List<float>(maxTriangles * 6);
        var newNorm = hasNorm ? new List<float>(maxTriangles * 6) : null;
        var newIndices = new int[maxTriangles * 3];

        for (int k = 0; k < maxTriangles; k++)
        {
            int t = triAreas[k].TriIndex;
            int baseIdx = t * 3;
            for (int j = 0; j < 3; j++)
            {
                int oldV = idx[baseIdx + j];
                if (!oldToNewVertex.TryGetValue(oldV, out int newV))
                {
                    newV = newPos.Count / 3;
                    oldToNewVertex[oldV] = newV;
                    int p = oldV * 3;
                    newPos.Add(pos[p]);
                    newPos.Add(pos[p + 1]);
                    newPos.Add(pos[p + 2]);
                    if (hasNorm)
                    {
                        newNorm!.Add(norm![p]);
                        newNorm.Add(norm[p + 1]);
                        newNorm.Add(norm[p + 2]);
                    }
                }
                newIndices[k * 3 + j] = newV;
            }
        }

        return new RawMesh
        {
            Positions = newPos.ToArray(),
            Normals = newNorm?.ToArray(),
            Indices = newIndices
        };
    }
}
