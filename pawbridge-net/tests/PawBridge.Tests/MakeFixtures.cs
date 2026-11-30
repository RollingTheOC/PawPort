using static PawBridge.Tests.Grid;
using SW = PawBridge.Tests.SppWriter;

namespace PawBridge.Tests;

/// <summary>Painter-style layered PSD exports, a matching model and small .spp projects.</summary>
static class MakeFixtures
{
    public const int S = 256;
    public static readonly (double[] Y, double[] X) G = Mgrid(S);
    public static double[] Yy => G.Y;
    public static double[] Xx => G.X;

    static double[] Map(Func<int, double> f) => Enumerable.Range(0, S * S).Select(f).ToArray();

    public static void Build(string path, bool gray, Dictionary<string, double[]> colors, bool withGlow = true, bool height = false)
    {
        var full = Map(_ => 1.0);
        var circle = Map(i => Clip(1.5 - Math.Sqrt(Math.Pow(Xx[i] - 0.5, 2) + Math.Pow(Yy[i] - 0.5, 2)) * 4));
        var scratches = new PsdWriter.L("Scratches", LayerPx(colors["scratch"], circle), Mask: Map(i => Clip(Yy[i] * 1.4)));
        var layers = new List<PsdWriter.Item> { new PsdWriter.L("Base", LayerPx(colors["base"], full)) };
        if (height) layers.Add(new PsdWriter.G("Wear", [scratches]));
        else
        {
            var square = Map(i => Xx[i] > 0.1 && Xx[i] < 0.35 && Yy[i] > 0.1 && Yy[i] < 0.35 ? 1.0 : 0.0);
            var decal = new PsdWriter.L("Decal", LayerPx(colors["decal"], square), Visible: false);
            layers.Add(new PsdWriter.G("Wear", [scratches, decal], Mask: Map(i => Xx[i] < 0.75 ? 1.0 : 0.0)));
            layers.Add(new PsdWriter.L("Grime", LayerPx(colors["grime"], Map(i => Clip(Xx[i]))), "multiply", 150 / 255.0));
            if (withGlow)
            {
                var stripes = Map(i => (Math.Sin(Xx[i] * 40) > 0 ? 1.0 : 0.0) * (Yy[i] > 0.6 ? 1.0 : 0.0));
                layers.Add(new PsdWriter.L("Glow", LayerPx(colors["glow"], stripes.Select(v => v * 0.5).ToArray()), "color_dodge"));
            }
        }
        PsdWriter.Save(path, (S, S), layers, gray);
    }

    public static readonly Dictionary<string, double[]> Body = new()
    {
        ["base"] = [0.12, 0.25, 0.75], ["scratch"] = [0.9, 0.9, 0.85], ["decal"] = [1, 0, 0],
        ["grime"] = [0.45, 0.32, 0.2], ["glow"] = [1.0, 0.8, 0.3],
    };

    public static void Write(string outDir)
    {
        var d = Path.Combine(outDir, "psd");
        Directory.CreateDirectory(d);
        Build(Path.Combine(d, "Robot_Body_BaseColor.psd"), false, Body);
        var rough = new Dictionary<string, double[]> { ["base"] = [0.6], ["scratch"] = [0.25], ["decal"] = [0.5], ["grime"] = [0.9], ["glow"] = [0.5] };
        Build(Path.Combine(d, "Robot_Body_Roughness.psd"), true, rough, withGlow: false);
        Build(Path.Combine(d, "Robot_Body_Height.psd"), true, new() { ["base"] = [0.5], ["scratch"] = [0.75] }, height: true);
        var head = new Dictionary<string, double[]>
        {
            ["base"] = [0.85, 0.55, 0.15], ["scratch"] = [0.2, 0.2, 0.2], ["decal"] = [0, 1, 0], ["grime"] = [0.5, 0.5, 0.5], ["glow"] = [0.3, 0.6, 1.0],
        };
        Build(Path.Combine(d, "Robot_Head_BaseColor.psd"), false, head, withGlow: false);
        File.WriteAllText(Path.Combine(d, "notes.txt"), "not a psd");
        GlbWriter.Spheres(Path.Combine(outDir, "robot.glb"), [("Body", 1.0f, [0, 0, 0]), ("Head", 0.55f, [0, 1.45f, 0])]);
        BuildSpp(Path.Combine(outDir, "robot.spp"));
        Console.WriteLine("fixtures in " + outDir);
    }

