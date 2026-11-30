"""Runs the Substance Painter exporter against fake_sp and checks the result.

    python3 tests/test_bridge.py [output_dir]
"""

import json
import os
import sys
import tempfile

import numpy as np
from PIL import Image

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
sys.path.insert(0, os.path.join(HERE, "..", "substance_painter", "plugins"))

import fake_sp  # noqa: E402

fake_sp.install()
import pawpaint_bridge as pb  # noqa: E402

CT, BM, NT = fake_sp.ChannelType, fake_sp.BlendingMode, fake_sp.NodeType
H, W = fake_sp.H, fake_sp.W


# Qt isn't available here, so swap the image I/O for PIL versions.
def load_image(path):
    im = Image.open(path)
    if im.mode in ("I;16", "I"):
        a = np.asarray(im, dtype=np.float64) / 65535.0
        return np.dstack([a, a, a, np.ones_like(a)])
    a = np.asarray(im.convert("RGBA"), dtype=np.float64) / 255.0
    return a


def save_image(path, rgb, alpha=None, sixteen=False):
    if rgb.ndim == 2:
        rgb = np.repeat(rgb[..., None], 3, axis=2)
    if alpha is None:
        alpha = np.ones(rgb.shape[:2])
    if sixteen:
        assert alpha.min() == 1.0, "16-bit test writer only handles opaque maps"
        Image.fromarray(np.round(rgb[..., 0] * 65535).astype(np.uint16)).save(path)
        return
    rgba = np.dstack([rgb[..., :3], alpha])
    Image.fromarray(np.round(np.clip(rgba, 0, 1) * 255).astype(np.uint8), "RGBA").save(path)


pb.load_image, pb.save_image = load_image, save_image

yy, xx = np.mgrid[0:H, 0:W] / (H - 1)


def build_scene():
    base = fake_sp.Node("Base", NT.FillLayer)
    base.set_source(CT.BaseColor, fake_sp.Color(0.1, 0.2, 0.7))
    base.set_source(CT.Roughness, 0.6)

    circle = np.clip(1.5 - np.hypot(xx - 0.5, yy - 0.5) * 5, 0, 1)
    scratches = fake_sp.Node("Scratches")
    scratches.content[CT.BaseColor] = (fake_sp._full((0.85, 0.85, 0.8)), circle)
    scratches.content[CT.Metallic] = (fake_sp._full(1.0), circle)
    scratches.content[CT.Height] = (fake_sp._full(0.8), circle)

    decal = fake_sp.Node("Hidden decal")
    square = ((xx < 0.3) & (yy < 0.3)).astype(float)
    decal.content[CT.BaseColor] = (fake_sp._full((1.0, 0.0, 0.0)), square)
    decal.visible = False

    wear = fake_sp.Node("Wear", NT.GroupLayer, [scratches, decal])
    wear.group_opacity = 0.8

    grime = fake_sp.Node("Grime")
    grad = xx.copy()  # soft left-to-right coverage
    grime.content[CT.BaseColor] = (fake_sp._full((0.4, 0.3, 0.2)), grad)
    grime.content[CT.Roughness] = (fake_sp._full(0.95), grad)
    grime.blend[CT.BaseColor] = BM.Multiply
    grime.opacity[CT.BaseColor] = 0.6
    grime.opacity[CT.Roughness] = 0.5

    stack = fake_sp.Stack([grime, wear, base])  # top first
    ts = fake_sp.TextureSet("Body", stack)
    fake_sp.STATE["texture_sets"] = [ts]
    return ts, dict(base=base, scratches=scratches, decal=decal, wear=wear, grime=grime,
                    circle=circle, grad=grad, square=square)


def snapshot(stack):
    out = []

    def walk(nodes):
        for n in nodes:
            out.append((n.name, n.visible, n.group_opacity,
                        tuple(sorted((c.value, n.blend[c].name, n.opacity[c]) for c in CT))))
            walk(n.children)
    walk(stack.roots)
    return out


def pawpaint_composite(bundle_dir, manifest, chan, default):
    """Rebuild the final base color the way PawPaint blends the bundle."""
    layers = manifest["layers"]
    base = fake_sp._full(default)

    def over(out, L, ch, k):
        rel = L.get("channels", {}).get(ch)
        if not rel:
            return out
        img = load_image(os.path.join(bundle_dir, rel))
        v = img[..., :3] if out.ndim == 3 else img[..., 0]
        a = img[..., 3]
        ov = L.get("channelOverrides", {}).get(ch, {})
        op = ov.get("opacity", L.get("opacity", 1.0))
        mode = ov.get("blendMode", L.get("blendMode", "Normal"))
        a = a * op * k
        a = a[..., None] if out.ndim == 3 else a
        tgt = out * v if mode == "Multiply" else v
        return out + (tgt - out) * a

    def run(parent, out, k=1.0):
        # PawPaint folders pass their layers through, the folder's opacity applied to each.
        for i, L in enumerate(layers, start=1):
            if L.get("parent") != parent or L.get("visible") is False:
                continue
            if L["type"] == "Folder":
                out = run(i, out, k * L.get("opacity", 1.0))
            else:
                out = over(out, L, chan, k)
        return out
    return run(None, base)


