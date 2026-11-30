using System.Buffers.Binary;
using System.Text;
using PawBridge.Spp;
using PureHDF;

namespace PawBridge.Tests;

/// <summary>numpy-style helpers for building test images.</summary>
static class Grid
{
    /// <summary>yy, xx = mgrid[0:n, 0:n] / (n - 1)</summary>
    public static (double[] Y, double[] X) Mgrid(int n)
    {
        var y = new double[n * n];
        var x = new double[n * n];
        for (int i = 0; i < n; i++)
            for (int j = 0; j < n; j++) { y[i * n + j] = i / (n - 1.0); x[i * n + j] = j / (n - 1.0); }
        return (y, x);
    }

    public static double Clip(double v) => Math.Clamp(v, 0, 1);
    public static byte U8(double v) => (byte)Math.Round(Clip(v) * 255, MidpointRounding.ToEven);

    public static double Srgb(double x)
    {
        x = Clip(x);
        return x <= 0.0031308 ? x * 12.92 : 1.055 * Math.Pow(x, 1 / 2.4) - 0.055;
    }

    /// <summary>A layer's pixels: an RGB (or gray) value everywhere, with an alpha map.</summary>
    public static double[][] LayerPx(double[] rgb, double[] alpha) =>
        [.. rgb.Select(c => Enumerable.Repeat(c, alpha.Length).ToArray()), alpha];
}

/// <summary>Minimal layered PSD writer for test files (8-bit RGB or grayscale, raw data),
/// following Adobe's PSD file format spec: layer records with an alpha channel, an optional
/// user mask, and folders written as section dividers ('lsct').</summary>
static class PsdWriter
{
    static readonly Dictionary<string, string> BlendKeys = new()
    {
        ["normal"] = "norm", ["multiply"] = "mul ", ["screen"] = "scrn", ["overlay"] = "over", ["soft_light"] = "sLit",
        ["hard_light"] = "hLit", ["linear_dodge"] = "lddg", ["color_dodge"] = "div ", ["pass_through"] = "pass",
    };

    public abstract record Item(string Name, string Blend, double Opacity, bool Visible, double[]? Mask);
    /// <summary>A pixel layer: Px is the colour planes then alpha, each a full canvas.</summary>
    public sealed record L(string Name, double[][] Px, string Blend = "normal", double Opacity = 1.0, bool Visible = true, double[]? Mask = null)
        : Item(Name, Blend, Opacity, Visible, Mask);
    public sealed record G(string Name, List<Item> Children, string Blend = "pass_through", double Opacity = 1.0, bool Visible = true, double[]? Mask = null)
        : Item(Name, Blend, Opacity, Visible, Mask);

    static byte[] U8(double[] a) => a.Select(Grid.U8).ToArray();

    static byte[] Pascal(string name)
    {
        var b = Encoding.Latin1.GetBytes(name);
        if (b.Length > 255) b = b[..255];
        var s = new List<byte> { (byte)b.Length };
        s.AddRange(b);
        while (s.Count % 4 != 0) s.Add(0);
        return [.. s];
    }

    sealed class Buf
    {
        public readonly List<byte> B = [];
        public void I32(int v) { Span<byte> t = stackalloc byte[4]; BinaryPrimitives.WriteInt32BigEndian(t, v); B.AddRange(t.ToArray()); }
        public void U32(uint v) { Span<byte> t = stackalloc byte[4]; BinaryPrimitives.WriteUInt32BigEndian(t, v); B.AddRange(t.ToArray()); }
        public void I16(short v) { Span<byte> t = stackalloc byte[2]; BinaryPrimitives.WriteInt16BigEndian(t, v); B.AddRange(t.ToArray()); }
        public void U16(ushort v) { Span<byte> t = stackalloc byte[2]; BinaryPrimitives.WriteUInt16BigEndian(t, v); B.AddRange(t.ToArray()); }
        public void Ascii(string s) => B.AddRange(Encoding.ASCII.GetBytes(s));
        public void Add(byte[] b) => B.AddRange(b);
    }

