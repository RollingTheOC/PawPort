using System.Text.RegularExpressions;
using PawBridge.Psd;
using PawBridge.Spp;

namespace PawBridge;

/// <summary>A rectangle of RGBA (or gray, for masks) pixels placed on the texture.</summary>
public class Crop(ImageF data, int left, int top)
{
    public readonly ImageF Data = data;
    public readonly int Left = left, Top = top;
    public virtual bool Uniform => false;

    /// <summary>The same crop on a canvas scaled by (sx, sy).</summary>
    public virtual Crop Scaled(double sx, double sy)
    {
        int nw = Math.Max(1, (int)Math.Round(Data.Width * sx, MidpointRounding.ToEven));
        int nh = Math.Max(1, (int)Math.Round(Data.Height * sy, MidpointRounding.ToEven));
        return new Crop(Data.Resize(nw, nh), (int)Math.Round(Left * sx, MidpointRounding.ToEven), (int)Math.Round(Top * sy, MidpointRounding.ToEven));
    }

    /// <summary>Full-canvas copy; background fills everything outside the crop.</summary>
    public virtual ImageF Place(int width, int height, float background)
    {
        if (Left == 0 && Top == 0 && Data.Width == width && Data.Height == height) return Data;   // already the canvas
        int C = Data.Channels;
        var outImg = new ImageF(width, height, C);
        if (background != 0) Array.Fill(outImg.Data, background);
        int x0 = Math.Max(Left, 0), y0 = Math.Max(Top, 0);
        int x1 = Math.Min(Left + Data.Width, width), y1 = Math.Min(Top + Data.Height, height);
        if (x1 > x0 && y1 > y0)
            for (int y = y0; y < y1; y++)
                Array.Copy(Data.Data, ((long)(y - Top) * Data.Width + (x0 - Left)) * C,
                           outImg.Data, ((long)y * width + x0) * C, (long)(x1 - x0) * C);
        return outImg;
    }
}

/// <summary>One value over the whole texture (a Painter fill), never stored full size.</summary>
public sealed class UniformCrop(float[] rgba) : Crop(new ImageF(1, 1, 4, [.. rgba]), 0, 0)
{
    public readonly float[] Value = [.. rgba];
    public override bool Uniform => true;
    public override Crop Scaled(double sx, double sy) => this;
    public override ImageF Place(int width, int height, float background) => ImageF.Filled(width, height, Value);
}

/// <summary>Where a layer's pixels for one channel come from.</summary>
public abstract class LayerSource
{
    public virtual float[]? Uniform => null;
    public virtual int Left => 0;
    public virtual int Top => 0;
    /// <summary>Colour (+ alpha) pixels as stored, or null.</summary>
    public abstract ImageF? Pixels();
}

public sealed class PsdSource(PsdLayer layer) : LayerSource
{
    public readonly PsdLayer Layer = layer;
    public override int Left => Layer.Left;
    public override int Top => Layer.Top;
    public override ImageF? Pixels() => Layer.Pixels();
}

/// <summary>Pixels that come from elsewhere (Painter's cached result), made when needed.</summary>
public sealed class ArraySource(Func<ImageF> load, int left = 0, int top = 0) : LayerSource
{
    readonly Func<ImageF> load = load;
    readonly int left = left, top = top;
    public ArraySource(ImageF rgba, int left = 0, int top = 0) : this(() => rgba, left, top) { }
    public override int Left => left;
    public override int Top => top;
    public override ImageF? Pixels() => load();
}

/// <summary>A single RGBA value over the whole texture (a Painter fill).</summary>
public sealed class UniformSource(float[] rgba) : LayerSource
{
    readonly float[] value = rgba;
    public override float[]? Uniform => value;
    public override ImageF? Pixels() => null;
}

