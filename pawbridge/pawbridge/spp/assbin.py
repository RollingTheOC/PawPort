"""Reader for the mesh in a Substance Painter .spp (paint/scene.assbin).

Painter writes a variant of Assimp's binary dump (header says v1.7) that the
public Assimp loader rejects. Layout worked out from the sample file:

  44-byte magic "ASSIMP.binary-dump.<date>", 4 x u32 version info,
  u16 shortened, u16 compressed, 256-byte source path, 128-byte padding/cmd
  -> scene at offset 508: u32 tag, u64 size, then
     u32 flags, u32 ?, u32 ?, u32 ?, root node (name, mat4, children, meshes, metadata)
  mesh list: u32 count, then per mesh:
     u64 size (counted from the start of this field), aiString name,
     u32 primitiveTypes, u32 materialIndex, u32 components,
     [u32 n + n*vec3] positions / normals / tangents / bitangents,
     [u32 n + n*vec4] colors, [u32 ncomp + u32 n + n*vec3] uvs,
     u32 numFaces + numFaces * (u32 flag, u32 3, 3*u32 index), u32 numBones
  material list, right after the meshes: u32 count, then per material:
     u64 size (counted from the start of this field), u32 property count,
     properties: u64 size, aiString key, u32 semantic, u32 index, u32 type,
     u32 data length, data. '?mat.name' is the name and '$mat.uid' (8 bytes)
     the uid that Painter's texture sets (DataMaterial.sceneMaterialUID) use.
  A mesh's materialIndex points into this list, whose order needn't match the
  order of the texture sets in the document.
"""
import re
import struct

import numpy as np

HAS_POS, HAS_NRM, HAS_TAN = 0x1, 0x2, 0x4


class Mesh:
    def __init__(self, name):
        self.name = name
        self.positions = self.normals = self.uvs = None
        self.faces = None
        self.material = 0


class AssbinError(Exception):
    pass


def _find_mesh_list(d):
    """The mesh list follows the node tree; find '<u32 count><u64 size><u32 len><name>'
    whose first mesh's size lands on the next mesh's header."""
    for p in range(512, min(len(d) - 32, 2_000_000)):
        count = struct.unpack_from("<I", d, p)[0]
        if not 1 <= count <= 10000:
            continue
        size = struct.unpack_from("<Q", d, p + 4)[0]
        if not 64 < size < len(d):
            continue
        nlen = struct.unpack_from("<I", d, p + 12)[0]
        if not 0 <= nlen < 256:
            continue
        try:
            d[p + 16:p + 16 + nlen].decode("utf-8")
        except UnicodeDecodeError:
            continue
        prim = struct.unpack_from("<I", d, p + 16 + nlen)[0]
        if prim not in (1, 2, 4, 8, 12):
            continue
        end = p + 4 + size  # size counts from the start of the size field
        if count == 1 and end <= len(d):
            return p
        if end + 12 < len(d):
            nlen2 = struct.unpack_from("<I", d, end + 8)[0]
            if nlen2 < 256 and struct.unpack_from("<Q", d, end)[0] < len(d):
                return p
    raise AssbinError("mesh list not found")


def read(data):
    """The meshes of an assbin file."""
    return read_scene(data)[0]


def read_scene(data):
    """-> (meshes, materials). materials: one {"name", "uid"} dict per scene
    material, in the order mesh.material indexes; empty if the list can't be read."""
    meshes, end = _read_meshes(data)
    try:
        materials = _read_materials(data, end)
    except (struct.error, AssbinError, UnicodeDecodeError):
        materials = []
    return meshes, materials


def _read_materials(d, p):
    count = struct.unpack_from("<I", d, p)[0]
    p += 4
    if not 0 < count <= 10000:
        raise AssbinError("no material list after the meshes")
    out = []
    for _ in range(count):
        size = struct.unpack_from("<Q", d, p)[0]
        end = p + size
        if not 12 <= size <= len(d) - p:
            raise AssbinError("bad material size")
        nprops = struct.unpack_from("<I", d, p + 8)[0]
        q = p + 12
        mat = {"name": None, "uid": None}
        for _ in range(nprops):
            psize = struct.unpack_from("<Q", d, q)[0]
            if not 24 <= psize <= end - q:
                raise AssbinError("bad material property size")
            klen = struct.unpack_from("<I", d, q + 8)[0]
            key = d[q + 12:q + 12 + klen].decode("utf-8")
            r = q + 12 + klen
            _semantic, _index, ptype, dlen = struct.unpack_from("<4I", d, r)
            value = d[r + 16:r + 16 + dlen]
            if key == "?mat.name" and ptype == 3 and dlen >= 4:  # aiString: u32 length, bytes, NUL
                n = struct.unpack_from("<I", value)[0]
                mat["name"] = value[4:4 + n].decode("utf-8", "replace")
            elif key == "$mat.uid" and dlen == 8:
                mat["uid"] = struct.unpack("<Q", value)[0]
            q += psize
        if q != end:
            raise AssbinError("material properties don't fill the material")
        out.append(mat)
        p = end
    return out


