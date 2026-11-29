"""Runs substance_import.lua in real Lua 5.4 (via lupa) against a mock `pp`
API, and checks every spec it builds against PawPaint's documented refusal
rules for pp.import.layers.

    pip install lupa
    python3 tests/test_lua.py <bridge_output_dir>
"""

import json
import os
import sys
import tempfile

from lupa import lua54

HERE = os.path.dirname(os.path.abspath(__file__))
PLUGIN = os.path.join(HERE, "..", "pawpaint", "scripts", "substance_import.lua")

LAYER_BLENDS = {"Normal", "Multiply", "Add", "Screen", "Overlay", "Soft Light", "Hard Light",
                "SoftLight", "HardLight"}
MASK_BLENDS = {"Multiply", "Add", "Subtract", "Min", "Max", "Screen", "Replace"}
KINDS = {"albedo": "color", "roughness": "scalar", "metallic": "scalar", "normal": "vector",
         "height": "signed", "emission": "color"}
LAYER_KEYS = {"type", "name", "visible", "opacity", "blendMode", "channelOverrides", "parent",
              "channels", "tiles", "normalConvention", "masks"}


def lua_to_py(v):
    if lua54.lua_type(v) == "table":
        keys = list(v.keys())
        if keys and all(isinstance(k, int) for k in keys) and sorted(keys) == list(range(1, len(keys) + 1)):
            return [lua_to_py(v[k]) for k in sorted(keys)]
        return {k: lua_to_py(v[k]) for k in keys}
    return v


def validate(spec, kinds, tiles_used):
    """PawPaint's documented reasons to refuse a whole spec."""
    assert isinstance(spec, list) and 0 < len(spec) <= 2000, "empty or too long"
    depth = {}
    for i, L in enumerate(spec, start=1):
        extra = set(L) - LAYER_KEYS
        assert not extra, "layer %d unknown keys %s" % (i, extra)
        assert L["type"] in ("Fill", "Paint", "Folder"), L
        if "blendMode" in L:
            assert L["blendMode"] in LAYER_BLENDS and L["blendMode"] != "Replace", L
        if "opacity" in L:
            assert 0 <= L["opacity"] <= 1
        if "name" in L:
            assert len(L["name"].encode()) <= 256
        p = L.get("parent")
        if p is not None:
            assert p < i and spec[p - 1]["type"] == "Folder", "bad parent in layer %d" % i
        depth[i] = depth.get(p, 0) + 1 if p else 1
        assert depth[i] <= 11, "folders nested too deep"  # folder depth 10 + leaf
        if L["type"] == "Folder":
            assert depth[i] <= 10
            assert "channels" not in L, "layer %d is a Folder, which holds no channels" % i
        for ch, path in L.get("channels", {}).items():
            assert ch in kinds, "unknown channel " + ch
            assert os.path.isfile(path), "missing file " + path
        for t, maps in L.get("tiles", {}).items():
            assert L["type"] == "Paint" and int(t) in tiles_used and 1002 <= int(t) <= 2000
            for ch, path in maps.items():
                assert ch in kinds and os.path.isfile(path)
        for ch, o in L.get("channelOverrides", {}).items():
            assert ch in kinds
            if "blendMode" in o:
                k = kinds[ch]
                ok = {"signed": {"Add", "Replace"}, "vector": {"Normal"}}.get(k, LAYER_BLENDS)
                assert o["blendMode"] in ok, (ch, o)
            if "opacity" in o:
                assert 0 <= o["opacity"] <= 1
        masks = L.get("masks", [])
        assert len(masks) <= 16
        for mk in masks:
            assert os.path.isfile(mk["path"])
            if "blendMode" in mk:
                assert mk["blendMode"] in MASK_BLENDS
        if "normalConvention" in L:
            assert L["normalConvention"] in ("opengl", "directx")