    static byte[] Record(string name, (int T, int L, int B, int R) rect, List<(short Id, byte[] Data)> channels, string blend,
                         double opacity, bool visible, double[]? mask, int H, int W, (int Kind, string? Key)? divider = null)
    {
        var o = new Buf();
        o.I32(rect.T); o.I32(rect.L); o.I32(rect.B); o.I32(rect.R);
        o.U16((ushort)channels.Count);
        foreach (var (id, data) in channels) { o.I16(id); o.U32((uint)(data.Length + 2)); }
        o.Ascii("8BIM");
        o.Ascii(BlendKeys.GetValueOrDefault(blend, "norm"));
        o.Add([(byte)Math.Round(opacity * 255, MidpointRounding.ToEven), 0, (byte)(visible ? 0 : 0x02), 0]);
        var extra = new Buf();
        if (mask != null)
        {
            extra.U32(20); extra.I32(0); extra.I32(0); extra.I32(H); extra.I32(W);
            extra.Add([0, 0, 0, 0]);
        }
        else extra.U32(0);
        extra.U32(0);   // blending ranges
        extra.Add(Pascal(name));
        if (divider is { } dv)
        {
            var payload = new Buf();
            payload.U32((uint)dv.Kind);
            if (dv.Key != null) { payload.Ascii("8BIM"); payload.Ascii(dv.Key); }
            extra.Ascii("8BIM"); extra.Ascii("lsct"); extra.U32((uint)payload.B.Count); extra.Add([.. payload.B]);
        }
        var uni = new Buf();
        uni.U32((uint)name.Length);
        uni.Add(Encoding.BigEndianUnicode.GetBytes(name));
        while (uni.B.Count % 4 != 0) uni.B.Add(0);
        extra.Ascii("8BIM"); extra.Ascii("luni"); extra.U32((uint)uni.B.Count); extra.Add([.. uni.B]);
        o.U32((uint)extra.B.Count);
        o.Add([.. extra.B]);
        return [.. o.B];
    }

    /// <summary>layers: bottom-first list of L / G.</summary>
    public static void Save(string path, (int W, int H) size, List<Item> layers, bool gray = false)
    {
        var (W, H) = size;
        int ncol = gray ? 1 : 3;
        var records = new List<byte[]>();
        var data = new List<List<byte[]>>();
        void Emit(List<Item> items)
        {
            foreach (var it in items)
            {
                if (it is G g)
                {
                    // bottom: end-of-folder divider, then children, then the folder itself
                    var empty = new List<(short, byte[])> { (-1, []) };
                    for (int c = 0; c < ncol; c++) empty.Add(((short)c, []));
                    records.Add(Record("</Layer group>", (0, 0, 0, 0), empty, "normal", 1.0, true, null, H, W, (3, null)));
                    data.Add([.. empty.Select(_ => Array.Empty<byte>())]);
                    Emit(g.Children);
                    var chans = new List<(short, byte[])> { (-1, []) };
                    for (int c = 0; c < ncol; c++) chans.Add(((short)c, []));
                    if (g.Mask != null) chans.Add((-2, U8(g.Mask)));
                    records.Add(Record(g.Name, g.Mask == null ? (0, 0, 0, 0) : (0, 0, H, W), chans,
                                       g.Blend == "pass_through" ? "normal" : g.Blend, g.Opacity, g.Visible, g.Mask, H, W,
                                       (1, BlendKeys.GetValueOrDefault(g.Blend, "norm"))));
                    data.Add([.. chans.Select(c => c.Item2)]);
                }
                else if (it is L l)
                {
                    var chans = new List<(short, byte[])> { (-1, U8(l.Px[^1])) };
                    for (int c = 0; c < ncol; c++) chans.Add(((short)c, U8(l.Px[c])));
                    if (l.Mask != null) chans.Add((-2, U8(l.Mask)));
                    records.Add(Record(l.Name, (0, 0, H, W), chans, l.Blend, l.Opacity, l.Visible, l.Mask, H, W));
                    data.Add([.. chans.Select(c => c.Item2)]);
                }
            }
        }
        Emit(layers);
        var info = new Buf();
        info.I16((short)records.Count);
        foreach (var r in records) info.Add(r);
        foreach (var chans in data)
            foreach (var d in chans) { info.U16(0); info.Add(d); }
        if (info.B.Count % 2 != 0) info.B.Add(0);
        var lm = new Buf();
        lm.U32((uint)info.B.Count);
        lm.Add([.. info.B]);
        lm.U32(0);
        var f = new Buf();
        f.Ascii("8BPS");
        f.U16(1); f.Add(new byte[6]); f.U16((ushort)ncol); f.I32(H); f.I32(W); f.U16(8); f.U16((ushort)(gray ? 1 : 3));
        f.U32(0); f.U32(0);
        f.U32((uint)lm.B.Count);
        f.Add([.. lm.B]);
        f.U16(0);
        f.Add(Enumerable.Repeat((byte)0x80, W * H * ncol).ToArray());
        File.WriteAllBytes(path, [.. f.B]);
    }
}

