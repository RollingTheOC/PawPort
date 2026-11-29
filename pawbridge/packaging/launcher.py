"""Entry point for packaged builds: PyInstaller runs a script, not `python -m pawbridge`."""
import sys

from pawbridge.__main__ import main

if __name__ == "__main__":
    sys.exit(main() or 0)