    public static SW.MeshDef Quad(float z, int material, bool normals = true) =>
        new("quad", [[0, 0, z], [1, 0, z], [1, 1, z], [0, 1, z]], [[0, 1, 2], [0, 2, 3]], material,
            [[0, 0], [1, 0], [1, 1], [0, 1]], normals ? [[0, 0, 1], [0, 0, 1], [0, 0, 1], [0, 0, 1]] : null);

    public sealed class Want
    {
        public byte[] Bc = [], HeadBc = [], Spec = [], Rough = [], Metal = [], Normal = [];
        public double[] Height = [];
        public Dictionary<string, double[]> Masks = [];
        public int Size;
    }

    /// <summary>A small Painter project: texture sets Body, Head and 'Eye Glass', cached channels
    /// including a float normal map and a Specular colour channel, meshes (Head's has no normals)
    /// and a resource PawBridge shouldn't read. Body's cached result is Painter's composite of a
    /// known stack: Base (albedo + roughness), a Wear folder with Scratches (albedo + height,
    /// masked by a soft circle) and a switched-off procedural Rust, then Grime (Multiply at 50%,
    /// masked by a soft ramp). fmt=1 writes it as newer Painter does: a format 1 document, cache
    /// entries named by channel bit with a "list" of the current ones, and stale entries left
    /// from an older save (named by flag; "1" there is Base Color, by bit Height).</summary>
    public static Want BuildSpp(string path, int size = 64, int fmt = 0)
    {
        var (yy, xx) = Mgrid(size);
        int n = size * size;
        double[] M(Func<int, double> f) => Enumerable.Range(0, n).Select(f).ToArray();
        var scratches = M(i => Clip(1.5 - Math.Sqrt(Math.Pow(xx[i] - 0.5, 2) + Math.Pow(yy[i] - 0.5, 2)) * 5));
        var grime = M(i => Clip((xx[i] - 0.4) * 5));
        double[] baseC = [0.2, 0.3, 0.8], scratchC = [0.85, 0.85, 0.8], grimeC = [0.4, 0.3, 0.2];
        var lin = new double[3][];
        for (int c = 0; c < 3; c++)
            lin[c] = M(i =>
            {
                double v = baseC[c] + (scratchC[c] - baseC[c]) * scratches[i];
                return v * (1 + (grimeC[c] - 1) * (0.5 * grime[i]));   // Multiply at 50%
            });
        var bcPlanes = new[] { lin[0].Select(Srgb).ToArray(), lin[1].Select(Srgb).ToArray(), lin[2].Select(Srgb).ToArray(), M(_ => 1) };
        var bc = SW.U8Texels(bcPlanes);
        var headPlanes = new[] { M(_ => Srgb(0.9)), M(_ => Srgb(0.6)), M(_ => Srgb(0.5)), M(_ => 1) };
        var headBc = SW.U8Texels(headPlanes);
        var heightVals = scratches.Select(v => (double)(float)(Half)(0.4 * v)).ToArray();
        var height = SW.HalfTexels([scratches.Select(v => 0.4 * v).ToArray(), M(_ => 0)]);
        var spec = SW.U8Texels([M(_ => 0.04), M(_ => 0.5), M(_ => 0.9)]);
        var roughU8 = SW.U8Texels([M(_ => 0.6), M(_ => 0)]);
        // Painter stores normals encoded (flat = 0.5, 0.5, 1) in float formats too; a tilted
        // strip on top, and a corner no layer wrote (all zero), which is flat.
        var nx = new double[n]; var ny = new double[n]; var nz = new double[n]; var na = new double[n];
        var wantNormal = new byte[n * 3];
        for (int i = 0; i < n; i++)
        {
            int y = i / size, x = i % size;
            (nx[i], ny[i], nz[i], na[i]) = (0.5, 0.5, 1.0, 1.0);
            (wantNormal[i * 3], wantNormal[i * 3 + 1], wantNormal[i * 3 + 2]) = ((byte)128, (byte)128, (byte)255);
            if (y < size / 4) { (nx[i], ny[i], nz[i], na[i]) = (0.75, 0.5, 0.95, 1.0); (wantNormal[i * 3], wantNormal[i * 3 + 1], wantNormal[i * 3 + 2]) = ((byte)191, (byte)128, (byte)242); }
            if (y >= size / 2 && x >= size / 2) (nx[i], ny[i], nz[i], na[i]) = (0, 0, 0, 0);
        }
        var normal = SW.HalfTexels([nx, ny, nz, na]);
        int log2 = (int)Math.Log2(size);
        const long BC = 1, H = 2, SPEC = 4, R = 128, Mt = 8192, N = 4194304;
        var doc = SW.Document(new SW.O("DataDocument", ("materials", new List<object?>
        {
            SW.Material("Body", 1111, log2, [BC, H, SPEC, R, Mt, N],
            [
                SW.Layer("Base", [SW.MultiFill((BC, [0.2, 0.3, 0.8]), (R, [0.6]))]),
                SW.Group("Wear", [SW.Layer("Scratches", [SW.MultiFill((BC, [0.85, 0.85, 0.8]), (H, [0.4]))], mask: [SW.Strokes(3), SW.Decal(2)]),
                                  SW.Layer("Rust", [SW.ProceduralFill("rust.sbsar")], enabled: false)]),
                SW.Layer("Grime", [SW.UniformFill(BC, [0.4, 0.3, 0.2])], mask: [SW.Decal(1)], blend: [SW.Blending(4, 0.5, BC)]),
                SW.Layer("Empty paint"),
            ]),
            SW.Material("Head", 2222, log2, [BC], [SW.Layer("Skin", [SW.UniformFill(BC, [0.9, 0.6, 0.5])])]),
            SW.Material("Eye Glass", 3333, log2, [BC], []),
        })), fmt);
        var blobs = new Dictionary<string, byte[]>
        {
            ["paint/document.bin"] = doc,
            // The scene lists its materials in another order than the texture sets, as real files
            // do; meshes point into the scene's list. Eye Glass has no uid, so it's matched by name.
            ["paint/scene.assbin"] = SW.Assbin([Quad(0, 2) with { Name = "body_mesh" }, Quad(1, 0, normals: false) with { Name = "head mesh" }, Quad(2, 1) with { Name = "eye" }],
                                               [("Head", 2222), ("Eye Glass", null), ("Body", 1111)]),
            ["texture-cache/1111/a1/1"] = SW.CacheTexture(bc, size, size, SW.SRGB8_ALPHA8),
            ["texture-cache/1111/a1/2"] = SW.CacheTexture(height, size, size, SW.RG16F),
            ["texture-cache/1111/a1/4"] = SW.CacheTexture(spec, size, size, SW.RGB8),
            ["texture-cache/1111/a1/128"] = SW.CacheTexture(roughU8, size, size, SW.RG8),
            ["texture-cache/1111/a1/4194304"] = SW.CacheTexture(normal, size, size, SW.RGBA16F),
            ["texture-cache/2222/b2/1"] = SW.CacheTexture(headBc, size, size, SW.SRGB8_ALPHA8),
            ["texture-cache/3333/c3/1"] = SW.CacheTexture(bc, size, size, SW.SRGB8_ALPHA8),
            ["resources/0123456789abcdef.sbsar"] = System.Security.Cryptography.RandomNumberGenerator.GetBytes(65536),
        };
        if (fmt == 1)
        {
            var stale = blobs.Where(kv => kv.Key.StartsWith("texture-cache/", StringComparison.Ordinal)).ToList();
            foreach (var (k, _) in stale) blobs.Remove(k);
            foreach (var (k, v) in stale)   // by channel bit
            {
                int cut = k.LastIndexOf('/');
                blobs[$"{k[..cut]}/{(int)ulong.Log2(ulong.Parse(k[(cut + 1)..]))}"] = v;
            }
            foreach (var folder in stale.Select(kv => kv.Key[..kv.Key.LastIndexOf('/')]).Distinct())
                blobs[folder + "/list"] = SW.CacheList(blobs.Keys.Where(k => k.StartsWith(folder + "/", StringComparison.Ordinal))
                                                          .Select(k => int.Parse(k[(k.LastIndexOf('/') + 1)..])).OrderBy(x => x));
            // Left over from a save by an older Painter, named by flag and not listed
            blobs["texture-cache/2222/b2/1"] = SW.CacheTexture(SW.U8Texels([M(_ => 0), M(_ => 1), M(_ => 0), M(_ => 1)]), size, size, SW.SRGB8_ALPHA8);
            blobs["texture-cache/1111/a1/128"] = SW.CacheTexture(SW.U8Texels([M(_ => 0.1), M(_ => 0)]), size, size, SW.RG8);
        }
        SW.Write(path, blobs);
        return new Want
        {
            Size = size, Bc = bc, HeadBc = headBc, Height = heightVals, Spec = spec,
            Rough = Enumerable.Range(0, n).Select(i => roughU8[i * 2]).ToArray(), Normal = wantNormal,
            Masks = new() { ["Scratches"] = scratches, ["Grime"] = grime },
        };
    }

