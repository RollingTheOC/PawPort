"""Camera <-> UV projection helpers (OpenGL 3.3 offscreen).

screen_pass(mvp): per screen pixel -> triangle id (+1, 0 = empty) and depth
uv_pass(mvp):     per UV texel     -> screen x, y (0..1, y down), depth, covered
"""
import ctypes

import numpy as np

VS_SCREEN = """#version 330 core
layout(location=0) in vec3 pos; layout(location=2) in float tri;
uniform mat4 mvp; flat out float vTri;
void main(){ vTri = tri; gl_Position = mvp * vec4(pos, 1.0); }"""
FS_SCREEN = """#version 330 core
flat in float vTri; out vec4 c;
void main(){ c = vec4(vTri + 1.0, gl_FragCoord.z, 0.0, 1.0); }"""
VS_UV = """#version 330 core
layout(location=0) in vec3 pos; layout(location=1) in vec2 uv; layout(location=2) in float tri;
uniform mat4 mvp; out vec4 vClip; flat out float vTri;
void main(){ vClip = mvp * vec4(pos, 1.0); vTri = tri;
             gl_Position = vec4(uv * 2.0 - 1.0, 0.0, 1.0); }"""
FS_UV = """#version 330 core
in vec4 vClip; flat in float vTri; out vec4 c;
void main(){
  vec3 ndc = vClip.xyz / vClip.w;
  float inFront = vClip.w > 0.0 ? 1.0 : 0.0;
  c = vec4(ndc.x * 0.5 + 0.5, 0.5 - ndc.y * 0.5, (ndc.z * 0.5 + 0.5), inFront * 0.5 + 0.5);
}"""


