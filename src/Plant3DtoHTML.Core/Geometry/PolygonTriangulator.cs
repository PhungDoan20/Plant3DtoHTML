namespace Plant3DtoHTML.Core.Geometry;

public readonly record struct Vec2d(double X, double Y);

/// <summary>
/// Pure C# 2D polygon-with-holes triangulator (Eberly hole bridging + ear-clipping)
/// and watertight 3D prism slab extruder for Plant 3D StructureGrating / StructurePlate decks.
/// </summary>
public static class PolygonTriangulator
{
    public sealed class PolygonWithHoles
    {
        public List<Vec2d> Outer { get; set; } = new();
        public List<List<Vec2d>> Holes { get; } = new();
    }

    /// <summary>
    /// Subdivides an AutoCAD polyline bulge segment from p0 to p1 (excluding p0 and p1) into arc points.
    /// AutoCAD bulge = tan(includedAngle / 4); positive = CCW, negative = CW.
    /// </summary>
    public static void AppendBulgeArcInteriorPoints(
        Vec2d p0,
        Vec2d p1,
        double bulge,
        List<Vec2d> outPoints,
        int maxSegments = 24)
    {
        if (Math.Abs(bulge) < 1e-6) return;

        double dx = p1.X - p0.X;
        double dy = p1.Y - p0.Y;
        double chord = Math.Sqrt(dx * dx + dy * dy);
        if (chord < 1e-7) return;

        double theta = 4.0 * Math.Atan(bulge);
        double half = 0.5 * theta;
        double sinHalf = Math.Sin(half);
        if (Math.Abs(sinHalf) < 1e-8) return;

        double radius = (0.5 * chord) / Math.Abs(sinHalf);
        double h = (0.5 * chord) * (Math.Cos(half) / sinHalf);

        double mx = 0.5 * (p0.X + p1.X);
        double my = 0.5 * (p0.Y + p1.Y);
        double nx = -dy / chord;
        double ny = dx / chord;
        double cx = mx + nx * h;
        double cy = my + ny * h;

        double startAngle = Math.Atan2(p0.Y - cy, p0.X - cx);
        int segs = Math.Clamp((int)Math.Ceiling(Math.Abs(theta) / (Math.PI / 8.0)), 2, Math.Max(2, maxSegments));

        for (int k = 1; k < segs; k++)
        {
            double ang = startAngle + theta * ((double)k / segs);
            outPoints.Add(new Vec2d(cx + radius * Math.Cos(ang), cy + radius * Math.Sin(ang)));
        }
    }

    /// <summary>
    /// Cleans consecutive duplicate / near-duplicate points and zero-length closing spikes.
    /// </summary>
    public static List<Vec2d> CleanLoop(IReadOnlyList<Vec2d> raw, double eps = 1e-5)
    {
        var pts = new List<Vec2d>(raw.Count);
        double epsSq = eps * eps;

        for (int i = 0; i < raw.Count; i++)
        {
            var p = raw[i];
            if (!double.IsFinite(p.X) || !double.IsFinite(p.Y)) continue;
            if (pts.Count > 0)
            {
                var prev = pts[pts.Count - 1];
                double dx = p.X - prev.X, dy = p.Y - prev.Y;
                if (dx * dx + dy * dy <= epsSq) continue;
            }
            pts.Add(p);
        }

        while (pts.Count > 1)
        {
            var first = pts[0];
            var last = pts[pts.Count - 1];
            double dx = first.X - last.X, dy = first.Y - last.Y;
            if (dx * dx + dy * dy <= epsSq)
                pts.RemoveAt(pts.Count - 1);
            else
                break;
        }

        // Remove strictly collinear intermediate points along straight edges
        if (pts.Count >= 4)
        {
            var simplified = new List<Vec2d>(pts.Count);
            int n = pts.Count;
            for (int i = 0; i < n; i++)
            {
                var prev = pts[(i - 1 + n) % n];
                var curr = pts[i];
                var next = pts[(i + 1) % n];
                double ux = curr.X - prev.X, uy = curr.Y - prev.Y;
                double vx = next.X - curr.X, vy = next.Y - curr.Y;
                double cross = Math.Abs(ux * vy - uy * vx);
                double dot = ux * vx + uy * vy;
                double lenProd = Math.Sqrt((ux * ux + uy * uy) * (vx * vx + vy * vy));
                if (lenProd > 1e-12 && cross <= lenProd * 1e-7 && dot > 0)
                    continue;
                simplified.Add(curr);
            }
            if (simplified.Count >= 3)
                pts = simplified;
        }

        return pts;
    }

