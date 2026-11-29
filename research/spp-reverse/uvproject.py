"""Map screen-space stroke points to UV by rendering the mesh's UVs from the
stroke's camera (OpenGL 3.3, offscreen)."""
import ctypes

import numpy as np

VS = """#version 330 core
layout(location=0) in vec3 pos; layout(location=1) in vec2 uv;
uniform mat4 mvp; out vec2 vUV;
void main(){ vUV = uv; gl_Position = mvp * vec4(pos, 1.0); }"""
FS = """#version 330 core
in vec2 vUV; out vec4 c;
void main(){ c = vec4(vUV, 1.0, 1.0); }"""


class UVRenderer:
    def __init__(self, positions, uvs, size=1024):
        from PySide6 import QtGui
        from OpenGL import GL
        self.GL, self.size = GL, size
        fmt = QtGui.QSurfaceFormat()
        fmt.setVersion(3, 3)
        fmt.setProfile(QtGui.QSurfaceFormat.CoreProfile)
        self.ctx = QtGui.QOpenGLContext()
        self.ctx.setFormat(fmt)
        if not self.ctx.create():
            raise RuntimeError("no OpenGL 3.3 context")
        self.surf = QtGui.QOffscreenSurface()
        self.surf.setFormat(fmt)
        self.surf.create()
        self.ctx.makeCurrent(self.surf)
        self.prog = self._program()
        self.vao = GL.glGenVertexArrays(1)
        GL.glBindVertexArray(self.vao)
        for loc, arr, n in ((0, positions, 3), (1, uvs, 2)):
            b = GL.glGenBuffers(1)
            GL.glBindBuffer(GL.GL_ARRAY_BUFFER, b)
            data = np.ascontiguousarray(arr, np.float32)
            GL.glBufferData(GL.GL_ARRAY_BUFFER, data.nbytes, data, GL.GL_STATIC_DRAW)
            GL.glEnableVertexAttribArray(loc)
            GL.glVertexAttribPointer(loc, n, GL.GL_FLOAT, GL.GL_FALSE, 0, ctypes.c_void_p(0))
        self.count = len(positions)
        self.fbo = GL.glGenFramebuffers(1)
        GL.glBindFramebuffer(GL.GL_FRAMEBUFFER, self.fbo)
        self.tex = GL.glGenTextures(1)
        GL.glBindTexture(GL.GL_TEXTURE_2D, self.tex)
        GL.glTexImage2D(GL.GL_TEXTURE_2D, 0, GL.GL_RGBA32F, size, size, 0, GL.GL_RGBA, GL.GL_FLOAT, None)
        GL.glFramebufferTexture2D(GL.GL_FRAMEBUFFER, GL.GL_COLOR_ATTACHMENT0, GL.GL_TEXTURE_2D, self.tex, 0)
        rb = GL.glGenRenderbuffers(1)
        GL.glBindRenderbuffer(GL.GL_RENDERBUFFER, rb)
        GL.glRenderbufferStorage(GL.GL_RENDERBUFFER, GL.GL_DEPTH_COMPONENT24, size, size)
        GL.glFramebufferRenderbuffer(GL.GL_FRAMEBUFFER, GL.GL_DEPTH_ATTACHMENT, GL.GL_RENDERBUFFER, rb)

    def _program(self):
        GL = self.GL

        def sh(src, kind):
            s = GL.glCreateShader(kind)
            GL.glShaderSource(s, src)
            GL.glCompileShader(s)
            return s
        p = GL.glCreateProgram()
        GL.glAttachShader(p, sh(VS, GL.GL_VERTEX_SHADER))
        GL.glAttachShader(p, sh(FS, GL.GL_FRAGMENT_SHADER))
        GL.glLinkProgram(p)
        return p

    def render(self, mvp):
        """-> (H, W, 3) float: u, v, covered. Row 0 is the top of the screen."""
        GL = self.GL
        self.ctx.makeCurrent(self.surf)
        GL.glBindFramebuffer(GL.GL_FRAMEBUFFER, self.fbo)
        GL.glViewport(0, 0, self.size, self.size)
        GL.glClearColor(0, 0, 0, 0)
        GL.glEnable(GL.GL_DEPTH_TEST)
        GL.glDisable(GL.GL_CULL_FACE)
        GL.glClear(GL.GL_COLOR_BUFFER_BIT | GL.GL_DEPTH_BUFFER_BIT)
        GL.glUseProgram(self.prog)
        GL.glUniformMatrix4fv(GL.glGetUniformLocation(self.prog, "mvp"), 1, GL.GL_TRUE,
                              np.ascontiguousarray(mvp, np.float32))
        GL.glBindVertexArray(self.vao)
        GL.glDrawArrays(GL.GL_TRIANGLES, 0, self.count)
        GL.glFinish()
        data = GL.glReadPixels(0, 0, self.size, self.size, GL.GL_RGBA, GL.GL_FLOAT)
        img = np.frombuffer(data, np.float32).reshape(self.size, self.size, 4)[::-1]
        return img[..., :3].copy()


def flatten(meshes):
    pos = np.concatenate([m.positions[m.faces].reshape(-1, 3) for m in meshes])
    uv = np.concatenate([m.uvs[m.faces].reshape(-1, 2) for m in meshes])
    return pos, uv
