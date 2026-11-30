namespace PawBridge.Spp;

/// <summary>A Painter layer as PawPaint will get it.</summary>
public sealed class RLeaf(string name, Obj obj, RFolder? folder)
{
    public readonly string Name = name;
    public readonly Obj Obj = obj;
    public readonly RFolder? Folder = folder;
    public bool Enabled = true;        // own flag and every folder's
    public bool Masked;                // has a mask (own or a folder's), so its coverage varies
    public readonly Dictionary<string, double[]> Values = [];   // channel -> stored PawPaint value
    public readonly Dictionary<string, string> Modes = [];      // channel -> "normal" | "multiply" | "screen"
    public readonly Dictionary<string, double> Ops = [];        // channel -> opacity in the stack (own x folders')
    public readonly Dictionary<string, double> OwnOps = [];     // channel -> its own opacity, exported
    public readonly List<string> Notes = [];
    public bool Synthetic;
}

public sealed class RFolder(string? name, Obj obj, RFolder? parent)
{
    public readonly string? Name = name;
    public readonly Obj Obj = obj;
    public readonly RFolder? Parent = parent;
    public bool Enabled = true;
    public Dictionary<string, string> Modes = [];   // channel -> Painter folder blend; its layers get it
    public double Opacity = 1.0;
    public readonly List<object> Children = [];     // RLeaf / RFolder, bottom first
}

/// <summary>Per-texel layer coverage, kept compactly: a clean state per texel, and for a soft
/// texel a nearby clean state plus one or two layers partly on top.</summary>
public sealed class Solution
{
    public readonly int H, W, N;            // N: leaves
    public readonly bool[] On;              // states x N
    public readonly int[] Label;            // H*W: clean state, -1 where soft
    public readonly int[] SoftIdx, SoftS, SoftI, SoftJ;
    public readonly float[] SoftT, SoftTj;

    public Solution(int h, int w, int n, bool[] on, int[] label, int[] softIdx, int[] softS, int[] softI, float[] softT,
                    int[]? softJ = null, float[]? softTj = null)
    {
        H = h; W = w; N = n; On = on; Label = label;
        SoftIdx = softIdx; SoftS = softS; SoftI = softI; SoftT = softT;
        SoftJ = softJ ?? Enumerable.Repeat(-1, softIdx.Length).ToArray();
        SoftTj = softTj ?? new float[softIdx.Length];
    }

    float SoftValue(int i, int k)
    {
        float v = On[SoftS[k] * N + i] ? 1f : 0f;
        if (SoftI[k] == i) v = SoftT[k];      // a partial layer's amount replaces its on/off in the state
        if (SoftJ[k] == i) v = SoftTj[k];
        return v;
    }

    /// <summary>Layer i's mask, full size or every stride-th texel (for previews).</summary>
    public float[] Mask(int i, int stride = 1)
    {
        if (stride > 1)
        {
            int w = (W + stride - 1) / stride, h = (H + stride - 1) / stride;
            var m = new float[w * h];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int lab = Label[(y * stride) * W + x * stride];
                    m[y * w + x] = lab >= 0 && On[lab * N + i] ? 1f : 0f;
                }
            for (int k = 0; k < SoftIdx.Length; k++)
            {
                int y = SoftIdx[k] / W, x = SoftIdx[k] % W;
                if (y % stride == 0 && x % stride == 0)
                    m[(y / stride) * w + x / stride] = SoftValue(i, k);
            }
            return m;
        }
        var full = new float[H * W];
        Parallel.For(0, H, y =>
        {
            for (int x = 0, t = y * W; x < W; x++, t++)
            {
                int lab = Label[t];
                full[t] = lab >= 0 && On[lab * N + i] ? 1f : 0f;
            }
        });
        for (int k = 0; k < SoftIdx.Length; k++) full[SoftIdx[k]] = SoftValue(i, k);
        return full;
    }
}

/// <summary>One texture set's Painter stack rebuilt: the tree, and a mask per layer.</summary>
public sealed class Rebuilt(RFolder root, List<RLeaf> leaves, List<string> notes)
{
    public readonly RFolder Root = root;
    public readonly List<RLeaf> Leaves = leaves;
    public readonly List<string> Notes = notes;
    public List<RLeaf> Active = [];             // enabled layers with fill values: the ones solved for
    public Solution? Solution;
    public Rebuild.Stats? Stats;
    public readonly Dictionary<RLeaf, bool[]> Fixed = [];   // Painter's polygon fills (switched-off layers)
    public (int W, int H)? Size;                 // of the masks

    /// <summary>A layer's mask (every stride-th texel), or null when it covers everything.</summary>
    public float[]? Mask(RLeaf leaf, int stride = 1)
    {
        var (W, H) = Size ?? (0, 0);
        int w = (W + stride - 1) / Math.Max(1, stride), h = (H + stride - 1) / Math.Max(1, stride);
        if (Fixed.TryGetValue(leaf, out var f))
        {
            var m = new float[w * h];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++) m[y * w + x] = f[(y * stride) * W + x * stride] ? 1f : 0f;
            return m;
        }
        int ai = Active.IndexOf(leaf);
        if (!leaf.Masked || Solution == null || ai < 0)
            return leaf.Masked ? new float[w * h] : null;
        return Solution.Mask(ai, stride);
    }
}

/// <summary>Rebuilds a texture set's Painter layer stack as PawPaint layers.
///
/// Painter keeps layers as recipes: a layer's content is a fill (a value per channel, in
/// the projects this was built on) and its mask is a stack of brush strokes, polygon fills
/// and procedural filters. The fill values are exact; the masks can't be replayed without
/// Painter. But Painter's cached final result is exact too, so the masks can be solved for:
/// at each texel, which layers (and how much of each) produce that final value.
///
/// The solve uses PawPaint's own compositing: every channel is mixed as stored,
/// mix(base, blend(base, value), opacity * mask), so Base Color mixes as sRGB values.
/// PawPaint's Normal folders pass their layers straight through, so the stack solves as one
/// flat list. A Painter folder's mode goes onto its layers (a PawPaint folder with a mode
/// would blend its content over the whole texture).
///
///   1. Every distinct final value is matched to the "clean" states that produce it
///      exactly: sets of fully-on layers.
///   2. Several states can tie (layers of the same colour); Painter's polygon-fill
///      selections, replayed on the mesh (Geometry), break the tie.
///   3. The rest are soft edges: each is the blend of a clean state found nearby and one or
///      two layers partly on top, which gives the masks there.
/// </summary>
public static class Rebuild
{
    // Painter blendingMode ids, worked out from a real project's cached result:
    // 4 matched Multiply exactly, 8 matched Screen (out of 9 modes tried).
    public static readonly Dictionary<long, string> PainterModes = new() { [4] = "multiply", [8] = "screen" };
    public const long PassThrough = 25;     // every mask action group uses it
    const int StateLayers = 3;              // clean states have at least this many masked layers on ...
    const int StateBudget = 40000;          // ... and more while the number of states stays under this
    const float LooseSteps = 6.0f;          // how far a common value may be from its clean state (8-bit steps)
    const double Margin = 1.5;              // soft fits this close to the best count as equally good (steps)

    // What PawPaint shows in a channel no layer paints, measured from its exports: metallic,
    // emission and custom channels start at 0, height flat. Albedo and roughness weren't
    // measured, so a base is always written for them when no layer covers them.
    static readonly Dictionary<string, double[]> PawPaintStart = new()
    {
        ["metallic"] = [0.0], ["emission"] = [0.0, 0.0, 0.0], ["height"] = [0.5],
    };
    public const string BaseName = "Painter base values";

