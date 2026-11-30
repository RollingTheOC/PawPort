namespace PawBridge.Spp;

/// <summary>Replays Painter's polygon fills (DataActionDecal) on the mesh.
///
/// A polygon-fill mask stores clicks and rectangles, not pixels. Replaying them tells which
/// triangles a layer's mask selected. PawBridge uses that to tell apart layers of the same
/// colour, and as the whole mask of a layer that is switched off.
///
/// Conventions, checked against two real projects:
///   * viewType 1 (3D view): position is in [0, 1] screen space, x right, y up.
///     projViewInvMatrix is the inverse projection*view matrix, column-major.
///   * viewType 0 (UV view): positions are UV coordinates (v up); a rectangle selects
///     every triangle it overlaps.
///   * granularity 2 selects the UV island. 0 and 3 select finer pieces; both are treated
///     as the triangles hit.
///   * hit colour white adds to the selection, black removes from it.
/// </summary>
public sealed class Geometry
{
    readonly double[] P;          // n*9: triangle corners (x, y, z)
    readonly double[] U;          // n*6: triangle corner UVs
    readonly int[] owner;         // texture set index per triangle (-1: none)
    readonly int[] island;        // UV island id per triangle
    readonly double[] uvMin, uvMax;   // n*2
    readonly Dictionary<int, int[]> uvRep = [];
    public int Count => owner.Length;

    byte[]? projKey;
    (int[] Idx, double[] Xy, double[] Lo, double[] Hi) proj;

    public Geometry(SppProject sp)
    {
        var P = new List<double>();
        var U = new List<double>();
        var own = new List<int>();
        var isl = new List<int>();
        int bas = 0;
        foreach (var m in sp.Meshes)
        {
            if (m.Positions == null || m.Faces == null || m.Uvs == null) continue;
            var f = m.Faces;
            for (int t = 0; t < f.Length; t++)
            {
                int v = f[t];
                P.Add(m.Positions[v * 3]); P.Add(m.Positions[v * 3 + 1]); P.Add(m.Positions[v * 3 + 2]);
                U.Add(m.Uvs[v * 2]); U.Add(m.Uvs[v * 2 + 1]);
            }
            var mat = sp.MaterialOfMesh(m);
            int mi = mat != null ? sp.Materials.IndexOf(mat) : -1;
            int nt = f.Length / 3;
            for (int t = 0; t < nt; t++) own.Add(mi);
            foreach (var id in Islands(m)) isl.Add(id + bas);
            bas += nt;
        }
        this.P = [.. P];
        this.U = [.. U];
        owner = [.. own];
        island = [.. isl];
        int n = owner.Length;
        uvMin = new double[n * 2];
        uvMax = new double[n * 2];
        for (int t = 0; t < n; t++)
            for (int k = 0; k < 2; k++)
            {
                double a = this.U[t * 6 + k], b = this.U[t * 6 + 2 + k], c = this.U[t * 6 + 4 + k];
                uvMin[t * 2 + k] = Math.Min(a, Math.Min(b, c));
                uvMax[t * 2 + k] = Math.Max(a, Math.Max(b, c));
            }
        // Per texture set: its triangles, one per distinct UV triangle (copies of a mesh share
        // UVs, and UV-view selections only care about the UV footprint).
        foreach (var mi in owner.Distinct())
        {
            var seen = new HashSet<(long, long, long, long, long, long)>();
            var rep = new List<int>();
            for (int t = 0; t < n; t++)
            {
                if (owner[t] != mi) continue;
                var key = (R6(this.U[t * 6]), R6(this.U[t * 6 + 1]), R6(this.U[t * 6 + 2]), R6(this.U[t * 6 + 3]),
                           R6(this.U[t * 6 + 4]), R6(this.U[t * 6 + 5]));
                if (seen.Add(key)) rep.Add(t);
            }
            uvRep[mi] = [.. rep];
        }
    }

    static long R6(double v) => (long)Math.Round(v * 1e6, MidpointRounding.ToEven);

