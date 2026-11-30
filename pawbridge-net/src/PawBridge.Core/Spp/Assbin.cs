using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace PawBridge.Spp;

/// <summary>A mesh: positions (N x 3), optional normals and UVs (N x 2), triangles (M x 3).</summary>
public sealed class SppMesh(string name)
{
    public string Name = name;
    public float[]? Positions;   // N*3
    public float[]? Normals;     // N*3
    public float[]? Uvs;         // N*2
    public int[]? Faces;         // M*3
    public int Material;
    public int VertexCount => Positions == null ? 0 : Positions.Length / 3;
    public int TriangleCount => Faces == null ? 0 : Faces.Length / 3;
}

public sealed record SceneMaterial(string? Name, ulong? Uid);

public class AssbinException(string message) : Exception(message);

/// <summary>Reader for the mesh in a Substance Painter .spp (paint/scene.assbin).
///
/// Painter writes a variant of Assimp's binary dump (header says v1.7) that the public
/// Assimp loader rejects. Layout, worked out from sample files:
///   44-byte magic "ASSIMP.binary-dump.&lt;date&gt;", 4 x u32 version info,
///   u16 shortened, u16 compressed, 256-byte source path, 128 bytes padding/command line,
///   then the scene with its node tree.
///   mesh list: u32 count, then per mesh: u64 size (counted from the start of this
///     field), aiString name, u32 primitiveTypes, u32 materialIndex, u32 components,
///     [u32 n + n*vec3] positions / normals / tangents / bitangents, [u32 n + n*vec4]
///     colours, [u32 ncomp + u32 n + n*vec3] uvs, u32 numFaces + numFaces * (u32 flag,
///     u32 3, 3*u32 index), u32 numBones.
///   material list, right after the meshes: u32 count, then per material: u64 size, u32
///     property count, properties: u64 size, aiString key, u32 semantic, u32 index, u32
///     type, u32 data length, data. '?mat.name' is the name and '$mat.uid' (8 bytes) the
///     uid Painter's texture sets (DataMaterial.sceneMaterialUID) use. A mesh's
///     materialIndex points into this list, whose order needn't match the texture sets'.
/// </summary>
public static class Assbin
{
    const uint HasPos = 0x1, HasNrm = 0x2, HasTan = 0x4;

