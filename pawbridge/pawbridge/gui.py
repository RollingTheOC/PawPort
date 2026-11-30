"""PawBridge main window: open a Painter project or PSD exports, look at the
model and the layer stack, choose what to keep, and export PawPaint bundles."""

import json
import os
import traceback

import numpy as np
from PySide6 import QtCore, QtGui, QtWidgets

from . import __version__, bundle, mesh
from .composite import Previewer, to_uint8
from .psdstack import Project, common_prefix_strip, match_material
from .viewer3d import Viewer3D

PRETTY_BLEND = {"pass_through": "Pass Through", "linear_dodge": "Linear Dodge (Add)"}
CHANNEL_LABELS = {"albedo": "Base Color", "roughness": "Roughness", "metallic": "Metallic",
                  "normal": "Normal", "height": "Height", "emission": "Emissive"}
VIEW_MODES = ["Composite", "Selected layer", "Selected layer alpha", "Selected layer mask"]
COL_NAME, COL_ALPHA, COL_MASK, COL_BLEND, COL_OPACITY = range(5)
THUMB = 36
ACCENT = "#d6783c"
MODEL_EXTS = mesh.SUPPORTED + (".fbx",)  # FBX gets a clear "convert it" message
STYLE = """
QPushButton#primary { background: %(a)s; color: white; border: 1px solid #f0a070; border-radius: 3px;
                      padding: 4px 14px; font-weight: 600; }
QPushButton#primary:hover { background: #e48a50; }
QPushButton#primary:disabled { background: #5a4a40; color: #a09890; border-color: #6a5a50; }
QPushButton#big { font-size: 12pt; padding: 14px 22px; min-width: 250px; text-align: left; }
QLabel#title { font-size: 26pt; font-weight: 600; }
QLabel#hint { color: #9a9ca3; }
QFrame#bar { background: #33363c; border-bottom: 1px solid #25272b; }
""" % {"a": ACCENT}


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


def lua_string(s):
    """A Lua string literal (JSON escapes are valid Lua as long as non-ASCII stays as UTF-8)."""
    return json.dumps(s, ensure_ascii=False)


def hint(text):
    label = QtWidgets.QLabel(text)
    label.setObjectName("hint")
    return label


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
        pixmap = QtGui.QPixmap.fromImage(to_qimage(arr))
        if pixmap.size() != self.item.pixmap().size():
            self._fitted = False  # another texture size: fit it again
        self.item.setPixmap(pixmap)
        self.scene().setSceneRect(self.item.boundingRect())
        if not self._fitted and self.isVisible():
            self.fit()
            self._fitted = True

    def showEvent(self, e):
        super().showEvent(e)
        if not self._fitted:  # an image arrived while the tab was hidden
            self._fitted = True
            QtCore.QTimer.singleShot(0, self.fit)

    def fit(self):
        self.fitInView(self.item, QtCore.Qt.KeepAspectRatio)

    def wheelEvent(self, e):
        f = 1.15 ** (e.angleDelta().y() / 120.0)
        self.scale(f, f)

    def mouseDoubleClickEvent(self, e):
        self.fit()


class WelcomePage(QtWidgets.QWidget):
    """What the window shows before anything is open."""

    def __init__(self, open_spp, open_psds):
        super().__init__()
        lay = QtWidgets.QVBoxLayout(self)
        lay.addStretch(2)
        title = QtWidgets.QLabel("PawBridge")
        title.setObjectName("title")
        lay.addWidget(title, 0, QtCore.Qt.AlignHCenter)
        lay.addWidget(QtWidgets.QLabel("Bring Substance 3D Painter work into PawPaint."), 0, QtCore.Qt.AlignHCenter)
        lay.addSpacing(26)
        row = QtWidgets.QHBoxLayout()
        row.addStretch(1)
        for text, fn in (("Open a Painter project (.spp)\nPainter's final textures and the mesh,"
                          "\nread straight from the file", open_spp),
                         ("Open a folder of PSD exports\nEvery layer as its own PawPaint layer"
                          "\n(File > Export Textures, PSD, in Painter)", open_psds)):
            b = QtWidgets.QPushButton(text)
            b.setObjectName("big")
            b.clicked.connect(lambda _=False, f=fn: f())
            row.addWidget(b)
            row.addSpacing(12)
        row.addStretch(1)
        lay.addLayout(row)
        lay.addSpacing(18)
        lay.addWidget(hint("You can also drop a .spp file, a PSD folder or a model (OBJ, GLB) on this window."),
                      0, QtCore.Qt.AlignHCenter)
        lay.addStretch(3)