class Projector:
    def __init__(self, meshes, screen=1024, texture=2048):
        from OpenGL import GL
        from PySide6 import QtGui
        self.GL = GL
        self.screen, self.texture = screen, texture
        fmt = QtGui.QSurfaceFormat()
        fmt.setVersion(3, 3)
        fmt.setProfile(QtGui.QSurfaceFormat.CoreProfile)
        self.ctx = QtGui.QOpenGLContext()
        self.ctx.setFormat(fmt)
        if not self.ctx.create():
            raise RuntimeError("OpenGL 3.3 is needed to project strokes")
        self.surf = QtGui.QOffscreenSurface()
        self.surf.setFormat(fmt)
        self.surf.create()
        self.ctx.makeCurrent(self.surf)

        # Flatten all meshes into one triangle soup with a global triangle id.
        pos, uv, tri = [], [], []
        self.tri_vertices, self.tri_uv = [], []
        base = 0
        for m in meshes:
            p = m.positions[m.faces].reshape(-1, 3)
            t = m.uvs[m.faces].reshape(-1, 2)
            ids = np.repeat(np.arange(base, base + len(m.faces)), 3)
            pos.append(p); uv.append(t); tri.append(ids)
            base += len(m.faces)
        self.pos = np.concatenate(pos).astype(np.float32)
        self.uv = np.concatenate(uv).astype(np.float32)
        self.tri = np.concatenate(tri).astype(np.float32)
        self.ntri = base

        self.p_screen = self._program(VS_SCREEN, FS_SCREEN)
        self.p_uv = self._program(VS_UV, FS_UV)
        self.vao = GL.glGenVertexArrays(1)
        GL.glBindVertexArray(self.vao)
        for loc, arr, n in ((0, self.pos, 3), (1, self.uv, 2), (2, self.tri[:, None], 1)):
            b = GL.glGenBuffers(1)
            GL.glBindBuffer(GL.GL_ARRAY_BUFFER, b)
            data = np.ascontiguousarray(arr, np.float32)
            GL.glBufferData(GL.GL_ARRAY_BUFFER, data.nbytes, data, GL.GL_STATIC_DRAW)
            GL.glEnableVertexAttribArray(loc)
            GL.glVertexAttribPointer(loc, n, GL.GL_FLOAT, GL.GL_FALSE, 0, ctypes.c_void_p(0))
        self.fbo_s = self._fbo(screen, depth=True)
        self.fbo_t = self._fbo(texture, depth=False)

    def _program(self, vs, fs):
        GL = self.GL

        def sh(src, kind):
            s = GL.glCreateShader(kind)
            GL.glShaderSource(s, src)
            GL.glCompileShader(s)
            if not GL.glGetShaderiv(s, GL.GL_COMPILE_STATUS):
                raise RuntimeError(GL.glGetShaderInfoLog(s))
            return s
        p = GL.glCreateProgram()
        GL.glAttachShader(p, sh(vs, GL.GL_VERTEX_SHADER))
        GL.glAttachShader(p, sh(fs, GL.GL_FRAGMENT_SHADER))
        GL.glLinkProgram(p)
        return p

    def _fbo(self, size, depth):
        GL = self.GL
        fbo = GL.glGenFramebuffers(1)
        GL.glBindFramebuffer(GL.GL_FRAMEBUFFER, fbo)
        tex = GL.glGenTextures(1)
        GL.glBindTexture(GL.GL_TEXTURE_2D, tex)
        GL.glTexImage2D(GL.GL_TEXTURE_2D, 0, GL.GL_RGBA32F, size, size, 0, GL.GL_RGBA, GL.GL_FLOAT, None)
        GL.glFramebufferTexture2D(GL.GL_FRAMEBUFFER, GL.GL_COLOR_ATTACHMENT0, GL.GL_TEXTURE_2D, tex, 0)
        if depth:
            rb = GL.glGenRenderbuffers(1)
            GL.glBindRenderbuffer(GL.GL_RENDERBUFFER, rb)
            GL.glRenderbufferStorage(GL.GL_RENDERBUFFER, GL.GL_DEPTH_COMPONENT24, size, size)
            GL.glFramebufferRenderbuffer(GL.GL_FRAMEBUFFER, GL.GL_DEPTH_ATTACHMENT, GL.GL_RENDERBUFFER, rb)
        return fbo

    def _draw(self, fbo, size, prog, mvp, depth):
        GL = self.GL
        self.ctx.makeCurrent(self.surf)
        GL.glBindFramebuffer(GL.GL_FRAMEBUFFER, fbo)
        GL.glViewport(0, 0, size, size)
        GL.glClearColor(0, 0, 0, 0)
        GL.glClear(GL.GL_COLOR_BUFFER_BIT | (GL.GL_DEPTH_BUFFER_BIT if depth else 0))
        if depth:
            GL.glEnable(GL.GL_DEPTH_TEST)
        else:
            GL.glDisable(GL.GL_DEPTH_TEST)
        GL.glDisable(GL.GL_CULL_FACE)
        GL.glUseProgram(prog)
        GL.glUniformMatrix4fv(GL.glGetUniformLocation(prog, "mvp"), 1, GL.GL_TRUE,
                              np.ascontiguousarray(mvp, np.float32))
        GL.glBindVertexArray(self.vao)
        GL.glDrawArrays(GL.GL_TRIANGLES, 0, len(self.pos))
        GL.glFinish()
        data = GL.glReadPixels(0, 0, size, size, GL.GL_RGBA, GL.GL_FLOAT)
        return np.frombuffer(data, np.float32).reshape(size, size, 4)[::-1].copy()  # row 0 = top

    def screen_pass(self, mvp):
        img = self._draw(self.fbo_s, self.screen, self.p_screen, mvp, True)
        tri = np.round(img[..., 0]).astype(np.int64) - 1  # -1 = background
        depth = np.where(tri >= 0, img[..., 1], 1.0)
        return tri, depth

    def uv_pass(self, mvp):
        """Per texel: screen x, y in 0..1 (y down), depth, and validity."""
        img = self._draw(self.fbo_t, self.texture, self.p_uv, mvp, False)
        covered = img[..., 3] > 0.75  # in front of the camera and on the mesh
        return img[..., 0], img[..., 1], img[..., 2], covered

    def uv_raster(self, tri_ids):
        """UV-space mask of the given triangles (any subset)."""
        from PIL import Image, ImageDraw
        S = self.texture
        img = Image.new("L", (S, S))
        dr = ImageDraw.Draw(img)
        uv = self.uv.reshape(-1, 3, 2)
        for t in tri_ids:
            pts = [(float(u) * S, float(1 - v) * S) for u, v in uv[t]]
            dr.polygon(pts, fill=255)
        return np.asarray(img, np.float32) / 255.0
