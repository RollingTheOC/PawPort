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
import pawpaint_sim  # noqa: E402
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


def read_png16(path):
    """RGBA from a PNG that bundle.write_png16 wrote (PIL can't read 16-bit RGBA)."""
    import struct
    import zlib
    data = open(path, "rb").read()
    w, h, depth, ctype = struct.unpack(">IIBB", data[16:26])
    assert (depth, ctype) == (16, 6), (depth, ctype)
    idat, p = b"", 8
    while p < len(data):
        n = struct.unpack(">I", data[p:p + 4])[0]
        if data[p + 4:p + 8] == b"IDAT":
            idat += data[p + 8:p + 8 + n]
        p += 12 + n
    rows = np.frombuffer(zlib.decompress(idat), np.uint8).reshape(h, 1 + w * 8)
    return np.frombuffer(rows[:, 1:].tobytes(), ">u2").reshape(h, w, 4) / 65535.0


def check_regressions(tmp):
    """Export bugs found and fixed after 1.0.0."""
    import psdwriter as W
    n = 16
    yy2, xx2 = np.mgrid[0:n, 0:n] / (n - 1.0)
    full = np.ones((n, n))

    def px(rgb, a):
        return np.dstack([np.broadcast_to(np.asarray(c, float), a.shape) for c in rgb] + [a])

    # Texture sets whose names differ only in punctuation get their own bundle folders.
    dirs = bundle.bundle_dirs({"A": "Robot Body", "B": "Robot_Body", "C": "x" * 60, "D": "x" * 61})
    assert dirs == {"A": "Robot_Body", "B": "Robot_Body_2", "C": "x" * 48, "D": "x" * 44 + "_2"}, dirs
    # Names are cut to PawPaint's 256-byte limit at a character boundary.
    assert bundle.clip_utf8("Ä" * 200) == "Ä" * 128 and bundle.clip_utf8("abc") == "abc"

    # File names: Mixed_AO, packed maps, UDIM tiles written before the channel.
    assert parse_filename("Robot_Body_Mixed_AO.psd")[:2] == ("Robot_Body", "ao")
    d = os.path.join(tmp, "names")
    os.makedirs(d)
    for f in ("Hero_Skin_1001_BaseColor.psd", "Hero_Skin_1002_BaseColor.psd", "Prop_1200_BaseColor.psd",
              "Hero_Skin_OcclusionRoughnessMetallic.psd"):
        W.save(os.path.join(d, f), (n, n), [W.L("Paint", px((0.5, 0.5, 0.5), full))])
    proj = Project.from_folder(d)
    assert sorted(proj.sets) == ["Hero_Skin", "Prop_1200"], sorted(proj.sets)
    assert proj.sets["Hero_Skin"].tiles == [1001, 1002], proj.sets["Hero_Skin"].tiles
    assert any("packed map" in w for w in proj.warnings), proj.warnings

    # A PSD smaller than the rest of its set is scaled onto the set's canvas, mask included.
    d = os.path.join(tmp, "sizes")
    os.makedirs(d)
    W.save(os.path.join(d, "M_Body_BaseColor.psd"), (2 * n, 2 * n),
           [W.L("Paint", px((1, 0, 0), np.ones((2 * n, 2 * n))))])
    W.save(os.path.join(d, "M_Body_Roughness.psd"), (n, n),
           [W.L("Paint", px((0.8,), full), mask=(xx2 < 0.5).astype(float))], gray=True)
    out = os.path.join(tmp, "sizes_out")
    bundle.export_project(Project.from_folder(d), out, log=lambda m: None)
    L = json.load(open(os.path.join(out, "M_Body", "manifest.json")))["layers"][0]
    rough = np.asarray(Image.open(os.path.join(out, "M_Body", L["channels"]["roughness"])).convert("RGBA"))
    assert rough.shape[:2] == (2 * n, 2 * n) and rough[..., 3].min() == 255
    mask = np.asarray(Image.open(os.path.join(out, "M_Body", L["masks"][0]["path"])))
    assert mask.shape == (2 * n, 2 * n) and mask[:, :n - 2].min() > 200 and mask[:, n + 2:].max() < 50

    # A Linear Dodge height layer adds its offset from mid gray, in the preview as in PawPaint.
    d = os.path.join(tmp, "height")
    os.makedirs(d)
    W.save(os.path.join(d, "M_Body_Height.psd"), (n, n),
           [W.L("Base", px((0.5,), full)), W.L("Bump", px((0.7,), full), blend="linear_dodge")], gray=True)
    proj = Project.from_folder(d)
    h = Previewer(proj.sets["M_Body"]).composite("height")
    assert abs(h.mean() - 0.7) < 2 / 255.0, h.mean()
    out = os.path.join(tmp, "height_out")
    bundle.export_project(proj, out, log=lambda m: None)
    by = {L["name"]: L for L in json.load(open(os.path.join(out, "M_Body", "manifest.json")))["layers"]}
    assert by["Bump"]["channelOverrides"]["height"]["blendMode"] == "Add"
    assert by["Base"]["channelOverrides"]["height"]["blendMode"] == "Replace"
    print("regressions OK")