public sealed class LayerNode
{
    static int nextUid;
    public readonly int Uid;
    public string? Name;
    public readonly bool IsGroup;
    public LayerNode? Parent;
    public readonly List<LayerNode> Children = [];        // bottom first, like PSD
    public bool Visible = true;                           // as exported from Painter
    public bool UserVisible = true;                       // toggled in the app
    public bool MaskEnabled = true;
    public Dictionary<string, string> Blend = [];         // channel -> blend name ("normal", "multiply", ...)
    public Dictionary<string, double> Opacity = [];       // channel -> 0..1
    public readonly Dictionary<string, Dictionary<int, LayerSource>> Sources = [];   // channel -> tile -> source
    public readonly Dictionary<(string, int), (double, double)> Scales = [];         // when that PSD's size differs
    public PsdNode? MaskLayer;                            // PSD layer whose mask is used
    public (double, double) MaskScale = (1.0, 1.0);
    public string Note = "";
    public bool Reference;                                // listed for information only (.spp recipes)
    public bool Rebuilt;                                  // a Painter layer rebuilt from an .spp
    public bool Exact;                                    // Painter's exact final result
    public Func<int, float[]>? MaskFn;                    // stride -> mask (computed when needed)
    public (int W, int H) MaskFnSize;                     // full size of MaskFn's mask
    public int MaskBits = 8;
    public bool MaskDisabledInPsd;
    readonly Dictionary<(string, int), Crop?> cropCache = [];

    public LayerNode(string? name, bool isGroup, LayerNode? parent = null)
    {
        Uid = Interlocked.Increment(ref nextUid);
        Name = name;
        IsGroup = isGroup;
        Parent = parent;
    }

    public string Path()
    {
        var parts = new List<string>();
        for (var n = this; n != null && n.Name != null; n = n.Parent) parts.Add(n.Name);
        parts.Reverse();
        return string.Join("/", parts);
    }

    /// <summary>Pre-order, bottom first.</summary>
    public IEnumerable<LayerNode> Walk()
    {
        foreach (var c in Children)
        {
            yield return c;
            if (c.IsGroup)
                foreach (var d in c.Walk()) yield return d;
        }
    }

    public bool EffectiveVisible()
    {
        for (var n = this; n != null && n.Name != null; n = n.Parent)
            if (!n.UserVisible) return false;
        return true;
    }

    public string PrimaryChannel()
    {
        foreach (var ch in TextureSet.ChannelOrder)
            if (Blend.ContainsKey(ch)) return ch;
        return Blend.Count > 0 ? Blend.Keys.OrderBy(k => k, StringComparer.Ordinal).First() : "albedo";
    }

    public string BlendFor(string channel) => Blend.GetValueOrDefault(channel) ?? Blend.GetValueOrDefault(PrimaryChannel()) ?? "normal";
    public double OpacityFor(string channel) => Opacity.TryGetValue(channel, out var v) ? v : Opacity.GetValueOrDefault(PrimaryChannel(), 1.0);

    public static ImageF ToRgba(ImageF arr)
    {
        int c = arr.Channels;
        if (c == 4) return arr;
        var o = new ImageF(arr.Width, arr.Height, 4);
        for (int i = 0, n = arr.PixelCount; i < n; i++)
        {
            long s = (long)i * c, d = (long)i * 4;
            switch (c)
            {
                case 1: o.Data[d] = o.Data[d + 1] = o.Data[d + 2] = arr.Data[s]; o.Data[d + 3] = 1; break;
                case 2: o.Data[d] = o.Data[d + 1] = o.Data[d + 2] = arr.Data[s]; o.Data[d + 3] = arr.Data[s + 1]; break;
                case 3: o.Data[d] = arr.Data[s]; o.Data[d + 1] = arr.Data[s + 1]; o.Data[d + 2] = arr.Data[s + 2]; o.Data[d + 3] = 1; break;
                default: for (int k = 0; k < 4; k++) o.Data[d + k] = arr.Data[s + k]; break;
            }
        }
        return o;
    }

