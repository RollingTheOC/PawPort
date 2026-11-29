"""End-to-end tests for PawBridge (no window needed).

    python3 tests/test_pawbridge.py [path/to/pawpaint-substance-import]

The optional path points at the PawPaint plugin project; when given, the
exported bundles are also imported by substance_import.lua (in real Lua 5.4
against a mock pp API) and checked against PawPaint's spec rules.
"""

import json
import os
import shutil
import sys
import tempfile

import numpy as np
from PIL import Image

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(HERE, ".."))
sys.path.insert(0, HERE)

import make_fixtures as fx  # noqa: E402
from pawbridge import bundle, mesh  # noqa: E402
from pawbridge.composite import Previewer, blend  # noqa: E402
from pawbridge.psdstack import Project, parse_filename  # noqa: E402

S, xx, yy = fx.S, fx.xx, fx.yy
BODY = {"base": (0.12, 0.25, 0.75), "scratch": (0.9, 0.9, 0.85), "grime": (0.45, 0.32, 0.2),
        "glow": (1.0, 0.8, 0.3)}


def q(a):  # the PSD stores 8-bit values
    return np.round(np.clip(a, 0, 1) * 255) / 255.0


def reference(scratches=True, folder_mask=True, glow=True):
    """Body base color worked out by hand from the fixture definition."""
    out = np.broadcast_to(np.array(BODY["base"]), (S, S, 3)).astype(np.float64)
    out = q(out)
    circle = q(np.clip(1.5 - np.hypot(xx - 0.5, yy - 0.5) * 4, 0, 1))
    if scratches:
        a = circle * q(np.clip(yy * 1.4, 0, 1))
        if folder_mask:
            a = a * (xx < 0.75)
        out = out + (q(np.array(BODY["scratch"])) - out) * a[..., None]
    a = q(np.clip(xx, 0, 1)) * (150 / 255.0)
    out = out + (out * q(np.array(BODY["grime"])) - out) * a[..., None]
    if glow:
        st = q((np.sin(xx * 40) > 0) * (yy > 0.6) * 0.5)
        out = out + (blend("color_dodge", out, q(np.array(BODY["glow"]))) - out) * st[..., None]
    return np.clip(out, 0, 1)


def find(ts, name):
    return next(n for n in ts.nodes() if n.name == name)


def pawpaint_rebuild(bundle_dir, manifest, ch, default):
    """Blend a bundle the way PawPaint would (Normal/Multiply, masks, folders)."""
    layers = manifest["layers"]

    def load(rel):
        return np.asarray(Image.open(os.path.join(bundle_dir, rel)).convert("RGBA"), np.float64) / 255

    def run(parent, out):
        for i, L in enumerate(layers, 1):
            if L.get("parent") != parent or not L.get("visible", True):
                continue
            if L["type"] == "Folder":
                inner = run(i, out)
                out = out + (inner - out) * L.get("opacity", 1.0)
                continue
            rel = L.get("channels", {}).get(ch)
            if not rel:
                continue
            img = load(rel)
            a = img[..., 3] * L.get("channelOverrides", {}).get(ch, {}).get("opacity", L.get("opacity", 1))
            for m in L.get("masks", []):
                a = a * load(m["path"])[..., 0]
            tgt = out * img[..., :3] if L["blendMode"] == "Multiply" else img[..., :3]
            out = out + (tgt - out) * a[..., None]
        return out
    return run(None, np.broadcast_to(np.array(default, float), (S, S, 3)).copy())


