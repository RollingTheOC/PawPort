using System.Buffers.Binary;
using PureHDF;

namespace PawBridge.Spp;

/// <summary>Reads Substance 3D Painter .spp project files directly (no Painter needed).
///
/// What an .spp holds (reverse engineered from real files):
///   * an HDF5 container;
///   * paint/document.bin: the layer stack in Painter's tagged binary format (SppDoc).
///     Layers are recipes: fill colours, procedural (.sbsar) sources, brush strokes and
///     polygon-fill clicks, not pixels;
///   * paint/scene.assbin: the mesh, in a variant of Assimp's binary format (Assbin);
///   * texture-cache/&lt;material uid&gt;/&lt;stack&gt;/&lt;channel&gt;: Painter's last computed result per
///     channel, LZ4-compressed GL textures. This is the exact final look.
/// </summary>
public class SppException(string message) : Exception(message);

public enum GlType { U8, U16, F16, F32 }

public static class Channels
{
    /// <summary>Painter channel bit flags -> (PawPaint channel id, kind).</summary>
    public static readonly (ulong Flag, string Id, string Kind)[] Flags =
    [
        (1, "albedo", "color"), (2, "height", "signed"), (4, "specular", "color"),
        (8, "opacity", "scalar"), (16, "emission", "color"), (32, "displacement", "signed"),
        (64, "glossiness", "scalar"), (128, "roughness", "scalar"), (8192, "metallic", "scalar"),
        (4194304, "normal", "vector"),
    ];

    public static (string Id, string Kind)? ByFlag(UInt128 flag)
    {
        foreach (var f in Flags) if (f.Flag == flag) return (f.Id, f.Kind);
        return null;
    }

    public static string KindOf(string id)
    {
        foreach (var f in Flags) if (f.Id == id) return f.Kind;
        return "scalar";
    }

    public static bool Known(string id) => Flags.Any(f => f.Id == id);

    /// <summary>GL internal format -> (component type, components).</summary>
    public static readonly Dictionary<int, (GlType Type, int Comps)> GlFormats = new()
    {
        [35907] = (GlType.U8, 4),   // SRGB8_ALPHA8
        [32856] = (GlType.U8, 4),   // RGBA8
        [32849] = (GlType.U8, 3),   // RGB8
        [35905] = (GlType.U8, 3),   // SRGB8
        [33321] = (GlType.U8, 1),   // R8
        [33323] = (GlType.U8, 2),   // RG8
        [33322] = (GlType.U16, 1),  // R16
        [33324] = (GlType.U16, 2),  // RG16
        [33325] = (GlType.F16, 1),  // R16F
        [33327] = (GlType.F16, 2),  // RG16F
        [34843] = (GlType.F16, 3),  // RGB16F
        [34842] = (GlType.F16, 4),  // RGBA16F
        [33326] = (GlType.F32, 1),  // R32F
        [33328] = (GlType.F32, 2),  // RG32F
        [34837] = (GlType.F32, 3),  // RGB32F
        [34836] = (GlType.F32, 4),  // RGBA32F
    };

    public static readonly int[] SrgbFormats = [35907, 35905];

    public static bool IsFloatFormat(int fmt) => GlFormats.TryGetValue(fmt, out var f) && f.Type is GlType.F16 or GlType.F32;
}

/// <summary>Painter's HDF5 container.</summary>
public static class Container
{
    /// <summary>{dataset path: bytes} for the datasets select(path) accepts (all by default).</summary>
    public static Dictionary<string, byte[]> Open(string path, Func<string, bool>? select = null)
    {
        var outMap = new Dictionary<string, byte[]>();
        IDisposable file;
        IH5Group root;
        try { var f = H5File.OpenRead(path); file = f; root = f; }
        catch (Exception e)
        {
            throw new SppException($"not a Substance Painter project, or the file is damaged ({e.Message})");
        }
        using (file)
        {
            void Walk(IH5Group g, string prefix)
            {
                foreach (var child in g.Children())
                {
                    var name = prefix + child.Name;
                    if (child is IH5Group sub) Walk(sub, name + "/");
                    else if (child is IH5Dataset ds && (select == null || select(name)))
                        outMap[name] = ds.Read<byte[]>();
                }
            }
            try { Walk(root, ""); }
            catch (Exception e) when (e is not SppException)
            {
                throw new SppException($"couldn't read the project container ({e.Message})");
            }
        }
        return outMap;
    }

