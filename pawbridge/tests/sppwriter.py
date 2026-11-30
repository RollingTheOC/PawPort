"""Write small synthetic Substance Painter .spp files for tests.

Builds the parts PawBridge reads, as laid out in docs/SPP_FORMAT.md: an HDF5
container with paint/document.bin (Painter's tagged binary), paint/scene.assbin
(Painter's variant of Assimp's binary dump) and texture-cache entries (a
QDataStream header followed by an LZ4 block). Each writer is the inverse of
the matching reader in pawbridge/spp, so a real .spp isn't needed to test them.
"""

import struct

import numpy as np

MAGIC = b"\xdd\x2f\x7c\x1b"
FIXED = {0x01: "<f", 0x02: "<2f", 0x03: "<3f", 0x04: "<4f", 0x05: "<i", 0x06: "<2i",
         0x0a: "<?", 0x0b: "<I", 0x0d: "<9f", 0x0e: "<16f", 0x0f: "<Q", 0x15: "<q"}

# GL internal formats used by Painter's texture cache
SRGB8_ALPHA8, RGB8, RG8, RG16F, RGBA16F = 35907, 32849, 33323, 33327, 34842


class Obj:
    """A Data* object: class name plus fields, written in the given order."""

    def __init__(self, cls, **fields):
        self.cls, self.fields = cls, fields


class Typed:
    """A value written with an explicit type byte (u64 uids, ivec2, ...)."""

    def __init__(self, type_byte, value):
        self.t, self.v = type_byte, value


def u64(v):
    return Typed(0x0c, v)


def ivec2(a, b):
    return Typed(0x06, (a, b))


class _Doc:
    def __init__(self):
        self.b = bytearray()

    def name(self, s):
        e = s.encode("utf-8")
        self.b += struct.pack("<I", len(e)) + e

    def put(self, v):
        if isinstance(v, Typed):
            t, v = v.t, v.v
        elif isinstance(v, Obj) or v is None:
            t = 0x12
        elif isinstance(v, list):
            t = 0x11
        elif isinstance(v, str):
            t = 0x10
        elif isinstance(v, bool):
            t = 0x0a
        elif isinstance(v, int):
            t = 0x05
        elif isinstance(v, float):
            t = 0x01
        elif isinstance(v, tuple):
            t = {2: 0x02, 3: 0x03, 4: 0x04}[len(v)]
        else:
            raise TypeError("can't write %r" % (v,))
        self.b.append(t)
        b = self.b
        if t in (0x12, 0x14):
            if v is None:
                b.append(0xFF)
                return
            b.append(0)
            at = len(b)
            b += b"\0\0\0\0"            # absolute end offset, patched below
            self.name(v.cls)
            b += struct.pack("<H", len(v.fields))
            for key, x in v.fields.items():
                self.name(key)
                self.put(x)
            struct.pack_into("<I", b, at, len(b))
        elif t in (0x11, 0x13):
            at = len(b)
            b += b"\0\0\0\0"
            b += struct.pack("<I", len(v))
            for x in v:
                self.put(x)
            struct.pack_into("<I", b, at, len(b))
        elif t == 0x10:
            self.name(v)
        elif t == 0x09:
            b += struct.pack("<q", v)
        elif t == 0x0c:
            b += struct.pack("<Q", v)
        else:
            b += struct.pack(FIXED[t], *(v if isinstance(v, tuple) else (v,)))


def document(root, fmt=0):
    """Painter tagged-binary file holding one root value, in format 0 (older
    Painter) or format 1 (newer Painter). Channels are given by flag either way;
    format 1 stores them by bit, as Painter does."""
    if fmt == 1:
        return _DocV1().file(root)
    d = _Doc()
    d.b += MAGIC + struct.pack("<II", 0, 0x50)
    d.put(root)
    return bytes(d.b)


# Lists Painter writes as arrays of same-class items sharing one schema (0x11 in format 1)
STRUCT_LISTS = ("perChannelBlending", "additionalMaps")