    /// <summary>Full-resolution RGBA crop of this layer for a channel.</summary>
    public Crop? CropFor(string channel, int tile = 1001)
    {
        if (!Sources.TryGetValue(channel, out var tiles) || !tiles.TryGetValue(tile, out var src)) return null;
        lock (cropCache)
        {
            if (cropCache.TryGetValue((channel, tile), out var cached)) return cached;
        }
        Crop? crop;
        if (src.Uniform is { } u) crop = new UniformCrop(u);
        else
        {
            ImageF? data = null;
            try { data = src.Pixels() is { } px ? ToRgba(px) : null; }
            catch (Exception e) when (e is PsdException or SppException or InvalidDataException or ArgumentException or IndexOutOfRangeException) { data = null; }
            if (data == null || data.Data.Length == 0) crop = null;
            else
            {
                crop = new Crop(data, src.Left, src.Top);
                if (Scales.TryGetValue((channel, tile), out var sc)) crop = crop.Scaled(sc.Item1, sc.Item2);
            }
        }
        // Full-size pixels aren't kept (a 4K layer is 268 MB per channel); previews keep a
        // small copy of their own, and an export reads each layer once.
        if (crop == null || crop.Uniform)
            lock (cropCache) cropCache[(channel, tile)] = crop;
        return crop;
    }

    public bool HasMask => MaskLayer != null || MaskFn != null;

    /// <summary>(crop of mask values, background value) or (null, 1).</summary>
    public (Crop? Crop, float Background) MaskCrop()
    {
        if (MaskFn != null)   // computed full size each time: too big to keep per layer
            return (new Crop(new ImageF(MaskFnSize.W, MaskFnSize.H, 1, MaskFn(1)), 0, 0), 0f);
        if (MaskLayer?.Mask == null) return (null, 1f);
        var m = MaskLayer.Mask;
        var img = m.Pixels();
        float bg = m.BackgroundColor / 255f;
        Crop? crop = img != null ? new Crop(img, m.Left, m.Top) : null;
        if (crop != null && MaskScale != (1.0, 1.0)) crop = crop.Scaled(MaskScale.Item1, MaskScale.Item2);
        return (crop, bg);
    }

    public void DropCache()
    {
        lock (cropCache) cropCache.Clear();
    }
}

public sealed class TextureSet(string name)
{
    public static readonly string[] ChannelOrder = ["albedo", "roughness", "metallic", "normal", "height", "emission"];
    public static readonly Dictionary<string, string> BuiltinKinds = new()
    {
        ["albedo"] = "color", ["roughness"] = "scalar", ["metallic"] = "scalar",
        ["normal"] = "vector", ["height"] = "signed", ["emission"] = "color",
    };
    public static readonly Dictionary<string, float[]> Defaults = new()
    {
        ["albedo"] = [0.5f, 0.5f, 0.5f], ["roughness"] = [0.5f, 0.5f, 0.5f], ["metallic"] = [0f, 0f, 0f],
        ["normal"] = [0.5f, 0.5f, 1f], ["height"] = [0.5f, 0.5f, 0.5f], ["emission"] = [0f, 0f, 0f],
    };
    public const int PreviewMax = 1024;

    public readonly string Name = name;
    public readonly LayerNode Root = new(null, true);
    public readonly Dictionary<(string, int), string> Files = [];
    public readonly Dictionary<string, string> Kinds = [];        // channel -> kind
    public readonly Dictionary<string, string> Conventions = [];  // channel -> "opengl"/"directx"
    public readonly Dictionary<string, int> Depth = [];           // channel -> bits per channel
    public (int W, int H)? Size;
    public List<int> Tiles = [];
    public readonly List<string> Warnings = [];
    public Rebuilt? Rebuild;

    public (int W, int H) SizeOrDefault => Size ?? (1, 1);

    public IReadOnlyList<string> Channels =>
        [.. ChannelOrder.Where(Kinds.ContainsKey), .. Kinds.Keys.Where(c => !ChannelOrder.Contains(c)).OrderBy(c => c, StringComparer.Ordinal)];

    public (int W, int H) PreviewSize()
    {
        var (w, h) = SizeOrDefault;
        double s = Math.Min(1.0, PreviewMax / (double)Math.Max(w, h));
        return (Math.Max(1, (int)Math.Round(w * s, MidpointRounding.ToEven)), Math.Max(1, (int)Math.Round(h * s, MidpointRounding.ToEven)));
    }