    /// <summary>Datasets PawBridge uses. The rest (resources/*.sbsar, images) can be hundreds
    /// of megabytes, so they aren't read.</summary>
    public static bool Needed(string name) =>
        name is "paint/document.bin" or "paint/scene.assbin" || name.StartsWith("texture-cache/", StringComparison.Ordinal);
}

/// <summary>A raw cache texture: values in their stored units, top row first.</summary>
public sealed record CacheTexture(ImageF Image, int Format, GlType Type);

/// <summary>A cached channel: its size, decoded into PawPaint's conventions when asked for
/// (a 4K channel is 268 MB as float RGBA, so they aren't all kept).</summary>
public sealed class CachedMap(int width, int height, Func<ImageF> load)
{
    public readonly int Width = width, Height = height;
    public ImageF Load() => load();
}

public static class TextureCache
{
    /// <summary>A cache entry's header: (width, height, GL format). Throws on an entry
    /// PawBridge can't decode.</summary>
    public static (int W, int H, int Format) ReadMeta(byte[] blob)
    {
        var meta = new QdsReader(blob).VMap();
        if (meta.GetValueOrDefault("compression") as string != "lz4")
            throw new SppException($"unknown texture-cache compression {meta.GetValueOrDefault("compression")}");
        int fmt = Convert.ToInt32(meta.GetValueOrDefault("internalFormat") ?? 0);
        if (!Channels.GlFormats.ContainsKey(fmt)) throw new SppException($"unknown texture-cache format {fmt}");
        return (Convert.ToInt32(meta["width"]), Convert.ToInt32(meta["height"]), fmt);
    }

    /// <summary>Texture-cache entry -> float image (H, W, C) in its stored units, top row
    /// first like an image file. The cache holds OpenGL texture data, which starts with the
    /// bottom row (v = 0), so the rows are flipped. Checked on a real project: read
    /// unflipped, its roughness and height edges miss the UV island borders; flipped, they
    /// follow them.</summary>
    public static CacheTexture Decode(byte[] blob)
    {
        var r = new QdsReader(blob);
        var meta = r.VMap();
        if (meta.GetValueOrDefault("compression") as string != "lz4")
            throw new SppException($"unknown texture-cache compression {meta.GetValueOrDefault("compression")}");
        int fmt = Convert.ToInt32(meta.GetValueOrDefault("internalFormat") ?? 0);
        if (!Channels.GlFormats.TryGetValue(fmt, out var gf))
            throw new SppException($"unknown texture-cache format {fmt}");
        int w = Convert.ToInt32(meta["width"]), h = Convert.ToInt32(meta["height"]);
        int size = Convert.ToInt32(meta["bufferSize"]);
        var raw = Lz4.Decompress(blob.AsSpan(r.P + 4), size);
        int c = gf.Comps;
        var img = new ImageF(w, h, c);
        int bytesPer = gf.Type switch { GlType.U8 => 1, GlType.U16 => 2, GlType.F16 => 2, _ => 4 };
        if ((long)w * h * c * bytesPer > raw.Length) throw new SppException("texture-cache entry is too short");
        Parallel.For(0, h, y =>
        {
            int srcRow = h - 1 - y;            // bottom-first GL rows -> top-first
            long so = (long)srcRow * w * c, dst = (long)y * w * c;
            var span = raw.AsSpan();
            for (int i = 0; i < w * c; i++)
            {
                long k = so + i;
                img.Data[dst + i] = gf.Type switch
                {
                    GlType.U8 => raw[k] / 255f,
                    GlType.U16 => BinaryPrimitives.ReadUInt16LittleEndian(span[(int)(k * 2)..]) / 65535f,
                    GlType.F16 => (float)BinaryPrimitives.ReadHalfLittleEndian(span[(int)(k * 2)..]),
                    _ => BinaryPrimitives.ReadSingleLittleEndian(span[(int)(k * 4)..]),
                };
            }
        });
        return new CacheTexture(img, fmt, gf.Type);
    }