class _DocV1:
    """Format 1: class schemas (field names and types) written once and then
    referred to by index; values untagged; 4-byte ints; 128-bit channel masks."""

    def __init__(self):
        self.b = bytearray()
        self.schemas = {}

    def name(self, s):
        e = s.encode("utf-8")
        self.b += struct.pack("<I", len(e)) + e

    def file(self, root):
        self.b += MAGIC + struct.pack("<II", 1, 0x5b) + struct.pack("<II", 0x12, 0)
        self.obj(root)
        struct.pack_into("<I", self.b, 16, len(self.schemas))
        return bytes(self.b)

    @staticmethod
    def typed(cls, key, v):
        """(type, value) for a field, converting format 0 channel flags to format 1."""
        if key == "channelTypes":
            return 0x16, int(v.v if isinstance(v, Typed) else v)
        if cls == "DataChannel" and key == "type":
            flag = int(v.v if isinstance(v, Typed) else v)
            return 0x09, flag.bit_length() - 1
        if isinstance(v, Typed):
            return (0x09 if v.t == 0x15 else v.t), v.v
        if isinstance(v, Obj) or v is None:
            return 0x12, v
        if isinstance(v, list):
            return (0x11 if key in STRUCT_LISTS else 0x13), v
        if isinstance(v, str):
            return 0x10, v
        if isinstance(v, bool):
            return 0x0a, v
        if isinstance(v, int):
            return 0x05, v
        if isinstance(v, float):
            return 0x01, v
        if isinstance(v, tuple):
            return {2: 0x02, 3: 0x03, 4: 0x04}[len(v)], v
        raise TypeError("can't write %r" % (v,))

    def schema(self, o):
        """Writes o's schema (or its index) and returns its fields as (key, type, value)."""
        fields = [(k,) + self.typed(o.cls, k, v) for k, v in o.fields.items()]
        key = (o.cls, tuple((k, t) for k, t, _ in fields))
        if key in self.schemas:
            self.b += struct.pack("<I", self.schemas[key])
        else:
            self.schemas[key] = len(self.schemas)
            self.b += struct.pack("<I", 0xFFFFFFFF)
            self.name(o.cls)
            self.b += struct.pack("<I", len(fields))
            for k, t, _ in fields:
                self.name(k)
                self.b += struct.pack("<I", t)
        return fields

    def obj(self, o):
        if o is None:
            self.b += struct.pack("<I", 0)
            return
        at = len(self.b)
        self.b += b"\0\0\0\0"                 # absolute end offset, patched below
        for _, t, v in self.schema(o):
            self.value(t, v)
        struct.pack_into("<I", self.b, at, len(self.b))

    def value(self, t, v):
        b = self.b
        if t in (0x12, 0x14):
            self.obj(v)
        elif t == 0x13:
            b += struct.pack("<I", len(v))
            for o in v:
                self.obj(o)
        elif t == 0x11:
            b += struct.pack("<I", len(v))
            if v:
                shape = [(k, t2) for k, t2, _ in self.schema(v[0])]
                for o in v:
                    fields = [(k,) + self.typed(o.cls, k, w) for k, w in o.fields.items()]
                    assert [(k, t2) for k, t2, _ in fields] == shape, "items of one list share a schema"
                    for _, t2, w in fields:
                        self.value(t2, w)
        elif t == 0x10:
            self.name(v)
        elif t == 0x09:
            b += struct.pack("<i", v)
        elif t == 0x0c:
            b += struct.pack("<Q", v)
        elif t == 0x16:
            b += int(v).to_bytes(16, "little")
        else:
            b += struct.pack(FIXED[t], *(v if isinstance(v, tuple) else (v,)))


def cache_list(bits):
    """A texture-cache folder's "list" (format 1): the current entries' channel bits."""
    return b"".join(int(n).to_bytes(16, "big") for n in bits)


def assbin(meshes, materials=()):
    """meshes: dicts with name, positions (N, 3), faces (M, 3), material (an index
    into materials), and optional normals (N, 3) and uvs (N, 2).
    materials: the scene's material list, as (name, uid or None) pairs."""
    head = bytearray(b"ASSIMP.binary-dump.Sat Nov 28 12:00:00 2026".ljust(44, b"\0"))
    head += struct.pack("<4I", 1, 7, 0, 0)      # version info
    head += struct.pack("<HH", 0, 0)            # shortened, compressed
    head = head.ljust(600, b"\0")               # source path, padding, scene header, node tree
    out = head + struct.pack("<I", len(meshes))
    for m in meshes:
        pos = np.asarray(m["positions"], "<f4").reshape(-1, 3)
        nrm, uvs = m.get("normals"), m.get("uvs")
        comps = 0x1 | (0x2 if nrm is not None else 0) | (0x100 if uvs is not None else 0)
        name = m["name"].encode("utf-8")
        body = struct.pack("<I", len(name)) + name + struct.pack("<3I", 4, m.get("material", 0), comps)
        body += struct.pack("<I", len(pos)) + pos.tobytes()
        if nrm is not None:
            body += struct.pack("<I", len(pos)) + np.asarray(nrm, "<f4").reshape(-1, 3).tobytes()
        if uvs is not None:
            uv3 = np.zeros((len(pos), 3), "<f4")
            uv3[:, :2] = np.asarray(uvs, "<f4").reshape(-1, 2)
            body += struct.pack("<II", 2, len(pos)) + uv3.tobytes()
        faces = np.asarray(m["faces"], np.int64).reshape(-1, 3)
        rows = np.zeros((len(faces), 5), "<u4")
        rows[:, 0], rows[:, 1], rows[:, 2:] = 1, 3, faces
        body += struct.pack("<I", len(faces)) + rows.tobytes()
        body += struct.pack("<I", 0)            # bones
        out += struct.pack("<Q", 8 + len(body)) + body
    if materials:
        out += struct.pack("<I", len(materials))
        for name, uid in materials:
            props = [_material_property("?mat.name", 3, struct.pack("<I", len(name.encode("utf-8")))
                                        + name.encode("utf-8") + b"\0"),
                     _material_property("$clr.diffuse", 1, struct.pack("<3f", 0.8, 0.8, 0.8))]
            if uid is not None:
                props.append(_material_property("$mat.uid", 5, struct.pack("<Q", uid)))
            body = struct.pack("<I", len(props)) + b"".join(props)
            out += struct.pack("<Q", 8 + len(body)) + body
    return bytes(out + b"\0" * 16)              # animations, textures, ... counts