    public List<LayerNode> Nodes() => [.. Root.Walk()];

    public void AddPsd(string path, string channel, int tile, string? convention)
    {
        var psd = PsdFile.Open(path);
        var size = (psd.Width, psd.Height);
        if (Size == null) Size = size;
        else if (size != Size.Value)
            Warnings.Add($"{System.IO.Path.GetFileName(path)} is {size.Item1}x{size.Item2}, the rest of {Name} is {Size.Value.W}x{Size.Value.H}; it's scaled to match");
        Files[(channel, tile)] = path;
        Depth[channel] = Math.Max(Depth.GetValueOrDefault(channel, 8), psd.Depth);
        if (!Kinds.ContainsKey(channel))
            Kinds[channel] = BuiltinKinds.GetValueOrDefault(channel) ?? (psd.IsGray ? "scalar" : "color");
        if (convention != null) Conventions[channel] = convention;
        if (!Tiles.Contains(tile))
        {
            Tiles.Add(tile);
            Tiles.Sort();
        }
        Merge(psd.Root, Root, channel, tile, size);
    }

    static bool MaskIsTrivial(PsdNode layer, (int W, int H) size)
    {
        try
        {
            var m = layer.Mask;
            if (m == null) return true;
            var img = m.Pixels();
            bool insideWhite = img == null || img.Min() >= 1f;
            if (!insideWhite) return false;
            if (m.BackgroundColor == 255) return true;
            return m.Left <= 0 && m.Top <= 0 && m.Right >= size.W && m.Bottom >= size.H;
        }
        catch (Exception e) when (e is PsdException or InvalidDataException or ArgumentException)
        {
            return true;
        }
    }

    void Merge(PsdGroup group, LayerNode node, string channel, int tile, (int W, int H) psdSize)
    {
        // Pixels of a PSD whose size differs from the set's are scaled onto the set's canvas.
        var scale = (Size!.Value.W / (double)psdSize.W, Size.Value.H / (double)psdSize.H);
        var seen = new Dictionary<string, int>();
        int insertAt = 0;
        foreach (var layer in group.Children)   // bottom to top
        {
            var name = string.IsNullOrEmpty(layer.Name) ? "Layer" : layer.Name;
            seen[name] = seen.GetValueOrDefault(name) + 1;
            LayerNode? match = null;
            int count = 0;
            for (int i = 0; i < node.Children.Count; i++)
            {
                var c = node.Children[i];
                if (c.Name == name && c.IsGroup == layer.IsGroup)
                {
                    count++;
                    if (count == seen[name])
                    {
                        match = c;
                        insertAt = i + 1;
                        break;
                    }
                }
            }
            if (match == null)
            {
                match = new LayerNode(name, layer.IsGroup, node);
                node.Children.Insert(insertAt, match);
                insertAt++;
                match.Visible = match.UserVisible = layer.Visible;
            }
            else
            {
                match.Visible = match.Visible || layer.Visible;
                match.UserVisible = match.Visible;
            }
            match.Blend[channel] = layer.BlendName;
            match.Opacity[channel] = layer.Opacity / 255.0;
            if (layer.HasMask && match.MaskLayer == null && !MaskIsTrivial(layer, psdSize))
            {
                match.MaskLayer = layer;
                match.MaskScale = scale;
                match.MaskDisabledInPsd = layer.Mask!.Disabled;
                match.MaskEnabled = !match.MaskDisabledInPsd;
            }
            if (layer is PsdGroup g)
                Merge(g, match, channel, tile, psdSize);
            else if (layer is PsdLayer pl && pl.Kind is "pixel" or "smartobject" or "type" or "shape")
            {
                if (!match.Sources.TryGetValue(channel, out var tiles)) match.Sources[channel] = tiles = [];
                tiles[tile] = new PsdSource(pl);
                if (scale != (1.0, 1.0)) match.Scales[(channel, tile)] = scale;
            }
            else if (layer is PsdLayer other)
                Warnings.Add($"{Name}: '{match.Path()}' is a {other.Kind} layer, which can't be converted");
        }
    }
}