    public static double SignedArea(IReadOnlyList<Vec2d> ring)
    {
        int n = ring.Count;
        if (n < 3) return 0.0;
        double sum = 0.0;
        for (int i = 0, j = n - 1; i < n; j = i++)
        {
            sum += ring[j].X * ring[i].Y - ring[i].X * ring[j].Y;
        }
        return 0.5 * sum;
    }

    public static bool PointInPolygon(Vec2d pt, IReadOnlyList<Vec2d> poly)
    {
        bool inside = false;
        int n = poly.Count;
        for (int i = 0, j = n - 1; i < n; j = i++)
        {
            var a = poly[i];
            var b = poly[j];
            if ((a.Y > pt.Y) != (b.Y > pt.Y))
            {
                double xIntersect = (b.X - a.X) * (pt.Y - a.Y) / (b.Y - a.Y) + a.X;
                if (pt.X < xIntersect)
                    inside = !inside;
            }
        }
        return inside;
    }

    /// <summary>
    /// Classifies an arbitrary set of closed 2D loops into outer shells (CCW) with their direct interior holes (CW)
    /// using geometric containment depth (independent of AutoCAD HatchLoopTypes quirks).
    /// </summary>
    public static List<PolygonWithHoles> OrganizeNestedLoops(IReadOnlyList<IReadOnlyList<Vec2d>> rawLoops)
    {
        var cleaned = new List<(List<Vec2d> Ring, double AbsArea)>();
        foreach (var raw in rawLoops)
        {
            var loop = CleanLoop(raw);
            if (loop.Count < 3) continue;
            double area = SignedArea(loop);
            if (Math.Abs(area) < 1e-8) continue;
            cleaned.Add((loop, Math.Abs(area)));
        }

        if (cleaned.Count == 0)
            return new List<PolygonWithHoles>();

        // Sort largest area first so enclosing parents always precede enclosed children
        cleaned.Sort((a, b) => b.AbsArea.CompareTo(a.AbsArea));

        int count = cleaned.Count;
        int[] depth = new int[count];
        int[] parent = new int[count];
        Array.Fill(parent, -1);

        for (int i = 0; i < count; i++)
        {
            Vec2d probe = FindInteriorProbePoint(cleaned[i].Ring);
            int d = 0;
            int immediateParent = -1;
            // Parents must have strictly larger area (indices 0..i-1)
            for (int j = 0; j < i; j++)
            {
                if (PointInPolygon(probe, cleaned[j].Ring))
                {
                    d++;
                    immediateParent = j; // Since sorted descending, last containing loop is smallest enclosing parent
                }
            }
            depth[i] = d;
            parent[i] = immediateParent;
        }

        var shellsByIdx = new Dictionary<int, PolygonWithHoles>();
        var result = new List<PolygonWithHoles>();

        for (int i = 0; i < count; i++)
        {
            if ((depth[i] & 1) == 0)
            {
                var outer = new List<Vec2d>(cleaned[i].Ring);
                if (SignedArea(outer) < 0) outer.Reverse(); // Outer must be CCW
                var pwh = new PolygonWithHoles { Outer = outer };
                shellsByIdx[i] = pwh;
                result.Add(pwh);
            }
        }

        for (int i = 0; i < count; i++)
        {
            if ((depth[i] & 1) == 1 && parent[i] >= 0 && shellsByIdx.TryGetValue(parent[i], out var shell))
            {
                var hole = new List<Vec2d>(cleaned[i].Ring);
                if (SignedArea(hole) > 0) hole.Reverse(); // Hole must be CW
                shell.Holes.Add(hole);
            }
        }

        return result;
    }

