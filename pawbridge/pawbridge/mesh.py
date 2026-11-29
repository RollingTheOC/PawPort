"""Load a model into flat triangle arrays, one part per material."""

import os

import numpy as np

SUPPORTED = (".obj", ".glb", ".gltf", ".ply", ".stl", ".off", ".dae")


class Part:
    def __init__(self, material, positions, normals, uvs):
        self.material = material      # material / submesh name
        self.positions = positions    # float32 (N*3, 3), one row per triangle corner
        self.normals = normals
        self.uvs = uvs                # float32 (N*3, 2) or None


class Model:
    def __init__(self, path, parts):
        self.path, self.parts = path, parts
        allp = np.concatenate([p.positions for p in parts]) if parts else np.zeros((1, 3), np.float32)
        self.min, self.max = allp.min(axis=0), allp.max(axis=0)
        self.center = (self.min + self.max) / 2
        self.radius = float(np.linalg.norm(self.max - self.min) / 2) or 1.0

    @property
    def materials(self):
        seen = []
        for p in self.parts:
            if p.material not in seen:
                seen.append(p.material)
        return seen

    @property
    def triangles(self):
        return sum(len(p.positions) // 3 for p in self.parts)


def smooth_normals(verts, faces):
    """Area-weighted vertex normals (no scipy needed)."""
    v = np.asarray(verts, np.float64)
    fn = np.cross(v[faces[:, 1]] - v[faces[:, 0]], v[faces[:, 2]] - v[faces[:, 0]])
    vn = np.zeros_like(v)
    for k in range(3):
        np.add.at(vn, faces[:, k], fn)
    return vn / np.maximum(np.linalg.norm(vn, axis=1, keepdims=True), 1e-12)


def load(path):
    ext = os.path.splitext(path)[1].lower()
    if ext == ".fbx":
        raise ValueError("FBX isn't supported on Linux here. Export the model as OBJ or GLB "
                         "(Blender: File > Export) and open that.")
    import trimesh
    scene = trimesh.load(path, force="scene", process=False)
    parts = []
    for node in scene.graph.nodes_geometry:
        transform, gname = scene.graph[node]
        geom = scene.geometry[gname]
        if not hasattr(geom, "faces") or len(geom.faces) == 0:
            continue
        verts = trimesh.transformations.transform_points(geom.vertices, transform)
        faces = np.asarray(geom.faces)
        vn = smooth_normals(verts, faces)
        uv = getattr(geom.visual, "uv", None)
        mat = getattr(getattr(geom.visual, "material", None), "name", None) or gname
        parts.append(Part(
            str(mat),
            verts[faces].reshape(-1, 3).astype(np.float32),
            vn[faces].reshape(-1, 3).astype(np.float32),
            None if uv is None or len(uv) != len(geom.vertices)
            else np.asarray(uv)[faces].reshape(-1, 2).astype(np.float32),
        ))
    if not parts:
        raise ValueError("no triangles found in " + os.path.basename(path))
    return Model(path, parts)


def from_spp(sp):
    """Model from an SppProject's embedded meshes."""
    parts = []
    for m in sp.meshes:
        if m.positions is None or m.faces is None:
            continue
        nrm = m.normals if m.normals is not None else smooth_normals(m.positions, m.faces)
        parts.append(Part(sp.material_name_of_mesh(m),
                          m.positions[m.faces].reshape(-1, 3).astype(np.float32),
                          nrm[m.faces].reshape(-1, 3).astype(np.float32),
                          None if m.uvs is None else m.uvs[m.faces].reshape(-1, 2).astype(np.float32)))
    if not parts:
        raise ValueError("the .spp has no readable mesh")
    return Model(sp.path, parts)


def write_obj(model, path):
    """Save a Model as OBJ (one usemtl per material) so PawPaint can open it."""
    with open(path, "w") as f:
        f.write("# exported by PawBridge\n")
        base = 1
        for i, p in enumerate(model.parts):
            f.write("o part%d\nusemtl %s\n" % (i, p.material))
            for v in p.positions:
                f.write("v %.7f %.7f %.7f\n" % tuple(v))
            if p.uvs is not None:
                for t in p.uvs:
                    f.write("vt %.7f %.7f\n" % tuple(t))
            for n in p.normals:
                f.write("vn %.6f %.6f %.6f\n" % tuple(n))
            n = len(p.positions)
            for k in range(0, n, 3):
                a, b, c = base + k, base + k + 1, base + k + 2
                if p.uvs is not None:
                    f.write("f %d/%d/%d %d/%d/%d %d/%d/%d\n" % (a, a, a, b, b, b, c, c, c))
                else:
                    f.write("f %d//%d %d//%d %d//%d\n" % (a, a, b, b, c, c))
            base += n
