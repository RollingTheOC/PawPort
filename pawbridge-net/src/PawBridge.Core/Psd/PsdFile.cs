using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace PawBridge.Psd;

public class PsdException(string message) : Exception(message);

/// <summary>A layer mask: its rectangle, the value outside it, and its pixels (lazily).</summary>
public sealed class PsdMask
{
    public int Left, Top, Right, Bottom;
    public byte BackgroundColor;
    public bool Disabled;
    internal PsdLayer Owner = null!;
    internal int ChannelId = -2;
    public int Width => Math.Max(0, Right - Left);
    public int Height => Math.Max(0, Bottom - Top);

    /// <summary>The mask's pixels as gray 0..1, or null when it has none.</summary>
    public ImageF? Pixels()
    {
        if (Width == 0 || Height == 0) return null;
        var ch = Owner.ReadChannel(ChannelId, Width, Height);
        return ch == null ? null : new ImageF(Width, Height, 1, ch);
    }
}

public abstract class PsdNode
{
    public string Name = "";
    public bool Visible = true;
    public byte Opacity = 255;
    public string BlendKey = "norm";
    public PsdMask? Mask;
    public abstract bool IsGroup { get; }
    public bool HasMask => Mask != null;

    /// <summary>psd-tools' blend mode name: "normal", "multiply", "pass_through", ...</summary>
    public string BlendName => PsdFile.BlendNames.GetValueOrDefault(BlendKey, BlendKey.Trim().ToLowerInvariant());
}

public sealed class PsdGroup : PsdNode
{
    public readonly List<PsdNode> Children = [];     // bottom to top
    public override bool IsGroup => true;
}

public sealed class PsdLayer : PsdNode
{
    public int Left, Top, Right, Bottom;
    public string Kind = "pixel";
    internal PsdFile File = null!;
    internal readonly List<(short Id, long Offset, long Length)> ChannelData = [];
    public override bool IsGroup => false;
    public int Width => Math.Max(0, Right - Left);
    public int Height => Math.Max(0, Bottom - Top);

    /// <summary>Colour channels plus alpha (when the layer has one), 0..1, like psd-tools'
    /// numpy(); null when the layer has no pixels.</summary>
    public ImageF? Pixels()
    {
        int w = Width, h = Height;
        if (w == 0 || h == 0) return null;
        int nc = File.ColorChannels;
        bool alpha = ChannelData.Any(c => c.Id == -1);
        int C = nc + (alpha ? 1 : 0);
        var img = new ImageF(w, h, C);
        for (int c = 0; c < C; c++)
        {
            short id = (short)(c < nc ? c : -1);
            var data = ReadChannel(id, w, h);
            if (data == null) continue;
            for (int i = 0; i < w * h; i++) img.Data[(long)i * C + c] = data[i];
        }
        return img;
    }

    internal float[]? ReadChannel(int id, int w, int h)
    {
        foreach (var (cid, off, len) in ChannelData)
            if (cid == id) return File.DecodeChannel(off, len, w, h);
        return null;
    }
}

/// <summary>A Photoshop document (PSD or PSB): its size, depth and layer tree. Pixels are
/// read when asked for.</summary>
public sealed class PsdFile
{
    public int Width, Height, Depth, ColorMode, ChannelCount;
    public bool IsPsb;
    public readonly PsdGroup Root = new() { Name = "" };
    readonly byte[] data;

    public int ColorChannels => ColorMode switch { 1 => 1, 3 => 3, 8 => 1, _ => 3 };
    public bool IsGray => ColorMode is 1 or 8;

    public static readonly Dictionary<string, string> BlendNames = new()
    {
        ["pass"] = "pass_through", ["norm"] = "normal", ["diss"] = "dissolve", ["dark"] = "darken",
        ["mul "] = "multiply", ["idiv"] = "color_burn", ["lbrn"] = "linear_burn", ["dkCl"] = "darker_color",
        ["lite"] = "lighten", ["scrn"] = "screen", ["div "] = "color_dodge", ["lddg"] = "linear_dodge",
        ["lgCl"] = "lighter_color", ["over"] = "overlay", ["sLit"] = "soft_light", ["hLit"] = "hard_light",
        ["vLit"] = "vivid_light", ["lLit"] = "linear_light", ["pLit"] = "pin_light", ["hMix"] = "hard_mix",
        ["diff"] = "difference", ["smud"] = "exclusion", ["fsub"] = "subtract", ["fdiv"] = "divide",
        ["hue "] = "hue", ["sat "] = "saturation", ["colr"] = "color", ["lum "] = "luminosity",
    };

