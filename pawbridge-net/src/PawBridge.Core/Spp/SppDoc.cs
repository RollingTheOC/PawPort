using System.Buffers.Binary;
using System.Text;

namespace PawBridge.Spp;

/// <summary>A decoded Data* object: its class name and fields in file order. Values are
/// null, Obj, List&lt;object?&gt;, string, bool, long (ints), ulong (u64), UInt128 (bit
/// sets), double (floats), double[] (float vectors and matrices) or long[] (ivec2).</summary>
public sealed class Obj(string cls)
{
    public string Cls = cls;
    public readonly List<KeyValuePair<string, object?>> Fields = [];

    public object? this[string key]
    {
        get
        {
            foreach (var kv in Fields) if (kv.Key == key) return kv.Value;
            return null;
        }
        set
        {
            for (int i = 0; i < Fields.Count; i++)
                if (Fields[i].Key == key) { Fields[i] = new(key, value); return; }
            Fields.Add(new(key, value));
        }
    }

    public bool Has(string key) => Fields.Any(kv => kv.Key == key);
    public IEnumerable<string> Keys => Fields.Select(kv => kv.Key);
    public Obj? GetObj(string key) => this[key] as Obj;
    public List<object?> GetList(string key) => this[key] as List<object?> ?? [];
    public string? GetString(string key) => this[key] as string;

    public bool GetBool(string key, bool fallback)
    {
        var v = this[key];
        return v switch { null => fallback, bool b => b, long l => l != 0, ulong u => u != 0, double d => d != 0, _ => fallback };
    }

    public double GetDouble(string key, double fallback) => this[key] switch
    {
        double d => d, long l => l, ulong u => u, bool b => b ? 1 : 0, _ => fallback,
    };

    public long? GetLong(string key) => this[key] switch
    {
        long l => l, ulong u => (long)u, bool b => b ? 1 : 0, double d => (long)d, _ => null,
    };

    /// <summary>A channel bit set (channelTypes): 0 when missing.</summary>
    public UInt128 GetMask(string key) => Mask(this[key]);

    public static UInt128 Mask(object? v) => v switch
    {
        UInt128 m => m, ulong u => u, long l => l >= 0 ? (UInt128)(ulong)l : unchecked((UInt128)(Int128)l), bool b => b ? 1u : 0u, _ => 0,
    };

    public double[]? GetDoubles(string key) => this[key] switch
    {
        double[] a => a, long[] l => l.Select(x => (double)x).ToArray(), double d => [d], _ => null,
    };

    public override string ToString() => $"<{Cls} {Fields.Count} fields>";
}

public class SppDocException(string message) : Exception(message);

/// <summary>Parser for Substance Painter's tagged binary documents (magic dd2f7c1b), as
/// found in .spp files (paint/document.bin and friends). Painter has written two layouts
/// (docs/SPP_FORMAT.md): format 0, where every field carries its name and type byte and
/// objects a null flag, and format 1 (newer Painter), where each class's field list is
/// written once and then referred to by index, and values follow without tags.</summary>
public sealed class SppDocParser(byte[] data)
{
    public static readonly byte[] Magic = [0xdd, 0x2f, 0x7c, 0x1b];

    readonly byte[] d = data;
    public int P;
    public (uint Format, uint Version) Version;
    public readonly List<string> Warnings = [];
    readonly List<(string Cls, (string Key, uint Type)[] Fields)> schemas = [];
    public int SchemaCount;
    public IReadOnlyList<(string Cls, (string Key, uint Type)[] Fields)> Schemas => schemas;

