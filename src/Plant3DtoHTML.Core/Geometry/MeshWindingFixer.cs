namespace Plant3DtoHTML.Core.Geometry;

/// <summary>
/// Repairs downward/inverted normals on open zero-thickness 3DFACE sheets and SubDMesh/PolyFaceMesh slabs
/// (e.g. civil ground & road decks in Grade.dwg) so FrontSide rendering and picking stay 100% visible and consistent.
/// </summary>
public static class MeshWindingFixer
{
    /// <summary>
    /// Appends a zero-thickness 3D triangle or quad face (AutoCAD 3DFACE) as a double-sided sheet
    /// with separate front/back vertices and a tiny back-face normal offset (e.g. 0.2mm) to guarantee:
    /// - Visible from both above and below under THREE.FrontSide
    /// - Un-cancelled opposing vertex normals
    /// - Exact top-surface elevation on horizontal sheets (+Z primary normal)
    /// - Zero z-fighting even when Section Clipping switches material to THREE.DoubleSide
    /// </summary>
    public static bool AppendDoubleSidedZeroThicknessFace(
        List<double> outPositions,
        List<int> outIndices,
        double x0, double y0, double z0,
        double x1, double y1, double z1,
        double x2, double y2, double z2,
        bool hasQuadVertex,
        double x3, double y3, double z3,
        bool flipWinding,
        double backOffsetCad)
    {
        // Compute primary normal of triangle (p0, p1, p2) after applying flipWinding
        double ux = x1 - x0, uy = y1 - y0, uz = z1 - z0;
        double vx = x2 - x0, vy = y2 - y0, vz = z2 - z0;
        double nx = uy * vz - uz * vy;
        double ny = uz * vx - ux * vz;
        double nz = ux * vy - uy * vx;

        if (hasQuadVertex)
        {
            double ux2 = x2 - x0, uy2 = y2 - y0, uz2 = z2 - z0;
            double vx2 = x3 - x0, vy2 = y3 - y0, vz2 = z3 - z0;
            nx += uy2 * vz2 - uz2 * vy2;
            ny += uz2 * vx2 - ux2 * vz2;
            nz += ux2 * vy2 - uy2 * vx2;
        }

        if (flipWinding)
        {
            nx = -nx;
            ny = -ny;
            nz = -nz;
        }

        double nLen = Math.Sqrt(nx * nx + ny * ny + nz * nz);
        if (nLen <= 1e-12)
            return false;

        nx /= nLen;
        ny /= nLen;
        nz /= nLen;

        // If predominantly horizontal and facing downward (-Z in CAD), orient primary face upward (+Z)
        // so the top surface sits at the exact CAD elevation while the back face offsets downward.
        bool effectiveFlip = flipWinding;
        if (nz < -0.5)
        {
            effectiveFlip = !effectiveFlip;
            nx = -nx;
            ny = -ny;
            nz = -nz;
        }

        // 1. Front face vertices & triangles
        int frontBase = outPositions.Count / 3;
        outPositions.Add(x0); outPositions.Add(y0); outPositions.Add(z0);
        outPositions.Add(x1); outPositions.Add(y1); outPositions.Add(z1);
        outPositions.Add(x2); outPositions.Add(y2); outPositions.Add(z2);
        if (hasQuadVertex)
        {
            outPositions.Add(x3); outPositions.Add(y3); outPositions.Add(z3);
        }

        AddTri(outIndices, frontBase, frontBase + 1, frontBase + 2, effectiveFlip);
        if (hasQuadVertex)
        {
            AddTri(outIndices, frontBase, frontBase + 2, frontBase + 3, effectiveFlip);
        }

        // 2. Back face with dedicated vertices (prevents normal cancellation) & tiny offset along -N
        double ox = -nx * backOffsetCad;
        double oy = -ny * backOffsetCad;
        double oz = -nz * backOffsetCad;

        int backBase = outPositions.Count / 3;
        outPositions.Add(x0 + ox); outPositions.Add(y0 + oy); outPositions.Add(z0 + oz);
        outPositions.Add(x1 + ox); outPositions.Add(y1 + oy); outPositions.Add(z1 + oz);
        outPositions.Add(x2 + ox); outPositions.Add(y2 + oy); outPositions.Add(z2 + oz);
        if (hasQuadVertex)
        {
            outPositions.Add(x3 + ox); outPositions.Add(y3 + oy); outPositions.Add(z3 + oz);
        }

        AddTri(outIndices, backBase, backBase + 1, backBase + 2, !effectiveFlip);
        if (hasQuadVertex)
        {
            AddTri(outIndices, backBase, backBase + 2, backBase + 3, !effectiveFlip);
        }

        return true;
    }

