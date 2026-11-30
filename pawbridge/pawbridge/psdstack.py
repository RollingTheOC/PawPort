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
    # Painter preset names with an underscore inside, which would otherwise
    # split the texture set name (Robot_Body_Mixed_AO is set Robot_Body).
    "mixed_ao": "ao", "ambient_occlusion": "ao", "ambientocclusion": "ao", "ao": "ao",
}
# Packed maps (several channels in one image) PawPaint can't split. Loading one
# would add a junk custom channel to the PawPaint project, which can't be undone.
PACKED_SUFFIXES = ("occlusionroughnessmetallic", "occlusion_roughness_metallic", "orm", "rma",
                   "maskmap", "mask_map", "metallicsmoothness", "metallic_smoothness")
BUILTIN_KINDS = {"albedo": "color", "roughness": "scalar", "metallic": "scalar",
                 "normal": "vector", "height": "signed", "emission": "color"}
DEFAULTS = {"albedo": (0.5, 0.5, 0.5), "roughness": (0.5,) * 3, "metallic": (0.0,) * 3,
            "normal": (0.5, 0.5, 1.0), "height": (0.5,) * 3, "emission": (0.0,) * 3}
CHANNEL_ORDER = ["albedo", "roughness", "metallic", "normal", "height", "emission"]
PREVIEW_MAX = 1024


def _stem_and_tile(path):
    stem = os.path.splitext(os.path.basename(path))[0]
    m = re.match(r"^(.*?)[._](1\d\d\d)$", stem)
    if m:
        return m.group(1), int(m.group(2))
    return stem, 1001


def packed_suffix(path):
    """The packed-map suffix a file name ends with ('OcclusionRoughnessMetallic', ...) or None."""
    stem, _ = _stem_and_tile(path)
    low = stem.lower()
    for suffix in sorted(PACKED_SUFFIXES, key=len, reverse=True):
        if low.endswith("_" + suffix):
            return stem[-len(suffix):]
    return None


def parse_filename(path):
    """-> (texture_set, channel_id, tile, normal_convention) or None."""
    stem, tile = _stem_and_tile(path)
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

    def scaled(self, sx, sy):
        """The same crop on a canvas scaled by (sx, sy)."""
        from .composite import _resize
        h, w = self.data.shape[:2]
        nw, nh = max(1, int(round(w * sx))), max(1, int(round(h * sy)))
        return Crop(_resize(self.data, nw, nh), round(self.left * sx), round(self.top * sy))

    uniform = False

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


