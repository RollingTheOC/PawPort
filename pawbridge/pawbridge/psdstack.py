"""Load Substance 3D Painter layered PSD exports into one layer tree.

Painter writes one PSD per channel (Robot_Body_BaseColor.psd,
Robot_Body_Roughness.psd, ...), each holding the same layer stack. This module
groups those files into texture sets and merges their trees, so one layer
node carries its pixels for every channel.
"""

import os
import re

import numpy as np
from PIL import Image
from psd_tools import PSDImage

# File-name suffix (lowercase) -> PawPaint channel id
CHANNEL_SUFFIXES = {
    "basecolor": "albedo", "base_color": "albedo", "albedo": "albedo",
    "diffuse": "albedo", "color": "albedo",
    "roughness": "roughness",
    "metallic": "metallic", "metalness": "metallic",
    "normal": "normal", "normal_opengl": "normal", "normal_directx": "normal",
    "height": "height", "displacement": "height",
    "emissive": "emission", "emission": "emission",
}
BUILTIN_KINDS = {"albedo": "color", "roughness": "scalar", "metallic": "scalar",
                 "normal": "vector", "height": "signed", "emission": "color"}
DEFAULTS = {"albedo": (0.5, 0.5, 0.5), "roughness": (0.5,) * 3, "metallic": (0.0,) * 3,
            "normal": (0.5, 0.5, 1.0), "height": (0.5,) * 3, "emission": (0.0,) * 3}
CHANNEL_ORDER = ["albedo", "roughness", "metallic", "normal", "height", "emission"]
PREVIEW_MAX = 1024


def parse_filename(path):
    """-> (texture_set, channel_id, tile, normal_convention) or None."""
    stem = os.path.splitext(os.path.basename(path))[0]
    tile = 1001
    m = re.match(r"^(.*?)[._](1\d\d\d)$", stem)
    if m:
        stem, tile = m.group(1), int(m.group(2))
    low = stem.lower()
    for suffix in sorted(CHANNEL_SUFFIXES, key=len, reverse=True):
        if low.endswith("_" + suffix):
            conv = "directx" if "directx" in suffix else ("opengl" if "opengl" in suffix else None)
            return stem[: -len(suffix) - 1], CHANNEL_SUFFIXES[suffix], tile, conv
    if "_" in stem:  # custom channel, e.g. Robot_Body_Opacity
        base, suffix = stem.rsplit("_", 1)
        cid = re.sub(r"[^a-z0-9_]", "_", suffix.lower())
        if cid and cid[0].isalpha():
            return base, cid[:32], tile, None
    return None


def to_rgba(arr):
    """psd-tools numpy() output -> float32 (H, W, 4)."""
    if arr is None:
        return None
    arr = np.asarray(arr, dtype=np.float32)
    if arr.ndim == 2:
        arr = arr[..., None]
    c = arr.shape[2]
    if c == 1:
        return np.dstack([arr, arr, arr, np.ones_like(arr)])
    if c == 2:
        return np.dstack([arr[..., :1]] * 3 + [arr[..., 1:2]])
    if c == 3:
        return np.dstack([arr, np.ones(arr.shape[:2] + (1,), np.float32)])
    return arr[..., :4]


class Crop:
    """A rectangle of pixels placed on the texture."""

    def __init__(self, data, left, top):
        self.data, self.left, self.top = data, int(left), int(top)

    def place(self, width, height, background):
        """Full-canvas copy; background fills everything outside the crop."""
        shape = (height, width) + self.data.shape[2:]
        out = np.empty(shape, self.data.dtype)
        out[...] = background
        h, w = self.data.shape[:2]
        x0, y0 = max(self.left, 0), max(self.top, 0)
        x1, y1 = min(self.left + w, width), min(self.top + h, height)
        if x1 > x0 and y1 > y0:
            out[y0:y1, x0:x1] = self.data[y0 - self.top:y1 - self.top, x0 - self.left:x1 - self.left]
        return out