    /// <summary>Cached channel -> RGBA in PawPaint's conventions.
    /// isFloat: the cache stored floats rather than normalized integers, which for height
    /// means signed values (-1..1, 0 = flat). Normal maps are stored encoded either way.
    /// srgb: the cache's format is an sRGB one. Colour channels are converted to what
    /// PawPaint keeps: sRGB for Base Color, linear for the rest.</summary>
    public static ImageF ToPawPaintMap(string channel, string kind, ImageF arr, bool isFloat, bool srgb)
    {
        int w = arr.Width, h = arr.Height, c = arr.Channels;
        var o = new ImageF(w, h, 4);
        bool toSrgb = ColorSpace.SrgbInPawPaint(channel) && !srgb;
        bool toLin = srgb && !ColorSpace.SrgbInPawPaint(channel);
        Parallel.For(0, h, y =>
        {
            for (int x = 0; x < w; x++)
            {
                long i = (long)y * w + x;
                long s = i * c;
                var a = arr.Data;
                float r, g, b;
                switch (kind)
                {
                    case "color":
                        r = Math.Clamp(a[s], 0f, 1f);
                        g = Math.Clamp(c >= 3 ? a[s + 1] : a[s], 0f, 1f);
                        b = Math.Clamp(c >= 3 ? a[s + 2] : a[s], 0f, 1f);
                        if (toSrgb) { r = (float)ColorSpace.LinToSrgb(r); g = (float)ColorSpace.LinToSrgb(g); b = (float)ColorSpace.LinToSrgb(b); }
                        else if (toLin) { r = (float)ColorSpace.SrgbToLin(r); g = (float)ColorSpace.SrgbToLin(g); b = (float)ColorSpace.SrgbToLin(b); }
                        break;
                    case "signed":   // Painter: 0 = flat; PawPaint: mid gray = flat
                        r = Math.Clamp(isFloat ? 0.5f + 0.5f * a[s] : a[s], 0f, 1f);
                        g = b = r;
                        break;
                    case "vector":
                        // Stored encoded, float formats too: flat is (0.5, 0.5, 1). Texels no
                        // layer wrote (alpha 0, all zero) are flat.
                        if (c == 4 && a[s + 3] <= 0) { r = 0.5f; g = 0.5f; b = 1f; }
                        else
                        {
                            r = Math.Clamp(a[s], 0f, 1f);
                            g = Math.Clamp(c >= 3 ? a[s + 1] : a[s], 0f, 1f);
                            b = Math.Clamp(c >= 3 ? a[s + 2] : a[s], 0f, 1f);
                        }
                        break;
                    default:
                        r = g = b = Math.Clamp(a[s], 0f, 1f);
                        break;
                }
                long d = i * 4;
                o.Data[d] = r; o.Data[d + 1] = g; o.Data[d + 2] = b; o.Data[d + 3] = 1f;
            }
        });
        return o;
    }

    /// <summary>The texture-cache entries Painter lists as current. Newer Painter names cache
    /// entries by channel bit (format 1 documents), and a project saved by an older Painter
    /// first keeps its flag-named entries (1, 128, 8192, ...) next to them. The two schemes
    /// share names (1 is Base Color by flag but Height by bit), so only the ones in the
    /// folder's "list" count: one 16-byte big-endian channel bit per current entry.</summary>
    public static List<string> Listed(Dictionary<string, byte[]> blobs, IEnumerable<string> entries)
    {
        var keep = new List<string>();
        foreach (var k in entries)
        {
            int cut = k.LastIndexOf('/');
            var folder = k[..cut];
            var name = k[(cut + 1)..];
            if (!blobs.TryGetValue(folder + "/list", out var listing) || listing.Length % 16 != 0)
            {
                keep.Add(k); // no usable list: take what's there
                continue;
            }
            var bits = new HashSet<UInt128>();
            for (int i = 0; i < listing.Length; i += 16)
                bits.Add(BinaryPrimitives.ReadUInt128BigEndian(listing.AsSpan(i, 16)));
            if (UInt128.TryParse(name, out var n) && bits.Contains(n)) keep.Add(k);
        }
        return keep;
    }
}