class PawPaint:
    def __init__(self, materials, tiles=None):
        self.lua = lua54.LuaRuntime(unpack_returned_tuples=True)
        self.materials = materials
        self.tiles = tiles or {}
        self.logs, self.jobs, self.channels = [], [], dict(KINDS)
        self.panels = {}
        g = self.lua.globals()
        g.py = self
        self.lua.execute(MOCK)
        self.lua.execute('dofile(%s)' % json.dumps(PLUGIN.replace("\\", "/")))

    # called from the Lua mock
    def log(self, s): self.logs.append(str(s))

    def read_json(self, path):
        try:
            with open(path, encoding="utf-8") as f:
                data = json.load(f)
        except Exception as e:
            return None, str(e)
        return self._to_lua(data), None

    def _to_lua(self, v):
        if v is None:
            return self.lua.globals().pp.json.null
        if isinstance(v, list):
            return self.lua.table(*[self._to_lua(x) for x in v])
        if isinstance(v, dict):
            t = self.lua.table()
            for k, x in v.items():
                t[k] = self._to_lua(x)
            return t
        return v

    def import_layers(self, material, spec, on_done):
        spec = lua_to_py(spec)
        validate(spec, self.channels, self.tiles.get(material, [1001]))
        self.jobs.append((material, spec))
        n = len(spec)
        r = self.lua.table_from({"ok": True, "jobId": len(self.jobs), "state": "done",
                                 "layersAdded": n, "leftOut": self.lua.table()})
        if on_done:
            on_done(r)
        return len(self.jobs)

    vram_free = None   # bytes PawPaint says are free; None: plenty
    LAYER_BYTES = 100 << 20

    def estimate(self, material, spec):
        n = len(lua_to_py(spec))
        free = self.vram_free if self.vram_free is not None else 1 << 40
        need = n * self.LAYER_BYTES
        return self.lua.table_from({"bytesNeeded": need, "bytesFree": free, "fits": need <= free})

    def add_channel(self, cid, name, kind):
        if cid in self.channels:
            return False
        self.channels[cid] = kind
        return True

    def run(self, code):
        return self.lua.execute(code)


MOCK = r"""
local py = py
pp = { json = {}, layers = {}, mesh = {}, channels = {}, import = {}, ui = {} }
pp.json.null = setmetatable({}, { __tostring = function() return "null" end })
function pp.log(s) assert(type(s) == "string", "pp.log needs text"); py:log(s) end
function pp.setTimeLimit(s) return true end
function pp.json.readFile(path) return py:read_json(path) end
function pp.layers.materialCount() return py:mat_count() end
function pp.layers.activeMaterial() return 0 end
function pp.mesh.isLoaded() return true end
function pp.mesh.materialCount() return py:mat_count() end
function pp.mesh.materialName(i) return py:mat_name(i) end
function pp.mesh.isMultiTile() return py:multi() end
function pp.mesh.udimTiles(i) return py:tiles_for(i) end
function pp.channels.list()
  return py:channel_list()
end
function pp.channels.add(id, name, kind) return py:add_channel(id, name, kind) end
function pp.import.layers(m, spec, onDone) return py:import_layers(m, spec, onDone) end
function pp.import.cancel(id) return false end
function pp.import.estimate(m, spec) return py:estimate(m, spec) end
function pp.ui.addCommand(name, fn) py:set_panel("cmd:" .. name, fn); return true end
function pp.ui.panel(name, widgets) py:set_panel(name, widgets); return true end
"""


def _mat_count(self): return len(self.materials)
def _mat_name(self, i): return self.materials[i] if 0 <= i < len(self.materials) else None
def _channel_list(self):
    return self.lua.table(*[self.lua.table_from({"id": k, "kind": v}) for k, v in sorted(self.channels.items())])
def _set_panel(self, name, v): self.panels[name] = v
PawPaint.mat_count, PawPaint.mat_name = _mat_count, _mat_name
PawPaint.channel_list, PawPaint.set_panel = _channel_list, _set_panel


def _multi(self):
    return any(len(t) > 1 for t in self.tiles.values())


def _tiles_for(self, i):
    return self.lua.table(*self.tiles.get(i, [1001]))


PawPaint.multi = _multi
PawPaint.tiles_for = _tiles_for


def touch(folder, *names):
    os.makedirs(folder, exist_ok=True)
    for n in names:
        with open(os.path.join(folder, n), "wb") as f:
            f.write(b"\x89PNG\r\n\x1a\n" + os.urandom(64))


def lua_path(p):
    return p.replace("\\", "/")


def test_bridge(bridge_dir):
    pp = PawPaint(["body", "Head"])  # case differs on purpose
    pp.run('SubstanceImport.import(%s)' % json.dumps(lua_path(bridge_dir)))
    assert len(pp.jobs) == 1, pp.logs
    mat, spec = pp.jobs[0]
    assert mat == 0
    assert spec[0]["type"] == "Folder" and spec[0]["name"].startswith("Substance - ")
    names = [(L["type"], L.get("name"), L.get("parent")) for L in spec[1:]]
    assert names == [("Paint", "Base", 1), ("Folder", "Wear", 1), ("Paint", "Hidden decal", 3),
                     ("Paint", "Scratches", 3), ("Paint", "Grime", 1)], names
    grime = spec[5]
    assert grime["blendMode"] == "Multiply" and grime["channelOverrides"]["roughness"]["opacity"] == 0.5
    assert spec[3]["visible"] is False
    print("bridge import OK:", len(spec), "layers")