class UniformCrop(Crop):
    """One value over the whole texture (a Painter fill), never stored full size."""
    uniform = True

    def __init__(self, rgba):
        super().__init__(np.asarray(rgba, np.float32).reshape(1, 1, 4), 0, 0)
        self.value = self.data[0, 0]

    def place(self, width, height, background):
        out = np.empty((height, width, 4), np.float32)
        out[...] = self.value
        return out

    def scaled(self, sx, sy):
        return self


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
        self.scales = {}            # (channel, tile) -> (sx, sy) when that PSD's size differs
        self.mask_layer = None      # psd layer whose mask we use
        self.mask_scale = (1.0, 1.0)
        self.note = ""              # extra info shown in the app
        self.reference = False      # listed for information only (.spp layer recipes)
        self.rebuilt = False        # a Painter layer rebuilt from an .spp
        self.exact = False          # Painter's exact final result (from an .spp)
        self.mask_fn = None         # () -> float32 (H, W) mask, computed when needed
        self.mask_bits = 8          # bit depth worth writing the mask with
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
        if key not in self._cache and getattr(layer, "uniform", None) is not None:
            self._cache[key] = UniformCrop(layer.uniform)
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
                crop = Crop(data, layer.left, layer.top)
                scale = self.scales.get((channel, tile))
                self._cache[key] = crop.scaled(*scale) if scale else crop
        return self._cache[key]

    def has_mask(self):
        return self.mask_layer is not None or self.mask_fn is not None

    def mask_crop(self):
        """(Crop of float32 mask values, background value) or (None, 1.0)."""
        if self.mask_fn is not None:  # computed full size each time: too big to keep per layer
            return Crop(self.mask_fn(), 0, 0), 0.0
        if self.mask_layer is None:
            return None, 1.0
        key = ("mask",)
        if key not in self._cache:
            m = self.mask_layer.mask
            img = m.topil()
            data = np.asarray(img.convert("L"), np.float32) / 255.0 if img is not None else None
            bg = float(m.background_color) / 255.0
            crop = Crop(data, m.left, m.top) if data is not None else None
            if crop is not None and self.mask_scale != (1.0, 1.0):
                crop = crop.scaled(*self.mask_scale)
            self._cache[key] = (crop, bg)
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
            self.warnings.append("%s is %dx%d, the rest of %s is %dx%d; it's scaled to match"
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
        self._merge(psd, self.root, channel, tile, size)

    def _merge(self, group, node, channel, tile, psd_size):
        # Pixels of a PSD whose size differs from the set's are scaled onto the set's canvas.
        scale = (self.size[0] / float(psd_size[0]), self.size[1] / float(psd_size[1]))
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
            if layer.has_mask() and match.mask_layer is None and not _mask_is_trivial(layer, psd_size):
                match.mask_layer = layer
                match.mask_scale = scale
                match.mask_disabled_in_psd = bool(getattr(layer.mask, "disabled", False))
                match.mask_enabled = not match.mask_disabled_in_psd
            if layer.is_group():
                self._merge(layer, match, channel, tile, psd_size)
            elif layer.kind in ("pixel", "smartobject", "type", "shape"):
                match.sources.setdefault(channel, {})[tile] = layer
                if scale != (1.0, 1.0):
                    match.scales[(channel, tile)] = scale
            else:
                self.warnings.append("%s: '%s' is a %s layer, which can't be converted"
                                     % (self.name, match.path(), layer.kind))

    def nodes(self):
        return list(self.root.walk())


def _udim_in_name(parsed):
    """Some export presets put the UDIM tile before the channel (Robot_Body_1002_BaseColor).
    Read those as tiles of one set, not one set per tile, when the names show several
    tiles of the same set (or tile 1001 alone), so a set that merely ends in a number
    stays as it is."""
    tiles_of = {}
    for _, (ts_name, _, tile, _) in parsed:
        m = re.match(r"^(.*)_(1\d\d\d)$", ts_name)
        if m and tile == 1001:
            tiles_of.setdefault(m.group(1), set()).add(int(m.group(2)))
    udim = {base for base, tiles in tiles_of.items() if len(tiles) > 1 or tiles == {1001}}
    out = []
    for f, (ts_name, ch, tile, conv) in parsed:
        m = re.match(r"^(.*)_(1\d\d\d)$", ts_name)
        if m and tile == 1001 and m.group(1) in udim:
            ts_name, tile = m.group(1), int(m.group(2))
        out.append((f, (ts_name, ch, tile, conv)))
    return out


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
            packed = packed_suffix(f)
            if packed:
                proj.warnings.append("skipped %s: '%s' is a packed map, which PawPaint can't split. "
                                     "Export with separate maps (for example the PBR Metallic "
                                     "Roughness preset)" % (f, packed))
                continue
            info = parse_filename(f)
            if info is None:
                proj.warnings.append("skipped %s: can't tell its texture set and channel" % f)
            else:
                parsed.append((f, info))
        parsed = _udim_in_name(parsed)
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
    uniform = None

    def __init__(self, rgba, left=0, top=0):
        self._rgba, self.left, self.top = rgba, left, top

    def numpy(self):
        return self._rgba


class UniformSource:
    """A single RGBA value over the whole texture (a Painter fill)."""
    kind = "pixel"
    left = top = 0

    def __init__(self, rgba):
        self.uniform = np.asarray(rgba, np.float32)


def project_from_spp(path, progress=None, layers=True, log=None):
    """Project from a Substance Painter .spp file.

    With layers (the default), each texture set's Painter layer stack is rebuilt
    as real layers: Painter's folders, names, fill values and blend modes, with
    each mask solved from Painter's exact cached result (spp/rebuild.py), so the
    layers composite to what Painter showed. Painter's exact result is kept on
    top, hidden, to compare against.

    Without layers, or when a texture set has no cached result, the set gets that
    exact result as its one layer, with Painter's stack listed for reference.
    """
    from .spp import CHANNEL_KINDS, SppProject, open_container
    from .spp import rebuild as rb_mod

    def say(i, n, text):
        if progress:
            progress(i, n, text)
    say(0, 2, "Reading " + os.path.basename(path))
    sp = SppProject(path)
    proj = Project()
    proj.folder = os.path.dirname(path)
    proj.spp = sp
    proj.warnings.extend(sp.warnings)
    rebuilt = {}
    if layers and any(m.cached for m in sp.materials):
        blobs = open_container(path, lambda name: name.startswith("texture-cache/"))
        rebuilt = rb_mod.rebuild(sp, blobs, log=log,
                                 progress=lambda i, n, name: say(1, 2, "Rebuilding the layers of %s (%d of %d)"
                                                                 % (name, i + 1, n)))
    for m in sp.materials:
        ts = TextureSet(m.name)
        any_map = next(iter(m.cached.values()), None)
        ts.size = (any_map.shape[1], any_map.shape[0]) if any_map is not None else m.resolution
        ts.tiles = [1001]
        result = LayerNode("Painter result (exact)", False, ts.root)
        result.exact = True
        for ch, rgba in m.cached.items():
            # Non-built-in channels keep Painter's kind: Specular is a colour, not a gray value.
            ts.kinds[ch] = BUILTIN_KINDS.get(ch) or CHANNEL_KINDS.get(ch, "scalar")
            ts.depth[ch] = 16 if ts.kinds[ch] == "signed" else 8
            result.sources[ch] = {1001: ArraySource(rgba)}
            h, w = rgba.shape[:2]
            if (w, h) != ts.size:
                result.scales[(ch, 1001)] = (ts.size[0] / float(w), ts.size[1] / float(h))
            result.blend[ch] = "normal"
            result.opacity[ch] = 1.0
        if not m.cached:
            result.note = "no cached textures in this .spp"
        rb = rebuilt.get(m.name)
        if rb is not None and rb.solution is not None:
            _rebuilt_nodes(ts, rb, rb.root, ts.root, m)
            ts.rebuild = rb
            result.visible = result.user_visible = False
            result.note = "Painter's exact final result, to compare with the rebuilt layers"
            proj.warnings.extend("%s: %s" % (m.name, n) for n in rb.notes)
        else:
            if rb is not None:
                proj.warnings.extend("%s: %s" % (m.name, n) for n in rb.notes)
            ref = LayerNode("Painter layers (reference only)", True, ts.root)
            ref.user_visible = ref.visible = False
            ref.reference = True
            ref.note = "Painter's own layer stack, for reference: not converted to pixels"
            ts.root.children.append(ref)

            def add(infos, parent):
                for info in infos:  # Painter stores layers bottom first, like we do
                    n = LayerNode(info.name, info.is_group, parent)
                    n.reference = True
                    n.visible = n.user_visible = info.enabled
                    n.note = info.summary() or ("folder" if info.is_group else "")
                    parent.children.append(n)
                    if info.is_group:
                        add(info.children, n)
            add(m.layers, ref)
        ts.root.children.append(result)  # on top
        if not ts.kinds:
            ts.kinds["albedo"] = "color"
        proj.sets[m.name] = ts
    say(2, 2, "done")
    return proj


def _rebuilt_nodes(ts, rb, rfolder, parent, material):
    """LayerNodes for a rebuilt Painter stack (spp.rebuild.Rebuilt)."""
    from .spp import CHANNEL_KINDS, SppLayerInfo
    from .spp.rebuild import RFolder
    for c in rfolder.children:
        own_enabled = bool(c.obj.get("enabled", True))
        if isinstance(c, RFolder):
            # Exported Normal: PawPaint folders pass their layers through, and a Painter
            # folder's mode is already on the layers inside it (rebuild.build_stack).
            n = LayerNode(c.name, True, parent)
            n.rebuilt = True
            n.visible = n.user_visible = own_enabled
            n.blend = {}
            n.opacity = {"albedo": c.opacity}
            if c.modes:
                n.note = "Painter blend %s, applied by the layers inside" % "/".join(sorted(set(c.modes.values())))
            parent.children.append(n)
            _rebuilt_nodes(ts, rb, c, n, material)
            continue
        n = LayerNode(c.name, False, parent)
        n.rebuilt = True
        n.visible = n.user_visible = own_enabled
        info = "" if getattr(c, "synthetic", False) else SppLayerInfo(c.obj, material.channel_flags).summary()
        n.note = "; ".join([info] + c.notes) if info or c.notes else ""
        if not c.values:
            n.reference = True
            n.note = (n.note + "; " if n.note else "") + "not rebuilt"
            parent.children.append(n)
            continue
        for cid, v in c.values.items():
            v = np.asarray(v, np.float32)
            rgba = np.r_[v[:3], 1.0] if len(v) >= 3 else np.r_[v[0], v[0], v[0], 1.0]
            n.sources[cid] = {1001: UniformSource(rgba)}
            n.blend[cid] = c.modes[cid]
            n.opacity[cid] = c.own_ops[cid]
            if cid not in ts.kinds:
                ts.kinds[cid] = BUILTIN_KINDS.get(cid) or CHANNEL_KINDS.get(cid, "scalar")
                ts.depth[cid] = 16 if ts.kinds[cid] == "signed" else 8
        if c.masked:
            n.mask_fn = (lambda stride=1, rb=rb, c=c: rb.mask(c, stride))
            n.mask_bits = 16
        parent.children.append(n)