    /// <summary>
    /// Inspects a newly appended sub-mesh range [startIndexCount..indices.Count):
    /// - If it is a closed 3D solid with negative signed volume (inside-out winding), flips all triangles outward.
    /// - If it is an open sheet/surface (e.g. planar zero-thickness road SubDMesh), orients downward horizontal
    ///   surfaces upward and emits a dedicated offset back-face copy so it is visible from both sides under FrontSide.
    /// </summary>
    public static void FixSubMeshWindingOrMakeDoubleSided(
        List<double> positions,
        List<int> indices,
        int startIndexCount,
        double backOffsetCad,
        int maxDoubleSidedOpenTriangles = 8_000)
    {
        int addedIndices = indices.Count - startIndexCount;
        int triCount = addedIndices / 3;
        if (triCount < 1) return;

        int totalVerts = positions.Count / 3;

        // 1. Collect bounding box and centroid of vertices referenced in this sub-mesh
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity, minZ = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity, maxZ = double.NegativeInfinity;
        var usedVerts = new HashSet<int>();

        for (int i = startIndexCount; i + 2 < indices.Count; i += 3)
        {
            int i0 = indices[i], i1 = indices[i + 1], i2 = indices[i + 2];
            if ((uint)i0 >= (uint)totalVerts || (uint)i1 >= (uint)totalVerts || (uint)i2 >= (uint)totalVerts)
                continue;
            usedVerts.Add(i0);
            usedVerts.Add(i1);
            usedVerts.Add(i2);
        }

        if (usedVerts.Count < 3) return;

        foreach (int v in usedVerts)
        {
            int p = v * 3;
            double x = positions[p], y = positions[p + 1], z = positions[p + 2];
            if (x < minX) minX = x; if (y < minY) minY = y; if (z < minZ) minZ = z;
            if (x > maxX) maxX = x; if (y > maxY) maxY = y; if (z > maxZ) maxZ = z;
        }

        double dx = maxX - minX, dy = maxY - minY, dz = maxZ - minZ;
        double maxDim = Math.Max(1e-5, Math.Max(dx, Math.Max(dy, dz)));
        double cx = 0.5 * (minX + maxX);
        double cy = 0.5 * (minY + maxY);
        double cz = 0.5 * (minZ + maxZ);

        // 2. Measure manifold closedness using position-quantized edges + signed volume + average normal
        double invQuant = 1.0 / Math.Max(1e-6, maxDim * 1e-4);
        var posKeyCache = new Dictionary<int, (long, long, long)>(usedVerts.Count);
        foreach (int v in usedVerts)
        {
            int p = v * 3;
            posKeyCache[v] = (
                (long)Math.Round((positions[p] - cx) * invQuant),
                (long)Math.Round((positions[p + 1] - cy) * invQuant),
                (long)Math.Round((positions[p + 2] - cz) * invQuant));
        }

        var edgeCounts = new Dictionary<((long, long, long), (long, long, long)), int>(triCount * 2);
        double signedVol6 = 0.0;
        double sumNx = 0.0, sumNy = 0.0, sumNz = 0.0;
        double totalArea2 = 0.0;

        void CountEdge((long, long, long) a, (long, long, long) b)
        {
            if (a == b) return;
            var key = CompareTuple(a, b) <= 0 ? (a, b) : (b, a);
            edgeCounts.TryGetValue(key, out int c);
            edgeCounts[key] = c + 1;
        }

        for (int i = startIndexCount; i + 2 < indices.Count; i += 3)
        {
            int i0 = indices[i], i1 = indices[i + 1], i2 = indices[i + 2];
            if (!posKeyCache.TryGetValue(i0, out var k0) ||
                !posKeyCache.TryGetValue(i1, out var k1) ||
                !posKeyCache.TryGetValue(i2, out var k2))
                continue;

            CountEdge(k0, k1);
            CountEdge(k1, k2);
            CountEdge(k2, k0);

            int p0 = i0 * 3, p1 = i1 * 3, p2 = i2 * 3;
            double ax = positions[p0] - cx, ay = positions[p0 + 1] - cy, az = positions[p0 + 2] - cz;
            double bx = positions[p1] - cx, by = positions[p1 + 1] - cy, bz = positions[p1 + 2] - cz;
            double ex = positions[p2] - cx, ey = positions[p2 + 1] - cy, ez = positions[p2 + 2] - cz;

            // Signed volume contribution: dot(a, cross(b, e))
            double cbx = by * ez - bz * ey;
            double cby = bz * ex - bx * ez;
            double cbz = bx * ey - by * ex;
            signedVol6 += ax * cbx + ay * cby + az * cbz;

            // Triangle area-weighted normal
            double u1x = bx - ax, u1y = by - ay, u1z = bz - az;
            double u2x = ex - ax, u2y = ey - ay, u2z = ez - az;
            double fnx = u1y * u2z - u1z * u2y;
            double fny = u1z * u2x - u1x * u2z;
            double fnz = u1x * u2y - u1y * u2x;
            double fLen = Math.Sqrt(fnx * fnx + fny * fny + fnz * fnz);
            sumNx += fnx;
            sumNy += fny;
            sumNz += fnz;
            totalArea2 += fLen;
        }

        int totalEdges = edgeCounts.Count;
        int interiorEdges = 0;
        foreach (var kv in edgeCounts)
        {
            if (kv.Value >= 2) interiorEdges++;
        }

        double closedEdgeRatio = totalEdges > 0 ? (double)interiorEdges / totalEdges : 0.0;
        bool isClosedSolid = triCount >= 4 && closedEdgeRatio >= 0.85 && Math.Abs(signedVol6) > 1e-9 * maxDim * maxDim * maxDim;

        if (isClosedSolid)
        {
            // Closed 3D solid: if inside-out (negative signed volume), flip all faces outward!
            if (signedVol6 < 0.0)
            {
                for (int i = startIndexCount; i + 2 < indices.Count; i += 3)
                {
                    (indices[i + 1], indices[i + 2]) = (indices[i + 2], indices[i + 1]);
                }
            }
            return;
        }

        // Open sheet / non-closed surface (e.g., planar ground/road slab or open shell)
        double avgNLen = Math.Sqrt(sumNx * sumNx + sumNy * sumNy + sumNz * sumNz);
        if (avgNLen > 1e-12)
        {
            double avgNz = sumNz / avgNLen;
            // If predominantly horizontal and facing downward (-Z in CAD), flip primary surface upward (+Z)
            if (avgNz < -0.5)
            {
                for (int i = startIndexCount; i + 2 < indices.Count; i += 3)
                {
                    (indices[i + 1], indices[i + 2]) = (indices[i + 2], indices[i + 1]);
                }
            }
        }

        if (triCount > maxDoubleSidedOpenTriangles || totalArea2 <= 1e-12)
            return;

        // Compute per-vertex outward normal on the primary open sheet so back-face vertices offset cleanly
        var vNormMap = new Dictionary<int, (double Nx, double Ny, double Nz)>(usedVerts.Count);
        foreach (int v in usedVerts) vNormMap[v] = (0, 0, 0);

        for (int i = startIndexCount; i + 2 < indices.Count; i += 3)
        {
            int i0 = indices[i], i1 = indices[i + 1], i2 = indices[i + 2];
            if (!vNormMap.ContainsKey(i0) || !vNormMap.ContainsKey(i1) || !vNormMap.ContainsKey(i2))
                continue;
            int p0 = i0 * 3, p1 = i1 * 3, p2 = i2 * 3;
            double u1x = positions[p1] - positions[p0], u1y = positions[p1 + 1] - positions[p0 + 1], u1z = positions[p1 + 2] - positions[p0 + 2];
            double u2x = positions[p2] - positions[p0], u2y = positions[p2 + 1] - positions[p0 + 1], u2z = positions[p2 + 2] - positions[p0 + 2];
            double fnx = u1y * u2z - u1z * u2y;
            double fny = u1z * u2x - u1x * u2z;
            double fnz = u1x * u2y - u1y * u2x;

            var n0 = vNormMap[i0]; vNormMap[i0] = (n0.Nx + fnx, n0.Ny + fny, n0.Nz + fnz);
            var n1 = vNormMap[i1]; vNormMap[i1] = (n1.Nx + fnx, n1.Ny + fny, n1.Nz + fnz);
            var n2 = vNormMap[i2]; vNormMap[i2] = (n2.Nx + fnx, n2.Ny + fny, n2.Nz + fnz);
        }

        // Duplicate vertices with tiny -N offset and append reversed triangles for crisp back-face rendering
        var oldToBackVert = new Dictionary<int, int>(usedVerts.Count);
        foreach (int v in usedVerts)
        {
            int p = v * 3;
            var vn = vNormMap[v];
            double len = Math.Sqrt(vn.Nx * vn.Nx + vn.Ny * vn.Ny + vn.Nz * vn.Nz);
            double ox = 0, oy = 0, oz = 0;
            if (len > 1e-12)
            {
                ox = -(vn.Nx / len) * backOffsetCad;
                oy = -(vn.Ny / len) * backOffsetCad;
                oz = -(vn.Nz / len) * backOffsetCad;
            }
            int backIdx = positions.Count / 3;
            oldToBackVert[v] = backIdx;
            positions.Add(positions[p] + ox);
            positions.Add(positions[p + 1] + oy);
            positions.Add(positions[p + 2] + oz);
        }

        int origEnd = indices.Count;
        for (int i = startIndexCount; i + 2 < origEnd; i += 3)
        {
            int i0 = indices[i], i1 = indices[i + 1], i2 = indices[i + 2];
            if (!oldToBackVert.TryGetValue(i0, out int b0) ||
                !oldToBackVert.TryGetValue(i1, out int b1) ||
                !oldToBackVert.TryGetValue(i2, out int b2))
                continue;
            indices.Add(b0);
            indices.Add(b2);
            indices.Add(b1);
        }
    }