public sealed class Project
{
    public readonly Dictionary<string, TextureSet> Sets = [];
    public readonly List<string> Warnings = [];
    public string? Folder;
    public SppProject? Spp;
    public IEnumerable<string> SetNames => Sets.Keys.OrderBy(k => k, StringComparer.Ordinal);

    public static Project FromFolder(string folder, Action<int, int, string>? progress = null)
    {
        var proj = new Project { Folder = folder };
        var files = Directory.EnumerateFiles(folder).Select(System.IO.Path.GetFileName).OfType<string>()
            .Where(f => f.EndsWith(".psd", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".psb", StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f, StringComparer.Ordinal).ToList();
        var parsed = new List<(string File, Names.Parsed Info)>();
        foreach (var f in files)
        {
            var packed = Names.PackedSuffix(f);
            if (packed != null)
            {
                proj.Warnings.Add($"skipped {f}: '{packed}' is a packed map, which PawPaint can't split. Export with separate maps (for example the PBR Metallic Roughness preset)");
                continue;
            }
            var info = Names.ParseFilename(f);
            if (info == null) proj.Warnings.Add($"skipped {f}: can't tell its texture set and channel");
            else parsed.Add((f, info.Value));
        }
        parsed = Names.UdimInName(parsed);
        for (int i = 0; i < parsed.Count; i++)
        {
            var (f, info) = parsed[i];
            progress?.Invoke(i, parsed.Count, f);
            if (!proj.Sets.TryGetValue(info.Set, out var ts)) proj.Sets[info.Set] = ts = new TextureSet(info.Set);
            try { ts.AddPsd(System.IO.Path.Combine(folder, f), info.Channel, info.Tile, info.Convention); }
            catch (Exception e) when (e is PsdException or IOException or InvalidDataException or ArgumentException or IndexOutOfRangeException or UnauthorizedAccessException)
            {
                proj.Warnings.Add($"could not read {f}: {e.Message}");
            }
        }
        foreach (var name in proj.Sets.Where(kv => kv.Value.Size == null).Select(kv => kv.Key).ToList())
        {
            proj.Warnings.Add($"texture set {name}: no readable PSDs, skipped");
            proj.Sets.Remove(name);
        }
        foreach (var ts in proj.Sets.Values) proj.Warnings.AddRange(ts.Warnings);
        if (proj.Sets.Count == 0) proj.Warnings.Add("no Painter PSD exports found in " + folder);
        return proj;
    }
}

/// <summary>File names of Painter's PSD exports, and names in PawPaint.</summary>
public static class Names
{
    public readonly record struct Parsed(string Set, string Channel, int Tile, string? Convention);

    // File-name suffix (lowercase) -> PawPaint channel id
    static readonly Dictionary<string, string> ChannelSuffixes = new()
    {
        ["basecolor"] = "albedo", ["base_color"] = "albedo", ["albedo"] = "albedo", ["diffuse"] = "albedo", ["color"] = "albedo",
        ["roughness"] = "roughness", ["metallic"] = "metallic", ["metalness"] = "metallic",
        ["normal"] = "normal", ["normal_opengl"] = "normal", ["normal_directx"] = "normal",
        ["height"] = "height", ["displacement"] = "height", ["emissive"] = "emission", ["emission"] = "emission",
        // Painter preset names with an underscore inside, which would otherwise split the
        // texture set name (Robot_Body_Mixed_AO is set Robot_Body).
        ["mixed_ao"] = "ao", ["ambient_occlusion"] = "ao", ["ambientocclusion"] = "ao", ["ao"] = "ao",
    };
    // Packed maps (several channels in one image) PawPaint can't split.
    static readonly string[] PackedSuffixes = ["occlusionroughnessmetallic", "occlusion_roughness_metallic", "orm", "rma",
                                               "maskmap", "mask_map", "metallicsmoothness", "metallic_smoothness"];

