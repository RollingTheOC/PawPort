namespace PawBridge;

/// <summary>A float image: Height rows of Width pixels of Channels floats, top row first.</summary>
public sealed class ImageF
{
    public readonly int Width, Height, Channels;
    public readonly float[] Data;

    public ImageF(int width, int height, int channels, float[]? data = null)
    {
        Width = width;
        Height = height;
        Channels = channels;
        Data = data ?? new float[(long)width * height * channels];
        if (Data.LongLength != (long)width * height * channels)
            throw new ArgumentException("image data doesn't match its size");
    }

    public static ImageF Filled(int width, int height, ReadOnlySpan<float> value)
    {
        var img = new ImageF(width, height, value.Length);
        var d = img.Data;
        int c = value.Length;
        if (c == 1)
            Array.Fill(d, value[0]);
        else
            for (int i = 0; i < d.Length; i += c)
                value.CopyTo(d.AsSpan(i, c));
        return img;
    }

    public float this[int y, int x, int c]
    {
        get => Data[((long)y * Width + x) * Channels + c];
        set => Data[((long)y * Width + x) * Channels + c] = value;
    }

    public int PixelCount => Width * Height;

    public ImageF Clone() => new(Width, Height, Channels, (float[])Data.Clone());

    /// <summary>One channel as a single-channel image.</summary>
    public ImageF Channel(int c)
    {
        var o = new ImageF(Width, Height, 1);
        for (int i = 0, n = PixelCount; i < n; i++)
            o.Data[i] = Data[(long)i * Channels + c];
        return o;
    }

    /// <summary>The first n channels.</summary>
    public ImageF Take(int n)
    {
        if (n == Channels) return this;
        var o = new ImageF(Width, Height, n);
        for (int i = 0, p = PixelCount; i < p; i++)
            for (int c = 0; c < n; c++)
                o.Data[(long)i * n + c] = Data[(long)i * Channels + c];
        return o;
    }

    /// <summary>Every stride-th pixel in both directions (numpy's a[::s, ::s]).</summary>
    public ImageF Strided(int stride)
    {
        if (stride <= 1) return this;
        int w = (Width + stride - 1) / stride, h = (Height + stride - 1) / stride;
        var o = new ImageF(w, h, Channels);
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                Array.Copy(Data, ((long)(y * stride) * Width + x * stride) * Channels, o.Data, ((long)y * w + x) * Channels, Channels);
        return o;
    }

    public float Max()
    {
        float m = float.NegativeInfinity;
        foreach (var v in Data) if (v > m) m = v;
        return m;
    }

    public float Min()
    {
        float m = float.PositiveInfinity;
        foreach (var v in Data) if (v < m) m = v;
        return m;
    }

    /// <summary>Resized with a PIL-style bilinear filter (antialiased when shrinking), per channel.</summary>
    public ImageF Resize(int w, int h) => Width == w && Height == h ? this : Resampler.Resize(this, w, h);
}

/// <summary>Pillow's resampling (ImagingResample with the bilinear filter): a separable
/// triangle filter whose support widens with the scale when shrinking.</summary>
public static class Resampler
{
    static (int[] bounds, double[] weights, int ksize) Coeffs(int inSize, int outSize)
    {
        double scale = (double)inSize / outSize;
        double filterscale = Math.Max(scale, 1.0);
        double support = 1.0 * filterscale;
        int ksize = (int)Math.Ceiling(support) * 2 + 1;
        var bounds = new int[outSize * 2];
        var kk = new double[outSize * ksize];
        for (int xx = 0; xx < outSize; xx++)
        {
            double center = (xx + 0.5) * scale;
            double ss = 1.0 / filterscale;
            int xmin = (int)(center - support + 0.5);
            if (xmin < 0) xmin = 0;
            int xmax = (int)(center + support + 0.5);
            if (xmax > inSize) xmax = inSize;
            xmax -= xmin;
            double ww = 0;
            int x;
            for (x = 0; x < xmax; x++)
            {
                double t = (x + xmin - center + 0.5) * ss;
                double w = t < 0 ? (t > -1 ? 1 + t : 0) : (t < 1 ? 1 - t : 0);
                kk[xx * ksize + x] = w;
                ww += w;
            }
            for (x = 0; x < xmax; x++)
                if (ww != 0) kk[xx * ksize + x] /= ww;
            for (; x < ksize; x++) kk[xx * ksize + x] = 0;
            bounds[xx * 2] = xmin;
            bounds[xx * 2 + 1] = xmax;
        }
        return (bounds, kk, ksize);
    }

    public static ImageF Resize(ImageF src, int w, int h)
    {
        int C = src.Channels;
        ImageF cur = src;
        if (w != src.Width)
        {
            var (b, k, ks) = Coeffs(src.Width, w);
            var o = new ImageF(w, src.Height, C);
            Parallel.For(0, src.Height, y =>
            {
                for (int x = 0; x < w; x++)
                {
                    int xmin = b[x * 2], xn = b[x * 2 + 1];
                    for (int c = 0; c < C; c++)
                    {
                        double s = 0;
                        for (int i = 0; i < xn; i++)
                            s += src.Data[((long)y * src.Width + xmin + i) * C + c] * k[x * ks + i];
                        o.Data[((long)y * w + x) * C + c] = (float)s;
                    }
                }
            });
            cur = o;
        }
        if (h != cur.Height)
        {
            var (b, k, ks) = Coeffs(cur.Height, h);
            var o = new ImageF(w, h, C);
            var s0 = cur;
            Parallel.For(0, h, y =>
            {
                int ymin = b[y * 2], yn = b[y * 2 + 1];
                for (int x = 0; x < w; x++)
                    for (int c = 0; c < C; c++)
                    {
                        double s = 0;
                        for (int i = 0; i < yn; i++)
                            s += s0.Data[((long)(ymin + i) * w + x) * C + c] * k[y * ks + i];
                        o.Data[((long)y * w + x) * C + c] = (float)s;
                    }
            });
            cur = o;
        }
        return cur;
    }
}

public static class ColorSpace
{
    public static double LinToSrgb(double x)
    {
        x = Math.Clamp(x, 0, 1);
        return x <= 0.0031308 ? x * 12.92 : 1.055 * Math.Pow(x, 1 / 2.4) - 0.055;
    }

    public static double SrgbToLin(double x)
    {
        x = Math.Clamp(x, 0, 1);
        return x <= 0.04045 ? x / 12.92 : Math.Pow((x + 0.055) / 1.055, 2.4);
    }

    /// <summary>Whether PawPaint keeps a colour channel as sRGB values. Only Base Color:
    /// its pbr.frag decodes albedo with pow(c, 2.2) and uses emission as it is (linear).</summary>
    public static bool SrgbInPawPaint(string channel) => channel == "albedo";

    /// <summary>numpy's np.round(np.clip(v, 0, 1) * 255) on float32 values.</summary>
    public static byte ToByte(float v) => (byte)MathF.Round(Math.Clamp(v, 0f, 1f) * 255f, MidpointRounding.ToEven);

    public static ushort ToUShort(float v) => (ushort)MathF.Round(Math.Clamp(v, 0f, 1f) * 65535f, MidpointRounding.ToEven);
}