/// <summary>Writes small synthetic Substance Painter .spp files, as laid out in
/// docs/SPP_FORMAT.md: an HDF5 container with paint/document.bin (Painter's tagged binary,
/// format 0 or 1), paint/scene.assbin and texture-cache entries. Each writer is the inverse of
/// the matching reader, so a real .spp isn't needed to test them.</summary>
static class SppWriter
{
    public const int SRGB8_ALPHA8 = 35907, RGB8 = 32849, RG8 = 33323, RG16F = 33327, RGBA16F = 34842;

    /// <summary>A Data* object: class name plus fields, written in the given order.</summary>
    public sealed class O(string cls, params (string Key, object? Value)[] fields)
    {
        public readonly string Cls = cls;
        public readonly List<(string Key, object? Value)> Fields = [.. fields];

        public void Set(string key, object? v)
        {
            int i = Fields.FindIndex(f => f.Key == key);
            if (i >= 0) Fields[i] = (key, v); else Fields.Add((key, v));
        }
    }

    /// <summary>A value written with an explicit type byte (u64 uids, ivec2, ...).</summary>
    public sealed record T(int Type, object Value);
    public static T U64(ulong v) => new(0x0c, v);
    public static T Ivec2(int a, int b) => new(0x06, new[] { a, b });

    sealed class W
    {
        public readonly List<byte> B = [];
        public void Bytes(ReadOnlySpan<byte> b) => B.AddRange(b.ToArray());
        public void I32(int v) { var t = new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(t, v); B.AddRange(t); }
        public void U32(uint v) { var t = new byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(t, v); B.AddRange(t); }
        public void U16(ushort v) { var t = new byte[2]; BinaryPrimitives.WriteUInt16LittleEndian(t, v); B.AddRange(t); }
        public void U64(ulong v) { var t = new byte[8]; BinaryPrimitives.WriteUInt64LittleEndian(t, v); B.AddRange(t); }
        public void I64(long v) { var t = new byte[8]; BinaryPrimitives.WriteInt64LittleEndian(t, v); B.AddRange(t); }
        public void F32(float v) { var t = new byte[4]; BinaryPrimitives.WriteSingleLittleEndian(t, v); B.AddRange(t); }
        public void Name(string s) { var e = Encoding.UTF8.GetBytes(s); U32((uint)e.Length); B.AddRange(e); }
        public void Patch(int at, uint v) { var t = new byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(t, v); for (int i = 0; i < 4; i++) B[at + i] = t[i]; }
    }

    static (int Type, object? Value) TypeOf0(object? v) => v switch
    {
        T t => (t.Type, t.Value),
        O or null => (0x12, v),
        string => (0x10, v),
        bool => (0x0a, v),
        int or long => (0x05, v),
        float or double => (0x01, v),
        double[] d => (d.Length switch { 2 => 0x02, 3 => 0x03, _ => 0x04 }, v),
        System.Collections.IList => (0x11, v),
        _ => throw new ArgumentException("can't write " + v),
    };

