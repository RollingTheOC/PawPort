"""OpenGL 3.3 model viewer: orbit (left drag), pan (right/middle drag), zoom (wheel)."""

import ctypes
import math
import os

import numpy as np
from PySide6 import QtCore, QtGui
from PySide6.QtOpenGLWidgets import QOpenGLWidget

VS = """
#version 330 core
layout(location = 0) in vec3 pos;
layout(location = 1) in vec3 nrm;
layout(location = 2) in vec2 uv;
uniform mat4 mvp;
out vec3 vN;
out vec2 vUV;
void main() { vN = nrm; vUV = uv; gl_Position = mvp * vec4(pos, 1.0); }
"""
FS = """
#version 330 core
in vec3 vN;
in vec2 vUV;
uniform sampler2D tex;
uniform int hasTex;
uniform int lit;
uniform vec3 lightDir;
out vec4 color;
void main() {
  vec3 base = hasTex == 1 ? texture(tex, vec2(vUV.x, 1.0 - vUV.y)).rgb : vec3(0.62);
  vec3 n = normalize(vN);
  if (!gl_FrontFacing) n = -n;
  float d = max(dot(n, normalize(lightDir)), 0.0);
  color = vec4(lit == 1 ? base * (0.28 + 0.72 * d) : base, 1.0);
}
"""


def configure_pyopengl(qt_platform):
    """Make PyOpenGL use the windowing API Qt made its GL context with.

    PyOpenGL picks EGL whenever WAYLAND_DISPLAY is set, but Qt on the xcb
    platform (X11, or XWayland on a Wayland desktop) makes GLX contexts. PyOpenGL
    then can't find the current context and every draw fails with "Attempt to
    retrieve context when no valid context". Call this after the QApplication
    exists and before OpenGL is first imported.
    """
    if "PYOPENGL_PLATFORM" in os.environ:
        return os.environ["PYOPENGL_PLATFORM"]
    name = (qt_platform or "").lower()
    api = None
    if name == "xcb":
        api = "egl" if os.environ.get("QT_XCB_GL_INTEGRATION", "").lower() == "xcb_egl" else "glx"
    elif name.startswith("wayland") or name in ("eglfs", "minimalegl"):
        api = "egl"
    elif name == "offscreen" and os.environ.get("DISPLAY"):
        api = "glx"  # Qt's offscreen platform makes GLX contexts when X11 is available
    if api:
        os.environ["PYOPENGL_PLATFORM"] = api
    return api


def perspective(fov, aspect, near, far):
    f = 1.0 / math.tan(math.radians(fov) / 2)
    m = np.zeros((4, 4), np.float32)
    m[0, 0], m[1, 1] = f / aspect, f
    m[2, 2], m[2, 3] = (far + near) / (near - far), 2 * far * near / (near - far)
    m[3, 2] = -1
    return m


def look_at(eye, target, up):
    f = target - eye
    f = f / np.linalg.norm(f)
    s = np.cross(f, up)
    s = s / max(np.linalg.norm(s), 1e-9)
    u = np.cross(s, f)
    m = np.eye(4, dtype=np.float32)
    m[0, :3], m[1, :3], m[2, :3] = s, u, -f
    m[:3, 3] = -m[:3, :3] @ eye
    return m