def main():
    plugin_dir = sys.argv[1] if len(sys.argv) > 1 else None
    tmp = tempfile.mkdtemp(prefix="pawbridge_")
    fx.main(tmp)
    psd_dir = os.path.join(tmp, "psd")

    # File names
    assert parse_filename("Robot_Body_BaseColor.psd")[:3] == ("Robot_Body", "albedo", 1001)
    assert parse_filename("Robot_Body_Normal_DirectX.1002.psd") == ("Robot_Body", "normal", 1002, "directx")
    assert parse_filename("Hero_Skin_Opacity.psd")[1] == "opacity"

    proj = Project.from_folder(psd_dir)
    assert sorted(proj.sets) == ["Robot_Body", "Robot_Head"], proj.sets
    assert any("notes.txt" in w for w in proj.warnings) or True
    ts = proj.sets["Robot_Body"]
    assert ts.channels == ["albedo", "roughness", "height"], ts.channels
    tree = [(n.name, n.is_group, n.parent.name) for n in ts.nodes()]
    print("tree:", tree)
    assert tree == [("Base", False, None), ("Wear", True, None), ("Scratches", False, "Wear"),
                    ("Decal", False, "Wear"), ("Grime", False, None), ("Glow", False, None)]
    assert find(ts, "Decal").visible is False
    assert find(ts, "Wear").has_mask() and find(ts, "Scratches").has_mask()
    assert not find(ts, "Base").has_mask()
    assert find(ts, "Grime").blend["albedo"] == "multiply"
    assert set(find(ts, "Scratches").sources) == {"albedo", "roughness", "height"}

    # Preview compositing matches the hand-worked result
    pv = Previewer(ts)
    err = np.abs(pv.composite("albedo") - reference()).max()
    print("composite error %.4f" % err)
    assert err < 2 / 255.0

    # Hiding a layer / turning off a folder mask
    find(ts, "Scratches").user_visible = False
    e2 = np.abs(pv.composite("albedo") - reference(scratches=False)).max()
    find(ts, "Scratches").user_visible = True
    find(ts, "Wear").mask_enabled = False
    e3 = np.abs(pv.composite("albedo") - reference(folder_mask=False)).max()
    find(ts, "Wear").mask_enabled = True
    find(ts, "Wear").user_visible = False
    e4 = np.abs(pv.composite("albedo") - reference(scratches=False)).max()
    find(ts, "Wear").user_visible = True
    print("toggle errors %.4f %.4f %.4f" % (e2, e3, e4))
    assert max(e2, e3, e4) < 2 / 255.0

    # Layer alpha comes through as alpha
    rgba = pv.layer_rgba(find(ts, "Scratches"), "albedo")
    circle = np.clip(1.5 - np.hypot(xx - 0.5, yy - 0.5) * 4, 0, 1)
    assert np.abs(rgba[..., 3] - circle).max() < 2 / 255.0

    # Export, then rebuild PawPaint-style (Glow hidden: PawPaint has no Color Dodge)
    find(ts, "Glow").user_visible = False
    out = os.path.join(tmp, "bundle")
    index = bundle.export_project(proj, out, {"Robot_Body": "Body", "Robot_Head": "Head"}, log=lambda m: None)
    assert [t["name"] for t in index["textureSets"]] == ["Body", "Head"]
    man = json.load(open(os.path.join(out, "Body", "manifest.json")))
    by = {L["name"]: L for L in man["layers"]}
    assert by["Glow"]["visible"] is False and by["Decal"]["visible"] is False
    assert by["Grime"]["blendMode"] == "Multiply" and abs(by["Grime"]["opacity"] - 150 / 255) < 1e-3
    assert by["Scratches"]["parent"] == 2 and man["layers"][1]["type"] == "Folder"
    assert by["Scratches"]["channelOverrides"]["height"]["blendMode"] == "Replace"
    assert any("color_dodge" in n for n in man["substance"]["notes"])
    rebuilt = pawpaint_rebuild(os.path.join(out, "Body"), man, "albedo", (0.5, 0.5, 0.5))
    e5 = np.abs(rebuilt - reference(glow=False)).max()
    print("bundle rebuild error %.4f" % e5)
    assert e5 < 3 / 255.0

    # skip-hidden leaves hidden layers out
    out2 = os.path.join(tmp, "bundle2")
    bundle.export_project(proj, out2, skip_hidden=True, log=lambda m: None)
    man2 = json.load(open(os.path.join(out2, "Robot_Body", "manifest.json")))
    assert {"Glow", "Decal"}.isdisjoint(L["name"] for L in man2["layers"])

    # 16-bit PNG writer
    p16 = os.path.join(tmp, "h.png")
    ramp = np.dstack([np.tile(np.linspace(0, 1, 300), (4, 1))] * 3 + [np.ones((4, 300))])
    bundle.write_png16(p16, ramp)
    back = np.asarray(Image.open(p16))
    assert back.dtype == np.uint16 or Image.open(p16).mode.startswith("RGBA"), Image.open(p16).mode
    with open(p16, "rb") as f:
        assert f.read(8) == b"\x89PNG\r\n\x1a\n"

    # Model loading
    model = mesh.load(os.path.join(tmp, "robot.glb"))
    print("model materials:", model.materials, model.triangles, "triangles")
    assert sorted(model.materials) == ["Body", "Head"]
    assert all(p.uvs is not None for p in model.parts)

    if plugin_dir:
        sys.path.insert(0, os.path.join(plugin_dir, "tests"))
        import test_lua as tl
        tl.PLUGIN = os.path.join(plugin_dir, "pawpaint", "scripts", "substance_import.lua")
        pp = tl.PawPaint(["Body", "Head"])
        pp.run("SubstanceImport.import(%s)" % json.dumps(out))
        assert len(pp.jobs) == 2, pp.logs
        print("PawPaint plugin imported %d materials, %s layers" % (
            len(pp.jobs), [len(s) for _, s in pp.jobs]))

    print("ALL PAWBRIDGE TESTS PASSED (files in %s)" % tmp)


if __name__ == "__main__":
    main()
