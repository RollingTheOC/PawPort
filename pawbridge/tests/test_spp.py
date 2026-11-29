"""Checks the .spp reader on a real Painter file (not shipped with the repo).

    python3 tests/test_spp.py path/to/project.spp
"""
import os
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(HERE, ".."))

from pawbridge.spp import SppProject, open_container  # noqa: E402
from pawbridge.spp.sppdoc import MAGIC, Parser  # noqa: E402


def main(path):
    blobs = open_container(path)
    checked = 0
    for name, data in blobs.items():
        if data[:4] == MAGIC:
            p = Parser(data)
            p.parse_file()
            assert p.p == len(data) and not p.warnings, (name, p.p, len(data), p.warnings[:3])
            checked += 1
    print("tagged-binary files parsed with matching end offsets:", checked)
    sp = SppProject(path)
    assert sp.materials, "no materials"
    for m in sp.materials:
        print("material %s: %dx%d, %d top-level layers, cached %s" % (
            m.name, m.resolution[0], m.resolution[1], len(m.layers), sorted(m.cached)))
        for ch, img in m.cached.items():
            assert img.ndim == 3 and img.shape[2] == 4 and 0 <= img.min() and img.max() <= 1, ch
    print("meshes:", [(x.name, len(x.positions), len(x.faces)) for x in sp.meshes])
    assert all(x.uvs is not None and x.faces.max() < len(x.positions) for x in sp.meshes)
    for w in sp.warnings:
        print("warning:", w)
    print("SPP TEST PASSED")


if __name__ == "__main__":
    if len(sys.argv) < 2:
        print("usage: test_spp.py file.spp"); sys.exit(0)
    main(sys.argv[1])
