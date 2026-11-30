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
MAX_NAME_BYTES = 256  # PawPaint refuses the whole import over a longer layer name
INDEX_FILE = "substance_export.json"
BLEND_TO_PAWPAINT = {
    "normal": "Normal", "pass_through": "Normal", "multiply": "Multiply",
    "screen": "Screen", "overlay": "Overlay", "soft_light": "Soft Light",
    "hard_light": "Hard Light", "linear_dodge": "Add",
}


PASS = ("normal", "pass_through")


def folder_mode(node, channel):
    """The blend of the nearest enclosing folder with a mode of its own (not Normal or
    pass-through) for a channel, or None. PawPaint folders pass their layers through;
    one with a mode would blend its content over the whole texture (a Multiply folder
    turns everything outside its layers black). So folders are exported Normal and
    their mode goes onto the layers inside."""
    p = node.parent
    while p is not None and p.name is not None:
        m = p.blend.get(channel, p.blend.get(p.primary_channel(), "normal"))
        if m not in PASS:
            return m
        p = p.parent
    return None


class ExportCancelled(Exception):
    """A progress callback returned False."""


def clip_utf8(s, limit=MAX_NAME_BYTES):
    """s cut to at most limit UTF-8 bytes, without splitting a character."""
    s = str(s)
    b = s.encode("utf-8")
    return s if len(b) <= limit else b[:limit].decode("utf-8", "ignore")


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


def write_png16_gray(path, gray, level=3):
    """16-bit grayscale PNG (masks: PawPaint keeps their 16 bits). gray: float (H, W) in 0..1."""
    h, w = gray.shape[:2]
    data = np.round(np.clip(gray, 0, 1) * 65535).astype(">u2")
    raw = b"".join(b"\x00" + row.tobytes() for row in data)

    def chunk(tag, payload):
        c = struct.pack(">I", len(payload)) + tag + payload
        return c + struct.pack(">I", zlib.crc32(tag + payload) & 0xFFFFFFFF)

    with open(path, "wb") as f:
        f.write(b"\x89PNG\r\n\x1a\n")
        f.write(chunk(b"IHDR", struct.pack(">IIBBBBB", w, h, 16, 0, 0, 0, 0)))
        f.write(chunk(b"IDAT", zlib.compress(raw, level)))
        f.write(chunk(b"IEND", b""))


