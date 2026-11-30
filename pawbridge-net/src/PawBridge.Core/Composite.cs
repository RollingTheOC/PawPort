namespace PawBridge;

/// <summary>Layer blending for the preview, at preview resolution.</summary>
public static class Blending
{
    /// <summary>signed: a signed channel (height), where mid gray is 'no change', so adding a
    /// layer raises or lowers by its offset from mid gray.</summary>
    public static float Blend(string mode, float b, float s, bool signed = false)
    {
        switch (mode)
        {
            case "normal": case "pass_through": case "dissolve": return s;
            case "multiply": return b * s;
            case "screen": return 1 - (1 - b) * (1 - s);
            case "overlay": return b < 0.5f ? 2 * b * s : 1 - 2 * (1 - b) * (1 - s);
            case "hard_light": return s < 0.5f ? 2 * b * s : 1 - 2 * (1 - b) * (1 - s);
            case "soft_light":
            {
                float d = b <= 0.25f ? ((16 * b - 12) * b + 4) * b : MathF.Sqrt(Math.Max(b, 0));
                return s <= 0.5f ? b - (1 - 2 * s) * b * (1 - b) : b + (2 * s - 1) * (d - b);
            }
            case "linear_dodge": case "add": return Math.Clamp(signed ? b + s - 0.5f : b + s, 0, 1);
            case "darken": return Math.Min(b, s);
            case "lighten": return Math.Max(b, s);
            case "difference": return Math.Abs(b - s);
            case "subtract": return Math.Clamp(b - s, 0, 1);
            case "linear_burn": return Math.Clamp(b + s - 1, 0, 1);
            case "color_burn": return s > 0 ? 1 - Math.Clamp((1 - b) / Math.Max(s, 1e-6f), 0, 1) : 0;
            case "color_dodge": return s < 1 ? Math.Clamp(b / Math.Max(1 - s, 1e-6f), 0, 1) : 1;
            default: return s;
        }
    }
}

/// <summary>Caches each layer at preview size and blends the stack on demand.</summary>
public sealed class Previewer
{
    readonly TextureSet ts;
    public readonly int Pw, Ph;
    readonly double sx, sy;
    readonly Dictionary<(string, int, string, int), ImageF?> cache = [];
    readonly object gate = new();

    public Previewer(TextureSet textureSet)
    {
        ts = textureSet;
        (Pw, Ph) = ts.PreviewSize();
        var (W, H) = ts.SizeOrDefault;
        sx = Pw / (double)W;
        sy = Ph / (double)H;
    }

    ImageF Scaled(Crop crop, float background)
    {
        int nw = Math.Max(1, (int)Math.Round(crop.Data.Width * sx, MidpointRounding.ToEven));
        int nh = Math.Max(1, (int)Math.Round(crop.Data.Height * sy, MidpointRounding.ToEven));
        var small = crop.Data.Resize(nw, nh);
        return new Crop(small, (int)Math.Round(crop.Left * sx, MidpointRounding.ToEven), (int)Math.Round(crop.Top * sy, MidpointRounding.ToEven))
            .Place(Pw, Ph, background);
    }

    public ImageF? LayerRgba(LayerNode node, string channel, int tile = 1001)
    {
        var key = ("rgba", node.Uid, channel, tile);
        lock (gate) if (cache.TryGetValue(key, out var c)) return c;
        var crop = node.CropFor(channel, tile);
        ImageF? img = crop == null ? null : crop.Uniform ? crop.Place(Pw, Ph, 0f) : Scaled(crop, 0f);
        lock (gate) cache[key] = img;
        return img;
    }

