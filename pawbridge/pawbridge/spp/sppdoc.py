"""Parser for Substance Painter's tagged binary documents (magic dd2f7c1b),
as found in .spp files (paint/document.bin and friends)."""
import struct

MAGIC = b"\xdd\x2f\x7c\x1b"


class Obj(dict):
    """A decoded Data* object: dict of fields plus its class name."""
    def __init__(self, cls):
        super().__init__()
        self.cls = cls

    def __repr__(self):
        return "<%s %d fields>" % (self.cls, len(self))


# type byte -> struct format (little endian); filled in while reverse engineering
FIXED = {
    0x06: "<2i",   # ivec2 (resolutionLog2)
    0x01: "<f",    # float
    0x02: "<2f",   # vec2
    0x03: "<3f",   # vec3
    0x04: "<4f",   # vec4 (assumed)
    0x05: "<i",    # int32
    0x0a: "<?",    # bool
    0x0b: "<I",    # uint32
    0x0d: "<9f",   # mat3
    0x0e: "<16f",  # mat4
    0x0f: "<Q",    # 64-bit flags / selection
    0x15: "<q",    # enum
}


class Unknown(Exception):
    pass


class Parser:
    def __init__(self, data, lenient=False):
        self.lenient = lenient
        self.unknown = {}
        self.warnings = []
        self.d = data
        self.p = 0
        self.types_seen = {}

    def u8(self):
        v = self.d[self.p]; self.p += 1; return v

    def u16(self):
        v = struct.unpack_from("<H", self.d, self.p)[0]; self.p += 2; return v

    def u32(self):
        v = struct.unpack_from("<I", self.d, self.p)[0]; self.p += 4; return v

    def name(self):
        n = self.u32()
        s = self.d[self.p:self.p + n].decode("utf-8", "replace"); self.p += n
        return s

    def parse_file(self):
        assert self.d[:4] == MAGIC, "not a Painter document"
        self.p = 4
        self.version = (self.u32(), self.u32())
        return self.value(self.u8())

    def obj(self):
        flag = self.u8()
        if flag == 0xFF:
            return None
        end = self.u32()  # absolute offset where this object ends
        cls = self.name()
        o = Obj(cls)
        n = self.u16()
        self._remaining = n
        for i in range(n):
            self._remaining = n - i - 1
            key = self.name()
            t = self.u8()
            self.types_seen.setdefault(t, key)
            self.last = (cls, key, t, self.p)
            try:
                o[key] = self.value(t)
            except Unknown as e:
                if not self.lenient:
                    raise
                self.unknown.setdefault(t, []).append((cls, key, self.p))
                self.p = end  # skip the rest of this object
                break
        if self.p != end:
            self.warn("%s ended at %d, header says %d" % (cls, self.p, end))
            self.p = end
        return o

    def warn(self, msg):
        self.warnings.append(msg)

    def value(self, t):
        d = self.d
        if t in (0x12, 0x14):
            return self.obj()
        if t in (0x11, 0x13):  # list/array: end offset, count, items each with own type byte
            end = self.u32(); n = self.u32()
            out = [self.value(self.u8()) for _ in range(n)]
            if self.p != end:
                self.warn("list ended at %d, header says %d" % (self.p, end))
                self.p = end
            return out
        if t == 0x10:
            return self.name()
        if t == 0x09:
            v = struct.unpack_from("<q", d, self.p)[0]; self.p += 8; return v
        if t == 0x0c:
            v = struct.unpack_from("<Q", d, self.p)[0]; self.p += 8; return v
        if t in FIXED:
            fmt = FIXED[t]
            v = struct.unpack_from(fmt, d, self.p); self.p += struct.calcsize(fmt)
            return v[0] if len(v) == 1 else tuple(v)
        raise Unknown("type 0x%02x at %d" % (t, self.p - 1))


def context(d, p, before=48, after=64):
    seg = d[max(0, p - before):p + after]
    return seg.hex(" ") + "\n" + "".join(chr(c) if 32 <= c < 127 else "." for c in seg)


import re as _re
_FIELD = _re.compile(rb"[A-Za-z_$][A-Za-z0-9_$]*")


def looks_like_field(d, p):
    if p + 5 > len(d):
        return False
    n = struct.unpack_from("<I", d, p)[0]
    if not 1 <= n <= 80:
        return False
    name = d[p + 4:p + 4 + n]
    return _FIELD.fullmatch(name) is not None


def guess_size(d, p, remaining):
    """Smallest payload size after which a field header (or object end) follows."""
    for size in (1, 2, 4, 8, 12, 16, 24, 32, 36, 48, 64, 128):
        q = p + size
        if remaining > 0 and looks_like_field(d, q):
            return size
    return None
