using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PawBridge.Spp;

namespace PawBridge;

public class ExportCancelledException() : Exception("export canceled");

public sealed record ExportReport(string TextureSet, string Name, string Bundle, int Layers, List<string> Notes);

/// <summary>Writes texture sets as PawPaint layer bundles. Output layout (the same one the
/// Painter bridge plugin writes, so PawPaint's substance_import.lua reads it):
///     out/substance_export.json
///     out/&lt;TextureSet&gt;/manifest.json
///     out/&lt;TextureSet&gt;/maps/*.png
/// </summary>
public static class Bundle
{
    public const int MaxSize = 4096;
    public const int MaxNameBytes = 256;  // PawPaint refuses the whole import over a longer layer name
    public const string IndexFile = "substance_export.json";
    public static readonly Dictionary<string, string> BlendToPawPaint = new()
    {
        ["normal"] = "Normal", ["pass_through"] = "Normal", ["multiply"] = "Multiply", ["screen"] = "Screen",
        ["overlay"] = "Overlay", ["soft_light"] = "Soft Light", ["hard_light"] = "Hard Light", ["linear_dodge"] = "Add",
    };
    const int Solid = 8;                        // side of the map written for a uniform fill; PawPaint stretches it
    const double FlatNudge = 3 / 65535.0;       // PawPaint's Replace ignores exact mid gray as "not painted"

    static bool Pass(string m) => m is "normal" or "pass_through";