class LayerNode:
    _uid = 0

    def __init__(self, name, is_group, parent=None):
        LayerNode._uid += 1
        self.uid = LayerNode._uid
        self.name, self.is_group, self.parent = name, is_group, parent
        self.children = []          # bottom first, like PSD
        self.visible = True         # as exported from Painter
        self.user_visible = True    # toggled in the app
        self.mask_enabled = True
        self.blend = {}             # channel -> psd blend name ("normal", "multiply", ...)
        self.opacity = {}           # channel -> 0..1
        self.sources = {}           # channel -> {tile: psd layer}
        self.mask_layer = None      # psd layer whose mask we use
        self.note = ""              # extra info shown in the app
        self.mask_disabled_in_psd = False
        self._cache = {}

    # --- tree helpers
    def path(self):
        n, out = self, []
        while n is not None and n.name is not None:
            out.append(n.name)
            n = n.parent
        return "/".join(reversed(out))

    def walk(self):
        """Pre-order, bottom first."""
        for c in self.children:
            yield c
            if c.is_group:
                yield from c.walk()

    def effective_visible(self):
        n = self
        while n is not None and n.name is not None:
            if not n.user_visible:
                return False
            n = n.parent
        return True

    def primary_channel(self):
        for ch in CHANNEL_ORDER:
            if ch in self.blend:
                return ch
        return sorted(self.blend)[0] if self.blend else "albedo"

    # --- pixels
    def crop(self, channel, tile=1001):
        """Full-resolution float32 RGBA crop of this layer for a channel."""
        layer = self.sources.get(channel, {}).get(tile)
        if layer is None:
            return None
        key = ("crop", channel, tile)
        if key not in self._cache:
            data = None
            try:
                data = to_rgba(layer.numpy())
            except Exception:
                try:
                    data = np.asarray(layer.topil().convert("RGBA"), np.float32) / 255.0
                except Exception:
                    data = None
            if data is None or data.size == 0:
                self._cache[key] = None
            else:
                self._cache[key] = Crop(data, layer.left, layer.top)
        return self._cache[key]

    def has_mask(self):
        return self.mask_layer is not None

    def mask_crop(self):
        """(Crop of float32 mask values, background value) or (None, 1.0)."""
        if self.mask_layer is None:
            return None, 1.0
        key = ("mask",)
        if key not in self._cache:
            m = self.mask_layer.mask
            img = m.topil()
            data = np.asarray(img.convert("L"), np.float32) / 255.0 if img is not None else None
            bg = float(m.background_color) / 255.0
            self._cache[key] = (Crop(data, m.left, m.top) if data is not None else None, bg)
        return self._cache[key]

    def drop_cache(self):
        self._cache = {}


def _mask_is_trivial(layer, size):
    """An all-white mask changes nothing; some apps add one to every layer."""
    try:
        m = layer.mask
        if m is None:
            return True
        img = m.topil()
        inside_white = img is None or np.asarray(img.convert("L")).min() == 255
        if not inside_white:
            return False
        if m.background_color == 255:
            return True
        l, t, r, b = m.bbox
        return l <= 0 and t <= 0 and r >= size[0] and b >= size[1]
    except Exception:
        return True


def _blend_name(layer):
    name = getattr(layer.blend_mode, "name", str(layer.blend_mode))
    return name.split(".")[-1].lower()


class TextureSet:
    def __init__(self, name):
        self.name = name
        self.root = LayerNode(None, True)
        self.files = {}          # (channel, tile) -> path
        self.kinds = {}          # channel -> kind
        self.conventions = {}    # channel -> "opengl"/"directx"
        self.depth = {}          # channel -> bits per channel
        self.size = None         # (width, height)
        self.tiles = []
        self.psds = {}
        self.warnings = []

    @property
    def channels(self):
        known = [c for c in CHANNEL_ORDER if c in self.kinds]
        return known + sorted(c for c in self.kinds if c not in CHANNEL_ORDER)

    def preview_size(self):
        w, h = self.size
        s = min(1.0, PREVIEW_MAX / float(max(w, h)))
        return max(1, int(round(w * s))), max(1, int(round(h * s)))

    def add_psd(self, path, channel, tile, convention):
        psd = PSDImage.open(path)
        size = (psd.width, psd.height)
        if self.size is None:
            self.size = size
        elif size != self.size:
            self.warnings.append("%s is %dx%d, the rest of %s is %dx%d; it will be resized on export"
                                 % (os.path.basename(path), size[0], size[1], self.name, *self.size))
        self.psds[(channel, tile)] = psd
        self.files[(channel, tile)] = path
        self.depth[channel] = max(self.depth.get(channel, 8), int(psd.depth))
        if channel not in self.kinds:
            if channel in BUILTIN_KINDS:
                self.kinds[channel] = BUILTIN_KINDS[channel]
            else:
                self.kinds[channel] = "scalar" if psd.color_mode.name.lower().startswith("gray") else "color"
        if convention:
            self.conventions[channel] = convention
        if tile not in self.tiles:
            self.tiles.append(tile)
            self.tiles.sort()
        self._merge(psd, self.root, channel, tile)

    def _merge(self, group, node, channel, tile):
        seen = {}
        insert_at = 0
        for layer in group:  # psd-tools iterates bottom to top
            name = layer.name or "Layer"
            seen[name] = seen.get(name, 0) + 1
            match, count = None, 0
            for i, c in enumerate(node.children):
                if c.name == name and c.is_group == layer.is_group():
                    count += 1
                    if count == seen[name]:
                        match = c
                        insert_at = i + 1
                        break
            if match is None:
                match = LayerNode(name, layer.is_group(), node)
                node.children.insert(insert_at, match)
                insert_at += 1
                match.visible = match.user_visible = bool(layer.visible)
            else:
                match.visible = match.visible or bool(layer.visible)
                match.user_visible = match.visible
            match.blend[channel] = _blend_name(layer)
            match.opacity[channel] = float(layer.opacity) / 255.0
            if layer.has_mask() and match.mask_layer is None and not _mask_is_trivial(layer, self.size):
                match.mask_layer = layer
                match.mask_disabled_in_psd = bool(getattr(layer.mask, "disabled", False))
                match.mask_enabled = not match.mask_disabled_in_psd
            if layer.is_group():
                self._merge(layer, match, channel, tile)
            elif layer.kind in ("pixel", "smartobject", "type", "shape"):
                match.sources.setdefault(channel, {})[tile] = layer
            else:
                self.warnings.append("%s: '%s' is a %s layer, which can't be converted"
                                     % (self.name, match.path(), layer.kind))

    def nodes(self):
        return list(self.root.walk())