    static readonly HashSet<string> AdjustmentKeys =
        ["brit", "levl", "curv", "expA", "vibA", "hue ", "hue2", "blnc", "blwh", "phfl", "mixr", "clrL", "nvrt", "post", "thrs", "grdm", "selc"];
    static readonly HashSet<string> LongLengthKeys =
        ["LMsk", "Lr16", "Lr32", "Layr", "Mt16", "Mt32", "Mtrn", "Alph", "FMsk", "lnk2", "FEid", "FXid", "PxSD"];

    PsdFile(byte[] d) { data = d; }

    public static PsdFile Open(string path) => Parse(System.IO.File.ReadAllBytes(path));

    public static PsdFile Parse(byte[] d)
    {
        var f = new PsdFile(d);
        f.Read();
        return f;
    }

    // ---- primitive reads (big-endian)
    int p;
    ushort U16() { var v = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(p)); p += 2; return v; }
    short I16() { var v = BinaryPrimitives.ReadInt16BigEndian(data.AsSpan(p)); p += 2; return v; }
    uint U32() { var v = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(p)); p += 4; return v; }
    int I32() { var v = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(p)); p += 4; return v; }
    long Len() => IsPsb ? (long)ReadU64() : U32();
    ulong ReadU64() { var v = BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(p)); p += 8; return v; }
    string Sig() { var s = Encoding.ASCII.GetString(data, p, 4); p += 4; return s; }

    void Read()
    {
        if (data.Length < 26 || Encoding.ASCII.GetString(data, 0, 4) != "8BPS")
            throw new PsdException("not a Photoshop file");
        p = 4;
        int version = U16();
        if (version is not (1 or 2)) throw new PsdException($"unknown Photoshop file version {version}");
        IsPsb = version == 2;
        p += 6;
        ChannelCount = U16();
        Height = I32();
        Width = I32();
        Depth = U16();
        ColorMode = U16();
        if (Depth is not (8 or 16 or 32)) throw new PsdException($"{Depth}-bit images aren't supported");
        if (ColorMode is not (1 or 3 or 8))
            throw new PsdException(ColorMode == 4 ? "CMYK images aren't supported; export RGB" : $"colour mode {ColorMode} isn't supported");
        { var n = U32(); p += (int)n; }   // colour mode data
        { var n = U32(); p += (int)n; }   // image resources
        long lmLen = Len();
        long lmEnd = p + lmLen;
        if (lmLen == 0) return;
        long liLen = Len();
        long liEnd = p + liLen;
        bool found = false;
        if (liLen > 0)
        {
            ReadLayerInfo(liEnd);
            found = true;
        }
        p = (int)liEnd;
        // global layer mask info
        if (p + 4 <= lmEnd)
        {
            uint gl = U32();
            p += (int)gl;
        }
        // document-level tagged blocks: 16- and 32-bit files keep their layers in Lr16 / Lr32
        while (!found && p + 12 <= lmEnd)
        {
            var sig = Sig();
            if (sig is not ("8BIM" or "8B64")) break;
            var key = Sig();
            long len = IsPsb && LongLengthKeys.Contains(key) ? (long)ReadU64() : U32();
            long end = p + len;
            if (key is "Lr16" or "Lr32" or "Layr")
            {
                ReadLayerInfo(end, lengthKnown: true);
                found = true;
            }
            p = (int)end;
            if ((p & 1) != 0 && !found) p++;
        }
    }

    void ReadLayerInfo(long end, bool lengthKnown = false)
    {
        _ = lengthKnown;
        int count = Math.Abs(I16());
        var layers = new List<(PsdLayer Layer, int Divider, string? DividerKey)>();
        for (int i = 0; i < count; i++) layers.Add(ReadRecord());
        // channel image data, in record order
        foreach (var (layer, _, _) in layers)
        {
            for (int c = 0; c < layer.ChannelData.Count; c++)
            {
                var (id, _, len) = layer.ChannelData[c];
                layer.ChannelData[c] = (id, p, len);
                p += (int)len;
            }
        }
        // records are bottom first; folders are a divider (3), their layers, then the folder (1, 2)
        var stack = new Stack<PsdGroup>();
        stack.Push(Root);
        foreach (var (layer, div, dkey) in layers)
        {
            if (div == 3)
            {
                stack.Push(new PsdGroup());
                continue;
            }
            if (div is 1 or 2)
            {
                var g = stack.Count > 1 ? stack.Pop() : new PsdGroup();
                g.Name = layer.Name;
                g.Visible = layer.Visible;
                g.Opacity = layer.Opacity;
                g.BlendKey = dkey ?? layer.BlendKey;
                g.Mask = layer.Mask;
                stack.Peek().Children.Add(g);
                continue;
            }
            stack.Peek().Children.Add(layer);
        }
        while (stack.Count > 1)   // unbalanced dividers: keep what was read
        {
            var g = stack.Pop();
            stack.Peek().Children.AddRange(g.Children);
        }
    }

    (PsdLayer, int, string?) ReadRecord()
    {
        var L = new PsdLayer { File = this };
        L.Top = I32(); L.Left = I32(); L.Bottom = I32(); L.Right = I32();
        int nch = U16();
        for (int c = 0; c < nch; c++)
        {
            short id = I16();
            long len = Len();
            L.ChannelData.Add((id, 0, len));
        }
        if (Sig() != "8BIM") throw new PsdException("damaged layer record");
        L.BlendKey = Sig();
        L.Opacity = data[p++];
        p++;                               // clipping
        byte flags = data[p++];
        L.Visible = (flags & 0x02) == 0;
        p++;                               // filler
        long extraLen = U32();
        long extraEnd = p + extraLen;
        // mask data
        long mlen = U32();
        long mend = p + mlen;
        if (mlen >= 20)
        {
            var m = new PsdMask { Owner = L };
            m.Top = I32(); m.Left = I32(); m.Bottom = I32(); m.Right = I32();
            m.BackgroundColor = data[p++];
            byte mflags = data[p++];
            m.Disabled = (mflags & 0x02) != 0;
            L.Mask = m;
        }
        p = (int)mend;
        { var n = U32(); p += (int)n; }   // blending ranges
        int nlen = data[p];
        string name = Encoding.Latin1.GetString(data, p + 1, nlen);
        p += (nlen + 1 + 3) & ~3;          // padded to a multiple of 4
        int divider = 0;
        string? dividerKey = null;
        var keys = new HashSet<string>();
        while (p + 12 <= extraEnd)
        {
            var sig = Sig();
            if (sig is not ("8BIM" or "8B64")) break;
            var key = Sig();
            long len = IsPsb && LongLengthKeys.Contains(key) ? (long)ReadU64() : U32();
            long bend = p + len;
            keys.Add(key);
            if (key == "luni" && len >= 4)
            {
                int n = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(p));
                if (4 + n * 2 <= len)
                    name = Encoding.BigEndianUnicode.GetString(data, p + 4, n * 2).TrimEnd('\0');
            }
            else if ((key == "lsct" || key == "lsdk") && len >= 4)
            {
                divider = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(p));
                if (len >= 12 && Encoding.ASCII.GetString(data, p + 4, 4) == "8BIM")
                    dividerKey = Encoding.ASCII.GetString(data, p + 8, 4);
            }
            p = (int)bend;
        }
        p = (int)extraEnd;
        L.Name = name;
        if (keys.Contains("TySh") || keys.Contains("tySh")) L.Kind = "type";
        else if (keys.Contains("PlLd") || keys.Contains("SoLd") || keys.Contains("plLd") || keys.Contains("SoLE")) L.Kind = "smartobject";
        else if (keys.Contains("vmsk") || keys.Contains("vsms")) L.Kind = "shape";
        else if (keys.Contains("SoCo")) L.Kind = "solidcolorfill";
        else if (keys.Contains("GdFl")) L.Kind = "gradientfill";
        else if (keys.Contains("PtFl")) L.Kind = "patternfill";
        else if (keys.Overlaps(AdjustmentKeys)) L.Kind = "adjustment";
        if (L.Mask != null) L.Mask.ChannelId = L.ChannelData.Any(c => c.Id == -2) ? -2 : -3;
        return (L, divider, dividerKey);
    }

    /// <summary>One channel's samples (0..1) from its compressed data.</summary>
    internal float[]? DecodeChannel(long offset, long length, int w, int h)
    {
        if (length < 2) return null;
        int at = (int)offset;
        int comp = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(at));
        int bps = Depth / 8;
        int rowBytes = w * bps;
        byte[] raw;
        int body = at + 2;
        switch (comp)
        {
            case 0:
                raw = data.AsSpan(body, Math.Min((int)length - 2, rowBytes * h)).ToArray();
                break;
            case 1:
            {
                raw = new byte[rowBytes * h];
                int countSize = IsPsb ? 4 : 2;
                int q = body + h * countSize;
                for (int y = 0; y < h; y++)
                {
                    int n = countSize == 2 ? BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(body + y * 2))
                                           : (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(body + y * 4));
                    UnpackBits(data, q, n, raw, y * rowBytes, rowBytes);
                    q += n;
                }
                break;
            }
            case 2:
            case 3:
            {
                using var ms = new MemoryStream(data, body, (int)length - 2);
                using var z = new ZLibStream(ms, CompressionMode.Decompress);
                raw = new byte[rowBytes * h];
                z.ReadExactly(raw);
                if (comp == 3) Unpredict(raw, w, h, bps);
                break;
            }
            default:
                throw new PsdException($"unknown channel compression {comp}");
        }
        var outArr = new float[w * h];
        int count = Math.Min(w * h, raw.Length / bps);
        for (int i = 0; i < count; i++)
            outArr[i] = bps switch
            {
                1 => raw[i] / 255f,
                2 => BinaryPrimitives.ReadUInt16BigEndian(raw.AsSpan(i * 2)) / 65535f,
                _ => BinaryPrimitives.ReadSingleBigEndian(raw.AsSpan(i * 4)),
            };
        return outArr;
    }

    static void UnpackBits(byte[] src, int at, int n, byte[] dst, int dstAt, int dstLen)
    {
        int s = at, end = at + n, d = dstAt, dend = dstAt + dstLen;
        while (s < end && d < dend)
        {
            int c = (sbyte)src[s++];
            if (c >= 0)
            {
                int k = Math.Min(c + 1, dend - d);
                Array.Copy(src, s, dst, d, k);
                s += c + 1;
                d += k;
            }
            else if (c != -128)
            {
                byte v = src[s++];
                int k = Math.Min(1 - c, dend - d);
                Array.Fill(dst, v, d, k);
                d += k;
            }
        }
    }

    /// <summary>Undoes "ZIP with prediction": per-row deltas (16-bit: of big-endian values;
    /// 32-bit: of bytes, with the bytes of each row stored plane by plane).</summary>
    static void Unpredict(byte[] raw, int w, int h, int bps)
    {
        for (int y = 0; y < h; y++)
        {
            int row = y * w * bps;
            if (bps == 1)
                for (int x = 1; x < w; x++) raw[row + x] += raw[row + x - 1];
            else if (bps == 2)
            {
                for (int x = 1; x < w; x++)
                {
                    ushort prev = BinaryPrimitives.ReadUInt16BigEndian(raw.AsSpan(row + (x - 1) * 2));
                    ushort cur = BinaryPrimitives.ReadUInt16BigEndian(raw.AsSpan(row + x * 2));
                    BinaryPrimitives.WriteUInt16BigEndian(raw.AsSpan(row + x * 2), (ushort)(cur + prev));
                }
            }
            else
            {
                int n = w * 4;
                for (int i = 1; i < n; i++) raw[row + i] += raw[row + i - 1];
                var tmp = new byte[n];
                for (int x = 0; x < w; x++)
                    for (int b = 0; b < 4; b++) tmp[x * 4 + b] = raw[row + b * w + x];
                Array.Copy(tmp, 0, raw, row, n);
            }
        }
    }
}
