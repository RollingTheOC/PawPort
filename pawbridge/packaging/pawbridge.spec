# PyInstaller spec for PawBridge.
#
#   Linux:   a one-folder build (dist/PawBridge/), which build_appimage.sh wraps into an AppImage.
#   Windows: PAWBRIDGE_ONEFILE=1 gives a single windowed PawBridge.exe.
#
# Run it through build_appimage.sh or build_windows.sh, or by hand:
#   python -m PyInstaller --noconfirm pawbridge/packaging/pawbridge.spec
import os
import re
import sys

from PyInstaller.utils.hooks import collect_submodules

HERE = os.path.dirname(os.path.abspath(SPEC))  # noqa: F821 (defined by PyInstaller)
ROOT = os.path.dirname(HERE)                    # pawbridge/ (holds the pawbridge package)
REPO = os.path.dirname(ROOT)
ONEFILE = os.environ.get("PAWBRIDGE_ONEFILE") == "1"
WINDOWS = sys.platform == "win32"
WORK = os.path.abspath(workpath)                # noqa: F821
sys.path.insert(0, ROOT)                        # so collect_submodules finds the pawbridge package

datas = [
    # PawPaint's importer for the bundles; Help > Install PawPaint Plugin... copies it into PawPaint.
    (os.path.join(REPO, "pawpaint-plugin", "pawpaint", "scripts", "substance_import.lua"), "pawpaint"),
    (os.path.join(HERE, "pawbridge.png"), "."),
]

# PyOpenGL picks its windowing API at run time (viewer3d.configure_pyopengl): GLX or EGL on Linux.
hiddenimports = collect_submodules("pawbridge") + collect_submodules("OpenGL.platform")
if not WINDOWS:
    hiddenimports += collect_submodules("OpenGL.raw.EGL") + collect_submodules("OpenGL.raw.GLX")

icon = None
if WINDOWS:
    from PIL import Image
    os.makedirs(WORK, exist_ok=True)
    icon = os.path.join(WORK, "pawbridge.ico")
    Image.open(os.path.join(HERE, "pawbridge.png")).save(
        icon, sizes=[(16, 16), (24, 24), (32, 32), (48, 48), (64, 64), (128, 128), (256, 256)])

a = Analysis(  # noqa: F821
    [os.path.join(HERE, "launcher.py")],
    pathex=[ROOT],
    datas=datas,
    hiddenimports=hiddenimports,
    excludes=["tkinter", "matplotlib", "IPython", "scipy", "pandas", "pytest"],
    noarchive=False,
)

# PyOpenGL ships GLUT/GLE DLLs (some built against the old MSVCR100 runtime); PawBridge uses neither.
def _not_glut(entry):
    return "OpenGL/DLLS" not in entry[0].replace("\\", "/")


a.binaries = [b for b in a.binaries if _not_glut(b)]
a.datas = [d for d in a.datas if _not_glut(d)]

if not WINDOWS:
    # Libraries every Linux desktop has, and which must match the system's own: the GPU
    # driver stack (an older bundled libstdc++ or libdrm breaks Mesa and NVIDIA drivers),
    # X11/Wayland, fontconfig and GLib (the system's GTK and portal plugins load the newer
    # ones). Qt's xcb helpers (libxcb-cursor and friends) stay bundled: many systems lack them.
    HOST = re.compile(r"^lib(GL|EGL|GLX|GLdispatch|OpenGL|GLESv2|drm|gbm|glapi|vulkan|stdc\+\+|gcc_s|"
                      r"X11|xcb|wayland-client|wayland-cursor|wayland-egl|wayland-server|fontconfig|freetype|"
                      r"glib-2\.0|gobject-2\.0|gio-2\.0|gmodule-2\.0|gthread-2\.0|dbus-1)\.so")
    a.binaries = [b for b in a.binaries if not HOST.match(os.path.basename(b[0]))]

pyz = PYZ(a.pure)  # noqa: F821

if ONEFILE:
    exe = EXE(  # noqa: F821
        pyz, a.scripts, a.binaries, a.datas, [],
        name="PawBridge",
        console=False,
        icon=icon,
        upx=False,
    )
else:
    exe = EXE(  # noqa: F821
        pyz, a.scripts, [],
        exclude_binaries=True,
        name="PawBridge",
        console=not WINDOWS,
        icon=icon,
        upx=False,
    )
    coll = COLLECT(exe, a.binaries, a.datas, name="PawBridge", upx=False)  # noqa: F821