    static void Fixed(W w, int t, object v)
    {
        switch (t)
        {
            case 0x01: w.F32(Convert.ToSingle(v)); break;
            case 0x02 or 0x03 or 0x04: foreach (var x in (double[])v) w.F32((float)x); break;
            case 0x05: w.I32(Convert.ToInt32(v)); break;
            case 0x06: foreach (var x in (int[])v) w.I32(x); break;
            case 0x0a: w.B.Add((bool)v ? (byte)1 : (byte)0); break;
            case 0x0b: w.U32(Convert.ToUInt32(v)); break;
            case 0x0f: w.U64(Convert.ToUInt64(v)); break;
            case 0x0c: w.U64(Convert.ToUInt64(v)); break;
            default: throw new ArgumentException($"type 0x{t:x2}");
        }
    }

    static void Put0(W w, object? v)
    {
        var (t, val) = TypeOf0(v);
        w.B.Add((byte)t);
        if (t is 0x12 or 0x14)
        {
            if (val == null) { w.B.Add(0xFF); return; }
            var o = (O)val;
            w.B.Add(0);
            int at = w.B.Count;
            w.U32(0);
            w.Name(o.Cls);
            w.U16((ushort)o.Fields.Count);
            foreach (var (k, x) in o.Fields) { w.Name(k); Put0(w, x); }
            w.Patch(at, (uint)w.B.Count);
        }
        else if (t is 0x11 or 0x13)
        {
            var list = (System.Collections.IList)val!;
            int at = w.B.Count;
            w.U32(0);
            w.U32((uint)list.Count);
            foreach (var x in list) Put0(w, x);
            w.Patch(at, (uint)w.B.Count);
        }
        else if (t == 0x10) w.Name((string)val!);
        else if (t == 0x09) w.I64(Convert.ToInt64(val));
        else Fixed(w, t, val!);
    }

    // ---- format 1
    static readonly string[] StructLists = ["perChannelBlending", "additionalMaps"];

    static (int Type, object? Value) TypeOf1(string cls, string key, object? v)
    {
        if (key == "channelTypes") return (0x16, Convert.ToUInt64(v is T t0 ? t0.Value : v));
        if (cls == "DataChannel" && key == "type")
        {
            ulong flag = Convert.ToUInt64(v is T t1 ? t1.Value : v);
            return (0x09, (long)ulong.Log2(flag));
        }
        if (v is T t) return (t.Type == 0x15 ? 0x09 : t.Type, t.Value);
        if (v is System.Collections.IList && v is not double[] && v is not int[])
            return (StructLists.Contains(key) ? 0x11 : 0x13, v);
        return TypeOf0(v);
    }

    sealed class V1
    {
        public readonly W Out = new();
        readonly Dictionary<string, int> schemas = [];
        public int SchemaCount => schemas.Count;

        List<(string Key, int Type, object? Value)> Schema(O o)
        {
            var fields = o.Fields.Select(f => { var (t, v) = TypeOf1(o.Cls, f.Key, f.Value); return (f.Key, t, v); }).ToList();
            var key = o.Cls + "|" + string.Join(",", fields.Select(f => f.Key + ":" + f.t));
            if (schemas.TryGetValue(key, out var idx)) Out.U32((uint)idx);
            else
            {
                schemas[key] = schemas.Count;
                Out.U32(0xFFFFFFFF);
                Out.Name(o.Cls);
                Out.U32((uint)fields.Count);
                foreach (var (k, t, _) in fields) { Out.Name(k); Out.U32((uint)t); }
            }
            return fields;
        }

        public void Obj(O? o)
        {
            if (o == null) { Out.U32(0); return; }
            int at = Out.B.Count;
            Out.U32(0);
            foreach (var (_, t, v) in Schema(o)) Value(t, v);
            Out.Patch(at, (uint)Out.B.Count);
        }

        void Value(int t, object? v)
        {
            switch (t)
            {
                case 0x12 or 0x14: Obj((O?)v); break;
                case 0x13:
                {
                    var list = (System.Collections.IList)v!;
                    Out.U32((uint)list.Count);
                    foreach (var x in list) Obj((O?)x);
                    break;
                }
                case 0x11:
                {
                    var list = (System.Collections.IList)v!;
                    Out.U32((uint)list.Count);
                    if (list.Count == 0) break;
                    Schema((O)list[0]!);
                    foreach (O item in list)
                        foreach (var f in item.Fields)
                        {
                            var (ft, fv) = TypeOf1(item.Cls, f.Key, f.Value);
                            Value(ft, fv);
                        }
                    break;
                }
                case 0x10: Out.Name((string)v!); break;
                case 0x09: Out.I32(Convert.ToInt32(v)); break;
                case 0x16:
                {
                    var b = new byte[16];
                    BinaryPrimitives.WriteUInt128LittleEndian(b, (UInt128)Convert.ToUInt64(v));
                    Out.Bytes(b);
                    break;
                }
                default: Fixed(Out, t, v!); break;
            }
        }
    }