    static uint U32(byte[] d, long p) => BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan((int)p));
    static ulong U64(byte[] d, long p) => BinaryPrimitives.ReadUInt64LittleEndian(d.AsSpan((int)p));

    static int FindMeshList(byte[] d)
    {
        int limit = Math.Min(d.Length - 32, 2_000_000);
        for (int p = 512; p < limit; p++)
        {
            uint count = U32(d, p);
            if (count < 1 || count > 10000) continue;
            ulong size = U64(d, p + 4);
            if (size <= 64 || size >= (ulong)d.Length) continue;
            uint nlen = U32(d, p + 12);
            if (nlen >= 256) continue;
            if (p + 16 + nlen + 4 > d.Length) continue;
            try { new UTF8Encoding(false, true).GetString(d, p + 16, (int)nlen); }
            catch (DecoderFallbackException) { continue; }
            uint prim = U32(d, p + 16 + nlen);
            if (prim is not (1 or 2 or 4 or 8 or 12)) continue;
            long end = p + 4 + (long)size;  // size counts from the start of the size field
            if (count == 1 && end <= d.Length) return p;
            if (end + 12 < d.Length)
            {
                uint nlen2 = U32(d, end + 8);
                if (nlen2 < 256 && U64(d, end) < (ulong)d.Length) return p;
            }
        }
        throw new AssbinException("mesh list not found");
    }

    /// <summary>(meshes, scene materials). The material list is empty if it can't be read.</summary>
    public static (List<SppMesh> Meshes, List<SceneMaterial> Materials) ReadScene(byte[] data)
    {
        var (meshes, end) = ReadMeshes(data);
        List<SceneMaterial> mats;
        try { mats = ReadMaterials(data, end); }
        catch (Exception e) when (e is AssbinException or ArgumentOutOfRangeException or DecoderFallbackException or IndexOutOfRangeException)
        { mats = []; }
        return (meshes, mats);
    }

    static List<SceneMaterial> ReadMaterials(byte[] d, long p)
    {
        uint count = U32(d, p);
        p += 4;
        if (count == 0 || count > 10000) throw new AssbinException("no material list after the meshes");
        var strict = new UTF8Encoding(false, true);
        var outList = new List<SceneMaterial>();
        for (uint i = 0; i < count; i++)
        {
            ulong size = U64(d, p);
            long end = p + (long)size;
            if (size < 12 || size > (ulong)(d.Length - p)) throw new AssbinException("bad material size");
            uint nprops = U32(d, p + 8);
            long q = p + 12;
            string? name = null;
            ulong? uid = null;
            for (uint k = 0; k < nprops; k++)
            {
                ulong psize = U64(d, q);
                if (psize < 24 || psize > (ulong)(end - q)) throw new AssbinException("bad material property size");
                int klen = (int)U32(d, q + 8);
                string key = strict.GetString(d, (int)(q + 12), klen);
                long r = q + 12 + klen;
                uint ptype = U32(d, r + 8), dlen = U32(d, r + 12);
                long v = r + 16;
                if (key == "?mat.name" && ptype == 3 && dlen >= 4)
                {
                    int n = (int)U32(d, v);
                    name = Encoding.UTF8.GetString(d, (int)v + 4, n);
                }
                else if (key == "$mat.uid" && dlen == 8)
                    uid = U64(d, v);
                q += (long)psize;
            }
            if (q != end) throw new AssbinException("material properties don't fill the material");
            outList.Add(new SceneMaterial(name, uid));
            p = end;
        }
        return outList;
    }

    static (List<SppMesh>, long) ReadMeshes(byte[] d)
    {
        if (d.Length < 64 || !Encoding.ASCII.GetString(d, 0, 19).Equals("ASSIMP.binary-dump."))
            throw new AssbinException("not an assbin file");
        if (BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(62)) != 0)
            throw new AssbinException("compressed assbin isn't supported yet");
        long p = FindMeshList(d);
        uint count = U32(d, p);
        p += 4;
        var meshes = new List<SppMesh>();
        for (uint mi = 0; mi < count; mi++)
        {
            ulong size = U64(d, p);
            long end = p + (long)size;
            long q = p + 8;
            int nlen = (int)U32(d, q); q += 4;
            var m = new SppMesh(Encoding.UTF8.GetString(d, (int)q, nlen)); q += nlen;
            q += 4; // primitive types
            m.Material = (int)U32(d, q); q += 4;
            uint comps = U32(d, q); q += 4;
            float[] Arr(int width)
            {
                int n = (int)U32(d, q); q += 4;
                var a = new float[n * width];
                Buffer.BlockCopy(d, (int)q, a, 0, n * width * 4);
                if (!BitConverter.IsLittleEndian)
                    for (int i = 0; i < a.Length; i++)
                        a[i] = BinaryPrimitives.ReadSingleLittleEndian(d.AsSpan((int)q + i * 4));
                q += (long)n * width * 4;
                return a;
            }
            if ((comps & HasPos) != 0) m.Positions = Arr(3);
            if ((comps & HasNrm) != 0) m.Normals = Arr(3);
            if ((comps & HasTan) != 0) { Arr(3); Arr(3); }
            for (int k = 0; k < 8; k++)
                if ((comps & (0x10000u << k)) != 0) Arr(4);
            for (int k = 0; k < 8; k++)
                if ((comps & (0x100u << k)) != 0)
                {
                    q += 4; // component count
                    var uv3 = Arr(3);
                    if (m.Uvs == null)
                    {
                        var uv = new float[uv3.Length / 3 * 2];
                        for (int i = 0; i < uv3.Length / 3; i++) { uv[i * 2] = uv3[i * 3]; uv[i * 2 + 1] = uv3[i * 3 + 1]; }
                        m.Uvs = uv;
                    }
                }
            int nf = (int)U32(d, q); q += 4;
            var faces = new int[nf * 3];
            for (int f = 0; f < nf; f++)
            {
                long r = q + (long)f * 20;
                if (U32(d, r + 4) != 3) throw new AssbinException($"mesh {m.Name} has non-triangle faces");
                faces[f * 3] = (int)U32(d, r + 8);
                faces[f * 3 + 1] = (int)U32(d, r + 12);
                faces[f * 3 + 2] = (int)U32(d, r + 16);
            }
            q += (long)nf * 20;
            m.Faces = faces;
            if (q + 4 != end && q != end)
                throw new AssbinException($"mesh {m.Name}: parsed to {q}, size says {end}");
            meshes.Add(m);
            p = end;
        }
        return (meshes, p);
    }
}

