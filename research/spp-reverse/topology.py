"""Triangle groupings used by Painter's polygon fill."""
import numpy as np


def _components(nverts, faces):
    parent = np.arange(nverts)

    def find(a):
        root = a
        while parent[root] != root:
            root = parent[root]
        while parent[a] != root:
            parent[a], a = root, parent[a]
        return root
    for a, b, c in faces:
        ra, rb, rc = find(a), find(b), find(c)
        parent[rb] = ra
        parent[find(rc)] = ra
    roots = np.array([find(i) for i in range(nverts)])
    return roots[faces[:, 0]]


def groupings(meshes):
    """Per global triangle: uv island id, welded-mesh-piece id, mesh id, quad id."""
    uvi, piece, mesh_id, quad = [], [], [], []
    off = 0
    for mi, m in enumerate(meshes):
        f = m.faces
        uvi.append(_components(len(m.positions), f) + off)
        # weld by position to get 3D-connected pieces
        _, inv = np.unique(np.round(m.positions, 6), axis=0, return_inverse=True)
        inv = inv.ravel()
        piece.append(_components(inv.max() + 1, inv[f]) + off)
        mesh_id.append(np.full(len(f), mi))
        # quad pairing: flag 1 starts a quad, the following 0 belongs to it
        q = np.zeros(len(f), np.int64)
        cur = -1
        for i, fl in enumerate(m.quad_flag):
            if fl == 1 or cur < 0:
                cur = i
            q[i] = cur
        quad.append(q + off)
        off += len(m.positions) + 1_000_000
    return (np.concatenate(uvi), np.concatenate(piece), np.concatenate(mesh_id), np.concatenate(quad))