/// <summary>A Painter layer as described by the document (no pixels).</summary>
public sealed class SppLayerInfo
{
    public readonly Obj Obj;
    public readonly string Name;
    public readonly bool IsGroup, Enabled;
    public readonly List<SppLayerInfo> Children = [];
    public readonly List<(string Channel, double[] Color)> Fills = [];   // from uniform sources (linear)
    public readonly List<string> Content = [];
    public readonly List<string> Mask = [];

    public SppLayerInfo(Obj obj, IReadOnlyList<UInt128> channels)
    {
        Obj = obj;
        Name = NonEmpty(obj.GetString("label")) ?? "(unnamed)";
        IsGroup = obj.Cls == "DataLayerGroup";
        Enabled = obj.GetBool("enabled", true);
        foreach (var act in Actions(obj["actions"]))
        {
            foreach (var s in act.GetList("sources"))
                if (s is Obj so && so.Cls == "DataSourceUniform")
                    foreach (var f in Channels.Flags)
                        if ((so.GetMask("channelTypes") & f.Flag) != 0 && channels.Contains(f.Flag))
                        {
                            var col = so.GetDoubles("color") ?? [];
                            int at = Fills.FindIndex(x => x.Channel == f.Id);
                            if (at >= 0) Fills[at] = (f.Id, col); else Fills.Add((f.Id, col));
                        }
            Content.Add(Describe(act));
        }
        foreach (var a in Actions(obj["maskActions"])) Mask.Add(Describe(a));
        if (obj["subStack"] is Obj sub)
            foreach (var o in sub.GetList("items"))
                if (o is Obj oo) Children.Add(new SppLayerInfo(oo, channels));
    }

    static string? NonEmpty(string? s) => string.IsNullOrEmpty(s) ? null : s;

    static string R3(double v) => Py.Repr(Math.Round(v, 3, MidpointRounding.ToEven));

    public string Summary()
    {
        var parts = new List<string>();
        if (Fills.Count > 0)
            parts.Add("fill " + string.Join(", ", Fills.Select(f => $"{f.Channel} ({string.Join(", ", f.Color.Select(R3))}{(f.Color.Length == 1 ? "," : "")})")));
        var other = Content.Where(c => !(c == "fill" && Fills.Count > 0)).ToList();
        if (other.Count > 0) parts.Add(string.Join("; ", other));
        if (Mask.Count > 0) parts.Add("mask: " + string.Join("; ", Mask));
        return string.Join(" | ", parts);
    }

    /// <summary>Flatten a DataStackActions (with nested groups) into actions.</summary>
    public static List<Obj> Actions(object? stack)
    {
        var outList = new List<Obj>();
        if (stack is not Obj so) return outList;
        foreach (var it in so.GetList("items"))
        {
            if (it is not Obj o) continue;
            if (o.Cls == "DataActionGroup") outList.AddRange(Actions(o["subStack"]));
            else outList.Add(o);
        }
        return outList;
    }

    public static string Describe(Obj act)
    {
        var kind = act.Cls.Replace("DataAction", "");
        if (kind == "Paint")
            return $"{act.GetList("strokes").Count + act.GetList("strokes3D").Count} brush stroke(s)";
        if (kind == "Decal")
            return $"polygon fill ({act.GetList("hits").Count} click(s))";
        if (kind == "Fill")
        {
            foreach (var s in act.GetList("sources"))
                if (s is Obj so && so.Cls == "DataSourceProcedural")
                {
                    var url = so.GetObj("procedural")?.GetString("urlToSbsRes") ?? "";
                    return $"procedural '{url.Split('/')[^1].Split('?')[0]}'";
                }
            return "fill";
        }
        return kind.ToLowerInvariant();
    }
}