    /// <summary>UV island id per triangle of one mesh: triangles sharing a UV vertex.</summary>
    static int[] Islands(SppMesh m)
    {
        var f = m.Faces!;
        int nt = f.Length / 3;
        var vid = new Dictionary<(long, long), int>();
        var parent = new int[nt];
        for (int i = 0; i < nt; i++) parent[i] = i;
        int Find(int a)
        {
            int root = a;
            while (parent[root] != root) root = parent[root];
            while (parent[a] != root) { int next = parent[a]; parent[a] = root; a = next; }
            return root;
        }
        var firstTri = new Dictionary<int, int>();
        for (int t = 0; t < f.Length; t++)
        {
            int v = f[t];
            var key = (R6(m.Uvs![v * 2]), R6(m.Uvs[v * 2 + 1]));
            if (!vid.TryGetValue(key, out int id)) vid[key] = id = vid.Count;
            int tri = t / 3;
            if (firstTri.TryGetValue(id, out int other))
            {
                int ra = Find(other), rb = Find(tri);
                if (ra != rb) parent[rb] = ra;
            }
            else firstTri[id] = tri;
        }
        var outIds = new int[nt];
        for (int i = 0; i < nt; i++) outIds[i] = Find(i);
        return outIds;
    }

    /// <summary>All triangles in the islands of tris.</summary>
    public int[] IslandMembers(IEnumerable<int> tris)
    {
        var want = tris.Select(t => island[t]).ToHashSet();
        var outList = new List<int>();
        for (int t = 0; t < island.Length; t++) if (want.Contains(island[t])) outList.Add(t);
        return [.. outList];
    }

    static double[] Inverse4(double[] m)
    {
        // m row-major 4x4
        var a = (double[])m.Clone();
        var inv = new double[16];
        for (int i = 0; i < 4; i++) inv[i * 5] = 1;
        for (int c = 0; c < 4; c++)
        {
            int piv = c;
            for (int r = c + 1; r < 4; r++) if (Math.Abs(a[r * 4 + c]) > Math.Abs(a[piv * 4 + c])) piv = r;
            if (Math.Abs(a[piv * 4 + c]) < 1e-300) throw new ArithmeticException("singular matrix");
            if (piv != c)
                for (int k = 0; k < 4; k++)
                {
                    (a[c * 4 + k], a[piv * 4 + k]) = (a[piv * 4 + k], a[c * 4 + k]);
                    (inv[c * 4 + k], inv[piv * 4 + k]) = (inv[piv * 4 + k], inv[c * 4 + k]);
                }
            double d = a[c * 4 + c];
            for (int k = 0; k < 4; k++) { a[c * 4 + k] /= d; inv[c * 4 + k] /= d; }
            for (int r = 0; r < 4; r++)
            {
                if (r == c) continue;
                double f = a[r * 4 + c];
                if (f == 0) continue;
                for (int k = 0; k < 4; k++) { a[r * 4 + k] -= f * a[c * 4 + k]; inv[r * 4 + k] -= f * inv[c * 4 + k]; }
            }
        }
        return inv;
    }