    private static void AddTri(List<int> indices, int i0, int i1, int i2, bool flip)
    {
        indices.Add(i0);
        if (flip)
        {
            indices.Add(i2);
            indices.Add(i1);
        }
        else
        {
            indices.Add(i1);
            indices.Add(i2);
        }
    }

    private static int CompareTuple((long A, long B, long C) x, (long A, long B, long C) y)
    {
        int c = x.A.CompareTo(y.A);
        if (c != 0) return c;
        c = x.B.CompareTo(y.B);
        if (c != 0) return c;
        return x.C.CompareTo(y.C);
    }

    /// <summary>
    /// Detects zero-thickness coplanar insulation shells emitted by Plant 3D when a fitting's
    /// InsulationDiameter equals its bare outer diameter (0 thickness), which otherwise cause severe Z-fighting.
    /// </summary>
    public static bool IsCoplanarZeroThicknessDuplicate(
        Models.RawMesh bareMesh,
        Models.RawMesh insulMesh,
        double toleranceCad)
    {
        if (bareMesh == null || bareMesh.IsEmpty || insulMesh == null || insulMesh.IsEmpty)
            return false;

        if (!TryComputeExtentsSpan(bareMesh.Positions, out double bDx, out double bDy, out double bDz))
            return false;
        if (!TryComputeExtentsSpan(insulMesh.Positions, out double iDx, out double iDy, out double iDz))
            return false;

        return Math.Abs(iDx - bDx) <= toleranceCad &&
               Math.Abs(iDy - bDy) <= toleranceCad &&
               Math.Abs(iDz - bDz) <= toleranceCad;
    }

    private static bool TryComputeExtentsSpan(float[] pos, out double dx, out double dy, out double dz)
    {
        dx = dy = dz = 0.0;
        if (pos == null || pos.Length < 9) return false;
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity, minZ = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity, maxZ = double.NegativeInfinity;
        for (int i = 0; i + 2 < pos.Length; i += 3)
        {
            float x = pos[i], y = pos[i + 1], z = pos[i + 2];
            if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z)) continue;
            if (x < minX) minX = x; if (y < minY) minY = y; if (z < minZ) minZ = z;
            if (x > maxX) maxX = x; if (y > maxY) maxY = y; if (z > maxZ) maxZ = z;
        }
        if (minX > maxX) return false;
        dx = maxX - minX;
        dy = maxY - minY;
        dz = maxZ - minZ;
        return true;
    }
}