    static (string Stem, int Tile) StemAndTile(string path)
    {
        var stem = System.IO.Path.GetFileNameWithoutExtension(path);
        var m = Regex.Match(stem, @"^(.*?)[._](1\d\d\d)$");
        return m.Success ? (m.Groups[1].Value, int.Parse(m.Groups[2].Value)) : (stem, 1001);
    }

    static IEnumerable<string> ByLength(IEnumerable<string> s) => s.OrderByDescending(x => x.Length);

    /// <summary>The packed-map suffix a file name ends with ('OcclusionRoughnessMetallic', ...) or null.</summary>
    public static string? PackedSuffix(string path)
    {
        var (stem, _) = StemAndTile(path);
        var low = stem.ToLowerInvariant();
        foreach (var suffix in ByLength(PackedSuffixes))
            if (low.EndsWith("_" + suffix, StringComparison.Ordinal)) return stem[^suffix.Length..];
        return null;
    }

    public static Parsed? ParseFilename(string path)
    {
        var (stem, tile) = StemAndTile(path);
        var low = stem.ToLowerInvariant();
        foreach (var suffix in ByLength(ChannelSuffixes.Keys))
            if (low.EndsWith("_" + suffix, StringComparison.Ordinal))
            {
                string? conv = suffix.Contains("directx") ? "directx" : suffix.Contains("opengl") ? "opengl" : null;
                return new Parsed(stem[..^(suffix.Length + 1)], ChannelSuffixes[suffix], tile, conv);
            }
        int us = stem.LastIndexOf('_');
        if (us >= 0)   // custom channel, e.g. Robot_Body_Opacity
        {
            var cid = Regex.Replace(stem[(us + 1)..].ToLowerInvariant(), "[^a-z0-9_]", "_");
            if (cid.Length > 0 && char.IsLetter(cid[0]))
                return new Parsed(stem[..us], cid.Length > 32 ? cid[..32] : cid, tile, null);
        }
        return null;
    }

    /// <summary>Some export presets put the UDIM tile before the channel (Robot_Body_1002_BaseColor).
    /// Read those as tiles of one set, not one set per tile, when the names show several tiles
    /// of the same set (or tile 1001 alone), so a set that merely ends in a number stays as it is.</summary>
    public static List<(string, Parsed)> UdimInName(List<(string File, Parsed Info)> parsed)
    {
        var tilesOf = new Dictionary<string, HashSet<int>>();
        var re = new Regex(@"^(.*)_(1\d\d\d)$");
        foreach (var (_, p) in parsed)
        {
            var m = re.Match(p.Set);
            if (m.Success && p.Tile == 1001)
            {
                if (!tilesOf.TryGetValue(m.Groups[1].Value, out var s)) tilesOf[m.Groups[1].Value] = s = [];
                s.Add(int.Parse(m.Groups[2].Value));
            }
        }
        var udim = tilesOf.Where(kv => kv.Value.Count > 1 || kv.Value.SetEquals([1001])).Select(kv => kv.Key).ToHashSet();
        var outList = new List<(string, Parsed)>();
        foreach (var (f, p) in parsed)
        {
            var m = re.Match(p.Set);
            if (m.Success && p.Tile == 1001 && udim.Contains(m.Groups[1].Value))
                outList.Add((f, p with { Set = m.Groups[1].Value, Tile = int.Parse(m.Groups[2].Value) }));
            else outList.Add((f, p));
        }
        return outList;
    }

    /// <summary>'Robot_Body', 'Robot_Head' -> {'Robot_Body': 'Body', ...} when they share a mesh prefix.</summary>
    public static Dictionary<string, string> CommonPrefixStrip(IEnumerable<string> names)
    {
        var list = names.ToList();
        if (list.Count < 2)
            return list.ToDictionary(n => n, n => n.Contains('_') ? n[(n.IndexOf('_') + 1)..] : n);
        var parts = list.Select(n => n.Split('_')).ToList();
        int k = 0;
        while (parts.All(p => p.Length > k + 1) && parts.Select(p => p[k]).Distinct().Count() == 1) k++;
        return list.Zip(parts).ToDictionary(z => z.First, z => string.Join("_", z.Second.Skip(k)));
    }

