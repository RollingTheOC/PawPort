"""Make Painter-style layered PSD exports, a matching model and a small .spp for testing.

    python3 tests/make_fixtures.py OUT_DIR
writes OUT_DIR/psd/*.psd, OUT_DIR/robot.glb and OUT_DIR/robot.spp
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


def _quad(z, material, normals=True):
    m = dict(positions=[[0, 0, z], [1, 0, z], [1, 1, z], [0, 1, z]], faces=[[0, 1, 2], [0, 2, 3]],
             uvs=[[0, 0], [1, 0], [1, 1], [0, 1]], material=material)
    if normals:
        m["normals"] = [[0, 0, 1]] * 4
    return m


def _srgb(x):
    x = np.clip(x, 0, 1)
    return np.where(x <= 0.0031308, x * 12.92, 1.055 * np.power(x, 1 / 2.4) - 0.055)


def build_spp(path, size=64, fmt=0):
    """A small Painter project made with sppwriter: texture sets Body, Head and
    'Eye Glass' (a name with a space), cached channels including a float normal
    map and a Specular colour channel, meshes (Head's has no normals) and a
    resource that PawBridge shouldn't read.

    fmt=1 writes it as newer Painter does: a format 1 document, cache entries
    named by channel bit with a "list" of the current ones, and stale entries
    left from an older save (named by flag; "1" there is Base Color, by bit Height).

    Body's cached result is Painter's composite of a known stack, worked out the
    way Painter does it (linear colour, a Multiply at 50%, signed height), so the
    layer rebuild can be checked: Base (an albedo + roughness fill), a Wear folder
    with Scratches (albedo + height, masked by a soft circle) and a switched-off
    procedural Rust, then Grime (Multiply at 50%, masked by a soft ramp).
    Returns the cached values and true masks the tests expect back."""
    import sppwriter as SW
    yy, xx = np.mgrid[0:size, 0:size] / (size - 1.0)

    def u8(a):
        return np.round(np.clip(a, 0, 1) * 255).astype(np.uint8)
    scratches = np.clip(1.5 - np.hypot(xx - 0.5, yy - 0.5) * 5, 0, 1)
    grime = np.clip((xx - 0.4) * 5, 0, 1)
    base_c, scratch_c, grime_c = np.array([0.2, 0.3, 0.8]), np.array([0.85, 0.85, 0.8]), np.array([0.4, 0.3, 0.2])
    lin = base_c + (scratch_c - base_c) * scratches[..., None]
    lin = lin * (1 + (grime_c - 1) * (0.5 * grime)[..., None])        # Multiply at 50%
    bc = u8(np.dstack([_srgb(lin), np.ones_like(xx)]))
    head_bc = u8(np.dstack([_srgb(np.broadcast_to([0.9, 0.6, 0.5], xx.shape + (3,))), np.ones_like(xx)]))
    height = np.dstack([0.4 * scratches, np.zeros_like(xx)]).astype(np.float16)
    spec = u8(np.dstack([np.full_like(xx, 0.04), np.full_like(xx, 0.5), np.full_like(xx, 0.9)]))
    rough = u8(np.dstack([np.full_like(xx, 0.6), np.zeros_like(xx)]))
    # Painter stores normals encoded (flat = 0.5, 0.5, 1) in float formats too;
    # a tilted strip on top, and a corner no layer wrote (all zero), which is flat.
    normal = np.zeros((size, size, 4), np.float16)
    normal[...] = (0.5, 0.5, 1.0, 1.0)
    normal[:size // 4] = (0.75, 0.5, 0.95, 1.0)
    normal[size // 2:, size // 2:] = 0
    want_normal = np.full((size, size, 3), (128, 128, 255), np.uint8)
    want_normal[:size // 4] = (191, 128, 242)
    log2 = int(np.log2(size))
    BC, H, SPEC, R, M, N = 1, 2, 4, 128, 8192, 4194304
    doc = SW.document(SW.Obj("DataDocument", materials=[
        SW.material("Body", 1111, log2, [BC, H, SPEC, R, M, N], [
            SW.layer("Base", [SW.multi_fill(**{str(BC): (0.2, 0.3, 0.8), str(R): (0.6,)})]),
            SW.group("Wear", [SW.layer("Scratches", [SW.multi_fill(**{str(BC): (0.85, 0.85, 0.8), str(H): (0.4,)})],
                                       mask=[SW.strokes(3), SW.decal(2)]),
                              SW.layer("Rust", [SW.procedural_fill("rust.sbsar")], enabled=False)]),
            SW.layer("Grime", [SW.uniform_fill(BC, (0.4, 0.3, 0.2))], mask=[SW.decal(1)],
                     blend=[SW.blending(4, 0.5, BC)]),
            SW.layer("Empty paint"),
        ]),
        SW.material("Head", 2222, log2, [BC], [SW.layer("Skin", [SW.uniform_fill(BC, (0.9, 0.6, 0.5))])]),
        SW.material("Eye Glass", 3333, log2, [BC], []),
    ]), fmt=fmt)
    blobs = {
        "paint/document.bin": doc,
        # The scene lists its materials in another order than the texture sets, as real
        # files do; meshes point into the scene's list. Eye Glass has no uid, so it's
        # matched by name.
        "paint/scene.assbin": SW.assbin([dict(_quad(0, 2), name="body_mesh"),
                                         dict(_quad(1, 0, normals=False), name="head mesh"),
                                         dict(_quad(2, 1), name="eye")],
                                        materials=[("Head", 2222), ("Eye Glass", None), ("Body", 1111)]),
        "texture-cache/1111/a1/1": SW.cache_texture(bc, SW.SRGB8_ALPHA8),
        "texture-cache/1111/a1/2": SW.cache_texture(height, SW.RG16F),
        "texture-cache/1111/a1/4": SW.cache_texture(spec, SW.RGB8),
        "texture-cache/1111/a1/128": SW.cache_texture(rough, SW.RG8),
        "texture-cache/1111/a1/4194304": SW.cache_texture(normal, SW.RGBA16F),
        "texture-cache/2222/b2/1": SW.cache_texture(head_bc, SW.SRGB8_ALPHA8),
        "texture-cache/3333/c3/1": SW.cache_texture(bc, SW.SRGB8_ALPHA8),
        "resources/0123456789abcdef.sbsar": os.urandom(65536),
    }
    if fmt == 1:
        stale = {k: v for k, v in blobs.items() if k.startswith("texture-cache/")}
        for k in stale:
            del blobs[k]
        for k, v in stale.items():   # by channel bit
            folder, flag = k.rsplit("/", 1)
            blobs["%s/%d" % (folder, int(flag).bit_length() - 1)] = v
        for folder in {k.rsplit("/", 1)[0] for k in stale}:
            blobs[folder + "/list"] = SW.cache_list(sorted(int(k.rsplit("/", 1)[1]) for k in blobs
                                                           if k.startswith(folder + "/")))
        # Left over from a save by an older Painter, named by flag and not listed
        green = u8(np.dstack([np.zeros_like(xx), np.ones_like(xx), np.zeros_like(xx), np.ones_like(xx)]))
        blobs["texture-cache/2222/b2/1"] = SW.cache_texture(green, SW.SRGB8_ALPHA8)
        blobs["texture-cache/1111/a1/128"] = SW.cache_texture(u8(np.dstack([np.full_like(xx, 0.1),
                                                                            np.zeros_like(xx)])), SW.RG8)
    SW.write(path, blobs)
    return {"bc": bc, "head_bc": head_bc, "height": height.astype(np.float32)[..., 0], "spec": spec,
            "rough": rough[..., 0], "normal": want_normal, "masks": {"Scratches": scratches, "Grime": grime}}


def build_spp_folders(path, size=64):
    """A one-texture-set project ('Shade') for how folders come across:
      Base     albedo (0.7, 0.7, 0.7), roughness 0.6 and metallic 0
      Tint     a Multiply folder holding Shadow (a Normal albedo fill), masked to the left half
      Soft     a pass-through folder at 50% holding Spot (roughness 0.2), masked to the top half
      Coat     metallic 1.0 with a mask that covers everything
    Painter's result: albedo multiplied by Shadow's colour on the left, roughness
    0.4 on top, metallic 1 everywhere. Returns the result and the true masks."""
    import sppwriter as SW
    yy, xx = np.mgrid[0:size, 0:size] / (size - 1.0)

    def u8(a):
        return np.round(np.clip(a, 0, 1) * 255).astype(np.uint8)
    left = (xx < 0.5).astype(np.float64)
    top = (yy < 0.5).astype(np.float64)
    base_c, shadow_c = np.array([0.7, 0.7, 0.7]), np.array([0.3, 0.4, 0.6])
    lin = base_c * (1 + (shadow_c - 1) * left[..., None])            # the Multiply folder
    bc = u8(np.dstack([_srgb(lin), np.ones_like(xx)]))
    rough_v = 0.6 + (0.2 - 0.6) * 0.5 * top                           # Spot at the folder's 50%
    rough = u8(np.dstack([rough_v, np.zeros_like(xx)]))
    metal = u8(np.dstack([np.ones_like(xx), np.zeros_like(xx)]))
    BC, R, M = 1, 128, 8192
    tint = SW.group("Tint", [SW.layer("Shadow", [SW.uniform_fill(BC, tuple(shadow_c))], mask=[SW.decal(1)])])
    tint.fields["perChannelBlending"] = [SW.blending(4, 1.0, BC)]
    soft = SW.group("Soft", [SW.layer("Spot", [SW.multi_fill(**{str(R): (0.2,)})], mask=[SW.decal(1)])])
    soft.fields["perChannelBlending"] = [SW.blending(25, 0.5, BC | R | M)]
    doc = SW.document(SW.Obj("DataDocument", materials=[
        SW.material("Shade", 4444, int(np.log2(size)), [BC, R, M], [
            SW.layer("Base", [SW.multi_fill(**{str(BC): tuple(base_c), str(R): (0.6,), str(M): (0.0,)})]),
            tint, soft,
            SW.layer("Coat", [SW.multi_fill(**{str(M): (1.0,)})], mask=[SW.decal(1)]),
        ])]))
    SW.write(path, {
        "paint/document.bin": doc,
        "paint/scene.assbin": SW.assbin([dict(_quad(0, 0), name="shade")], materials=[("Shade", 4444)]),
        "texture-cache/4444/e5/1": SW.cache_texture(bc, SW.SRGB8_ALPHA8),
        "texture-cache/4444/e5/128": SW.cache_texture(rough, SW.RG8),
        "texture-cache/4444/e5/8192": SW.cache_texture(metal, SW.RG8),
    })
    return {"bc": bc, "rough": rough[..., 0], "metal": metal[..., 0], "masks": {"Shadow": left, "Spot": top}}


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
    build_spp(os.path.join(out, "robot.spp"))
    print("fixtures in", out)


if __name__ == "__main__":
    main(sys.argv[1])