class ExportDialog(QtWidgets.QDialog):
    """Where to write the bundles, under which PawPaint material names, and how."""

    def __init__(self, parent, project, names, out_dir, has_mesh):
        super().__init__(parent)
        self.setWindowTitle("Export to PawPaint")
        self.project = project
        self.sets = sorted(project.sets)
        self.resize(760, min(720, 330 + 30 * len(self.sets)))
        is_spp = getattr(project, "spp", None) is not None
        lay = QtWidgets.QVBoxLayout(self)

        lay.addWidget(QtWidgets.QLabel("<b>Output folder</b>"))
        row = QtWidgets.QHBoxLayout()
        self.out_edit = QtWidgets.QLineEdit(out_dir)
        browse = QtWidgets.QPushButton("Browse...")
        browse.clicked.connect(self.browse)
        row.addWidget(self.out_edit, 1)
        row.addWidget(browse)
        lay.addLayout(row)

        lay.addSpacing(8)
        lay.addWidget(QtWidgets.QLabel("<b>Texture sets</b>"))
        self.table = QtWidgets.QTableWidget(len(self.sets), 4)
        self.table.setHorizontalHeaderLabels(["Texture set", "PawPaint material", "Size", "Layers"])
        self.table.verticalHeader().setVisible(False)
        self.table.setSelectionMode(QtWidgets.QAbstractItemView.NoSelection)
        self.table.setEditTriggers(QtWidgets.QAbstractItemView.AllEditTriggers)
        head = self.table.horizontalHeader()
        head.setSectionResizeMode(0, QtWidgets.QHeaderView.Stretch)
        head.setSectionResizeMode(1, QtWidgets.QHeaderView.Stretch)
        head.setSectionResizeMode(2, QtWidgets.QHeaderView.ResizeToContents)
        head.setSectionResizeMode(3, QtWidgets.QHeaderView.ResizeToContents)
        fixed = QtCore.Qt.ItemIsEnabled
        for r, s in enumerate(self.sets):
            ts = project.sets[s]
            it = QtWidgets.QTableWidgetItem(s)
            it.setFlags(fixed | QtCore.Qt.ItemIsUserCheckable)
            it.setCheckState(QtCore.Qt.Checked)
            it.setToolTip("Untick to leave this texture set out")
            self.table.setItem(r, 0, it)
            name = QtWidgets.QTableWidgetItem(names.get(s, s))
            name.setToolTip("The PawPaint material this texture set is imported into. Double-click to change it.")
            self.table.setItem(r, 1, name)
            size = "%d x %d" % tuple(ts.size)
            if len(ts.tiles) > 1:
                size += ", %d UDIM tiles" % len(ts.tiles)
            leaves = sum(1 for n in ts.nodes() if not n.is_group and not n.reference)
            for c, text in ((2, size), (3, str(leaves))):
                item = QtWidgets.QTableWidgetItem(text)
                item.setFlags(fixed)
                self.table.setItem(r, c, item)
        self.table.setMinimumHeight(min(300, 34 + 30 * len(self.sets)))
        lay.addWidget(self.table, 1)
        if is_spp:
            lay.addWidget(hint("Each texture set is imported into the PawPaint material with this name. "
                               "model.obj uses the same names, so they match when you open it in PawPaint."))
        else:
            lay.addWidget(hint("Each texture set is imported into the PawPaint material with this name, so "
                               "use the material names of the model you'll open in PawPaint."))

        lay.addSpacing(8)
        opts = QtWidgets.QFormLayout()
        hidden = QtWidgets.QWidget()
        hl = QtWidgets.QVBoxLayout(hidden)
        hl.setContentsMargins(0, 0, 0, 0)
        self.hidden_off = QtWidgets.QRadioButton("Export them switched off (turn them on in PawPaint)")
        self.hidden_skip = QtWidgets.QRadioButton("Leave them out")
        self.hidden_off.setChecked(True)
        hl.addWidget(self.hidden_off)
        hl.addWidget(self.hidden_skip)
        opts.addRow("Hidden layers:", hidden)
        self.normal_combo = QtWidgets.QComboBox()
        self.normal_combo.addItems(["Auto (from the file names)", "OpenGL", "DirectX"])
        has_normal = any("normal" in project.sets[s].kinds for s in self.sets)
        self.normal_combo.setEnabled(has_normal)
        if not has_normal:
            self.normal_combo.setToolTip("No texture set has a normal map")
        opts.addRow("Normal maps:", self.normal_combo)
        self.model_check = QtWidgets.QCheckBox("Write model.obj (the mesh from the .spp, to open in PawPaint)", self)
        self.model_check.setChecked(has_mesh)
        self.model_check.setVisible(has_mesh)
        if has_mesh:
            opts.addRow("Model:", self.model_check)
        self.layers_combo = QtWidgets.QComboBox(self)
        rebuilt = [ts for ts in (project.sets[s] for s in self.sets) if getattr(ts, "rebuild", None) is not None]
        self.layers_combo.addItems(["Painter's layers, rebuilt (each with its own mask)",
                                    "Painter's final result only (one layer per texture set)"])
        self.layers_combo.setToolTip("Rebuilt layers keep Painter's names, folders, colours and blend modes; "
                                     "their masks are worked out from Painter's final result. The final result "
                                     "is exact but flat.")
        self.layers_combo.setVisible(bool(rebuilt))
        if rebuilt:
            opts.addRow("Layers:", self.layers_combo)
        lay.addLayout(opts)

        buttons = QtWidgets.QDialogButtonBox(QtWidgets.QDialogButtonBox.Ok | QtWidgets.QDialogButtonBox.Cancel)
        ok = buttons.button(QtWidgets.QDialogButtonBox.Ok)
        ok.setText("Export")
        ok.setObjectName("primary")
        buttons.accepted.connect(self.accept)
        buttons.rejected.connect(self.reject)
        lay.addWidget(buttons)

    def browse(self):
        start = self.out_edit.text().strip() or os.path.expanduser("~")
        d = QtWidgets.QFileDialog.getExistingDirectory(self, "Write the PawPaint bundle to", start)
        if d:
            self.out_edit.setText(d)

    def accept(self):
        s = self.settings()
        problem = None
        if not s["out_dir"]:
            problem = "Choose an output folder."
        elif os.path.exists(s["out_dir"]) and not os.path.isdir(s["out_dir"]):
            problem = "%s is a file, not a folder." % s["out_dir"]
        elif not s["only"]:
            problem = "Tick at least one texture set."
        elif any(not s["names"][t] for t in s["only"]):
            problem = "Give every ticked texture set a PawPaint material name."
        if problem:
            QtWidgets.QMessageBox.warning(self, "Export to PawPaint", problem)
            return
        super().accept()

    def settings(self):
        only, names = [], {}
        for r, s in enumerate(self.sets):
            names[s] = self.table.item(r, 1).text().strip()
            if self.table.item(r, 0).checkState() == QtCore.Qt.Checked:
                only.append(s)
        return {"out_dir": os.path.expanduser(self.out_edit.text().strip()), "only": only, "names": names,
                "skip_hidden": self.hidden_skip.isChecked(),
                "normal": {0: None, 1: "opengl", 2: "directx"}[self.normal_combo.currentIndex()],
                "write_model": self.model_check.isChecked(),
                "spp_layers": self.layers_combo.currentIndex() == 0}


