"""Rebuild a texture set's Painter layer stack as PawPaint layers.

Painter keeps layers as recipes: a layer's content is a fill (a value per
channel, in the projects this was built on) and its mask is a stack of brush
strokes, polygon fills and procedural filters. The fill values are exact; the
masks can't be replayed without Painter. But Painter's cached final result is
exact too, so the masks can be solved for: at each texel, which layers (and how
much of each) produce that final value.

The solve uses PawPaint's own compositing, as its shaders do it (composite.frag):
every channel is mixed as stored, mix(base, blend(base, value), opacity * mask),
so Base Color mixes as sRGB values (pbr.frag decodes it with pow(c, 2.2); emission
and other colours are kept linear). PawPaint's Normal folders pass their layers
straight through, each child blending onto what's below with the folder's opacity
multiplied in, so the stack solves as one flat list. A folder with a mode of its
own would blend its content over the whole texture (a Multiply folder blackens
everything outside its layers), so a Painter folder's mode goes onto its layers
instead. Layered this way, PawPaint shows what Painter showed.

  1. Every distinct final value (a few thousand, even at 4K) is matched to the
     "clean" states that produce it exactly: sets of fully-on layers.
  2. Several states can tie (layers of the same colour); Painter's polygon-fill
     selections, replayed on the mesh (select.py), break the tie.
  3. The rest are soft edges: each is the blend of two clean states found
     nearby, F = (1 - t) * A + t * B, which gives the masks there.

Measured on a real 2-texture-set project: 99.6% of texels within one 8-bit
step of Painter's result.
"""

import itertools

import numpy as np

from . import CHANNEL_FLAGS, CHANNEL_KINDS, GL_FORMATS, SRGB_FORMATS, lin_to_srgb, srgb_in_pawpaint, srgb_to_lin
from .sppdoc import Obj

# Painter blendingMode ids, worked out from a real project's cached result:
# 4 matched Multiply exactly, 8 matched Screen (out of 9 modes tried).
PAINTER_MODES = {4: "multiply", 8: "screen"}
PASS_THROUGH = 25            # every mask action group uses it
STATE_LAYERS = 3             # clean states have at least this many masked layers on ...
STATE_BUDGET = 40000         # ... and more while the number of states stays under this
LOOSE_STEPS = 6.0            # how far a common value may be from its clean state (8-bit steps)
MARGIN = 1.5                 # soft fits this close to the best count as equally good (steps)


def _blend(mode, base, value):
    if mode == "multiply":
        return base * value
    if mode == "screen":
        return 1 - (1 - base) * (1 - value)
    return np.broadcast_to(value, np.broadcast(base, value).shape)


class RLeaf:
    """A Painter layer as PawPaint will get it."""

    def __init__(self, name, obj, folder):
        self.name, self.obj, self.folder = name, obj, folder   # folder: RFolder or None
        self.enabled = True        # own flag and every folder's
        self.masked = False        # has a mask (own or a folder's), so its coverage varies
        self.values = {}           # channel -> stored PawPaint value (np array, 1 or 3 floats)
        self.modes = {}            # channel -> blend exported: "normal" | "multiply" | "screen"
                                   # (its own, or the nearest Painter folder's with a mode)
        self.ops = {}              # channel -> opacity in the stack: its own times its folders'
        self.own_ops = {}          # channel -> its own opacity, exported (folders keep theirs)
        self.notes = []
        self.uid = obj.get("uid")


# What PawPaint shows in a channel no layer paints, measured from its exports: metallic,
# emission and custom channels start at 0, height flat. Albedo and roughness weren't
# measured, so a base is always written for them when no layer covers them.
PAWPAINT_START = {"metallic": (0.0,), "emission": (0.0, 0.0, 0.0), "height": (0.5,)}
BASE_NAME = "Painter base values"


class RFolder:
    def __init__(self, name, obj, parent):
        self.name, self.obj, self.parent = name, obj, parent
        self.enabled = True
        self.modes = {}            # channel -> Painter folder blend; its layers get it (exported Normal)
        self.opacity = 1.0
        self.children = []         # RLeaf / RFolder, bottom first


def _blending(obj):
    out = {}
    for b in obj.get("perChannelBlending") or []:
        if isinstance(b, Obj):
            for flag, (cid, _) in CHANNEL_FLAGS.items():
                if b.get("channelTypes", 0) & flag:
                    out[cid] = (b.get("blendingMode"), float(b.get("opacity", 1.0)))
    return out


def _has_mask(obj):
    ma = obj.get("maskActions")
    return bool(obj.get("maskEnabled", True)) and isinstance(ma, Obj) and bool(ma.get("items"))