    /// <summary>The model material a texture set belongs to.</summary>
    public static string? MatchMaterial(string setName, IEnumerable<string> materialNames)
    {
        var low = setName.ToLowerInvariant();
        string? best = null;
        foreach (var m in materialNames)
        {
            var ml = m.ToLowerInvariant();
            if (low == ml || low.EndsWith("_" + ml, StringComparison.Ordinal) || low.EndsWith(ml, StringComparison.Ordinal))
                if (best == null || m.Length > best.Length) best = m;
        }
        return best;
    }
}

/// <summary>Projects from a Substance Painter .spp file.</summary>
public static class SppImport
{
    /// <summary>With layers (the default), each texture set's Painter layer stack is rebuilt as
    /// real layers: Painter's folders, names, fill values and blend modes, with each mask
    /// solved from Painter's exact cached result, so the layers composite to what Painter
    /// showed. Painter's exact result is kept on top, hidden, to compare against. Without
    /// layers, or when a texture set has no cached result, the set gets that exact result as
    /// its one layer, with Painter's stack listed for reference.</summary>
    public static Project Load(string path, Action<int, int, string>? progress = null, bool layers = true, Action<string>? log = null)
    {
        progress?.Invoke(0, 2, "Reading " + System.IO.Path.GetFileName(path));
        var sp = new SppProject(path);
        var proj = new Project { Folder = System.IO.Path.GetDirectoryName(path), Spp = sp };
        proj.Warnings.AddRange(sp.Warnings);
        var rebuilt = new Dictionary<string, Rebuilt>();
        if (layers && sp.Materials.Any(m => m.Cached.Count > 0))
            rebuilt = Spp.Rebuild.Run(sp, log, (i, n, name) => progress?.Invoke(1, 2, $"Rebuilding the layers of {name} ({i + 1} of {n})"));
        foreach (var m in sp.Materials)
        {
            var ts = new TextureSet(m.Name);
            var anyMap = m.CachedOrder.Count > 0 ? m.Cached[m.CachedOrder[0]] : null;
            ts.Size = anyMap != null ? (anyMap.Width, anyMap.Height) : m.Resolution;
            ts.Tiles = [1001];
            var result = new LayerNode("Painter result (exact)", false, ts.Root) { Exact = true };
            foreach (var ch in m.CachedOrder)
            {
                var rgba = m.Cached[ch];
                // Non-built-in channels keep Painter's kind: Specular is a colour, not a gray value.
                ts.Kinds[ch] = TextureSet.BuiltinKinds.GetValueOrDefault(ch) ?? Channels.KindOf(ch);
                ts.Depth[ch] = ts.Kinds[ch] == "signed" ? 16 : 8;
                result.Sources[ch] = new() { [1001] = new ArraySource(rgba.Load) };
                if ((rgba.Width, rgba.Height) != ts.Size.Value)
                    result.Scales[(ch, 1001)] = (ts.Size.Value.W / (double)rgba.Width, ts.Size.Value.H / (double)rgba.Height);
                result.Blend[ch] = "normal";
                result.Opacity[ch] = 1.0;
            }
            if (m.Cached.Count == 0) result.Note = "no cached textures in this .spp";
            rebuilt.TryGetValue(m.Name, out var rb);
            if (rb != null && rb.Solution != null)
            {
                RebuiltNodes(ts, rb, rb.Root, ts.Root, m);
                ts.Rebuild = rb;
                result.Visible = result.UserVisible = false;
                result.Note = "Painter's exact final result, to compare with the rebuilt layers";
                proj.Warnings.AddRange(rb.Notes.Select(n => $"{m.Name}: {n}"));
            }
            else
            {
                if (rb != null) proj.Warnings.AddRange(rb.Notes.Select(n => $"{m.Name}: {n}"));
                var refNode = new LayerNode("Painter layers (reference only)", true, ts.Root)
                {
                    UserVisible = false, Visible = false, Reference = true,
                    Note = "Painter's own layer stack, for reference: not converted to pixels",
                };
                ts.Root.Children.Add(refNode);
                void Add(IEnumerable<SppLayerInfo> infos, LayerNode parent)
                {
                    foreach (var info in infos)   // Painter stores layers bottom first, like we do
                    {
                        var n = new LayerNode(info.Name, info.IsGroup, parent)
                        {
                            Reference = true, Visible = info.Enabled, UserVisible = info.Enabled,
                        };
                        var summary = info.Summary();
                        n.Note = summary.Length > 0 ? summary : info.IsGroup ? "folder" : "";
                        parent.Children.Add(n);
                        if (info.IsGroup) Add(info.Children, n);
                    }
                }
                Add(m.Layers, refNode);
            }
            ts.Root.Children.Add(result);   // on top
            if (ts.Kinds.Count == 0) ts.Kinds["albedo"] = "color";
            proj.Sets[m.Name] = ts;
        }
        progress?.Invoke(2, 2, "done");
        return proj;
    }