    /// <summary>Painter tagged-binary file holding one root object, in format 0 (older
    /// Painter) or 1 (newer). Channels are given by flag; format 1 stores them by bit.</summary>
    public static byte[] Document(O root, int fmt = 0)
    {
        if (fmt == 1)
        {
            var v = new V1();
            v.Out.Bytes(SppDocParser.Magic);
            v.Out.U32(1); v.Out.U32(0x5b); v.Out.U32(0x12); v.Out.U32(0);
            v.Obj(root);
            v.Out.Patch(16, (uint)v.SchemaCount);
            return [.. v.Out.B];
        }
        var w = new W();
        w.Bytes(SppDocParser.Magic);
        w.U32(0); w.U32(0x50);
        Put0(w, root);
        return [.. w.B];
    }

    public static byte[] CacheList(IEnumerable<int> bits)
    {
        var o = new List<byte>();
        foreach (var n in bits)
        {
            var b = new byte[16];
            BinaryPrimitives.WriteUInt128BigEndian(b, (UInt128)n);
            o.AddRange(b);
        }
        return [.. o];
    }

    /// <summary>meshes: name, positions, faces, material index, optional normals and uvs;
    /// materials: the scene's material list as (name, uid or null).</summary>
    public sealed record MeshDef(string Name, float[][] Positions, int[][] Faces, int Material, float[][]? Uvs = null, float[][]? Normals = null);

    public static byte[] Assbin(List<MeshDef> meshes, List<(string Name, ulong? Uid)>? materials = null)
    {
        var w = new W();
        var head = Encoding.ASCII.GetBytes("ASSIMP.binary-dump.Sat Nov 28 12:00:00 2026");
        w.Bytes(head);
        while (w.B.Count < 44) w.B.Add(0);
        w.U32(1); w.U32(7); w.U32(0); w.U32(0);
        w.U16(0); w.U16(0);
        while (w.B.Count < 600) w.B.Add(0);
        w.U32((uint)meshes.Count);
        foreach (var m in meshes)
        {
            var body = new W();
            uint comps = 0x1 | (m.Normals != null ? 0x2u : 0) | (m.Uvs != null ? 0x100u : 0);
            body.Name(m.Name);
            body.U32(4); body.U32((uint)m.Material); body.U32(comps);
            body.U32((uint)m.Positions.Length);
            foreach (var p in m.Positions) foreach (var c in p) body.F32(c);
            if (m.Normals != null)
            {
                body.U32((uint)m.Positions.Length);
                foreach (var p in m.Normals) foreach (var c in p) body.F32(c);
            }
            if (m.Uvs != null)
            {
                body.U32(2); body.U32((uint)m.Positions.Length);
                foreach (var p in m.Uvs) { body.F32(p[0]); body.F32(p[1]); body.F32(0); }
            }
            body.U32((uint)m.Faces.Length);
            foreach (var f in m.Faces) { body.U32(1); body.U32(3); foreach (var i in f) body.U32((uint)i); }
            body.U32(0);   // bones
            w.U64((ulong)(8 + body.B.Count));
            w.B.AddRange(body.B);
        }
        if (materials is { Count: > 0 })
        {
            w.U32((uint)materials.Count);
            foreach (var (name, uid) in materials)
            {
                var props = new List<byte[]>();
                var nb = Encoding.UTF8.GetBytes(name);
                var nameData = new W(); nameData.U32((uint)nb.Length); nameData.Bytes(nb); nameData.B.Add(0);
                props.Add(Property("?mat.name", 3, [.. nameData.B]));
                var diff = new W(); diff.F32(0.8f); diff.F32(0.8f); diff.F32(0.8f);
                props.Add(Property("$clr.diffuse", 1, [.. diff.B]));
                if (uid != null) { var u = new W(); u.U64(uid.Value); props.Add(Property("$mat.uid", 5, [.. u.B])); }
                var body = new W();
                body.U32((uint)props.Count);
                foreach (var p in props) body.Bytes(p);
                w.U64((ulong)(8 + body.B.Count));
                w.B.AddRange(body.B);
            }
        }
        w.Bytes(new byte[16]);
        return [.. w.B];
    }

