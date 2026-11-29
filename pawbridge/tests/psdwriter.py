"""Minimal layered PSD writer for test files (8-bit RGB or grayscale, raw data).

Follows Adobe's PSD file format spec: layer records with an alpha channel,
an optional user mask, and folders written as section dividers ('lsct').
"""

import struct

import numpy as np

BLEND_KEYS = {"normal": b"norm", "multiply": b"mul ", "screen": b"scrn", "overlay": b"over",
              "soft_light": b"sLit", "hard_light": b"hLit", "linear_dodge": b"lddg",
              "color_dodge": b"div ", "pass_through": b"pass"}


class L:
    """A pixel layer. rgba: float (H, W, C+1) with alpha last, full canvas."""

    def __init__(self, name, rgba, blend="normal", opacity=1.0, visible=True, mask=None):
        self.name, self.rgba, self.blend, self.opacity = name, rgba, blend, opacity
        self.visible, self.mask, self.children = visible, mask, None


class G:
    def __init__(self, name, children, blend="pass_through", opacity=1.0, visible=True, mask=None):
        self.name, self.children, self.blend = name, children, blend
        self.opacity, self.visible, self.mask = opacity, visible, mask


def _u8(a):
    return np.round(np.clip(a, 0, 1) * 255).astype(np.uint8)


def _pascal(name):
    b = name.encode("latin-1", "replace")[:255]
    s = bytes([len(b)]) + b
    return s + b"\x00" * ((4 - len(s) % 4) % 4)


def _record(name, rect, channels, blend, opacity, visible, mask, divider=None):
    top, left, bottom, right = rect
    out = struct.pack(">iiiiH", top, left, bottom, right, len(channels))
    for cid, data in channels:
        out += struct.pack(">hI", cid, len(data) + 2)
    out += b"8BIM" + BLEND_KEYS.get(blend, b"norm")
    flags = 0 if visible else 0x02
    out += struct.pack(">BBBB", int(round(opacity * 255)), 0, flags, 0)
    extra = b""
    if mask is not None:
        extra += struct.pack(">IiiiiBBxx", 20, 0, 0, mask.shape[0], mask.shape[1], 0, 0)
    else:
        extra += struct.pack(">I", 0)
    extra += struct.pack(">I", 0)  # blending ranges
    extra += _pascal(name)
    if divider is not None:
        kind, key = divider
        payload = struct.pack(">I", kind) + (b"8BIM" + key if key else b"")
        extra += b"8BIM" + b"lsct" + struct.pack(">I", len(payload)) + payload
    uni = name.encode("utf-16-be")
    payload = struct.pack(">I", len(name)) + uni
    payload += b"\x00" * ((4 - len(payload) % 4) % 4)
    extra += b"8BIM" + b"luni" + struct.pack(">I", len(payload)) + payload
    out += struct.pack(">I", len(extra)) + extra
    return out


def save(path, size, layers, gray=False):
    """layers: bottom-first list of L / G."""
    W, H = size
    ncol = 1 if gray else 3
    records, data = [], []

    def emit(items):
        for it in items:
            if isinstance(it, G):
                # bottom: end-of-folder divider, then children, then the folder itself
                records.append(_record("</Layer group>", (0, 0, 0, 0),
                                       [(c, b"") for c in [-1] + list(range(ncol))],
                                       "normal", 1.0, True, None, divider=(3, None)))
                data.append([b""] * (ncol + 1))
                emit(it.children)
                chans = [(c, b"") for c in [-1] + list(range(ncol))]
                if it.mask is not None:
                    chans.append((-2, _u8(it.mask).tobytes()))
                records.append(_record(it.name, (0, 0, 0, 0) if it.mask is None else (0, 0, H, W),
                                       chans, "normal" if it.blend == "pass_through" else it.blend,
                                       it.opacity, it.visible, it.mask,
                                       divider=(1, BLEND_KEYS.get(it.blend, b"norm"))))
                data.append([d for _, d in chans])
            else:
                px = _u8(it.rgba)
                chans = [(-1, px[..., -1].tobytes())] + [(c, px[..., c].tobytes()) for c in range(ncol)]
                if it.mask is not None:
                    chans.append((-2, _u8(it.mask).tobytes()))
                records.append(_record(it.name, (0, 0, H, W), chans, it.blend, it.opacity,
                                       it.visible, it.mask))
                data.append([d for _, d in chans])
    emit(layers)

    info = struct.pack(">h", len(records)) + b"".join(records)
    for chans in data:
        for d in chans:
            info += struct.pack(">H", 0) + d
    if len(info) % 2:
        info += b"\x00"
    lm = struct.pack(">I", len(info)) + info + struct.pack(">I", 0)
    with open(path, "wb") as f:
        f.write(b"8BPS" + struct.pack(">H6xHIIHH", 1, ncol, H, W, 8, 1 if gray else 3))
        f.write(struct.pack(">I", 0))  # color mode data
        f.write(struct.pack(">I", 0))  # image resources
        f.write(struct.pack(">I", len(lm)) + lm)
        f.write(struct.pack(">H", 0) + b"\x80" * (W * H * ncol))  # merged image (unused)
