using System.Buffers.Binary;
using System.IO.Compression;

namespace PawBridge;

/// <summary>PNG files: 8- and 16-bit gray, RGB and RGBA, written and read without
/// any image library.</summary>
public static class Png
{
    static readonly byte[] Signature = [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>8-bit PNG of an image in 0..1: 1 channel is gray, 3 RGB, 4 RGBA.</summary>
    public static void Write8(string path, ImageF img)
    {
        int c = img.Channels;
        if (c == 2) throw new ArgumentException("gray+alpha isn't written");
        var raw = new byte[img.Height * (1 + img.Width * c)];
        Parallel.For(0, img.Height, y =>
        {
            int o = y * (1 + img.Width * c);
            raw[o] = 0;
            int src = y * img.Width * c;
            for (int i = 0; i < img.Width * c; i++)
                raw[o + 1 + i] = ColorSpace.ToByte(img.Data[src + i]);
        });
        Write(path, img.Width, img.Height, 8, c == 1 ? 0 : c == 3 ? 2 : 6, raw, CompressionLevel.Optimal);
    }

    /// <summary>16-bit PNG of an image in 0..1: 1 channel is gray, 4 RGBA.</summary>
    public static void Write16(string path, ImageF img, CompressionLevel level = CompressionLevel.Optimal)
    {
        int c = img.Channels;
        if (c != 1 && c != 4) throw new ArgumentException("16-bit PNGs are written gray or RGBA");
        int stride = 1 + img.Width * c * 2;
        var raw = new byte[img.Height * stride];
        Parallel.For(0, img.Height, y =>
        {
            int o = y * stride;
            int src = y * img.Width * c;
            for (int i = 0; i < img.Width * c; i++)
            {
                BinaryPrimitives.WriteUInt16BigEndian(raw.AsSpan(o + 1 + i * 2), ColorSpace.ToUShort(img.Data[src + i]));
            }
        });
        Write(path, img.Width, img.Height, 16, c == 1 ? 0 : 6, raw, level);
    }

    static void Write(string path, int w, int h, int depth, int colorType, byte[] raw, CompressionLevel level)
    {
        using var f = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16);
        f.Write(Signature);
        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr, w);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), h);
        ihdr[8] = (byte)depth;
        ihdr[9] = (byte)colorType;
        Chunk(f, "IHDR", ihdr);
        // The compressed data goes out in IDAT chunks of up to 1 MB as it's made, so a 4K
        // image never needs a second full-size buffer.
        using (var idat = new IdatStream(f))
        using (var z = new ZLibStream(idat, level, leaveOpen: true))
            z.Write(raw);
        Chunk(f, "IEND", []);
    }

    sealed class IdatStream(Stream f) : Stream
    {
        readonly byte[] buf = new byte[1 << 20];
        int n;
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> data)
        {
            while (data.Length > 0)
            {
                int k = Math.Min(data.Length, buf.Length - n);
                data[..k].CopyTo(buf.AsSpan(n));
                n += k;
                data = data[k..];
                if (n == buf.Length) Emit();
            }
        }

        void Emit()
        {
            if (n == 0) return;
            Chunk(f, "IDAT", buf.AsSpan(0, n));
            n = 0;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) Emit();
            base.Dispose(disposing);
        }
    }

    static void Chunk(Stream f, string tag, ReadOnlySpan<byte> payload)
    {
        Span<byte> b4 = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(b4, payload.Length);
        f.Write(b4);
        var t = System.Text.Encoding.ASCII.GetBytes(tag);
        f.Write(t);
        f.Write(payload);
        BinaryPrimitives.WriteUInt32BigEndian(b4, ChunkCrc(t, payload));
        f.Write(b4);
    }

    static readonly uint[] CrcTable = MakeCrcTable();

    static uint[] MakeCrcTable()
    {
        var t = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            t[n] = c;
        }
        return t;
    }

    static uint Update(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (var b in data) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc;
    }

    /// <summary>The PNG CRC of a chunk's tag and payload.</summary>
    public static uint ChunkCrc(ReadOnlySpan<byte> tag, ReadOnlySpan<byte> payload) =>
        Update(Update(0xFFFFFFFF, tag), payload) ^ 0xFFFFFFFF;

    /// <summary>A decoded PNG: values in 0..1, channels as stored (1 gray, 2 gray+alpha, 3, 4).</summary>
    public static (ImageF image, int depth) Read(string path) => Read(File.ReadAllBytes(path));

    public static (ImageF image, int depth) Read(byte[] data)
    {
        if (data.Length < 8 || !data.AsSpan(0, 8).SequenceEqual(Signature))
            throw new InvalidDataException("not a PNG file");
        int p = 8, w = 0, h = 0, depth = 0, ctype = 0, interlace = 0;
        byte[]? palette = null;
        using var idat = new MemoryStream();
        while (p + 8 <= data.Length)
        {
            int n = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(p));
            string tag = System.Text.Encoding.ASCII.GetString(data, p + 4, 4);
            var payload = data.AsSpan(p + 8, n);
            if (tag == "IHDR")
            {
                w = BinaryPrimitives.ReadInt32BigEndian(payload);
                h = BinaryPrimitives.ReadInt32BigEndian(payload[4..]);
                depth = payload[8];
                ctype = payload[9];
                interlace = payload[12];
            }
            else if (tag == "PLTE") palette = payload.ToArray();
            else if (tag == "IDAT") idat.Write(payload);
            else if (tag == "IEND") break;
            p += 12 + n;
        }
        if (interlace != 0) throw new NotSupportedException("interlaced PNGs aren't supported");
        int comps = ctype switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, 6 => 4, _ => throw new NotSupportedException("PNG colour type " + ctype) };
        if (depth != 8 && depth != 16 && !(ctype == 3 && depth <= 8))
            throw new NotSupportedException("PNG bit depth " + depth);
        idat.Position = 0;
        using var z = new ZLibStream(idat, CompressionMode.Decompress);
        int bpp = Math.Max(1, comps * depth / 8);
        int stride = (w * comps * depth + 7) / 8;
        var cur = new byte[stride];
        var prev = new byte[stride];
        int outC = ctype == 3 ? (palette != null && palette.Length >= 3 ? 3 : 1) : comps;
        var img = new ImageF(w, h, outC);
        double maxv = depth == 16 ? 65535.0 : 255.0;
        for (int y = 0; y < h; y++)
        {
            int ft = z.ReadByte();
            z.ReadExactly(cur);
            Unfilter(ft, cur, prev, bpp);
            long o = (long)y * w * outC;
            if (ctype == 3)
            {
                for (int x = 0; x < w; x++)
                {
                    int idx = depth == 8 ? cur[x] : (cur[x * depth / 8] >> (8 - depth - (x * depth) % 8)) & ((1 << depth) - 1);
                    for (int c = 0; c < outC; c++)
                        img.Data[o + x * outC + c] = palette![idx * 3 + c] / 255f;
                }
            }
            else if (depth == 16)
                for (int i = 0; i < w * comps; i++)
                    img.Data[o + i] = (float)(BinaryPrimitives.ReadUInt16BigEndian(cur.AsSpan(i * 2)) / maxv);
            else
                for (int i = 0; i < w * comps; i++)
                    img.Data[o + i] = (float)(cur[i] / maxv);
            (cur, prev) = (prev, cur);
        }
        return (img, depth);
    }

    static void Unfilter(int ft, byte[] cur, byte[] prev, int bpp)
    {
        int n = cur.Length;
        switch (ft)
        {
            case 0: break;
            case 1: for (int i = bpp; i < n; i++) cur[i] += cur[i - bpp]; break;
            case 2: for (int i = 0; i < n; i++) cur[i] += prev[i]; break;
            case 3:
                for (int i = 0; i < n; i++)
                    cur[i] += (byte)(((i >= bpp ? cur[i - bpp] : 0) + prev[i]) / 2);
                break;
            case 4:
                for (int i = 0; i < n; i++)
                {
                    int a = i >= bpp ? cur[i - bpp] : 0, b = prev[i], c = i >= bpp ? prev[i - bpp] : 0;
                    int pp = a + b - c, pa = Math.Abs(pp - a), pb = Math.Abs(pp - b), pc = Math.Abs(pp - c);
                    cur[i] += (byte)(pa <= pb && pa <= pc ? a : pb <= pc ? b : c);
                }
                break;
            default: throw new InvalidDataException("bad PNG filter " + ft);
        }
    }
}