    public sealed class Stats
    {
        public long Texels;
        public double Clean, WithinOneStep, Within1, Within4;
        public int States;
        public Dictionary<string, float[]> Defaults = [];
    }

    static double Blend(string mode, double b, double v) => mode switch
    {
        "multiply" => b * v,
        "screen" => 1 - (1 - b) * (1 - v),
        _ => v,
    };

    static float BlendF(string mode, float b, float v) => mode switch
    {
        "multiply" => b * v,
        "screen" => 1 - (1 - b) * (1 - v),
        _ => v,
    };

    static List<(string Ch, long? Mode, double Op)> Blending(Obj obj)
    {
        var outList = new List<(string, long?, double)>();
        foreach (var b in obj.GetList("perChannelBlending"))
            if (b is Obj bo)
                foreach (var f in Channels.Flags)
                    if ((bo.GetMask("channelTypes") & f.Flag) != 0)
                    {
                        var entry = (f.Id, bo.GetLong("blendingMode"), bo.GetDouble("opacity", 1.0));
                        int at = outList.FindIndex(x => x.Item1 == f.Id);
                        if (at >= 0) outList[at] = entry; else outList.Add(entry);
                    }
        return outList;
    }

    static bool HasMask(Obj obj) =>
        obj.GetBool("maskEnabled", true) && obj["maskActions"] is Obj ma && ma.GetList("items").Count > 0;

    /// <summary>A Painter fill value (linear) -> PawPaint's stored units for that channel.</summary>
    public static double[] StoredValue(string cid, double[] v)
    {
        var kind = Channels.KindOf(cid);
        if (kind == "color")
        {
            var o = new double[3];
            for (int k = 0; k < 3; k++)
            {
                double x = k < v.Length ? v[k] : 0;
                o[k] = ColorSpace.SrgbInPawPaint(cid) ? ColorSpace.LinToSrgb(x) : Math.Clamp(x, 0, 1);
            }
            return o;
        }
        if (kind == "signed") return [Math.Clamp(0.5 + 0.5 * v[0], 0, 1)];
        if (kind == "vector") return [.. v.Take(3).Select(x => Math.Clamp(x, 0, 1))];
        return [Math.Clamp(v[0], 0, 1)];
    }

    static string Title(string s)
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

    /// <summary>(root, bottom-first leaves, notes) for a texture set.</summary>
    public static (RFolder Root, List<RLeaf> Leaves, List<string> Notes) BuildStack(SppMaterial material)
    {
        var stack = material.Obj.GetList("stacks")[0] as Obj ?? throw new SppException("texture set has no layer stack");
        var chans = new HashSet<string>();
        foreach (var c in stack.GetList("channels").OfType<Obj>())
            if (Channels.ByFlag(c.GetMask("type")) is { } ch) chans.Add(ch.Id);
        var root = new RFolder(null, material.Obj, null);
        var leaves = new List<RLeaf>();
        var notes = new List<string>();

        void Walk(List<object?> items, RFolder folder, bool enabled, bool masked)
        {
            foreach (var it in items)
            {
                if (it is not Obj o) continue;
                var name = o.GetString("label") is { Length: > 0 } l ? l : "(unnamed)";
                bool en = enabled && o.GetBool("enabled", true);
                bool mk = masked || HasMask(o);
                var bl = Blending(o);
                if (o.Cls == "DataLayerGroup")
                {
                    var f = new RFolder(name, o, folder) { Enabled = o.GetBool("enabled", true) };
                    f.Opacity = bl.Count > 0 ? bl.Min(b => b.Op) : 1.0;
                    // Painter folders pass through unless given a mode. PawPaint can't keep a
                    // folder's mode (it would blend the folder over the whole texture), so the
                    // mode goes onto the layers inside, which then blend straight through.
                    foreach (var (ch, m, _) in bl)
                        if (m is long mm && mm != PassThrough)
                        {
                            var mode = PainterModes.GetValueOrDefault(mm, "normal");
                            if (mode != "normal") f.Modes[ch] = mode;
                        }
                    if (f.Modes.Count > 0)
                        notes.Add($"folder '{name}': its {Title(string.Join("/", f.Modes.Values.Distinct().OrderBy(x => x, StringComparer.Ordinal)))} blend is applied by the layers inside it, since PawPaint folders pass their layers straight through");
                    folder.Children.Add(f);
                    Walk(o["subStack"] is Obj sub ? sub.GetList("items") : [], f, en, mk);
                    continue;
                }
                var leaf = new RLeaf(name, o, folder) { Enabled = en, Masked = mk };
                var raw = new Dictionary<string, double[]>();
                foreach (var a in (o["actions"] as Obj)?.GetList("items") ?? [])
                {
                    if (a is not Obj ao) continue;
                    if (ao.Cls != "DataActionFill")
                    {
                        leaf.Notes.Add($"content '{ao.Cls.Replace("DataAction", "")}' isn't a fill; not rebuilt");
                        continue;
                    }
                    foreach (var s in ao.GetList("sources"))
                    {
                        if (s is not Obj so) continue;
                        if (so.Cls != "DataSourceUniform")
                        {
                            leaf.Notes.Add("a fill from a procedural or image; not rebuilt");
                            continue;
                        }
                        foreach (var fl in Channels.Flags)
                            if ((so.GetMask("channelTypes") & fl.Flag) != 0 && chans.Contains(fl.Id) && so.GetDoubles("color") is { } col)
                                raw[fl.Id] = col;
                    }
                }
                foreach (var (cid, rawValue) in raw)
                {
                    var b = bl.FirstOrDefault(x => x.Ch == cid);
                    long? modeId = b.Ch != null ? b.Mode : null;
                    double op = b.Ch != null ? b.Op : 1.0;
                    var mode = modeId is long mid ? PainterModes.GetValueOrDefault(mid, "normal") : "normal";
                    if (modeId is long unknown && !PainterModes.ContainsKey(unknown))
                        leaf.Notes.Add($"{cid} blend mode {unknown} is unknown, used Normal");
                    var kind = Channels.KindOf(cid);
                    if ((kind is "signed" or "vector") && mode != "normal")
                    {
                        leaf.Notes.Add($"{cid} {mode} blending isn't kept");
                        mode = "normal";
                    }
                    var lin = (double[])rawValue.Clone();
                    if (mode != "normal" && op < 1)
                    {
                        // PawPaint has no "multiply at 32%": the same result is a lighter colour at 100%
                        for (int k = 0; k < lin.Length; k++) lin[k] = mode == "multiply" ? 1 - op + op * lin[k] : op * lin[k];
                        op = 1.0;
                    }
                    if (mode == "normal" && kind is not ("signed" or "vector"))
                        mode = FolderMode(folder, cid) ?? "normal";
                    leaf.Values[cid] = StoredValue(cid, lin);
                    leaf.OwnOps[cid] = op;
                    leaf.Ops[cid] = op * FolderOpacity(folder);
                    leaf.Modes[cid] = mode;
                }
                folder.Children.Add(leaf);
                leaves.Add(leaf);
            }
        }
        Walk((stack["stack"] as Obj)?.GetList("items") ?? [], root, true, false);
        foreach (var leaf in leaves)
            foreach (var n in leaf.Notes) notes.Add($"{leaf.Name}: {n}");
        return (root, leaves, notes);
    }