SOLID = 8                # side of the map written for a uniform fill; PawPaint stretches it
FLAT_NUDGE = 3 / 65535.0  # PawPaint's Replace ignores exact mid gray as "not painted"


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
                       log=print, progress=None, material=None, source="psd", spp_layers=True):
    """Write one bundle into out_dir/bundle_name. Returns the manifest dict.

    material: the PawPaint material name the bundle is meant for (default bundle_name).
    progress(i, n, layer name): return False to stop (raises ExportCancelled).
    spp_layers: for an .spp with rebuilt layers, export them (else only Painter's
    exact result, as one visible layer).
    """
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
    # Reference-only nodes (an .spp's layer recipes) carry no pixels; they're listed in the app only.
    nodes = [n for n in ts.nodes() if not n.reference]
    rebuilt = any(n.rebuilt for n in nodes)
    flat = rebuilt and not spp_layers
    if flat:
        nodes = [n for n in nodes if not n.rebuilt]
    leaves = [n for n in nodes if not n.is_group]
    done = 0
    for n in nodes:
        parent = index_of.get(n.parent.uid) if n.parent is not None and n.parent.name is not None else None
        if n.parent is not None and n.parent.name is not None and parent is None:
            continue  # parent folder was skipped
        visible = True if (flat and n.exact) else n.user_visible
        if skip_hidden and not visible:
            continue
        prim = n.primary_channel()
        pblend = n.blend.get(prim, "normal")
        if n.is_group:
            if pblend not in PASS:
                notes.append("%s: folder blend '%s' is applied by the layers inside it (PawPaint folders "
                             "pass their layers through)" % (n.path(), pblend))
            pblend = "normal"
        elif pblend in PASS:
            pblend = folder_mode(n, prim) or pblend
        mode = BLEND_TO_PAWPAINT.get(pblend)
        if mode is None:
            notes.append("%s: blend '%s' has no PawPaint match, used Normal" % (n.path(), pblend))
            mode = "Normal"
        entry = {"type": "Folder" if n.is_group else "Paint", "name": clip_utf8(n.name),
                 "visible": bool(visible), "opacity": round(n.opacity.get(prim, 1.0), 4),
                 "blendMode": mode}
        if parent is not None:
            entry["parent"] = parent
        if n.exact:
            # Optional: the importer may leave it out when PawPaint is short of video memory.
            entry["substance"] = {"role": "painterResult"}

        if not n.is_group:
            done += 1
            if progress and progress(done, len(leaves), n.name) is False:
                raise ExportCancelled()
            tag = "%03d_%s" % (len(spec) + 1, safe(n.name))
            entry["channels"], entry["channelOverrides"] = {}, {}
            solid_only = True   # every map a uniform value: a Fill layer, which costs no paint textures
            for ch in ts.channels:
                kind = ts.kinds[ch]
                # PawPaint keeps 16-bit detail only for signed channels (and masks);
                # it reduces everything else to 8 bits, so a 16-bit file would be wasted.
                sixteen = kind == "signed" and ts.depth.get(ch, 8) > 8
                cb = n.blend.get(ch, n.blend.get(n.primary_channel(), "normal"))
                if cb in PASS and kind != "vector":
                    cb = folder_mode(n, ch) or cb
                wrote = False
                for tile in ts.tiles:
                    crop = n.crop(ch, tile)
                    solid = crop is not None and crop.uniform
                    if solid:
                        # A fill: a small solid map, which PawPaint stretches over the texture.
                        val = np.array(crop.value, np.float64)
                        if kind == "signed" and cb != "linear_dodge" and abs(val[0] - 0.5) < 0.5 / 65535:
                            val[:3] = 0.5 + FLAT_NUDGE  # flat height must still count as painted in Replace
                        img = np.broadcast_to(val, (SOLID, SOLID, 4)).copy()
                    else:
                        img = full_layer(n, ch, tile, ts.size, out_size)
                    if img is None or img[..., 3].max() <= 0:
                        continue
                    solid_only = solid_only and solid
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
                notes.append("%s: no pixels in any channel, skipped" % n.path())
                continue
            if solid_only and "tiles" not in entry:
                # A Fill layer projects its 8x8 maps over the texture (UV, tiled once): the
                # same values, and no full-size paint texture per channel (32-80 MB each at 4K).
                entry["type"] = "Fill"
            if "normal" in entry["channels"] or any("normal" in t for t in entry.get("tiles", {}).values()):
                entry["normalConvention"] = convention
            m = full_mask(n, ts.size, out_size)
            if m is not None:
                rel = "maps/%s_mask.png" % tag
                if m.size and float(m.max() - m.min()) < 0.5 / 65535:
                    # All one value: PawPaint stretches a mask over the texture, and a small
                    # file saves the video memory a full-size mask image takes (~85 MB at 4K).
                    m = np.full((SOLID, SOLID), float(m.flat[0]), np.float32)
                if n.mask_bits > 8:
                    write_png16_gray(os.path.join(bdir, rel), m)
                else:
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

    rb = getattr(ts, "rebuild", None)
    if rebuilt and not flat and rb is not None and rb.stats:
        notes.insert(0, "layers rebuilt from Painter's layer stack; together they match Painter's result "
                        "to within 1/255 on %.1f%% of texels and within 4/255 on %.1f%%"
                     % (100 * rb.stats.get("within1", 0), 100 * rb.stats.get("within4", 0)))
        notes.extend(rb.notes)
    custom = [{"id": c, "name": c.replace("_", " ").title(), "kind": ts.kinds[c]}
              for c in ts.channels if c not in BUILTIN_KINDS]
    manifest = {"format": "pawpaint-layer-bundle", "version": 1, "layers": final,
                "substance": {"textureSet": material or bundle_name, "source": source, "notes": notes,
                              "udimTiles": ts.tiles}}
    if custom:
        manifest["channels"] = custom
    with open(os.path.join(bdir, "manifest.json"), "w", encoding="utf-8") as f:
        json.dump(manifest, f, indent=2)
    for n in notes:
        log("  note: " + n)
    log("  %s: %d layer(s) -> %s" % (bundle_name, len(final), bdir))
    return manifest


