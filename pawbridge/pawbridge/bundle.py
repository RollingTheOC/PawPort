"""Write texture sets as PawPaint layer bundles.

Output layout (the same one the Painter bridge plugin writes, so the PawPaint
substance_import.lua plugin reads it):

    out/substance_export.json
    out/<TextureSet>/manifest.json
    out/<TextureSet>/maps/*.png
"""

import json
import os
import re
import struct
import zlib

import numpy as np
from PIL import Image

from .psdstack import BUILTIN_KINDS, Crop

MAX_SIZE = 4096
BLEND_TO_PAWPAINT = {
    "normal": "Normal", "pass_through": "Normal", "multiply": "Multiply",
    "screen": "Screen", "overlay": "Overlay", "soft_light": "Soft Light",
    "hard_light": "Hard Light", "linear_dodge": "Add",
}


def write_png16(path, rgba):
    """16-bit RGBA PNG (PIL can't write those). rgba: float (H, W, 4) in 0..1."""
    h, w = rgba.shape[:2]
    data = np.round(np.clip(rgba, 0, 1) * 65535).astype(">u2").reshape(h, w * 4)
    raw = b"".join(b"\x00" + row.tobytes() for row in data)

    def chunk(tag, payload):
        c = struct.pack(">I", len(payload)) + tag + payload
        return c + struct.pack(">I", zlib.crc32(tag + payload) & 0xFFFFFFFF)

    with open(path, "wb") as f:
        f.write(b"\x89PNG\r\n\x1a\n")
        f.write(chunk(b"IHDR", struct.pack(">IIBBBBB", w, h, 16, 6, 0, 0, 0)))
        f.write(chunk(b"IDAT", zlib.compress(raw, 6)))
        f.write(chunk(b"IEND", b""))


def write_png8(path, arr):
    arr = np.round(np.clip(arr, 0, 1) * 255).astype(np.uint8)
    Image.fromarray(arr, "RGBA" if arr.ndim == 3 else "L").save(path, optimize=False)


def safe(s):
    s = re.sub(r"[^A-Za-z0-9._-]+", "_", s).strip("._")
    return s[:48] or "layer"


def _resize(arr, w, h):
    if arr.shape[1] == w and arr.shape[0] == h:
        return arr
    from .composite import _resize as r
    return r(arr, w, h)


def full_layer(node, channel, tile, size, out_size):
    crop = node.crop(channel, tile)
    if crop is None:
        return None
    img = crop.place(size[0], size[1], 0.0)
    return _resize(img, *out_size)


def full_mask(node, size, out_size):
    """Mask combined with every enclosing folder's mask, or None."""
    masks = []
    n = node
    while n is not None and n.name is not None:
        if n.has_mask() and n.mask_enabled:
            crop, bg = n.mask_crop()
            m = crop.place(size[0], size[1], bg) if crop is not None else np.full((size[1], size[0]), bg, np.float32)
            masks.append(m)
        n = n.parent
    if not masks:
        return None
    m = masks[0]
    for other in masks[1:]:
        m = m * other
    return _resize(m, *out_size)