    /// <summary>The mode of the nearest enclosing Painter folder that has one for ch, or null.</summary>
    static string? FolderMode(RFolder? folder, string ch)
    {
        for (; folder != null; folder = folder.Parent)
            if (folder.Modes.TryGetValue(ch, out var m) && m.Length > 0) return m;
        return null;
    }

    static double FolderOpacity(RFolder? folder)
    {
        double op = 1.0;
        for (; folder != null; folder = folder.Parent) op *= folder.Opacity;
        return op;
    }

    // ---------------------------------------------------------------- targets

    /// <summary>{channel: image in PawPaint stored units} from the cache, plus the quantization
    /// step per channel (how close counts as equal).</summary>
    public static (SortedDictionary<string, ImageF> Targets, Dictionary<string, double> Step) Targets(SppMaterial material, Dictionary<string, byte[]> blobs)
    {
        var outMap = new SortedDictionary<string, ImageF>(StringComparer.Ordinal);
        var step = new Dictionary<string, double>();
        foreach (var (cid, k) in material.CacheKeys)
        {
            var kind = Channels.KindOf(cid);
            if (!blobs.TryGetValue(k, out var blob) || kind == "vector") continue;   // normals don't tell layers apart
            CacheTexture tex;
            try { tex = TextureCache.Decode(blob); }
            catch (Exception e) when (e is SppException or InvalidDataException or KeyNotFoundException or InvalidCastException) { continue; }
            var a = tex.Image;
            bool isFloat = tex.Type is GlType.F16 or GlType.F32;
            ImageF v;
            if (kind == "color")
            {
                v = new ImageF(a.Width, a.Height, 3);
                bool srgbFmt = Channels.SrgbFormats.Contains(tex.Format);
                bool toSrgb = ColorSpace.SrgbInPawPaint(cid) && !srgbFmt, toLin = srgbFmt && !ColorSpace.SrgbInPawPaint(cid);
                Parallel.For(0, a.Height, y =>
                {
                    for (int x = 0; x < a.Width; x++)
                    {
                        long s = ((long)y * a.Width + x) * a.Channels, d = ((long)y * a.Width + x) * 3;
                        for (int c = 0; c < 3; c++)
                        {
                            float val = a.Data[s + (a.Channels >= 3 ? c : 0)];
                            if (toSrgb) val = (float)ColorSpace.LinToSrgb(val);
                            else if (toLin) val = (float)ColorSpace.SrgbToLin(val);
                            v.Data[d + c] = val;
                        }
                    }
                });
            }
            else
            {
                v = new ImageF(a.Width, a.Height, 1);
                for (int i = 0, n = a.PixelCount; i < n; i++)
                {
                    float val = a.Data[(long)i * a.Channels];
                    v.Data[i] = kind == "signed" ? (isFloat ? Math.Clamp(0.5f + 0.5f * val, 0f, 1f) : val) : Math.Clamp(val, 0f, 1f);
                }
            }
            step[cid] = 1.5 / 255;
            outMap[cid] = v;
        }
        return (outMap, step);
    }

    // ---------------------------------------------------------------- solve

    /// <summary>PawPaint's composite of leaves with masks -> {channel: image}.</summary>
    public static Dictionary<string, ImageF> Composite(IList<RLeaf> leaves, IList<float[]?> masks, int w, int h,
                                                       Dictionary<string, float[]> defaults, IEnumerable<string> channels)
    {
        var outMap = new Dictionary<string, ImageF>();
        foreach (var ch in channels)
        {
            var C = ImageF.Filled(w, h, defaults[ch]);
            int k = defaults[ch].Length;
            for (int li = 0; li < leaves.Count; li++)
            {
                var leaf = leaves[li];
                var m = masks[li];
                if (!leaf.Values.TryGetValue(ch, out var val) || m == null) continue;
                float op = (float)leaf.Ops[ch];
                var mode = leaf.Modes[ch];
                var vf = val.Select(x => (float)x).ToArray();
                Parallel.For(0, h, y =>
                {
                    for (int x = 0; x < w; x++)
                    {
                        int t = y * w + x;
                        float a = m[t] * op;
                        for (int c = 0; c < k; c++)
                        {
                            float b = C.Data[t * k + c];
                            C.Data[t * k + c] = b + (BlendF(mode, b, vf[Math.Min(c, vf.Length - 1)]) - b) * a;
                        }
                    }
                });
            }
            outMap[ch] = C;
        }
        return outMap;
    }

    /// <summary>The target texels as distinct values, and states' composites in the same units.</summary>
    sealed class Problem
    {
        public readonly List<RLeaf> Leaves;
        public readonly string[] Ch;
        public readonly int H, W, D;
        public readonly int[] Widths, Offsets;
        public readonly float[] Tol;      // per column
        public readonly float[] U;        // distinct values, nU x D
        public readonly int NU;
        public readonly int[] Inv;        // texel -> distinct value
        public readonly int[] Counts;
        public readonly Dictionary<string, float[]> Defaults = [];
        // per leaf, per channel: (offset, width, value, op, mode) for the channels it has
        readonly (int Off, int Wd, double[] Val, double Op, int Mode)[][] layerChans;

        public Problem(List<RLeaf> leaves, SortedDictionary<string, ImageF> tgt, Dictionary<string, double> step)
        {
            Leaves = leaves;
            Ch = [.. tgt.Keys];
            var first = tgt.Values.First();
            H = first.Height; W = first.Width;
            Widths = Ch.Select(c => tgt[c].Channels).ToArray();
            Offsets = new int[Ch.Length];
            for (int i = 1; i < Ch.Length; i++) Offsets[i] = Offsets[i - 1] + Widths[i - 1];
            D = Widths.Sum();
            Tol = new float[D];
            for (int i = 0; i < Ch.Length; i++)
                for (int k = 0; k < Widths[i]; k++) Tol[Offsets[i] + k] = (float)step[Ch[i]];
            int n = H * W;
            // q = round(F / (tol / 1.5)) as uint16, computed in float32 like numpy
            var q = new ushort[(long)n * D];
            var qstep = new float[D];
            for (int c = 0; c < D; c++) qstep[c] = Tol[c] / 1.5f;
            Parallel.For(0, Ch.Length * H, job =>
            {
                int ci = job / H, y = job % H;
                var img = tgt[Ch[ci]];
                int wd = Widths[ci], off = Offsets[ci];
                for (int x = 0; x < W; x++)
                {
                    int t = y * W + x;
                    for (int k = 0; k < wd; k++)
                    {
                        float f = img.Data[(long)t * wd + k];
                        q[(long)t * D + off + k] = (ushort)MathF.Round(f / qstep[off + k], MidpointRounding.ToEven);
                    }
                }
            });
            // Distinct rows (in order of first appearance; their order doesn't change the result).
            var groups = new Dictionary<int, int>(new RowComparer(q, D));
            Inv = new int[n];
            var firstIdx = new List<int>();
            var counts = new List<int>();
            for (int t = 0; t < n; t++)
            {
                if (!groups.TryGetValue(t, out int u))
                {
                    u = firstIdx.Count;
                    groups[t] = u;
                    firstIdx.Add(t);
                    counts.Add(0);
                }
                Inv[t] = u;
                counts[u]++;
            }
            NU = firstIdx.Count;
            Counts = [.. counts];
            U = new float[(long)NU * D];
            for (int u = 0; u < NU; u++)
            {
                int t = firstIdx[u];
                for (int ci = 0; ci < Ch.Length; ci++)
                {
                    var img = tgt[Ch[ci]];
                    for (int k = 0; k < Widths[ci]; k++)
                        U[(long)u * D + Offsets[ci] + k] = img.Data[(long)t * Widths[ci] + k];
                }
            }
            // Defaults (what's under every layer): the most common value of each channel.
            for (int ci = 0; ci < Ch.Length; ci++)
            {
                int off = Offsets[ci], wd = Widths[ci];
                var vgroups = new Dictionary<ulong, (int Count, int First)>();
                for (int t = 0; t < n; t++)
                {
                    ulong key = 0;
                    for (int k = 0; k < wd; k++) key = key << 16 | q[(long)t * D + off + k];
                    if (vgroups.TryGetValue(key, out var g)) vgroups[key] = (g.Count + 1, g.First);
                    else vgroups[key] = (1, t);
                }
                // argmax over numpy's (bytewise) order: ties go to the bytewise-smallest value
                ulong bestKey = 0;
                int bestCount = -1;
                foreach (var (key, g) in vgroups)
                {
                    if (g.Count > bestCount || (g.Count == bestCount && ByteOrderLess(key, bestKey, wd)))
                    {
                        bestCount = g.Count;
                        bestKey = key;
                    }
                }
                int ft = vgroups[bestKey].First;
                var img = tgt[Ch[ci]];
                Defaults[Ch[ci]] = Enumerable.Range(0, wd).Select(k => img.Data[(long)ft * wd + k]).ToArray();
            }
            layerChans = new (int, int, double[], double, int)[leaves.Count][];
            Refresh();
        }

