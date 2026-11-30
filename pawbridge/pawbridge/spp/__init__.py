"""Read Substance 3D Painter .spp project files directly (no Painter needed).

What an .spp holds (reverse engineered from real files):
  * an HDF5 container;
  * paint/document.bin: the layer stack in Painter's tagged binary format
    (see sppdoc.py). Layers are *recipes*: fill colours, procedural (.sbsar)
    sources, brush strokes and polygon-fill clicks, not pixels;
  * paint/scene.assbin: the mesh, in a variant of Assimp's binary format
    (see assbin.py);
  * texture-cache/<material uid>/<stack>/<channel>: Painter's last computed
    result per channel, LZ4-compressed GL textures. This is the exact final
    look and is what PawBridge imports as pixels.
"""

import struct

import numpy as np

from . import assbin
from .qds import Reader as QReader
from .sppdoc import Obj, Parser

# Painter channel bit flags -> (PawPaint channel id, kind)
CHANNEL_FLAGS = {
    1: ("albedo", "color"), 2: ("height", "signed"), 4: ("specular", "color"),
    8: ("opacity", "scalar"), 16: ("emission", "color"), 32: ("displacement", "signed"),
    64: ("glossiness", "scalar"), 128: ("roughness", "scalar"), 8192: ("metallic", "scalar"),
    4194304: ("normal", "vector"),
}
CHANNEL_KINDS = {cid: kind for cid, kind in CHANNEL_FLAGS.values()}
# GL internal format -> (numpy dtype, components)
GL_FORMATS = {
    35907: (np.uint8, 4),    # SRGB8_ALPHA8
    32856: (np.uint8, 4),    # RGBA8
    32849: (np.uint8, 3),    # RGB8
    35905: (np.uint8, 3),    # SRGB8
    33321: (np.uint8, 1),    # R8
    33323: (np.uint8, 2),    # RG8
    33322: (np.uint16, 1),   # R16
    33324: (np.uint16, 2),   # RG16
    33325: (np.float16, 1),  # R16F
    33327: (np.float16, 2),  # RG16F
    34843: (np.float16, 3),  # RGB16F
    34842: (np.float16, 4),  # RGBA16F
    33326: (np.float32, 1),  # R32F
    33328: (np.float32, 2),  # RG32F
    34837: (np.float32, 3),  # RGB32F
    34836: (np.float32, 4),  # RGBA32F
}


SRGB_FORMATS = (35907, 35905)


def lin_to_srgb(x):
    x = np.clip(x, 0, 1)
    return np.where(x <= 0.0031308, x * 12.92, 1.055 * np.power(x, 1 / 2.4) - 0.055)


def srgb_to_lin(x):
    x = np.clip(x, 0, 1)
    return np.where(x <= 0.04045, x / 12.92, np.power((x + 0.055) / 1.055, 2.4))


def srgb_in_pawpaint(channel):
    """Whether PawPaint keeps a colour channel as sRGB values. Only Base Color: its
    pbr.frag decodes albedo with pow(c, 2.2) and uses emission as it is (linear)."""
    return channel == "albedo"


class SppError(Exception):
    pass


def open_container(path, select=None):
    """-> {dataset path: bytes} for the datasets in the HDF5 container that
    select(path) accepts (all of them by default)."""
    try:
        import h5py
    except ImportError:
        raise SppError("reading .spp files needs the h5py package (pip install h5py)")
    out = {}
    try:
        f = h5py.File(path, "r")
    except OSError as e:
        raise SppError("not a Substance Painter project, or the file is damaged (%s)" % e)
    with f:
        def visit(name, obj):
            if isinstance(obj, h5py.Dataset) and (select is None or select(name)):
                out[name] = obj[()].tobytes()
        f.visititems(visit)
    return out


def _needed(name):
    """Datasets PawBridge uses. The rest (resources/*.sbsar, images) can be
    hundreds of megabytes, so they aren't read."""
    return name in ("paint/document.bin", "paint/scene.assbin") or name.startswith("texture-cache/")