    /// <summary>
    /// Triangulates a simple 2D polygon with optional interior holes into CCW triangle indices
    /// referencing the returned merged vertex list.
    /// </summary>
    public static (List<Vec2d> Vertices, List<int> Indices) TriangulatePolygonWithHoles(
        IReadOnlyList<Vec2d> outerRaw,
        IReadOnlyList<IReadOnlyList<Vec2d>>? holesRaw = null)
    {
        var outer = CleanLoop(outerRaw);
        if (outer.Count < 3 || Math.Abs(SignedArea(outer)) < 1e-10)
            return (new List<Vec2d>(), new List<int>());

        if (SignedArea(outer) < 0) outer.Reverse(); // Ensure CCW

        var merged = new List<Vec2d>(outer);

        if (holesRaw != null && holesRaw.Count > 0)
        {
            var validHoles = new List<(List<Vec2d> Ring, int MaxXIdx, double MaxX)>();
            foreach (var hr in holesRaw)
            {
                var hole = CleanLoop(hr);
                if (hole.Count < 3 || Math.Abs(SignedArea(hole)) < 1e-10) continue;
                if (SignedArea(hole) > 0) hole.Reverse(); // Ensure CW

                int maxIdx = 0;
                for (int k = 1; k < hole.Count; k++)
                {
                    if (hole[k].X > hole[maxIdx].X ||
                        (hole[k].X == hole[maxIdx].X && hole[k].Y > hole[maxIdx].Y))
                    {
                        maxIdx = k;
                    }
                }
                validHoles.Add((hole, maxIdx, hole[maxIdx].X));
            }

            // Process holes from rightmost to leftmost (Eberly's hole-bridging theorem)
            validHoles.Sort((a, b) => b.MaxX.CompareTo(a.MaxX));

            foreach (var h in validHoles)
            {
                merged = BridgeHoleIntoOuter(merged, h.Ring, h.MaxXIdx);
            }
        }

        List<int> triIndices = EarClipSimplePolygon(merged);
        return (merged, triIndices);
    }

    /// <summary>
    /// Builds a watertight, outward-facing 3D prism slab in OCS coordinates [zLow .. zHigh]
    /// from an outer 2D ring and optional interior hole rings.
    /// Separate vertices are emitted for top deck, bottom deck, and vertical perimeter/hole walls
    /// so computed normals stay razor-sharp across 90-degree edges.
    /// </summary>
    public static bool BuildExtrudedSlabMesh(
        IReadOnlyList<Vec2d> outerRaw,
        IReadOnlyList<IReadOnlyList<Vec2d>>? holesRaw,
        double zLow,
        double zHigh,
        List<double> outOcsPositions,
        List<int> outIndices)
    {
        if (zHigh < zLow) (zLow, zHigh) = (zHigh, zLow);
        if (zHigh - zLow < 1e-6) return false;

        var outer = CleanLoop(outerRaw);
        if (outer.Count < 3 || Math.Abs(SignedArea(outer)) < 1e-10) return false;
        if (SignedArea(outer) < 0) outer.Reverse(); // CCW

        var cleanHoles = new List<List<Vec2d>>();
        if (holesRaw != null)
        {
            foreach (var hr in holesRaw)
            {
                var h = CleanLoop(hr);
                if (h.Count < 3 || Math.Abs(SignedArea(h)) < 1e-10) continue;
                if (SignedArea(h) > 0) h.Reverse(); // CW
                cleanHoles.Add(h);
            }
        }

        var (verts2d, tri2d) = TriangulatePolygonWithHoles(outer, cleanHoles);
        if (verts2d.Count < 3 || tri2d.Count < 3) return false;

        // 1. Top cap (normal +Z, CCW)
        int topBase = outOcsPositions.Count / 3;
        for (int i = 0; i < verts2d.Count; i++)
        {
            outOcsPositions.Add(verts2d[i].X);
            outOcsPositions.Add(verts2d[i].Y);
            outOcsPositions.Add(zHigh);
        }
        for (int i = 0; i + 2 < tri2d.Count; i += 3)
        {
            outIndices.Add(topBase + tri2d[i]);
            outIndices.Add(topBase + tri2d[i + 1]);
            outIndices.Add(topBase + tri2d[i + 2]);
        }

        // 2. Bottom cap (normal -Z, reversed winding)
        int botBase = outOcsPositions.Count / 3;
        for (int i = 0; i < verts2d.Count; i++)
        {
            outOcsPositions.Add(verts2d[i].X);
            outOcsPositions.Add(verts2d[i].Y);
            outOcsPositions.Add(zLow);
        }
        for (int i = 0; i + 2 < tri2d.Count; i += 3)
        {
            outIndices.Add(botBase + tri2d[i]);
            outIndices.Add(botBase + tri2d[i + 2]);
            outIndices.Add(botBase + tri2d[i + 1]);
        }

        // 3. Outer perimeter vertical walls (outer is CCW -> right-hand normal faces outward)
        AppendRingSideWalls(outer, zLow, zHigh, outOcsPositions, outIndices);

        // 4. Interior hole vertical walls (holes are CW -> right-hand normal faces into hole, outward from solid)
        foreach (var hole in cleanHoles)
        {
            AppendRingSideWalls(hole, zLow, zHigh, outOcsPositions, outIndices);
        }

        return true;
    }