        /// <summary>Picks up the leaves' current values (after a fit changed one).</summary>
        public void Refresh()
        {
            for (int i = 0; i < Leaves.Count; i++)
            {
                var lf = Leaves[i];
                var list = new List<(int, int, double[], double, int)>();
                for (int ci = 0; ci < Ch.Length; ci++)
                    if (lf.Values.TryGetValue(Ch[ci], out var v))
                        list.Add((ci, Widths[ci], v, lf.Ops[Ch[ci]], ModeId(lf.Modes[Ch[ci]])));
                layerChans[i] = [.. list];
            }
        }

        static int ModeId(string m) => m == "multiply" ? 1 : m == "screen" ? 2 : 0;

        static bool ByteOrderLess(ulong a, ulong b, int wd)
        {
            for (int k = wd - 1; k >= 0; k--)
            {
                int va = (int)(a >> (16 * k) & 0xFFFF), vb = (int)(b >> (16 * k) & 0xFFFF);
                if (va == vb) continue;
                int sa = ((va & 0xFF) << 8) | (va >> 8), sb = ((vb & 0xFF) << 8) | (vb >> 8);
                return sa < sb;
            }
            return false;
        }

        sealed class RowComparer(ushort[] q, int D) : IEqualityComparer<int>
        {
            public bool Equals(int a, int b)
            {
                long oa = (long)a * D, ob = (long)b * D;
                for (int c = 0; c < D; c++) if (q[oa + c] != q[ob + c]) return false;
                return true;
            }

            public int GetHashCode(int t)
            {
                ulong h = 1469598103934665603;
                long o = (long)t * D;
                for (int c = 0; c < D; c++) h = (h ^ q[o + c]) * 1099511628211;
                return (int)(h ^ (h >> 32));
            }
        }

        public int SliceOff(string c) => Offsets[Array.IndexOf(Ch, c)];
        public int SliceWidth(string c) => Widths[Array.IndexOf(Ch, c)];

        /// <summary>Composite of one state (on/off or partial amounts per leaf) -> D values.</summary>
        public void Values(ReadOnlySpan<double> amounts, Span<double> outRow)
        {
            for (int ci = 0; ci < Ch.Length; ci++)
            {
                var d = Defaults[Ch[ci]];
                for (int k = 0; k < Widths[ci]; k++) outRow[Offsets[ci] + k] = d[k];
            }
            for (int i = 0; i < Leaves.Count; i++)
            {
                double am = amounts[i];
                foreach (var (ci, wd, val, op, mode) in layerChans[i])
                {
                    double a = am * op;
                    int off = Offsets[ci];
                    for (int k = 0; k < wd; k++)
                    {
                        double b = outRow[off + k];
                        double v = val[Math.Min(k, val.Length - 1)];
                        double bl = mode == 1 ? b * v : mode == 2 ? 1 - (1 - b) * (1 - v) : v;
                        outRow[off + k] = b + (bl - b) * a;
                    }
                }
            }
        }

        /// <summary>Composite of 0/1 states (rows x leaves) -> rows x D.</summary>
        public double[] Values(bool[] on, int rows)
        {
            int n = Leaves.Count;
            var outArr = new double[(long)rows * D];
            Parallel.For(0, rows, () => new double[n], (r, _, amounts) =>
            {
                for (int i = 0; i < n; i++) amounts[i] = on[(long)r * n + i] ? 1 : 0;
                Values(amounts, outArr.AsSpan((int)((long)r * D), D));
                return amounts;
            }, _ => { });
            return outArr;
        }
    }

    /// <summary>For each distinct value, the fewest-layer states within scale * tolerance (ascending).</summary>
    static int[][] Clean(Problem prob, float[] SV, int nStates, int[] size, double scale)
    {
        int D = prob.D;
        var tol = prob.Tol.Select(t => (float)(t * scale)).ToArray();
        var result = new int[prob.NU][];
        Parallel.For(0, prob.NU, u =>
        {
            var row = prob.U.AsSpan((int)((long)u * D), D);
            int best = int.MaxValue;
            var hits = new List<int>();
            for (int s = 0; s < nStates; s++)
            {
                var sv = SV.AsSpan((int)((long)s * D), D);
                bool ok = true;
                for (int c = 0; c < D; c++)
                    if (!(Math.Abs(row[c] - sv[c]) <= tol[c])) { ok = false; break; }
                if (!ok) continue;
                if (size[s] < best) { best = size[s]; hits.Clear(); hits.Add(s); }
                else if (size[s] == best) hits.Add(s);
            }
            result[u] = [.. hits];
        });
        return result;
    }

