"""Checks the .spp reader on a real Painter file (not shipped with the repo).

    python3 tests/test_spp.py path/to/project.spp

Besides parsing, it checks that the cached maps line up with the mesh: the
sharp edges in a map (paint strokes, polygon-fill masks) follow the borders of
the UV islands it was painted on. A map read upside down, or meshes matched to
the wrong texture set, line up no better than chance.
"""
import os
import sys

import numpy as np

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(HERE, ".."))

from pawbridge.spp import SppProject, open_container  # noqa: E402
from pawbridge.spp.sppdoc import MAGIC, Parser  # noqa: E402

_near_cache = {}


def near_border(key, meshes, w, h):
    """Texels within 2 px of a UV island border of these meshes."""
    if (key, w, h) not in _near_cache:
        from PIL import Image, ImageDraw
        mask = Image.new("L", (w, h))
        draw = ImageDraw.Draw(mask)
        for m in meshes:
            for tri in m.uvs[m.faces]:
                draw.polygon([(u * w, (1 - v) * h) for u, v in tri], fill=255)
        inside = np.asarray(mask) > 0
        border = np.zeros_like(inside)
        for dy, dx in ((0, 1), (0, -1), (1, 0), (-1, 0)):
            border |= inside & ~np.roll(np.roll(inside, dy, 0), dx, 1)
        near = border.copy()
        for dy in range(-2, 3):
            for dx in range(-2, 3):
                near |= np.roll(np.roll(border, dy, 0), dx, 1)
        _near_cache[(key, w, h)] = near
    return _near_cache[(key, w, h)]


def on_border(im, near):
    """The share of the map's sharp edges that lie near a border, as a multiple of
    chance (the share of the texture that is near a border); 0 with too few edges."""
    g = np.maximum(np.abs(np.diff(im, axis=0, append=im[-1:])), np.abs(np.diff(im, axis=1, append=im[:, -1:])))
    edges = g > 0.08
    if edges.sum() < 1000 or not near.any():
        return 0.0
    return float(near[edges].mean()) / float(near.mean())


def meshes_of(sp, material):
    return [m for m in sp.meshes if sp.material_of_mesh(m) is material]


def orientation(sp, material):
    """{channel: (as read, flipped upside down)} in multiples of chance. Colour
    channels are left out: their decals sit inside the islands, away from borders."""
    meshes = meshes_of(sp, material)
    out = {}
    for ch, img in material.cached.items():
        if ch in ("albedo", "specular", "emission") or not meshes:
            continue
        near = near_border(material.name, meshes, img.shape[1], img.shape[0])
        out[ch] = (on_border(img[..., 0], near), on_border(img[::-1, :, 0], near))
    return out


def mapping(sp, material):
    """{channel: (its own meshes, the best other texture set's meshes)} in multiples
    of chance: a texture set's maps line up with its own meshes, not the others'."""
    out = {}
    own = meshes_of(sp, material)
    others = [o for o in sp.materials if o is not material and meshes_of(sp, o)]
    if not own or not others:
        return out
    for ch, img in material.cached.items():
        w, h = img.shape[1], img.shape[0]
        if near_border(material.name, own, w, h).mean() < 1e-4:
            continue  # its islands fill the whole texture (hair cards): no borders to line up with
        mine = on_border(img[..., 0], near_border(material.name, own, w, h))
        best = max(on_border(img[..., 0], near_border(o.name, meshes_of(sp, o), w, h)) for o in others)
        out[ch] = (mine, best)
    return out


def main(path):
    blobs = open_container(path)
    checked = 0
    for name, data in blobs.items():
        if data[:4] == MAGIC:
            p = Parser(data)
            p.parse_file()
            assert p.p == len(data) and not p.warnings, (name, p.p, len(data), p.warnings[:3])
            checked += 1
    print("tagged-binary files parsed with matching end offsets:", checked)
    sp = SppProject(path)
    assert sp.materials, "no materials"
    print("scene materials:", sp.scene_materials)
    for m in sp.materials:
        print("texture set %s: %dx%d, %d top-level layers, cached %s, %d mesh(es)" % (
            m.name, m.resolution[0], m.resolution[1], len(m.layers), sorted(m.cached), len(meshes_of(sp, m))))
        for ch, img in m.cached.items():
            assert img.ndim == 3 and img.shape[2] == 4 and 0 <= img.min() and img.max() <= 1, ch
        for ch, (now, flipped) in orientation(sp, m).items():
            print("  %s: edges on UV borders %.1fx chance as read, %.1fx flipped" % (ch, now, flipped))
            if max(now, flipped) >= 2:  # a clear signal: the maps must line up with the UVs
                assert now > flipped, "%s/%s: cached map is upside down relative to the UVs" % (m.name, ch)
        for ch, (mine, other) in mapping(sp, m).items():
            print("  %s: edges on its meshes' UV borders %.1fx chance, on another set's %.1fx" % (ch, mine, other))
            if max(mine, other) >= 2:
                assert mine > other, "%s/%s: lines up with another texture set's meshes" % (m.name, ch)
    print("meshes:", [(x.name, len(x.positions), len(x.faces), sp.material_name_of_mesh(x)) for x in sp.meshes])
    assert all(x.uvs is not None and x.faces.max() < len(x.positions) for x in sp.meshes)
    for w in sp.warnings:
        print("warning:", w)
    print("SPP TEST PASSED")


if __name__ == "__main__":
    if len(sys.argv) < 2:
        print("usage: test_spp.py file.spp")
        sys.exit(0)
    main(sys.argv[1])
