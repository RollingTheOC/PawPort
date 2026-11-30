using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using PawBridge.Spp;

namespace PawBridge;

/// <summary>One material's triangles, flattened: one row per triangle corner.</summary>
public sealed class Part(string material, float[] positions, float[] normals, float[]? uvs)
{
    public readonly string Material = material;
    public readonly float[] Positions = positions;   // N*3*3
    public readonly float[] Normals = normals;
    public readonly float[]? Uvs = uvs;              // N*3*2
    public int Corners => Positions.Length / 3;
}

public sealed class Model
{
    public readonly string Path;
    public readonly List<Part> Parts;
    public readonly Vector3 Min, Max, Center;
    public readonly float Radius;

    public Model(string path, List<Part> parts)
    {
        Path = path;
        Parts = parts;
        var mn = new Vector3(float.PositiveInfinity);
        var mx = new Vector3(float.NegativeInfinity);
        foreach (var p in parts)
            for (int i = 0; i < p.Positions.Length; i += 3)
            {
                var v = new Vector3(p.Positions[i], p.Positions[i + 1], p.Positions[i + 2]);
                mn = Vector3.Min(mn, v);
                mx = Vector3.Max(mx, v);
            }
        if (parts.Count == 0 || float.IsInfinity(mn.X)) { mn = mx = Vector3.Zero; }
        Min = mn;
        Max = mx;
        Center = (mn + mx) / 2;
        float r = (mx - mn).Length() / 2;
        Radius = r > 0 ? r : 1f;
    }

    public List<string> Materials
    {
        get
        {
            var seen = new List<string>();
            foreach (var p in Parts) if (!seen.Contains(p.Material)) seen.Add(p.Material);
            return seen;
        }
    }

    public int Triangles => Parts.Sum(p => p.Corners / 3);
}

/// <summary>Loads a model into flat triangle arrays, one part per material.</summary>
public static class MeshLoader
{
    public static readonly string[] Supported = [".obj", ".glb", ".gltf", ".ply", ".stl", ".off"];
    static readonly CultureInfo Ci = CultureInfo.InvariantCulture;

    /// <summary>Area-weighted vertex normals.</summary>
    public static float[] SmoothNormals(float[] verts, int[] faces)
    {
        int nv = verts.Length / 3;
        var vn = new double[nv * 3];
        for (int t = 0; t < faces.Length; t += 3)
        {
            int a = faces[t], b = faces[t + 1], c = faces[t + 2];
            double ax = verts[a * 3], ay = verts[a * 3 + 1], az = verts[a * 3 + 2];
            double e1x = verts[b * 3] - ax, e1y = verts[b * 3 + 1] - ay, e1z = verts[b * 3 + 2] - az;
            double e2x = verts[c * 3] - ax, e2y = verts[c * 3 + 1] - ay, e2z = verts[c * 3 + 2] - az;
            double nx = e1y * e2z - e1z * e2y, ny = e1z * e2x - e1x * e2z, nz = e1x * e2y - e1y * e2x;
            foreach (var v in (ReadOnlySpan<int>)[a, b, c])
            {
                vn[v * 3] += nx; vn[v * 3 + 1] += ny; vn[v * 3 + 2] += nz;
            }
        }
        var o = new float[nv * 3];
        for (int v = 0; v < nv; v++)
        {
            double l = Math.Max(Math.Sqrt(vn[v * 3] * vn[v * 3] + vn[v * 3 + 1] * vn[v * 3 + 1] + vn[v * 3 + 2] * vn[v * 3 + 2]), 1e-12);
            o[v * 3] = (float)(vn[v * 3] / l); o[v * 3 + 1] = (float)(vn[v * 3 + 1] / l); o[v * 3 + 2] = (float)(vn[v * 3 + 2] / l);
        }
        return o;
    }