    /// <summary>Triangles in front of the camera of inverse matrix M (row-major): their indices
    /// and vertices projected to [0,1] screen space. The last camera's result is kept:
    /// consecutive clicks usually come from the same view.</summary>
    (int[] Idx, double[] Xy, double[] Lo, double[] Hi) Screen(double[] M)
    {
        var key = new byte[M.Length * 8];
        Buffer.BlockCopy(M, 0, key, 0, key.Length);
        if (projKey != null && projKey.AsSpan().SequenceEqual(key)) return proj;
        var Mf = Inverse4(M);
        int n = Count;
        var idx = new List<int>();
        var xy = new List<double>();
        Span<double> pts = stackalloc double[6];
        for (int t = 0; t < n; t++)
        {
            bool front = true;
            for (int k = 0; k < 3; k++)
            {
                double x = P[t * 9 + k * 3], y = P[t * 9 + k * 3 + 1], z = P[t * 9 + k * 3 + 2];
                double hx = Mf[0] * x + Mf[1] * y + Mf[2] * z + Mf[3];
                double hy = Mf[4] * x + Mf[5] * y + Mf[6] * z + Mf[7];
                double hw = Mf[12] * x + Mf[13] * y + Mf[14] * z + Mf[15];
                if (!(hw > 1e-9)) { front = false; break; }
                pts[k * 2] = (hx / hw + 1) / 2;
                pts[k * 2 + 1] = (hy / hw + 1) / 2;
            }
            if (!front) continue;
            idx.Add(t);
            foreach (var v in pts) xy.Add(v);
        }
        int m = idx.Count;
        var lo = new double[m * 2];
        var hi = new double[m * 2];
        for (int i = 0; i < m; i++)
            for (int k = 0; k < 2; k++)
            {
                double a = xy[i * 6 + k], b = xy[i * 6 + 2 + k], c = xy[i * 6 + 4 + k];
                lo[i * 2 + k] = Math.Min(a, Math.Min(b, c));
                hi[i * 2 + k] = Math.Max(a, Math.Max(b, c));
            }
        projKey = key;
        proj = ([.. idx], [.. xy], lo, hi);
        return proj;
    }

    /// <summary>Triangle under a 3D-view click, or -1.</summary>
    public int Click(double[] M, double px, double py)
    {
        var (idx, _, lo, hi) = Screen(M);
        double x = 2 * px - 1, y = 2 * py - 1;
        double[] Mul(double z) => [M[0] * x + M[1] * y + M[2] * z + M[3], M[4] * x + M[5] * y + M[6] * z + M[7],
                                   M[8] * x + M[9] * y + M[10] * z + M[11], M[12] * x + M[13] * y + M[14] * z + M[15]];
        var a = Mul(-1); var b = Mul(1);
        if (Math.Abs(a[3]) < 1e-12 || Math.Abs(b[3]) < 1e-12) return -1;
        double ox = a[0] / a[3], oy = a[1] / a[3], oz = a[2] / a[3];
        double dx = b[0] / b[3] - ox, dy = b[1] / b[3] - oy, dz = b[2] / b[3] - oz;
        int best = -1;
        double bestT = double.PositiveInfinity;
        for (int i = 0; i < idx.Length; i++)
        {
            if (!(lo[i * 2] <= px && hi[i * 2] >= px && lo[i * 2 + 1] <= py && hi[i * 2 + 1] >= py)) continue;
            int t = idx[i];
            int o = t * 9;
            double ax = P[o], ay = P[o + 1], az = P[o + 2];
            double e1x = P[o + 3] - ax, e1y = P[o + 4] - ay, e1z = P[o + 5] - az;
            double e2x = P[o + 6] - ax, e2y = P[o + 7] - ay, e2z = P[o + 8] - az;
            double hx = dy * e2z - dz * e2y, hy = dz * e2x - dx * e2z, hz = dx * e2y - dy * e2x;
            double det = e1x * hx + e1y * hy + e1z * hz;
            if (!(Math.Abs(det) > 1e-15)) continue;
            double inv = 1.0 / det;
            double sx = ox - ax, sy = oy - ay, sz = oz - az;
            double u = inv * (sx * hx + sy * hy + sz * hz);
            double qx = sy * e1z - sz * e1y, qy = sz * e1x - sx * e1z, qz = sx * e1y - sy * e1x;
            double v = inv * (qx * dx + qy * dy + qz * dz);
            double tt = inv * (qx * e2x + qy * e2y + qz * e2z);
            if (u >= -1e-9 && v >= -1e-9 && u + v <= 1 + 1e-9 && tt > 0 && tt < bestT)
            {
                bestT = tt;
                best = t;
            }
        }
        return best;
    }