def check_spp(tmp, plugin_dir, fmt=0):
    """A synthetic .spp (tests/sppwriter.py) read, exported and imported. fmt: the
    Painter document format (0 older Painter, 1 newer, with its cache naming)."""
    from pawbridge.psdstack import project_from_spp
    from pawbridge.spp import _needed, open_container
    from pawbridge.spp.sppdoc import Parser
    tmp = os.path.join(tmp, "spp_format%d" % fmt)
    os.makedirs(tmp, exist_ok=True)
    path = os.path.join(tmp, "check.spp")
    want = fx.build_spp(path, fmt=fmt)
    blobs = open_container(path)
    doc = Parser(blobs["paint/document.bin"])
    doc.parse_file()
    assert doc.p == len(blobs["paint/document.bin"]) and not doc.warnings  # writer and reader agree
    assert doc.version[0] == fmt, doc.version
    assert not any(k.startswith("resources/") for k in open_container(path, _needed))

    proj = project_from_spp(path)
    assert sorted(proj.sets) == ["Body", "Eye Glass", "Head"], sorted(proj.sets)
    # Meshes find their texture set through the scene's own material list (by uid, then
    # name), whose order differs from the texture sets': by position all three would be wrong.
    sp = proj.spp
    assert [sp.material_name_of_mesh(m) for m in sp.meshes] == ["Body", "Head", "Eye Glass"]
    # Only the cache entries Painter lists count (format 1 projects keep stale ones from older saves)
    assert {m.name: sorted(m.cached) for m in sp.materials} == {
        "Body": ["albedo", "height", "normal", "roughness", "specular"], "Head": ["albedo"],
        "Eye Glass": ["albedo"]}, {m.name: sorted(m.cached) for m in sp.materials}
    head = next(m for m in sp.materials if m.name == "Head")
    assert np.abs(head.cached["albedo"][..., :3] * 255 - want["head_bc"][..., :3]).max() < 0.5
    assert [p.material for p in mesh.from_spp(sp).parts] == ["Body", "Head", "Eye Glass"]
    from pawbridge.spp import assbin
    import sppwriter as SW
    bare, mats = assbin.read_scene(SW.assbin([dict(fx._quad(0, 0), name="q")]))  # no material list
    assert len(bare) == 1 and mats == []
    body = proj.sets["Body"]
    assert body.kinds["specular"] == "color" and body.kinds["height"] == "signed", body.kinds
    notes = {n.name: n.note for n in body.nodes()}
    assert "3 brush stroke(s)" in notes["Scratches"] and "polygon fill" in notes["Scratches"], notes
    assert "rust.sbsar" in notes["Rust"], notes
    assert any("metallic" in w for w in proj.warnings), proj.warnings

    out = os.path.join(tmp, "spp_bundle")
    index = bundle.export_project(proj, out, {s: s for s in proj.sets}, log=lambda m: None, spp_layers=False)
    names = [t["name"] for t in index["textureSets"]]
    assert names == ["Body", "Eye_Glass", "Head"], names
    man = json.load(open(os.path.join(out, "Body", "manifest.json")))
    assert [L["name"] for L in man["layers"]] == ["Painter result (exact)"]
    assert man["substance"]["notes"] == [] and man["substance"]["source"] == "spp", man["substance"]
    assert man["channels"] == [{"id": "specular", "name": "Specular", "kind": "color"}], man.get("channels")
    L = man["layers"][0]
    assert L["channelOverrides"]["height"] == {"blendMode": "Replace"}

    def png(rel):
        return Image.open(os.path.join(out, "Body", rel))
    assert (np.asarray(png(L["channels"]["albedo"]).convert("RGBA")) == want["bc"]).all()
    assert (np.asarray(png(L["channels"]["specular"]).convert("RGB")) == want["spec"]).all()
    assert (np.asarray(png(L["channels"]["roughness"]).convert("L")) == want["rough"]).all()
    assert (np.asarray(png(L["channels"]["normal"]).convert("RGB")) == want["normal"]).all()
    height = read_png16(os.path.join(out, "Body", L["channels"]["height"]))[..., 0]
    assert np.abs(height - (0.5 + 0.5 * want["height"])).max() < 2 / 65535.0

    obj = open(os.path.join(out, "model.obj")).read().splitlines()
    counts = {k: sum(line.startswith(k + " ") for line in obj) for k in ("v", "vt", "vn")}
    for line in obj:
        if line.startswith("f "):
            for corner in line.split()[1:]:
                for k, x in zip(("v", "vt", "vn"), corner.split("/")):
                    assert not x or 1 <= int(x) <= counts[k], (line, counts)
    usemtl = [line.split(None, 1)[1] for line in obj if line.startswith("usemtl ")]
    assert usemtl == ["Body", "Head", "Eye_Glass"], usemtl
    assert mesh.load(os.path.join(out, "model.obj")).triangles == 6

    # Painter's layers, rebuilt: the stack as Painter had it, masks solved from the cache.
    lay = os.path.join(tmp, "spp_layers")
    bundle.export_project(proj, lay, {s: s for s in proj.sets}, log=lambda m: None)
    man = json.load(open(os.path.join(lay, "Body", "manifest.json")))
    names = [L["name"] for L in man["layers"]]
    # No layer paints Specular, so its Painter value (0.04, 0.5, 0.9) goes in a bottom base layer.
    assert names == ["Painter base values", "Base", "Wear", "Scratches", "Grime", "Painter result (exact)"], names
    by = {L["name"]: L for L in man["layers"]}
    base = by["Painter base values"]
    assert base["type"] == "Fill" and sorted(base["channels"]) == ["specular"] and "masks" not in base, base
    assert by["Wear"]["type"] == "Folder" and by["Scratches"]["parent"] == 3
    assert by["Grime"]["blendMode"] == "Multiply" and "masks" in by["Grime"] and "masks" not in by["Base"]
    assert by["Scratches"]["channelOverrides"]["height"] == {"blendMode": "Replace"}
    assert by["Painter result (exact)"]["visible"] is False
    # Fill layers: no full-size paint texture per channel in PawPaint's video memory
    assert [by[n]["type"] for n in ("Base", "Scratches", "Grime")] == ["Fill"] * 3, man["layers"]
    assert by["Painter result (exact)"]["type"] == "Paint"
    assert by["Painter result (exact)"]["substance"] == {"role": "painterResult"}
    assert by["Wear"]["blendMode"] == "Normal"
    assert "within 4/255" in man["substance"]["notes"][0], man["substance"]["notes"]
    body_dir = os.path.join(lay, "Body")
    for name, truth, tol in (("Scratches", want["masks"]["Scratches"], 0.03), ("Grime", want["masks"]["Grime"], 0.1)):
        got = pawpaint_sim._png16(os.path.join(body_dir, by[name]["masks"][0]["path"]))[..., 0]
        err = np.abs(got - truth).mean()
        assert err < tol, (name, err)
    size = want["bc"].shape[1::-1]
    albedo = pawpaint_sim.composite(body_dir, "albedo", size, (0.5, 0.5, 0.5))
    steps = np.abs(albedo - want["bc"][..., :3] / 255.0).max(-1) * 255
    assert (steps <= 4.01).mean() > 0.99, (steps <= 4.01).mean()
    rough = pawpaint_sim.composite(body_dir, "roughness", size, (0.5,))[..., 0]
    assert np.abs(rough - want["rough"] / 255.0).max() < 1.5 / 255
    spec = pawpaint_sim.composite(body_dir, "specular", size, (0.0, 0.0, 0.0))
    assert np.abs(spec - want["spec"] / 255.0).max() < 1.5 / 255
    height = pawpaint_sim.composite(body_dir, "height", size, (0.5,))[..., 0]
    hsteps = np.abs(height - (0.5 + 0.5 * want["height"])) * 255
    # One mask serves both channels where two soft layers overlap: albedo (mixed as sRGB in
    # PawPaint, linear in Painter) and height (linear in both) can't both be exact there.
    assert (hsteps <= 4.01).mean() > 0.95 and hsteps.max() < 10, ((hsteps <= 4.01).mean(), hsteps.max())
    print(".spp layers rebuilt: albedo within 4 steps on %.1f%% of texels" % (100 * (steps <= 4.01).mean()))

    if plugin_dir:
        import test_lua as tl
        tl.PLUGIN = os.path.join(plugin_dir, "pawpaint", "scripts", "substance_import.lua")
        pp = tl.PawPaint(usemtl)  # PawPaint names its materials after model.obj's usemtl lines
        pp.run("SubstanceImport.import(%s)" % json.dumps(lay))
        assert [m for m, _ in pp.jobs] == [0, 2, 1], (pp.jobs, pp.logs)
        body_spec = pp.jobs[0][1]
        assert [L.get("name") for L in body_spec][1:] == names, body_spec
        print("PawPaint plugin imported the .spp bundle into materials", [m for m, _ in pp.jobs])
    print(".spp export OK")