    internal static Part Flatten(string material, float[] verts, int[] faces, float[]? normals, float[]? uvs)
    {
        normals ??= SmoothNormals(verts, faces);
        var P = new float[faces.Length * 3];
        var N = new float[faces.Length * 3];
        var U = uvs != null && uvs.Length / 2 == verts.Length / 3 ? new float[faces.Length * 2] : null;
        for (int i = 0; i < faces.Length; i++)
        {
            int v = faces[i];
            for (int k = 0; k < 3; k++) { P[i * 3 + k] = verts[v * 3 + k]; N[i * 3 + k] = normals[v * 3 + k]; }
            if (U != null) { U[i * 2] = uvs![v * 2]; U[i * 2 + 1] = uvs[v * 2 + 1]; }
        }
        return new Part(material, P, N, U);
    }

    public static Model Load(string path)
    {
        var ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
        List<Part> parts = ext switch
        {
            ".fbx" => throw new InvalidDataException("FBX isn't supported. Export the model as OBJ or GLB (Blender: File > Export) and open that."),
            ".dae" => throw new InvalidDataException("Collada (.dae) isn't supported. Export the model as OBJ or GLB (Blender: File > Export) and open that."),
            ".obj" => LoadObj(path),
            ".glb" or ".gltf" => Gltf.Load(path),
            ".ply" => LoadPly(path),
            ".stl" => LoadStl(path),
            ".off" => LoadOff(path),
            _ => throw new InvalidDataException($"{ext} models aren't supported (use OBJ, GLB, glTF, PLY or STL)"),
        };
        parts = parts.Where(p => p.Corners > 0).ToList();
        if (parts.Count == 0) throw new InvalidDataException("no triangles found in " + System.IO.Path.GetFileName(path));
        return new Model(path, parts);
    }