    static byte[] Property(string key, uint ptype, byte[] data)
    {
        var body = new W();
        body.Name(key);
        body.U32(0); body.U32(0); body.U32(ptype); body.U32((uint)data.Length);
        body.Bytes(data);
        var o = new W();
        o.U64((ulong)(8 + body.B.Count));
        o.B.AddRange(body.B);
        return [.. o.B];
    }

    static void QString(List<byte> o, string s)
    {
        var e = Encoding.BigEndianUnicode.GetBytes(s);
        var t = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(t, (uint)e.Length);
        o.AddRange(t);
        o.AddRange(e);
    }

    /// <summary>Texture-cache entry for raw texel bytes (top row first, rowBytes per row) in a GL
    /// format. Stored bottom row first, as Painter stores GL textures.</summary>
    public static byte[] CacheTexture(byte[] topFirst, int width, int height, int internalFormat)
    {
        int rowBytes = topFirst.Length / height;
        var raw = new byte[topFirst.Length];
        for (int y = 0; y < height; y++) Array.Copy(topFirst, y * rowBytes, raw, (height - 1 - y) * rowBytes, rowBytes);
        var meta = new List<(string, object)> { ("width", width), ("height", height), ("internalFormat", internalFormat),
                                                 ("bufferSize", raw.Length), ("compression", "lz4"), ("version", 1) };
        var o = new List<byte>();
        var t = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(t, (uint)meta.Count);
        o.AddRange(t);
        foreach (var (k, v) in meta)
        {
            QString(o, k);
            if (v is string s) { o.AddRange([0, 0, 0, 10, 0]); QString(o, s); }
            else { o.AddRange([0, 0, 0, 2, 0]); BinaryPrimitives.WriteInt32BigEndian(t, (int)v); o.AddRange(t); }
        }
        var comp = Lz4.StoreLiterals(raw);
        BinaryPrimitives.WriteUInt32BigEndian(t, (uint)comp.Length);
        o.AddRange(t);
        o.AddRange(comp);
        return [.. o];
    }

    public static byte[] U8Texels(double[][] planes) => Interleave(planes, v => [Grid.U8(v)]);

    public static byte[] HalfTexels(double[][] planes) => Interleave(planes, v =>
    {
        var b = new byte[2];
        BinaryPrimitives.WriteHalfLittleEndian(b, (Half)v);
        return b;
    });

    static byte[] Interleave(double[][] planes, Func<double, byte[]> enc)
    {
        int n = planes[0].Length;
        var o = new List<byte>();
        for (int i = 0; i < n; i++) foreach (var p in planes) o.AddRange(enc(p[i]));
        return [.. o];
    }

    /// <summary>{dataset path: bytes} -> an HDF5 .spp container.</summary>
    public static void Write(string path, Dictionary<string, byte[]> blobs)
    {
        var file = new H5File();
        foreach (var (name, data) in blobs)
        {
            var parts = name.Split('/');
            H5Group g = file;
            foreach (var part in parts[..^1])
            {
                if (!g.TryGetValue(part, out var sub)) g[part] = sub = new H5Group();
                g = (H5Group)sub;
            }
            g[parts[^1]] = data;
        }
        file.Write(path);
    }

    // ---- layer helpers
    static double[] Col(double[] c) => [.. c.Concat([0.0, 0.0, 0.0]).Take(3)];

    public static O UniformFill(long flag, double[] color) =>
        new("DataActionFill", ("sources", new List<object?> { new O("DataSourceUniform", ("channelTypes", flag), ("color", Col(color)), ("opacity", 1.0)) }));

