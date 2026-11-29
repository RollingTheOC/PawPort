"""Drives the PawBridge window without a screen (Qt's offscreen platform).

    python3 tests/test_gui.py

Checks the welcome page, loading PSDs, a model and an .spp, that picking a
layer leaves the 3D tab alone, the export dialog's defaults and edits, an
export through the window, the result dialog, and installing the PawPaint plugin.
"""

import json
import os
import sys
import tempfile

os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")
HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(HERE, ".."))
sys.path.insert(0, HERE)

import make_fixtures as fx  # noqa: E402
from PySide6 import QtCore, QtWidgets  # noqa: E402


def main():
    tmp = tempfile.mkdtemp(prefix="pawbridge_gui_")
    os.environ["XDG_CONFIG_HOME"] = os.path.join(tmp, "config")  # keep QSettings out of the real config
    fx.main(tmp)
    app = QtWidgets.QApplication(sys.argv[:1])
    from pawbridge.viewer3d import configure_pyopengl
    configure_pyopengl(app.platformName())
    from pawbridge import gui

    win = gui.MainWindow()
    win.show()
    app.processEvents()
    assert win.center.currentWidget() is win.welcome
    assert not win.export_btn.isEnabled() and not win.layers_dock.isVisible()

    # PSD exports and a model
    win.open_psds(os.path.join(tmp, "psd"))
    win.open_model(os.path.join(tmp, "robot.glb"))
    app.processEvents()
    assert win.center.currentWidget() is win.tabs and win.layers_dock.isVisible()
    assert win.export_btn.isEnabled() and win.act_export.isEnabled()
    assert win.set_combo.count() == 2 and win.tree.topLevelItemCount() == 4
    assert win.material_map() == {"Body": "Robot_Body", "Head": "Robot_Head"}, win.material_map()

    # Picking (or ticking) a layer doesn't pull you out of the 3D view.
    win.tabs.setCurrentIndex(0)
    scratches = win.tree.findItems("Scratches", QtCore.Qt.MatchExactly | QtCore.Qt.MatchRecursive)[0]
    win.tree.setCurrentItem(scratches)
    scratches.setCheckState(gui.COL_NAME, QtCore.Qt.Unchecked)
    app.processEvents()
    assert win.tabs.currentIndex() == 0
    assert win.selected.name == "Scratches" and not win.selected.user_visible
    win.on_double_click(scratches, gui.COL_MASK)  # double-click shows it in 2D
    assert win.tabs.currentIndex() == 1 and win.view_combo.currentIndex() == 3
    scratches.setCheckState(gui.COL_NAME, QtCore.Qt.Checked)

    # Export dialog: names come from the model's materials; edits are used.
    out = os.path.join(tmp, "export_psd")
    dlg = gui.ExportDialog(win, win.project, win.default_names(), out, False)
    s = dlg.settings()
    assert s["names"] == {"Robot_Body": "Body", "Robot_Head": "Head"}, s["names"]
    assert s["only"] == ["Robot_Body", "Robot_Head"] and not s["skip_hidden"] and not s["write_model"]
    assert dlg.model_check.isHidden()  # no mesh to write for PSD exports
    dlg.table.item(1, 0).setCheckState(QtCore.Qt.Unchecked)  # leave Robot_Head out
    dlg.table.item(0, 1).setText("Hero Body")
    dlg.hidden_skip.setChecked(True)
    s = dlg.settings()
    assert s["only"] == ["Robot_Body"] and s["names"]["Robot_Body"] == "Hero Body" and s["skip_hidden"]
    assert win.run_export(s["out_dir"], s["names"], only=s["only"], skip_hidden=s["skip_hidden"],
                          show_result=False) == out
    index = json.load(open(os.path.join(out, "substance_export.json")))
    assert [(t["name"], t["bundle"]) for t in index["textureSets"]] == [("Hero Body", "Hero_Body")], index
    man = json.load(open(os.path.join(out, "Hero_Body", "manifest.json")))
    assert "Decal" not in [L["name"] for L in man["layers"]]  # hidden, left out
    report = [{"textureSet": "Robot_Body", "name": "Hero Body", "bundle": "Hero_Body",
               "layers": len(man["layers"]), "notes": man["substance"]["notes"]}]
    result = gui.ExportResultDialog(win, out, report, index)
    command = [w.text() for w in result.findChildren(QtWidgets.QLineEdit) if "SubstanceImport" in w.text()]
    assert command == ["SubstanceImport.import(%s)" % json.dumps(out)], command

    # .spp: the mesh comes with it, and model.obj names match the bundles.
    win.open_spp(os.path.join(tmp, "robot.spp"))
    app.processEvents()
    assert win.model_from_spp and sorted(win.project.sets) == ["Body", "Eye Glass", "Head"]
    # each mesh shows its own texture set, though the scene lists its materials in another order
    assert [p.material for p in win.model.parts] == ["Body", "Head", "Eye Glass"]
    assert win.material_map() == {"Body": "Body", "Head": "Head", "Eye Glass": "Eye Glass"}
    ref = win.tree.findItems("Rust", QtCore.Qt.MatchStartsWith | QtCore.Qt.MatchRecursive)
    assert ref and "rust.sbsar" in ref[0].text(gui.COL_NAME)
    dlg = gui.ExportDialog(win, win.project, win.default_names(), win.default_out_dir(), True)
    assert dlg.settings()["write_model"] and dlg.settings()["out_dir"].endswith("robot_pawpaint")
    out = os.path.join(tmp, "export_spp")
    assert win.export(out) == out
    index = json.load(open(os.path.join(out, "substance_export.json")))
    usemtl = [line.split(None, 1)[1] for line in open(os.path.join(out, "model.obj")).read().splitlines()
              if line.startswith("usemtl ")]
    assert sorted(t["name"] for t in index["textureSets"]) == sorted(usemtl) == ["Body", "Eye_Glass", "Head"]

    # Opening PSDs after an .spp drops the .spp's mesh.
    win.open_psds(os.path.join(tmp, "psd"))
    assert win.model is None and not win.model_from_spp

    # The PawPaint plugin ships with PawBridge: found in Steam libraries (a second library
    # listed in libraryfolders.vdf too), and installed over an older copy.
    from pawbridge import resources
    home = os.path.join(tmp, "home")
    steam = os.path.join(home, ".local", "share", "Steam")
    other = os.path.join(tmp, "games", "SteamLibrary")
    scripts = os.path.join(other, "steamapps", "common", "PawPaint", "scripts")
    os.makedirs(os.path.join(steam, "steamapps"))
    os.makedirs(scripts)
    with open(os.path.join(steam, "steamapps", "libraryfolders.vdf"), "w") as f:
        f.write('"libraryfolders"\n{\n\t"0"\n\t{\n\t\t"path"\t\t"%s"\n\t}\n\t"1"\n\t{\n'
                '\t\t"path"\t\t"%s"\n\t}\n}\n' % (steam, other))
    old_home = os.environ.get("HOME")
    os.environ["HOME"] = home
    try:
        assert resources.pawpaint_scripts_dirs() == [scripts], resources.pawpaint_scripts_dirs()
    finally:
        os.environ["HOME"] = old_home
    with open(os.path.join(scripts, "substance_import.lua"), "w") as f:
        f.write("-- an older copy")
    dst = win.install_plugin(scripts)
    assert dst == os.path.join(scripts, "substance_import.lua")
    assert open(dst).read() == open(resources.plugin_file()).read()
    assert resources.icon_file() and resources.icon_file().endswith("pawbridge.png")

    gl = "failed: " + win.gl_message.text() if win.view3d.currentWidget() is win.gl_message else "ok"
    print("3D view:", gl)
    win.close()
    print("ALL GUI TESTS PASSED (files in %s)" % tmp)


if __name__ == "__main__":
    main()
