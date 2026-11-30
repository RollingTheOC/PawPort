using System.Buffers.Binary;
using System.Text;

namespace PawBridge.Spp;

/// <summary>Reader for Qt QDataStream-serialized QVariant values (Qt 5 type ids), big-endian.</summary>
public sealed class QdsReader(byte[] data, int pos = 0)
{
    readonly byte[] d = data;
    public int P = pos;

    public byte U8() => d[P++];
    public uint U32() { var v = BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(P)); P += 4; return v; }
    public int I32() { var v = BinaryPrimitives.ReadInt32BigEndian(d.AsSpan(P)); P += 4; return v; }
    public ulong U64() { var v = BinaryPrimitives.ReadUInt64BigEndian(d.AsSpan(P)); P += 8; return v; }
    public long I64() { var v = BinaryPrimitives.ReadInt64BigEndian(d.AsSpan(P)); P += 8; return v; }
    public double F64() { var v = BinaryPrimitives.ReadDoubleBigEndian(d.AsSpan(P)); P += 8; return v; }
    public float F32() { var v = BinaryPrimitives.ReadSingleBigEndian(d.AsSpan(P)); P += 4; return v; }

    public string? QString()
    {
        uint n = U32();
        if (n == 0xFFFFFFFF) return null;
        var s = Encoding.BigEndianUnicode.GetString(d, P, (int)n);
        P += (int)n;
        return s;
    }

    public byte[]? QBytes()
    {
        uint n = U32();
        if (n == 0xFFFFFFFF) return null;
        var b = d.AsSpan(P, (int)n).ToArray();
        P += (int)n;
        return b;
    }

    public object? Variant()
    {
        uint t = U32();
        U8(); // is-null flag
        return Value(t);
    }

    public object? Value(uint t) => t switch
    {
        0 => null,
        1 => U8() != 0,
        2 => (long)I32(),
        3 => (long)U32(),
        4 => I64(),
        5 => (long)U64(),
        6 => F64(),
        38 => (double)F32(),
        8 or 28 => VMap(),
        9 => Enumerable.Range(0, (int)U32()).Select(_ => Variant()).ToList(),
        10 => QString(),
        11 => Enumerable.Range(0, (int)U32()).Select(_ => (object?)QString()).ToList(),
        12 => QBytes(),
        _ => throw new InvalidDataException($"unknown QVariant type {t} at {P}"),
    };

    public Dictionary<string, object?> VMap()
    {
        var m = new Dictionary<string, object?>();
        uint n = U32();
        for (uint i = 0; i < n; i++)
        {
            var k = QString() ?? "";
            m[k] = Variant();
        }
        return m;
    }
}