def stored_value(cid, value):
    """A Painter fill value (linear) -> PawPaint's stored units for that channel."""
    kind = CHANNEL_KINDS.get(cid, "scalar")
    v = np.asarray(value, np.float64)
    if kind == "color":   # Base Color is kept as sRGB values in PawPaint, other colours linear
        return lin_to_srgb(v[:3]) if srgb_in_pawpaint(cid) else np.clip(v[:3], 0, 1)
    if kind == "signed":
        return np.array([np.clip(0.5 + 0.5 * v[0], 0, 1)])
    if kind == "vector":
        return np.clip(v[:3], 0, 1)
    return np.array([np.clip(v[0], 0, 1)])


def build_stack(material):
    """(root RFolder, bottom-first leaves, notes) for an SppMaterial."""
    stack = material.obj["stacks"][0]
    chans = {CHANNEL_FLAGS[c["type"]][0] for c in stack.get("channels", []) if c.get("type") in CHANNEL_FLAGS}
    root = RFolder(None, material.obj, None)
    root.modes = {}
    leaves, notes = [], []

    def walk(items, folder, enabled, masked):
        for o in items or []:
            if not isinstance(o, Obj):
                continue
            name = o.get("label") or "(unnamed)"
            en = enabled and bool(o.get("enabled", True))
            mk = masked or _has_mask(o)
            bl = _blending(o)
            if o.cls == "DataLayerGroup":
                f = RFolder(name, o, folder)
                f.enabled = bool(o.get("enabled", True))
                f.opacity = min((op for _, op in bl.values()), default=1.0)
                # Painter folders pass through unless given a mode. PawPaint can't keep a
                # folder's mode (it would blend the folder over the whole texture), so the
                # mode goes onto the layers inside, which then blend straight through.
                f.modes = {ch: PAINTER_MODES.get(m, "normal") for ch, (m, _) in bl.items()
                           if m not in (None, PASS_THROUGH)}
                f.modes = {ch: m for ch, m in f.modes.items() if m != "normal"}
                if f.modes:
                    notes.append("folder '%s': its %s blend is applied by the layers inside it, since PawPaint "
                                 "folders pass their layers straight through"
                                 % (name, "/".join(sorted(set(f.modes.values()))).title()))
                folder.children.append(f)
                sub = o.get("subStack")
                walk(sub.get("items", []) if isinstance(sub, Obj) else [], f, en, mk)
                continue
            leaf = RLeaf(name, o, folder)
            leaf.enabled, leaf.masked = en, mk
            acts = o.get("actions")
            for a in (acts.get("items", []) if isinstance(acts, Obj) else []) or []:
                if not isinstance(a, Obj):
                    continue
                if a.cls != "DataActionFill":
                    leaf.notes.append("content '%s' isn't a fill; not rebuilt" % a.cls.replace("DataAction", ""))
                    continue
                for s in a.get("sources") or []:
                    if not isinstance(s, Obj):
                        continue
                    if s.cls != "DataSourceUniform":
                        leaf.notes.append("a fill from a procedural or image; not rebuilt")
                        continue
                    for flag, (cid, _) in CHANNEL_FLAGS.items():
                        if s.get("channelTypes", 0) & flag and cid in chans:
                            leaf.values[cid] = s.get("color")
            for cid, raw in list(leaf.values.items()):
                mode_id, op = bl.get(cid, (None, 1.0))
                mode = PAINTER_MODES.get(mode_id, "normal") if mode_id is not None else "normal"
                if mode_id is not None and mode_id not in PAINTER_MODES:
                    leaf.notes.append("%s blend mode %d is unknown, used Normal" % (cid, mode_id))
                kind = CHANNEL_KINDS.get(cid, "scalar")
                if kind in ("signed", "vector") and mode != "normal":
                    leaf.notes.append("%s %s blending isn't kept" % (cid, mode))
                    mode = "normal"
                lin = np.asarray(raw, np.float64)
                if mode != "normal" and op < 1:
                    # PawPaint has no "multiply at 32%": the same result is a lighter colour at 100%
                    lin = (1 - op + op * lin) if mode == "multiply" else op * lin
                    op = 1.0
                if mode == "normal" and kind not in ("signed", "vector"):
                    mode = _folder_mode(folder, cid) or "normal"
                leaf.values[cid] = stored_value(cid, lin)
                leaf.own_ops[cid] = float(op)
                leaf.ops[cid] = float(op) * _folder_opacity(folder)
                leaf.modes[cid] = mode
            folder.children.append(leaf)
            leaves.append(leaf)
    walk(stack["stack"].get("items", []), root, True, False)
    for leaf in leaves:
        if leaf.notes:
            notes.extend("%s: %s" % (leaf.name, n) for n in leaf.notes)
    return root, leaves, notes


def _folder_mode(folder, ch):
    """The mode of the nearest enclosing Painter folder that has one for ch, or None."""
    while folder is not None:
        if folder.modes.get(ch):
            return folder.modes[ch]
        folder = folder.parent
    return None


def _folder_opacity(folder):
    op = 1.0
    while folder is not None:
        op *= folder.opacity
        folder = folder.parent
    return op


