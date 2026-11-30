"""Parser for Substance Painter's tagged binary documents (magic dd2f7c1b),
as found in .spp files (paint/document.bin and friends).

Painter has written two layouts (docs/SPP_FORMAT.md):
  format 0: every field carries its name and type byte, objects a null flag;
  format 1 (newer Painter): each class's field list (names and types) is written
            once, then referred to by index, and values follow without tags.
"""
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


# Format 1 fixed-size values: as format 0, but int64 and enums take 4 bytes
V1_FIXED = {t: struct.Struct(f) for t, f in FIXED.items()}
V1_FIXED.update({0x09: struct.Struct("<i"), 0x15: struct.Struct("<i"), 0x0c: struct.Struct("<Q")})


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
        if self.d[:4] != MAGIC:
            raise ValueError("not a Painter document")
        self.p = 4
        self.version = (self.u32(), self.u32())
        if self.version[0] == 0:
            return self.value(self.u8())
        if self.version[0] == 1:
            return self.v1_file()
        raise ValueError("unknown Painter document format %d (version %d)" % self.version)

    # --- format 1 ---------------------------------------------------------
    # Header after the version: u32 root type, u32 number of class schemas.
    # Object: u32 absolute end offset (0 = null), u32 schema index (0xFFFFFFFF:
    # a new schema follows, class name + u32 count + (name, u32 type) fields,
    # numbered in the order they appear), then each field's value, untagged.
    # A 0x13 list is u32 count + objects; a 0x11 list is u32 count, then (when
    # not empty) one schema for all items and each item's field values.
    # int64 (0x09) values shrank to 4 bytes; 0x16 is a 128-bit bit set (channel
    # masks, which were 0x0c u64 in format 0). Enums (0x15) haven't been seen in
    # format 1; they're read like 0x09, and the end offsets catch it if that's wrong.

    def v1_file(self):
        self.schemas = []
        root = self.u32()
        self.schema_count = self.u32()
        return self.v1_value(root)

    def v1_schema(self):
        i = self.u32()
        if i == 0xFFFFFFFF:
            cls = self.name()
            fields = [(self.name(), self.u32()) for _ in range(self.u32())]
            self.schemas.append((cls, fields))
            return self.schemas[-1]
        if i >= len(self.schemas):
            raise ValueError("schema %d used before it is defined, at %d" % (i, self.p - 4))
        return self.schemas[i]

    def v1_fields(self, schema):
        cls, fields = schema
        o = Obj(cls)
        value = self.v1_value
        for key, t in fields:
            o[key] = value(t)
        return o

    def v1_obj(self):
        end = self.u32()
        if end == 0:
            return None
        o = self.v1_fields(self.v1_schema())
        if self.p != end:
            self.warn("%s ended at %d, header says %d" % (o.cls, self.p, end))
            self.p = end
        return o

    def v1_value(self, t):
        s = V1_FIXED.get(t)
        if s is not None:
            v = s.unpack_from(self.d, self.p)
            self.p += s.size
            return v[0] if len(v) == 1 else v
        if t in (0x12, 0x14):
            return self.v1_obj()
        if t == 0x13:
            return [self.v1_obj() for _ in range(self.u32())]
        if t == 0x11:
            n = self.u32()
            if not n:
                return []
            schema = self.v1_schema()
            return [self.v1_fields(schema) for _ in range(n)]
        if t == 0x10:
            return self.name()
        if t == 0x16:
            v = int.from_bytes(self.d[self.p:self.p + 16], "little"); self.p += 16; return v
        raise Unknown("type 0x%02x at %d" % (t, self.p))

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