    private static void AppendRingSideWalls(
        IReadOnlyList<Vec2d> ring,
        double zLow,
        double zHigh,
        List<double> outPos,
        List<int> outIdx)
    {
        int n = ring.Count;
        for (int i = 0; i < n; i++)
        {
            var p0 = ring[i];
            var p1 = ring[(i + 1) % n];
            double dx = p1.X - p0.X, dy = p1.Y - p0.Y;
            if (dx * dx + dy * dy < 1e-12) continue;

            int vBase = outPos.Count / 3;
            outPos.Add(p0.X); outPos.Add(p0.Y); outPos.Add(zLow);   // 0: p0_bot
            outPos.Add(p1.X); outPos.Add(p1.Y); outPos.Add(zLow);   // 1: p1_bot
            outPos.Add(p1.X); outPos.Add(p1.Y); outPos.Add(zHigh);  // 2: p1_top
            outPos.Add(p0.X); outPos.Add(p0.Y); outPos.Add(zHigh);  // 3: p0_top

            outIdx.Add(vBase);
            outIdx.Add(vBase + 1);
            outIdx.Add(vBase + 2);

            outIdx.Add(vBase);
            outIdx.Add(vBase + 2);
            outIdx.Add(vBase + 3);
        }
    }

    private static List<Vec2d> BridgeHoleIntoOuter(List<Vec2d> outer, List<Vec2d> hole, int holeMaxIdx)
    {
        Vec2d m = hole[holeMaxIdx];
        int n = outer.Count;

        // Cast ray +X from M to find closest intersection with outer boundary
        double bestIx = double.PositiveInfinity;
        int bestEdgeStart = -1;
        int exactVertexIdx = -1;

        for (int i = 0; i < n; i++)
        {
            var a = outer[i];
            var b = outer[(i + 1) % n];

            // Exact vertex hit on ray
            if (Math.Abs(a.Y - m.Y) < 1e-9 && a.X >= m.X - 1e-9)
            {
                if (a.X < bestIx)
                {
                    bestIx = a.X;
                    exactVertexIdx = i;
                    bestEdgeStart = i;
                }
                continue;
            }

            // Upward edge crossing m.Y (for CCW outer polygon, rightward ray exits through upward edges)
            if ((a.Y <= m.Y && b.Y > m.Y) || (b.Y <= m.Y && a.Y > m.Y))
            {
                double t = (m.Y - a.Y) / (b.Y - a.Y);
                double ix = a.X + t * (b.X - a.X);
                if (ix >= m.X - 1e-9 && ix < bestIx)
                {
                    bestIx = ix;
                    exactVertexIdx = -1;
                    bestEdgeStart = i;
                }
            }
        }

        int bridgeOuterIdx;
        if (exactVertexIdx >= 0)
        {
            bridgeOuterIdx = exactVertexIdx;
        }
        else if (bestEdgeStart >= 0)
        {
            int nextIdx = (bestEdgeStart + 1) % n;
            var a = outer[bestEdgeStart];
            var b = outer[nextIdx];
            int pIdx = a.X >= b.X ? bestEdgeStart : nextIdx;
            Vec2d p = outer[pIdx];
            Vec2d hitPt = new(bestIx, m.Y);

            // Check if any reflex vertex of outer lies inside triangle (M, hitPt, P)
            int bestReflex = -1;
            double bestCos = -2.0; // maximize cos(angle) => minimize angle from +X
            double bestDistSq = double.PositiveInfinity;

            for (int i = 0; i < n; i++)
            {
                if (i == pIdx) continue;
                var prev = outer[(i - 1 + n) % n];
                var curr = outer[i];
                var next = outer[(i + 1) % n];

                // Only reflex vertices (cross <= 0 for CCW outer) can block visibility
                if (Cross(prev, curr, next) > 1e-10) continue;
                if (PointsNearEqual(curr, m) || PointsNearEqual(curr, p)) continue;

                if (PointInTriangleInclusive(curr, m, hitPt, p))
                {
                    double rx = curr.X - m.X;
                    double ry = curr.Y - m.Y;
                    double dSq = rx * rx + ry * ry;
                    if (dSq < 1e-14) continue;
                    double cosAng = rx / Math.Sqrt(dSq);
                    if (cosAng > bestCos + 1e-9 || (Math.Abs(cosAng - bestCos) <= 1e-9 && dSq < bestDistSq))
                    {
                        bestCos = cosAng;
                        bestDistSq = dSq;
                        bestReflex = i;
                    }
                }
            }

            bridgeOuterIdx = bestReflex >= 0 ? bestReflex : pIdx;
        }
        else
        {
            // Fallback: pick nearest outer vertex to M
            bridgeOuterIdx = 0;
            double bestD = double.PositiveInfinity;
            for (int i = 0; i < n; i++)
            {
                double dx = outer[i].X - m.X, dy = outer[i].Y - m.Y;
                double d = dx * dx + dy * dy;
                if (d < bestD)
                {
                    bestD = d;
                    bridgeOuterIdx = i;
                }
            }
        }

        // Splice: outer[0..bridgeOuterIdx] + hole[holeMaxIdx..wrap..holeMaxIdx] + outer[bridgeOuterIdx..end]
        var combined = new List<Vec2d>(outer.Count + hole.Count + 2);
        for (int i = 0; i <= bridgeOuterIdx; i++)
            combined.Add(outer[i]);

        int hn = hole.Count;
        for (int k = 0; k <= hn; k++)
            combined.Add(hole[(holeMaxIdx + k) % hn]);

        for (int i = bridgeOuterIdx; i < outer.Count; i++)
            combined.Add(outer[i]);

        return combined;
    }

