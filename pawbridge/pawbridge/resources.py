"""Files that ship with PawBridge (the PawPaint importer plugin, the app icon),
found the same way from the source tree and from a packaged build (PyInstaller),
and installing the plugin into PawPaint."""

import os
import re
import shutil
import sys

PLUGIN_NAME = "substance_import.lua"


def _bundle_dir():
    """Where a PyInstaller build unpacked its data files, or None from source."""
    if getattr(sys, "frozen", False):
        return getattr(sys, "_MEIPASS", os.path.dirname(sys.executable))
    return None


def _first_file(paths):
    return next((os.path.normpath(p) for p in paths if p and os.path.isfile(p)), None)


def plugin_file():
    """PawPaint's importer for PawBridge bundles (substance_import.lua), or None."""
    pkg = os.path.dirname(os.path.abspath(__file__))
    b = _bundle_dir()
    return _first_file([b and os.path.join(b, "pawpaint", PLUGIN_NAME),
                        os.path.join(pkg, "..", "..", "pawpaint-plugin", "pawpaint", "scripts", PLUGIN_NAME)])


def icon_file():
    """The app icon (PNG), or None."""
    pkg = os.path.dirname(os.path.abspath(__file__))
    b = _bundle_dir()
    return _first_file([b and os.path.join(b, "pawbridge.png"),
                        os.path.join(pkg, "..", "packaging", "pawbridge.png")])


def _steam_roots():
    home = os.path.expanduser("~")
    if sys.platform == "win32":
        roots = []
        try:
            import winreg
            with winreg.OpenKey(winreg.HKEY_CURRENT_USER, r"Software\Valve\Steam") as k:
                roots.append(winreg.QueryValueEx(k, "SteamPath")[0])
        except OSError:
            pass
        for env in ("ProgramFiles(x86)", "ProgramFiles"):
            if os.environ.get(env):
                roots.append(os.path.join(os.environ[env], "Steam"))
        return roots
    if sys.platform == "darwin":
        return [os.path.join(home, "Library", "Application Support", "Steam")]
    return [os.path.join(home, ".local", "share", "Steam"), os.path.join(home, ".steam", "steam"),
            os.path.join(home, ".var", "app", "com.valvesoftware.Steam", ".local", "share", "Steam")]


def pawpaint_scripts_dirs():
    """PawPaint 'scripts' folders in the Steam libraries on this machine, most likely first."""
    libraries = []
    for root in _steam_roots():
        libraries.append(root)
        try:
            with open(os.path.join(root, "steamapps", "libraryfolders.vdf"), encoding="utf-8", errors="replace") as f:
                text = f.read()
        except OSError:
            continue
        libraries += [p.replace("\\\\", "\\") for p in re.findall(r'"path"\s+"([^"]+)"', text)]
    found, seen = [], set()
    for lib in libraries:
        d = os.path.join(lib, "steamapps", "common", "PawPaint", "scripts")
        real = os.path.normcase(os.path.realpath(d))
        if real not in seen and os.path.isdir(d):
            seen.add(real)
            found.append(d)
    return found


def install_plugin(scripts_dir):
    """Copy substance_import.lua into a PawPaint scripts folder (replacing an older
    copy). Returns the installed file's path."""
    src = plugin_file()
    if src is None:
        raise FileNotFoundError("this copy of PawBridge doesn't include %s" % PLUGIN_NAME)
    if not os.path.isdir(scripts_dir):
        raise FileNotFoundError("no such folder: %s" % scripts_dir)
    dst = os.path.join(scripts_dir, PLUGIN_NAME)
    if os.path.abspath(src) != os.path.abspath(dst):
        shutil.copyfile(src, dst)
    return dst