    byte U8() => d[P++];
    ushort U16() { var v = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(P)); P += 2; return v; }
    uint U32() { var v = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(P)); P += 4; return v; }
    int I32() { var v = BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(P)); P += 4; return v; }
    float F32() { var v = BinaryPrimitives.ReadSingleLittleEndian(d.AsSpan(P)); P += 4; return v; }

    string Name()
    {
        int n = (int)U32();
        if (n < 0 || P + n > d.Length) throw new SppDocException($"string runs past the end at {P}");
        var s = Encoding.UTF8.GetString(d, P, n);
        P += n;
        return s;
    }

    void Warn(string msg) => Warnings.Add(msg);

    public object? ParseFile()
    {
        if (d.Length < 12 || !d.AsSpan(0, 4).SequenceEqual(Magic))
            throw new SppDocException("not a Painter document");
        P = 4;
        Version = (U32(), U32());
        try
        {
            return Version.Format switch
            {
                0 => Value0(U8()),
                1 => V1File(),
                _ => throw new SppDocException($"unknown Painter document format {Version.Format} (version {Version.Version})"),
            };
        }
        catch (Exception e) when (e is ArgumentOutOfRangeException or IndexOutOfRangeException or ArgumentException)
        {
            throw new SppDocException($"the document ends early or is damaged (at byte {P}): {e.Message}");
        }
    }

    // ---- fixed-size values shared by both formats (sizes differ for 0x09 and 0x15)
    object Fixed(uint t, bool v1)
    {
        switch (t)
        {
            case 0x01: return (double)F32();
            case 0x02: return new[] { (double)F32(), F32() };
            case 0x03: return new[] { (double)F32(), F32(), F32() };
            case 0x04: return new[] { (double)F32(), F32(), F32(), F32() };
            case 0x05: return (long)I32();
            case 0x06: return new long[] { I32(), I32() };
            case 0x09:
            case 0x15:
                if (v1) return (long)I32();
                { var v = BinaryPrimitives.ReadInt64LittleEndian(d.AsSpan(P)); P += 8; return v; }
            case 0x0a: return U8() != 0;
            case 0x0b: return (long)U32();
            case 0x0c:
            case 0x0f:
                { var v = BinaryPrimitives.ReadUInt64LittleEndian(d.AsSpan(P)); P += 8; return v; }
            case 0x0d: return Enumerable.Range(0, 9).Select(_ => (double)F32()).ToArray();
            case 0x0e: return Enumerable.Range(0, 16).Select(_ => (double)F32()).ToArray();
            case 0x16 when v1:
                { var v = BinaryPrimitives.ReadUInt128LittleEndian(d.AsSpan(P)); P += 16; return v; }
            default: throw new SppDocException($"type 0x{t:x2} at {P}");
        }
    }

    // ---- format 0: tagged values
    object? Value0(uint t)
    {
        if (t is 0x12 or 0x14) return Obj0();
        if (t is 0x11 or 0x13)
        {
            int end = (int)U32();
            int n = (int)U32();
            var list = new List<object?>(Math.Min(n, 1 << 16));
            for (int i = 0; i < n; i++) list.Add(Value0(U8()));
            if (P != end)
            {
                Warn($"list ended at {P}, header says {end}");
                P = end;
            }
            return list;
        }
        if (t == 0x10) return Name();
        return Fixed(t, false);
    }

    Obj? Obj0()
    {
        int flag = U8();
        if (flag == 0xFF) return null;
        int end = (int)U32();
        var o = new Obj(Name());
        int n = U16();
        for (int i = 0; i < n; i++)
        {
            var key = Name();
            o.Fields.Add(new(key, Value0(U8())));
        }
        if (P != end)
        {
            Warn($"{o.Cls} ended at {P}, header says {end}");
            P = end;
        }
        return o;
    }

    // ---- format 1
    // Header after the version: u32 root type, u32 number of class schemas. Object: u32
    // absolute end offset (0 = null), u32 schema index (0xFFFFFFFF: a new schema follows,
    // class name + u32 count + (name, u32 type) fields, numbered in the order they appear),
    // then each field's value, untagged. A 0x13 list is u32 count + objects; a 0x11 list is
    // u32 count, then (when not empty) one schema for all items and each item's values.
    // int64 (0x09) values shrank to 4 bytes; 0x16 is a 128-bit bit set (channel masks,
    // which were 0x0c u64 in format 0). Enums (0x15) haven't been seen in format 1;
    // they're read like 0x09, and the end offsets catch it if that's wrong.
    object? V1File()
    {
        uint root = U32();
        SchemaCount = (int)U32();
        return V1Value(root);
    }

    (string Cls, (string Key, uint Type)[] Fields) V1Schema()
    {
        uint i = U32();
        if (i == 0xFFFFFFFF)
        {
            var cls = Name();
            int n = (int)U32();
            var fields = new (string, uint)[n];
            for (int k = 0; k < n; k++)
            {
                var key = Name();
                fields[k] = (key, U32());
            }
            schemas.Add((cls, fields));
            return schemas[^1];
        }
        if (i >= schemas.Count) throw new SppDocException($"schema {i} used before it is defined, at {P - 4}");
        return schemas[(int)i];
    }

    Obj V1Fields((string Cls, (string Key, uint Type)[] Fields) schema)
    {
        var o = new Obj(schema.Cls);
        o.Fields.Capacity = schema.Fields.Length;
        foreach (var (key, t) in schema.Fields)
            o.Fields.Add(new(key, V1Value(t)));
        return o;
    }

    Obj? V1Obj()
    {
        int end = (int)U32();
        if (end == 0) return null;
        var o = V1Fields(V1Schema());
        if (P != end)
        {
            Warn($"{o.Cls} ended at {P}, header says {end}");
            P = end;
        }
        return o;
    }

    object? V1Value(uint t)
    {
        switch (t)
        {
            case 0x12:
            case 0x14:
                return V1Obj();
            case 0x13:
            {
                int n = (int)U32();
                var list = new List<object?>(Math.Min(n, 1 << 16));
                for (int i = 0; i < n; i++) list.Add(V1Obj());
                return list;
            }
            case 0x11:
            {
                int n = (int)U32();
                var list = new List<object?>(Math.Min(n, 1 << 16));
                if (n == 0) return list;
                var schema = V1Schema();
                for (int i = 0; i < n; i++) list.Add(V1Fields(schema));
                return list;
            }
            case 0x10:
                return Name();
            default:
                return Fixed(t, true);
        }
    }
}