    /// <summary>Fit each Multiply/Screen layer's PawPaint value to the texels where it's fully
    /// on and nothing covers it. PawPaint mixes sRGB values where Painter mixed linear ones,
    /// so a converted colour is off by a step or two; a fitted one isn't.</summary>
    static void FitValues(Problem prob, bool[] on, int nStates, int[] labelU)
    {
        var leaves = prob.Leaves;
        int n = leaves.Count, D = prob.D;
        var usedStates = labelU.Where(s => s >= 0).Distinct().OrderBy(s => s).ToArray();
        for (int i = 0; i < n; i++)
        {
            var lf = leaves[i];
            foreach (var c in lf.Values.Keys.ToList())
            {
                var mode = lf.Modes[c];
                if ((mode is not ("multiply" or "screen")) || !prob.Ch.Contains(c)) continue;
                var states = usedStates.Where(s => on[s * n + i]).ToList();
                var above = Enumerable.Range(i + 1, n - i - 1).Where(j => leaves[j].Values.ContainsKey(c)).ToList();
                if (above.Count > 0) states = states.Where(s => !above.Any(j => on[s * n + j])).ToList();
                if (states.Count == 0) continue;
                int off = prob.SliceOff(c), wd = prob.SliceWidth(c);
                var amounts = new double[n];
                var row = new double[D];
                double[] num = new double[wd], den = new double[wd];
                foreach (var s in states)
                {
                    for (int j = 0; j < n; j++) amounts[j] = on[s * n + j] && j != i ? 1 : 0;
                    prob.Values(amounts, row);
                    double w = 0;
                    var final = new double[wd];
                    for (int u = 0; u < prob.NU; u++)
                    {
                        if (labelU[u] != s) continue;
                        w += prob.Counts[u];
                        for (int k = 0; k < wd; k++) final[k] += (double)prob.U[(long)u * D + off + k] * prob.Counts[u];
                    }
                    for (int k = 0; k < wd; k++)
                    {
                        final[k] /= w;
                        double below = row[off + k];
                        if (mode == "multiply") { num[k] += w * final[k] * below; den[k] += w * below * below; }
                        else { num[k] += w * (1 - final[k]) * (1 - below); den[k] += w * (1 - below) * (1 - below); }
                    }
                }
                var fit = new double[wd];
                for (int k = 0; k < wd; k++)
                {
                    double f = num[k] / Math.Max(den[k], 1e-12);
                    fit[k] = Math.Clamp(mode == "multiply" ? f : 1 - f, 0, 1);
                }
                lf.Values[c] = fit;
                prob.Refresh();
            }
        }
    }

    static long NCr(int n, int k)
    {
        if (k < 0 || k > n) return 0;
        System.Numerics.BigInteger r = 1;
        for (int i = 1; i <= k; i++) r = r * (n - k + i) / i;
        return r > long.MaxValue ? long.MaxValue : (long)r;
    }

    static IEnumerable<int[]> Combinations(IReadOnlyList<int> items, int k)
    {
        var idx = Enumerable.Range(0, k).ToArray();
        int n = items.Count;
        if (k > n) yield break;
        while (true)
        {
            yield return idx.Select(i => items[i]).ToArray();
            int p = k - 1;
            while (p >= 0 && idx[p] == n - k + p) p--;
            if (p < 0) yield break;
            idx[p]++;
            for (int q = p + 1; q < k; q++) idx[q] = idx[q - 1] + 1;
        }
    }

    /// <summary>(G x G): whether any texel of each block is set.</summary>
    static bool[] BlockAny(Func<int, bool> at, int H, int W, int g)
    {
        var rb = BlockIndex(H, g);
        var cb = BlockIndex(W, g);
        var outArr = new bool[g * g];
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
                if (at(y * W + x)) outArr[rb[y] * g + cb[x]] = true;
        return outArr;
    }

    /// <summary>Block of each row/column: block k covers [k*n/g, (k+1)*n/g).</summary>
    static int[] BlockIndex(int n, int g)
    {
        var b = new int[n];
        for (int k = 0; k < g; k++)
            for (int i = (int)((long)k * n / g); i < (int)((long)(k + 1) * n / g); i++) b[i] = k;
        return b;
    }

    static bool[] Dilate(bool[] grid, int g, int r)
    {
        var outArr = (bool[])grid.Clone();
        for (int it = 0; it < r; it++)
        {
            var nxt = (bool[])outArr.Clone();
            for (int y = 0; y < g; y++)
                for (int x = 0; x < g; x++)
                {
                    if (!outArr[y * g + x]) continue;
                    if (y + 1 < g) nxt[(y + 1) * g + x] = true;
                    if (y > 0) nxt[(y - 1) * g + x] = true;
                    if (x + 1 < g) nxt[y * g + x + 1] = true;
                    if (x > 0) nxt[y * g + x - 1] = true;
                }
            outArr = nxt;
        }
        return outArr;
    }