def test_plain_textures(tmp):
    folder = os.path.join(tmp, "textures")
    touch(folder, "Robot_Body_BaseColor.png", "Robot_Body_Roughness.png", "Robot_Body_Metallic.png",
          "Robot_Body_Normal_DirectX.png", "Robot_Body_Height.png", "Robot_Body_Emissive.png",
          "Robot_Head_BaseColor.tga", "Robot_Head_OcclusionRoughnessMetallic.png")
    pp = PawPaint(["Body", "Head", "Eyes"])
    pp.run('SubstanceImport.import(%s, { prefix = "Robot" })' % json.dumps(lua_path(folder) + "/"))
    assert len(pp.jobs) == 2, pp.logs
    body = pp.jobs[0][1][0]
    assert set(body["channels"]) == {"albedo", "roughness", "metallic", "normal", "height", "emission"}
    assert body["normalConvention"] == "directx"
    head = pp.jobs[1][1][0]
    assert head["channels"]["albedo"].endswith("Robot_Head_BaseColor.tga")
    assert any("OcclusionRoughnessMetallic" in l for l in pp.logs), pp.logs
    print("plain texture import OK")


def test_udim(tmp):
    folder = os.path.join(tmp, "udim")
    touch(folder, "Hero_Skin_BaseColor.1001.png", "Hero_Skin_BaseColor.1002.png",
          "Hero_Skin_Roughness.1001.png", "Hero_Skin_BaseColor.1003.png")
    pp = PawPaint(["Skin"], tiles={0: [1001, 1002]})
    pp.run('SubstanceImport.import(%s, { prefix = "Hero" })' % json.dumps(lua_path(folder)))
    layer = pp.jobs[0][1][0]
    assert layer["channels"]["albedo"].endswith(".1001.png")
    assert list(layer["tiles"]) == ["1002"], layer.get("tiles")
    print("UDIM import OK")


def test_messy_bundle(tmp):
    d = os.path.join(tmp, "messy")
    touch(os.path.join(d, "maps"), "a.png", "m.png", "h.png")
    chain = [{"type": "Folder", "name": "F%d" % i, "parent": i if i else None} for i in range(12)]
    layers = chain + [
        {"type": "Paint", "name": "deep", "parent": 12, "channels": {"albedo": "maps/a.png"}},
        {"type": "paint", "name": "burn", "blendMode": "ColorBurn",
         "channels": {"albedo": "maps/a.png", "nope": "maps/a.png", "roughness": None}},
        {"type": "Fill", "name": "gone", "channels": {"albedo": "maps/missing.png"}},
        {"type": "Paint", "name": "bad parent", "parent": 14, "channels": {"albedo": "maps/a.png"}},
        {"type": "Paint", "name": "h", "blendMode": "Replace",
         "channels": {"height": "maps/h.png", "opacity": "maps/m.png"},
         "channelOverrides": {"height": {"blendMode": "Normal"}, "normal": {"blendMode": "Multiply"},
                              "roughness": {"opacity": 1.7}},
         "masks": [{"path": "maps/m.png", "blendMode": "Darken"}, {"path": "maps/zz.png"}, None],
         "tiles": {"1002": {"albedo": "maps/a.png"}}},
        {"type": "Group", "name": "weird"},
    ]
    with open(os.path.join(d, "manifest.json"), "w") as f:
        json.dump({"format": "pawpaint-layer-bundle", "version": 1,
                   "channels": [{"id": "opacity", "name": "Opacity", "kind": "scalar"}],
                   "layers": layers}, f)
    pp = PawPaint(["Mat"])
    pp.run('SubstanceImport.import(%s, { wrap = false })' % json.dumps(lua_path(d)))
    assert len(pp.jobs) == 1, pp.logs
    spec = pp.jobs[0][1]
    by = {L.get("name"): L for L in spec}
    assert "gone" not in by and "weird" not in by
    assert by["burn"]["blendMode"] == "Normal" and set(by["burn"]["channels"]) == {"albedo"}
    assert by["h"]["channelOverrides"]["height"]["blendMode"] == "Replace"
    assert "blendMode" not in by["h"].get("masks", [{}])[0]
    assert "opacity" in pp.channels
    print("messy bundle OK; warnings:", sum("warning" in l for l in pp.logs))