    private static List<int> EarClipSimplePolygon(IReadOnlyList<Vec2d> poly)
    {
        int n = poly.Count;
        var indices = new List<int>(Math.Max(0, (n - 2) * 3));
        if (n < 3) return indices;

        if (n == 3)
        {
            if (Cross(poly[0], poly[1], poly[2]) >= 0)
            {
                indices.Add(0); indices.Add(1); indices.Add(2);
            }
            else
            {
                indices.Add(0); indices.Add(2); indices.Add(1);
            }
            return indices;
        }

        var active = new List<int>(n);
        for (int i = 0; i < n; i++) active.Add(i);

        int guard = n * n + 16;
        while (active.Count > 3 && guard-- > 0)
        {
            int m = active.Count;
            int bestEarPos = -1;
            double bestScore = double.NegativeInfinity;

            // Pass 1: strict ear (positive CCW cross, no other point inside triangle)
            for (int i = 0; i < m; i++)
            {
                int iPrev = active[(i - 1 + m) % m];
                int iCurr = active[i];
                int iNext = active[(i + 1) % m];

                var a = poly[iPrev];
                var b = poly[iCurr];
                var c = poly[iNext];

                double area2 = Cross(a, b, c);
                if (area2 <= 1e-11) continue;

                bool containsOther = false;
                for (int j = 0; j < m; j++)
                {
                    int vi = active[j];
                    if (vi == iPrev || vi == iCurr || vi == iNext) continue;
                    var p = poly[vi];
                    // Ignore duplicate bridge vertices sitting on exact triangle corners
                    if (PointsNearEqual(p, a) || PointsNearEqual(p, b) || PointsNearEqual(p, c))
                        continue;
                    if (PointInTriangleInclusive(p, a, b, c))
                    {
                        containsOther = true;
                        break;
                    }
                }

                if (!containsOther)
                {
                    // Prefer well-shaped (non-sliver) ears: area / perimeter^2
                    double e0 = DistSq(a, b), e1 = DistSq(b, c), e2 = DistSq(c, a);
                    double score = area2 / Math.Max(1e-12, e0 + e1 + e2);
                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestEarPos = i;
                    }
                }
            }

            // Pass 2: collapse zero-area / collinear bridge ears if strict pass found none
            if (bestEarPos < 0)
            {
                for (int i = 0; i < m; i++)
                {
                    int iPrev = active[(i - 1 + m) % m];
                    int iCurr = active[i];
                    int iNext = active[(i + 1) % m];
                    double area2 = Cross(poly[iPrev], poly[iCurr], poly[iNext]);
                    if (Math.Abs(area2) <= 1e-9)
                    {
                        active.RemoveAt(i);
                        bestEarPos = -2;
                        break;
                    }
                }
                if (bestEarPos == -2) continue;
            }

            // Pass 3: relaxed fallback (pick convex ear with fewest violations / best area) so we never stall
            if (bestEarPos < 0)
            {
                double bestArea = double.NegativeInfinity;
                for (int i = 0; i < m; i++)
                {
                    int iPrev = active[(i - 1 + m) % m];
                    int iCurr = active[i];
                    int iNext = active[(i + 1) % m];
                    double area2 = Cross(poly[iPrev], poly[iCurr], poly[iNext]);
                    if (area2 > bestArea)
                    {
                        bestArea = area2;
                        bestEarPos = i;
                    }
                }
            }

            if (bestEarPos < 0) break;

            int pIdx = active[(bestEarPos - 1 + m) % m];
            int cIdx = active[bestEarPos];
            int nIdx = active[(bestEarPos + 1) % m];

            if (Cross(poly[pIdx], poly[cIdx], poly[nIdx]) > 1e-11)
            {
                indices.Add(pIdx);
                indices.Add(cIdx);
                indices.Add(nIdx);
            }
            active.RemoveAt(bestEarPos);
        }