def effective_mode(leaf, ch):
    """The blend a leaf has in the stack (PawPaint folders pass layers through)."""
    return leaf.modes[ch]


# ---------------------------------------------------------------- targets

def decode_raw(blob):
    """Cache entry -> (array HxWxC top row first, in stored units, GL format)."""
    import lz4.block

    from .qds import Reader
    r = Reader(blob)
    meta = r.vmap()
    dtype, comps = GL_FORMATS[meta["internalFormat"]]
    raw = lz4.block.decompress(blob[r.p + 4:], uncompressed_size=meta["bufferSize"])
    a = np.frombuffer(raw, dtype).reshape(meta["height"], meta["width"], comps)[::-1]
    return a, meta["internalFormat"]


def targets(material, blobs):
    """{channel: float32 HxWxN in PawPaint stored units} from the cache, plus the
    quantization step per channel (how close counts as equal)."""
    out, step = {}, {}
    prefix = "texture-cache/%s/" % material.uid
    for k, blob in blobs.items():
        if not k.startswith(prefix) or not k.rsplit("/", 1)[-1].isdigit():
            continue
        flag = int(k.rsplit("/", 1)[-1])
        if flag not in CHANNEL_FLAGS:
            continue
        cid, kind = CHANNEL_FLAGS[flag]
        if kind == "vector":
            continue   # normals don't help tell layers apart and are written as they are
        a, fmt = decode_raw(blob)
        if a.dtype == np.uint8:
            v = a.astype(np.float32) / 255.0
        elif a.dtype == np.uint16:
            v = a.astype(np.float32) / 65535.0
        else:
            v = a.astype(np.float32)
        if kind == "color":
            v = v[..., :3] if v.shape[2] >= 3 else np.repeat(v[..., :1], 3, axis=2)
            if srgb_in_pawpaint(cid) and fmt not in SRGB_FORMATS:
                v = lin_to_srgb(v).astype(np.float32)
            elif fmt in SRGB_FORMATS and not srgb_in_pawpaint(cid):
                v = srgb_to_lin(v).astype(np.float32)
            step[cid] = 1.5 / 255
        elif kind == "signed":
            v = np.clip(0.5 + 0.5 * v[..., :1], 0, 1) if a.dtype.kind == "f" else v[..., :1]
            step[cid] = 1.5 / 255
        else:
            v = np.clip(v[..., :1], 0, 1)
            step[cid] = 1.5 / 255
        out[cid] = v
    return out, step


# ---------------------------------------------------------------- solve