public sealed class SppMaterial
{
    public readonly Obj Obj;
    public readonly string Name;
    public readonly ulong? Uid;
    public readonly (int W, int H) Resolution;
    public readonly List<UInt128> ChannelFlags = [];
    public readonly List<SppLayerInfo> Layers = [];
    public readonly Dictionary<string, CachedMap> Cached = [];   // PawPaint channel id -> Painter's result
    public readonly Dictionary<string, string> CacheKeys = [];   // channel id -> texture-cache dataset
    public readonly List<string> CachedOrder = [];               // channels in the order they were read
    public readonly bool UvTiles;

    public SppMaterial(Obj obj)
    {
        Obj = obj;
        Name = obj.GetString("sceneMaterialName") is { Length: > 0 } n ? n : "Material";
        Uid = obj["sceneMaterialUID"] switch { ulong u => u, long l => (ulong)l, _ => null };
        var rl = obj["resolutionLog2"] as long[] ?? [11, 11];
        Resolution = (1 << (int)rl[0], 1 << (int)rl[1]);
        var stack = obj.GetList("stacks").FirstOrDefault() as Obj;
        if (stack != null)
        {
            foreach (var c in stack.GetList("channels"))
                if (c is Obj co) ChannelFlags.Add(Obj.Mask(co["type"]));
            if (stack["stack"] is Obj st)
                foreach (var o in st.GetList("items"))
                    if (o is Obj oo) Layers.Add(new SppLayerInfo(oo, ChannelFlags));
        }
        UvTiles = obj.GetBool("useUVTiles", false);
    }
}

public sealed class SppProject
{
    public readonly string Path;
    public readonly List<string> Warnings = [];
    public readonly List<SppMaterial> Materials = [];
    public List<SppMesh> Meshes = [];
    public List<SceneMaterial> SceneMaterials = [];
    /// <summary>The texture-cache datasets ({path: bytes}), kept for the layer rebuild.</summary>
    public readonly Dictionary<string, byte[]> CacheBlobs = [];
    public (uint Format, uint Version) DocumentVersion;

