"""A tiny stand-in for Substance Painter's Python API, enough to run
pawpaint_bridge.export_project() outside Painter. It keeps a real layer tree
and composites it when asked to export, so the difference matting can be
checked against known ground truth."""

import enum
import os
import sys
import types

import numpy as np
from PIL import Image

H = W = 32
DEFAULTS = {"basecolor": (0.5, 0.5, 0.5), "roughness": 0.3, "metallic": 0.0,
            "emissive": (0.0, 0.0, 0.0), "height": 0.5, "normal": (0.5, 0.5, 1.0)}
MAP_OF = {}


class ChannelType(enum.Enum):
    BaseColor = "basecolor"
    Roughness = "roughness"
    Metallic = "metallic"
    Emissive = "emissive"
    Height = "height"
    Normal = "normal"


class BlendingMode(enum.Enum):
    Normal = 1
    Multiply = 2
    LinearDodge = 3
    Disable = 4
    PassThrough = 5
    Screen = 6
    ColorBurn = 7


class NodeType(enum.Enum):
    PaintLayer = 1
    FillLayer = 2
    GroupLayer = 3


def _full(v):
    v = np.asarray(v, dtype=np.float64)
    return np.broadcast_to(v, (H, W) + v.shape).copy()


class Node:
    _next = 1

    def __init__(self, name, ntype=NodeType.PaintLayer, children=None):
        self.name, self.type, self.visible = name, ntype, True
        self.children = list(children or [])  # top first
        self.parent_list = None
        self.blend = {c: BlendingMode.Normal for c in ChannelType}
        self.opacity = {c: 1.0 for c in ChannelType}
        self.group_opacity = 1.0
        self.group_mode = BlendingMode.PassThrough
        self.content = {}  # ChannelType -> (value array, coverage array)
        self.active_channels = set(ChannelType)
        self.uid_ = Node._next
        Node._next += 1

    # API surface used by the bridge
    def get_name(self): return self.name
    def set_name(self, n): self.name = n
    def get_type(self): return self.type
    def is_visible(self): return self.visible
    def set_visible(self, v): self.visible = bool(v)
    def sub_layers(self): return list(self.children)
    def uid(self): return self.uid_

    def get_blending_mode(self, channel=None):
        if self.type == NodeType.GroupLayer and channel is None:
            return self.group_mode
        return self.blend[channel or ChannelType.BaseColor]

    def set_blending_mode(self, mode, channel=None):
        self.blend[channel or ChannelType.BaseColor] = mode

    def get_opacity(self, channel=None):
        if self.type == NodeType.GroupLayer and channel is None:
            return self.group_opacity
        return self.opacity[channel or ChannelType.BaseColor]

    def set_opacity(self, v, channel=None):
        if self.type == NodeType.GroupLayer and channel is None:
            self.group_opacity = v
        else:
            self.opacity[channel or ChannelType.BaseColor] = v

    def set_source(self, channel, value):
        if hasattr(value, "rgb"):
            value = value.rgb
        self.content[channel] = (_full(value), _full(1.0))


class Stack:
    def __init__(self, roots):
        self.roots = roots
        for r in roots:
            _link(r, roots)

    def all_channels(self):
        return {c: object() for c in ChannelType}


def _link(node, lst):
    node.parent_list = lst
    for c in node.children:
        _link(c, node.children)


def composite(nodes, chan, base):
    """nodes top-first; returns new base."""
    out = base.copy()
    for n in reversed(nodes):
        if not n.visible:
            continue
        if n.type == NodeType.GroupLayer:
            inner = composite(n.children, chan, out)
            out = out + (inner - out) * n.group_opacity
            continue
        mode = n.blend[chan]
        if mode == BlendingMode.Disable or chan not in n.content or chan not in n.active_channels:
            continue
        v, a = n.content[chan]
        a = a * n.opacity[chan]
        if v.ndim == 3:
            a = a[..., None]
        if mode == BlendingMode.Multiply:
            tgt = out * v
        elif mode == BlendingMode.LinearDodge:
            tgt = np.clip(out + v, 0, 1)
        elif mode == BlendingMode.Screen:
            tgt = 1 - (1 - out) * (1 - v)
        else:
            tgt = v
        out = out + (tgt - out) * a
    return out


class TextureSet:
    def __init__(self, name, stack):
        self._name, self.stack = name, stack

    def name(self): return self._name
    def get_stack(self): return self.stack
    def has_uv_tiles(self): return False
    def all_uv_tiles(self): return []

    def get_resolution(self):
        return types.SimpleNamespace(width=W, height=H)


STATE = {"texture_sets": [], "exports": 0}


def export_project_textures(config):
    STATE["exports"] += 1
    folder = config["exportPath"]
    os.makedirs(folder, exist_ok=True)
    ts = next(t for t in STATE["texture_sets"] if t.name() == config["exportList"][0]["rootPath"])
    for m in config["exportPresets"][0]["maps"]:
        mapname = m["channels"][0]["srcMapName"]
        chan = ChannelType(mapname) if mapname != "Normal_OpenGL" else ChannelType.Normal
        img = composite(ts.stack.roots, chan, _full(DEFAULTS[chan.value]))
        fn = os.path.join(folder, m["fileName"].replace("(.$udim)", "") + ".png")
        if img.ndim == 2:
            if m["parameters"]["bitDepth"] == "16":
                Image.fromarray(np.round(img * 65535).astype(np.uint16)).save(fn)
            else:
                Image.fromarray(np.round(img * 255).astype(np.uint8), "L").save(fn)
        else:
            Image.fromarray(np.round(img * 255).astype(np.uint8), "RGB").save(fn)
    return types.SimpleNamespace(status=ExportStatus.Success, message="", textures={})


class ExportStatus(enum.Enum):
    Success = 0
    Error = 1


class InsertPosition:
    def __init__(self, lst, index):
        self.lst, self.index = lst, index

    @staticmethod
    def below_node(node):
        return InsertPosition(node.parent_list, node.parent_list.index(node) + 1)


def insert_fill(pos):
    n = Node("Fill", NodeType.FillLayer)
    pos.lst.insert(pos.index, n)
    n.parent_list = pos.lst
    return n


def delete_node(node):
    node.parent_list.remove(node)


def get_root_layer_nodes(stack):
    return list(stack.roots)


class Color:
    def __init__(self, r, g, b):
        self.rgb = (r, g, b)


def install():
    sp = types.ModuleType("substance_painter")
    mods = {
        "export": dict(export_project_textures=export_project_textures, ExportStatus=ExportStatus),
        "layerstack": dict(get_root_layer_nodes=get_root_layer_nodes, NodeType=NodeType,
                           BlendingMode=BlendingMode, InsertPosition=InsertPosition,
                           insert_fill=insert_fill, delete_node=delete_node),
        "textureset": dict(ChannelType=ChannelType, all_texture_sets=lambda: STATE["texture_sets"]),
        "project": dict(is_open=lambda: True, file_path=lambda: "C:/work/robot.spp"),
        "colormanagement": dict(Color=Color),
    }
    for name, attrs in mods.items():
        m = types.ModuleType("substance_painter." + name)
        m.__dict__.update(attrs)
        setattr(sp, name, m)
        sys.modules["substance_painter." + name] = m
    sys.modules["substance_painter"] = sp