def bundle_dirs(targets):
    """{texture set: PawPaint material} -> {texture set: bundle folder name}, every
    folder distinct. 'Robot Body' and 'Robot_Body' would otherwise both become
    Robot_Body/, and the second export would overwrite the first."""
    out, used = {}, set()
    for ts_name in sorted(targets):
        base = safe(targets[ts_name])
        name, k = base, 2
        while name.lower() in used:  # case-insensitively, in case the folder is copied to Windows
            name = "%s_%d" % (base[:44], k)
            k += 1
        used.add(name.lower())
        out[ts_name] = name
    return out


def export_project(project, out_dir, names=None, skip_hidden=False, normal_convention=None,
                   log=print, progress=None, only=None, write_model=True, report=None, on_set=None,
                   spp_layers=True):
    """Write a bundle per texture set plus the substance_export.json index.

    names: optional {texture set name: PawPaint material name}.
    only: texture set names to export (default: all).
    write_model: for an .spp, also write its mesh as model.obj.
    progress(i, n, layer name): return False to cancel (raises ExportCancelled).
    report: optional list; gets one {textureSet, name, bundle, layers, notes} dict per set.
    on_set(i, n, texture set name): called before each texture set is written.
    spp_layers: for an .spp, export Painter's rebuilt layers (else its exact final result only).
    """
    os.makedirs(out_dir, exist_ok=True)
    names = names or {}
    sp = getattr(project, "spp", None)
    with_model = bool(write_model and sp is not None and sp.meshes)
    from .spp.assbin import obj_name, write_obj
    sets = sorted(s for s in project.sets if only is None or s in only)
    targets = {}
    for s in sets:
        target = (names.get(s) or s).strip() or s
        # The model's usemtl lines carry the same name, so PawPaint's material and
        # the bundle always match.
        targets[s] = obj_name(target) if with_model else target
    folders = bundle_dirs(targets)
    index_path = os.path.join(out_dir, INDEX_FILE)
    if os.path.exists(index_path):
        os.remove(index_path)  # an index from an earlier export would point at bundles rewritten below
    index = {"format": "pawpaint-substance-export", "version": 1,
             "source": (os.path.splitext(os.path.basename(sp.path))[0] if sp is not None
                        else os.path.basename(os.path.normpath(project.folder or "psd"))),
             "exporter": "pawbridge-linux", "textureSets": []}
    for i, ts_name in enumerate(sets, 1):
        target, folder = targets[ts_name], folders[ts_name]
        if on_set:
            on_set(i, len(sets), ts_name)
        log("Exporting %s as '%s'..." % (ts_name, target))
        man = export_texture_set(project.sets[ts_name], out_dir, folder, skip_hidden, normal_convention,
                                 log, progress, material=target, source="spp" if sp is not None else "psd",
                                 spp_layers=spp_layers)
        if report is not None:
            report.append({"textureSet": ts_name, "name": target, "bundle": folder,
                           "layers": len(man["layers"]), "notes": man["substance"]["notes"]})
        if not man["layers"]:
            log("  %s: nothing to export, left out of the index" % ts_name)
            continue
        index["textureSets"].append({"name": target, "textureSet": ts_name, "bundle": folder,
                                     "layers": len(man["layers"])})
    if with_model:
        obj = os.path.join(out_dir, "model.obj")

        def material_of(mesh):
            name = sp.material_name_of_mesh(mesh)
            return targets.get(name) or obj_name(name)
        write_obj(sp.meshes, obj, material_of=material_of)
        index["model"] = "model.obj"
        log("  mesh -> %s (open this model in PawPaint)" % obj)
    with open(index_path, "w", encoding="utf-8") as f:
        json.dump(index, f, indent=2)
    log("Done. In PawPaint: Plugins > Substance Import..., folder " + out_dir)
    return index
