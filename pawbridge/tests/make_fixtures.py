"""Make Painter-style layered PSD exports and a matching model for testing.

    python3 tests/make_fixtures.py OUT_DIR
writes OUT_DIR/psd/*.psd and OUT_DIR/robot.glb
"""

import os
import sys

import numpy as np
import trimesh
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import psdwriter as W  # noqa: E402

S = 256
yy, xx = np.mgrid[0:S, 0:S] / (S - 1.0)


def layer_px(rgb, alpha):
    return np.dstack([np.broadcast_to(np.asarray(c, float), alpha.shape) for c in rgb] + [alpha])


def build(path, mode, colors, with_glow=True, height=False):
    full = np.ones((S, S))
    circle = np.clip(1.5 - np.hypot(xx - 0.5, yy - 0.5) * 4, 0, 1)
    scratches = W.L("Scratches", layer_px(colors["scratch"], circle), mask=np.clip(yy * 1.4, 0, 1))
    layers = [W.L("Base", layer_px(colors["base"], full))]
    if height:
        layers.append(W.G("Wear", [scratches]))
    else:
        square = ((xx > 0.1) & (xx < 0.35) & (yy > 0.1) & (yy < 0.35)).astype(float)
        decal = W.L("Decal", layer_px(colors["decal"], square), visible=False)
        layers.append(W.G("Wear", [scratches, decal], mask=(xx < 0.75).astype(float)))
        layers.append(W.L("Grime", layer_px(colors["grime"], np.clip(xx, 0, 1)),
                          blend="multiply", opacity=150 / 255.0))
        if with_glow:
            stripes = (np.sin(xx * 40) > 0).astype(float) * (yy > 0.6)
            layers.append(W.L("Glow", layer_px(colors["glow"], stripes * 0.5), blend="color_dodge"))
    W.save(path, (S, S), layers, gray=(mode == "L"))


def uv_sphere(radius, center, name, rings=24, segs=48):
    vs, uvs, fs = [], [], []
    for i in range(rings + 1):
        v = i / rings
        th = v * np.pi
        for j in range(segs + 1):
            u = j / segs
            ph = u * 2 * np.pi
            vs.append([radius * np.sin(th) * np.cos(ph), radius * np.cos(th), radius * np.sin(th) * np.sin(ph)])
            uvs.append([u, 1 - v])
    for i in range(rings):
        for j in range(segs):
            a = i * (segs + 1) + j
            b = a + segs + 1
            fs += [[a, a + 1, b], [a + 1, b + 1, b]]
    m = trimesh.Trimesh(np.array(vs) + center, np.array(fs), process=False)
    mat = trimesh.visual.material.PBRMaterial(name=name)
    m.visual = trimesh.visual.TextureVisuals(uv=np.array(uvs), material=mat)
    return m


def main(out):
    d = os.path.join(out, "psd")
    os.makedirs(d, exist_ok=True)
    body = {"base": (0.12, 0.25, 0.75), "scratch": (0.9, 0.9, 0.85), "decal": (1, 0, 0),
            "grime": (0.45, 0.32, 0.2), "glow": (1.0, 0.8, 0.3)}
    build(os.path.join(d, "Robot_Body_BaseColor.psd"), "RGB", body)
    rough = {k: (v,) for k, v in {"base": 0.6, "scratch": 0.25, "decal": 0.5, "grime": 0.9,
                                  "glow": 0.5}.items()}
    build(os.path.join(d, "Robot_Body_Roughness.psd"), "L", rough, with_glow=False)
    build(os.path.join(d, "Robot_Body_Height.psd"), "L", {"base": (0.5,), "scratch": (0.75,)}, height=True)
    head = {"base": (0.85, 0.55, 0.15), "scratch": (0.2, 0.2, 0.2), "decal": (0, 1, 0),
            "grime": (0.5, 0.5, 0.5), "glow": (0.3, 0.6, 1.0)}
    build(os.path.join(d, "Robot_Head_BaseColor.psd"), "RGB", head, with_glow=False)
    with open(os.path.join(d, "notes.txt"), "w") as f:
        f.write("not a psd")

    scene = trimesh.Scene()
    scene.add_geometry(uv_sphere(1.0, [0, 0, 0], "Body"), geom_name="Body")
    scene.add_geometry(uv_sphere(0.55, [0, 1.45, 0], "Head"), geom_name="Head")
    scene.export(os.path.join(out, "robot.glb"))
    print("fixtures in", out)


if __name__ == "__main__":
    main(sys.argv[1])