        if (active.Count == 3)
        {
            double a2 = Cross(poly[active[0]], poly[active[1]], poly[active[2]]);
            if (a2 > 1e-11)
            {
                indices.Add(active[0]);
                indices.Add(active[1]);
                indices.Add(active[2]);
            }
            else if (a2 < -1e-11)
            {
                indices.Add(active[0]);
                indices.Add(active[2]);
                indices.Add(active[1]);
            }
        }

        return indices;
    }

    private static Vec2d FindInteriorProbePoint(IReadOnlyList<Vec2d> ring)
    {
        // A vertex of a non-overlapping nested loop is guaranteed strictly inside any strictly enclosing loop,
        // and we also try a slightly nudged interior point for robustness.
        int n = ring.Count;
        if (n < 3) return n > 0 ? ring[0] : new Vec2d(0, 0);

        double sign = SignedArea(ring) >= 0 ? 1.0 : -1.0;
        for (int i = 0; i < n; i++)
        {
            var prev = ring[(i - 1 + n) % n];
            var curr = ring[i];
            var next = ring[(i + 1) % n];
            if (Cross(prev, curr, next) * sign > 1e-9)
            {
                var cand = new Vec2d((prev.X + curr.X + next.X) / 3.0, (prev.Y + curr.Y + next.Y) / 3.0);
                if (PointInPolygon(cand, ring))
                    return cand;
            }
        }
        return ring[0];
    }

    private static double Cross(Vec2d a, Vec2d b, Vec2d c) =>
        (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);

    private static double DistSq(Vec2d a, Vec2d b)
    {
        double dx = a.X - b.X, dy = a.Y - b.Y;
        return dx * dx + dy * dy;
    }

    private static bool PointsNearEqual(Vec2d a, Vec2d b) => DistSq(a, b) <= 1e-12;

    private static bool PointInTriangleInclusive(Vec2d p, Vec2d a, Vec2d b, Vec2d c)
    {
        double c1 = Cross(a, b, p);
        double c2 = Cross(b, c, p);
        double c3 = Cross(c, a, p);
        bool hasNeg = (c1 < -1e-11) || (c2 < -1e-11) || (c3 < -1e-11);
        bool hasPos = (c1 > 1e-11) || (c2 > 1e-11) || (c3 > 1e-11);
        return !(hasNeg && hasPos);
    }
}