    public static O ProceduralFill(string sbsar) =>
        new("DataActionFill", ("sources", new List<object?> { new O("DataSourceProcedural", ("procedural",
            new O("DataProcedural", ("urlToSbsRes", $"resource://{sbsar}?version=1")))) }));

    public static O Strokes(int n) =>
        new("DataActionPaint", ("strokes", Enumerable.Range(0, n).Select(i => (object?)new O("DataStroke", ("randomSeed", i))).ToList()));

    public static O Decal(int n) =>
        new("DataActionDecal", ("hits", Enumerable.Range(0, n).Select(_ => (object?)new O("DataDecalHitPunctual", ("granularity", 2))).ToList()));

    /// <summary>A per-channel blend entry (Painter ids: 4 Multiply, 8 Screen, 25 pass-through).</summary>
    public static O Blending(int mode, double opacity, long flag) =>
        new("DataBlending", ("blendingMode", mode), ("channelTypes", U64((ulong)flag)), ("opacity", opacity));

    public static O Layer(string label, IEnumerable<O>? actions = null, IEnumerable<O>? mask = null, bool enabled = true, IEnumerable<O>? blend = null)
    {
        var m = mask?.ToList();
        return new O("DataLayerColor", ("label", label), ("enabled", enabled),
            ("actions", new O("DataStackActions", ("items", (actions ?? []).Cast<object?>().ToList()))),
            ("maskActions", m is { Count: > 0 } ? new O("DataStackActions", ("items", m.Cast<object?>().ToList())) : null),
            ("maskEnabled", m is { Count: > 0 }), ("perChannelBlending", (blend ?? []).Cast<object?>().ToList()));
    }

    /// <summary>A fill setting several channels, by channel flag.</summary>
    public static O MultiFill(params (long Flag, double[] Value)[] values) =>
        new("DataActionFill", ("sources", values.Select(v => (object?)new O("DataSourceUniform", ("channelTypes", (int)v.Flag),
            ("color", Col(v.Value)), ("opacity", 1.0))).ToList()));

    public static O Group(string label, IEnumerable<O> children, bool enabled = true) =>
        new("DataLayerGroup", ("label", label), ("enabled", enabled),
            ("subStack", new O("DataStackLayers", ("items", children.Cast<object?>().ToList()))));

    public static O Material(string name, ulong uid, int sizeLog2, long[] flags, IEnumerable<O> layers)
    {
        var stack = new O("DataMaterialStack",
            ("channels", flags.Select(f => (object?)new O("DataChannel", ("type", U64((ulong)f)), ("format", 0))).ToList()),
            ("stack", new O("DataStackLayers", ("items", layers.Cast<object?>().ToList()))));
        return new O("DataMaterial", ("sceneMaterialName", name), ("sceneMaterialUID", U64(uid)),
                     ("resolutionLog2", Ivec2(sizeLog2, sizeLog2)), ("stacks", new List<object?> { stack }), ("useUVTiles", false));
    }
}