    public SppProject(string path)
    {
        Path = path;
        var blobs = Container.Open(path, Container.Needed);
        if (!blobs.TryGetValue("paint/document.bin", out var docBytes))
            throw new SppException("not a Substance Painter project (no paint/document.bin)");
        var parser = new SppDocParser(docBytes);
        object? docValue;
        try { docValue = parser.ParseFile(); }
        catch (Exception e) when (e is SppDocException or InvalidDataException)
        {
            throw new SppException($"couldn't read this project's layer stack (Painter document format {parser.Version.Format}.{parser.Version.Version}): {e.Message}");
        }
        DocumentVersion = parser.Version;
        var doc = docValue as Obj ?? throw new SppException("the project's document has no layer stack");
        // Format 1 numbers a channel by its bit (albedo 0, metallic 13), format 0 by the flag
        // 1 << bit. Flags are used from here on. Channel masks (channelTypes) are bit sets in both.
        bool byBit = parser.Version.Format >= 1;
        if (byBit)
            foreach (var m in doc.GetList("materials").OfType<Obj>())
                foreach (var st in m.GetList("stacks").OfType<Obj>())
                    foreach (var c in st.GetList("channels").OfType<Obj>())
                        if (c.GetLong("type") is long t && t >= 0 && t < 128)
                            c["type"] = (UInt128)1 << (int)t;
        foreach (var m in doc.GetList("materials").OfType<Obj>()) Materials.Add(new SppMaterial(m));
        // Mesh, and the scene's own material list its meshes point into
        if (blobs.TryGetValue("paint/scene.assbin", out var assbin))
        {
            try { (Meshes, SceneMaterials) = Assbin.ReadScene(assbin); }
            catch (Exception e) when (e is AssbinException or ArgumentOutOfRangeException or IndexOutOfRangeException)
            {
                Warnings.Add($"couldn't read the embedded mesh: {e.Message}");
            }
            if (Meshes.Count > 0 && SceneMaterials.Count == 0 && Materials.Count > 1)
                Warnings.Add("couldn't read the mesh's material list; meshes are matched to texture sets by position, which may be wrong");
        }
        foreach (var (k, v) in blobs)
            if (k.StartsWith("texture-cache/", StringComparison.Ordinal)) CacheBlobs[k] = v;
        // Cached channel results
        foreach (var m in Materials)
        {
            var prefix = $"texture-cache/{m.Uid}/";
            var entries = blobs.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal) && IsDigits(k[(k.LastIndexOf('/') + 1)..])).ToList();
            if (byBit) entries = TextureCache.Listed(blobs, entries);
            entries.Sort(StringComparer.Ordinal);
            foreach (var k in entries)
            {
                var nameText = k[(k.LastIndexOf('/') + 1)..];
                if (!UInt128.TryParse(nameText, out var n)) continue;
                UInt128 flag = byBit ? (n < 128 ? (UInt128)1 << (int)n : 0) : n;
                var ch = Channels.ByFlag(flag);
                if (ch == null)
                {
                    Warnings.Add($"{m.Name}: unknown cached channel {nameText}");
                    continue;
                }
                var (cid, kind) = ch.Value;
                try
                {
                    var blob = blobs[k];
                    var (w, h, _) = TextureCache.ReadMeta(blob);
                    m.Cached[cid] = new CachedMap(w, h, () =>
                    {
                        var tex = TextureCache.Decode(blob);
                        return TextureCache.ToPawPaintMap(cid, kind, tex.Image, Channels.IsFloatFormat(tex.Format),
                                                          Channels.SrgbFormats.Contains(tex.Format));
                    });
                    m.CacheKeys[cid] = k;
                    if (!m.CachedOrder.Contains(cid)) m.CachedOrder.Add(cid);
                }
                catch (Exception e) when (e is SppException or InvalidDataException or InvalidCastException or KeyNotFoundException or ArgumentException)
                {
                    Warnings.Add($"{m.Name}: couldn't decode cached {cid}: {e.Message}");
                }
            }
            var missing = m.ChannelFlags.Select(Channels.ByFlag).Where(c => c != null && !m.Cached.ContainsKey(c.Value.Id))
                                        .Select(c => c!.Value.Id).ToList();
            if (m.Cached.Count == 0)
                Warnings.Add($"{m.Name}: this .spp has no cached textures (open and save it in Painter once to create them)");
            else if (missing.Count > 0)
                Warnings.Add($"{m.Name}: no cached result for {string.Join(", ", missing)} (left at PawPaint's defaults)");
        }
    }

    static bool IsDigits(string s) => s.Length > 0 && s.All(char.IsAsciiDigit);

    /// <summary>The texture set a mesh is painted with, or null. mesh.Material indexes the
    /// scene's material list, not the document's texture sets, and the two orders can differ.
    /// The scene material's uid (then its name) says which texture set it is.</summary>
    public SppMaterial? MaterialOfMesh(SppMesh mesh)
    {
        if (mesh.Material >= 0 && mesh.Material < SceneMaterials.Count)
        {
            var sm = SceneMaterials[mesh.Material];
            if (sm.Uid != null)
                foreach (var m in Materials) if (m.Uid == sm.Uid) return m;
            if (sm.Name != null)
                foreach (var m in Materials) if (m.Name == sm.Name) return m;
        }
        if (mesh.Material >= 0 && mesh.Material < Materials.Count) return Materials[mesh.Material];
        return Materials.Count > 0 ? Materials[0] : null;
    }

    public string MaterialNameOfMesh(SppMesh mesh) => MaterialOfMesh(mesh)?.Name ?? "Material";
}
