namespace PawBridge.Spp;

/// <summary>LZ4 block format (no frame), as Painter's texture cache stores it.</summary>
public static class Lz4
{
    public static byte[] Decompress(ReadOnlySpan<byte> src, int outputSize)
    {
        var dst = new byte[outputSize];
        int s = 0, d = 0;
        while (s < src.Length)
        {
            int token = src[s++];
            int lit = token >> 4;
            if (lit == 15)
            {
                int b;
                do { b = src[s++]; lit += b; } while (b == 255);
            }
            if (d + lit > dst.Length || s + lit > src.Length)
                throw new InvalidDataException("LZ4 data is damaged (literals run past the end)");
            src.Slice(s, lit).CopyTo(dst.AsSpan(d));
            s += lit;
            d += lit;
            if (s >= src.Length) break;          // the last sequence has literals only
            int offset = src[s] | src[s + 1] << 8;
            s += 2;
            if (offset == 0 || offset > d) throw new InvalidDataException("LZ4 data is damaged (bad match offset)");
            int len = token & 15;
            if (len == 15)
            {
                int b;
                do { b = src[s++]; len += b; } while (b == 255);
            }
            len += 4;
            if (d + len > dst.Length) throw new InvalidDataException("LZ4 data is damaged (match runs past the end)");
            int from = d - offset;
            if (offset >= len)
                dst.AsSpan(from, len).CopyTo(dst.AsSpan(d));
            else
                for (int i = 0; i < len; i++) dst[d + i] = dst[from + i];   // overlapping copy
            d += len;
        }
        if (d != outputSize) throw new InvalidDataException($"LZ4 data gave {d} bytes, expected {outputSize}");
        return dst;
    }

    /// <summary>A valid LZ4 block holding the data as literals only (for test files).</summary>
    public static byte[] StoreLiterals(ReadOnlySpan<byte> data)
    {
        using var ms = new MemoryStream();
        int n = data.Length;
        ms.WriteByte((byte)(Math.Min(n, 15) << 4));
        if (n >= 15)
        {
            int rest = n - 15;
            while (rest >= 255) { ms.WriteByte(255); rest -= 255; }
            ms.WriteByte((byte)rest);
        }
        ms.Write(data);
        return ms.ToArray();
    }
}