def _listed_cache_entries(blobs, entries):
    """The texture-cache entries Painter lists as current.

    Newer Painter names cache entries by channel bit (format 1 documents), and
    a project saved by an older Painter first keeps its flag-named entries
    (1, 128, 8192, ...) next to them. The two schemes share names (1 is Base
    Color by flag but Height by bit), so only the ones in the folder's "list"
    count: one 16-byte big-endian channel bit per current entry.
    """
    keep = []
    for k in entries:
        folder, name = k.rsplit("/", 1)
        listing = blobs.get(folder + "/list")
        if listing is None or len(listing) % 16:
            keep.append(k)  # no usable list: take what's there
            continue
        bits = {int.from_bytes(listing[i:i + 16], "big") for i in range(0, len(listing), 16)}
        if int(name) in bits:
            keep.append(k)
    return keep


def decode_cache_texture(blob):
    """Texture-cache entry -> float32 array (H, W, C) in its stored units, top row
    first like an image file.

    The cache holds OpenGL texture data, which starts with the bottom row (v = 0),
    so the rows are flipped. Checked on a real project: read unflipped, its
    roughness and height edges miss the UV island borders; flipped, they follow them.
    """
    import lz4.block
    r = QReader(blob)
    meta = r.vmap()
    if meta.get("compression") != "lz4":
        raise SppError("unknown texture-cache compression %r" % meta.get("compression"))
    fmt = meta.get("internalFormat")
    if fmt not in GL_FORMATS:
        raise SppError("unknown texture format %r" % fmt)
    dtype, comps = GL_FORMATS[fmt]
    raw = lz4.block.decompress(blob[r.p + 4:], uncompressed_size=meta["bufferSize"])
    w, h = meta["width"], meta["height"]
    arr = np.frombuffer(raw, dtype).reshape(h, w, comps)[::-1]  # bottom-first GL rows -> top-first
    if dtype == np.uint8:
        out = arr.astype(np.float32) / 255.0
    elif dtype == np.uint16:
        out = arr.astype(np.float32) / 65535.0
    else:
        out = arr.astype(np.float32)
    return out, meta


def is_float_format(internal_format):
    return GL_FORMATS.get(internal_format, (np.uint8, 0))[0] in (np.float16, np.float32)


def to_pawpaint_map(channel, kind, arr, is_float=True, srgb=False):
    """Cached channel -> RGBA float32 in PawPaint's conventions.

    is_float: the cache stored floats rather than normalized integers, which
    for height means signed values (-1..1, 0 = flat). Decided by the stored
    format, not by the values. Normal maps are stored encoded either way.
    srgb: the cache's format is an sRGB one (its values are sRGB-encoded).
    Colour channels are converted to what PawPaint keeps: sRGB for Base Color,
    linear for the rest.
    """
    h, w = arr.shape[:2]
    one = np.ones((h, w), np.float32)
    c = arr.shape[2]
    if kind == "color":
        rgb = np.clip(arr[..., :3] if c >= 3 else np.repeat(arr[..., :1], 3, axis=2), 0, 1)
        if srgb_in_pawpaint(channel) and not srgb:
            rgb = lin_to_srgb(rgb)
        elif srgb and not srgb_in_pawpaint(channel):
            rgb = srgb_to_lin(rgb)
        return np.dstack([rgb.astype(np.float32), one])
    if kind == "signed":  # Painter: 0 = flat; PawPaint: mid gray = flat
        v = arr[..., 0]
        v = np.clip(0.5 + 0.5 * v if is_float else v, 0, 1)
        return np.dstack([v, v, v, one])
    if kind == "vector":
        # Stored encoded, float formats too: flat is (0.5, 0.5, 1). A detailed
        # map has no negative values, and its x and y centre on 0.5. Texels no
        # layer wrote (alpha 0, all zero) are flat.
        n = np.clip(arr[..., :3] if c >= 3 else np.dstack([arr[..., :1]] * 3), 0, 1)
        if c == 4:
            n = np.where((arr[..., 3] <= 0)[..., None], np.array([0.5, 0.5, 1.0], np.float32), n)
        return np.dstack([n.astype(np.float32), one])
    v = np.clip(arr[..., 0], 0, 1)
    return np.dstack([v, v, v, one])