/// <summary>A GLB with UV spheres, one material each (like trimesh's export of the robot).</summary>
static class GlbWriter
{
    public static void Spheres(string path, List<(string Name, float Radius, float[] Center)> spheres, int rings = 24, int segs = 48)
    {
        var bin = new List<byte>();
        var accessors = new List<string>();
        var views = new List<string>();
        var meshes = new List<string>();
        var materials = new List<string>();
        var nodes = new List<string>();
        void View(byte[] data, int target)
        {
            while (bin.Count % 4 != 0) bin.Add(0);
            views.Add($"{{\"buffer\":0,\"byteOffset\":{bin.Count},\"byteLength\":{data.Length},\"target\":{target}}}");
            bin.AddRange(data);
        }
        for (int s = 0; s < spheres.Count; s++)
        {
            var (name, r, c) = spheres[s];
            var pos = new List<float>();
            var uv = new List<float>();
            var idx = new List<uint>();
            for (int i = 0; i <= rings; i++)
            {
                double v = i / (double)rings, th = v * Math.PI;
                for (int j = 0; j <= segs; j++)
                {
                    double u = j / (double)segs, ph = u * 2 * Math.PI;
                    pos.Add((float)(r * Math.Sin(th) * Math.Cos(ph) + c[0]));
                    pos.Add((float)(r * Math.Cos(th) + c[1]));
                    pos.Add((float)(r * Math.Sin(th) * Math.Sin(ph) + c[2]));
                    uv.Add((float)u);
                    uv.Add((float)v);   // glTF's v points down: (1 - v) in OpenGL terms, flipped
                }
            }
            for (int i = 0; i < rings; i++)
                for (int j = 0; j < segs; j++)
                {
                    uint a = (uint)(i * (segs + 1) + j), b = a + (uint)segs + 1;
                    idx.AddRange([a, a + 1, b, a + 1, b + 1, b]);
                }
            var pb = new byte[pos.Count * 4]; Buffer.BlockCopy(pos.ToArray(), 0, pb, 0, pb.Length);
            var ub = new byte[uv.Count * 4]; Buffer.BlockCopy(uv.ToArray(), 0, ub, 0, ub.Length);
            var ib = new byte[idx.Count * 4]; Buffer.BlockCopy(idx.ToArray(), 0, ib, 0, ib.Length);
            var mn = new float[3]; var mx = new float[3];
            for (int k = 0; k < 3; k++) { mn[k] = float.MaxValue; mx[k] = float.MinValue; }
            for (int i = 0; i < pos.Count; i++) { mn[i % 3] = Math.Min(mn[i % 3], pos[i]); mx[i % 3] = Math.Max(mx[i % 3], pos[i]); }
            int a0 = accessors.Count;
            View(pb, 34962);
            accessors.Add($"{{\"bufferView\":{views.Count - 1},\"componentType\":5126,\"count\":{pos.Count / 3},\"type\":\"VEC3\",\"min\":[{string.Join(",", mn.Select(x => x.ToString("R", System.Globalization.CultureInfo.InvariantCulture)))}],\"max\":[{string.Join(",", mx.Select(x => x.ToString("R", System.Globalization.CultureInfo.InvariantCulture)))}]}}");
            View(ub, 34962);
            accessors.Add($"{{\"bufferView\":{views.Count - 1},\"componentType\":5126,\"count\":{uv.Count / 2},\"type\":\"VEC2\"}}");
            View(ib, 34963);
            accessors.Add($"{{\"bufferView\":{views.Count - 1},\"componentType\":5125,\"count\":{idx.Count},\"type\":\"SCALAR\"}}");
            materials.Add($"{{\"name\":\"{name}\"}}");
            meshes.Add($"{{\"name\":\"{name}\",\"primitives\":[{{\"attributes\":{{\"POSITION\":{a0},\"TEXCOORD_0\":{a0 + 1}}},\"indices\":{a0 + 2},\"material\":{s}}}]}}");
            nodes.Add($"{{\"name\":\"{name}\",\"mesh\":{s}}}");
        }
        while (bin.Count % 4 != 0) bin.Add(0);
        var json = $"{{\"asset\":{{\"version\":\"2.0\"}},\"scene\":0,\"scenes\":[{{\"nodes\":[{string.Join(",", Enumerable.Range(0, nodes.Count))}]}}]," +
                   $"\"nodes\":[{string.Join(",", nodes)}],\"meshes\":[{string.Join(",", meshes)}],\"materials\":[{string.Join(",", materials)}]," +
                   $"\"accessors\":[{string.Join(",", accessors)}],\"bufferViews\":[{string.Join(",", views)}],\"buffers\":[{{\"byteLength\":{bin.Count}}}]}}";
        var jb = Encoding.UTF8.GetBytes(json).ToList();
        while (jb.Count % 4 != 0) jb.Add((byte)' ');
        var o = new List<byte>();
        void U32(uint v) { var t = new byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(t, v); o.AddRange(t); }
        U32(0x46546C67); U32(2); U32((uint)(12 + 8 + jb.Count + 8 + bin.Count));
        U32((uint)jb.Count); U32(0x4E4F534A); o.AddRange(jb);
        U32((uint)bin.Count); U32(0x004E4942); o.AddRange(bin);
        File.WriteAllBytes(path, [.. o]);
    }
}
