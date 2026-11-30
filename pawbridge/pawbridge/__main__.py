"""PawBridge: turn Substance 3D Painter layered PSD exports into PawPaint bundles.

  python3 -m pawbridge [--psd DIR] [--model FILE]          open the app
  python3 -m pawbridge --spp FILE.spp                      open a Painter project
  python3 -m pawbridge convert PSD_DIR|FILE.spp OUT_DIR    no window
"""

import argparse
import os
import sys


def convert(argv):
    from . import bundle
    from .psdstack import Project, common_prefix_strip
    p = argparse.ArgumentParser(prog="pawbridge convert")
    p.add_argument("psd_dir", help="folder of Painter PSD exports, or a .spp project file")
    p.add_argument("out_dir")
    p.add_argument("--skip-hidden", action="store_true", help="leave hidden layers out")
    p.add_argument("--hide", action="append", default=[], help="hide a layer by name (repeatable)")
    p.add_argument("--normal", choices=["opengl", "directx"], help="normal map convention")
    p.add_argument("--materials", help="TextureSet=Material,... names to use in PawPaint")
    p.add_argument("--no-model", action="store_true", help="for an .spp, don't write model.obj")
    p.add_argument("--flat", action="store_true",
                   help="for an .spp, export Painter's final result as one layer instead of rebuilding its layers")
    a = p.parse_args(argv)
    if a.psd_dir.lower().endswith(".spp"):
        if not os.path.isfile(a.psd_dir):
            p.error("no such file: " + a.psd_dir)
        from .psdstack import project_from_spp
        proj = project_from_spp(a.psd_dir, layers=not a.flat, log=print)
    elif os.path.isdir(a.psd_dir):
        proj = Project.from_folder(a.psd_dir)
    else:
        p.error("%s is neither a folder of PSD exports nor an .spp file" % a.psd_dir)
    for w in proj.warnings:
        print("warning:", w)
    if not proj.sets:
        return 1
    for ts in proj.sets.values():
        for n in ts.nodes():
            if n.name in a.hide:
                n.user_visible = False
    names = common_prefix_strip(proj.sets) if not getattr(proj, "spp", None) else {n: n for n in proj.sets}
    for pair in (a.materials or "").split(","):
        if "=" in pair:
            k, v = pair.split("=", 1)
            names[k.strip()] = v.strip()
    bundle.export_project(proj, a.out_dir, names, a.skip_hidden, a.normal, write_model=not a.no_model,
                          spp_layers=not a.flat)
    return 0


def gui(argv):
    p = argparse.ArgumentParser(prog="pawbridge")
    p.add_argument("--psd", help="folder of Painter PSD exports to open")
    p.add_argument("--spp", help="Substance Painter .spp project to open")
    p.add_argument("--model", help="model file to open (OBJ, GLB, glTF, PLY, STL)")
    p.add_argument("--hide", action="append", default=[], help="hide a layer by name at start")
    p.add_argument("--screenshot", help="save a screenshot of the window and quit (for testing)")
    p.add_argument("--tab", choices=["3d", "2d"], default="3d")
    a = p.parse_args(argv)

    # On Wayland, Qt's EGL path rejects some OpenGL setups ("Failed to create
    # context: 3009"). Prefer X11 via XWayland and fall back to Wayland.
    if os.environ.get("WAYLAND_DISPLAY") and os.environ.get("DISPLAY") \
            and "QT_QPA_PLATFORM" not in os.environ:
        os.environ["QT_QPA_PLATFORM"] = "xcb;wayland"

    from PySide6 import QtCore, QtGui, QtWidgets
    app = QtWidgets.QApplication(sys.argv[:1])
    app.setApplicationName("PawBridge")
    app.setOrganizationName("PawPort")
    app.setStyle("Fusion")
    from .resources import icon_file
    if icon_file():
        app.setWindowIcon(QtGui.QIcon(icon_file()))
    from .viewer3d import configure_pyopengl
    configure_pyopengl(app.platformName())  # before anything imports OpenGL
    pal = QtGui.QPalette()
    for role, c in ((QtGui.QPalette.Window, (45, 47, 52)), (QtGui.QPalette.WindowText, (225, 225, 225)),
                    (QtGui.QPalette.Base, (32, 34, 38)), (QtGui.QPalette.AlternateBase, (45, 47, 52)),
                    (QtGui.QPalette.Text, (225, 225, 225)), (QtGui.QPalette.Button, (55, 58, 64)),
                    (QtGui.QPalette.ButtonText, (225, 225, 225)), (QtGui.QPalette.Highlight, (214, 120, 60)),
                    (QtGui.QPalette.HighlightedText, (255, 255, 255)), (QtGui.QPalette.ToolTipBase, (32, 34, 38)),
                    (QtGui.QPalette.ToolTipText, (225, 225, 225))):
        pal.setColor(role, QtGui.QColor(*c))
    app.setPalette(pal)

    from .gui import MainWindow
    win = MainWindow()
    win.show()
    if a.psd:
        win.open_psds(a.psd)
    if a.spp:
        win.open_spp(a.spp)
    if a.model:
        win.open_model(a.model)
    for name in a.hide:
        win.set_visible_by_name(name, False)
    if a.tab == "2d":
        win.tabs.setCurrentIndex(1)
    if a.screenshot:
        def shoot():
            app.processEvents()
            img = win.grab()
            # QWidget.grab doesn't always include GL content; paint it in.
            if a.tab == "3d" and win.viewer.isVisible():
                gl = win.viewer.grabFramebuffer()
                painter = QtGui.QPainter(img)
                pos = win.viewer.mapTo(win, QtCore.QPoint(0, 0))
                painter.drawImage(QtCore.QRect(pos, win.viewer.size()), gl)
                painter.end()
            img.save(a.screenshot)
            app.quit()
        QtCore.QTimer.singleShot(1500, shoot)
    return app.exec()


def _attach_console():
    """A windowed Windows build starts without a console, so `PawBridge.exe convert`
    would print nothing. Write to the console it was started from, if any."""
    if sys.platform != "win32" or sys.stdout is not None:
        return
    import ctypes
    if ctypes.windll.kernel32.AttachConsole(-1):  # ATTACH_PARENT_PROCESS
        out = open("CONOUT$", "w", buffering=1, encoding="utf-8", errors="replace")
        sys.stdout = sys.stderr = out


def main():
    _attach_console()
    argv = sys.argv[1:]
    if argv and argv[0] == "convert":
        return convert(argv[1:])
    return gui(argv)


if __name__ == "__main__":
    sys.exit(main() or 0)