    /// <summary>Masks for leaves that reproduce the targets. priors: {leaf index: map of where
    /// Painter's own selections put the layer}. Returns (solution, stats).</summary>
    public static (Solution, Stats) Solve(List<RLeaf> leaves, SortedDictionary<string, ImageF> tgt, Dictionary<string, double> step,
                                          Dictionary<int, (float[] Map, int W, int H)>? priors = null, Action<string>? log = null)
    {
        var prob = new Problem(leaves, tgt, step);
        int H = prob.H, W = prob.W, n = leaves.Count, D = prob.D;
        log?.Invoke($"  {H * W} texels, {prob.NU} distinct values");
        var forced = leaves.Select(lf => !lf.Masked).ToArray();
        var masked = Enumerable.Range(0, n).Where(i => leaves[i].Masked).ToList();
        // Clean states: sets of fully-on layers. A layer that only sets albedo leaves the
        // roughness of the one under it showing, so states can need many layers: every
        // subset when the stack is small, else as many layers per state as the budget allows.
        int kmax = 0;
        long total = 0;
        while (kmax < masked.Count)
        {
            long more = NCr(masked.Count, kmax + 1);
            if (total + more > StateBudget && kmax >= StateLayers) break;
            total += more;
            kmax++;
        }
        var stateRows = new List<bool[]>();
        for (int k = 0; k <= kmax; k++)
            foreach (var combo in Combinations(masked, k))
            {
                var row = (bool[])forced.Clone();
                foreach (var i in combo) row[i] = true;
                stateRows.Add(row);
            }
        int nAll = stateRows.Count;
        var onAll = new bool[(long)nAll * n];
        for (int s = 0; s < nAll; s++) Array.Copy(stateRows[s], 0, onAll, (long)s * n, n);
        var sizeAll = stateRows.Select(r => masked.Count(i => r[i])).ToArray();
        // A state is only ever picked if no state with fewer layers gives the same value.
        var SV0 = prob.Values(onAll, nAll);
        var qstep = prob.Tol.Select(t => (double)(t / 1.5f)).ToArray();
        var groupMin = new Dictionary<string, int>();
        var keys = new string[nAll];
        for (int s = 0; s < nAll; s++)
        {
            var sb = new System.Text.StringBuilder();
            for (int c = 0; c < D; c++) sb.Append((int)Math.Round(SV0[(long)s * D + c] / qstep[c], MidpointRounding.ToEven)).Append(',');
            keys[s] = sb.ToString();
            groupMin[keys[s]] = Math.Min(groupMin.GetValueOrDefault(keys[s], int.MaxValue), sizeAll[s]);
        }
        var keepIdx = Enumerable.Range(0, nAll).Where(s => sizeAll[s] == groupMin[keys[s]]).ToArray();
        int nS = keepIdx.Length;
        var on = new bool[(long)nS * n];
        var size = new int[nS];
        for (int k = 0; k < nS; k++)
        {
            Array.Copy(onAll, (long)keepIdx[k] * n, on, (long)k * n, n);
            size[k] = sizeAll[keepIdx[k]];
        }
        log?.Invoke($"  {nS} candidate states (up to {kmax} masked layers on)");

        float[] StateValues()
        {
            var v = prob.Values(on, nS);
            var f = new float[v.Length];
            for (long i = 0; i < v.Length; i++) f[i] = (float)v[i];
            return f;
        }

        // A loose first pass finds where Multiply/Screen layers are fully on, to fit their values.
        var loose = Clean(prob, StateValues(), nS, size, 2.5);
        var first = loose.Select(m => m.Length > 0 ? m[^1] : -1).ToArray();
        FitValues(prob, on, nS, first);
        var SV = StateValues();
        var matches = Clean(prob, SV, nS, size, 1.0);
        var labelU = new int[prob.NU];
        for (int u = 0; u < prob.NU; u++) labelU[u] = matches[u].Length == 1 ? matches[u][0] : -1;
        // A value covering a large area is a clean state even when PawPaint can't hit it exactly
        // (it multiplies sRGB values, Painter linear ones: dark colours drift by a few steps).
        // Soft edges spread over many rare values instead.
        int commonMin = Math.Max(64, H * W / 20000);
        Parallel.For(0, prob.NU, u =>
        {
            if (matches[u].Length != 0 || prob.Counts[u] < commonMin) return;
            float bestErr = float.PositiveInfinity;
            int best = 0;
            for (int s = 0; s < nS; s++)
            {
                float e = 0;
                for (int c = 0; c < D; c++)
                    e = Math.Max(e, Math.Abs(prob.U[(long)u * D + c] - SV[(long)s * D + c]) / prob.Tol[c]);
                e *= 1.5f;
                if (e < bestErr) { bestErr = e; best = s; }
            }
            if (bestErr <= LooseSteps) labelU[u] = best;
        });
        var label = new int[H * W];
        for (int t = 0; t < label.Length; t++) label[t] = labelU[prob.Inv[t]];

        // Several fewest-layer states can tie (layers of the same colour): Painter's own
        // polygon-fill selections decide, texel by texel. Equal scores: the lowest layers.
        var ambiguous = Enumerable.Range(0, prob.NU).Where(u => matches[u].Length > 1).ToHashSet();
        if (ambiguous.Count > 0)
        {
            var texOf = new Dictionary<int, List<int>>();
            for (int t = 0; t < H * W; t++)
                if (ambiguous.Contains(prob.Inv[t]))
                {
                    if (!texOf.TryGetValue(prob.Inv[t], out var l)) texOf[prob.Inv[t]] = l = [];
                    l.Add(t);
                }
            foreach (var (u, tex) in texOf)
            {
                var cand = matches[u];
                if (priors != null && priors.Count > 0)
                {
                    foreach (var t in tex)
                    {
                        int ys = t / W, xs = t % W;
                        float bestScore = float.NegativeInfinity;
                        int bestS = cand[0];
                        foreach (var s in cand)
                        {
                            float score = 0;
                            for (int i = 0; i < n; i++)
                                if (on[s * n + i] && !forced[i] && priors.TryGetValue(i, out var p))
                                    score += p.Map[(ys * p.H / H) * p.W + xs * p.W / W];
                            if (score > bestScore) { bestScore = score; bestS = s; }
                        }
                        label[t] = bestS;
                    }
                }
                else foreach (var t in tex) label[t] = cand[0];
            }
        }
        long pureCount = label.Count(l => l >= 0);
        log?.Invoke($"  clean states explain {Py.F(100.0 * pureCount / (H * W), 1)}% of texels");

        // Soft texels: a clean state found nearby, plus one more layer partly on top of it.
        // Nearby: within ~1/40 of the texture (6 cells of a 256 grid), never under 6 texels.
        int G = Math.Min(256, Math.Min(H, W)), R = 6;
        var used = label.Where(l => l >= 0).Distinct().OrderBy(l => l).ToArray();
        var rowB = BlockIndex(H, G);
        var colB = BlockIndex(W, G);
        var nearState = new Dictionary<int, bool[]>();
        foreach (var s in used) nearState[s] = new bool[G * G];
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
            {
                int l = label[y * W + x];
                if (l >= 0) nearState[l][rowB[y] * G + colB[x]] = true;
            }
        foreach (var s in used) nearState[s] = Dilate(nearState[s], G, R);
        var nearLayer = new Dictionary<int, bool[]>();
        foreach (var i in masked)
        {
            var g = new bool[G * G];
            foreach (var s in used)
                if (on[s * n + i])
                {
                    var ns = nearState[s];
                    for (int k = 0; k < g.Length; k++) g[k] |= ns[k];
                }
            if (priors != null && priors.TryGetValue(i, out var p))
            {
                bool[] pg;
                if (p.H >= G) pg = BlockAny(t => p.Map[t] > 0.5f, p.H, p.W, G);
                else
                {
                    pg = new bool[G * G];
                    int fy = G / p.H, fx = G / p.W;
                    for (int y = 0; y < p.H * fy && y < G; y++)
                        for (int x = 0; x < p.W * fx && x < G; x++)
                            pg[y * G + x] = p.Map[(y / fy) * p.W + x / fx] > 0.5f;
                }
                pg = Dilate(pg, G, R);
                for (int k = 0; k < g.Length; k++) g[k] |= pg[k];
            }
            nearLayer[i] = g;
        }
        // A layer that is never fully on and has no selection of its own (a soft paint stroke)
        // goes wherever the other layers of its folder are.
        foreach (var i in masked)
        {
            if (nearLayer[i].Any(b => b)) continue;
            foreach (var j in masked)
                if (j != i && leaves[j].Folder == leaves[i].Folder)
                    for (int k = 0; k < G * G; k++) nearLayer[i][k] |= nearLayer[j][k];
            if (!nearLayer[i].Any(b => b)) Array.Fill(nearLayer[i], true);
        }
        var pairsS = new List<int>();
        var pairsI = new List<int>();
        foreach (var s in used)
            foreach (var i in masked)
                if (!on[s * n + i]) { pairsS.Add(s); pairsI.Add(i); }
        var soft = Enumerable.Range(0, H * W).Where(t => label[t] < 0).ToArray();
        var stats = new Stats { Texels = (long)H * W, Clean = (double)pureCount / (H * W), States = nS, Defaults = prob.Defaults };
        if (pairsS.Count == 0 || soft.Length == 0)   // nothing can be partly on: soft texels get the base state
        {
            var sol0 = new Solution(H, W, n, on, label, soft, new int[soft.Length], Enumerable.Repeat(-1, soft.Length).ToArray(), new float[soft.Length]);
            stats.WithinOneStep = stats.Clean;
            return (sol0, stats);
        }
        int nP = pairsS.Count;
        var A = new double[(long)nP * D];
        var Dv = new double[(long)nP * D];
        var w2 = prob.Tol.Select(t => 1.0 / ((double)t * t)).ToArray();
        var DD = new double[nP];
        Parallel.For(0, nP, () => (new double[n], new double[D]), (p, _, buf) =>
        {
            var (amounts, row) = buf;
            int s = pairsS[p];
            for (int i = 0; i < n; i++) amounts[i] = on[s * n + i] ? 1 : 0;
            amounts[pairsI[p]] = 1;
            prob.Values(amounts, row);
            double dd = 0;
            for (int c = 0; c < D; c++)
            {
                double a = SV[(long)s * D + c];
                A[(long)p * D + c] = a;
                double dv = row[c] - a;
                Dv[(long)p * D + c] = dv;
                dd += dv * dv * w2[c];
            }
            DD[p] = dd + 1e-12;
            return buf;
        }, _ => { });
        // soft texels grouped by distinct value
        var softInv = new int[soft.Length];
        var softU = soft.Select(t => prob.Inv[t]).Distinct().OrderBy(u => u).ToArray();
        var uPos = new Dictionary<int, int>();
        for (int j = 0; j < softU.Length; j++) uPos[softU[j]] = j;
        var rowsOf = new List<int>[softU.Length];
        for (int j = 0; j < softU.Length; j++) rowsOf[j] = [];
        for (int k = 0; k < soft.Length; k++)
        {
            softInv[k] = uPos[prob.Inv[soft[k]]];
            rowsOf[softInv[k]].Add(k);
        }
        var ss = new int[soft.Length];
        var si = new int[soft.Length];
        var st = new float[soft.Length];
        var serr = new float[soft.Length];
        Array.Fill(serr, float.PositiveInfinity);
        var py = soft.Select(t => (t / W) * G / H).ToArray();
        var px = soft.Select(t => (t % W) * G / W).ToArray();
        int K = Math.Min(24, nP);
        Parallel.For(0, softU.Length, () => (new double[nP], new double[nP], new int[nP]), (j, _, buf) =>
        {
            var (tArr, err, ord) = buf;
            long uo = (long)softU[j] * D;
            for (int p = 0; p < nP; p++)
            {
                double num = 0;
                for (int c = 0; c < D; c++) num += ((double)prob.U[uo + c] - A[(long)p * D + c]) * Dv[(long)p * D + c] * w2[c];
                double t = Math.Clamp(num / DD[p], 0, 1);
                double e = 0;
                for (int c = 0; c < D; c++)
                    e = Math.Max(e, Math.Abs(A[(long)p * D + c] + t * Dv[(long)p * D + c] - prob.U[uo + c]) / prob.Tol[c]);
                tArr[p] = t;
                err[p] = e;
            }
            // the K best fits, best first (ties: lower pair index first)
            int nTop = 0;
            for (int p = 0; p < nP; p++)
            {
                if (nTop == K && !(err[p] < err[ord[K - 1]])) continue;
                int at = nTop < K ? nTop++ : K - 1;
                while (at > 0 && err[ord[at - 1]] > err[p]) { ord[at] = ord[at - 1]; at--; }
                ord[at] = p;
            }
            var top = ord.AsSpan(0, nTop).ToArray();
            var rows = new List<int>(rowsOf[j]);
            // Being nearby only decides between good fits; it never makes a worse fit win.
            double limit = err[top[0]] + Margin;
            foreach (var p in top)
            {
                if (err[p] > limit) break;
                if (rows.Count == 0) break;
                var nsg = nearState[pairsS[p]];
                var nlg = nearLayer[pairsI[p]];
                var rest = new List<int>();
                foreach (var r in rows)
                {
                    int cell = py[r] * G + px[r];
                    if (nsg[cell] && nlg[cell]) { ss[r] = pairsS[p]; si[r] = pairsI[p]; st[r] = (float)tArr[p]; serr[r] = (float)err[p]; }
                    else rest.Add(r);
                }
                rows = rest;
            }
            if (rows.Count > 0)   // nothing fitting is known nearby (a wide gradient): the best fit
            {
                int p = top[0];
                foreach (var r in rows) { ss[r] = pairsS[p]; si[r] = pairsI[p]; st[r] = (float)tArr[p]; serr[r] = (float)err[p]; }
            }
            return buf;
        }, _ => { });
        var (sj, stj) = SecondLayer(prob, on, masked, softU, softInv, ss, si, st, serr, nearLayer, py, px, G);
        var sol = new Solution(H, W, n, on, label, soft, ss, si, st, sj, stj);
        long within = pureCount + serr.Count(e => e <= 1.0f);
        stats.WithinOneStep = (double)within / (H * W);
        log?.Invoke($"  soft edges: {Py.F(100.0 * serr.Count(e => e <= 1.0f) / (H * W), 1)}% of texels within one step as a clean state plus a partial layer");
        return (sol, stats);
    }