class SppLayerInfo:
    """A Painter layer as described by the document (no pixels)."""

    def __init__(self, obj, channels):
        self.obj = obj
        self.name = obj.get("label") or "(unnamed)"
        self.is_group = obj.cls == "DataLayerGroup"
        self.enabled = bool(obj.get("enabled", True))
        self.children = []
        self.fills = {}      # channel id -> colour tuple (linear) from uniform sources
        self.content = []    # human-readable content summary
        self.mask = []       # human-readable mask summary
        for act in _actions(obj.get("actions")):
            for s in act.get("sources", []) or []:
                if isinstance(s, Obj) and s.cls == "DataSourceUniform":
                    for flag, (cid, _) in CHANNEL_FLAGS.items():
                        if s.get("channelTypes", 0) & flag and flag in channels:
                            self.fills[cid] = s.get("color")
            self.content.append(_describe(act))
        self.mask = [_describe(a) for a in _actions(obj.get("maskActions"))]
        sub = obj.get("subStack")
        if isinstance(sub, Obj):
            self.children = [SppLayerInfo(o, channels) for o in sub.get("items", [])]

    def summary(self):
        parts = []
        if self.fills:
            parts.append("fill " + ", ".join("%s %s" % (k, tuple(round(x, 3) for x in v))
                                             for k, v in self.fills.items()))
        other = [c for c in self.content if not (c == "fill" and self.fills)]
        if other:
            parts.append("; ".join(other))
        if self.mask:
            parts.append("mask: " + "; ".join(self.mask))
        return " | ".join(parts)


def _actions(stack):
    """Flatten a DataStackActions (with nested groups) into actions."""
    out = []
    if not isinstance(stack, Obj):
        return out
    for it in stack.get("items", []) or []:
        if not isinstance(it, Obj):
            continue
        if it.cls == "DataActionGroup":
            out.extend(_actions(it.get("subStack")))
        else:
            out.append(it)
    return out


def _describe(act):
    kind = act.cls.replace("DataAction", "")
    if kind == "Paint":
        return "%d brush stroke(s)" % (len(act.get("strokes") or []) + len(act.get("strokes3D") or []))
    if kind == "Decal":
        return "polygon fill (%d click(s))" % len(act.get("hits", []) or [])
    if kind == "Fill":
        for s in act.get("sources", []) or []:
            if isinstance(s, Obj) and s.cls == "DataSourceProcedural":
                url = s["procedural"].get("urlToSbsRes", "")
                return "procedural '%s'" % url.split("/")[-1].split("?")[0]
        return "fill"
    return kind.lower()


class SppMaterial:
    def __init__(self, obj):
        self.obj = obj
        self.name = obj.get("sceneMaterialName") or "Material"
        self.uid = obj.get("sceneMaterialUID")
        rl = obj.get("resolutionLog2") or (11, 11)
        self.resolution = (1 << rl[0], 1 << rl[1])
        stack = (obj.get("stacks") or [None])[0]
        self.channel_flags = [c["type"] for c in stack.get("channels", [])] if stack else []
        self.layers = [SppLayerInfo(o, self.channel_flags) for o in stack["stack"].get("items", [])] if stack else []
        self.cached = {}   # PawPaint channel id -> RGBA float32
        self.cache_keys = {}  # PawPaint channel id -> the texture-cache dataset it was read from
        self.uv_tiles = obj.get("useUVTiles", False)


