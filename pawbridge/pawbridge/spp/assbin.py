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
"""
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
    return meshes


def write_obj(meshes, path, flip_v=False, material_of=None):
    """Write meshes to OBJ, one object per mesh; usemtl = material_of(mesh) or the mesh name."""
    with open(path, "w") as f:
        base = 1
        for m in meshes:
            f.write("o %s\nusemtl %s\n" % (m.name, material_of(m) if material_of else m.name))
            for v in m.positions:
                f.write("v %.7f %.7f %.7f\n" % tuple(v))
            if m.uvs is not None:
                for t in m.uvs:
                    f.write("vt %.7f %.7f\n" % (t[0], 1 - t[1] if flip_v else t[1]))
            if m.normals is not None:
                for n in m.normals:
                    f.write("vn %.6f %.6f %.6f\n" % tuple(n))
            for a, b, c in m.faces + base:
                f.write("f %d/%d/%d %d/%d/%d %d/%d/%d\n" % (a, a, a, b, b, b, c, c, c))
            base += len(m.positions)