    static List<Part> LoadObj(string path)
    {
        var v = new List<float>();
        var vt = new List<float>();
        // per material: vertex map (v, vt) -> index, positions, uvs, faces
        var order = new List<string>();
        var mats = new Dictionary<string, (Dictionary<(int, int), int> Map, List<float> P, List<float> T, List<int> F, bool HasT)>();
        string current = "";
        foreach (var raw in File.ReadLines(path))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            switch (parts[0])
            {
                case "v":
                    v.Add(float.Parse(parts[1], Ci)); v.Add(float.Parse(parts[2], Ci)); v.Add(float.Parse(parts[3], Ci));
                    break;
                case "vt":
                    vt.Add(float.Parse(parts[1], Ci)); vt.Add(parts.Length > 2 ? float.Parse(parts[2], Ci) : 0f);
                    break;
                case "usemtl":
                    current = parts.Length > 1 ? string.Join(" ", parts.Skip(1)) : "";
                    break;
                case "f":
                {
                    if (!mats.TryGetValue(current, out var m))
                    {
                        mats[current] = m = ([], [], [], [], true);
                        order.Add(current);
                    }
                    var idx = new List<int>();
                    foreach (var c in parts.Skip(1))
                    {
                        var s = c.Split('/');
                        int vi = int.Parse(s[0], Ci);
                        vi = vi < 0 ? v.Count / 3 + vi : vi - 1;
                        int ti = s.Length > 1 && s[1].Length > 0 ? int.Parse(s[1], Ci) : 0;
                        ti = ti < 0 ? vt.Count / 2 + ti : ti - 1;
                        if (!m.Map.TryGetValue((vi, ti), out var k))
                        {
                            k = m.P.Count / 3;
                            m.Map[(vi, ti)] = k;
                            m.P.Add(v[vi * 3]); m.P.Add(v[vi * 3 + 1]); m.P.Add(v[vi * 3 + 2]);
                            if (ti >= 0) { m.T.Add(vt[ti * 2]); m.T.Add(vt[ti * 2 + 1]); }
                            else { m.T.Add(0); m.T.Add(0); mats[current] = m with { HasT = false }; m = mats[current]; }
                        }
                        idx.Add(k);
                    }
                    for (int i = 1; i + 1 < idx.Count; i++) { m.F.Add(idx[0]); m.F.Add(idx[i]); m.F.Add(idx[i + 1]); }
                    break;
                }
            }
        }
        var name = System.IO.Path.GetFileNameWithoutExtension(path);
        return order.Select(mat =>
        {
            var m = mats[mat];
            return Flatten(mat.Length > 0 ? mat : name, [.. m.P], [.. m.F], null, m.HasT && m.T.Count > 0 ? [.. m.T] : null);
        }).ToList();
    }

    static List<Part> LoadStl(string path)
    {
        var d = File.ReadAllBytes(path);
        var P = new List<float>();
        bool binary = d.Length >= 84 && 84 + 50L * BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(80)) == d.Length;
        if (binary)
        {
            uint n = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(80));
            for (int t = 0; t < n; t++)
                for (int k = 0; k < 9; k++) P.Add(BinaryPrimitives.ReadSingleLittleEndian(d.AsSpan(84 + t * 50 + 12 + k * 4)));
        }
        else
            foreach (var line in Encoding.ASCII.GetString(d).Split('\n'))
            {
                var s = line.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (s.Length == 4 && s[0] == "vertex")
                    for (int k = 1; k < 4; k++) P.Add(float.Parse(s[k], Ci));
            }
        var verts = P.ToArray();
        var faces = Enumerable.Range(0, verts.Length / 3).ToArray();
        return [Flatten(System.IO.Path.GetFileNameWithoutExtension(path), verts, faces, null, null)];
    }

    static List<Part> LoadOff(string path)
    {
        var tokens = File.ReadLines(path).Select(l => l.Split('#')[0].Trim()).Where(l => l.Length > 0)
                         .SelectMany(l => l.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToList();
        int p = 0;
        if (tokens[p].EndsWith("OFF", StringComparison.Ordinal)) p++;
        int nv = int.Parse(tokens[p++], Ci), nf = int.Parse(tokens[p++], Ci);
        p++;
        var verts = new float[nv * 3];
        for (int i = 0; i < nv * 3; i++) verts[i] = float.Parse(tokens[p++], Ci);
        var faces = new List<int>();
        for (int f = 0; f < nf; f++)
        {
            int k = int.Parse(tokens[p++], Ci);
            var idx = Enumerable.Range(0, k).Select(_ => int.Parse(tokens[p++], Ci)).ToArray();
            for (int i = 1; i + 1 < k; i++) { faces.Add(idx[0]); faces.Add(idx[i]); faces.Add(idx[i + 1]); }
        }
        return [Flatten(System.IO.Path.GetFileNameWithoutExtension(path), verts, [.. faces], null, null)];
    }

    static List<Part> LoadPly(string path)
    {
        var d = File.ReadAllBytes(path);
        int headerEnd = IndexOf(d, "end_header"u8);
        if (headerEnd < 0) throw new InvalidDataException("not a PLY file");
        var header = Encoding.ASCII.GetString(d, 0, headerEnd).Split('\n').Select(l => l.Trim()).ToList();
        int p = headerEnd + "end_header".Length;
        while (p < d.Length && d[p] != '\n') p++;
        p++;
        string format = "ascii";
        var elements = new List<(string Name, int Count, List<(string Name, string Type, string? CountType)> Props)>();
        foreach (var l in header)
        {
            var s = l.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (s.Length == 0) continue;
            if (s[0] == "format") format = s[1];
            else if (s[0] == "element") elements.Add((s[1], int.Parse(s[2], Ci), []));
            else if (s[0] == "property" && elements.Count > 0)
                elements[^1].Props.Add(s[1] == "list" ? (s[4], s[3], s[2]) : (s[2], s[1], null));
        }
        bool big = format == "binary_big_endian";
        var tokens = format == "ascii" ? Encoding.ASCII.GetString(d, p, d.Length - p).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) : null;
        int tp = 0;
        double Read(string type)
        {
            if (tokens != null) return double.Parse(tokens[tp++], Ci);
            var span = d.AsSpan(p);
            double v;
            switch (type)
            {
                case "char": case "int8": v = (sbyte)d[p]; p += 1; break;
                case "uchar": case "uint8": v = d[p]; p += 1; break;
                case "short": case "int16": v = big ? BinaryPrimitives.ReadInt16BigEndian(span) : BinaryPrimitives.ReadInt16LittleEndian(span); p += 2; break;
                case "ushort": case "uint16": v = big ? BinaryPrimitives.ReadUInt16BigEndian(span) : BinaryPrimitives.ReadUInt16LittleEndian(span); p += 2; break;
                case "int": case "int32": v = big ? BinaryPrimitives.ReadInt32BigEndian(span) : BinaryPrimitives.ReadInt32LittleEndian(span); p += 4; break;
                case "uint": case "uint32": v = big ? BinaryPrimitives.ReadUInt32BigEndian(span) : BinaryPrimitives.ReadUInt32LittleEndian(span); p += 4; break;
                case "float": case "float32": v = big ? BinaryPrimitives.ReadSingleBigEndian(span) : BinaryPrimitives.ReadSingleLittleEndian(span); p += 4; break;
                case "double": case "float64": v = big ? BinaryPrimitives.ReadDoubleBigEndian(span) : BinaryPrimitives.ReadDoubleLittleEndian(span); p += 8; break;
                default: throw new InvalidDataException("unknown PLY type " + type);
            }
            return v;
        }
        float[] verts = [];
        float[]? uvs = null;
        var faces = new List<int>();
        foreach (var (name, count, props) in elements)
        {
            if (name == "vertex")
            {
                verts = new float[count * 3];
                bool hasUv = props.Any(x => x.Name is "s" or "u" or "texture_u");
                if (hasUv) uvs = new float[count * 2];
                for (int i = 0; i < count; i++)
                    foreach (var (pn, pt, ct) in props)
                    {
                        if (ct != null) { int k = (int)Read(ct); for (int j = 0; j < k; j++) Read(pt); continue; }
                        double val = Read(pt);
                        switch (pn)
                        {
                            case "x": verts[i * 3] = (float)val; break;
                            case "y": verts[i * 3 + 1] = (float)val; break;
                            case "z": verts[i * 3 + 2] = (float)val; break;
                            case "s" or "u" or "texture_u": uvs![i * 2] = (float)val; break;
                            case "t" or "v" or "texture_v": if (uvs != null) uvs[i * 2 + 1] = (float)val; break;
                        }
                    }
            }
            else
                for (int i = 0; i < count; i++)
                    foreach (var (pn, pt, ct) in props)
                    {
                        if (ct == null) { Read(pt); continue; }
                        int k = (int)Read(ct);
                        var idx = Enumerable.Range(0, k).Select(_ => (int)Read(pt)).ToArray();
                        if (name == "face" && pn is "vertex_indices" or "vertex_index")
                            for (int j = 1; j + 1 < k; j++) { faces.Add(idx[0]); faces.Add(idx[j]); faces.Add(idx[j + 1]); }
                    }
        }
        return [Flatten(System.IO.Path.GetFileNameWithoutExtension(path), verts, [.. faces], null, uvs)];
    }

    static int IndexOf(byte[] d, ReadOnlySpan<byte> pat) => d.AsSpan().IndexOf(pat);

    /// <summary>Model from a Painter project's embedded meshes.</summary>
    public static Model FromSpp(SppProject sp)
    {
        var parts = new List<Part>();
        foreach (var m in sp.Meshes)
        {
            if (m.Positions == null || m.Faces == null) continue;
            parts.Add(Flatten(sp.MaterialNameOfMesh(m), m.Positions, m.Faces, m.Normals, m.Uvs));
        }
        if (parts.Count == 0) throw new InvalidDataException("the .spp has no readable mesh");
        return new Model(sp.Path, parts);
    }

    /// <summary>Saves a Model as OBJ (one usemtl per material) so PawPaint can open it.</summary>
    public static void WriteObj(Model model, string path)
    {
        var meshes = model.Parts.Select((p, i) => (new SppMesh("part" + i)
        {
            Positions = p.Positions, Normals = p.Normals, Uvs = p.Uvs,
            Faces = Enumerable.Range(0, p.Corners).ToArray(),
        }, p.Material)).ToList();
        var matOf = meshes.ToDictionary(m => m.Item1, m => m.Material);
        ObjWriter.Write(meshes.Select(m => m.Item1), path, materialOf: m => matOf[m]);
    }
}