class Project:
    def __init__(self):
        self.sets = {}  # name -> TextureSet
        self.warnings = []
        self.folder = None

    @classmethod
    def from_folder(cls, folder, progress=None):
        proj = cls()
        proj.folder = folder
        files = sorted(f for f in os.listdir(folder) if f.lower().endswith((".psd", ".psb")))
        parsed = []
        for f in files:
            info = parse_filename(f)
            if info is None:
                proj.warnings.append("skipped %s: can't tell its texture set and channel" % f)
            else:
                parsed.append((f, info))
        for i, (f, (ts_name, ch, tile, conv)) in enumerate(parsed):
            if progress:
                progress(i, len(parsed), f)
            ts = proj.sets.setdefault(ts_name, TextureSet(ts_name))
            try:
                ts.add_psd(os.path.join(folder, f), ch, tile, conv)
            except Exception as e:
                proj.warnings.append("could not read %s: %s" % (f, e))
        for name in [n for n, ts in proj.sets.items() if ts.size is None]:
            proj.warnings.append("texture set %s: no readable PSDs, skipped" % name)
            del proj.sets[name]
        for ts in proj.sets.values():
            proj.warnings.extend(ts.warnings)
        if not proj.sets:
            proj.warnings.append("no Painter PSD exports found in " + folder)
        return proj


def common_prefix_strip(names):
    """'Robot_Body', 'Robot_Head' -> {'Robot_Body': 'Body', ...} when they share a mesh prefix."""
    names = list(names)
    if len(names) < 2:
        return {n: n.split("_", 1)[1] if "_" in n else n for n in names}
    parts = [n.split("_") for n in names]
    k = 0
    while all(len(p) > k + 1 for p in parts) and len({p[k] for p in parts}) == 1:
        k += 1
    return {n: "_".join(p[k:]) for n, p in zip(names, parts)}


def match_material(set_name, material_names):
    """Pick the model material a texture set belongs to."""
    low = set_name.lower()
    best = None
    for m in material_names:
        ml = m.lower()
        if low == ml or low.endswith("_" + ml) or low.endswith(ml):
            if best is None or len(m) > len(best):
                best = m
    return best


class ArraySource:
    """Stands in for a psd-tools layer when the pixels come from elsewhere."""
    kind = "pixel"

    def __init__(self, rgba, left=0, top=0):
        self._rgba, self.left, self.top = rgba, left, top

    def numpy(self):
        return self._rgba


def project_from_spp(path, progress=None):
    """Project from a Substance Painter .spp file.

    Each texture set gets one layer with Painter's exact cached result, plus a
    hidden reference folder listing Painter's own layers (names, fill colours,
    what their masks are made of). Those layers are recipes Painter replays
    (brush strokes, procedural .sbsar graphs), so they carry no pixels here.
    """
    from .spp import SppProject
    if progress:
        progress(0, 2, "reading " + os.path.basename(path))
    sp = SppProject(path)
    proj = Project()
    proj.folder = os.path.dirname(path)
    proj.spp = sp
    proj.warnings.extend(sp.warnings)
    for m in sp.materials:
        ts = TextureSet(m.name)
        any_map = next(iter(m.cached.values()), None)
        ts.size = (any_map.shape[1], any_map.shape[0]) if any_map is not None else m.resolution
        ts.tiles = [1001]
        result = LayerNode("Painter result (exact)", False, ts.root)
        for ch, rgba in m.cached.items():
            ts.kinds[ch] = BUILTIN_KINDS.get(ch, "scalar")
            ts.depth[ch] = 16 if ts.kinds[ch] == "signed" else 8
            result.sources[ch] = {1001: ArraySource(rgba)}
            result.blend[ch] = "normal"
            result.opacity[ch] = 1.0
        if not m.cached:
            result.note = "no cached textures in this .spp"
        ref = LayerNode("Painter layers (reference only)", True, ts.root)
        ref.user_visible = ref.visible = False
        ref.note = "Painter's own layer stack, for reference: not converted to pixels"
        ts.root.children.append(ref)

        def add(infos, parent):
            for info in infos:  # Painter stores layers bottom first, like we do
                n = LayerNode(info.name, info.is_group, parent)
                n.visible = n.user_visible = info.enabled
                n.note = info.summary() or ("folder" if info.is_group else "")
                parent.children.append(n)
                if info.is_group:
                    add(info.children, n)
        add(m.layers, ref)
        ts.root.children.append(result)  # on top of the reference folder
        if not ts.kinds:
            ts.kinds["albedo"] = "color"
        proj.sets[m.name] = ts
    if progress:
        progress(2, 2, "done")
    return proj