def _material_property(key, ptype, data):
    k = key.encode("utf-8")
    body = struct.pack("<I", len(k)) + k + struct.pack("<4I", 0, 0, ptype, len(data)) + data
    return struct.pack("<Q", 8 + len(body)) + body


def _qstring(s):
    e = s.encode("utf-16-be")
    return struct.pack(">I", len(e)) + e


def cache_texture(arr, internal_format):
    """Texture-cache entry for an image array (H, W, C, top row first) already in
    the format's dtype. Stored bottom row first, as Painter stores GL textures."""
    import lz4.block
    arr = np.ascontiguousarray(arr[::-1])
    raw = arr.tobytes()
    meta = {"width": arr.shape[1], "height": arr.shape[0], "internalFormat": internal_format,
            "bufferSize": len(raw), "compression": "lz4", "version": 1}
    out = struct.pack(">I", len(meta))
    for key, v in meta.items():
        out += _qstring(key)
        if isinstance(v, str):
            out += struct.pack(">IB", 10, 0) + _qstring(v)
        else:
            out += struct.pack(">IBi", 2, 0, v)
    comp = lz4.block.compress(raw, store_size=False)
    return out + struct.pack(">I", len(comp)) + comp


def write(path, blobs):
    """blobs: {dataset path: bytes} -> an HDF5 .spp container."""
    import h5py
    with h5py.File(path, "w") as f:
        for name, data in blobs.items():
            f.create_dataset(name, data=np.frombuffer(data, np.uint8))


# ---------------------------------------------------------------- layer helpers

def uniform_fill(channel_flag, color):
    return Obj("DataActionFill", sources=[Obj("DataSourceUniform", channelTypes=channel_flag,
                                               color=tuple(float(c) for c in color), opacity=1.0)])


def procedural_fill(sbsar):
    return Obj("DataActionFill", sources=[Obj("DataSourceProcedural", procedural=Obj(
        "DataProcedural", urlToSbsRes="resource://%s?version=1" % sbsar))])


def strokes(n):
    return Obj("DataActionPaint", strokes=[Obj("DataStroke", randomSeed=i) for i in range(n)])


def decal(n):
    return Obj("DataActionDecal", hits=[Obj("DataDecalHitPunctual", granularity=2) for _ in range(n)])


def blending(mode, opacity, channel_flag):
    """A per-channel blend entry (Painter ids: 4 Multiply, 8 Screen)."""
    return Obj("DataBlending", blendingMode=mode, channelTypes=u64(channel_flag), opacity=float(opacity))


def layer(label, actions=(), mask=(), enabled=True, blend=()):
    return Obj("DataLayerColor", label=label, enabled=enabled,
               actions=Obj("DataStackActions", items=list(actions)),
               maskActions=Obj("DataStackActions", items=list(mask)) if mask else None,
               maskEnabled=bool(mask), perChannelBlending=list(blend))


def multi_fill(**channel_values):
    """A fill setting several channels: multi_fill(**{"1": (r, g, b), "2": (h,)}) by channel flag."""
    return Obj("DataActionFill", sources=[
        Obj("DataSourceUniform", channelTypes=int(flag), color=tuple(float(c) for c in (v + (0.0,) * 3)[:3]),
            opacity=1.0) for flag, v in channel_values.items()])


def group(label, children, enabled=True):
    return Obj("DataLayerGroup", label=label, enabled=enabled,
               subStack=Obj("DataStackLayers", items=list(children)))


def material(name, uid, size_log2, channel_flags, layers):
    stack = Obj("DataMaterialStack",
                channels=[Obj("DataChannel", type=u64(f), format=0) for f in channel_flags],
                stack=Obj("DataStackLayers", items=list(layers)))
    return Obj("DataMaterial", sceneMaterialName=name, sceneMaterialUID=u64(uid),
               resolutionLog2=ivec2(size_log2, size_log2), stacks=[stack], useUVTiles=False)