/// <summary>Wavefront OBJ output.</summary>
public static class ObjWriter
{
    /// <summary>A name an OBJ line can carry: no spaces (readers split on them) and no '#'
    /// (which starts a comment).</summary>
    public static string ObjName(string? name, string fallback = "Material")
    {
        var s = Regex.Replace(name ?? "", @"[\s#]+", "_").Trim('_');
        return s.Length > 0 ? s : fallback;
    }

    /// <summary>Write meshes to OBJ, one object per mesh; usemtl = materialOf(mesh) or the
    /// mesh name. Faces only name the attributes their mesh has (v/vt/vn, v/vt, v//vn or v),
    /// and vt and vn indices count on from earlier meshes separately, so a mesh without UVs
    /// or normals doesn't make the file point at data it lacks.</summary>
    public static void Write(IEnumerable<SppMesh> meshes, string path, bool flipV = false, Func<SppMesh, string>? materialOf = null)
    {
        using var f = new StreamWriter(path, false, new UTF8Encoding(false), 1 << 20) { NewLine = "\n" };
        var ci = CultureInfo.InvariantCulture;
        f.Write("# exported by PawBridge\n");
        long nv = 0, nt = 0, nn = 0;
        int i = -1;
        var sb = new StringBuilder();
        foreach (var m in meshes)
        {
            i++;
            if (m.Positions == null || m.Faces == null || m.Faces.Length == 0) continue;
            int count = m.VertexCount;
            bool hasT = m.Uvs != null && m.Uvs.Length / 2 == count;
            bool hasN = m.Normals != null && m.Normals.Length / 3 == count;
            var mat = materialOf != null ? materialOf(m) : m.Name;
            f.Write($"o {ObjName(m.Name, "mesh" + i)}\nusemtl {ObjName(mat)}\n");
            var P = m.Positions;
            for (int v = 0; v < count; v++)
                f.Write(string.Format(ci, "v {0:F7} {1:F7} {2:F7}\n", (double)P[v * 3], (double)P[v * 3 + 1], (double)P[v * 3 + 2]));
            if (hasT)
                for (int v = 0; v < count; v++)
                {
                    double u = m.Uvs![v * 2], w = m.Uvs[v * 2 + 1];
                    if (flipV) w = 1 - w;
                    f.Write(string.Format(ci, "vt {0:F7} {1:F7}\n", u, w));
                }
            if (hasN)
                for (int v = 0; v < count; v++)
                    f.Write(string.Format(ci, "vn {0:F6} {1:F6} {2:F6}\n", (double)m.Normals![v * 3], (double)m.Normals[v * 3 + 1], (double)m.Normals[v * 3 + 2]));
            var F = m.Faces;
            for (int t = 0; t < F.Length; t += 3)
            {
                sb.Clear();
                sb.Append('f');
                for (int k = 0; k < 3; k++)
                {
                    long idx = F[t + k];
                    sb.Append(' ').Append(idx + nv + 1);
                    if (hasT && hasN) sb.Append('/').Append(idx + nt + 1).Append('/').Append(idx + nn + 1);
                    else if (hasT) sb.Append('/').Append(idx + nt + 1);
                    else if (hasN) sb.Append("//").Append(idx + nn + 1);
                }
                sb.Append('\n');
                f.Write(sb);
            }
            nv += count;
            if (hasT) nt += count;
            if (hasN) nn += count;
        }
    }
}
