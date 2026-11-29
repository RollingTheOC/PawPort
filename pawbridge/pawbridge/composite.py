"""Layer blending for the preview (numpy, at preview resolution)."""

import numpy as np
from PIL import Image

from .psdstack import DEFAULTS


def blend(mode, b, s, signed=False):
    """signed: a signed channel (height), where mid gray is 'no change', so
    adding a layer raises or lowers by its offset from mid gray."""
    if mode in ("normal", "pass_through", "dissolve"):
        return s
    if mode == "multiply":
        return b * s
    if mode == "screen":
        return 1 - (1 - b) * (1 - s)
    if mode == "overlay":
        return np.where(b < 0.5, 2 * b * s, 1 - 2 * (1 - b) * (1 - s))
    if mode == "hard_light":
        return np.where(s < 0.5, 2 * b * s, 1 - 2 * (1 - b) * (1 - s))
    if mode == "soft_light":
        d = np.where(b <= 0.25, ((16 * b - 12) * b + 4) * b, np.sqrt(np.maximum(b, 0)))
        return np.where(s <= 0.5, b - (1 - 2 * s) * b * (1 - b), b + (2 * s - 1) * (d - b))
    if mode in ("linear_dodge", "add"):
        return np.clip(b + s - 0.5 if signed else b + s, 0, 1)
    if mode == "darken":
        return np.minimum(b, s)
    if mode == "lighten":
        return np.maximum(b, s)
    if mode == "difference":
        return np.abs(b - s)
    if mode == "subtract":
        return np.clip(b - s, 0, 1)
    if mode == "linear_burn":
        return np.clip(b + s - 1, 0, 1)
    if mode == "color_burn":
        return np.where(s > 0, 1 - np.clip((1 - b) / np.maximum(s, 1e-6), 0, 1), 0)
    if mode == "color_dodge":
        return np.where(s < 1, np.clip(b / np.maximum(1 - s, 1e-6), 0, 1), 1)
    return s


def _resize(arr, w, h):
    """Resize a float array (H, W[, C]) with PIL, keeping float precision."""
    if arr.shape[1] == w and arr.shape[0] == h:
        return arr
    if arr.ndim == 2:
        return np.asarray(Image.fromarray(arr.astype(np.float32), "F").resize((w, h), Image.BILINEAR))
    chans = [np.asarray(Image.fromarray(arr[..., i].astype(np.float32), "F").resize((w, h), Image.BILINEAR))
             for i in range(arr.shape[2])]
    return np.dstack(chans)


class Previewer:
    """Caches each layer at preview size and blends the stack on demand."""

    def __init__(self, texture_set):
        self.ts = texture_set
        self.pw, self.ph = texture_set.preview_size()
        W, H = texture_set.size
        self.sx, self.sy = self.pw / float(W), self.ph / float(H)
        self._cache = {}

    def _scaled(self, crop, background):
        """Preview-size full canvas from a full-res crop."""
        h, w = crop.data.shape[:2]
        nw, nh = max(1, int(round(w * self.sx))), max(1, int(round(h * self.sy)))
        small = _resize(crop.data, nw, nh)
        from .psdstack import Crop
        return Crop(small, round(crop.left * self.sx), round(crop.top * self.sy)).place(
            self.pw, self.ph, background)

    def layer_rgba(self, node, channel, tile=1001):
        key = ("rgba", node.uid, channel, tile)
        if key not in self._cache:
            crop = node.crop(channel, tile)
            if crop is None:
                self._cache[key] = None
            elif crop.uniform:
                self._cache[key] = crop.place(self.pw, self.ph, 0.0)
            else:
                self._cache[key] = self._scaled(crop, 0.0).astype(np.float32)
        return self._cache[key]

    def layer_mask(self, node):
        """Preview-size mask (H, W) or None."""
        key = ("mask", node.uid)
        if key not in self._cache and node.mask_fn is not None:
            # A computed mask: sample it at about preview size instead of building it full size.
            stride = max(1, int(self.ts.size[0] // self.pw))
            m = node.mask_fn(stride)
            if m.shape != (self.ph, self.pw):
                m = _resize(m.astype(np.float32), self.pw, self.ph)
            self._cache[key] = m.astype(np.float32)
        if key not in self._cache:
            crop, bg = node.mask_crop()
            if crop is None:
                self._cache[key] = None if not node.has_mask() else np.full((self.ph, self.pw), bg, np.float32)
            else:
                self._cache[key] = self._scaled(crop, bg).astype(np.float32)
        return self._cache[key]

    def default(self, channel):
        v = DEFAULTS.get(channel, (0.0, 0.0, 0.0))
        out = np.empty((self.ph, self.pw, 3), np.float32)
        out[...] = v
        return out

    def composite(self, channel, tile=1001):
        """Final channel as float32 (H, W, 3), honoring visibility toggles."""
        return self._stack(self.ts.root.children, channel, tile, self.default(channel))

    def _stack(self, nodes, channel, tile, out, alpha=None, folder_mode=None):
        """Blend nodes onto out the way PawPaint does. Its folders pass their layers
        through: each child blends onto what's below, with the folder's opacity and
        mask multiplied into its own (alpha). A folder's own mode is exported onto the
        layers inside it (bundle.folder_mode), so it's passed down here the same way."""
        signed = self.ts.kinds.get(channel) == "signed"
        for n in nodes:
            if not n.user_visible:
                continue
            mask = self.layer_mask(n) if (n.has_mask() and n.mask_enabled) else None
            op = n.opacity.get(channel, n.opacity.get(n.primary_channel(), 1.0))
            mode = n.blend.get(channel, n.blend.get(n.primary_channel(), "normal"))
            if n.is_group:
                if channel not in n.blend and not any(channel in d.sources for d in n.walk()):
                    continue
                a = np.full(out.shape[:2], op, np.float32)
                if mask is not None:
                    a = a * mask
                if alpha is not None:
                    a = a * alpha
                inner = folder_mode if mode in ("pass_through", "normal") else mode
                out = self._stack(n.children, channel, tile, out, a, inner)
                continue
            rgba = self.layer_rgba(n, channel, tile)
            if rgba is None:
                continue
            a = rgba[..., 3] * op
            if mask is not None:
                a = a * mask
            if alpha is not None:
                a = a * alpha
            if mode in ("pass_through", "normal") and folder_mode and not signed:
                mode = folder_mode
            res = blend(mode, out, rgba[..., :3], signed)
            out = out + (res - out) * a[..., None]
        return np.clip(out, 0, 1)


def to_uint8(img):
    return np.ascontiguousarray(np.round(np.clip(img, 0, 1) * 255).astype(np.uint8))