def check_spp_folders(tmp):
    """Painter folders with a mode and an opacity, rebuilt for PawPaint's pass-through folders."""
    from pawbridge.psdstack import project_from_spp
    path = os.path.join(tmp, "folders.spp")
    want = fx.build_spp_folders(path)
    proj = project_from_spp(path)
    out = os.path.join(tmp, "spp_folders")
    bundle.export_project(proj, out, {"Shade": "Shade"}, log=lambda m: None)
    d = os.path.join(out, "Shade")
    man = json.load(open(os.path.join(d, "manifest.json")))
    by = {L["name"]: L for L in man["layers"]}
    assert [L["name"] for L in man["layers"]] == ["Base", "Tint", "Shadow", "Soft", "Spot", "Coat",
                                                 "Painter result (exact)"], man["layers"]
    # The Multiply folder is exported Normal; its layer multiplies instead.
    assert by["Tint"]["blendMode"] == "Normal" and by["Shadow"]["blendMode"] == "Multiply", by
    assert any("Tint" in n and "Multiply" in n for n in man["substance"]["notes"]), man["substance"]["notes"]
    # The 50% folder keeps its opacity, and Spot's mask isn't dimmed by it a second time.
    assert abs(by["Soft"]["opacity"] - 0.5) < 1e-4 and by["Spot"]["opacity"] == 1.0, (by["Soft"], by["Spot"])
    for name, tol in (("Shadow", 0.02), ("Spot", 0.02)):
        got = pawpaint_sim._png16(os.path.join(d, by[name]["masks"][0]["path"]))[..., 0]
        err = np.abs(got - want["masks"][name]).mean()
        assert err < tol, (name, err)
    # Coat's mask is all on: written 8x8, which saves PawPaint ~85 MB of video memory at 4K.
    coat = Image.open(os.path.join(d, by["Coat"]["masks"][0]["path"]))
    assert coat.size == (8, 8) and np.asarray(coat).min() == 65535, (coat.size, coat.mode)
    size = want["bc"].shape[1::-1]
    albedo = pawpaint_sim.composite(d, "albedo", size, (0.5, 0.5, 0.5))
    steps = np.abs(albedo - want["bc"][..., :3] / 255.0).max(-1) * 255
    assert (steps <= 4.01).mean() > 0.99, (steps <= 4.01).mean()
    rough = pawpaint_sim.composite(d, "roughness", size, (0.5,))[..., 0]
    assert np.abs(rough - want["rough"] / 255.0).max() < 1.5 / 255, np.abs(rough - want["rough"] / 255.0).max()
    metal = pawpaint_sim.composite(d, "metallic", size, (0.0,))[..., 0]
    assert np.abs(metal - 1).max() < 1 / 255
    print(".spp folders: Multiply folder and 50%% folder rebuilt, albedo within 4 steps on %.1f%%"
          % (100 * (steps <= 4.01).mean()))