    /// <summary>Where one partial layer doesn't explain a soft texel (a soft edge over another
    /// soft edge), add a second one. The composite is affine in each layer's mask, so both
    /// amounts are fitted by alternating exact 1-D fits. Updates st and serr in place.</summary>
    static (int[] Sj, float[] Stj) SecondLayer(Problem prob, bool[] on, List<int> masked, int[] softU, int[] softInv,
                                               int[] ss, int[] si, float[] st, float[] serr, Dictionary<int, bool[]> nearLayer,
                                               int[] py, int[] px, int G)
    {
        int nSoft = ss.Length, n = prob.Leaves.Count, D = prob.D;
        var sj = Enumerable.Repeat(-1, nSoft).ToArray();
        var stj = new float[nSoft];
        var bad = Enumerable.Range(0, nSoft).Where(k => serr[k] > 1.0f).ToArray();
        if (bad.Length == 0 || masked.Count < 2) return (sj, stj);
        // combos: (distinct value, base state, first layer), in sorted order
        var comboOf = new Dictionary<(int, int, int), List<int>>();
        foreach (var k in bad)
        {
            var key = (softInv[k], ss[k], si[k]);
            if (!comboOf.TryGetValue(key, out var l)) comboOf[key] = l = [];
            l.Add(k);
        }
        var combos = comboOf.Keys.OrderBy(c => c.Item1).ThenBy(c => c.Item2).ThenBy(c => c.Item3).ToArray();
        var w2 = prob.Tol.Select(t => 1.0 / ((double)t * t)).ToArray();
        var results = new (int J, double E, double Ti, double Tj)[combos.Length][];
        Parallel.For(0, combos.Length, () => (new double[n], new double[D], new double[D], new double[D]), (ci, _, buf) =>
        {
            var (amounts, va, vb, vx) = buf;
            var (uj, s, i) = combos[ci];
            var rowsK = comboOf[combos[ci]];
            double t0 = rowsK.Average(k => (double)st[k]);
            long uo = (long)softU[uj] * D;
            var outList = new List<(int, double, double, double)>();
            void Vals(int j, double a, double b, double[] dst)
            {
                for (int q = 0; q < n; q++) amounts[q] = on[s * n + q] ? 1 : 0;
                amounts[i] = a;
                amounts[j] = b;
                prob.Values(amounts, dst);
            }
            double Fit(double[] Av, double[] Bv)
            {
                double num = 0, den = 0;
                for (int c = 0; c < D; c++)
                {
                    double d = Bv[c] - Av[c];
                    num += ((double)prob.U[uo + c] - Av[c]) * d * w2[c];
                    den += d * d * w2[c];
                }
                return Math.Clamp(num / (den + 1e-12), 0, 1);
            }
            foreach (var j in masked)
            {
                if (j == i) continue;
                double ti = t0, tj = 0;
                for (int it = 0; it < 3; it++)
                {
                    Vals(j, ti, 0.0, va); Vals(j, ti, 1.0, vb);
                    tj = Fit(va, vb);
                    Vals(j, 0.0, tj, va); Vals(j, 1.0, tj, vb);
                    ti = Fit(va, vb);
                }
                Vals(j, ti, tj, vx);
                double e = 0;
                for (int c = 0; c < D; c++) e = Math.Max(e, Math.Abs(vx[c] - prob.U[uo + c]) / prob.Tol[c]);
                outList.Add((j, e, ti, tj));
            }
            // by error, ties in layer order (numpy's lexsort is stable)
            results[ci] = [.. outList.Select((x, idx) => (x, idx)).OrderBy(z => z.x.Item2).ThenBy(z => z.idx).Select(z => z.x)];
            return buf;
        }, _ => { });
        for (int ci = 0; ci < combos.Length; ci++)
        {
            var rows = new List<int>(comboOf[combos[ci]]);
            var ks = results[ci];
            if (ks.Length == 0) continue;
            double limit = ks[0].E + Margin;
            foreach (var k in ks)
            {
                if (k.E > limit) break;
                if (rows.Count == 0) break;
                var nl = nearLayer[k.J];
                var rest = new List<int>();
                foreach (var r in rows)
                {
                    bool better = k.E < serr[r] - 0.5;
                    if (better && nl[py[r] * G + px[r]])
                    {
                        sj[r] = k.J; stj[r] = (float)k.Tj; st[r] = (float)k.Ti; serr[r] = (float)k.E;
                    }
                    else rest.Add(r);
                }
                rows = rest;
            }
            if (rows.Count > 0)   // nothing fitting known nearby (a wide gradient): the best fit, if better
            {
                var k = ks[0];
                foreach (var r in rows)
                    if (k.E < serr[r] - 0.5)
                    {
                        sj[r] = k.J; stj[r] = (float)k.Tj; st[r] = (float)k.Ti; serr[r] = (float)k.E;
                    }
            }
        }
        return (sj, stj);
    }