    /// <summary>Front-facing triangles whose centre falls in a 3D-view rectangle.</summary>
    public int[] Rect3d(double[] M, double[] p0, double[] p1)
    {
        var (idx, xy, _, _) = Screen(M);
        double lx = Math.Min(p0[0], p1[0]), ly = Math.Min(p0[1], p1[1]);
        double hx = Math.Max(p0[0], p1[0]), hy = Math.Max(p0[1], p1[1]);
        var outList = new List<int>();
        for (int i = 0; i < idx.Length; i++)
        {
            int o = i * 6;
            double cx = (xy[o] + xy[o + 2] + xy[o + 4]) / 3, cy = (xy[o + 1] + xy[o + 3] + xy[o + 5]) / 3;
            if (!(cx >= lx && cx <= hx && cy >= ly && cy <= hy)) continue;
            double e1x = xy[o + 2] - xy[o], e1y = xy[o + 3] - xy[o + 1];
            double e2x = xy[o + 4] - xy[o], e2y = xy[o + 5] - xy[o + 1];
            if (e1x * e2y - e1y * e2x > 0) outList.Add(idx[i]);
        }
        return [.. outList];
    }

    public int[] RectUv(double[] p0, double[] p1, int materialIndex)
    {
        double lx = Math.Min(p0[0], p1[0]), ly = Math.Min(p0[1], p1[1]);
        double hx = Math.Max(p0[0], p1[0]), hy = Math.Max(p0[1], p1[1]);
        var rep = uvRep.GetValueOrDefault(materialIndex) ?? [];
        return rep.Where(t => uvMax[t * 2] >= lx && uvMin[t * 2] <= hx && uvMax[t * 2 + 1] >= ly && uvMin[t * 2 + 1] <= hy).ToArray();
    }

    /// <summary>Triangle containing a UV point (the first one, for overlapping UVs), or -1.</summary>
    public int PointUv(double px, double py, int materialIndex)
    {
        var rep = uvRep.GetValueOrDefault(materialIndex) ?? [];
        foreach (var t in rep)
        {
            if (!(uvMin[t * 2] <= px && uvMax[t * 2] >= px && uvMin[t * 2 + 1] <= py && uvMax[t * 2 + 1] >= py)) continue;
            int o = t * 6;
            double ax = U[o], ay = U[o + 1];
            double v0x = U[o + 2] - ax, v0y = U[o + 3] - ay, v1x = U[o + 4] - ax, v1y = U[o + 5] - ay;
            double v2x = px - ax, v2y = py - ay;
            double den = v0x * v1y - v1x * v0y;
            if (Math.Abs(den) < 1e-15) continue;
            double s = (v2x * v1y - v1x * v2y) / den;
            double r = (v0x * v2y - v2x * v0y) / den;
            if (s >= 0 && r >= 0 && s + r <= 1) return t;
        }
        return -1;
    }

    /// <summary>Triangles of one texture set a polygon-fill hit selects (none for a hit it can't read).</summary>
    public int[] HitTriangles(Obj h, int materialIndex)
    {
        try { return HitTrianglesInner(h, materialIndex); }
        catch (Exception e) when (e is ArithmeticException or IndexOutOfRangeException or InvalidCastException or NullReferenceException)
        {
            return [];
        }
    }

    static double[]? Matrix(Obj h)
    {
        var v = h.GetDoubles("projViewInvMatrix");
        if (v == null || v.Length != 16) return null;
        // stored column-major: M[r][c] = v[c*4 + r]
        var M = new double[16];
        for (int r = 0; r < 4; r++)
            for (int c = 0; c < 4; c++) M[r * 4 + c] = v[c * 4 + r];
        return M.Any(x => x != 0) ? M : null;
    }