def main():
    out_dir = sys.argv[1] if len(sys.argv) > 1 else tempfile.mkdtemp(prefix="ppb_")
    ts, s = build_scene()
    before = snapshot(ts.stack)

    # Ground truth: what Painter shows.
    truth_bc = fake_sp.composite(ts.stack.roots, CT.BaseColor, fake_sp._full(fake_sp.DEFAULTS["basecolor"]))
    truth_r = fake_sp.composite(ts.stack.roots, CT.Roughness, fake_sp._full(fake_sp.DEFAULTS["roughness"]))

    pb.export_project(out_dir, mode="layers", log=lambda m: None)

    # 1. The Painter stack is exactly as it was.
    assert snapshot(ts.stack) == before, "stack state was not restored"
    assert all(n.name != "__pawpaint_bridge_temp__" for n in ts.stack.roots), "temp fill left behind"

    index = json.load(open(os.path.join(out_dir, "substance_export.json")))
    assert index["format"] == "pawpaint-substance-export"
    bundle = os.path.join(out_dir, index["textureSets"][0]["bundle"])
    man = json.load(open(os.path.join(bundle, "manifest.json")))
    names = [(L["type"], L["name"], L.get("parent")) for L in man["layers"]]
    print("layers:", names)
    assert names == [("Paint", "Base", None), ("Folder", "Wear", None),
                     ("Paint", "Hidden decal", 2), ("Paint", "Scratches", 2),
                     ("Paint", "Grime", None)], names

    by = {L["name"]: L for L in man["layers"]}
    g = by["Grime"]
    assert g["blendMode"] == "Multiply" and abs(g["opacity"] - 0.6) < 1e-6, g
    assert g["channelOverrides"]["roughness"] == {"blendMode": "Normal", "opacity": 0.5}, g
    assert by["Hidden decal"]["visible"] is False
    assert abs(by["Wear"]["opacity"] - 0.8) < 1e-6
    assert set(by["Scratches"]["channels"]) == {"albedo", "metallic", "height"}, by["Scratches"]
    assert by["Scratches"]["channelOverrides"]["height"]["blendMode"] == "Add"

    # 2. Recovered coverage and color of one layer match the source.
    img = load_image(os.path.join(bundle, by["Scratches"]["channels"]["albedo"]))
    err_a = np.abs(img[..., 3] - s["circle"]).max()
    m = s["circle"] > 0.1
    err_c = np.abs(img[..., :3][m] - np.array([0.85, 0.85, 0.8])).max()
    print("scratches alpha err %.4f, color err %.4f" % (err_a, err_c))
    assert err_a < 3 / 255 and err_c < 0.05

    # 3. Rebuilding the stack PawPaint-style gives Painter's final result.
    pp_bc = pawpaint_composite(bundle, man, "albedo", fake_sp.DEFAULTS["basecolor"])
    pp_r = pawpaint_composite(bundle, man, "roughness", fake_sp.DEFAULTS["roughness"])
    e1, e2 = np.abs(pp_bc - truth_bc).max(), np.abs(pp_r - truth_r).max()
    print("end-to-end basecolor err %.4f, roughness err %.4f" % (e1, e2))
    assert e1 < 4 / 255 and e2 < 4 / 255

    # 4. Height is relative (mid gray = flat).
    h = load_image(os.path.join(bundle, by["Scratches"]["channels"]["height"]))[..., 0]
    want = 0.5 + s["circle"] * (0.8 - 0.5)
    assert np.abs(h - want).max() < 2 / 255, np.abs(h - want).max()

    # 5. Flattened mode also works.
    flat_dir = out_dir + "_flat"
    pb.export_project(flat_dir, mode="flattened", log=lambda m: None)
    fman = json.load(open(os.path.join(flat_dir, "Body", "manifest.json")))
    assert len(fman["layers"]) == 1 and "albedo" in fman["layers"][0]["channels"]
    # A folder with a mode is exported Normal, and its layers take the mode: PawPaint
    # would blend a Multiply folder over the whole texture, blackening the rest.
    inner = fake_sp.Node("Inner", NT.GroupLayer, [fake_sp.Node("Leaf")])
    outer = fake_sp.Node("Outer", NT.GroupLayer, [inner])
    outer.group_mode = BM.Multiply
    assert pb.folder_blend([outer, inner, inner.children[0]]) == "Multiply"
    assert pb.folder_blend([inner, inner.children[0]]) is None
    print("exports run:", fake_sp.STATE["exports"])
    print("OK bridge ->", out_dir)


if __name__ == "__main__":
    main()
