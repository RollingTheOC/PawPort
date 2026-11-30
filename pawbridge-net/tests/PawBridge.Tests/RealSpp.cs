using PawBridge.Spp;

namespace PawBridge.Tests;

/// <summary>Checks on a real Painter project (ported from tests/test_spp.py): every tagged-binary
/// file parses with matching end offsets, every texture set has its channels, and each cached
/// map lines up with its own meshes' UVs (right way up, and not another set's).
///
/// Sharp edges in a map (paint strokes, polygon-fill masks) follow the borders of the UV
/// islands they were painted on, so the share of edges near a set's UV borders, as a multiple
/// of chance, says whether the map belongs to those meshes and is the right way up.</summary>
static class RealSpp
{
    static void Check(bool ok, string what) => Program.Check(ok, what);

    static readonly Dictionary<(string, int, int), bool[]> nearCache = [];

    /// <summary>Texels within 2 px of a UV island border of these meshes.</summary>
    static bool[] NearBorder(string key, List<SppMesh> meshes, int w, int h)
    {
        if (nearCache.TryGetValue((key, w, h), out var c)) return c;
        var inside = new bool[w * h];
        foreach (var m in meshes)
        {
            var f = m.Faces!;
            for (int t = 0; t < f.Length; t += 3)
            {
                int Px(int k) => (int)Math.Round(m.Uvs![f[t + k] * 2] * w);
                int Py(int k) => (int)Math.Round((1 - m.Uvs![f[t + k] * 2 + 1]) * h);
                Geometry.FillTriangle(inside, w, h, Px(0), Py(0), Px(1), Py(1), Px(2), Py(2));
            }
        }
        var border = new bool[w * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                if (!inside[y * w + x]) continue;
                foreach (var (dy, dx) in new[] { (0, 1), (0, -1), (1, 0), (-1, 0) })
                {
                    int yy = ((y - dy) % h + h) % h, xx = ((x - dx) % w + w) % w;   // numpy roll
                    if (!inside[yy * w + xx]) { border[y * w + x] = true; break; }
                }
            }
        var near = (bool[])border.Clone();
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                if (border[y * w + x])
                    for (int dy = -2; dy <= 2; dy++)
                        for (int dx = -2; dx <= 2; dx++)
                            near[((y + dy) % h + h) % h * w + ((x + dx) % w + w) % w] = true;
        nearCache[(key, w, h)] = near;
        return near;
    }

    /// <summary>Share of the map's sharp edges near a border, as a multiple of chance; 0 with too few edges.</summary>
    static double OnBorder(ImageF im, bool[] near, bool flip)
    {
        int w = im.Width, h = im.Height;
        float V(int y, int x) => im.Data[((flip ? h - 1 - y : y) * w + x) * 4];
        long edges = 0, onNear = 0, nearCount = near.Count(b => b);
        if (nearCount == 0) return 0;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                float v = V(y, x);
                float g = Math.Max(Math.Abs((y + 1 < h ? V(y + 1, x) : v) - v), Math.Abs((x + 1 < w ? V(y, x + 1) : v) - v));
                if (g <= 0.08f) continue;
                edges++;
                if (near[y * w + x]) onNear++;
            }
        if (edges < 1000) return 0;
        return (onNear / (double)edges) / (nearCount / (double)near.Length);
    }

    public static void Run(string path)
    {
        var blobs = Container.Open(path);
        int checkedFiles = 0;
        foreach (var (name, data) in blobs)
        {
            if (data.Length < 4 || !data.AsSpan(0, 4).SequenceEqual(SppDocParser.Magic)) continue;
            var p = new SppDocParser(data);
            p.ParseFile();
            Check(p.P == data.Length && p.Warnings.Count == 0, $"{name}: parsed to {p.P} of {data.Length}, {string.Join("; ", p.Warnings.Take(3))}");
            checkedFiles++;
        }
        Console.WriteLine("tagged-binary files parsed with matching end offsets: " + checkedFiles);
        var sp = new SppProject(path);
        Check(sp.Materials.Count > 0, "no materials");
        List<SppMesh> MeshesOf(SppMaterial m) => sp.Meshes.Where(x => sp.MaterialOfMesh(x) == m).ToList();
        foreach (var m in sp.Materials)
        {
            Console.WriteLine($"texture set {m.Name}: {m.Resolution.W}x{m.Resolution.H}, {m.Layers.Count} top-level layers, cached [{string.Join(", ", m.Cached.Keys.OrderBy(x => x))}], {MeshesOf(m).Count} mesh(es)");
            var own = MeshesOf(m);
            var others = sp.Materials.Where(o => o != m && MeshesOf(o).Count > 0).ToList();
            foreach (var (ch, map) in m.Cached)
            {
                var img = map.Load();
                Check(img.Channels == 4 && img.Min() >= 0 && img.Max() <= 1, $"{m.Name}/{ch} range");
                if (own.Count == 0) continue;
                var near = NearBorder(m.Name, own, img.Width, img.Height);
                // Orientation: colour channels are left out (decals sit inside the islands).
                if (Channels.KindOf(ch) != "color" && ch != "normal")
                {
                    double now = OnBorder(img, near, false), flipped = OnBorder(img, near, true);
                    Console.WriteLine($"  {ch}: edges on UV borders {now:F1}x chance as read, {flipped:F1}x flipped");
                    if (Math.Max(now, flipped) >= 2) Check(now > flipped, $"{m.Name}/{ch}: cached map is upside down relative to the UVs");
                }
                if (others.Count == 0 || near.Count(b => b) < 1e-4 * near.Length) continue;   // islands fill the texture (hair cards)
                double mine = OnBorder(img, near, false);
                double best = others.Max(o => OnBorder(img, NearBorder(o.Name, MeshesOf(o), img.Width, img.Height), false));
                Console.WriteLine($"  {ch}: edges on its meshes' UV borders {mine:F1}x chance, on another set's {best:F1}x");
                if (Math.Max(mine, best) >= 2) Check(mine > best, $"{m.Name}/{ch}: lines up with another texture set's meshes");
            }
        }
        Check(sp.Meshes.All(x => x.Uvs != null && x.Faces!.Max() < x.VertexCount), "meshes have UVs and valid faces");
        foreach (var w in sp.Warnings) Console.WriteLine("warning: " + w);
        Console.WriteLine("SPP TEST PASSED: " + Path.GetFileName(path));
    }
}
