"""PawBridge main window: model view, layer tree, visibility toggles, export."""

import os
import traceback

import numpy as np
from PySide6 import QtCore, QtGui, QtWidgets

from . import bundle, mesh
from .composite import Previewer, to_uint8
from .psdstack import Project, common_prefix_strip, match_material
from .viewer3d import Viewer3D

PRETTY_BLEND = {"pass_through": "Pass Through", "linear_dodge": "Linear Dodge (Add)"}
CHANNEL_LABELS = {"albedo": "Base Color", "roughness": "Roughness", "metallic": "Metallic",
                  "normal": "Normal", "height": "Height", "emission": "Emissive"}
VIEW_MODES = ["Composite", "Selected layer", "Selected layer alpha", "Selected layer mask"]
COL_NAME, COL_ALPHA, COL_MASK, COL_BLEND, COL_OPACITY = range(5)
THUMB = 36


def checker(h, w, size=8):
    yy, xx = np.mgrid[0:h, 0:w]
    c = ((yy // size + xx // size) % 2).astype(np.float32)
    return (0.55 + 0.25 * c)[..., None].repeat(3, axis=2)


def over_checker(rgba):
    a = rgba[..., 3:4]
    return rgba[..., :3] * a + checker(*rgba.shape[:2]) * (1 - a)


def to_qimage(arr):
    arr = np.ascontiguousarray(arr)
    h, w = arr.shape[:2]
    if arr.ndim == 2:
        return QtGui.QImage(arr.data, w, h, w, QtGui.QImage.Format_Grayscale8).copy()
    c = arr.shape[2]
    fmt = QtGui.QImage.Format_RGBA8888 if c == 4 else QtGui.QImage.Format_RGB888
    return QtGui.QImage(arr.data, w, h, w * c, fmt).copy()


def thumb_of(img, size=THUMB):
    h, w = img.shape[:2]
    step = max(1, max(h, w) // size)
    return img[::step, ::step]


class TextureView(QtWidgets.QGraphicsView):
    def __init__(self):
        super().__init__()
        self.setScene(QtWidgets.QGraphicsScene(self))
        self.item = QtWidgets.QGraphicsPixmapItem()
        self.item.setTransformationMode(QtCore.Qt.SmoothTransformation)
        self.scene().addItem(self.item)
        self.setDragMode(QtWidgets.QGraphicsView.ScrollHandDrag)
        self.setBackgroundBrush(QtGui.QColor(40, 42, 46))
        self._fitted = False

    def set_image(self, arr):
        self.item.setPixmap(QtGui.QPixmap.fromImage(to_qimage(arr)))
        self.scene().setSceneRect(self.item.boundingRect())
        if not self._fitted:
            self.fitInView(self.item, QtCore.Qt.KeepAspectRatio)
            self._fitted = True

    def wheelEvent(self, e):
        f = 1.15 ** (e.angleDelta().y() / 120.0)
        self.scale(f, f)

    def mouseDoubleClickEvent(self, e):
        self.fitInView(self.item, QtCore.Qt.KeepAspectRatio)


class MainWindow(QtWidgets.QMainWindow):
    def __init__(self):
        super().__init__()
        self.setWindowTitle("PawBridge - Substance PSD to PawPaint")
        self.resize(1400, 860)
        self.project = None
        self.model = None
        self.previewers = {}
        self.nodes = {}
        self.selected = None
        self._comp_cache = {}
        self._refresh_timer = QtCore.QTimer(self, singleShot=True, interval=30)
        self._refresh_timer.timeout.connect(self.refresh)

        # Toolbar
        tb = self.addToolBar("Main")
        tb.setMovable(False)
        tb.addAction("Open .spp...", self.open_spp)
        tb.addAction("Open PSD folder...", self.open_psds)
        tb.addAction("Open model...", self.open_model)
        tb.addSeparator()
        tb.addWidget(QtWidgets.QLabel(" Texture set "))
        self.set_combo = QtWidgets.QComboBox(minimumWidth=140)
        self.set_combo.currentTextChanged.connect(self.on_set_changed)
        tb.addWidget(self.set_combo)
        tb.addWidget(QtWidgets.QLabel(" Channel "))
        self.chan_combo = QtWidgets.QComboBox(minimumWidth=110)
        self.chan_combo.currentIndexChanged.connect(self.on_channel_changed)
        tb.addWidget(self.chan_combo)
        tb.addWidget(QtWidgets.QLabel(" 2D view "))
        self.view_combo = QtWidgets.QComboBox()
        self.view_combo.addItems(VIEW_MODES)
        self.view_combo.currentIndexChanged.connect(lambda _: self.update_2d())
        tb.addWidget(self.view_combo)
        self.lit_check = QtWidgets.QCheckBox("Lighting", checked=True)
        self.lit_check.toggled.connect(lambda on: self.viewer.set_lit(on))
        tb.addWidget(self.lit_check)
        tb.addSeparator()
        self.hidden_check = QtWidgets.QCheckBox("Export hidden layers", checked=True)
        self.hidden_check.setToolTip("On: hidden layers are exported switched off. Off: they're left out.")
        tb.addWidget(self.hidden_check)
        tb.addWidget(QtWidgets.QLabel(" Normals "))
        self.normal_combo = QtWidgets.QComboBox()
        self.normal_combo.addItems(["Auto", "OpenGL", "DirectX"])
        tb.addWidget(self.normal_combo)
        tb.addAction("Export PawPaint bundle...", self.export)

        # Center: 3D and 2D tabs
        self.viewer = Viewer3D()
        self.viewer.status.connect(self.log)
        self.tex_view = TextureView()
        self.tabs = QtWidgets.QTabWidget()
        self.tabs.addTab(self.viewer, "3D model")
        self.tabs.addTab(self.tex_view, "2D texture")
        self.setCentralWidget(self.tabs)

        # Layers dock
        self.tree = QtWidgets.QTreeWidget()
        self.tree.setHeaderLabels(["Layer", "Alpha", "Mask", "Blend", "Opacity"])
        self.tree.setIconSize(QtCore.QSize(THUMB, THUMB))
        self.tree.setUniformRowHeights(True)
        self.tree.header().setSectionResizeMode(COL_NAME, QtWidgets.QHeaderView.Stretch)
        self.tree.header().setStretchLastSection(False)
        for c in (COL_ALPHA, COL_MASK):
            self.tree.header().setSectionResizeMode(c, QtWidgets.QHeaderView.Fixed)
            self.tree.setColumnWidth(c, THUMB + 30 if c == COL_MASK else THUMB + 12)
        for c in (COL_BLEND, COL_OPACITY):
            self.tree.header().setSectionResizeMode(c, QtWidgets.QHeaderView.ResizeToContents)
        self.tree.setStyleSheet(
            "QTreeView::indicator { width: 13px; height: 13px; border: 1px solid #9a9ca3;"
            " border-radius: 2px; background: #1d1f23; }"
            "QTreeView::indicator:checked { background: #d6783c; border-color: #f0a070; }")
        self.tree.itemChanged.connect(self.on_item_changed)
        self.tree.currentItemChanged.connect(self.on_select)
        dock = QtWidgets.QDockWidget("Layers  (tick = visible, Mask tick = mask on)")
        dock.setObjectName("layers")
        dock.setFeatures(QtWidgets.QDockWidget.DockWidgetMovable)
        box = QtWidgets.QWidget()
        lay = QtWidgets.QVBoxLayout(box)
        lay.setContentsMargins(4, 4, 4, 4)
        lay.addWidget(self.tree)
        row = QtWidgets.QHBoxLayout()
        for label, fn in (("Show all", lambda: self.set_all(True)), ("Hide all", lambda: self.set_all(False)),
                          ("Reset to PSD", self.reset_visibility)):
            b = QtWidgets.QPushButton(label)
            b.clicked.connect(fn)
            row.addWidget(b)
        lay.addLayout(row)
        dock.setWidget(box)
        dock.setMinimumWidth(560)
        self.addDockWidget(QtCore.Qt.LeftDockWidgetArea, dock)

        # Log dock
        self.log_box = QtWidgets.QPlainTextEdit(readOnly=True)
        self.log_box.setMaximumBlockCount(5000)
        ldock = QtWidgets.QDockWidget("Log")
        ldock.setObjectName("log")
        ldock.setWidget(self.log_box)
        ldock.setFeatures(QtWidgets.QDockWidget.DockWidgetMovable)
        self.addDockWidget(QtCore.Qt.BottomDockWidgetArea, ldock)
        self.resizeDocks([ldock], [130], QtCore.Qt.Vertical)

        self.statusBar().showMessage("Open a folder of Painter PSD exports, and a model (OBJ/GLB).")
        self.log("PawBridge ready. In Painter: File > Export Textures, file type PSD.")

    # ---------------------------------------------------------------- utils
    def log(self, msg):
        self.log_box.appendPlainText(str(msg))

    @property
    def ts(self):
        if not self.project:
            return None
        return self.project.sets.get(self.set_combo.currentText())

    @property
    def channel(self):
        return self.chan_combo.currentData()

    def busy(self, text, n):
        dlg = QtWidgets.QProgressDialog(text, None, 0, max(1, n), self)
        dlg.setWindowModality(QtCore.Qt.WindowModal)
        dlg.setMinimumDuration(300)
        return dlg

    # ---------------------------------------------------------------- loading
    def open_psds(self, folder=None):
        if not folder:
            folder = QtWidgets.QFileDialog.getExistingDirectory(self, "Folder with Painter PSD exports")
            if not folder:
                return
        dlg = self.busy("Reading PSDs...", 1)

        def progress(i, n, name):
            dlg.setMaximum(n)
            dlg.setValue(i)
            dlg.setLabelText("Reading " + name)
            QtWidgets.QApplication.processEvents()
        try:
            proj = Project.from_folder(folder, progress)
        except Exception as e:
            dlg.close()
            self.error("Couldn't read the folder", e)
            return
        dlg.close()
        for w in proj.warnings:
            self.log("warning: " + w)
        if not proj.sets:
            QtWidgets.QMessageBox.warning(self, "PawBridge", "No Painter PSD exports found in\n" + folder +
                                          "\n\nExpected names like Robot_Body_BaseColor.psd")
            return
        self.project = proj
        self.previewers = {name: Previewer(ts) for name, ts in proj.sets.items()}
        self._comp_cache = {}
        for name, ts in sorted(proj.sets.items()):
            self.log("%s: %dx%d, channels %s, %d layers, tiles %s" % (
                name, ts.size[0], ts.size[1], ", ".join(ts.channels), len(ts.nodes()), ts.tiles))
        self.set_combo.blockSignals(True)
        self.set_combo.clear()
        self.set_combo.addItems(sorted(proj.sets))
        self.set_combo.blockSignals(False)
        self.on_set_changed(self.set_combo.currentText())
        self.statusBar().showMessage("Loaded %d texture set(s) from %s" % (len(proj.sets), folder))

    def open_spp(self, path=None):
        if not path:
            path, _ = QtWidgets.QFileDialog.getOpenFileName(self, "Substance Painter project", "",
                                                            "Painter projects (*.spp);;All files (*)")
            if not path:
                return
        from .psdstack import project_from_spp
        dlg = self.busy("Reading .spp...", 2)
        QtWidgets.QApplication.processEvents()
        try:
            proj = project_from_spp(path)
        except Exception as e:
            dlg.close()
            self.error("Couldn't read the .spp", e)
            return
        dlg.close()
        self._install_project(proj, path)
        try:
            self.model = mesh.from_spp(proj.spp)
            self.viewer.set_model(self.model)
            self.log("mesh: %d triangles, %d parts" % (self.model.triangles, len(self.model.parts)))
        except Exception as e:
            self.log("warning: %s" % e)
        for ts in proj.sets.values():
            self.log("%s: Painter layers (not converted, listed for reference):" % ts.name)
            for n in ts.nodes():
                if n.parent is not None and n.parent.name and n.parent.name.startswith("Painter layers") \
                        or (n.parent is not None and n.parent.parent is not None and n.note):
                    if n.note and n.name != "Painter result (exact)":
                        self.log("    %s%s: %s" % ("  " * (n.path().count("/") - 1), n.name, n.note))
        self.update_3d()

    def _install_project(self, proj, source):
        for w in proj.warnings:
            self.log("warning: " + w)
        self.project = proj
        self.previewers = {name: Previewer(ts) for name, ts in proj.sets.items()}
        self._comp_cache = {}
        for name, ts in sorted(proj.sets.items()):
            self.log("%s: %dx%d, channels %s" % (name, ts.size[0], ts.size[1], ", ".join(ts.channels)))
        self.set_combo.blockSignals(True)
        self.set_combo.clear()
        self.set_combo.addItems(sorted(proj.sets))
        self.set_combo.blockSignals(False)
        self.on_set_changed(self.set_combo.currentText())
        self.statusBar().showMessage("Loaded %d texture set(s) from %s" % (len(proj.sets), source))

    def open_model(self, path=None):
        if not path:
            path, _ = QtWidgets.QFileDialog.getOpenFileName(
                self, "Model", "", "Models (*.obj *.glb *.gltf *.ply *.stl *.dae *.fbx);;All files (*)")
            if not path:
                return
        try:
            self.model = mesh.load(path)
        except Exception as e:
            self.error("Couldn't load the model", e)
            return
        self.viewer.set_model(self.model)
        self.log("model %s: %d triangles, materials: %s" % (
            os.path.basename(path), self.model.triangles, ", ".join(self.model.materials)))
        if any(p.uvs is None for p in self.model.parts):
            self.log("warning: part of the model has no UVs, so it shows without texture")
        self.update_3d()

    def error(self, title, e):
        self.log("error: %s: %s\n%s" % (title, e, traceback.format_exc()))
        QtWidgets.QMessageBox.critical(self, "PawBridge", "%s:\n%s" % (title, e))

    # ---------------------------------------------------------------- tree
    def on_set_changed(self, name):
        ts = self.ts
        if ts is None:
            return
        cur = self.channel
        self.chan_combo.blockSignals(True)
        self.chan_combo.clear()
        for ch in ts.channels:
            self.chan_combo.addItem(CHANNEL_LABELS.get(ch, ch), ch)
        i = self.chan_combo.findData(cur)
        self.chan_combo.setCurrentIndex(i if i >= 0 else 0)
        self.chan_combo.blockSignals(False)
        self.build_tree()
        self.refresh()

    def on_channel_changed(self, _):
        self.build_tree()
        self.refresh()

    def build_tree(self):
        ts, ch = self.ts, self.channel
        self.tree.blockSignals(True)
        self.tree.clear()
        self.nodes = {}
        if ts is None:
            self.tree.blockSignals(False)
            return
        pv = self.previewers[ts.name]
        folder_icon = self.style().standardIcon(QtWidgets.QStyle.SP_DirIcon)

        def add(parent_item, node):
            item = QtWidgets.QTreeWidgetItem(parent_item)
            item.setText(COL_NAME, node.name)
            item.setData(COL_NAME, QtCore.Qt.UserRole, node.uid)
            item.setFlags(item.flags() | QtCore.Qt.ItemIsUserCheckable)
            item.setCheckState(COL_NAME, QtCore.Qt.Checked if node.user_visible else QtCore.Qt.Unchecked)
            self.nodes[node.uid] = node
            if node.note:
                item.setToolTip(COL_NAME, node.note)
            if node.is_group:
                item.setIcon(COL_NAME, folder_icon)
                f = item.font(COL_NAME)
                f.setBold(True)
                item.setFont(COL_NAME, f)
            else:
                rgba = pv.layer_rgba(node, ch)
                if rgba is None and node.note:
                    item.setText(COL_NAME, node.name + "  - " + node.note[:60])
                    item.setForeground(COL_NAME, QtGui.QBrush(QtGui.QColor(130, 130, 130)))
                elif rgba is None:
                    item.setText(COL_NAME, node.name + "  (no %s)" % CHANNEL_LABELS.get(ch, ch))
                    item.setForeground(COL_NAME, QtGui.QBrush(QtGui.QColor(130, 130, 130)))
                else:
                    t = thumb_of(rgba)
                    item.setIcon(COL_NAME, QtGui.QIcon(QtGui.QPixmap.fromImage(to_qimage(to_uint8(over_checker(t))))))
                    item.setIcon(COL_ALPHA, QtGui.QIcon(QtGui.QPixmap.fromImage(to_qimage(to_uint8(t[..., 3])))))
                    item.setToolTip(COL_ALPHA, "Layer alpha (white = painted)")
            if node.has_mask():
                m = pv.layer_mask(node)
                item.setIcon(COL_MASK, QtGui.QIcon(QtGui.QPixmap.fromImage(to_qimage(to_uint8(thumb_of(m))))))
                item.setCheckState(COL_MASK, QtCore.Qt.Checked if node.mask_enabled else QtCore.Qt.Unchecked)
                item.setToolTip(COL_MASK, "Layer mask (tick to use it)")
            mode = node.blend.get(ch, node.blend.get(node.primary_channel(), "normal"))
            item.setText(COL_BLEND, PRETTY_BLEND.get(mode, mode.replace("_", " ").title()))
            if mode not in bundle.BLEND_TO_PAWPAINT:
                item.setForeground(COL_BLEND, QtGui.QBrush(QtGui.QColor(220, 140, 60)))
                item.setToolTip(COL_BLEND, "PawPaint has no such blend mode; exported as Normal")
            op = node.opacity.get(ch, node.opacity.get(node.primary_channel(), 1.0))
            item.setText(COL_OPACITY, "%d%%" % round(op * 100))
            for c in reversed(node.children):  # top layer first, like Painter
                add(item, c)
            return item

        for n in reversed(ts.root.children):
            add(self.tree, n)
        self.tree.expandAll()
        self.tree.blockSignals(False)

    def node_of(self, item):
        if item is None:
            return None
        return self.nodes.get(item.data(COL_NAME, QtCore.Qt.UserRole))

    def on_item_changed(self, item, col):
        node = self.node_of(item)
        if node is None:
            return
        if col == COL_NAME:
            node.user_visible = item.checkState(COL_NAME) == QtCore.Qt.Checked
        elif col == COL_MASK and node.has_mask():
            node.mask_enabled = item.checkState(COL_MASK) == QtCore.Qt.Checked
        else:
            return
        self._comp_cache = {k: v for k, v in self._comp_cache.items() if k[0] != self.ts.name}
        self._refresh_timer.start()

    def on_select(self, item, _prev):
        self.selected = self.node_of(item)
        if self.view_combo.currentIndex() == 0 and self.selected is not None and not self.selected.is_group:
            self.view_combo.setCurrentIndex(1)
            self.tabs.setCurrentWidget(self.tex_view)
        self.update_2d()

    def set_all(self, on):
        if self.ts is None:
            return
        for n in self.ts.nodes():
            n.user_visible = on
        self._comp_cache = {}
        self.build_tree()
        self.refresh()

    def reset_visibility(self):
        if self.ts is None:
            return
        for n in self.ts.nodes():
            n.user_visible = n.visible
            n.mask_enabled = not n.mask_disabled_in_psd
        self._comp_cache = {}
        self.build_tree()
        self.refresh()

    def set_visible_by_name(self, name, on):
        """Used by --hide on the command line and by tests."""
        hits = 0
        for ts in (self.project.sets.values() if self.project else []):
            for n in ts.nodes():
                if n.name == name:
                    n.user_visible = on
                    hits += 1
        self._comp_cache = {}
        self.build_tree()
        self.refresh()
        return hits

    # ---------------------------------------------------------------- views
    def composite(self, set_name, ch):
        key = (set_name, ch)
        if key not in self._comp_cache:
            ts = self.project.sets[set_name]
            if ch not in ts.kinds:
                return None
            self._comp_cache[key] = to_uint8(self.previewers[set_name].composite(ch))
        return self._comp_cache[key]

    def refresh(self):
        self.update_2d()
        self.update_3d()

    def update_2d(self):
        ts, ch = self.ts, self.channel
        if ts is None or ch is None:
            return
        mode = self.view_combo.currentIndex()
        node = self.selected
        pv = self.previewers[ts.name]
        img = None
        if mode == 0 or node is None:
            img = self.composite(ts.name, ch)
        elif mode == 1:
            rgba = pv.layer_rgba(node, ch) if not node.is_group else None
            img = to_uint8(over_checker(rgba)) if rgba is not None else None
        elif mode == 2:
            rgba = pv.layer_rgba(node, ch) if not node.is_group else None
            img = to_uint8(rgba[..., 3]) if rgba is not None else None
        elif mode == 3:
            m = pv.layer_mask(node) if node.has_mask() else None
            img = to_uint8(m) if m is not None else None
        if img is None:
            img = np.full((pv.ph, pv.pw, 3), 45, np.uint8)
            self.statusBar().showMessage("Nothing to show for '%s' in %s" % (
                node.name if node else "", CHANNEL_LABELS.get(ch, ch)))
        self.tex_view.set_image(img)

    def material_map(self):
        """model material -> texture set name."""
        if not self.project or not self.model:
            return {}
        sets = sorted(self.project.sets)
        out = {}
        for mat in self.model.materials:
            for s in sets:
                if match_material(s, [mat]):
                    out[mat] = s
        if not out and len(sets) == 1:
            out = {mat: sets[0] for mat in self.model.materials}
        return out

    def update_3d(self):
        if not self.project or not self.model:
            return
        ch = self.channel
        tex = {}
        for mat, s in self.material_map().items():
            img = self.composite(s, ch)
            if img is None:
                img = self.composite(s, "albedo")
            if img is not None:
                tex[mat] = img
        unmatched = [m for m in self.model.materials if m not in tex]
        if unmatched:
            self.statusBar().showMessage("No texture set for material(s): " + ", ".join(unmatched))
        self.viewer.set_textures(tex)

    # ---------------------------------------------------------------- export
    def export(self, out_dir=None):
        if not self.project:
            QtWidgets.QMessageBox.information(self, "PawBridge", "Open a PSD folder first.")
            return
        if not out_dir:
            out_dir = QtWidgets.QFileDialog.getExistingDirectory(self, "Write PawPaint bundle to")
            if not out_dir:
                return
        names = {}
        if getattr(self.project, "spp", None):
            names = {s: s for s in self.project.sets}
        elif self.model:
            for mat, s in self.material_map().items():
                names.setdefault(s, mat)
        stripped = common_prefix_strip(self.project.sets)
        for s in self.project.sets:
            names.setdefault(s, stripped[s])
        conv = {0: None, 1: "opengl", 2: "directx"}[self.normal_combo.currentIndex()]
        dlg = self.busy("Exporting...", 1)

        def progress(i, n, name):
            dlg.setMaximum(n)
            dlg.setValue(i)
            dlg.setLabelText("Layer %d of %d: %s" % (i, n, name))
            QtWidgets.QApplication.processEvents()
        try:
            bundle.export_project(self.project, out_dir, names, not self.hidden_check.isChecked(),
                                  conv, self.log, progress)
        except Exception as e:
            dlg.close()
            self.error("Export failed", e)
            return
        dlg.close()
        self.statusBar().showMessage("Exported to " + out_dir)
        return out_dir
