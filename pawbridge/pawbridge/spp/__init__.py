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


class SppError(Exception):
    pass


def open_container(path):
    """-> {dataset path: bytes} for everything in the HDF5 container."""
    try:
        import h5py
    except ImportError:
        raise SppError("reading .spp files needs the h5py package (pip install h5py)")
    out = {}
    with h5py.File(path, "r") as f:
        def visit(name, obj):
            if isinstance(obj, h5py.Dataset):
                out[name] = obj[()].tobytes()
        f.visititems(visit)
    return out


def decode_cache_texture(blob):
    """Texture-cache entry -> float32 array (H, W, C) in its stored units."""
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
    arr = np.frombuffer(raw, dtype).reshape(h, w, comps)
    if dtype == np.uint8:
        out = arr.astype(np.float32) / 255.0
    elif dtype == np.uint16:
        out = arr.astype(np.float32) / 65535.0
    else:
        out = arr.astype(np.float32)
    return out, meta


def to_pawpaint_map(channel, kind, arr):
    """Cached channel -> RGBA float32 in PawPaint's conventions."""
    h, w = arr.shape[:2]
    one = np.ones((h, w), np.float32)
    c = arr.shape[2]
    if kind == "color":
        rgb = arr[..., :3] if c >= 3 else np.repeat(arr[..., :1], 3, axis=2)
        return np.dstack([rgb, one])
    if kind == "signed":  # Painter: 0 = flat; PawPaint: mid gray = flat
        v = np.clip(0.5 + 0.5 * arr[..., 0], 0, 1)
        return np.dstack([v, v, v, one])
    if kind == "vector":
        n = arr[..., :3]
        if n.min() < 0:
            n = n * 0.5 + 0.5
        return np.dstack([np.clip(n, 0, 1), one])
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
        return "%d brush stroke(s)" % len(act.get("strokes", []) or [])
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
        self.uv_tiles = obj.get("useUVTiles", False)


class SppProject:
    def __init__(self, path):
        self.path = path
        self.warnings = []
        blobs = open_container(path)
        if "paint/document.bin" not in blobs:
            raise SppError("not a Substance Painter project (no paint/document.bin)")
        doc = Parser(blobs["paint/document.bin"]).parse_file()
        self.materials = [SppMaterial(m) for m in doc.get("materials", [])]
        # Mesh
        self.meshes = []
        if "paint/scene.assbin" in blobs:
            try:
                self.meshes = assbin.read(blobs["paint/scene.assbin"])
            except Exception as e:
                self.warnings.append("couldn't read the embedded mesh: %s" % e)
        # Cached channel results
        for m in self.materials:
            prefix = "texture-cache/%s/" % m.uid
            entries = [k for k in blobs if k.startswith(prefix) and k.rsplit("/", 1)[-1].isdigit()]
            for k in sorted(entries):
                flag = int(k.rsplit("/", 1)[-1])
                if flag not in CHANNEL_FLAGS:
                    self.warnings.append("%s: unknown cached channel %d" % (m.name, flag))
                    continue
                cid, kind = CHANNEL_FLAGS[flag]
                try:
                    arr, meta = decode_cache_texture(blobs[k])
                    m.cached[cid] = to_pawpaint_map(cid, kind, arr)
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

    def material_name_of_mesh(self, mesh):
        if 0 <= mesh.material < len(self.materials):
            return self.materials[mesh.material].name
        return self.materials[0].name if self.materials else "Material"
