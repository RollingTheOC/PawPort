"""PawPaint Bridge: a Substance 3D Painter plugin that exports the open project
as PawPaint layer bundles, which PawPaint's substance_import.lua plugin imports.

Install: copy this file into Substance Painter's python plugins folder
    Windows: Documents/Adobe/Adobe Substance 3D Painter/python/plugins/
    macOS:   ~/Documents/Adobe/Adobe Substance 3D Painter/python/plugins/
then enable it under Python > pawpaint_bridge. A "Export to PawPaint..." item
appears in the File menu.

Two modes:
  * Flattened: one paint layer per texture set holding the final channels.
    Fast, no extra Python packages needed.
  * Layers: every layer is exported on its own and rebuilt in PawPaint with its
    name, folder, visibility, opacity and blend modes. Masks, generators and
    effects are baked into each layer's alpha. Needs numpy.

How layer mode recovers a layer's coverage: Painter can't export one layer's
alpha directly, so each layer is exported twice with everything else hidden,
once over a black temporary fill and once over a white one. For a layer of
color c and coverage a blended Normal:
    black pass  A = c*a
    white pass  B = c*a + (1 - a)
so  a = 1 - (B - A)  and  c = A / a.  ("difference matting")
"""

import json
import os
import shutil
import tempfile
import traceback

try:  # numpy is only needed for layer mode
    import numpy as np
except Exception:  # pragma: no cover - depends on the Painter install
    np = None

PLUGIN_VERSION = "1.0.0"
BUNDLE_FORMAT = "pawpaint-layer-bundle"
INDEX_FORMAT = "pawpaint-substance-export"
MAX_RES_LOG2 = 12  # PawPaint imports maps up to 4096

# Painter document map name -> (PawPaint channel id, kind, 16-bit?)
CHANNELS = [
    ("basecolor", "albedo", "color", False),
    ("roughness", "roughness", "scalar", False),
    ("metallic", "metallic", "scalar", False),
    ("emissive", "emission", "color", False),
    ("height", "height", "signed", True),
    ("normal", "normal", "vector", False),
]
MATTED = ("basecolor", "roughness", "metallic", "emissive")

# Painter BlendingMode names -> PawPaint layer blend modes.
BLEND_MAP = {
    "Normal": "Normal",
    "Replace": "Normal",
    "PassThrough": "Normal",
    "Multiply": "Multiply",
    "LinearDodge": "Add",
    "Screen": "Screen",
    "Overlay": "Overlay",
    "SoftLight": "Soft Light",
    "HardLight": "Hard Light",
}

# If Painter turns out to blend base color in linear space, set this to True
# so the matte is solved in linear space instead of on the stored sRGB values.
BASECOLOR_LINEAR_BLEND = False

# --------------------------------------------------------------------------
# Pure image math (no Painter imports, unit-tested in tests/)
# --------------------------------------------------------------------------


def srgb_to_linear(x):
    return np.where(x <= 0.04045, x / 12.92, ((x + 0.055) / 1.055) ** 2.4)


def linear_to_srgb(x):
    x = np.clip(x, 0.0, 1.0)
    return np.where(x <= 0.0031308, x * 12.92, 1.055 * np.power(x, 1 / 2.4) - 0.055)


def matte(black, white, linear=False, eps=1.0 / 255.0):
    """Recover (value, alpha) from exports over black and over white.

    black, white: float arrays (H, W) or (H, W, C) in 0..1.
    Returns value with the same shape as the input and alpha of shape (H, W).
    """
    a_in, b_in = black, white
    if linear:
        a_in, b_in = srgb_to_linear(black), srgb_to_linear(white)
    diff = b_in - a_in
    if diff.ndim == 3:
        diff = diff.mean(axis=2)
    alpha = np.clip(1.0 - diff, 0.0, 1.0)
    alpha[alpha < eps] = 0.0
    div = np.where(alpha > 0, alpha, 1.0)
    value = a_in / (div[..., None] if a_in.ndim == 3 else div)
    value = np.where((alpha > 0)[..., None] if a_in.ndim == 3 else alpha > 0, value, 0.0)
    value = np.clip(value, 0.0, 1.0)
    if linear:
        value = linear_to_srgb(value)
    return value, alpha