def export_texture_set(ts, out_dir, bundle_name, skip_hidden=False, normal_convention=None,
                       log=print, progress=None):
    """Write one bundle. Returns the manifest dict."""
    bdir = os.path.join(out_dir, bundle_name)
    mdir = os.path.join(bdir, "maps")
    os.makedirs(mdir, exist_ok=True)
    for f in os.listdir(mdir):
        if f.endswith(".png"):
            os.remove(os.path.join(mdir, f))
    W, H = ts.size
    scale = min(1.0, MAX_SIZE / float(max(W, H)))
    out_size = (max(1, int(round(W * scale))), max(1, int(round(H * scale))))
    notes = []
    if scale < 1.0:
        notes.append("textures are %dx%d, scaled to %dx%d (PawPaint's limit is %d)"
                     % (W, H, out_size[0], out_size[1], MAX_SIZE))
    convention = normal_convention or ts.conventions.get("normal", "opengl")

    spec, index_of = [], {}
    nodes = ts.nodes()
    leaves = [n for n in nodes if not n.is_group]
    done = 0
    for n in nodes:
        parent = index_of.get(n.parent.uid) if n.parent is not None and n.parent.name is not None else None
        if n.parent is not None and n.parent.name is not None and parent is None:
            continue  # parent folder was skipped
        if skip_hidden and not n.user_visible:
            continue
        prim = n.primary_channel()
        pblend = n.blend.get(prim, "normal")
        mode = BLEND_TO_PAWPAINT.get(pblend)
        if mode is None:
            notes.append("%s: blend '%s' has no PawPaint match, used Normal" % (n.path(), pblend))
            mode = "Normal"
        entry = {"type": "Folder" if n.is_group else "Paint", "name": n.name[:256],
                 "visible": bool(n.user_visible), "opacity": round(n.opacity.get(prim, 1.0), 4),
                 "blendMode": mode}
        if parent is not None:
            entry["parent"] = parent

        if not n.is_group:
            done += 1
            if progress:
                progress(done, len(leaves), n.name)
            tag = "%03d_%s" % (len(spec) + 1, safe(n.name))
            entry["channels"], entry["channelOverrides"] = {}, {}
            for ch in ts.channels:
                kind = ts.kinds[ch]
                sixteen = ts.depth.get(ch, 8) > 8 and kind in ("signed", "scalar")
                wrote = False
                for tile in ts.tiles:
                    img = full_layer(n, ch, tile, ts.size, out_size)
                    if img is None or img[..., 3].max() <= 0:
                        continue
                    rel = "maps/%s_%s%s.png" % (tag, ch, "" if tile == 1001 else ".%d" % tile)
                    if sixteen:
                        write_png16(os.path.join(bdir, rel), img)
                    else:
                        write_png8(os.path.join(bdir, rel), img)
                    wrote = True
                    if tile == 1001:
                        entry["channels"][ch] = rel
                    else:
                        entry.setdefault("tiles", {}).setdefault(str(tile), {})[ch] = rel
                if not wrote:
                    continue
                cb = n.blend.get(ch, pblend)
                cop = n.opacity.get(ch, 1.0)
                ov = {}
                if kind == "signed":
                    ov["blendMode"] = "Add" if cb == "linear_dodge" else "Replace"
                elif kind == "vector":
                    pass  # normal channels only take Normal
                elif BLEND_TO_PAWPAINT.get(cb, "Normal") != mode:
                    ov["blendMode"] = BLEND_TO_PAWPAINT.get(cb, "Normal")
                if abs(cop - entry["opacity"]) > 1e-4:
                    ov["opacity"] = round(cop, 4)
                if ov:
                    entry["channelOverrides"][ch] = ov
            if not entry["channels"] and "tiles" not in entry:
                if not n.note:  # reference-only layers (from .spp) are expected to be empty
                    notes.append("%s: no pixels in any channel, skipped" % n.path())
                continue
            if "normal" in entry["channels"]:
                entry["normalConvention"] = convention
            m = full_mask(n, ts.size, out_size)
            if m is not None:
                rel = "maps/%s_mask.png" % tag
                write_png8(os.path.join(bdir, rel), m)
                entry["masks"] = [{"path": rel, "name": "Mask"}]
                if len(ts.tiles) > 1:
                    notes.append("%s: mask uses tile 1001 only" % n.path())
        spec.append(entry)
        index_of[n.uid] = len(spec)

    # Drop folders that ended up empty (repeat: removing one can empty its parent).
    alive = set(range(1, len(spec) + 1))
    while True:
        used = {spec[i - 1].get("parent") for i in alive}
        dead = {i for i in alive if spec[i - 1]["type"] == "Folder" and i not in used}
        if not dead:
            break
        alive -= dead
    keep = sorted(alive)
    remap = {old: new for new, old in enumerate(keep, 1)}
    final = []
    for old in keep:
        e = dict(spec[old - 1])
        if "parent" in e:
            if e["parent"] in remap:
                e["parent"] = remap[e["parent"]]
            else:
                e.pop("parent")
        final.append(e)

    custom = [{"id": c, "name": c.replace("_", " ").title(), "kind": ts.kinds[c]}
              for c in ts.channels if c not in BUILTIN_KINDS]
    manifest = {"format": "pawpaint-layer-bundle", "version": 1, "layers": final,
                "substance": {"textureSet": bundle_name, "source": "psd", "notes": notes,
                              "udimTiles": ts.tiles}}
    if custom:
        manifest["channels"] = custom
    with open(os.path.join(bdir, "manifest.json"), "w", encoding="utf-8") as f:
        json.dump(manifest, f, indent=2)
    for n in notes:
        log("  note: " + n)
    log("  %s: %d layer(s) -> %s" % (bundle_name, len(final), bdir))
    return manifest


def export_project(project, out_dir, names=None, skip_hidden=False, normal_convention=None,
                   log=print, progress=None):
    """names: optional {texture set name: PawPaint material name}."""
    os.makedirs(out_dir, exist_ok=True)
    names = names or {}
    index = {"format": "pawpaint-substance-export", "version": 1,
             "source": (os.path.splitext(os.path.basename(project.spp.path))[0] if getattr(project, "spp", None)
                        else os.path.basename(os.path.normpath(project.folder or "psd"))),
             "exporter": "pawbridge-linux", "textureSets": []}
    for ts_name, ts in sorted(project.sets.items()):
        target = names.get(ts_name) or ts_name
        log("Exporting %s as '%s'..." % (ts_name, target))
        man = export_texture_set(ts, out_dir, safe(target), skip_hidden, normal_convention, log, progress)
        index["textureSets"].append({"name": target, "bundle": safe(target), "layers": len(man["layers"])})
    sp = getattr(project, "spp", None)
    if sp is not None and sp.meshes:
        from .spp import assbin
        obj = os.path.join(out_dir, "model.obj")
        assbin.write_obj(sp.meshes, obj, material_of=sp.material_name_of_mesh)
        index["model"] = "model.obj"
        log("  mesh -> %s (open this model in PawPaint)" % obj)
    with open(os.path.join(out_dir, "substance_export.json"), "w", encoding="utf-8") as f:
        json.dump(index, f, indent=2)
    log("Done. In PawPaint: Plugins > Substance Import..., folder " + out_dir)
    return index