def test_names(tmp):
    pp = PawPaint(["Body", "Head", "UpperBody"])
    find = lambda name: pp.run("return SubstanceImport.findMaterial(%s)" % json.dumps(name))
    assert find("body") == 0                 # same name, any case
    assert find("Robot_Body") == 0           # texture set named <mesh>_<material>
    assert find("Robot_UpperBody") == 2      # the longest material it ends with
    assert find("Antibody") is None          # only after a separator
    # An index entry whose name matches nothing falls back to Painter's texture set name.
    d = os.path.join(tmp, "fallback")
    touch(os.path.join(d, "Skin", "maps"), "a.png")
    with open(os.path.join(d, "Skin", "manifest.json"), "w") as f:
        json.dump({"format": "pawpaint-layer-bundle", "version": 1,
                   "layers": [{"type": "Paint", "name": "x" + "é" * 200,  # 401 bytes
                               "channels": {"albedo": "maps/a.png"}}]}, f)
    with open(os.path.join(d, "substance_export.json"), "w") as f:
        json.dump({"format": "pawpaint-substance-export", "version": 1, "source": "t",
                   "textureSets": [{"name": "Skin2", "textureSet": "Hero_Head", "bundle": "Skin"}]}, f)
    pp.run('SubstanceImport.import(%s, { wrap = false })' % json.dumps(lua_path(d)))
    assert [m for m, _ in pp.jobs] == [1], (pp.jobs, pp.logs)
    name = pp.jobs[0][1][0]["name"]          # cut to 256 bytes without splitting a character
    assert name == "x" + "é" * 127 and len(name.encode()) == 255, (len(name.encode()), name[-3:])
    print("material matching and long names OK")


def test_memory(tmp):
    """Short of video memory, the optional layer (Painter's exact result) is left out."""
    d = os.path.join(tmp, "memory", "Body")
    touch(os.path.join(d, "maps"), "a.png", "m.png", "r.png")
    with open(os.path.join(d, "manifest.json"), "w") as f:
        json.dump({"format": "pawpaint-layer-bundle", "version": 1, "layers": [
            {"type": "Folder", "name": "Group"},
            {"type": "Fill", "name": "Base", "parent": 1, "channels": {"albedo": "maps/a.png"},
             "masks": [{"path": "maps/m.png", "name": "Mask"}]},
            {"type": "Paint", "name": "Painter result (exact)", "visible": False,
             "channels": {"albedo": "maps/r.png"}, "substance": {"role": "painterResult"}},
            {"type": "Fill", "name": "Top", "parent": 1, "channels": {"albedo": "maps/a.png"}}]}, f)
    names = lambda job: [L["name"] for L in job[1]]
    pp = PawPaint(["Body"])
    pp.run('SubstanceImport.import(%s, { wrap = false })' % json.dumps(lua_path(d)))
    assert names(pp.jobs[0]) == ["Group", "Base", "Painter result (exact)", "Top"], (pp.jobs, pp.logs)
    pp = PawPaint(["Body"])
    pp.vram_free = 3 * PawPaint.LAYER_BYTES + 1
    pp.run('SubstanceImport.import(%s, { wrap = false })' % json.dumps(lua_path(d)))
    job = pp.jobs[0]
    assert names(job) == ["Group", "Base", "Top"], (pp.jobs, pp.logs)
    assert job[1][2]["parent"] == 1 and job[1][1]["parent"] == 1, job   # parents renumbered
    assert any("leaving out Painter result (exact)" in m for m in pp.logs), pp.logs
    print("video memory fallback OK")


def test_panel():
    pp = PawPaint(["Body"])
    pp.run('pp_cmd = nil')
    assert "cmd:Substance Import..." in pp.panels
    pp.panels["cmd:Substance Import..."]()
    widgets = lua_to_py(pp.panels["Substance Import"]) if False else pp.panels["Substance Import"]
    types = [widgets[i]["type"] for i in range(1, len(widgets) + 1)]
    assert "button" in types and "inputText" in types and "combo" in types
    # Press Import with no folder: must not crash.
    for i in range(1, len(widgets) + 1):
        w = widgets[i]
        if w["type"] == "button" and w["label"] == "Import":
            w["onClick"]()
    assert any("Enter a folder" in l for l in pp.logs), pp.logs
    print("panel OK")


if __name__ == "__main__":
    bridge = sys.argv[1]
    tmp = tempfile.mkdtemp(prefix="ppl_")
    test_bridge(bridge)
    test_plain_textures(tmp)
    test_udim(tmp)
    test_messy_bundle(tmp)
    test_names(tmp)
    test_memory(tmp)
    test_panel()
    print("ALL LUA TESTS PASSED")