class Solution:
    """Per-texel layer coverage, kept compactly: a clean state per texel, and for a
    soft texel a nearby clean state plus one layer partly on top. mask(i) builds
    one layer's mask."""

    def __init__(self, shape, on, label, soft_idx, soft_s, soft_i, soft_t, soft_j=None, soft_tj=None):
        self.shape, self.on = shape, on          # on: (states, leaves) bool
        self.label = label.astype(np.int32)      # (H*W,) clean state index, -1 where soft
        self.soft_idx, self.soft_s, self.soft_i, self.soft_t = soft_idx, soft_s, soft_i, soft_t
        self.soft_j = soft_j if soft_j is not None else np.full(len(soft_idx), -1)
        self.soft_tj = soft_tj if soft_tj is not None else np.zeros(len(soft_idx), np.float32)

    def _soft_values(self, i, sel):
        v = self.on[self.soft_s[sel], i].astype(np.float32)
        for layer, amount in ((self.soft_i[sel], self.soft_t[sel]), (self.soft_j[sel], self.soft_tj[sel])):
            part = layer == i      # a partial layer's amount replaces its on/off in the state
            v[part] = amount[part]
        return v

    def mask(self, i, stride=1):
        """Layer i's mask, full size or every stride-th texel (for previews)."""
        H, W = self.shape
        if stride > 1:
            lab = self.label.reshape(H, W)[::stride, ::stride]
            m = np.where(lab >= 0, self.on[np.maximum(lab, 0), i], 0).astype(np.float32)
            y, x = self.soft_idx // W, self.soft_idx % W
            keep = (y % stride == 0) & (x % stride == 0)
            m[y[keep] // stride, x[keep] // stride] = self._soft_values(i, keep)
            return m
        m = np.zeros(self.label.shape, np.float32)
        pure = self.label >= 0
        m[pure] = self.on[self.label[pure], i]
        m[self.soft_idx] = self._soft_values(i, slice(None))
        return m.reshape(self.shape)


def composite(leaves, masks, defaults, channels):
    """PawPaint's composite of leaves with masks (H, W) -> {channel: array}."""
    out = {}
    shape = next(m.shape for m in masks if m is not None)
    for ch in channels:
        C = np.broadcast_to(np.asarray(defaults[ch], np.float32), shape + (len(defaults[ch]),)).copy()
        for leaf, m in zip(leaves, masks):
            if ch not in leaf.values or m is None:
                continue
            a = (m * leaf.ops[ch])[..., None]
            C = C + (_blend(effective_mode(leaf, ch), C, leaf.values[ch].astype(np.float32)) - C) * a
        out[ch] = C
    return out


class _Problem:
    """The target texels as distinct values, and states' composites in the same units."""

    def __init__(self, leaves, tgt, step):
        self.leaves, self.channels = leaves, sorted(tgt)
        self.H, self.W = next(iter(tgt.values())).shape[:2]
        self.widths = [tgt[c].shape[2] for c in self.channels]
        F = np.concatenate([tgt[c].reshape(-1, w) for c, w in zip(self.channels, self.widths)], axis=1)
        self.tol = np.concatenate([[step[c]] * w for c, w in zip(self.channels, self.widths)]).astype(np.float32)
        q = np.round(F / (self.tol / 1.5)).astype(np.uint16)
        key = np.ascontiguousarray(q).view(np.dtype((np.void, q.shape[1] * 2))).ravel()
        _, first, inv, self.counts = np.unique(key, return_index=True, return_inverse=True, return_counts=True)
        self.inv = inv.ravel()
        self.U = F[first]
        # Defaults (what's under every layer): the most common value of each channel.
        self.defaults, off = {}, 0
        for c, w in zip(self.channels, self.widths):
            col = np.ascontiguousarray(q[:, off:off + w])
            vals, idx, cnt = np.unique(col.view(np.dtype((np.void, w * 2))).ravel(),
                                       return_index=True, return_counts=True)
            self.defaults[c] = F[idx[cnt.argmax()], off:off + w]
            off += w
        self.slices, off = {}, 0
        for c, w in zip(self.channels, self.widths):
            self.slices[c] = slice(off, off + w)
            off += w

    def values(self, onrows):
        """Composite of 0/1 states -> (rows, D)."""
        V = []
        for c in self.channels:
            C = np.broadcast_to(np.asarray(self.defaults[c], np.float64), (len(onrows), len(self.defaults[c]))).copy()
            for i, lf in enumerate(self.leaves):
                if c not in lf.values:
                    continue
                a = (onrows[:, i] * lf.ops[c])[:, None]
                C = C + (_blend(effective_mode(lf, c), C, lf.values[c]) - C) * a
            V.append(C)
        return np.concatenate(V, axis=1)

    def match(self, SV, scale):
        """For each distinct value, the states within scale * tolerance: (rows, states) pairs."""
        rows, cols = [], []
        tol = self.tol * scale
        for s0 in range(0, len(SV), 256):
            ok = (np.abs(self.U[:, None, :] - SV[None, s0:s0 + 256, :]) <= tol).all(2)
            r, c = np.nonzero(ok)
            rows.append(r)
            cols.append(c + s0)
        return np.concatenate(rows), np.concatenate(cols)


def _second_layer(prob, on, masked, soft_u, soft_inv, ss, si, st, serr, near_layer, py, px):
    """Where one partial layer doesn't explain a soft texel (a soft edge over another
    soft edge), add a second one. The composite is affine in each layer's mask, so
    both amounts are fitted by alternating exact 1-D fits. Updates st and serr in
    place; returns (second layer per soft texel or -1, its amount)."""
    sj = np.full(len(ss), -1)
    stj = np.zeros(len(ss), np.float32)
    bad = np.where(serr > 1.0)[0]
    if not len(bad) or len(masked) < 2:
        return sj, stj
    key = np.stack([soft_inv[bad], ss[bad], si[bad]], 1)
    combos, cinv = np.unique(key, axis=0, return_inverse=True)
    cinv = cinv.ravel()
    t0 = np.bincount(cinv, weights=st[bad]) / np.bincount(cinv)
    # The second layer may be one that's fully on in the base state: it then goes partial.
    J = np.array(masked)
    rep_c = np.repeat(np.arange(len(combos)), len(J))
    rep_j = np.tile(J, len(combos))
    keep = rep_j != combos[rep_c, 2]
    rep_c, rep_j = rep_c[keep], rep_j[keep]
    e2 = np.full(len(rep_c), np.inf)
    ti_all = np.zeros(len(rep_c))
    tj_all = np.zeros(len(rep_c))
    for c0 in range(0, len(rep_c), 100000):
        c, j = rep_c[c0:c0 + 100000], rep_j[c0:c0 + 100000]
        X = prob.U[soft_u[combos[c, 0]]].astype(np.float64)
        base = on[combos[c, 1]].astype(np.float64)
        rows = np.arange(len(c))
        i = combos[c, 2]

        def vals(a, b):
            r = base.copy()
            r[rows, i] = a
            r[rows, j] = b
            return prob.values(r)

        w2 = 1.0 / prob.tol.astype(np.float64) ** 2

        def fit(A, B):
            D = B - A
            return np.clip(((X - A) * D * w2).sum(1) / ((D * D * w2).sum(1) + 1e-12), 0, 1)
        ti, tj = t0[c].copy(), np.zeros(len(c))
        for _ in range(3):
            tj = fit(vals(ti, 0.0), vals(ti, 1.0))
            ti = fit(vals(0.0, tj), vals(1.0, tj))
        e2[c0:c0 + len(c)] = (np.abs(vals(ti, tj) - X) / prob.tol).max(1)
        ti_all[c0:c0 + len(c)], tj_all[c0:c0 + len(c)] = ti, tj
    order = np.lexsort((e2, rep_c))
    starts = np.searchsorted(rep_c[order], np.arange(len(combos) + 1))
    tex_order = np.argsort(cinv, kind="stable")
    tstart = np.searchsorted(cinv[tex_order], np.arange(len(combos) + 1))
    for c in range(len(combos)):
        rows = bad[tex_order[tstart[c]:tstart[c + 1]]]
        ks = order[starts[c]:starts[c + 1]]
        for k in (ks[e2[ks] <= e2[ks[0]] + MARGIN] if len(ks) else ks):
            if not len(rows):
                break
            better = e2[k] < serr[rows] - 0.5
            ok = better & near_layer[rep_j[k]][py[rows], px[rows]]
            r = rows[ok]
            sj[r], stj[r], st[r], serr[r] = rep_j[k], tj_all[k], ti_all[k], e2[k]
            rows = rows[~ok]
        if len(rows) and len(ks):  # nothing fitting known nearby (a wide gradient): the best fit, if better
            k = ks[0]
            r = rows[e2[k] < serr[rows] - 0.5]
            sj[r], stj[r], st[r], serr[r] = rep_j[k], tj_all[k], ti_all[k], e2[k]
    return sj, stj


def _fit_values(prob, on, label_u):
    """Fit each Multiply/Screen layer's PawPaint value to the texels where it's fully
    on and nothing covers it. PawPaint mixes sRGB values where Painter mixed linear
    ones, so a converted colour is off by a step or two; a fitted one isn't."""
    leaves = prob.leaves
    used = label_u >= 0
    for i, lf in enumerate(leaves):
        for c, v in lf.values.items():
            mode = effective_mode(lf, c)
            if mode not in ("multiply", "screen") or c not in prob.slices:
                continue
            states = np.unique(label_u[used])
            states = states[on[states, i]]
            above = [j for j in range(i + 1, len(leaves)) if c in leaves[j].values]
            if above:
                states = states[~on[states][:, above].any(1)]
            if not len(states):
                continue
            below_on = on[states].copy()
            below_on[:, i] = False
            below = prob.values(below_on)[:, prob.slices[c]]
            w = np.array([prob.counts[label_u == s].sum() for s in states], np.float64)[:, None]
            final = np.zeros_like(below)
            for k, s in enumerate(states):
                final[k] = np.average(prob.U[label_u == s][:, prob.slices[c]], axis=0,
                                      weights=prob.counts[label_u == s])
            if mode == "multiply":
                fit = (w * final * below).sum(0) / np.maximum((w * below * below).sum(0), 1e-12)
            else:
                fit = 1 - (w * (1 - final) * (1 - below)).sum(0) / np.maximum((w * (1 - below) ** 2).sum(0), 1e-12)
            lf.values[c] = np.clip(fit, 0, 1)


def solve(leaves, tgt, step, priors=None, log=None):
    """Masks for leaves that reproduce tgt. priors: {leaf index: float map (any
    size) of where Painter's own selections put the layer}. Returns (Solution, stats)."""
    prob = _Problem(leaves, tgt, step)
    H, W, n = prob.H, prob.W, len(leaves)
    if log:
        log("  %d texels, %d distinct values" % (prob.H * prob.W, len(prob.U)))
    forced = np.array([not lf.masked for lf in leaves])
    masked = [i for i in range(n) if leaves[i].masked]
    # Clean states: sets of fully-on layers. A layer that only sets albedo leaves the
    # roughness of the one under it showing, so states can need many layers: every
    # subset when the stack is small, else as many layers per state as the budget allows.
    kmax, total = 0, 0
    while kmax < len(masked):
        more = _ncr(len(masked), kmax + 1)
        if total + more > STATE_BUDGET and kmax >= STATE_LAYERS:
            break
        total += more
        kmax += 1
    states = []
    for k in range(kmax + 1):
        for combo in itertools.combinations(masked, k):
            row = forced.copy()
            row[list(combo)] = True
            states.append(row)
    on = np.array(states)
    size = on[:, masked].sum(1) if masked else np.zeros(len(on), int)
    # A state is only ever picked if no state with fewer layers gives the same value.
    SV0 = prob.values(on)
    qk = np.round(SV0 / (prob.tol / 1.5)).astype(np.int32)
    _, grp = np.unique(np.ascontiguousarray(qk).view(np.dtype((np.void, qk.shape[1] * 4))).ravel(),
                       return_inverse=True)
    grp = grp.ravel()
    gmin = np.full(grp.max() + 1, 1 << 30)
    np.minimum.at(gmin, grp, size)
    keep = size == gmin[grp]
    on, size = on[keep], size[keep]
    if log:
        log("  %d candidate states (up to %d masked layers on)" % (len(on), kmax))

    def clean(scale):
        """Per distinct value: its fewest-layer matching states, as sorted (rows, states)."""
        SV = prob.values(on).astype(np.float32)
        mr, mc = prob.match(SV, scale)
        best = np.full(len(prob.U), 1 << 30)
        np.minimum.at(best, mr, size[mc])
        keep = size[mc] == best[mr]
        mr, mc = mr[keep], mc[keep]
        order = np.argsort(mr, kind="stable")
        return mr[order], mc[order], SV

    # A loose first pass finds where Multiply/Screen layers are fully on, to fit their values.
    mr, mc, _ = clean(2.5)
    first = np.full(len(prob.U), -1)
    first[mr] = mc            # any one of the matches will do for fitting
    _fit_values(prob, on, first)
    mr, mc, SV = clean(1.0)
    starts = np.searchsorted(mr, np.arange(len(prob.U) + 1))
    nmatch = starts[1:] - starts[:-1]
    label_u = np.full(len(prob.U), -1)
    label_u[nmatch == 1] = mc[starts[:-1][nmatch == 1]]
    # A value covering a large area is a clean state even when PawPaint can't hit it
    # exactly (it multiplies sRGB values, Painter linear ones: dark colours drift by a
    # few steps). Soft edges spread over many rare values instead.
    common = np.where((nmatch == 0) & (prob.counts >= max(64, prob.H * prob.W // 20000)))[0]
    if len(common):
        X = prob.U[common]
        err = np.stack([(np.abs(X - SV[s]) / prob.tol).max(1) for s in range(len(SV))], 1) * 1.5
        best = err.argmin(1)
        ok = err[np.arange(len(common)), best] <= LOOSE_STEPS
        label_u[common[ok]] = best[ok]
    label = label_u[prob.inv]

    # Several fewest-layer states can tie (layers of the same colour): Painter's own
    # polygon-fill selections decide, texel by texel. Equal scores: the lowest layers.
    ambiguous = np.where(nmatch > 1)[0]
    if len(ambiguous):
        texel_order = np.argsort(prob.inv, kind="stable")
        tstart = np.searchsorted(prob.inv[texel_order], np.arange(len(prob.U) + 1))
        for u in ambiguous:
            cand = mc[starts[u]:starts[u + 1]]
            tex = texel_order[tstart[u]:tstart[u + 1]]
            if priors:
                ys, xs = tex // W, tex % W
                score = np.zeros((len(cand), len(tex)), np.float32)
                for j, s in enumerate(cand):
                    for i in np.where(on[s] & ~forced)[0]:
                        p = priors.get(i)
                        if p is not None:
                            score[j] += p[ys * p.shape[0] // H, xs * p.shape[1] // W]
                label[tex] = cand[np.argmax(score, axis=0)]
            else:
                label[tex] = cand[0]
    pure = label >= 0
    if log:
        log("  clean states explain %.1f%% of texels" % (100.0 * pure.mean()))

    # Soft texels: a clean state found nearby, plus one more layer partly on top of it.
    # Nearby: within ~1/40 of the texture (6 cells of a 256 grid), never under 6 texels.
    G, R = min(256, H, W), 6
    lab2 = label.reshape(H, W)
    used = np.unique(label[pure])
    near_state = {s: _dilate(_block_any(lab2 == s, G), R) for s in used}
    near_layer = {}
    for i in masked:
        g = np.zeros((G, G), bool)
        for s in used:
            if on[s, i]:
                g |= near_state[s]
        p = priors.get(i) if priors else None
        if p is not None:
            g |= _dilate(_block_any(p > 0.5, G) if p.shape[0] >= G else
                         np.kron(p > 0.5, np.ones((G // p.shape[0], G // p.shape[1]), bool)), R)
        near_layer[i] = g
    # A layer that is never fully on and has no selection of its own (a soft paint
    # stroke) goes wherever the other layers of its folder are.
    for i in masked:
        if not near_layer[i].any():
            sib = [j for j in masked if j != i and leaves[j].folder is leaves[i].folder]
            for j in sib:
                near_layer[i] |= near_layer[j]
            if not near_layer[i].any():
                near_layer[i][:] = True
    pairs_s, pairs_i = [], []
    for s in used:
        for i in masked:
            if not on[s, i]:
                pairs_s.append(s)
                pairs_i.append(i)
    pairs_s, pairs_i = np.array(pairs_s, int), np.array(pairs_i, int)
    soft = np.where(~pure)[0]
    if not len(pairs_s) or not len(soft):  # nothing can be partly on: soft texels get the base state
        sol = Solution((H, W), on, label, soft, np.zeros(len(soft), int), np.full(len(soft), -1),
                       np.zeros(len(soft), np.float32))
        return sol, {"texels": H * W, "clean": float(pure.mean()), "within_one_step": float(pure.mean()),
                     "states": int(len(on)), "defaults": prob.defaults}
    top_on = on[pairs_s].copy()
    top_on[np.arange(len(pairs_i)), pairs_i] = True
    A = SV[pairs_s].astype(np.float64)
    D = prob.values(top_on) - A
    w2 = 1.0 / prob.tol.astype(np.float64) ** 2     # each channel counts in its own steps
    DD = (D * D * w2).sum(1) + 1e-12
    soft_u, soft_inv = np.unique(prob.inv[soft], return_inverse=True)
    ss = np.zeros(len(soft), int)
    si = np.zeros(len(soft), int)
    st = np.zeros(len(soft), np.float32)
    serr = np.full(len(soft), np.inf, np.float32)
    py, px = (soft // W) * G // H, (soft % W) * G // W
    rows_order = np.argsort(soft_inv, kind="stable")
    rstart = np.searchsorted(soft_inv[rows_order], np.arange(len(soft_u) + 1))
    K = min(24, len(pairs_s))
    for c0 in range(0, len(soft_u), 64):
        X = prob.U[soft_u[c0:c0 + 64]].astype(np.float64)
        t = np.clip(((X[:, None, :] - A[None]) * D[None] * w2).sum(2) / DD[None], 0, 1)
        err = (np.abs(A[None] + t[..., None] * D[None] - X[:, None, :]) / prob.tol).max(2)
        top = np.argpartition(err, K - 1, axis=1)[:, :K]
        for r in range(len(X)):
            j = c0 + r
            o = top[r][np.argsort(err[r, top[r]])]
            rows = rows_order[rstart[j]:rstart[j + 1]]
            # Being nearby only decides between good fits; it never makes a worse fit win.
            for p in o[err[r, o] <= err[r, o[0]] + MARGIN]:
                if not len(rows):
                    break
                ok = near_state[pairs_s[p]][py[rows], px[rows]] & near_layer[pairs_i[p]][py[rows], px[rows]]
                rr = rows[ok]
                ss[rr], si[rr], st[rr], serr[rr] = pairs_s[p], pairs_i[p], t[r, p], err[r, p]
                rows = rows[~ok]
            if len(rows):  # nothing fitting is known nearby (a wide gradient): the best fit
                p = o[0]
                ss[rows], si[rows], st[rows], serr[rows] = pairs_s[p], pairs_i[p], t[r, p], err[r, p]
    sj, stj = _second_layer(prob, on, masked, soft_u, soft_inv, ss, si, st, serr, near_layer, py, px)
    sol = Solution((H, W), on, label, soft, ss, si, st, sj, stj)
    within = (pure.sum() + (serr <= 1.0).sum()) / float(H * W)
    stats = {"texels": H * W, "clean": float(pure.mean()), "within_one_step": float(within),
             "states": int(len(on)), "defaults": prob.defaults}
    if log:
        log("  soft edges: %.1f%% of texels within one step as a clean state plus a partial layer" %
            (100.0 * (serr <= 1.0).sum() / float(H * W)))
    return sol, stats


class Rebuilt:
    """One texture set's Painter stack rebuilt: the tree, and a mask per layer."""

    def __init__(self, root, leaves, notes):
        self.root, self.leaves, self.notes = root, leaves, notes
        self.active = []           # enabled layers with fill values: the ones solved for
        self.solution = None
        self.stats = {}
        self.fixed = {}            # leaf -> bool mask from Painter's polygon fills (switched-off layers)
        self.size = None           # (width, height) of the masks

    def mask(self, leaf, stride=1):
        """float32 (H, W) mask for a layer (every stride-th texel), or None when it
        covers everything."""
        if leaf in self.fixed:
            return self.fixed[leaf][::stride, ::stride].astype(np.float32)
        if not leaf.masked or self.solution is None or leaf not in self.active:
            return None if not leaf.masked else np.zeros(self.size[::-1], np.float32)[::stride, ::stride]
        return self.solution.mask(self.active.index(leaf), stride)


def rebuild(sp, blobs, log=None, progress=None):
    """Rebuild every texture set of an SppProject: {material name: Rebuilt}.
    blobs: the texture-cache datasets ({path: bytes})."""
    from .select import Geometry
    geom = None
    if sp.meshes:
        try:
            geom = Geometry(sp)
        except Exception as e:  # pragma: no cover - a mesh the selection replay can't use
            if log:
                log("  polygon fills can't be replayed (%s); same-coloured layers may swap" % e)
    out = {}
    for mi, mat in enumerate(sp.materials):
        if progress:
            progress(mi, len(sp.materials), mat.name)
        root, leaves, notes = build_stack(mat)
        rb = Rebuilt(root, leaves, notes)
        out[mat.name] = rb
        tgt, step = targets(mat, blobs)
        if not tgt:
            rb.notes.append("no cached result to rebuild the layers from (open and save the project in Painter)")
            continue
        h, w = next(iter(tgt.values())).shape[:2]
        rb.size = (w, h)
        rb.active = [lf for lf in leaves if lf.enabled and lf.values]
        if not rb.active:
            rb.notes.append("no layer here is a plain fill, so there is nothing to rebuild")
            continue
        priors = {}
        if geom is not None:
            for lf in leaves:
                sel = geom.selection(lf.obj.get("maskActions"), mi)
                f = lf.folder
                while (sel is None or not len(sel)) and f is not None and f.name is not None:
                    sel = geom.selection(f.obj.get("maskActions"), mi)
                    f = f.parent
                if sel is None or not len(sel):
                    continue
                if lf in rb.active:
                    priors[rb.active.index(lf)] = geom.raster(sel, 1024, 1024).astype(np.float32)
                elif lf.masked and lf.values:
                    # A switched-off layer leaves no trace in the result: its polygon fills are all there is.
                    rb.fixed[lf] = geom.raster(sel, w, h)
        if log:
            log("Rebuilding %s: %d layers" % (mat.name, len(rb.active)))
        rb.solution, rb.stats = solve(rb.active, tgt, step, priors, log=log)
        rb.stats.update(_accuracy(rb, tgt, step))
        base = _base_leaf(rb, root, step)
        if base is not None:
            root.children.insert(0, base)
            rb.notes.append("'%s' (bottom) holds Painter's value under every layer for %s, which no layer "
                            "of the stack covers and PawPaint would otherwise start differently"
                            % (BASE_NAME, ", ".join(sorted(base.values))))
        if log:
            log("  %s: rebuilt layers match Painter's result to within one step on %.1f%% of texels, "
                "within four on %.1f%%" % (mat.name, 100 * rb.stats["within1"], 100 * rb.stats["within4"]))
    return out


def _base_leaf(rb, root, step):
    """A bottom, unmasked fill with the solve's base value (what's under every layer)
    for channels no unmasked layer covers, where PawPaint would start elsewhere."""
    values = {}
    for ch, d in rb.stats.get("defaults", {}).items():
        covered = any(not lf.masked and ch in lf.values and lf.modes.get(ch) == "normal"
                      and lf.ops.get(ch, 0) >= 1 for lf in rb.active)
        if covered:
            continue
        start = PAWPAINT_START.get(ch, (0.0,) if CHANNEL_KINDS.get(ch, "scalar") == "scalar"
                                   and ch not in ("albedo", "roughness") else None)
        d = np.asarray(d, np.float64)
        if start is not None and len(start) == len(d) and np.abs(d - start).max() <= step.get(ch, 1.5 / 255):
            continue
        values[ch] = d
    if not values:
        return None
    obj = Obj("DataLayerColor")
    obj.update(label=BASE_NAME, enabled=True)
    leaf = RLeaf(BASE_NAME, obj, root)
    leaf.synthetic = True
    for ch, d in values.items():
        leaf.values[ch] = d
        leaf.modes[ch] = "normal"
        leaf.ops[ch] = leaf.own_ops[ch] = 1.0
    leaf.notes.append("not a Painter layer: Painter's value under the whole stack")
    return leaf


def _accuracy(rb, tgt, step, stride=4):
    """Share of texels (sampled) where the rebuilt layers composite to Painter's
    result within 1 and 4 quantization steps, over all solved channels."""
    shape = np.empty(rb.size[::-1], bool)[::stride, ::stride].shape
    masks = [m[::stride, ::stride] if m is not None else np.ones(shape, np.float32)
             for m in (rb.mask(lf) for lf in rb.active)]
    comp = composite(rb.active, masks, rb.stats["defaults"], sorted(tgt))
    worst = None
    for ch in tgt:
        e = np.abs(comp[ch] - tgt[ch][::stride, ::stride]).max(-1) / (step[ch] / 1.5)
        worst = e if worst is None else np.maximum(worst, e)
    return {"within1": float((worst <= 1.01).mean()), "within4": float((worst <= 4.01).mean())}


def _ncr(n, k):
    from math import comb
    return comb(n, k)


def _block_any(mask, g):
    """(H, W) bool -> (g, g): whether any texel of each block is set."""
    H, W = mask.shape
    ys = np.arange(g + 1) * H // g
    xs = np.arange(g + 1) * W // g
    rows = np.logical_or.reduceat(mask, ys[:-1], axis=0)
    return np.logical_or.reduceat(rows, xs[:-1], axis=1)


def _dilate(grid, r):
    out = grid.copy()
    for _ in range(r):
        g = out.copy()
        g[1:] |= out[:-1]
        g[:-1] |= out[1:]
        g[:, 1:] |= out[:, :-1]
        g[:, :-1] |= out[:, 1:]
        out = g
    return out