    int[] HitTrianglesInner(Obj h, int materialIndex)
    {
        long view = h.GetLong("viewType") ?? 1, gran = h.GetLong("granularity") ?? 2;
        int[] tris = [];
        if (h.Cls.EndsWith("Punctual", StringComparison.Ordinal))
        {
            var pos = h.GetDoubles("position") ?? throw new InvalidCastException("no position");
            int t;
            if (view == 1)
            {
                var M = Matrix(h);
                t = M != null ? Click(M, pos[0], pos[1]) : -1;
            }
            else t = PointUv(pos[0], pos[1], materialIndex);
            tris = t >= 0 ? [t] : [];
        }
        else if (h.Cls.EndsWith("Rect", StringComparison.Ordinal))
        {
            var p0 = h.GetDoubles("position0") ?? throw new InvalidCastException("no position0");
            var p1 = h.GetDoubles("position1") ?? throw new InvalidCastException("no position1");
            if (view == 1)
            {
                var M = Matrix(h);
                tris = M != null ? Rect3d(M, p0, p1) : [];
            }
            else tris = RectUv(p0, p1, materialIndex);
        }
        tris = tris.Where(t => owner[t] == materialIndex).ToArray();
        if (gran == 2 && tris.Length > 0)
            tris = IslandMembers(tris).Where(t => owner[t] == materialIndex).ToArray();
        return tris;
    }

    /// <summary>Triangle indices a mask's polygon fills leave selected, or null if it has none.</summary>
    public int[]? Selection(object? maskActions, int materialIndex)
    {
        var sel = new SortedSet<int>();
        bool anyDecal = false;
        foreach (var a in SppLayerInfo.Actions(maskActions))
        {
            if (a.Cls != "DataActionDecal" || !a.GetBool("enabled", true)) continue;
            anyDecal = true;
            foreach (var hv in a.GetList("hits"))
            {
                if (hv is not Obj h) continue;
                var tris = HitTriangles(h, materialIndex);
                var col = h.GetDoubles("color");
                double c0 = col != null && col.Length > 0 ? col[0] : 1.0;
                if (c0 > 0.5) sel.UnionWith(tris);
                else sel.ExceptWith(tris);
            }
        }
        return anyDecal ? [.. sel] : null;
    }

    /// <summary>Coverage of triangles in UV space, as a bool image (top row = v 1).</summary>
    public bool[] Raster(IReadOnlyCollection<int> tris, int width, int height)
    {
        var img = new bool[width * height];
        if (tris.Count == 0) return img;
        // Copies of a mesh share their UVs: draw each UV triangle once.
        var seen = new HashSet<(int, int, int, int, int, int)>();
        foreach (var t in tris)
        {
            int o = t * 6;
            int X(int k) => (int)Math.Round(U[o + k * 2] * width, MidpointRounding.ToEven);
            int Y(int k) => height - (int)Math.Round(U[o + k * 2 + 1] * height, MidpointRounding.ToEven);
            var key = (X(0), Y(0), X(1), Y(1), X(2), Y(2));
            if (!seen.Add(key)) continue;
            FillTriangle(img, width, height, key.Item1, key.Item2, key.Item3, key.Item4, key.Item5, key.Item6);
        }
        return img;
    }