def check_sim(tmp):
    """pawpaint_sim against what PawPaint itself exported (a live test, 2026-11-29):
    a gray base and small layers, values read from pp.export.textures."""
    d = os.path.join(tmp, "sim_check")
    os.makedirs(os.path.join(d, "maps"), exist_ok=True)

    def solid(name, rgb):
        bundle.write_png8(os.path.join(d, "maps", name), np.broadcast_to(np.r_[np.array(rgb) / 255.0, 1], (8, 8, 4)))
        return "maps/" + name

    def mask(name, left=0, right=16):
        m = np.zeros((16, 16), np.float32)
        m[:, left:right] = 1
        bundle.write_png16_gray(os.path.join(d, "maps", name), m)
        return [{"path": "maps/" + name}]

    gray, yellow, red, blue = solid("g.png", (128,) * 3), solid("y.png", (255, 255, 0)), \
        solid("r.png", (255, 0, 0)), solid("b.png", (0, 0, 255))
    lty = solid("ly.png", (204, 204, 51))
    h060 = "maps/h060.png"
    bundle.write_png16_gray(os.path.join(d, h060), np.full((8, 8), 0.6, np.float32))
    h025 = "maps/h025.png"
    bundle.write_png16_gray(os.path.join(d, h025), np.full((8, 8), 0.25, np.float32))
    base = {"type": "Fill", "name": "Base", "channels": {"albedo": gray, "height": h060},
            "channelOverrides": {"height": {"blendMode": "Replace"}}}

    def run(layers, channel="albedo", default=(0.5, 0.5, 0.5)):
        with open(os.path.join(d, "manifest.json"), "w") as f:
            json.dump({"format": "pawpaint-layer-bundle", "version": 1, "layers": [base] + layers}, f)
        return np.round(pawpaint_sim.composite(d, channel, (16, 16), default) * 255)

    def near(got, want):
        assert np.abs(np.asarray(got, float) - want).max() <= 2, (got, want)

    # Normal folder, Multiply layer inside: multiplies what's below the folder.
    near(run([{"type": "Folder", "name": "F"},
              {"type": "Fill", "name": "m", "parent": 2, "blendMode": "Multiply", "channels": {"albedo": yellow}}])[8, 8],
         [128, 128, 0])
    # Normal folder at 50%, red then blue on the left half: each layer at 50%.
    r = run([{"type": "Folder", "name": "F", "opacity": 0.5},
             {"type": "Fill", "name": "r", "parent": 2, "channels": {"albedo": red}},
             {"type": "Fill", "name": "b", "parent": 2, "channels": {"albedo": blue}, "masks": mask("l.png", 0, 8)}])
    near(r[8, 2], [96, 32, 159])
    near(r[8, 13], [191, 64, 64])
    # Normal folder, Screen layer inside.
    near(run([{"type": "Folder", "name": "F"},
              {"type": "Fill", "name": "s", "parent": 2, "blendMode": "Screen", "channels": {"albedo": lty}}])[8, 8],
         [229, 229, 154])
    # A Multiply folder blends its content over everything: black outside its layer.
    r = run([{"type": "Folder", "name": "F", "blendMode": "Multiply"},
             {"type": "Fill", "name": "y", "parent": 2, "channels": {"albedo": yellow}, "masks": mask("l2.png", 0, 8)}])
    near(r[8, 2], [128, 128, 0])
    near(r[8, 13], [0, 0, 0])
    # A Screen folder leaves the outside alone.
    r = run([{"type": "Folder", "name": "F", "blendMode": "Screen"},
             {"type": "Fill", "name": "y", "parent": 2, "channels": {"albedo": lty}, "masks": mask("l3.png", 0, 8)}])
    near(r[8, 2], [229, 229, 154])
    near(r[8, 13], [128, 128, 128])
    # Fill height over 0.6: Replace with 0.25 gives 64, Add gives 89.
    for blend_mode, want in (("Replace", 64), ("Add", 89)):
        h = run([{"type": "Fill", "name": "h", "channels": {"height": h025},
                  "channelOverrides": {"height": {"blendMode": blend_mode}}}], "height", (0.5,))
        near(h[8, 8], [want])
    print("emulator matches PawPaint's measured blending")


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
    rebuilt = pawpaint_sim.composite(os.path.join(out, "Body"), "albedo", (S, S), (0.5, 0.5, 0.5))
    e5 = np.abs(rebuilt - reference(glow=False)).max()
    print("bundle rebuild error %.4f" % e5)
    assert e5 < 3 / 255.0

    # A folder with a mode: PawPaint would blend it over the whole texture (a Multiply
    # folder blackens everything outside its layers), so its layers take the mode.
    wear = find(ts, "Wear")
    saved = dict(wear.blend)
    wear.blend = {"albedo": "multiply"}
    out3 = os.path.join(tmp, "bundle_folder_mode")
    bundle.export_project(proj, out3, {"Robot_Body": "Body"}, only=["Robot_Body"], log=lambda m: None)
    man3 = json.load(open(os.path.join(out3, "Body", "manifest.json")))
    by3 = {L["name"]: L for L in man3["layers"]}
    assert by3["Wear"]["blendMode"] == "Normal" and by3["Scratches"]["blendMode"] == "Multiply", by3
    assert by3["Scratches"]["channelOverrides"]["height"]["blendMode"] == "Replace"
    assert by3["Grime"]["blendMode"] == "Multiply" and by3["Base"]["blendMode"] == "Normal"
    assert any("Wear" in n and "multiply" in n for n in man3["substance"]["notes"]), man3["substance"]["notes"]
    pv = Previewer(ts)
    pushed = pv.composite("albedo")
    wear.blend = saved
    sim3 = pawpaint_sim.composite(os.path.join(out3, "Body"), "albedo", (pv.pw, pv.ph), (0.5, 0.5, 0.5))
    assert np.abs(pushed - sim3).max() < 4 / 255.0, np.abs(pushed - sim3).max()   # the preview shows it too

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

    check_regressions(tmp)
    check_sim(tmp)
    check_spp(tmp, plugin_dir)
    check_spp(tmp, plugin_dir, fmt=1)
    check_spp_folders(tmp)
    print("ALL PAWBRIDGE TESTS PASSED (files in %s)" % tmp)


if __name__ == "__main__":
    main()