    static void RebuiltNodes(TextureSet ts, Rebuilt rb, RFolder rfolder, LayerNode parent, SppMaterial material)
    {
        foreach (var c in rfolder.Children)
        {
            if (c is RFolder f)
            {
                // Exported Normal: PawPaint folders pass their layers through, and a Painter
                // folder's mode is already on the layers inside it.
                var n = new LayerNode(f.Name, true, parent) { Rebuilt = true };
                n.Visible = n.UserVisible = f.Obj.GetBool("enabled", true);
                n.Blend = [];
                n.Opacity = new() { ["albedo"] = f.Opacity };
                if (f.Modes.Count > 0)
                    n.Note = "Painter blend " + string.Join("/", f.Modes.Values.Distinct().OrderBy(x => x, StringComparer.Ordinal)) + ", applied by the layers inside";
                parent.Children.Add(n);
                RebuiltNodes(ts, rb, f, n, material);
                continue;
            }
            var leaf = (RLeaf)c;
            var node = new LayerNode(leaf.Name, false, parent) { Rebuilt = true };
            node.Visible = node.UserVisible = leaf.Obj.GetBool("enabled", true);
            var info = leaf.Synthetic ? "" : new SppLayerInfo(leaf.Obj, material.ChannelFlags).Summary();
            var parts = new List<string> { info };
            parts.AddRange(leaf.Notes);
            node.Note = info.Length > 0 || leaf.Notes.Count > 0 ? string.Join("; ", parts) : "";
            if (leaf.Values.Count == 0)
            {
                node.Reference = true;
                node.Note = (node.Note.Length > 0 ? node.Note + "; " : "") + "not rebuilt";
                parent.Children.Add(node);
                continue;
            }
            foreach (var (cid, v) in leaf.Values)
            {
                float[] rgba = v.Length >= 3 ? [(float)v[0], (float)v[1], (float)v[2], 1f] : [(float)v[0], (float)v[0], (float)v[0], 1f];
                node.Sources[cid] = new() { [1001] = new UniformSource(rgba) };
                node.Blend[cid] = leaf.Modes[cid];
                node.Opacity[cid] = leaf.OwnOps[cid];
                if (!ts.Kinds.ContainsKey(cid))
                {
                    ts.Kinds[cid] = TextureSet.BuiltinKinds.GetValueOrDefault(cid) ?? Channels.KindOf(cid);
                    ts.Depth[cid] = ts.Kinds[cid] == "signed" ? 16 : 8;
                }
            }
            if (leaf.Masked)
            {
                var size = rb.Size ?? (1, 1);
                node.MaskFn = stride => rb.Mask(leaf, stride) ?? new float[((size.W + stride - 1) / stride) * ((size.H + stride - 1) / stride)];
                node.MaskFnSize = size;
                node.MaskBits = 16;
            }
            parent.Children.Add(node);
        }
    }
}