    /// <summary>Rebuild every texture set of a project: {material name: Rebuilt}.</summary>
    public static Dictionary<string, Rebuilt> Run(SppProject sp, Action<string>? log = null, Action<int, int, string>? progress = null)
    {
        Geometry? geom = null;
        if (sp.Meshes.Count > 0)
        {
            try { geom = new Geometry(sp); }
            catch (Exception e)
            {
                log?.Invoke($"  polygon fills can't be replayed ({e.Message}); same-coloured layers may swap");
            }
        }
        var outMap = new Dictionary<string, Rebuilt>();
        for (int mi = 0; mi < sp.Materials.Count; mi++)
        {
            var mat = sp.Materials[mi];
            progress?.Invoke(mi, sp.Materials.Count, mat.Name);
            var (root, leaves, notes) = BuildStack(mat);
            var rb = new Rebuilt(root, leaves, notes);
            outMap[mat.Name] = rb;
            var (tgt, step) = Targets(mat, sp.CacheBlobs);
            if (tgt.Count == 0)
            {
                rb.Notes.Add("no cached result to rebuild the layers from (open and save the project in Painter)");
                continue;
            }
            var any = tgt.Values.First();
            int w = any.Width, h = any.Height;
            rb.Size = (w, h);
            rb.Active = leaves.Where(lf => lf.Enabled && lf.Values.Count > 0).ToList();
            if (rb.Active.Count == 0)
            {
                rb.Notes.Add("no layer here is a plain fill, so there is nothing to rebuild");
                continue;
            }
            var priors = new Dictionary<int, (float[], int, int)>();
            if (geom != null)
            {
                foreach (var lf in leaves)
                {
                    var sel = geom.Selection(lf.Obj["maskActions"], mi);
                    var f = lf.Folder;
                    while ((sel == null || sel.Length == 0) && f != null && f.Name != null)
                    {
                        sel = geom.Selection(f.Obj["maskActions"], mi);
                        f = f.Parent;
                    }
                    if (sel == null || sel.Length == 0) continue;
                    int ai = rb.Active.IndexOf(lf);
                    if (ai >= 0)
                    {
                        var r = geom.Raster(sel, 1024, 1024);
                        priors[ai] = (r.Select(b => b ? 1f : 0f).ToArray(), 1024, 1024);
                    }
                    else if (lf.Masked && lf.Values.Count > 0)
                        // A switched-off layer leaves no trace in the result: its polygon fills are all there is.
                        rb.Fixed[lf] = geom.Raster(sel, w, h);
                }
            }
            log?.Invoke($"Rebuilding {mat.Name}: {rb.Active.Count} layers");
            (rb.Solution, rb.Stats) = Solve(rb.Active, tgt, step, priors, log);
            (rb.Stats.Within1, rb.Stats.Within4) = Accuracy(rb, tgt, step);
            var bas = BaseLeaf(rb, root, step);
            if (bas != null)
            {
                root.Children.Insert(0, bas);
                rb.Notes.Add($"'{BaseName}' (bottom) holds Painter's value under every layer for {string.Join(", ", bas.Values.Keys.OrderBy(x => x, StringComparer.Ordinal))}, which no layer of the stack covers and PawPaint would otherwise start differently");
            }
            log?.Invoke($"  {mat.Name}: rebuilt layers match Painter's result to within one step on {Py.F(100 * rb.Stats.Within1, 1)}% of texels, within four on {Py.F(100 * rb.Stats.Within4, 1)}%");
            Memory.Release();
        }
        return outMap;
    }

    /// <summary>A bottom, unmasked fill with the solve's base value (what's under every layer)
    /// for channels no unmasked layer covers, where PawPaint would start elsewhere.</summary>
    static RLeaf? BaseLeaf(Rebuilt rb, RFolder root, Dictionary<string, double> step)
    {
        var values = new Dictionary<string, double[]>();
        foreach (var (ch, d) in rb.Stats!.Defaults)
        {
            bool covered = rb.Active.Any(lf => !lf.Masked && lf.Values.ContainsKey(ch) && lf.Modes[ch] == "normal" && lf.Ops[ch] >= 1);
            if (covered) continue;
            double[]? start = PawPaintStart.GetValueOrDefault(ch)
                ?? (Channels.KindOf(ch) == "scalar" && ch is not ("albedo" or "roughness") ? [0.0] : null);
            var dd = d.Select(x => (double)x).ToArray();
            if (start != null && start.Length == dd.Length &&
                dd.Zip(start, (a, b) => Math.Abs(a - b)).Max() <= step.GetValueOrDefault(ch, 1.5 / 255))
                continue;
            values[ch] = dd;
        }
        if (values.Count == 0) return null;
        var obj = new Obj("DataLayerColor");
        obj["label"] = BaseName;
        obj["enabled"] = true;
        var leaf = new RLeaf(BaseName, obj, root) { Synthetic = true };
        foreach (var (ch, d) in values)
        {
            leaf.Values[ch] = d;
            leaf.Modes[ch] = "normal";
            leaf.Ops[ch] = leaf.OwnOps[ch] = 1.0;
        }
        leaf.Notes.Add("not a Painter layer: Painter's value under the whole stack");
        return leaf;
    }

    /// <summary>Share of texels (sampled) where the rebuilt layers composite to Painter's result
    /// within 1 and 4 quantization steps, over all solved channels.</summary>
    static (double, double) Accuracy(Rebuilt rb, SortedDictionary<string, ImageF> tgt, Dictionary<string, double> step, int stride = 4)
    {
        var (W, H) = rb.Size!.Value;
        int w = (W + stride - 1) / stride, h = (H + stride - 1) / stride;
        var masks = rb.Active.Select(lf => rb.Mask(lf, stride) ?? Enumerable.Repeat(1f, w * h).ToArray()).Cast<float[]?>().ToList();
        var comp = Composite(rb.Active, masks, w, h, rb.Stats!.Defaults, tgt.Keys);
        var worst = new float[w * h];
        foreach (var (ch, img) in tgt)
        {
            var t = img.Strided(stride);
            var c = comp[ch];
            float unit = (float)(step[ch] / 1.5);
            for (int i = 0; i < w * h; i++)
                for (int k = 0; k < t.Channels; k++)
                    worst[i] = Math.Max(worst[i], Math.Abs(c.Data[i * t.Channels + k] - t.Data[i * t.Channels + k]) / unit);
        }
        return (worst.Count(e => e <= 1.01f) / (double)worst.Length, worst.Count(e => e <= 4.01f) / (double)worst.Length);
    }
}
