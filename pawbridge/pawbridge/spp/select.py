"""Replay Painter's polygon fills (DataActionDecal) on the mesh.

A polygon-fill mask stores clicks and rectangles, not pixels. Replaying them
tells which triangles a layer's mask selected. PawBridge uses that to tell apart
layers of the same colour, and as the whole mask of a layer that is switched
off (so it can't be measured from the final textures).

Conventions, checked against two real projects:
  * viewType 1 (3D view): position is in [0, 1] screen space, x right, y up.
    projViewInvMatrix is the inverse projection*view matrix, column-major.
    Of 137 clicks in a sample, all 137 landed on the mesh this way.
  * viewType 0 (UV view): positions are UV coordinates (v up); a rectangle
    selects every triangle it overlaps.
  * granularity 2 selects the UV island. 0 and 3 select finer pieces; both are
    treated as the triangles hit (whole connected pieces didn't match).
  * hit colour white adds to the selection, black removes from it.
"""

import numpy as np

from .sppdoc import Obj


def _components(n, pairs):
    parent = np.arange(n)

    def find(a):
        root = a
        while parent[root] != root:
            root = parent[root]
        while parent[a] != root:
            parent[a], a = root, parent[a]
        return root
    for a, b in pairs:
        ra, rb = find(a), find(b)
        if ra != rb:
            parent[rb] = ra
    return np.array([find(i) for i in range(n)])


def _islands(m):
    """UV island id per triangle of one mesh: triangles sharing a UV vertex."""
    f = m.faces
    _, vid = np.unique(np.round(m.uvs, 6), axis=0, return_inverse=True)
    vid = vid.ravel()[f].ravel()
    order = np.argsort(vid, kind="stable")
    v_sorted, t_sorted = vid[order], order // 3
    same = v_sorted[1:] == v_sorted[:-1]
    return _components(len(f), np.stack([t_sorted[:-1][same], t_sorted[1:][same]], 1))


def _actions(stack):
    out = []
    for it in (stack.get("items", []) if isinstance(stack, Obj) else []) or []:
        if not isinstance(it, Obj):
            continue
        if it.cls == "DataActionGroup":
            out.extend(_actions(it.get("subStack")))
        else:
            out.append(it)
    return out