    public static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>The blend of the nearest enclosing folder with a mode of its own (not Normal or
    /// pass-through) for a channel, or null. PawPaint folders pass their layers through; one
    /// with a mode would blend its content over the whole texture (a Multiply folder turns
    /// everything outside its layers black). So folders are exported Normal and their mode
    /// goes onto the layers inside.</summary>
    public static string? FolderMode(LayerNode node, string channel)
    {
        for (var p = node.Parent; p != null && p.Name != null; p = p.Parent)
        {
            var m = p.BlendFor(channel);
            if (!Pass(m)) return m;
        }
        return null;
    }

    /// <summary>s cut to at most limit UTF-8 bytes, without splitting a character.</summary>
    public static string ClipUtf8(string s, int limit = MaxNameBytes)
    {
        var b = Encoding.UTF8.GetBytes(s);
        if (b.Length <= limit) return s;
        int cut = limit;
        while (cut > 0 && (b[cut] & 0xC0) == 0x80) cut--;
        return Encoding.UTF8.GetString(b, 0, cut);
    }

    public static string Safe(string s)
    {
        s = Regex.Replace(s, "[^A-Za-z0-9._-]+", "_").Trim('.', '_');
        if (s.Length > 48) s = s[..48];
        return s.Length > 0 ? s : "layer";
    }

    static ImageF? FullLayer(LayerNode node, string channel, int tile, (int W, int H) size, (int W, int H) outSize)
    {
        var crop = node.CropFor(channel, tile);
        if (crop == null) return null;
        return crop.Place(size.W, size.H, 0f).Resize(outSize.W, outSize.H);
    }

    /// <summary>Mask combined with every enclosing folder's mask, or null.</summary>
    static ImageF? FullMask(LayerNode node, (int W, int H) size, (int W, int H) outSize)
    {
        ImageF? m = null;
        for (var n = node; n != null && n.Name != null; n = n.Parent)
        {
            if (!n.HasMask || !n.MaskEnabled) continue;
            var (crop, bg) = n.MaskCrop();
            var cur = crop != null ? crop.Place(size.W, size.H, bg) : ImageF.Filled(size.W, size.H, [bg]);
            if (m == null) m = cur;
            else for (int i = 0; i < m.Data.Length; i++) m.Data[i] *= cur.Data[i];
        }
        return m?.Resize(outSize.W, outSize.H);
    }

    static double Round4(double v) => Math.Round(v, 4, MidpointRounding.ToEven);

    /// <summary>Writes one bundle into outDir/bundleName. Returns the manifest.
    /// progress(i, n, layer name): return false to stop (throws ExportCancelledException).
    /// sppLayers: for an .spp with rebuilt layers, export them (else only Painter's exact
    /// result, as one visible layer).</summary>
    public static JsonObject ExportTextureSet(TextureSet ts, string outDir, string bundleName, bool skipHidden = false,
                                              string? normalConvention = null, Action<string>? log = null,
                                              Func<int, int, string, bool>? progress = null, string? material = null,
                                              string source = "psd", bool sppLayers = true)
    {
        log ??= Console.WriteLine;
        var bdir = System.IO.Path.Combine(outDir, bundleName);
        var mdir = System.IO.Path.Combine(bdir, "maps");
        Directory.CreateDirectory(mdir);
        foreach (var f in Directory.EnumerateFiles(mdir, "*.png")) File.Delete(f);
        var (W, H) = ts.SizeOrDefault;
        double scale = Math.Min(1.0, MaxSize / (double)Math.Max(W, H));
        var outSize = (Math.Max(1, (int)Math.Round(W * scale, MidpointRounding.ToEven)), Math.Max(1, (int)Math.Round(H * scale, MidpointRounding.ToEven)));
        var notes = new List<string>();
        if (scale < 1.0)
            notes.Add($"textures are {W}x{H}, scaled to {outSize.Item1}x{outSize.Item2} (PawPaint's limit is {MaxSize})");
        var convention = normalConvention ?? ts.Conventions.GetValueOrDefault("normal", "opengl");

        var spec = new List<JsonObject>();
        var indexOf = new Dictionary<int, int>();
        // Reference-only nodes (an .spp's layer recipes) carry no pixels; they're listed in the app only.
        var nodes = ts.Nodes().Where(n => !n.Reference).ToList();
        bool rebuilt = nodes.Any(n => n.Rebuilt);
        bool flat = rebuilt && !sppLayers;
        if (flat) nodes = nodes.Where(n => !n.Rebuilt).ToList();
        int leafCount = nodes.Count(n => !n.IsGroup);
        int done = 0;
        foreach (var n in nodes)
        {
            bool hasParent = n.Parent != null && n.Parent.Name != null;
            int? parent = hasParent && indexOf.TryGetValue(n.Parent!.Uid, out var pi) ? pi : null;
            if (hasParent && parent == null) continue;   // parent folder was skipped
            bool visible = flat && n.Exact || n.UserVisible;
            if (skipHidden && !visible) continue;
            var prim = n.PrimaryChannel();
            var pblend = n.Blend.GetValueOrDefault(prim, "normal");
            if (n.IsGroup)
            {
                if (!Pass(pblend))
                    notes.Add($"{n.Path()}: folder blend '{pblend}' is applied by the layers inside it (PawPaint folders pass their layers through)");
                pblend = "normal";
            }
            else if (Pass(pblend))
                pblend = FolderMode(n, prim) ?? pblend;
            if (!BlendToPawPaint.TryGetValue(pblend, out var mode))
            {
                notes.Add($"{n.Path()}: blend '{pblend}' has no PawPaint match, used Normal");
                mode = "Normal";
            }
            double layerOpacity = Round4(n.Opacity.GetValueOrDefault(prim, 1.0));
            var entry = new JsonObject
            {
                ["type"] = n.IsGroup ? "Folder" : "Paint",
                ["name"] = ClipUtf8(n.Name ?? ""),
                ["visible"] = visible,
                ["opacity"] = layerOpacity,
                ["blendMode"] = mode,
            };
            if (parent != null) entry["parent"] = parent.Value;
            if (n.Exact)   // optional: the importer may leave it out when PawPaint is short of video memory
                entry["substance"] = new JsonObject { ["role"] = "painterResult" };

            if (!n.IsGroup)
            {
                done++;
                if (progress != null && !progress(done, leafCount, n.Name ?? "")) throw new ExportCancelledException();
                var tag = $"{spec.Count + 1:000}_{Safe(n.Name ?? "")}";
                var channels = new JsonObject();
                var overrides = new JsonObject();
                JsonObject? tilesObj = null;
                bool solidOnly = true;   // every map a uniform value: a Fill layer, which costs no paint textures
                foreach (var ch in ts.Channels)
                {
                    var kind = ts.Kinds[ch];
                    // PawPaint keeps 16-bit detail only for signed channels (and masks); it
                    // reduces everything else to 8 bits, so a 16-bit file would be wasted.
                    bool sixteen = kind == "signed" && ts.Depth.GetValueOrDefault(ch, 8) > 8;
                    var cb = n.BlendFor(ch);
                    if (Pass(cb) && kind != "vector") cb = FolderMode(n, ch) ?? cb;
                    bool wrote = false;
                    foreach (var tile in ts.Tiles)
                    {
                        var crop = n.CropFor(ch, tile);
                        bool solid = crop != null && crop.Uniform;
                        ImageF? img;
                        if (solid)
                        {
                            // A fill: a small solid map, which PawPaint stretches over the texture.
                            var val = ((UniformCrop)crop!).Value.Select(x => (double)x).ToArray();
                            if (kind == "signed" && cb != "linear_dodge" && Math.Abs(val[0] - 0.5) < 0.5 / 65535)
                                for (int k = 0; k < 3; k++) val[k] = 0.5 + FlatNudge;  // flat height must still count as painted
                            img = ImageF.Filled(Solid, Solid, val.Select(x => (float)x).ToArray());
                        }
                        else img = FullLayer(n, ch, tile, (W, H), outSize);
                        if (img == null || MaxAlpha(img) <= 0) continue;
                        solidOnly = solidOnly && solid;
                        var rel = $"maps/{tag}_{ch}{(tile == 1001 ? "" : "." + tile)}.png";
                        var full = System.IO.Path.Combine(bdir, rel);
                        if (sixteen) Png.Write16(full, img);
                        else Png.Write8(full, img);
                        wrote = true;
                        if (tile == 1001) channels[ch] = rel;
                        else
                        {
                            tilesObj ??= new JsonObject();
                            if (tilesObj[tile.ToString()] is not JsonObject t) tilesObj[tile.ToString()] = t = new JsonObject();
                            t[ch] = rel;
                        }
                    }
                    if (!wrote) continue;
                    double cop = n.Opacity.GetValueOrDefault(ch, 1.0);
                    var ov = new JsonObject();
                    if (kind == "signed") ov["blendMode"] = cb == "linear_dodge" ? "Add" : "Replace";
                    else if (kind == "vector") { }   // normal channels only take Normal
                    else if (BlendToPawPaint.GetValueOrDefault(cb, "Normal") != mode) ov["blendMode"] = BlendToPawPaint.GetValueOrDefault(cb, "Normal");
                    if (Math.Abs(cop - layerOpacity) > 1e-4) ov["opacity"] = Round4(cop);
                    if (ov.Count > 0) overrides[ch] = ov;
                }
                entry["channels"] = channels;
                entry["channelOverrides"] = overrides;
                if (tilesObj != null) entry["tiles"] = tilesObj;
                if (channels.Count == 0 && tilesObj == null)
                {
                    notes.Add($"{n.Path()}: no pixels in any channel, skipped");
                    continue;
                }
                if (solidOnly && tilesObj == null)
                    // A Fill layer projects its 8x8 maps over the texture (UV, tiled once): the same
                    // values, and no full-size paint texture per channel (32-80 MB each at 4K).
                    entry["type"] = "Fill";
                if (channels.ContainsKey("normal") || (tilesObj != null && tilesObj.Any(t => t.Value is JsonObject o && o.ContainsKey("normal"))))
                    entry["normalConvention"] = convention;
                var m = FullMask(n, (W, H), outSize);
                if (m != null)
                {
                    var rel = $"maps/{tag}_mask.png";
                    if (m.Data.Length > 0 && m.Max() - m.Min() < 0.5 / 65535)
                        // All one value: PawPaint stretches a mask over the texture, and a small file
                        // saves the video memory a full-size mask image takes (~85 MB at 4K).
                        m = ImageF.Filled(Solid, Solid, [m.Data[0]]);
                    var full = System.IO.Path.Combine(bdir, rel);
                    if (n.MaskBits > 8) Png.Write16(full, m, System.IO.Compression.CompressionLevel.Fastest);
                    else Png.Write8(full, m);
                    entry["masks"] = new JsonArray(new JsonObject { ["path"] = rel, ["name"] = "Mask" });
                    if (ts.Tiles.Count > 1) notes.Add($"{n.Path()}: mask uses tile 1001 only");
                }
            }
            spec.Add(entry);
            indexOf[n.Uid] = spec.Count;
        }

        // Drop folders that ended up empty (repeat: removing one can empty its parent).
        var alive = Enumerable.Range(1, spec.Count).ToHashSet();
        while (true)
        {
            var used = alive.Select(i => spec[i - 1]["parent"]?.GetValue<int>()).Where(v => v != null).Select(v => v!.Value).ToHashSet();
            var dead = alive.Where(i => (string?)spec[i - 1]["type"] == "Folder" && !used.Contains(i)).ToList();
            if (dead.Count == 0) break;
            alive.ExceptWith(dead);
        }
        var keep = alive.OrderBy(i => i).ToList();
        var remap = keep.Select((old, k) => (old, k + 1)).ToDictionary(x => x.old, x => x.Item2);
        var final = new JsonArray();
        foreach (var old in keep)
        {
            var e = (JsonObject)spec[old - 1].DeepClone();
            if (e["parent"] is JsonNode pn)
            {
                int pv = pn.GetValue<int>();
                if (remap.TryGetValue(pv, out var np)) e["parent"] = np;
                else e.Remove("parent");
            }
            final.Add(e);
        }

        var rb = ts.Rebuild;
        if (rebuilt && !flat && rb?.Stats != null)
        {
            notes.Insert(0, $"layers rebuilt from Painter's layer stack; together they match Painter's result to within 1/255 on {Py.F(100 * rb.Stats.Within1, 1)}% of texels and within 4/255 on {Py.F(100 * rb.Stats.Within4, 1)}%");
            notes.AddRange(rb.Notes);
        }
        var custom = ts.Channels.Where(c => !TextureSet.BuiltinKinds.ContainsKey(c))
            .Select(c => (JsonNode)new JsonObject { ["id"] = c, ["name"] = TitleWords(c.Replace('_', ' ')), ["kind"] = ts.Kinds[c] }).ToArray();
        var manifest = new JsonObject
        {
            ["format"] = "pawpaint-layer-bundle",
            ["version"] = 1,
            ["layers"] = final,
            ["substance"] = new JsonObject
            {
                ["textureSet"] = material ?? bundleName,
                ["source"] = source,
                ["notes"] = new JsonArray(notes.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()),
                ["udimTiles"] = new JsonArray(ts.Tiles.Select(t => (JsonNode)JsonValue.Create(t)!).ToArray()),
            },
        };
        if (custom.Length > 0) manifest["channels"] = new JsonArray(custom);
        File.WriteAllText(System.IO.Path.Combine(bdir, "manifest.json"), manifest.ToJsonString(Json));
        foreach (var note in notes) log("  note: " + note);
        log($"  {bundleName}: {final.Count} layer(s) -> {bdir}");
        return manifest;
    }

    static float MaxAlpha(ImageF img)
    {
        float m = float.NegativeInfinity;
        for (int i = 3; i < img.Data.Length; i += 4) if (img.Data[i] > m) m = img.Data[i];
        return m;
    }

    /// <summary>Python's str.title(): each word capitalized.</summary>
    public static string TitleWords(string s)
    {
        var chars = s.ToCharArray();
        bool prevLetter = false;
        for (int i = 0; i < chars.Length; i++)
        {
            bool letter = char.IsLetter(chars[i]);
            chars[i] = letter ? (prevLetter ? char.ToLowerInvariant(chars[i]) : char.ToUpperInvariant(chars[i])) : chars[i];
            prevLetter = letter;
        }
        return new string(chars);
    }

    /// <summary>{texture set: PawPaint material} -> {texture set: bundle folder}, every folder
    /// distinct. 'Robot Body' and 'Robot_Body' would otherwise both become Robot_Body/.</summary>
    public static Dictionary<string, string> BundleDirs(Dictionary<string, string> targets)
    {
        var outMap = new Dictionary<string, string>();
        var used = new HashSet<string>();
        foreach (var tsName in targets.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            var bas = Safe(targets[tsName]);
            var name = bas;
            int k = 2;
            while (used.Contains(name.ToLowerInvariant()))   // case-insensitively, in case it's copied to Windows
            {
                name = $"{(bas.Length > 44 ? bas[..44] : bas)}_{k}";
                k++;
            }
            used.Add(name.ToLowerInvariant());
            outMap[tsName] = name;
        }
        return outMap;
    }

    public sealed class Options
    {
        public Dictionary<string, string>? Names;
        public bool SkipHidden;
        public string? NormalConvention;
        public Action<string>? Log;
        public Func<int, int, string, bool>? Progress;
        public ICollection<string>? Only;
        public bool WriteModel = true;
        public List<ExportReport>? Report;
        public Action<int, int, string>? OnSet;
        public bool SppLayers = true;
    }

    /// <summary>Writes a bundle per texture set plus the substance_export.json index.</summary>
    public static JsonObject ExportProject(Project project, string outDir, Options? o = null)
    {
        o ??= new Options();
        var log = o.Log ?? Console.WriteLine;
        Directory.CreateDirectory(outDir);
        var names = o.Names ?? [];
        var sp = project.Spp;
        bool withModel = o.WriteModel && sp != null && sp.Meshes.Count > 0;
        var sets = project.SetNames.Where(s => o.Only == null || o.Only.Contains(s)).ToList();
        var targets = new Dictionary<string, string>();
        foreach (var s in sets)
        {
            var target = (names.GetValueOrDefault(s) is { } nm && nm.Trim().Length > 0 ? nm : s).Trim();
            if (target.Length == 0) target = s;
            // The model's usemtl lines carry the same name, so PawPaint's material and the bundle always match.
            targets[s] = withModel ? ObjWriter.ObjName(target) : target;
        }
        var folders = BundleDirs(targets);
        var indexPath = System.IO.Path.Combine(outDir, IndexFile);
        if (File.Exists(indexPath)) File.Delete(indexPath);   // an older index would point at bundles rewritten below
        var sourceName = sp != null ? System.IO.Path.GetFileNameWithoutExtension(sp.Path)
                                    : System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(project.Folder ?? "psd"));
        var index = new JsonObject
        {
            ["format"] = "pawpaint-substance-export",
            ["version"] = 1,
            ["source"] = sourceName,
            ["exporter"] = OperatingSystem.IsWindows() ? "pawbridge-windows" : "pawbridge-linux",
            ["textureSets"] = new JsonArray(),
        };
        for (int i = 0; i < sets.Count; i++)
        {
            var tsName = sets[i];
            var (target, folder) = (targets[tsName], folders[tsName]);
            o.OnSet?.Invoke(i + 1, sets.Count, tsName);
            log($"Exporting {tsName} as '{target}'...");
            var man = ExportTextureSet(project.Sets[tsName], outDir, folder, o.SkipHidden, o.NormalConvention, log, o.Progress,
                                       material: target, source: sp != null ? "spp" : "psd", sppLayers: o.SppLayers);
            Memory.Release();
            int layers = man["layers"]!.AsArray().Count;
            o.Report?.Add(new ExportReport(tsName, target, folder, layers,
                [.. man["substance"]!["notes"]!.AsArray().Select(x => (string)x!)]));
            if (layers == 0)
            {
                log($"  {tsName}: nothing to export, left out of the index");
                continue;
            }
            index["textureSets"]!.AsArray().Add(new JsonObject
            {
                ["name"] = target, ["textureSet"] = tsName, ["bundle"] = folder, ["layers"] = layers,
            });
        }
        if (withModel)
        {
            var obj = System.IO.Path.Combine(outDir, "model.obj");
            ObjWriter.Write(sp!.Meshes, obj, materialOf: mesh =>
            {
                var name = sp.MaterialNameOfMesh(mesh);
                return targets.GetValueOrDefault(name) ?? ObjWriter.ObjName(name);
            });
            index["model"] = "model.obj";
            log($"  mesh -> {obj} (open this model in PawPaint)");
        }
        File.WriteAllText(indexPath, index.ToJsonString(Json));
        log("Done. In PawPaint: Plugins > Substance Import..., folder " + outDir);
        return index;
    }
}
