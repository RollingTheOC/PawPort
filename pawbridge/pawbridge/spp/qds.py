"""Reader for Qt QDataStream-serialized QVariant values (Qt 5 type ids)."""
import struct


class Reader:
    def __init__(self, data, pos=0):
        self.d, self.p = data, pos

    def u8(self):
        v = self.d[self.p]; self.p += 1; return v

    def u32(self):
        v = struct.unpack_from(">I", self.d, self.p)[0]; self.p += 4; return v

    def i32(self):
        v = struct.unpack_from(">i", self.d, self.p)[0]; self.p += 4; return v

    def u64(self):
        v = struct.unpack_from(">Q", self.d, self.p)[0]; self.p += 8; return v

    def i64(self):
        v = struct.unpack_from(">q", self.d, self.p)[0]; self.p += 8; return v

    def f64(self):
        v = struct.unpack_from(">d", self.d, self.p)[0]; self.p += 8; return v

    def f32(self):
        v = struct.unpack_from(">f", self.d, self.p)[0]; self.p += 4; return v

    def qstring(self):
        n = self.u32()
        if n == 0xFFFFFFFF:
            return None
        s = self.d[self.p:self.p + n].decode("utf-16-be"); self.p += n
        return s

    def qbytes(self):
        n = self.u32()
        if n == 0xFFFFFFFF:
            return None
        b = bytes(self.d[self.p:self.p + n]); self.p += n
        return b

    def variant(self):
        t = self.u32()
        self.u8()  # is-null flag
        return self.value(t)

    def value(self, t):
        if t == 0: return None
        if t == 1: return bool(self.u8())
        if t == 2: return self.i32()
        if t == 3: return self.u32()
        if t == 4: return self.i64()
        if t == 5: return self.u64()
        if t == 6: return self.f64()
        if t == 38: return self.f32()
        if t == 8: return self.vmap()
        if t == 9: return [self.variant() for _ in range(self.u32())]
        if t == 10: return self.qstring()
        if t == 11: return [self.qstring() for _ in range(self.u32())]
        if t == 12: return self.qbytes()
        if t == 28: return self.vmap()  # QVariantHash
        raise ValueError("unknown QVariant type %d at %d" % (t, self.p))

    def vmap(self):
        return {self.qstring(): self.variant() for _ in range(self.u32())}


def short(v, n=80):
    if isinstance(v, bytes):
        return "<%d bytes %s>" % (len(v), v[:8].hex())
    if isinstance(v, dict):
        return {k: short(x) for k, x in v.items()}
    if isinstance(v, list):
        return [short(x) for x in v[:12]] + (["...%d" % len(v)] if len(v) > 12 else [])
    s = repr(v)
    return s if len(s) <= n else s[:n] + "..."