class ExportResultDialog(QtWidgets.QDialog):
    """What was written, anything worth knowing, and how to import it in PawPaint."""

    def __init__(self, parent, out_dir, report, index):
        super().__init__(parent)
        self.setWindowTitle("Exported to PawPaint")
        self.resize(680, 480)
        lay = QtWidgets.QVBoxLayout(self)
        written = [r for r in report if r["layers"]]
        lay.addWidget(QtWidgets.QLabel("<b>Wrote %d texture set(s) to:</b>" % len(written)))
        row = QtWidgets.QHBoxLayout()
        path = QtWidgets.QLineEdit(out_dir)
        path.setReadOnly(True)
        path.setCursorPosition(0)
        row.addWidget(path, 1)
        for text, fn in (("Copy path", lambda: self.copy(out_dir)),
                         ("Open folder", lambda: QtGui.QDesktopServices.openUrl(QtCore.QUrl.fromLocalFile(out_dir)))):
            b = QtWidgets.QPushButton(text)
            b.clicked.connect(fn)
            row.addWidget(b)
        lay.addLayout(row)

        lines, notes = [], []
        for r in report:
            if r["layers"]:
                lines.append("%s  \u2192  material \u201c%s\u201d: %d layer(s)%s" % (
                    r["textureSet"], r["name"], r["layers"],
                    ", %d note(s)" % len(r["notes"]) if r["notes"] else ""))
            else:
                lines.append("%s: nothing to export, left out" % r["textureSet"])
            notes += ["%s: %s" % (r["textureSet"], n) for n in r["notes"]]
        if index.get("model"):
            lines.append("model.obj: the mesh, with those material names")
        summary = QtWidgets.QLabel("\n".join(lines))
        summary.setTextInteractionFlags(QtCore.Qt.TextSelectableByMouse)
        lay.addWidget(summary)
        if notes:
            lay.addWidget(QtWidgets.QLabel("<b>Notes</b>"))
            box = QtWidgets.QPlainTextEdit("\n".join(notes))
            box.setReadOnly(True)
            lay.addWidget(box, 1)

        lay.addSpacing(6)
        open_step = ("open <b>model.obj</b> from that folder" if index.get("model")
                     else "open your model (its material names must be the ones above)")
        steps = QtWidgets.QLabel(
            "<b>Next, in PawPaint</b><ol style='margin-left:-20px'>"
            "<li>%s,</li><li>run <b>Plugins &gt; Substance Import...</b>, paste the folder path, press "
            "<b>Enter</b>, then click <b>Import</b>.</li></ol>"
            "Or run this in PawPaint's Script Console (F2):" % open_step)
        steps.setWordWrap(True)
        lay.addWidget(steps)
        row = QtWidgets.QHBoxLayout()
        command = "SubstanceImport.import(%s)" % lua_string(out_dir)
        cmd = QtWidgets.QLineEdit(command)
        cmd.setReadOnly(True)
        cmd.setCursorPosition(0)
        copy = QtWidgets.QPushButton("Copy command")
        copy.clicked.connect(lambda: self.copy(command))
        row.addWidget(cmd, 1)
        row.addWidget(copy)
        lay.addLayout(row)
        if not notes:
            lay.addStretch(1)
        buttons = QtWidgets.QDialogButtonBox(QtWidgets.QDialogButtonBox.Close)
        buttons.rejected.connect(self.reject)
        buttons.accepted.connect(self.accept)
        lay.addWidget(buttons)

    def copy(self, text):
        QtWidgets.QApplication.clipboard().setText(text)