def _read_meshes(data):
    d = data
    if not d.startswith(b"ASSIMP.binary-dump."):
        raise AssbinError("not an assbin file")
    compressed = struct.unpack_from("<H", d, 62)[0]
    if compressed:
        raise AssbinError("compressed assbin isn't supported yet")
    p = _find_mesh_list(d)
    count = struct.unpack_from("<I", d, p)[0]
    p += 4
    meshes = []
    for _ in range(count):
        size = struct.unpack_from("<Q", d, p)[0]
        start = p + 8
        end = p + size
        q = start
        nlen = struct.unpack_from("<I", d, q)[0]; q += 4
        m = Mesh(d[q:q + nlen].decode("utf-8", "replace")); q += nlen
        prim, m.material, comps = struct.unpack_from("<3I", d, q); q += 12

        def arr(width):
            nonlocal q
            n = struct.unpack_from("<I", d, q)[0]; q += 4
            a = np.frombuffer(d, "<f4", n * width, q).reshape(n, width).copy(); q += n * width * 4
            return a
        if comps & HAS_POS:
            m.positions = arr(3)
        if comps & HAS_NRM:
            m.normals = arr(3)
        if comps & HAS_TAN:
            arr(3); arr(3)
        for k in range(8):
            if comps & (0x10000 << k):
                arr(4)
        uvsets = []
        for k in range(8):
            if comps & (0x100 << k):
                ncomp = struct.unpack_from("<I", d, q)[0]; q += 4
                uvsets.append(arr(3)[:, :2])
        m.uvs = uvsets[0] if uvsets else None
        nf = struct.unpack_from("<I", d, q)[0]; q += 4
        faces = np.frombuffer(d, "<u4", nf * 5, q).reshape(nf, 5); q += nf * 20
        if not (faces[:, 1] == 3).all():
            raise AssbinError("mesh %s has non-triangle faces" % m.name)
        m.faces = faces[:, 2:5].astype(np.int64)
        m.quad_flag = faces[:, 0].copy()
        if q + 4 != end and q != end:
            raise AssbinError("mesh %s: parsed to %d, size says %d" % (m.name, q, end))
        meshes.append(m)
        p = end
    return meshes, p


def obj_name(name, fallback="Material"):
    """A name an OBJ line can carry: no spaces (readers split on them) and no '#'
    (which starts a comment)."""
    s = re.sub(r"[\s#]+", "_", str(name or "")).strip("_")
    return s or fallback


def write_obj(meshes, path, flip_v=False, material_of=None):
    """Write meshes to OBJ, one object per mesh; usemtl = material_of(mesh) or the mesh name.

    Faces only name the attributes their mesh has (v/vt/vn, v/vt, v//vn or v),
    and vt and vn indices count on from earlier meshes separately, so a mesh
    without UVs or normals doesn't make the file point at data it lacks.
    """
    with open(path, "w", encoding="utf-8", newline="\n") as f:
        f.write("# exported by PawBridge\n")
        nv = nt = nn = 0
        for i, m in enumerate(meshes):
            if m.positions is None or m.faces is None or not len(m.faces):
                continue
            count = len(m.positions)
            has_t = m.uvs is not None and len(m.uvs) == count
            has_n = m.normals is not None and len(m.normals) == count
            mat = material_of(m) if material_of else m.name
            f.write("o %s\nusemtl %s\n" % (obj_name(m.name, "mesh%d" % i), obj_name(mat)))
            np.savetxt(f, np.asarray(m.positions, np.float64)[:, :3], fmt="v %.7f %.7f %.7f")
            if has_t:
                uv = np.array(m.uvs, np.float64)[:, :2]
                if flip_v:
                    uv[:, 1] = 1 - uv[:, 1]
                np.savetxt(f, uv, fmt="vt %.7f %.7f")
            if has_n:
                np.savetxt(f, np.asarray(m.normals, np.float64)[:, :3], fmt="vn %.6f %.6f %.6f")
            idx = np.asarray(m.faces, np.int64)
            cols = [idx + nv + 1]
            if has_t:
                cols.append(idx + nt + 1)
            if has_n:
                cols.append(idx + nn + 1)
            corner = {(True, True): "%d/%d/%d", (True, False): "%d/%d",
                      (False, True): "%d//%d", (False, False): "%d"}[(has_t, has_n)]
            rows = np.stack(cols, axis=2).reshape(len(idx), -1)
            np.savetxt(f, rows, fmt="f " + " ".join([corner] * 3))
            nv += count
            nt += count if has_t else 0
            nn += count if has_n else 0