/// <summary>glTF 2.0 (.gltf with its buffers, or binary .glb): triangle primitives with the
/// scene's node transforms applied, named after their material.</summary>
static class Gltf
{
    public static List<Part> Load(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        JsonElement root;
        byte[]? glbBin = null;
        if (bytes.Length >= 12 && BinaryPrimitives.ReadUInt32LittleEndian(bytes) == 0x46546C67)   // "glTF"
        {
            int p = 12;
            string? json = null;
            while (p + 8 <= bytes.Length)
            {
                int len = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(p));
                uint type = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(p + 4));
                if (type == 0x4E4F534A) json = Encoding.UTF8.GetString(bytes, p + 8, len);
                else if (type == 0x004E4942) glbBin = bytes.AsSpan(p + 8, len).ToArray();
                p += 8 + len;
            }
            root = JsonDocument.Parse(json ?? throw new InvalidDataException("GLB without JSON")).RootElement;
        }
        else root = JsonDocument.Parse(bytes).RootElement;
        var dir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path)) ?? ".";
        var buffers = new List<byte[]>();
        if (root.TryGetProperty("buffers", out var bufs))
            foreach (var b in bufs.EnumerateArray())
            {
                if (!b.TryGetProperty("uri", out var uri)) { buffers.Add(glbBin ?? []); continue; }
                var u = uri.GetString()!;
                if (u.StartsWith("data:", StringComparison.Ordinal)) buffers.Add(Convert.FromBase64String(u[(u.IndexOf(',') + 1)..]));
                else buffers.Add(File.ReadAllBytes(System.IO.Path.Combine(dir, Uri.UnescapeDataString(u))));
            }

        float[] Accessor(int i, out int comps)
        {
            var acc = root.GetProperty("accessors")[i];
            int count = acc.GetProperty("count").GetInt32();
            comps = acc.GetProperty("type").GetString() switch { "SCALAR" => 1, "VEC2" => 2, "VEC3" => 3, "VEC4" => 4, "MAT4" => 16, _ => 1 };
            int ctype = acc.GetProperty("componentType").GetInt32();
            bool norm = acc.TryGetProperty("normalized", out var nn) && nn.GetBoolean();
            var outArr = new float[count * comps];
            if (!acc.TryGetProperty("bufferView", out var bvi)) return outArr;
            var bv = root.GetProperty("bufferViews")[bvi.GetInt32()];
            var buf = buffers[bv.GetProperty("buffer").GetInt32()];
            int off = (bv.TryGetProperty("byteOffset", out var bo) ? bo.GetInt32() : 0) + (acc.TryGetProperty("byteOffset", out var ao) ? ao.GetInt32() : 0);
            int size = ctype switch { 5120 or 5121 => 1, 5122 or 5123 => 2, _ => 4 };
            int stride = bv.TryGetProperty("byteStride", out var bs) ? bs.GetInt32() : size * comps;
            for (int e = 0; e < count; e++)
                for (int c = 0; c < comps; c++)
                {
                    var s = buf.AsSpan(off + e * stride + c * size);
                    outArr[e * comps + c] = ctype switch
                    {
                        5126 => BinaryPrimitives.ReadSingleLittleEndian(s),
                        5125 => BinaryPrimitives.ReadUInt32LittleEndian(s),
                        5123 => norm ? BinaryPrimitives.ReadUInt16LittleEndian(s) / 65535f : BinaryPrimitives.ReadUInt16LittleEndian(s),
                        5122 => norm ? Math.Max(BinaryPrimitives.ReadInt16LittleEndian(s) / 32767f, -1) : BinaryPrimitives.ReadInt16LittleEndian(s),
                        5121 => norm ? s[0] / 255f : s[0],
                        _ => norm ? Math.Max((sbyte)s[0] / 127f, -1) : (sbyte)s[0],
                    };
                }
            return outArr;
        }

        var parts = new List<Part>();
        var meshes = root.TryGetProperty("meshes", out var ms) ? ms : default;
        if (meshes.ValueKind != JsonValueKind.Array) return parts;

        void AddMesh(int mi, Matrix4x4 xf)
        {
            var mesh = meshes[mi];
            var meshName = mesh.TryGetProperty("name", out var mn) ? mn.GetString() ?? $"mesh{mi}" : $"mesh{mi}";
            int pi = 0;
            foreach (var prim in mesh.GetProperty("primitives").EnumerateArray())
            {
                pi++;
                int mode = prim.TryGetProperty("mode", out var md) ? md.GetInt32() : 4;
                if (mode != 4) continue;
                var attrs = prim.GetProperty("attributes");
                if (!attrs.TryGetProperty("POSITION", out var pa)) continue;
                var pos = Accessor(pa.GetInt32(), out _);
                for (int i = 0; i < pos.Length; i += 3)
                {
                    var v = Vector3.Transform(new Vector3(pos[i], pos[i + 1], pos[i + 2]), xf);
                    pos[i] = v.X; pos[i + 1] = v.Y; pos[i + 2] = v.Z;
                }
                float[]? uv = attrs.TryGetProperty("TEXCOORD_0", out var ta) ? Accessor(ta.GetInt32(), out _) : null;
                if (uv != null)   // glTF's v points down; models here keep OpenGL's v up
                    for (int i = 1; i < uv.Length; i += 2) uv[i] = 1 - uv[i];
                int[] faces = prim.TryGetProperty("indices", out var ia)
                    ? Accessor(ia.GetInt32(), out _).Select(f => (int)f).ToArray()
                    : Enumerable.Range(0, pos.Length / 3).ToArray();
                string mat = meshName;
                if (prim.TryGetProperty("material", out var mt) && root.TryGetProperty("materials", out var mats))
                {
                    var m = mats[mt.GetInt32()];
                    if (m.TryGetProperty("name", out var n) && n.GetString() is { Length: > 0 } s) mat = s;
                }
                parts.Add(MeshLoader.Flatten(mat, pos, faces, null, uv));
            }
        }

        var nodes = root.TryGetProperty("nodes", out var nd) ? nd : default;
        void Visit(int ni, Matrix4x4 parent)
        {
            var node = nodes[ni];
            var local = Matrix4x4.Identity;
            if (node.TryGetProperty("matrix", out var mx))
            {
                var a = mx.EnumerateArray().Select(x => x.GetSingle()).ToArray();
                // glTF matrices are column-major; System.Numerics uses row vectors (v * M)
                local = new Matrix4x4(a[0], a[1], a[2], a[3], a[4], a[5], a[6], a[7], a[8], a[9], a[10], a[11], a[12], a[13], a[14], a[15]);
            }
            else
            {
                var t = node.TryGetProperty("translation", out var tr) ? tr.EnumerateArray().Select(x => x.GetSingle()).ToArray() : [0f, 0f, 0f];
                var r = node.TryGetProperty("rotation", out var ro) ? ro.EnumerateArray().Select(x => x.GetSingle()).ToArray() : [0f, 0f, 0f, 1f];
                var s = node.TryGetProperty("scale", out var sc) ? sc.EnumerateArray().Select(x => x.GetSingle()).ToArray() : [1f, 1f, 1f];
                local = Matrix4x4.CreateScale(s[0], s[1], s[2]) * Matrix4x4.CreateFromQuaternion(new Quaternion(r[0], r[1], r[2], r[3]))
                        * Matrix4x4.CreateTranslation(t[0], t[1], t[2]);
            }
            var world = local * parent;
            if (node.TryGetProperty("mesh", out var m)) AddMesh(m.GetInt32(), world);
            if (node.TryGetProperty("children", out var ch))
                foreach (var c in ch.EnumerateArray()) Visit(c.GetInt32(), world);
        }

        if (nodes.ValueKind == JsonValueKind.Array)
        {
            int sceneIndex = root.TryGetProperty("scene", out var si) ? si.GetInt32() : 0;
            if (root.TryGetProperty("scenes", out var scenes) && scenes.GetArrayLength() > sceneIndex)
                foreach (var n in scenes[sceneIndex].GetProperty("nodes").EnumerateArray()) Visit(n.GetInt32(), Matrix4x4.Identity);
            else
                for (int i = 0; i < nodes.GetArrayLength(); i++) Visit(i, Matrix4x4.Identity);
        }
        else
            for (int i = 0; i < meshes.GetArrayLength(); i++) AddMesh(i, Matrix4x4.Identity);
        return parts;
    }
}