class MainWindow(QtWidgets.QMainWindow):
    def __init__(self):
        super().__init__()
        self.setWindowTitle("PawBridge")
        self.resize(1400, 860)
        self.setAcceptDrops(True)
        self.setStyleSheet(STYLE)
        self.settings = QtCore.QSettings("PawPort", "PawBridge")
        self.project = None
        self.source = None          # the .spp file or PSD folder that's open
        self.model = None
        self.model_from_spp = False
        self.previewers = {}
        self.nodes = {}
        self.selected = None
        self._comp_cache = {}
        self.export_names = {}      # texture set -> PawPaint material, as last chosen for this project
        self.last_export = None
        self._refresh_timer = QtCore.QTimer(self, singleShot=True, interval=30)
        self._refresh_timer.timeout.connect(self.refresh)

        self._build_actions()
        self._build_toolbar()
        self._build_center()
        self._build_docks()
        self._build_menus()
        self._update_enabled()
        geometry = self.settings.value("window/geometry")
        if geometry is not None:
            self.restoreGeometry(geometry)
        self.statusBar().showMessage("Open a Painter project (.spp) or a folder of Painter PSD exports.")
        self.log("PawBridge %s ready. Open a .spp project, or a folder of Painter PSD exports "
                 "(Painter: File > Export Textures, file type PSD)." % __version__)

    # ---------------------------------------------------------------- layout
    def _act(self, text, slot, shortcut=None, tip=None):
        a = QtGui.QAction(text, self)
        a.triggered.connect(lambda _=False: slot())
        if shortcut:
            a.setShortcut(QtGui.QKeySequence(shortcut))
        if tip:
            a.setToolTip(tip)
            a.setStatusTip(tip)
        return a

    def _build_actions(self):
        self.act_open_spp = self._act("Open .spp...", self.open_spp, "Ctrl+O",
                                      "Open a Substance 3D Painter project file")
        self.act_open_psd = self._act("Open PSD folder...", self.open_psds, "Ctrl+Shift+O",
                                      "Open a folder of Painter's layered PSD exports")
        self.act_open_model = self._act("Open model...", self.open_model, "Ctrl+M",
                                        "Open the model the textures belong to (OBJ, GLB, ...)")
        self.act_export = self._act("Export to PawPaint...", self.export_dialog, "Ctrl+E",
                                    "Write PawPaint layer bundles")
        self.act_quit = self._act("Quit", self.close, "Ctrl+Q")

    def _build_toolbar(self):
        tb = self.addToolBar("Main")
        tb.setObjectName("main")
        tb.setMovable(False)
        for a in (self.act_open_spp, self.act_open_psd, self.act_open_model):
            tb.addAction(a)
        tb.addSeparator()
        tb.addWidget(QtWidgets.QLabel(" Texture set "))
        self.set_combo = QtWidgets.QComboBox(minimumWidth=140)
        self.set_combo.currentTextChanged.connect(self.on_set_changed)
        tb.addWidget(self.set_combo)
        tb.addWidget(QtWidgets.QLabel(" Channel "))
        self.chan_combo = QtWidgets.QComboBox(minimumWidth=110)
        self.chan_combo.currentIndexChanged.connect(self.on_channel_changed)
        tb.addWidget(self.chan_combo)
        spacer = QtWidgets.QWidget()
        spacer.setSizePolicy(QtWidgets.QSizePolicy.Expanding, QtWidgets.QSizePolicy.Preferred)
        tb.addWidget(spacer)
        self.export_btn = QtWidgets.QPushButton("Export to PawPaint...")
        self.export_btn.setObjectName("primary")
        self.export_btn.setToolTip("Write PawPaint layer bundles (Ctrl+E)")
        self.export_btn.clicked.connect(self.export_dialog)
        tb.addWidget(self.export_btn)

    def _bar(self, *widgets):
        frame = QtWidgets.QFrame()
        frame.setObjectName("bar")
        row = QtWidgets.QHBoxLayout(frame)
        row.setContentsMargins(8, 3, 8, 3)
        for w in widgets:
            if w is None:
                row.addStretch(1)
            else:
                row.addWidget(w)
        return frame

    def _page(self, bar, body):
        page = QtWidgets.QWidget()
        lay = QtWidgets.QVBoxLayout(page)
        lay.setContentsMargins(0, 0, 0, 0)
        lay.setSpacing(0)
        lay.addWidget(bar)
        lay.addWidget(body, 1)
        return page

    def _build_center(self):
        # 3D tab
        self.viewer = Viewer3D()
        self.viewer.status.connect(self.log)
        self.viewer.failed.connect(self.on_gl_failed)
        self.gl_message = QtWidgets.QLabel()
        self.gl_message.setAlignment(QtCore.Qt.AlignCenter)
        self.gl_message.setWordWrap(True)
        self.view3d = QtWidgets.QStackedWidget()
        self.view3d.addWidget(self.viewer)
        self.view3d.addWidget(self.gl_message)
        self.lit_check = QtWidgets.QCheckBox("Lighting", checked=True)
        self.lit_check.toggled.connect(self.viewer.set_lit)
        reset = QtWidgets.QPushButton("Reset view")
        reset.clicked.connect(self.viewer.reset_view)
        page3d = self._page(self._bar(self.lit_check, reset, None,
                                      hint("Left-drag: orbit   Right-drag: pan   Wheel: zoom   "
                                           "Double-click: reset")), self.view3d)
        # 2D tab
        self.tex_view = TextureView()
        self.view_combo = QtWidgets.QComboBox()
        self.view_combo.addItems(VIEW_MODES)
        self.view_combo.currentIndexChanged.connect(lambda _: self.update_2d())
        fit = QtWidgets.QPushButton("Fit")
        fit.clicked.connect(self.tex_view.fit)
        page2d = self._page(self._bar(QtWidgets.QLabel("Show "), self.view_combo, fit, None,
                                      hint("Wheel: zoom   Drag: pan   Double-click: fit   "
                                           "Double-click a layer to see it here")), self.tex_view)
        self.tabs = QtWidgets.QTabWidget()
        self.tabs.addTab(page3d, "3D model")
        self.tabs.addTab(page2d, "2D texture")
        self.tabs.currentChanged.connect(lambda _: self.update_2d())
        self.welcome = WelcomePage(self.open_spp, self.open_psds)
        self.center = QtWidgets.QStackedWidget()
        self.center.addWidget(self.welcome)
        self.center.addWidget(self.tabs)
        self.setCentralWidget(self.center)

    def _build_docks(self):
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
            "QTreeView::indicator:checked { background: %s; border-color: #f0a070; }" % ACCENT)
        self.tree.itemChanged.connect(self.on_item_changed)
        self.tree.currentItemChanged.connect(self.on_select)
        self.tree.itemDoubleClicked.connect(self.on_double_click)
        self.layers_dock = QtWidgets.QDockWidget("Layers  (tick = visible, Mask tick = mask on)")
        self.layers_dock.setObjectName("layers")
        self.layers_dock.setFeatures(QtWidgets.QDockWidget.DockWidgetMovable)
        box = QtWidgets.QWidget()
        lay = QtWidgets.QVBoxLayout(box)
        lay.setContentsMargins(4, 4, 4, 4)
        lay.addWidget(self.tree)
        row = QtWidgets.QHBoxLayout()
        for label, fn in (("Show all", lambda: self.set_all(True)), ("Hide all", lambda: self.set_all(False)),
                          ("Reset", self.reset_visibility)):
            b = QtWidgets.QPushButton(label)
            b.clicked.connect(fn)
            row.addWidget(b)
        b.setToolTip("Back to the visibility and masks the file was saved with")
        lay.addLayout(row)
        self.layers_dock.setWidget(box)
        self.layers_dock.setMinimumWidth(520)
        self.addDockWidget(QtCore.Qt.LeftDockWidgetArea, self.layers_dock)
        self.layers_dock.hide()  # shown once something is open

        self.log_box = QtWidgets.QPlainTextEdit(readOnly=True)
        self.log_box.setMaximumBlockCount(5000)
        self.log_dock = QtWidgets.QDockWidget("Log")
        self.log_dock.setObjectName("log")
        self.log_dock.setWidget(self.log_box)
        self.log_dock.setFeatures(QtWidgets.QDockWidget.DockWidgetMovable |
                                  QtWidgets.QDockWidget.DockWidgetClosable)
        self.addDockWidget(QtCore.Qt.BottomDockWidgetArea, self.log_dock)
        self.resizeDocks([self.log_dock], [130], QtCore.Qt.Vertical)

    def _build_menus(self):
        mb = self.menuBar()
        m = mb.addMenu("&File")
        for a in (self.act_open_spp, self.act_open_psd, self.act_open_model):
            m.addAction(a)
        m.addSeparator()
        m.addAction(self.act_export)
        m.addSeparator()
        m.addAction(self.act_quit)
        m = mb.addMenu("&View")
        lit = m.addAction("Lighting")
        lit.setCheckable(True)
        lit.setChecked(True)
        lit.toggled.connect(self.lit_check.setChecked)
        self.lit_check.toggled.connect(lit.setChecked)
        m.addAction(self._act("Reset 3D view", self.viewer.reset_view))
        m.addAction(self._act("Fit 2D texture", self.tex_view.fit))
        m.addSeparator()
        m.addAction(self.layers_dock.toggleViewAction())
        m.addAction(self.log_dock.toggleViewAction())
        m = mb.addMenu("&Help")
        m.addAction(self._act("Getting work into PawPaint", self.show_help, "F1"))
        m.addAction(self._act("Install PawPaint Plugin...", self.install_plugin,
                              tip="Copy the Substance Import plugin into PawPaint's scripts folder"))
        m.addSeparator()
        m.addAction(self._act("About PawBridge", self.show_about))

    def _update_enabled(self):
        loaded = self.project is not None
        self.act_export.setEnabled(loaded)
        self.export_btn.setEnabled(loaded)
        self.set_combo.setEnabled(loaded)
        self.chan_combo.setEnabled(loaded)

    def _show_workspace(self):
        self.center.setCurrentWidget(self.tabs)
        if self.project is not None:
            self.layers_dock.show()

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

    def _start_dir(self, key):
        return self.settings.value("dirs/" + key, os.path.expanduser("~"))

    def _remember_dir(self, key, path):
        self.settings.setValue("dirs/" + key, path if os.path.isdir(path) else os.path.dirname(path))

    def error(self, title, e):
        self.log("error: %s: %s\n%s" % (title, e, traceback.format_exc()))
        QtWidgets.QMessageBox.critical(self, "PawBridge", "%s:\n%s" % (title, e))

    def on_gl_failed(self, msg):
        self.log("warning: " + msg)
        self.gl_message.setText("The 3D preview isn't available on this system.\n\n%s\n\n"
                                "The 2D texture view and the export still work." % msg)
        self.view3d.setCurrentWidget(self.gl_message)

    # ---------------------------------------------------------------- loading
    def open_psds(self, folder=None):
        if not folder:
            folder = QtWidgets.QFileDialog.getExistingDirectory(self, "Folder with Painter PSD exports",
                                                                self._start_dir("psd"))
            if not folder:
                return
        self._remember_dir("psd", folder)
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
        if not proj.sets:
            for w in proj.warnings:
                self.log("warning: " + w)
            QtWidgets.QMessageBox.warning(self, "PawBridge", "No Painter PSD exports found in\n" + folder +
                                          "\n\nExpected names like Robot_Body_BaseColor.psd")
            return
        if self.model_from_spp:  # the previous project's mesh doesn't belong to these PSDs
            self.model, self.model_from_spp = None, False
            self.viewer.set_model(None)
        self._install_project(proj, folder)

    def open_spp(self, path=None):
        if not path:
            path, _ = QtWidgets.QFileDialog.getOpenFileName(self, "Substance Painter project", self._start_dir("spp"),
                                                            "Painter projects (*.spp);;All files (*)")
            if not path:
                return
        self._remember_dir("spp", path)
        from .psdstack import project_from_spp
        dlg = QtWidgets.QProgressDialog("Reading %s..." % os.path.basename(path), None, 0, 0, self)
        dlg.setWindowTitle("Opening a Painter project")
        dlg.setWindowModality(QtCore.Qt.WindowModal)
        dlg.setMinimumDuration(0)
        dlg.setMinimumWidth(420)
        dlg.show()
        QtWidgets.QApplication.processEvents()

        def progress(i, n, text):
            dlg.setLabelText(text + "...")
            QtWidgets.QApplication.processEvents()
        try:
            proj = project_from_spp(path, progress=progress, log=self.log)
        except Exception as e:
            dlg.close()
            self.error("Couldn't read the .spp", e)
            return
        dlg.close()
        self._install_project(proj, path)
        try:
            self.model = mesh.from_spp(proj.spp)
            self.model_from_spp = True
            self.viewer.set_model(self.model)
            self.log("mesh: %d triangles, %d parts" % (self.model.triangles, len(self.model.parts)))
        except Exception as e:
            self.log("warning: %s" % e)
        for ts in proj.sets.values():
            rb = getattr(ts, "rebuild", None)
            if rb is not None and rb.stats:
                self.log("%s: %d Painter layers rebuilt; together they match Painter's result to within 1/255 "
                         "on %.1f%% of texels, within 4/255 on %.1f%%" % (
                             ts.name, len(rb.leaves), 100 * rb.stats["within1"], 100 * rb.stats["within4"]))
                continue
            self.log("%s: Painter layers (not rebuilt, listed for reference):" % ts.name)
            for n in ts.nodes():
                if n.reference and n.parent is not None and n.parent.reference:
                    self.log("    %s%s%s" % ("  " * (n.path().count("/") - 1), n.name,
                                             ": " + n.note if n.note and n.note != "folder" else ""))
        self.update_3d()

    def _install_project(self, proj, source):
        for w in proj.warnings:
            self.log("warning: " + w)
        self.project = proj
        self.source = source
        self.previewers = {name: Previewer(ts) for name, ts in proj.sets.items()}
        self._comp_cache = {}
        self.export_names = {}
        self.last_export = None
        self.selected = None
        is_spp = getattr(proj, "spp", None) is not None
        for name, ts in sorted(proj.sets.items()):
            self.log("%s: %dx%d, channels %s%s" % (
                name, ts.size[0], ts.size[1], ", ".join(ts.channels),
                "" if is_spp else ", %d layers, tiles %s" % (len(ts.nodes()), ts.tiles)))
        self.set_combo.blockSignals(True)
        self.set_combo.clear()
        self.set_combo.addItems(sorted(proj.sets))
        self.set_combo.blockSignals(False)
        self._update_enabled()
        self._show_workspace()
        self.on_set_changed(self.set_combo.currentText())
        self.setWindowTitle("PawBridge - %s" % os.path.basename(os.path.normpath(source)))
        self.statusBar().showMessage("Loaded %d texture set(s) from %s" % (len(proj.sets), source))

    def open_model(self, path=None):
        if not path:
            path, _ = QtWidgets.QFileDialog.getOpenFileName(
                self, "Model", self._start_dir("model"),
                "Models (%s);;All files (*)" % " ".join("*" + e for e in MODEL_EXTS))
            if not path:
                return
        self._remember_dir("model", path)
        try:
            self.model = mesh.load(path)
        except Exception as e:
            self.error("Couldn't load the model", e)
            return
        self.model_from_spp = False
        self.viewer.set_model(self.model)
        self.log("model %s: %d triangles, materials: %s" % (
            os.path.basename(path), self.model.triangles, ", ".join(self.model.materials)))
        if any(p.uvs is None for p in self.model.parts):
            self.log("warning: part of the model has no UVs, so it shows without texture")
        self._show_workspace()
        self.tabs.setCurrentIndex(0)
        self.update_3d()

    # ---------------------------------------------------------------- drag and drop
    @staticmethod
    def _kind_of(path):
        if os.path.isdir(path):
            return "psd"
        low = path.lower()
        if low.endswith(".spp"):
            return "spp"
        if low.endswith((".psd", ".psb")):
            return "psd-file"
        if low.endswith(MODEL_EXTS):
            return "model"
        return None

    def dragEnterEvent(self, e):
        if e.mimeData().hasUrls() and any(self._kind_of(u.toLocalFile()) for u in e.mimeData().urls()):
            e.acceptProposedAction()

    def dropEvent(self, e):
        paths = [u.toLocalFile() for u in e.mimeData().urls()]
        # Projects first, so a model dropped with them is shown with their textures.
        for p in sorted(paths, key=lambda p: self._kind_of(p) == "model"):
            kind = self._kind_of(p)
            if kind == "spp":
                self.open_spp(p)
            elif kind == "psd":
                self.open_psds(p)
            elif kind == "psd-file":
                self.open_psds(os.path.dirname(p))
            elif kind == "model":
                self.open_model(p)
        e.acceptProposedAction()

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
        gray = QtGui.QBrush(QtGui.QColor(130, 130, 130))

        def add(parent_item, node):
            item = QtWidgets.QTreeWidgetItem(parent_item)
            item.setText(COL_NAME, node.name)
            item.setData(COL_NAME, QtCore.Qt.UserRole, node.uid)
            if node.reference:  # shows whether the layer is on in Painter; ticking it would do nothing
                item.setFlags(item.flags() & ~QtCore.Qt.ItemIsUserCheckable)
            else:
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
                if node.reference:
                    item.setForeground(COL_NAME, gray)
            elif node.reference:  # an .spp layer recipe: listed, not converted
                if node.note:
                    item.setText(COL_NAME, node.name + "  - " + node.note[:60])
                item.setForeground(COL_NAME, gray)
            else:
                rgba = pv.layer_rgba(node, ch)
                if rgba is None and node.note:
                    item.setText(COL_NAME, node.name + "  - " + node.note[:60])
                    item.setForeground(COL_NAME, gray)
                elif rgba is None:
                    item.setText(COL_NAME, node.name + "  (no %s)" % CHANNEL_LABELS.get(ch, ch))
                    item.setForeground(COL_NAME, gray)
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
            if not node.reference:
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
        # Selecting (or ticking) a layer never switches tabs; double-click shows it in 2D.
        self.selected = self.node_of(item)
        self.update_2d()

    def on_double_click(self, item, col):
        node = self.node_of(item)
        if node is None or node.is_group:
            return
        self.selected = node
        self.view_combo.setCurrentIndex(3 if col == COL_MASK and node.has_mask() else
                                        2 if col == COL_ALPHA else 1)
        self.tabs.setCurrentIndex(1)
        self.update_2d()

    def set_all(self, on):
        if self.ts is None:
            return
        for n in self.ts.nodes():
            if not n.reference:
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
                if n.name == name and not n.reference:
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
            if self.tabs.currentIndex() == 1:
                self.statusBar().showMessage("Nothing to show for '%s' in %s" % (
                    node.name if node else "", CHANNEL_LABELS.get(ch, ch)))
        self.tex_view.set_image(img)

    def material_map(self):
        """model material -> texture set name: the set with the same name, else the
        shortest one ending with the material's name (Robot_Body, not Robot_UpperBody,
        for Body)."""
        if not self.project or not self.model:
            return {}
        sets = sorted(self.project.sets)
        out = {}
        for mat in self.model.materials:
            exact = [s for s in sets if s.lower() == mat.lower()]
            hits = exact or [s for s in sets if match_material(s, [mat])]
            if hits:
                out[mat] = min(hits, key=len)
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
    def default_names(self):
        """texture set -> the PawPaint material name to import it into."""
        if not self.project:
            return {}
        sets = sorted(self.project.sets)
        if getattr(self.project, "spp", None):
            from .spp.assbin import obj_name
            names = {s: obj_name(s) for s in sets}  # as model.obj will name the materials
        else:
            names = {}
            if self.model:
                for mat, s in self.material_map().items():
                    names.setdefault(s, mat)
            stripped = common_prefix_strip(sets)
            for s in sets:
                names.setdefault(s, stripped[s])
        names.update({s: n for s, n in self.export_names.items() if s in names})
        return names

    def default_out_dir(self):
        if self.last_export:
            return self.last_export
        src = os.path.normpath(self.source or "")
        if not self.source:
            return os.path.join(self._start_dir("export"), "pawpaint_export")
        base = os.path.splitext(os.path.basename(src))[0]
        return os.path.join(os.path.dirname(src), base + "_pawpaint")

    def export_dialog(self):
        if not self.project:
            QtWidgets.QMessageBox.information(self, "PawBridge", "Open a .spp project or a PSD folder first.")
            return None
        sp = getattr(self.project, "spp", None)
        dlg = ExportDialog(self, self.project, self.default_names(), self.default_out_dir(),
                           bool(sp is not None and sp.meshes))
        if dlg.exec() != QtWidgets.QDialog.Accepted:
            return None
        s = dlg.settings()
        self.export_names.update(s["names"])
        self.settings.setValue("dirs/export", os.path.dirname(s["out_dir"]))
        return self.run_export(s["out_dir"], s["names"], only=s["only"], skip_hidden=s["skip_hidden"],
                               normal=s["normal"], write_model=s["write_model"], spp_layers=s["spp_layers"])

    def export(self, out_dir=None):
        """Export with the default names and options; with no folder, ask with the export dialog."""
        if not out_dir:
            return self.export_dialog()
        if not self.project:
            return None
        return self.run_export(out_dir, self.default_names(), show_result=False)

    def run_export(self, out_dir, names, only=None, skip_hidden=False, normal=None, write_model=True,
                   show_result=True, spp_layers=True):
        dlg = QtWidgets.QProgressDialog("Exporting...", "Cancel", 0, 1, self)
        dlg.setWindowTitle("Export to PawPaint")
        dlg.setWindowModality(QtCore.Qt.WindowModal)
        dlg.setAutoClose(False)
        dlg.setAutoReset(False)
        dlg.setMinimumDuration(0)
        dlg.setMinimumWidth(420)
        current = ["", 0, 0]

        def on_set(i, n, name):
            current[:] = [name, i, n]

        def progress(i, n, name):
            dlg.setMaximum(max(1, n))
            dlg.setValue(min(i, n))
            dlg.setLabelText("%s (texture set %d of %d)\nLayer %d of %d: %s" % (
                current[0], current[1], current[2], i, n, name))
            QtWidgets.QApplication.processEvents()
            return not dlg.wasCanceled()
        dlg.show()
        QtWidgets.QApplication.processEvents()
        report = []
        try:
            index = bundle.export_project(self.project, out_dir, names, skip_hidden, normal, self.log, progress,
                                          only=only, write_model=write_model, report=report, on_set=on_set,
                                          spp_layers=spp_layers)
        except bundle.ExportCancelled:
            dlg.close()
            self.log("Export canceled. %s is incomplete; export again before importing it." % out_dir)
            self.statusBar().showMessage("Export canceled")
            return None
        except Exception as e:
            dlg.close()
            self.error("Export failed", e)
            return None
        dlg.close()
        self.last_export = out_dir
        self.statusBar().showMessage("Exported to " + out_dir)
        if show_result:
            ExportResultDialog(self, out_dir, report, index).exec()
        return out_dir

    # ---------------------------------------------------------------- help
    def show_help(self):
        QtWidgets.QMessageBox.information(self, "Getting work into PawPaint", (
            "<b>1. Open your work</b><br>"
            "A <b>.spp</b> project gives Painter's final textures and the mesh, read straight from the file. "
            "A folder of <b>PSD exports</b> (Painter: File &gt; Export Textures, file type PSD, a preset "
            "with separate maps) gives every layer as its own PawPaint layer; open your model too.<br><br>"
            "<b>2. Choose what to keep</b><br>"
            "Untick layers or masks in the Layers panel. What you see is what gets exported.<br><br>"
            "<b>3. Export to PawPaint</b> (Ctrl+E)<br>"
            "Pick a folder and the PawPaint material each texture set goes into.<br><br>"
            "<b>4. Import in PawPaint</b><br>"
            "Open the model (model.obj for a .spp), run Plugins &gt; Substance Import..., paste the "
            "folder, press Enter and click Import. The plugin is substance_import.lua: "
            "Help &gt; Install PawPaint Plugin... puts it in PawPaint's scripts folder."))

    def install_plugin(self, folder=None):
        """Copy PawPaint's importer for these bundles (substance_import.lua, shipped with
        PawBridge) into PawPaint's scripts folder. folder: skip the questions (tests)."""
        from . import resources
        title = "Install PawPaint Plugin"
        ask = folder is None
        if resources.plugin_file() is None:
            QtWidgets.QMessageBox.warning(self, title, "This copy of PawBridge doesn't include "
                                          "substance_import.lua. It's in pawpaint-plugin/pawpaint/scripts "
                                          "in the PawPort source.")
            return None
        if folder is None:
            found = resources.pawpaint_scripts_dirs()
            if found:
                box = QtWidgets.QMessageBox(self)
                box.setWindowTitle(title)
                box.setIcon(QtWidgets.QMessageBox.Question)
                box.setText("Copy substance_import.lua into PawPaint's scripts folder?")
                box.setInformativeText(found[0] + "\n\nAn older copy there is replaced.")
                install = box.addButton("Install", QtWidgets.QMessageBox.AcceptRole)
                other = box.addButton("Choose Another Folder...", QtWidgets.QMessageBox.ActionRole)
                box.addButton(QtWidgets.QMessageBox.Cancel)
                box.exec()
                if box.clickedButton() is install:
                    folder = found[0]
                elif box.clickedButton() is not other:
                    return None
            if folder is None:
                folder = QtWidgets.QFileDialog.getExistingDirectory(
                    self, "PawPaint's scripts folder (Steam: PawPaint > Manage > Browse local files)",
                    found[0] if found else os.path.expanduser("~"))
                if not folder:
                    return None
        try:
            dst = resources.install_plugin(folder)
        except Exception as e:
            self.error("Couldn't install the PawPaint plugin", e)
            return None
        self.log("PawPaint plugin installed: " + dst)
        if ask:
            QtWidgets.QMessageBox.information(self, title, (
                "Installed %s.\n\nRestart PawPaint, then use Plugins > Substance Import.... If it isn't in "
                "the Plugins menu, pick substance_import.lua as a script to run each time PawPaint starts, "
                "or add this line to scripts/autoload.lua:\n\ndofile(\"%s\")") % (dst, dst.replace("\\", "/")))
        return dst

    def show_about(self):
        QtWidgets.QMessageBox.about(self, "About PawBridge", (
            "<b>PawBridge %s</b><br>Turns Substance 3D Painter projects and layered PSD exports "
            "into PawPaint layer bundles, on Linux and Windows.") % __version__)

    def closeEvent(self, e):
        self.settings.setValue("window/geometry", self.saveGeometry())
        super().closeEvent(e)