    /// <summary>A one-texture-set project ('Shade') for how folders come across:
    ///   Base   albedo (0.7, 0.7, 0.7), roughness 0.6 and metallic 0
    ///   Tint   a Multiply folder holding Shadow (a Normal albedo fill), masked to the left half
    ///   Soft   a pass-through folder at 50% holding Spot (roughness 0.2), masked to the top half
    ///   Coat   metallic 1.0 with a mask that covers everything</summary>
    public static Want BuildSppFolders(string path, int size = 64)
    {
        var (yy, xx) = Mgrid(size);
        int n = size * size;
        double[] M(Func<int, double> f) => Enumerable.Range(0, n).Select(f).ToArray();
        var left = M(i => xx[i] < 0.5 ? 1 : 0);
        var top = M(i => yy[i] < 0.5 ? 1 : 0);
        double[] baseC = [0.7, 0.7, 0.7], shadowC = [0.3, 0.4, 0.6];
        var planes = new double[4][];
        for (int c = 0; c < 3; c++) planes[c] = M(i => Srgb(baseC[c] * (1 + (shadowC[c] - 1) * left[i])));
        planes[3] = M(_ => 1);
        var bc = SW.U8Texels(planes);
        var roughV = M(i => 0.6 + (0.2 - 0.6) * 0.5 * top[i]);
        var rough = SW.U8Texels([roughV, M(_ => 0)]);
        var metal = SW.U8Texels([M(_ => 1), M(_ => 0)]);
        const long BC = 1, R = 128, Mt = 8192;
        var tint = SW.Group("Tint", [SW.Layer("Shadow", [SW.UniformFill(BC, shadowC)], mask: [SW.Decal(1)])]);
        tint.Set("perChannelBlending", new List<object?> { SW.Blending(4, 1.0, BC) });
        var soft = SW.Group("Soft", [SW.Layer("Spot", [SW.MultiFill((R, [0.2]))], mask: [SW.Decal(1)])]);
        soft.Set("perChannelBlending", new List<object?> { SW.Blending(25, 0.5, BC | R | Mt) });
        var doc = SW.Document(new SW.O("DataDocument", ("materials", new List<object?>
        {
            SW.Material("Shade", 4444, (int)Math.Log2(size), [BC, R, Mt],
            [
                SW.Layer("Base", [SW.MultiFill((BC, baseC), (R, [0.6]), (Mt, [0.0]))]),
                tint, soft,
                SW.Layer("Coat", [SW.MultiFill((Mt, [1.0]))], mask: [SW.Decal(1)]),
            ]),
        })));
        SW.Write(path, new()
        {
            ["paint/document.bin"] = doc,
            ["paint/scene.assbin"] = SW.Assbin([Quad(0, 0) with { Name = "shade" }], [("Shade", 4444)]),
            ["texture-cache/4444/e5/1"] = SW.CacheTexture(bc, size, size, SW.SRGB8_ALPHA8),
            ["texture-cache/4444/e5/128"] = SW.CacheTexture(rough, size, size, SW.RG8),
            ["texture-cache/4444/e5/8192"] = SW.CacheTexture(metal, size, size, SW.RG8),
        });
        return new Want
        {
            Size = size, Bc = bc, Rough = Enumerable.Range(0, n).Select(i => rough[i * 2]).ToArray(),
            Metal = Enumerable.Range(0, n).Select(i => metal[i * 2]).ToArray(), Masks = new() { ["Shadow"] = left, ["Spot"] = top },
        };
    }
}
