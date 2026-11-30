using System.Text.Json.Nodes;

namespace PawBridge.Tests;

/// <summary>Composites a PawPaint layer bundle the way PawPaint does, as measured in PawPaint
/// itself (a live test, 2026-11-29):
///   * a channel is mixed as stored: mix(base, blend(base, top), alpha), with alpha = opacity *
///     map alpha * masks (colour channels are sRGB values);
///   * a channel's own opacity replaces the layer's;
///   * height (signed): Replace mixes, only where the value isn't exactly mid gray (a Fill
///     layer always counts as painted); anything else adds (value - 0.5) * alpha;
///   * normals blend Normal only;
///   * a Normal folder passes its layers through, its opacity (and masks) multiplied into
///     each child's alpha;
///   * a folder with a mode merges its layers on their own and blends that content over the
///     WHOLE texture at the folder's opacity, ignoring coverage.
/// Used by the tests to check that an exported bundle shows what Painter showed.</summary>
static class PawPaintSim
{
    static float Blend(string mode, float b, float t) => mode switch
    {
        "Multiply" => b * t,
        "Screen" => 1 - (1 - b) * (1 - t),
        "Add" => Math.Min(b + t, 1),
        _ => t,
    };

    /// <summary>A bundle image stretched to size, as RGBA (gray images repeat their value).</summary>
    public static ImageF Image(string path, int w, int h)
    {
        var (img, _) = Png.Read(path);
        var rgba = LayerNode.ToRgba(img);
        return rgba.Width == w && rgba.Height == h ? rgba : rgba.Resize(w, h);
    }

    /// <summary>Final value of one channel (H x W x len(default)) for a bundle folder.</summary>
    public static ImageF Composite(string bundleDir, string channel, int W, int H, float[] def)
    {
        var man = JsonNode.Parse(File.ReadAllText(Path.Combine(bundleDir, "manifest.json")))!;
        var layers = man["layers"]!.AsArray();
        int comps = def.Length;
        bool signedCh = channel == "height";
        ImageF Img(string rel) => Image(Path.Combine(bundleDir, rel), W, H);

        float[] LayerAlpha(JsonNode L)
        {
            var a = Enumerable.Repeat(1f, W * H).ToArray();
            foreach (var m in L["masks"]?.AsArray() ?? [])
            {
                if (m!["enabled"]?.GetValue<bool>() == false) continue;
                var v = Img((string)m["path"]!);
                bool inv = m["invert"]?.GetValue<bool>() == true;
                for (int i = 0; i < a.Length; i++) a[i] *= inv ? 1 - v.Data[i * 4] : v.Data[i * 4];
            }
            return a;
        }

        (ImageF, float[]?) Apply(JsonNode L, ImageF bas, float[]? cov, float[]? outer)
        {
            var rel = (string?)L["channels"]?[channel];
            if (rel == null) return (bas, cov);
            var top = Img(rel);
            var ov = L["channelOverrides"]?[channel];
            double op = ov?["opacity"]?.GetValue<double>() ?? L["opacity"]?.GetValue<double>() ?? 1.0;
            var mode = (string?)ov?["blendMode"] ?? (string?)L["blendMode"] ?? "Normal";
            var la = LayerAlpha(L);
            var o = bas.Clone();
            if (signedCh)
            {
                bool fill = (string?)L["type"] == "Fill";
                for (int i = 0; i < W * H; i++)
                {
                    float a = (float)op * la[i] * (outer?[i] ?? 1f);
                    float t = 0.5f + (top.Data[i * 4] - 0.5f) * top.Data[i * 4 + 3];
                    if (mode == "Replace")
                    {
                        float painted = fill || Math.Abs(t - 0.5f) > 1f / 65535 ? 1f : 0f;
                        for (int c = 0; c < comps; c++) o.Data[i * comps + c] = bas.Data[i * comps + c] + (t - bas.Data[i * comps]) * a * painted;
                    }
                    else
                        for (int c = 0; c < comps; c++) o.Data[i * comps + c] = Math.Clamp(bas.Data[i * comps + c] + (t - 0.5f) * a, 0, 1);
                }
                return (o, cov);
            }
            if (channel == "normal") mode = "Normal";
            float[]? outCov = cov != null ? new float[W * H] : null;
            for (int i = 0; i < W * H; i++)
            {
                float a = (float)op * la[i] * (outer?[i] ?? 1f) * top.Data[i * 4 + 3];
                if (cov == null)
                {
                    for (int c = 0; c < comps; c++)
                    {
                        float b = bas.Data[i * comps + c];
                        o.Data[i * comps + c] = b + (Blend(mode, b, top.Data[i * 4 + c]) - b) * a;
                    }
                }
                else
                {
                    float oc = a + cov[i] * (1 - a);
                    outCov![i] = oc;
                    for (int c = 0; c < comps; c++)
                    {
                        float b = bas.Data[i * comps + c];
                        float bl = Blend(mode, b, top.Data[i * 4 + c]);
                        o.Data[i * comps + c] = oc > 0 ? (bl * a + b * cov[i] * (1 - a)) / oc : b;
                    }
                }
            }
            return (o, outCov);
        }

        (ImageF, float[]?) Run(int? parent, ImageF bas, float[]? cov, float[]? outer)
        {
            for (int i = 0; i < layers.Count; i++)
            {
                var L = layers[i]!;
                int? p = L["parent"]?.GetValue<int>();
                if (p != parent || L["visible"]?.GetValue<bool>() == false) continue;
                if ((string?)L["type"] != "Folder")
                {
                    (bas, cov) = Apply(L, bas, cov, outer);
                    continue;
                }
                double op = L["opacity"]?.GetValue<double>() ?? 1.0;
                var mode = (string?)L["blendMode"] ?? "Normal";
                var la = LayerAlpha(L);
                var fa = new float[W * H];
                for (int k = 0; k < fa.Length; k++) fa[k] = (float)op * la[k] * (outer?[k] ?? 1f);
                if (mode == "Normal" || cov != null)
                {
                    (bas, cov) = Run(i + 1, bas, cov, fa);
                    continue;
                }
                if (signedCh)
                {
                    var (col, _) = Run(i + 1, ImageF.Filled(W, H, Enumerable.Repeat(0.5f, comps).ToArray()), Enumerable.Repeat(1f, W * H).ToArray(), null);
                    var nb = bas.Clone();
                    for (int k = 0; k < nb.Data.Length; k++) nb.Data[k] = Math.Clamp(bas.Data[k] + (col.Data[k] - 0.5f) * fa[k / comps], 0, 1);
                    bas = nb;
                    continue;
                }
                var (colr, _) = Run(i + 1, new ImageF(W, H, comps), new float[W * H], null);
                var m = channel == "normal" ? "Normal" : mode;
                var nb2 = bas.Clone();
                for (int k = 0; k < nb2.Data.Length; k++)
                {
                    float b = bas.Data[k];
                    nb2.Data[k] = b + (Blend(m, b, colr.Data[k]) - b) * fa[k / comps];   // coverage ignored, as measured
                }
                bas = nb2;
            }
            return (bas, cov);
        }

        return Run(null, ImageF.Filled(W, H, def), null, null).Item1;
    }
}
