"""Composite a PawPaint layer bundle the way PawPaint does.

Follows composite.frag and layer_merge.frag from PawPaint's shaders folder, and
what PawPaint itself exported in a live test (2026-11-29):
  * a channel is mixed as stored: mix(base, blend(base, top), alpha), with
    alpha = opacity * map alpha * masks (colour channels are sRGB values);
  * a channel's own opacity replaces the layer's;
  * height (signed): Replace mixes, only where the value isn't exactly mid
    gray (a Fill layer always counts as painted); anything else adds
    (value - 0.5) * alpha;
  * normals blend Normal only;
  * a Normal folder passes its layers through: each blends onto what's below,
    with the folder's opacity (and masks) multiplied into its alpha. Measured:
    a 50% folder of red then blue over gray gave [96, 32, 159], each child at
    50%, not blue at 50% ([64, 64, 191]);
  * a folder with a mode of its own merges its layers on their own (content
    plus coverage) and blends that content over the WHOLE texture at the
    folder's opacity, ignoring coverage: a Multiply folder turned everything
    outside its layers into transparent black, a Screen folder left it alone.
Used by the tests to check that an exported bundle shows what Painter showed.
"""

import json
import os

import numpy as np
from PIL import Image

BLENDS = {
    "Normal": lambda b, t: t + 0 * b,
    "Multiply": lambda b, t: b * t,
    "Screen": lambda b, t: 1 - (1 - b) * (1 - t),
    "Add": lambda b, t: np.minimum(b + t, 1),
}
SIGNED = {"height"}


def load(path, size):
    """A bundle image stretched to size, as float RGBA (or gray for masks)."""
    im = Image.open(path)
    if im.mode in ("I;16", "I;16B", "I"):
        a = np.asarray(im, np.float32) / 65535.0
        a = np.asarray(Image.fromarray(a, "F").resize(size, Image.BILINEAR))
        return np.dstack([a, a, a, np.ones_like(a)])
    if im.size != size:
        im = im.resize(size, Image.BILINEAR)
    a = np.asarray(im.convert("RGBA"), np.float32) / 255.0
    return a


def _png16(path):
    """RGBA of a 16-bit PNG written by bundle.write_png16, or None for others."""
    import struct
    import zlib
    data = open(path, "rb").read()
    w, h, depth, ctype = struct.unpack(">IIBB", data[16:26])
    if depth != 16:
        return None
    idat, p = b"", 8
    while p < len(data):
        n = struct.unpack(">I", data[p:p + 4])[0]
        if data[p + 4:p + 8] == b"IDAT":
            idat += data[p + 8:p + 8 + n]
        p += 12 + n
    ch = {6: 4, 0: 1}[ctype]
    rows = np.frombuffer(zlib.decompress(idat), np.uint8).reshape(h, 1 + w * ch * 2)
    a = np.frombuffer(rows[:, 1:].tobytes(), ">u2").reshape(h, w, ch).astype(np.float32) / 65535.0
    return a


def image(path, size):
    a = _png16(path)
    if a is None:
        return load(path, size)
    if a.shape[2] == 1:
        g = a[..., 0]
        if g.shape[::-1] != size:
            g = np.asarray(Image.fromarray(g, "F").resize(size, Image.BILINEAR))
        return np.dstack([g, g, g, np.ones_like(g)])
    if a.shape[1::-1] != size:
        a = np.dstack([np.asarray(Image.fromarray(a[..., i], "F").resize(size, Image.BILINEAR)) for i in range(4)])
    return a


def composite(bundle_dir, channel, size, default):
    """Final value of one channel (H, W, C) for a bundle folder."""
    man = json.load(open(os.path.join(bundle_dir, "manifest.json")))
    layers = man["layers"]
    W, H = size
    comps = len(default)

    def img(rel):  # not cached: full-size layers add up to gigabytes at 4K
        return image(os.path.join(bundle_dir, rel), size)

    def layer_alpha(L):
        a = np.ones((H, W), np.float32)
        for m in L.get("masks", []):
            if m.get("enabled", True) is not False:
                v = img(m["path"])[..., 0]
                a = a * (1 - v if m.get("invert") else v)
        return a

    def apply(L, base, cov=None, outer=None):
        """One Paint/Fill layer onto base; returns new content (and coverage when merging on its own).
        outer: the alpha enclosing pass-through folders multiply in."""
        rel = L.get("channels", {}).get(channel)
        if not rel:
            return base, cov
        top = img(rel)
        ov = L.get("channelOverrides", {}).get(channel, {})
        op = ov.get("opacity", L.get("opacity", 1.0))
        mode = ov.get("blendMode", L.get("blendMode", "Normal"))
        a = op * layer_alpha(L)
        if outer is not None:
            a = a * outer
        if channel in SIGNED:
            # composite.frag skips coverage for signed channels (painted = not mid gray),
            # so a map's alpha is taken as fading its height to mid gray on import.
            t = 0.5 + (top[..., 0] - 0.5) * top[..., 3]
            if mode == "Replace":
                if L["type"] == "Fill":
                    painted = np.ones_like(t)
                else:
                    painted = (np.abs(t - 0.5) > 1.0 / 65535).astype(np.float32)
                return base + (t - base[..., 0])[..., None] * (a * painted)[..., None], cov
            return np.clip(base + ((t - 0.5) * a)[..., None], 0, 1), cov
        a = a * top[..., 3]
        t = top[..., :comps]
        if channel == "normal":
            mode = "Normal"
        blended = BLENDS.get(mode, BLENDS["Normal"])(base, t)
        if cov is None:
            return base + (blended - base) * a[..., None], None
        out_cov = a + cov * (1 - a)
        safe = np.where(out_cov > 0, out_cov, 1)[..., None]
        content = np.where(out_cov[..., None] > 0, (blended * a[..., None] + base * (cov * (1 - a))[..., None]) / safe, base)
        return content, out_cov

    def run(parent, base, cov=None, outer=None):
        for i, L in enumerate(layers, 1):
            if L.get("parent") != parent or L.get("visible", True) is False:
                continue
            if L["type"] != "Folder":
                base, cov = apply(L, base, cov, outer)
                continue
            op = L.get("opacity", 1.0)
            mode = L.get("blendMode", "Normal")
            fa = op * layer_alpha(L)
            if outer is not None:
                fa = fa * outer
            if mode == "Normal" or cov is not None:
                # Pass-through (inside a merged folder, too: its layers merge one by one).
                base, cov = run(i, base, cov, fa)
                continue
            if channel in SIGNED:
                # Unmeasured: taken as starting flat and adding the folder's relief.
                col, _ = run(i, np.full_like(base, 0.5), np.ones((H, W), np.float32))
                base = np.clip(base + (col - 0.5) * fa[..., None], 0, 1)
                continue
            col, _ = run(i, np.zeros_like(base), np.zeros((H, W), np.float32))
            m = "Normal" if channel == "normal" else mode
            blended = BLENDS.get(m, BLENDS["Normal"])(base, col)
            base = base + (blended - base) * fa[..., None]   # coverage ignored, as measured
        return base, cov

    start = np.broadcast_to(np.asarray(default, np.float32), (H, W, comps)).copy()
    return run(None, start)[0]
