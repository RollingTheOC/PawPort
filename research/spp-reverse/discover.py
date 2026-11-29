"""Run the parser, auto-guessing sizes of unknown fixed types, and report them."""
import os, sys
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import sppdoc
from struct import error as struct_error
from sppdoc import Parser, Unknown, context, guess_size

path = sys.argv[1]
d = open(path, "rb").read()
learned = {}
for attempt in range(60):
    p = Parser(d)
    try:
        p.parse_file()
        print("PARSED ALL", p.p, "of", len(d)); break
    except (struct_error, IndexError, UnicodeDecodeError) as e:
        cls, key, t, pos = p.last
        print("CRASH", e, "while reading %s.%s type 0x%02x at %d" % (cls, key, t, pos))
        print("   ", context(d, pos, 60, 80))
        break
    except Unknown as e:
        t = int(str(e).split()[1], 16)
        pos = p.p  # after the type byte
        size = guess_size(d, pos, getattr(p, "_remaining", 1))
        print("unknown 0x%02x at %d -> guess %s bytes; key context:" % (t, pos, size))
        print("   ", context(d, pos, 40, 48).replace("\\n", "\\n    "))
        if size is None:
            break
        learned[t] = size
        sppdoc.FIXED[t] = "<%ds" % size
print("learned:", {hex(k): v for k, v in learned.items()})