    /// <summary>Fills a triangle with integer corners exactly the way Pillow 13's
    /// ImageDraw.polygon(fill=...) does (ImagingDrawPolygon and polygon_generic in Draw.c), so
    /// selections match the Python version texel for texel.</summary>
    public static void FillTriangle(bool[] img, int w, int h, int x0, int y0, int x1, int y1, int x2, int y2)
    {
        void HLine(int xa, int y, int xb)
        {
            if (y < 0 || y >= h) return;
            if (xa < 0) xa = 0;
            else if (xa >= w) return;
            if (xb < 0) return;
            if (xb >= w) xb = w - 1;
            for (int x = xa; x <= xb; x++) img[y * w + x] = true;
        }
        static int RoundUp(float f) => (int)(f >= 0 ? Math.Floor(f + 0.5f) : -Math.Floor(Math.Abs(f) + 0.5f));
        static int RoundDown(float f) => (int)(f >= 0 ? Math.Ceiling(f - 0.5f) : -Math.Ceiling(Math.Abs(f) - 0.5f));
        static float RoundF(float f) => MathF.Round(f, MidpointRounding.AwayFromZero);   // C roundf
        int[] xy = [x0, y0, x1, y1, x2, y2];
        const int count = 3;
        var edges = new List<Edge>();
        int i;
        for (i = 0; i < count - 1; i++)
        {
            int ax = xy[i * 2], ay = xy[i * 2 + 1], bx = xy[i * 2 + 2], by = xy[i * 2 + 3];
            if (ay == by && i != 0 && ay == xy[i * 2 - 1])
            {
                // a horizontal line that immediately follows another horizontal line
                var last = edges[^1];
                if (bx > ax && ax > xy[i * 2 - 2]) { last.Xmax = bx; continue; }
                if (bx < ax && ax < xy[i * 2 - 2]) { last.Xmin = bx; continue; }
            }
            edges.Add(new Edge(ax, ay, bx, by));
        }
        if (xy[i * 2] != xy[0] || xy[i * 2 + 1] != xy[1]) edges.Add(new Edge(xy[i * 2], xy[i * 2 + 1], xy[0], xy[1]));
        int ymin = h - 1, ymax = 0;
        var table = new List<Edge>();
        foreach (var e in edges)
        {
            ymin = Math.Min(ymin, e.Ymin);
            ymax = Math.Max(ymax, e.Ymax);
            if (e.Ymin == e.Ymax) { HLine(e.Xmin, e.Ymin, e.Xmax); continue; }
            table.Add(e);
        }
        if (ymin < 0) ymin = 0;
        if (ymax > h) ymax = h;
        var xx = new List<float>(8);
        for (int y = ymin; y <= ymax; y++)
        {
            xx.Clear();
            for (int k0 = 0; k0 < table.Count; k0++)
            {
                var cur = table[k0];
                if (y < cur.Ymin || y > cur.Ymax) continue;
                xx.Add((y - cur.Y0) * cur.Dx + cur.X0);
                if (y == cur.Ymax && y < ymax) xx.Add(xx[^1]);   // needed to draw consistent polygons
                else if ((y == cur.Ymin || y == cur.Ymax) && cur.Dx != 0)
                {
                    // connect discontiguous corners
                    for (int k = 0; k < k0; k++)
                    {
                        var o = table[k];
                        if ((y != o.Ymin && y != o.Ymax) || o.Dx == 0) continue;
                        if (RoundF(xx[^1]) != RoundF((y - o.Y0) * o.Dx + o.X0)) continue;
                        int offset = y == cur.Ymax ? -1 : 1;
                        float adj = (y + offset - cur.Y0) * cur.Dx + cur.X0;
                        if (y + offset >= o.Ymin && y + offset <= o.Ymax)
                        {
                            float adjOther = (y + offset - o.Y0) * o.Dx + o.X0;
                            if (xx[^1] > adj + 1 && xx[^1] > adjOther + 1)
                                xx[^1] = RoundF(Math.Max(adj, adjOther)) + 1;
                            else if (xx[^1] < adj - 1 && xx[^1] < adjOther - 1)
                                xx[^1] = RoundF(Math.Min(adj, adjOther)) - 1;
                            break;
                        }
                    }
                }
            }
            xx.Sort();
            for (int k = 1; k < xx.Count; k += 2) HLine(RoundUp(xx[k - 1]), y, RoundDown(xx[k]));
        }
    }

    sealed class Edge
    {
        public int Xmin, Xmax;
        public readonly int Ymin, Ymax, X0, Y0;
        public readonly float Dx;

        public Edge(int x0, int y0, int x1, int y1)
        {
            (Xmin, Xmax) = x0 <= x1 ? (x0, x1) : (x1, x0);
            (Ymin, Ymax) = y0 <= y1 ? (y0, y1) : (y1, y0);
            Dx = y0 == y1 ? 0f : (float)(x1 - x0) / (y1 - y0);
            X0 = x0;
            Y0 = y0;
        }
    }
}