class Viewer3D(QOpenGLWidget):
    status = QtCore.Signal(str)
    failed = QtCore.Signal(str)   # OpenGL stopped working; the reason

    def __init__(self, parent=None):
        super().__init__(parent)
        self.model = None
        self.textures = {}      # material name -> RGB uint8 array
        self._gl_tex = {}
        self._parts = []        # (vao, count, material)
        self._dirty_mesh = self._dirty_tex = False
        self.yaw, self.pitch, self.dist = 30.0, 20.0, 3.0
        self.target = np.zeros(3, np.float32)
        self.lit = True
        self._last = None
        self.gl_ok = True
        self.setFormat(default_format())  # only this widget needs GL 3.3 core
        self.setMinimumSize(320, 240)

    # ---- public
    def set_model(self, model):
        """Show a mesh.Model, or nothing for None."""
        self.model = model
        if model is not None:
            self.target = model.center.astype(np.float32)
            self.dist = model.radius * 2.6
            self._dirty_mesh = True
        self.update()

    def set_textures(self, textures):
        self.textures = textures
        self._dirty_tex = True
        self.update()

    def set_lit(self, on):
        self.lit = on
        self.update()

    def reset_view(self):
        if self.model is not None:
            self.yaw, self.pitch = 30.0, 20.0
            self.target = self.model.center.astype(np.float32)
            self.dist = self.model.radius * 2.6
            self.update()

    # ---- GL
    def _fail(self, what, e):
        """Stop drawing after a GL error instead of raising it on every frame."""
        if self.gl_ok:
            self.gl_ok = False
            self.failed.emit("%s: %s" % (what, e))

    def initializeGL(self):
        try:
            from OpenGL import GL
            self.GL = GL
            self.prog = self._program(VS, FS)
            GL.glEnable(GL.GL_DEPTH_TEST)
            GL.glClearColor(0.16, 0.17, 0.19, 1.0)
        except Exception as e:  # pragma: no cover - depends on the driver
            self._fail("OpenGL 3.3 isn't available", e)

    def _program(self, vs, fs):
        GL = self.GL

        def sh(src, kind):
            s = GL.glCreateShader(kind)
            GL.glShaderSource(s, src)
            GL.glCompileShader(s)
            if not GL.glGetShaderiv(s, GL.GL_COMPILE_STATUS):
                raise RuntimeError(GL.glGetShaderInfoLog(s).decode())
            return s
        p = GL.glCreateProgram()
        GL.glAttachShader(p, sh(vs, GL.GL_VERTEX_SHADER))
        GL.glAttachShader(p, sh(fs, GL.GL_FRAGMENT_SHADER))
        GL.glLinkProgram(p)
        if not GL.glGetProgramiv(p, GL.GL_LINK_STATUS):
            raise RuntimeError(GL.glGetProgramInfoLog(p).decode())
        return p

    def _upload_mesh(self):
        GL = self.GL
        for vao, _, _, bufs in self._parts:
            GL.glDeleteVertexArrays(1, [vao])
            GL.glDeleteBuffers(len(bufs), bufs)
        self._parts = []
        for part in self.model.parts:
            vao = GL.glGenVertexArrays(1)
            GL.glBindVertexArray(vao)
            uvs = part.uvs if part.uvs is not None else np.zeros((len(part.positions), 2), np.float32)
            bufs = []
            for loc, arr, n in ((0, part.positions, 3), (1, part.normals, 3), (2, uvs, 2)):
                b = GL.glGenBuffers(1)
                bufs.append(b)
                GL.glBindBuffer(GL.GL_ARRAY_BUFFER, b)
                data = np.ascontiguousarray(arr, np.float32)
                GL.glBufferData(GL.GL_ARRAY_BUFFER, data.nbytes, data, GL.GL_STATIC_DRAW)
                GL.glEnableVertexAttribArray(loc)
                GL.glVertexAttribPointer(loc, n, GL.GL_FLOAT, GL.GL_FALSE, 0, ctypes.c_void_p(0))
            GL.glBindVertexArray(0)
            self._parts.append((vao, len(part.positions), part, bufs))
        self._dirty_mesh = False

    def _upload_textures(self):
        GL = self.GL
        for t in self._gl_tex.values():
            GL.glDeleteTextures(1, [t])
        self._gl_tex = {}
        GL.glPixelStorei(GL.GL_UNPACK_ALIGNMENT, 1)
        for name, img in self.textures.items():
            img = np.ascontiguousarray(img[..., :3], np.uint8)
            t = GL.glGenTextures(1)
            GL.glBindTexture(GL.GL_TEXTURE_2D, t)
            GL.glTexImage2D(GL.GL_TEXTURE_2D, 0, GL.GL_RGB8, img.shape[1], img.shape[0], 0,
                            GL.GL_RGB, GL.GL_UNSIGNED_BYTE, img)
            GL.glGenerateMipmap(GL.GL_TEXTURE_2D)
            GL.glTexParameteri(GL.GL_TEXTURE_2D, GL.GL_TEXTURE_MIN_FILTER, GL.GL_LINEAR_MIPMAP_LINEAR)
            GL.glTexParameteri(GL.GL_TEXTURE_2D, GL.GL_TEXTURE_MAG_FILTER, GL.GL_LINEAR)
            self._gl_tex[name] = t
        self._dirty_tex = False

    def paintGL(self):
        if not self.gl_ok:
            return
        try:
            self._paint()
        except Exception as e:  # pragma: no cover - depends on the driver
            self._fail("The 3D view stopped drawing", e)

    def _paint(self):
        GL = self.GL
        GL.glClear(GL.GL_COLOR_BUFFER_BIT | GL.GL_DEPTH_BUFFER_BIT)
        if self.model is None:
            return
        if self._dirty_mesh:
            self._upload_mesh()
        if self._dirty_tex:
            self._upload_textures()
        ratio = self.devicePixelRatioF()
        w, h = max(1, int(self.width() * ratio)), max(1, int(self.height() * ratio))
        GL.glViewport(0, 0, w, h)
        r = self.model.radius
        cy, sy = math.cos(math.radians(self.pitch)), math.sin(math.radians(self.pitch))
        eye = self.target + self.dist * np.array([cy * math.sin(math.radians(self.yaw)), sy,
                                                  cy * math.cos(math.radians(self.yaw))], np.float32)
        view = look_at(eye, self.target, np.array([0, 1, 0], np.float32))
        proj = perspective(40.0, w / float(h), max(r * 0.01, 1e-4), r * 100 + self.dist)
        mvp = proj @ view
        light = (eye - self.target) / max(np.linalg.norm(eye - self.target), 1e-9)
        light = light + np.array([0.3, 0.5, 0.0], np.float32)
        GL.glUseProgram(self.prog)
        GL.glUniformMatrix4fv(GL.glGetUniformLocation(self.prog, "mvp"), 1, GL.GL_TRUE, mvp.astype(np.float32))
        GL.glUniform3f(GL.glGetUniformLocation(self.prog, "lightDir"), *light.tolist())
        GL.glUniform1i(GL.glGetUniformLocation(self.prog, "lit"), 1 if self.lit else 0)
        GL.glUniform1i(GL.glGetUniformLocation(self.prog, "tex"), 0)
        GL.glActiveTexture(GL.GL_TEXTURE0)
        for vao, count, part, _ in self._parts:
            tex = self._gl_tex.get(part.material)
            has = tex is not None and part.uvs is not None
            GL.glUniform1i(GL.glGetUniformLocation(self.prog, "hasTex"), 1 if has else 0)
            if has:
                GL.glBindTexture(GL.GL_TEXTURE_2D, tex)
            GL.glBindVertexArray(vao)
            GL.glDrawArrays(GL.GL_TRIANGLES, 0, count)
        GL.glBindVertexArray(0)

    # ---- mouse
    def mousePressEvent(self, e):
        self._last = e.position()

    def mouseMoveEvent(self, e):
        if self._last is None or self.model is None:
            return
        d = e.position() - self._last
        self._last = e.position()
        if e.buttons() & QtCore.Qt.LeftButton:
            self.yaw -= d.x() * 0.5
            self.pitch = max(-89.0, min(89.0, self.pitch + d.y() * 0.5))
        else:
            yaw = math.radians(self.yaw)
            right = np.array([math.cos(yaw), 0, -math.sin(yaw)], np.float32)
            up = np.array([0, 1, 0], np.float32)
            k = self.dist * 0.0015
            self.target = self.target - right * d.x() * k + up * d.y() * k
        self.update()

    def wheelEvent(self, e):
        if self.model is None:
            return
        self.dist *= 0.9 ** (e.angleDelta().y() / 120.0)
        self.dist = max(self.model.radius * 0.05, self.dist)
        self.update()

    def mouseDoubleClickEvent(self, e):
        self.reset_view()


def default_format():
    fmt = QtGui.QSurfaceFormat()
    fmt.setVersion(3, 3)
    fmt.setProfile(QtGui.QSurfaceFormat.CoreProfile)
    fmt.setDepthBufferSize(24)
    return fmt