class Geometry:
    """All triangles of the scene, with what's needed to replay selections."""

    def __init__(self, sp):
        P, U, owner, isl = [], [], [], []
        base = 0
        for m in sp.meshes:
            if m.positions is None or m.faces is None or m.uvs is None:
                continue
            P.append(m.positions[m.faces])
            U.append(m.uvs[m.faces])
            mat = sp.material_of_mesh(m)
            owner.append(np.full(len(m.faces), sp.materials.index(mat) if mat is not None else -1))
            isl.append(_islands(m) + base)
            base += len(m.faces)
        self.P = np.concatenate(P).astype(np.float64) if P else np.zeros((0, 3, 3))
        self.U = np.concatenate(U).astype(np.float64) if U else np.zeros((0, 3, 2))
        self.owner = np.concatenate(owner) if owner else np.zeros(0, int)
        self.island = np.concatenate(isl) if isl else np.zeros(0, int)
        self.uv_min, self.uv_max = self.U.min(1), self.U.max(1)
        self._proj = (None, None)
        # Per texture set: its triangles, one per distinct UV triangle (copies of a mesh
        # share UVs, and UV-view selections only care about the UV footprint).
        self._uv_rep = {}
        for m in np.unique(self.owner):
            idx = np.where(self.owner == m)[0]
            key = np.round(self.U[idx].reshape(len(idx), 6), 6)
            _, first = np.unique(key, axis=0, return_index=True)
            self._uv_rep[int(m)] = idx[np.sort(first)]

    def island_members(self, tris):
        """All triangles in the islands of tris."""
        return np.where(np.isin(self.island, np.unique(self.island[tris])))[0]

    def _screen(self, M):
        """Triangles in front of the camera of inverse matrix M: (indices, vertices projected
        to [0,1] screen space (n, 3, 2)). The last camera's result is kept: consecutive
        clicks usually come from the same view."""
        key = M.tobytes()
        if self._proj[0] != key:
            Mf = np.linalg.inv(M)
            h = np.concatenate([self.P, np.ones(self.P.shape[:2] + (1,))], axis=2) @ Mf.T
            w = h[..., 3]
            idx = np.where((w > 1e-9).all(1))[0]
            xy = (h[idx, :, :2] / w[idx][..., None] + 1) / 2
            self._proj = (key, (idx, xy, xy.min(1), xy.max(1)))
        return self._proj[1]

    def click(self, M, pos):
        """Triangle under a 3D-view click, or None."""
        idx, xy, lo, hi = self._screen(M)
        cand = idx[(lo[:, 0] <= pos[0]) & (hi[:, 0] >= pos[0]) & (lo[:, 1] <= pos[1]) & (hi[:, 1] >= pos[1])]
        if not len(cand):
            return None
        x, y = 2 * pos[0] - 1, 2 * pos[1] - 1
        a, b = M @ np.array([x, y, -1.0, 1.0]), M @ np.array([x, y, 1.0, 1.0])
        if abs(a[3]) < 1e-12 or abs(b[3]) < 1e-12:
            return None
        o, d = a[:3] / a[3], b[:3] / b[3] - a[:3] / a[3]
        T = self.P[cand]
        e1, e2 = T[:, 1] - T[:, 0], T[:, 2] - T[:, 0]
        h = np.cross(d, e2)
        det = (e1 * h).sum(1)
        good = np.abs(det) > 1e-15
        inv = np.where(good, 1.0 / np.where(good, det, 1), 0)
        s = o - T[:, 0]
        u = inv * (s * h).sum(1)
        q = np.cross(s, e1)
        v = inv * (q @ d)
        t = inv * (q * e2).sum(1)
        hit = good & (u >= -1e-9) & (v >= -1e-9) & (u + v <= 1 + 1e-9) & (t > 0)
        if not hit.any():
            return None
        return cand[np.where(hit, t, np.inf).argmin()]

    def rect3d(self, M, p0, p1):
        """Front-facing triangles whose centre falls in a 3D-view rectangle."""
        idx, xy, _, _ = self._screen(M)
        lo, hi = np.minimum(p0, p1), np.maximum(p0, p1)
        c = xy.mean(1)
        inside = (c[:, 0] >= lo[0]) & (c[:, 0] <= hi[0]) & (c[:, 1] >= lo[1]) & (c[:, 1] <= hi[1])
        e1, e2 = xy[inside, 1] - xy[inside, 0], xy[inside, 2] - xy[inside, 0]
        front = (e1[:, 0] * e2[:, 1] - e1[:, 1] * e2[:, 0]) > 0
        return idx[inside][front]

    def rect_uv(self, p0, p1, material_index):
        lo, hi = np.minimum(p0, p1), np.maximum(p0, p1)
        rep = self._uv_rep.get(material_index, np.zeros(0, int))
        a, b = self.uv_min[rep], self.uv_max[rep]
        return rep[(b[:, 0] >= lo[0]) & (a[:, 0] <= hi[0]) & (b[:, 1] >= lo[1]) & (a[:, 1] <= hi[1])]

    def point_uv(self, p, material_index):
        """Triangle containing a UV point (the first one, for overlapping UVs)."""
        rep = self._uv_rep.get(material_index, np.zeros(0, int))
        a, b = self.uv_min[rep], self.uv_max[rep]
        cand = rep[(a[:, 0] <= p[0]) & (b[:, 0] >= p[0]) & (a[:, 1] <= p[1]) & (b[:, 1] >= p[1])]
        for t in cand:
            a, b, c = self.U[t]
            v0, v1, v2 = b - a, c - a, np.asarray(p) - a
            den = v0[0] * v1[1] - v1[0] * v0[1]
            if abs(den) < 1e-15:
                continue
            s = (v2[0] * v1[1] - v1[0] * v2[1]) / den
            r = (v0[0] * v2[1] - v2[0] * v0[1]) / den
            if s >= 0 and r >= 0 and s + r <= 1:
                return t
        return None

    def hit_triangles(self, h, material_index):
        """Triangles of one texture set a polygon-fill hit selects (none for a hit it can't read)."""
        try:
            return self._hit_triangles(h, material_index)
        except (TypeError, ValueError, IndexError, np.linalg.LinAlgError):
            return np.zeros(0, int)

    def _hit_triangles(self, h, material_index):
        view, gran = h.get("viewType", 1), h.get("granularity", 2)
        tris = np.zeros(0, int)
        if h.cls.endswith("Punctual"):
            if view == 1:
                M = np.array(h.get("projViewInvMatrix"), np.float64).reshape(4, 4).T
                t = self.click(M, np.array(h.get("position"), np.float64)) if M.any() else None
            else:
                t = self.point_uv(np.array(h.get("position"), np.float64), material_index)
            tris = np.array([t]) if t is not None else tris
        elif h.cls.endswith("Rect"):
            p0, p1 = np.array(h.get("position0"), np.float64), np.array(h.get("position1"), np.float64)
            if view == 1:
                M = np.array(h.get("projViewInvMatrix"), np.float64).reshape(4, 4).T
                tris = self.rect3d(M, p0, p1) if M.any() else tris
            else:
                tris = self.rect_uv(p0, p1, material_index)
        tris = tris[self.owner[tris] == material_index] if len(tris) else tris
        if gran == 2 and len(tris):
            tris = self.island_members(tris)
            tris = tris[self.owner[tris] == material_index]
        return tris

    def selection(self, mask_actions, material_index):
        """Triangle indices a mask's polygon fills leave selected, or None if it has none."""
        sel, any_decal = set(), False
        for a in _actions(mask_actions):
            if a.cls != "DataActionDecal" or not a.get("enabled", True):
                continue
            any_decal = True
            for h in a.get("hits") or []:
                if not isinstance(h, Obj):
                    continue
                tris = self.hit_triangles(h, material_index)
                if tuple(h.get("color", (1.0,)))[0] > 0.5:
                    sel.update(tris.tolist())
                else:
                    sel.difference_update(tris.tolist())
        return np.array(sorted(sel), int) if any_decal else None

    def raster(self, tris, width, height):
        """Coverage of triangles in UV space, as a bool image (top row = v 1)."""
        from PIL import Image, ImageDraw
        img = Image.new("L", (width, height))
        draw = ImageDraw.Draw(img)
        if len(tris):
            # Copies of a mesh share their UVs: draw each UV triangle once.
            px = np.round(self.U[np.asarray(tris)] * [width, height]).astype(np.int32)
            px[..., 1] = height - px[..., 1]
            px = np.unique(px.reshape(len(px), 6), axis=0)
            for t in px:
                draw.polygon([(t[0], t[1]), (t[2], t[3]), (t[4], t[5])], fill=255)
        return np.asarray(img) > 0