class SppProject:
    def __init__(self, path):
        self.path = path
        self.warnings = []
        blobs = open_container(path, _needed)
        if "paint/document.bin" not in blobs:
            raise SppError("not a Substance Painter project (no paint/document.bin)")
        parser = Parser(blobs["paint/document.bin"])
        try:
            doc = parser.parse_file()
        except Exception as e:
            raise SppError("couldn't read this project's layer stack (Painter document format %s): %s"
                           % (".".join(map(str, getattr(parser, "version", ()))) or "?", e))
        # Format 1 numbers a channel by its bit (albedo 0, metallic 13), format 0
        # by the flag 1 << bit. Flags are used from here on. Channel masks
        # (channelTypes) are bit sets in both.
        by_bit = parser.version[0] >= 1
        if by_bit:
            for m in doc.get("materials", []) or []:
                for st in m.get("stacks") or []:
                    for c in (st.get("channels") or []) if isinstance(st, Obj) else []:
                        if isinstance(c.get("type"), int) and 0 <= c["type"] < 128:
                            c["type"] = 1 << c["type"]
        self.materials = [SppMaterial(m) for m in doc.get("materials", [])]
        # Mesh, and the scene's own material list its meshes point into
        self.meshes, self.scene_materials = [], []
        if "paint/scene.assbin" in blobs:
            try:
                self.meshes, self.scene_materials = assbin.read_scene(blobs["paint/scene.assbin"])
            except Exception as e:
                self.warnings.append("couldn't read the embedded mesh: %s" % e)
            if self.meshes and not self.scene_materials and len(self.materials) > 1:
                self.warnings.append("couldn't read the mesh's material list; meshes are matched to "
                                     "texture sets by position, which may be wrong")
        # Cached channel results
        for m in self.materials:
            prefix = "texture-cache/%s/" % m.uid
            entries = [k for k in blobs if k.startswith(prefix) and k.rsplit("/", 1)[-1].isdigit()]
            if by_bit:
                entries = _listed_cache_entries(blobs, entries)
            for k in sorted(entries):
                n = int(k.rsplit("/", 1)[-1])
                flag = (1 << n if n < 128 else 0) if by_bit else n
                if flag not in CHANNEL_FLAGS:
                    self.warnings.append("%s: unknown cached channel %d" % (m.name, n))
                    continue
                cid, kind = CHANNEL_FLAGS[flag]
                try:
                    arr, meta = decode_cache_texture(blobs[k])
                    m.cached[cid] = to_pawpaint_map(cid, kind, arr,
                                                    is_float_format(meta.get("internalFormat")),
                                                    meta.get("internalFormat") in SRGB_FORMATS)
                    m.cache_keys[cid] = k
                except Exception as e:
                    self.warnings.append("%s: couldn't decode cached %s: %s" % (m.name, cid, e))
            missing = [CHANNEL_FLAGS[f][0] for f in m.channel_flags
                       if f in CHANNEL_FLAGS and CHANNEL_FLAGS[f][0] not in m.cached]
            if not m.cached:
                self.warnings.append("%s: this .spp has no cached textures (open and save it in Painter "
                                     "once to create them)" % m.name)
            elif missing:
                self.warnings.append("%s: no cached result for %s (left at PawPaint's defaults)"
                                     % (m.name, ", ".join(missing)))

    def material_of_mesh(self, mesh):
        """The texture set (SppMaterial) a mesh is painted with, or None.

        mesh.material indexes the scene's material list, not the document's
        texture sets, and the two orders can differ. The scene material's uid
        (then its name) says which texture set it is.
        """
        if 0 <= mesh.material < len(self.scene_materials):
            sm = self.scene_materials[mesh.material]
            for key, attr in (("uid", "uid"), ("name", "name")):
                if sm.get(key) is not None:
                    for m in self.materials:
                        if getattr(m, attr) == sm[key]:
                            return m
        if 0 <= mesh.material < len(self.materials):
            return self.materials[mesh.material]
        return self.materials[0] if self.materials else None

    def material_name_of_mesh(self, mesh):
        m = self.material_of_mesh(mesh)
        return m.name if m is not None else "Material"