def height_relative(layer_h, flat_h):
    """Height as PawPaint's additive form: mid gray = no change."""
    return np.clip(layer_h - flat_h + 0.5, 0.0, 1.0)


def normal_alpha(layer_n, flat_n, threshold=2.0 / 255.0):
    """1 where the layer changes the normal, else 0."""
    d = np.abs(layer_n[..., :3] - flat_n[..., :3]).max(axis=2)
    return (d > threshold).astype(np.float64)


def premul_empty(alpha):
    return float(alpha.max()) if alpha.size else 0.0


# --------------------------------------------------------------------------
# Qt image I/O (PySide6 in Painter 10+, PySide2 before)
# --------------------------------------------------------------------------

def _qt():
    try:
        from PySide6 import QtGui, QtWidgets, QtCore
    except ImportError:
        from PySide2 import QtGui, QtWidgets, QtCore
    return QtGui, QtWidgets, QtCore


def load_image(path):
    """Read an image into a float64 RGBA array (H, W, 4) in 0..1."""
    QtGui, _, _ = _qt()
    img = QtGui.QImage(path)
    if img.isNull():
        raise IOError("could not read " + path)
    img = img.convertToFormat(QtGui.QImage.Format_RGBA64)
    w, h, bpl = img.width(), img.height(), img.bytesPerLine()
    ptr = img.constBits()
    if hasattr(ptr, "setsize"):
        ptr.setsize(img.sizeInBytes())
    arr = np.frombuffer(ptr, dtype=np.uint16, count=h * bpl // 2).copy()
    arr = arr.reshape(h, bpl // 2)[:, : w * 4].reshape(h, w, 4)
    return arr.astype(np.float64) / 65535.0


def save_image(path, rgb, alpha=None, sixteen=False):
    """Write rgb (H, W) or (H, W, 3) plus optional alpha (H, W) as a PNG."""
    QtGui, _, _ = _qt()
    if rgb.ndim == 2:
        rgb = np.repeat(rgb[..., None], 3, axis=2)
    h, w = rgb.shape[:2]
    if alpha is None:
        alpha = np.ones((h, w))
    rgba = np.concatenate([rgb[..., :3], alpha[..., None]], axis=2)
    if sixteen:
        data = np.ascontiguousarray(np.round(np.clip(rgba, 0, 1) * 65535).astype(np.uint16))
        fmt, bpl = QtGui.QImage.Format_RGBA64, w * 8
    else:
        data = np.ascontiguousarray(np.round(np.clip(rgba, 0, 1) * 255).astype(np.uint8))
        fmt, bpl = QtGui.QImage.Format_RGBA8888, w * 4
    buf = data.tobytes()
    img = QtGui.QImage(buf, w, h, bpl, fmt).copy()
    if not img.save(path, "PNG"):
        raise IOError("could not write " + path)


# --------------------------------------------------------------------------
# Painter helpers
# --------------------------------------------------------------------------

def _sp():
    import substance_painter as sp
    import substance_painter.export  # noqa: F401
    import substance_painter.layerstack  # noqa: F401
    import substance_painter.textureset  # noqa: F401
    import substance_painter.project  # noqa: F401
    import substance_painter.colormanagement  # noqa: F401
    return sp


def safe_name(s):
    keep = "".join(c if c.isalnum() or c in "-_ " else "_" for c in s).strip()
    return keep or "unnamed"


def res_log2(texture_set):
    try:
        r = texture_set.get_resolution()
        size = max(r.width, r.height)
    except Exception:
        size = 2048
    log2 = max(7, min(MAX_RES_LOG2, int(size).bit_length() - 1))
    return log2


def udim_tiles(texture_set):
    try:
        if texture_set.has_uv_tiles():
            return sorted(1001 + t.u + 10 * t.v for t in texture_set.all_uv_tiles())
    except Exception:
        pass
    return [1001]


def stack_channel_names(stack):
    """Painter document map names this stack has (basecolor, roughness...)."""
    sp = _sp()
    CT = sp.textureset.ChannelType
    wanted = {
        "basecolor": "BaseColor", "roughness": "Roughness", "metallic": "Metallic",
        "emissive": "Emissive", "height": "Height", "normal": "Normal",
    }
    have = set()
    try:
        chans = stack.all_channels()
        for doc, enum_name in wanted.items():
            if getattr(CT, enum_name, None) in chans:
                have.add(doc)
    except Exception:
        have = set(wanted)
    return have


def export_maps(texture_set, maps, folder, prefix, normal_virtual=False):
    """Export document maps of one texture set's stack into folder.

    Returns {map_name: {udim: path}}.
    """
    sp = _sp()
    os.makedirs(folder, exist_ok=True)
    preset_maps = []
    for m in maps:
        sixteen = m == "height"
        if m in ("roughness", "metallic", "height"):
            chans = [{"destChannel": "L", "srcChannel": "L",
                      "srcMapType": "documentMap", "srcMapName": m}]
        elif m == "normal" and normal_virtual:
            chans = [{"destChannel": c, "srcChannel": c, "srcMapType": "virtualMap",
                      "srcMapName": "Normal_OpenGL"} for c in "RGB"]
        else:
            chans = [{"destChannel": c, "srcChannel": c, "srcMapType": "documentMap",
                      "srcMapName": m} for c in "RGB"]
        preset_maps.append({
            "fileName": "%s_%s(.$udim)" % (prefix, m),
            "channels": chans,
            "parameters": {"fileFormat": "png", "bitDepth": "16" if sixteen else "8",
                           "dithering": False, "paddingAlgorithm": "infinite"},
        })
    config = {
        "exportPath": folder.replace("\\", "/"),
        "exportShaderParams": False,
        "defaultExportPreset": "pawpaint_bridge",
        "exportPresets": [{"name": "pawpaint_bridge", "maps": preset_maps}],
        "exportList": [{"rootPath": texture_set.name()}],
        "exportParameters": [{"parameters": {"paddingAlgorithm": "infinite",
                                             "sizeLog2": res_log2(texture_set)}}],
    }
    result = sp.export.export_project_textures(config)
    if result.status != sp.export.ExportStatus.Success:
        raise RuntimeError("Painter export failed: %s" % result.message)

    found = {}
    for m in maps:
        found[m] = {}
        stem = "%s_%s" % (prefix, m)
        for fn in os.listdir(folder):
            if not fn.startswith(stem) or not fn.lower().endswith(".png"):
                continue
            rest = fn[len(stem):-4]
            if rest == "":
                found[m][1001] = os.path.join(folder, fn)
            elif rest.startswith(".") and rest[1:].isdigit():
                found[m][int(rest[1:])] = os.path.join(folder, fn)
    return found


def walk_layers(stack):
    """Flatten the layer tree bottom-first, the order PawPaint specs use.

    Returns a list of dicts: {node, parent (index or None), is_group, chain}.
    chain is the list of ancestor nodes from the root down, plus the node.
    """
    sp = _sp()
    LS = sp.layerstack
    out = []

    def visit(nodes, parent_idx, chain):
        # Painter lists nodes top to bottom; PawPaint wants bottom first.
        for node in reversed(list(nodes)):
            is_group = node.get_type() == LS.NodeType.GroupLayer
            entry = {"node": node, "parent": parent_idx, "is_group": is_group,
                     "chain": chain + [node]}
            out.append(entry)
            if is_group:
                visit(node.sub_layers(), len(out) - 1, chain + [node])

    visit(LS.get_root_layer_nodes(stack), None, [])
    return out


def blend_name(node, channel=None):
    try:
        mode = node.get_blending_mode(channel) if channel is not None else node.get_blending_mode()
        return getattr(mode, "name", str(mode)).split(".")[-1]
    except Exception:
        return "Normal"


def folder_blend(chain):
    """PawPaint blend of the nearest enclosing folder that has a mode of its own, or None.
    PawPaint folders pass their layers through; one with a mode blends its content
    over the whole texture (a Multiply folder turns everything outside its layers
    black), so folders are exported Normal and their mode goes onto their layers."""
    for group in reversed(chain[:-1]):
        mode = BLEND_MAP.get(blend_name(group))
        if mode and mode != "Normal":
            return mode
    return None


def opacity_of(node, channel=None):
    try:
        return float(node.get_opacity(channel) if channel is not None else node.get_opacity())
    except Exception:
        return 1.0


class StateKeeper:
    """Records every change made to the stack so it can all be undone."""

    def __init__(self):
        self.undo = []

    def set_visible(self, node, on):
        old = node.is_visible()
        if old != on:
            node.set_visible(on)
            self.undo.append(lambda n=node, v=old: n.set_visible(v))

    def set_blend(self, node, mode, channel):
        try:
            old = node.get_blending_mode(channel)
            if old != mode:
                node.set_blending_mode(mode, channel)
                self.undo.append(lambda n=node, m=old, c=channel: n.set_blending_mode(m, c))
        except Exception:
            pass

    def set_opacity(self, node, value, channel):
        try:
            old = node.get_opacity(channel)
            if abs(old - value) > 1e-6:
                node.set_opacity(value, channel)
                self.undo.append(lambda n=node, o=old, c=channel: n.set_opacity(o, c))
        except Exception:
            pass

    def restore(self):
        errors = 0
        for fn in reversed(self.undo):
            try:
                fn()
            except Exception:
                errors += 1
        self.undo = []
        return errors


# --------------------------------------------------------------------------
# Exporters
# --------------------------------------------------------------------------

def export_flattened(texture_set, bundle_dir, normal_mode, log):
    stack = texture_set.get_stack()
    have = stack_channel_names(stack)
    maps = [m for m, _, _, _ in CHANNELS if m in have]
    full_normal = normal_mode == "full"
    if full_normal and "height" in maps:
        maps.remove("height")  # the full normal already contains it
    if full_normal and "normal" not in maps:
        maps.append("normal")
    maps_dir = os.path.join(bundle_dir, "maps")
    found = export_maps(texture_set, maps, maps_dir, "flat", normal_virtual=full_normal)

    tiles = udim_tiles(texture_set)
    layer = {"type": "Paint", "name": "Substance - " + texture_set.name(),
             "channels": {}, "channelOverrides": {}, "normalConvention": "opengl"}
    for m, ch, _, _ in CHANNELS:
        for tile, path in sorted(found.get(m, {}).items()):
            rel = "maps/" + os.path.basename(path)
            if tile == tiles[0] or tile == 1001:
                layer["channels"][ch] = rel
            else:
                layer.setdefault("tiles", {}).setdefault(str(tile), {})[ch] = rel
    if np is not None and "height" in found and found["height"]:
        # Re-center height so "no height" is mid gray, as PawPaint expects.
        flat = _flat_reference(texture_set, stack, ["height"], os.path.join(bundle_dir, "_tmp"))
        for tile, path in found["height"].items():
            h = load_image(path)[..., 0]
            f = flat["height"].get(tile)
            fval = float(np.median(f)) if f is not None else 0.5
            save_image(path, height_relative(h, fval), sixteen=True)
        shutil.rmtree(os.path.join(bundle_dir, "_tmp"), ignore_errors=True)
    log("  %s: flattened %d map(s)" % (texture_set.name(), len(layer["channels"])))
    return [layer], []


def _flat_reference(texture_set, stack, maps, tmp_dir):
    """Export maps with every layer hidden: what 'no layer' looks like."""
    sp = _sp()
    keep = StateKeeper()
    try:
        for node in sp.layerstack.get_root_layer_nodes(stack):
            keep.set_visible(node, False)
        found = export_maps(texture_set, maps, tmp_dir, "ref")
        return {m: {t: load_image(p)[..., 0] if m == "height" else load_image(p)
                    for t, p in tiles.items()} for m, tiles in found.items()}
    finally:
        keep.restore()


def export_layers(texture_set, bundle_dir, log, progress=None):
    if np is None:
        raise RuntimeError("Layer mode needs numpy, which this Painter install "
                           "doesn't have. Use Flattened mode instead.")
    sp = _sp()
    LS, CT = sp.layerstack, sp.textureset.ChannelType
    Color = sp.colormanagement.Color
    stack = texture_set.get_stack()
    have = stack_channel_names(stack)
    matted = [m for m in MATTED if m in have]
    extra = [m for m in ("height", "normal") if m in have]
    tmp_dir = os.path.join(bundle_dir, "_tmp")
    maps_dir = os.path.join(bundle_dir, "maps")
    os.makedirs(maps_dir, exist_ok=True)

    entries = walk_layers(stack)
    if not entries:
        return [], ["texture set has no layers"]
    ct_of = {"basecolor": CT.BaseColor, "roughness": CT.Roughness, "metallic": CT.Metallic,
             "emissive": CT.Emissive, "height": CT.Height, "normal": CT.Normal}
    normal_mode = getattr(LS.BlendingMode, "Normal")
    notes = []
    keep = StateKeeper()
    temp_fill = None
    spec = []
    try:
        # Flat reference (nothing visible) for height and normal.
        flat = _flat_reference(texture_set, stack, extra, tmp_dir) if extra else {}

        roots = LS.get_root_layer_nodes(stack)
        temp_fill = LS.insert_fill(LS.InsertPosition.below_node(roots[-1]))
        temp_fill.set_name("__pawpaint_bridge_temp__")
        try:
            temp_fill.active_channels = {ct_of[m] for m in matted}
        except Exception:
            pass

        def set_fill(v):
            for m in matted:
                if m in ("basecolor", "emissive"):
                    temp_fill.set_source(ct_of[m], Color(v, v, v))
                else:
                    temp_fill.set_source(ct_of[m], float(v))

        all_nodes = [e["node"] for e in entries]
        # Read visibility up front: the loop below hides layers as it goes.
        orig_visible = [n.is_visible() for n in all_nodes]
        n_leaves = sum(1 for e in entries if not e["is_group"])
        done = 0

        for idx, e in enumerate(entries):
            node = e["node"]
            name = node.get_name()
            visible = orig_visible[idx]
            parent = e["parent"] + 1 if e["parent"] is not None else None
            # Layer settings as Painter has them (taken from base color first).
            chan_blend = {m: blend_name(node, ct_of[m]) for m in have}
            chan_op = {m: opacity_of(node, ct_of[m]) for m in have}
            main = next((m for m in ("basecolor", "roughness", "metallic", "emissive", "height", "normal")
                         if m in have), None)
            layer_blend = BLEND_MAP.get(chan_blend.get(main, "Normal")) if main else "Normal"
            if layer_blend is None:
                notes.append("%s: blend '%s' has no PawPaint match, used Normal"
                             % (name, chan_blend.get(main)))
                layer_blend = "Normal"
            inherited = folder_blend(e["chain"])
            if layer_blend == "Normal" and inherited and not e["is_group"]:
                layer_blend = inherited
            layer_op = chan_op.get(main, 1.0) if main else opacity_of(node)

            if e["is_group"]:
                own = BLEND_MAP.get(blend_name(node), "Normal")
                if own != "Normal":
                    notes.append("%s: folder blend %s is applied by the layers inside it (PawPaint "
                                 "folders pass their layers through)" % (name, own))
                spec.append({"type": "Folder", "name": name, "visible": visible,
                             "opacity": round(opacity_of(node), 4),
                             "blendMode": "Normal",
                             "parent": parent})
                continue

            done += 1
            if progress and not progress(done, n_leaves, name):
                raise RuntimeError("canceled")

            # Show only this layer and its folders, all blended Normal at 100%.
            chain_ids = {id(n) for n in e["chain"]}
            for other in all_nodes:
                keep.set_visible(other, id(other) in chain_ids)
            layer_keep = StateKeeper()
            for n in e["chain"]:
                is_g = n.get_type() == LS.NodeType.GroupLayer
                if is_g:
                    try:
                        old = n.get_opacity()
                        if abs(old - 1.0) > 1e-6:
                            n.set_opacity(1.0)
                            layer_keep.undo.append(lambda g=n, o=old: g.set_opacity(o))
                    except Exception:
                        pass
                else:
                    for m in have:
                        if chan_blend.get(m) == "Disable":
                            continue
                        layer_keep.set_blend(n, normal_mode, ct_of[m])
                        layer_keep.set_opacity(n, 1.0, ct_of[m])
            try:
                set_fill(0.0)
                black = export_maps(texture_set, matted + extra, tmp_dir, "b")
                set_fill(1.0)
                white = export_maps(texture_set, matted, tmp_dir, "w")
            finally:
                layer_keep.restore()

            tag = "%03d_%s" % (idx + 1, safe_name(name)[:40])
            layer = {"type": "Paint", "name": name, "visible": visible,
                     "opacity": round(layer_op, 4), "blendMode": layer_blend,
                     "parent": parent, "channels": {}, "channelOverrides": {},
                     "normalConvention": "opengl"}
            tiles = udim_tiles(texture_set)

            def put(ch, tile, rel):
                if tile == tiles[0]:
                    layer["channels"][ch] = rel
                else:
                    layer.setdefault("tiles", {}).setdefault(str(tile), {})[ch] = rel

            for m, ch, kind, sixteen in CHANNELS:
                if m not in have or chan_blend.get(m) == "Disable":
                    continue
                for tile, bpath in sorted(black.get(m, {}).items()):
                    A = load_image(bpath)
                    if m in matted:
                        wpath = white.get(m, {}).get(tile)
                        if not wpath:
                            continue
                        B = load_image(wpath)
                        if kind == "color":
                            lin = BASECOLOR_LINEAR_BLEND
                            val, alpha = matte(A[..., :3], B[..., :3], linear=lin)
                        else:
                            val, alpha = matte(A[..., 0], B[..., 0])
                    elif m == "height":
                        f = flat.get("height", {}).get(tile)
                        fval = float(np.median(f)) if f is not None else 0.5
                        val, alpha = height_relative(A[..., 0], fval), np.ones(A.shape[:2])
                        if np.abs(val - 0.5).max() < 1.0 / 65535 * 4:
                            alpha = np.zeros(A.shape[:2])
                    else:  # normal
                        f = flat.get("normal", {}).get(tile)
                        fl = f if f is not None else np.dstack([np.full(A.shape[:2], c) for c in (0.5, 0.5, 1.0)])
                        val, alpha = A[..., :3], normal_alpha(A, fl)
                    if premul_empty(alpha) <= 0.0:
                        continue  # this layer doesn't touch the channel
                    rel = "maps/%s_%s.%d.png" % (tag, ch, tile)
                    save_image(os.path.join(bundle_dir, rel), val, alpha, sixteen=sixteen)
                    put(ch, tile, rel)

                # Per-channel blend/opacity that differs from the layer's.
                if ch in layer["channels"]:
                    ov = {}
                    pb = BLEND_MAP.get(chan_blend.get(m, "Normal"), "Normal")
                    if pb == "Normal" and inherited:
                        pb = inherited
                    if kind == "signed":
                        ov["blendMode"] = "Add"  # height is stored relative to flat
                    elif kind == "color" or kind == "scalar":
                        if pb != layer_blend:
                            ov["blendMode"] = pb
                    if abs(chan_op.get(m, 1.0) - layer_op) > 1e-4:
                        ov["opacity"] = round(chan_op.get(m, 1.0), 4)
                    if ov:
                        layer["channelOverrides"][ch] = ov

            for fn in os.listdir(tmp_dir) if os.path.isdir(tmp_dir) else []:
                try:
                    os.remove(os.path.join(tmp_dir, fn))
                except OSError:
                    pass

            if not layer["channels"] and "tiles" not in layer:
                notes.append("%s: no visible contribution, skipped" % name)
                layer = {"type": "Folder", "name": name + " (empty)", "visible": visible,
                         "parent": parent, "_drop": True}
            spec.append(layer)
            log("  %s: %s (%d map(s))" % (texture_set.name(), name, len(layer.get("channels", {}))))
    finally:
        keep.restore()
        if temp_fill is not None:
            try:
                LS.delete_node(temp_fill)
            except Exception:
                notes.append("could not delete the temporary fill layer, remove "
                             "'__pawpaint_bridge_temp__' by hand")
        shutil.rmtree(tmp_dir, ignore_errors=True)

    return _drop_placeholders(spec), notes


def _drop_placeholders(spec):
    """Remove skipped layers and fix 1-based parent indices."""
    new_index, out = {}, []
    for i, layer in enumerate(spec, start=1):
        if layer.get("_drop"):
            continue
        layer = dict(layer)
        p = layer.get("parent")
        layer["parent"] = new_index.get(p) if p is not None else None
        if layer["parent"] is None:
            layer.pop("parent")
        out.append(layer)
        new_index[i] = len(out)
    return out


def export_project(out_dir, mode="flattened", normal_mode="layer", only_sets=None,
                   log=print, progress=None):
    sp = _sp()
    if not sp.project.is_open():
        raise RuntimeError("Open a Substance Painter project first.")
    os.makedirs(out_dir, exist_ok=True)
    try:
        source = os.path.splitext(os.path.basename(sp.project.file_path() or ""))[0] or "project"
    except Exception:
        source = "project"
    index = {"format": INDEX_FORMAT, "version": 1, "source": source,
             "exporter": "pawpaint_bridge " + PLUGIN_VERSION, "mode": mode, "textureSets": []}
    for ts in sp.textureset.all_texture_sets():
        name = ts.name()
        if only_sets and name not in only_sets:
            continue
        bundle_rel = safe_name(name)
        bundle_dir = os.path.join(out_dir, bundle_rel)
        if os.path.isdir(bundle_dir):
            shutil.rmtree(bundle_dir)
        os.makedirs(bundle_dir)
        log("Exporting texture set %s (%s)..." % (name, mode))
        if mode == "layers":
            layers, notes = export_layers(ts, bundle_dir, log, progress)
        else:
            layers, notes = export_flattened(ts, bundle_dir, normal_mode, log)
        manifest = {"format": BUNDLE_FORMAT, "version": 1, "layers": layers,
                    "substance": {"textureSet": name, "project": source, "notes": notes,
                                  "udimTiles": udim_tiles(ts)}}
        with open(os.path.join(bundle_dir, "manifest.json"), "w", encoding="utf-8") as f:
            json.dump(manifest, f, indent=2)
        for n in notes:
            log("  note: " + n)
        index["textureSets"].append({"name": name, "bundle": bundle_rel, "layers": len(layers)})
    with open(os.path.join(out_dir, "substance_export.json"), "w", encoding="utf-8") as f:
        json.dump(index, f, indent=2)
    log("Done. In PawPaint, import the folder: " + out_dir.replace("\\", "/"))
    return index


# --------------------------------------------------------------------------
# UI
# --------------------------------------------------------------------------

_actions = []


def _run_dialog():
    QtGui, QtWidgets, QtCore = _qt()
    sp = _sp()
    import substance_painter.ui  # noqa: F401
    import substance_painter.logging as splog

    def log(msg):
        splog.info("[PawPaint Bridge] " + msg)

    if not sp.project.is_open():
        QtWidgets.QMessageBox.warning(None, "PawPaint Bridge", "Open a project first.")
        return

    dlg = QtWidgets.QDialog(sp.ui.get_main_window())
    dlg.setWindowTitle("Export to PawPaint")
    form = QtWidgets.QFormLayout(dlg)
    path_edit = QtWidgets.QLineEdit()
    browse = QtWidgets.QPushButton("Browse...")
    row = QtWidgets.QHBoxLayout()
    row.addWidget(path_edit)
    row.addWidget(browse)
    form.addRow("Output folder", row)
    mode = QtWidgets.QComboBox()
    mode.addItems(["Layers (keep layer stack)", "Flattened (one layer per texture set)"])
    if np is None:
        mode.setCurrentIndex(1)
        mode.model().item(0).setEnabled(False)
    form.addRow("Mode", mode)
    normal = QtWidgets.QComboBox()
    normal.addItems(["Layer normals only (height kept separate)",
                     "Full normal incl. baked mesh maps (flattened only)"])
    form.addRow("Normals", normal)
    sets = QtWidgets.QListWidget()
    for ts in sp.textureset.all_texture_sets():
        item = QtWidgets.QListWidgetItem(ts.name())
        item.setCheckState(QtCore.Qt.Checked)
        sets.addItem(item)
    form.addRow("Texture sets", sets)
    buttons = QtWidgets.QDialogButtonBox(QtWidgets.QDialogButtonBox.Ok | QtWidgets.QDialogButtonBox.Cancel)
    form.addRow(buttons)
    buttons.accepted.connect(dlg.accept)
    buttons.rejected.connect(dlg.reject)

    def pick():
        d = QtWidgets.QFileDialog.getExistingDirectory(dlg, "Output folder")
        if d:
            path_edit.setText(d)
    browse.clicked.connect(pick)

    run = dlg.exec if hasattr(dlg, "exec") else dlg.exec_
    if not run():
        return
    out_dir = path_edit.text().strip()
    if not out_dir:
        QtWidgets.QMessageBox.warning(None, "PawPaint Bridge", "Choose an output folder.")
        return
    chosen = [sets.item(i).text() for i in range(sets.count())
              if sets.item(i).checkState() == QtCore.Qt.Checked]

    prog = QtWidgets.QProgressDialog("Exporting...", "Cancel", 0, 100, sp.ui.get_main_window())
    prog.setWindowModality(QtCore.Qt.WindowModal)
    prog.show()

    def progress(i, n, name):
        prog.setMaximum(n)
        prog.setValue(i - 1)
        prog.setLabelText("Layer %d of %d: %s" % (i, n, name))
        QtWidgets.QApplication.processEvents()
        return not prog.wasCanceled()

    try:
        export_project(out_dir, "layers" if mode.currentIndex() == 0 else "flattened",
                       "full" if normal.currentIndex() == 1 else "layer", chosen, log, progress)
        prog.close()
        QtWidgets.QMessageBox.information(None, "PawPaint Bridge",
                                          "Exported. In PawPaint open Plugins > Substance Import... "
                                          "and import:\n" + out_dir)
    except Exception as e:
        prog.close()
        log(traceback.format_exc())
        QtWidgets.QMessageBox.critical(None, "PawPaint Bridge", "Export failed:\n%s" % e)


def start_plugin():
    QtGui, QtWidgets, _ = _qt()
    sp = _sp()
    import substance_painter.ui  # noqa: F401
    action = QtGui.QAction("Export to PawPaint...") if hasattr(QtGui, "QAction") else \
        QtWidgets.QAction("Export to PawPaint...")
    action.triggered.connect(_run_dialog)
    sp.ui.add_action(sp.ui.ApplicationMenu.File, action)
    _actions.append(action)


def close_plugin():
    sp = _sp()
    import substance_painter.ui  # noqa: F401
    for a in _actions:
        try:
            sp.ui.delete_ui_element(a)
        except Exception:
            pass
    _actions.clear()


if __name__ == "__plugin__":
    start_plugin()