    /// <summary>Preview-size mask (1 channel) or null.</summary>
    public ImageF? LayerMask(LayerNode node)
    {
        var key = ("mask", node.Uid, "", 0);
        lock (gate) if (cache.TryGetValue(key, out var c)) return c;
        ImageF? result;
        if (node.MaskFn != null)
        {
            // A computed mask: sample it at about preview size instead of building it full size.
            int stride = Math.Max(1, ts.SizeOrDefault.W / Pw);
            var (W, H) = node.MaskFnSize;
            int w = (W + stride - 1) / stride, h = (H + stride - 1) / stride;
            var m = new ImageF(w, h, 1, node.MaskFn(stride));
            result = (w, h) != (Pw, Ph) ? m.Resize(Pw, Ph) : m;
        }
        else
        {
            var (crop, bg) = node.MaskCrop();
            result = crop == null ? (node.HasMask ? ImageF.Filled(Pw, Ph, [bg]) : null) : Scaled(crop, bg);
        }
        lock (gate) cache[key] = result;
        return result;
    }

    public void Forget(LayerNode node)
    {
        lock (gate)
            foreach (var k in cache.Keys.Where(k => k.Item2 == node.Uid).ToList()) cache.Remove(k);
    }

    public ImageF Default(string channel)
    {
        var v = TextureSet.Defaults.GetValueOrDefault(channel) ?? [0f, 0f, 0f];
        return ImageF.Filled(Pw, Ph, v);
    }

    /// <summary>Final channel as RGB floats, honouring visibility toggles.</summary>
    public ImageF Composite(string channel, int tile = 1001)
    {
        var outImg = Stack(ts.Root.Children, channel, tile, Default(channel), null, null);
        for (int i = 0; i < outImg.Data.Length; i++) outImg.Data[i] = Math.Clamp(outImg.Data[i], 0f, 1f);
        return outImg;
    }

    /// <summary>Blends nodes onto out the way PawPaint does. Its folders pass their layers
    /// through: each child blends onto what's below, with the folder's opacity and mask
    /// multiplied into its own (alpha). A folder's own mode is exported onto the layers inside
    /// it, so it's passed down here the same way.</summary>
    ImageF Stack(List<LayerNode> nodes, string channel, int tile, ImageF outImg, float[]? alpha, string? folderMode)
    {
        bool signed = ts.Kinds.GetValueOrDefault(channel) == "signed";
        int n = Pw * Ph;
        foreach (var node in nodes)
        {
            if (!node.UserVisible) continue;
            var mask = node.HasMask && node.MaskEnabled ? LayerMask(node) : null;
            float op = (float)node.OpacityFor(channel);
            var mode = node.BlendFor(channel);
            if (node.IsGroup)
            {
                if (!node.Blend.ContainsKey(channel) && !node.Walk().Any(d => d.Sources.ContainsKey(channel))) continue;
                var a = new float[n];
                for (int i = 0; i < n; i++)
                    a[i] = op * (mask != null ? mask.Data[i] : 1f) * (alpha != null ? alpha[i] : 1f);
                var inner = mode is "pass_through" or "normal" ? folderMode : mode;
                outImg = Stack(node.Children, channel, tile, outImg, a, inner);
                continue;
            }
            var rgba = LayerRgba(node, channel, tile);
            if (rgba == null) continue;
            if (mode is "pass_through" or "normal" && folderMode != null && !signed) mode = folderMode;
            var o = outImg.Data;
            var r = rgba.Data;
            var mm = mask?.Data;
            var al = alpha;
            Parallel.For(0, Ph, y =>
            {
                for (int x = 0; x < Pw; x++)
                {
                    int i = y * Pw + x;
                    float a = r[i * 4 + 3] * op;
                    if (mm != null) a *= mm[i];
                    if (al != null) a *= al[i];
                    for (int c = 0; c < 3; c++)
                    {
                        float b = o[i * 3 + c];
                        o[i * 3 + c] = b + (Blending.Blend(mode, b, r[i * 4 + c], signed) - b) * a;
                    }
                }
            });
        }
        for (int i = 0; i < outImg.Data.Length; i++) outImg.Data[i] = Math.Clamp(outImg.Data[i], 0f, 1f);
        return outImg;
    }

    public static byte[] ToBytes(ImageF img)
    {
        var b = new byte[img.Data.Length];
        for (int i = 0; i < b.Length; i++) b[i] = ColorSpace.ToByte(img.Data[i]);
        return b;
    }
}
