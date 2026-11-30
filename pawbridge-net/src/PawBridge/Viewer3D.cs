using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.OpenGL;
using Avalonia.OpenGL.Controls;
using Avalonia.Platform;
using Avalonia.Threading;

namespace PawBridge.App;

/// <summary>The model, textured: orbit (left drag), pan (right/middle drag), zoom (wheel),
/// double-click resets. Draws with OpenGL 3 or OpenGL ES 3 (Windows' default, through ANGLE),
/// into a multisampled framebuffer of its own (so depth testing never depends on the
/// window's).</summary>
public sealed unsafe class Viewer3D : OpenGlControlBase
{
    public event Action<string>? Failed;
    public bool GlReady { get; private set; }
    public bool GlFailed { get; private set; }

    Model? model;
    Dictionary<string, (byte[] Rgb, int W, int H)> textures = [];
    bool dirtyMesh, dirtyTex;
    float yaw = 30, pitch = 20, dist = 3;
    Vector3 target;
    bool lit = true;
    Point? last;

    Gl? g;
    int prog;
    readonly List<(int Vao, int Count, Part Part, int[] Buffers)> parts = [];
    readonly Dictionary<string, int> glTex = [];
    int fbo, colorRb, depthRb, fbW, fbH, samples;
    TaskCompletionSource<WriteableBitmap?>? capture;

    const string VsBody = """
        in vec3 pos;
        in vec3 nrm;
        in vec2 uv;
        uniform mat4 mvp;
        out vec3 vN;
        out vec2 vUV;
        void main() { vN = nrm; vUV = uv; gl_Position = mvp * vec4(pos, 1.0); }
        """;
    const string FsBody = """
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
        """;

    // ---- public
    /// <summary>Shows a model, or nothing for null.</summary>
    public void SetModel(Model? m)
    {
        model = m;
        if (m != null)
        {
            target = m.Center;
            dist = m.Radius * 2.6f;
            dirtyMesh = true;
        }
        RequestNextFrameRendering();
    }

    public Model? CurrentModel => model;

    public void SetTextures(Dictionary<string, (byte[] Rgb, int W, int H)> tex)
    {
        textures = tex;
        dirtyTex = true;
        RequestNextFrameRendering();
    }

    public void SetLit(bool on)
    {
        lit = on;
        RequestNextFrameRendering();
    }

    public void ResetView()
    {
        if (model == null) return;
        yaw = 30;
        pitch = 20;
        target = model.Center;
        dist = model.Radius * 2.6f;
        RequestNextFrameRendering();
    }

    /// <summary>The next frame, as an image (for screenshots); null without OpenGL.</summary>
    public Task<WriteableBitmap?> CaptureAsync()
    {
        if (!GlReady || GlFailed) return Task.FromResult<WriteableBitmap?>(null);
        capture = new TaskCompletionSource<WriteableBitmap?>(TaskCreationOptions.RunContinuationsAsynchronously);
        RequestNextFrameRendering();
        return capture.Task;
    }

    void Fail(string what, Exception e)
    {
        if (GlFailed) return;
        GlFailed = true;
        var msg = $"{what}: {e.Message}";
        Dispatcher.UIThread.Post(() => Failed?.Invoke(msg));
        capture?.TrySetResult(null);
    }

    // ---- GL
    protected override void OnOpenGlInit(GlInterface gl)
    {
        try
        {
            g = new Gl(gl);
            var info = GlVersion;
            bool es = info.Type == GlProfileType.OpenGLES;
            string header = es ? "#version 300 es\nprecision highp float;\nprecision highp int;\n"
                               : info.Major > 3 || (info.Major == 3 && info.Minor >= 2) ? "#version 150\n" : "#version 130\n";
            prog = Program(header + VsBody, header + FsBody);
            int max;
            g.GetIntegerv(0x8D57, &max);   // GL_MAX_SAMPLES
            samples = Math.Min(4, Math.Max(0, max));
            GlReady = true;
        }
        catch (Exception e) when (e is InvalidOperationException or EntryPointNotFoundException or DllNotFoundException)
        {
            Fail("OpenGL 3 isn't available", e);
        }
    }

    int Shader(int kind, string src)
    {
        int s = g!.CreateShader(kind);
        var bytes = Encoding.UTF8.GetBytes(src + "\0");
        fixed (byte* p = bytes)
        {
            byte* ptr = p;
            int len = bytes.Length - 1;
            g.ShaderSource(s, 1, &ptr, &len);
        }
        g.CompileShader(s);
        int ok;
        g.GetShaderiv(s, 0x8B81, &ok);   // GL_COMPILE_STATUS
        if (ok == 0) throw new InvalidOperationException("shader: " + Log(s, true));
        return s;
    }

    string Log(int obj, bool shader)
    {
        var buf = new byte[4096];
        int n;
        fixed (byte* p = buf)
        {
            if (shader) g!.GetShaderInfoLog(obj, buf.Length, &n, p);
            else g!.GetProgramInfoLog(obj, buf.Length, &n, p);
        }
        return Encoding.UTF8.GetString(buf, 0, Math.Max(0, n)).Trim();
    }

    int Program(string vs, string fs)
    {
        int p = g!.CreateProgram();
        g.AttachShader(p, Shader(0x8B31, vs));   // GL_VERTEX_SHADER
        g.AttachShader(p, Shader(0x8B30, fs));   // GL_FRAGMENT_SHADER
        foreach (var (loc, name) in new[] { (0, "pos"), (1, "nrm"), (2, "uv") })
        {
            var b = Encoding.ASCII.GetBytes(name + "\0");
            fixed (byte* bp = b) g.BindAttribLocation(p, loc, bp);
        }
        g.LinkProgram(p);
        int ok;
        g.GetProgramiv(p, 0x8B82, &ok);   // GL_LINK_STATUS
        if (ok == 0) throw new InvalidOperationException("program: " + Log(p, false));
        return p;
    }

    int Uniform(string name)
    {
        var b = Encoding.ASCII.GetBytes(name + "\0");
        fixed (byte* p = b) return g!.GetUniformLocation(prog, p);
    }

    void UploadMesh()
    {
        foreach (var (vao, _, _, bufs) in parts)
        {
            int v = vao;
            g!.DeleteVertexArrays(1, &v);
            fixed (int* b = bufs) g.DeleteBuffers(bufs.Length, b);
        }
        parts.Clear();
        if (model == null) return;
        foreach (var part in model.Parts)
        {
            int vao;
            g!.GenVertexArrays(1, &vao);
            g.BindVertexArray(vao);
            var uvs = part.Uvs ?? new float[part.Corners * 2];
            var bufs = new int[3];
            var arrays = new (float[] Data, int N)[] { (part.Positions, 3), (part.Normals, 3), (uvs, 2) };
            for (int loc = 0; loc < 3; loc++)
            {
                int b;
                g.GenBuffers(1, &b);
                bufs[loc] = b;
                g.BindBuffer(0x8892, b);   // GL_ARRAY_BUFFER
                fixed (float* d = arrays[loc].Data)
                    g.BufferData(0x8892, (nint)(arrays[loc].Data.Length * 4), d, 0x88E4);   // GL_STATIC_DRAW
                g.EnableVertexAttribArray(loc);
                g.VertexAttribPointer(loc, arrays[loc].N, 0x1406, 0, 0, null);   // GL_FLOAT
            }
            g.BindVertexArray(0);
            parts.Add((vao, part.Corners, part, bufs));
        }
        dirtyMesh = false;
    }

    void UploadTextures()
    {
        foreach (var t in glTex.Values)
        {
            int id = t;
            g!.DeleteTextures(1, &id);
        }
        glTex.Clear();
        g!.PixelStorei(0x0CF5, 1);   // GL_UNPACK_ALIGNMENT
        foreach (var (name, (rgb, w, h)) in textures)
        {
            int t;
            g.GenTextures(1, &t);
            g.BindTexture(0x0DE1, t);   // GL_TEXTURE_2D
            fixed (byte* p = rgb) g.TexImage2D(0x0DE1, 0, 0x8051, w, h, 0, 0x1907, 0x1401, p);   // RGB8, RGB, UNSIGNED_BYTE
            g.GenerateMipmap(0x0DE1);
            g.TexParameteri(0x0DE1, 0x2801, 0x2703);   // MIN_FILTER: LINEAR_MIPMAP_LINEAR
            g.TexParameteri(0x0DE1, 0x2800, 0x2601);   // MAG_FILTER: LINEAR
            glTex[name] = t;
        }
        dirtyTex = false;
    }

    void EnsureFramebuffer(int w, int h)
    {
        if (fbo != 0 && fbW == w && fbH == h) return;
        DeleteFramebuffer();
        int f, c, d;
        g!.GenFramebuffers(1, &f);
        g.GenRenderbuffers(1, &c);
        g.GenRenderbuffers(1, &d);
        g.BindFramebuffer(0x8D40, f);
        g.BindRenderbuffer(0x8D41, c);
        if (samples > 0) g.RenderbufferStorageMultisample(0x8D41, samples, 0x8058, w, h);   // RGBA8
        else g.RenderbufferStorage(0x8D41, 0x8058, w, h);
        g.FramebufferRenderbuffer(0x8D40, 0x8CE0, 0x8D41, c);   // COLOR_ATTACHMENT0
        g.BindRenderbuffer(0x8D41, d);
        if (samples > 0) g.RenderbufferStorageMultisample(0x8D41, samples, 0x81A6, w, h);   // DEPTH_COMPONENT24
        else g.RenderbufferStorage(0x8D41, 0x81A6, w, h);
        g.FramebufferRenderbuffer(0x8D40, 0x8D00, 0x8D41, d);   // DEPTH_ATTACHMENT
        if (g.CheckFramebufferStatus(0x8D40) != 0x8CD5)
        {
            if (samples > 0)
            {
                // no multisampling here: try again without
                (fbo, colorRb, depthRb) = (f, c, d);
                DeleteFramebuffer();
                samples = 0;
                EnsureFramebuffer(w, h);
                return;
            }
            throw new InvalidOperationException("the 3D view's framebuffer is incomplete");
        }
        (fbo, colorRb, depthRb, fbW, fbH) = (f, c, d, w, h);
    }

    void DeleteFramebuffer()
    {
        if (fbo == 0) return;
        int f = fbo, c = colorRb, d = depthRb;
        g!.DeleteFramebuffers(1, &f);
        g.DeleteRenderbuffers(1, &c);
        g.DeleteRenderbuffers(1, &d);
        fbo = colorRb = depthRb = 0;
    }

    protected override void OnOpenGlRender(GlInterface gl, int fb)
    {
        if (!GlReady || GlFailed || g == null) return;
        try { Paint(fb); }
        catch (Exception e) when (e is InvalidOperationException or AccessViolationException or NullReferenceException)
        {
            Fail("The 3D view stopped drawing", e);
        }
    }

    static float Radians(float d) => d * MathF.PI / 180f;

    /// <summary>Row-major projection, as the Python viewer built it.</summary>
    static float[] Perspective(float fov, float aspect, float near, float far)
    {
        float f = 1f / MathF.Tan(Radians(fov) / 2);
        var m = new float[16];
        m[0] = f / aspect;
        m[5] = f;
        m[10] = (far + near) / (near - far);
        m[11] = 2 * far * near / (near - far);
        m[14] = -1;
        return m;
    }

    static float[] LookAt(Vector3 eye, Vector3 tgt, Vector3 up)
    {
        var f = Vector3.Normalize(tgt - eye);
        var s = Vector3.Cross(f, up);
        s /= Math.Max(s.Length(), 1e-9f);
        var u = Vector3.Cross(s, f);
        float[] m = [s.X, s.Y, s.Z, 0, u.X, u.Y, u.Z, 0, -f.X, -f.Y, -f.Z, 0, 0, 0, 0, 1];
        m[3] = -Vector3.Dot(s, eye);
        m[7] = -Vector3.Dot(u, eye);
        m[11] = Vector3.Dot(f, eye);
        return m;
    }

    static float[] Mul(float[] a, float[] b)
    {
        var o = new float[16];
        for (int r = 0; r < 4; r++)
            for (int c = 0; c < 4; c++)
                for (int k = 0; k < 4; k++) o[r * 4 + c] += a[r * 4 + k] * b[k * 4 + c];
        return o;
    }

    void Paint(int fb)
    {
        double scaling = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        int w = Math.Max(1, (int)(Bounds.Width * scaling)), h = Math.Max(1, (int)(Bounds.Height * scaling));
        EnsureFramebuffer(w, h);
        g!.BindFramebuffer(0x8D40, fbo);
        g.Viewport(0, 0, w, h);
        g.Enable(0x0B71);   // DEPTH_TEST
        g.DepthFunc(0x0201);   // LESS
        g.ClearColor(0.16f, 0.17f, 0.19f, 1f);
        g.Clear(0x4000 | 0x0100);
        if (model != null)
        {
            if (dirtyMesh) UploadMesh();
            if (dirtyTex) UploadTextures();
            float r = model.Radius;
            float cy = MathF.Cos(Radians(pitch)), sy = MathF.Sin(Radians(pitch));
            var eye = target + dist * new Vector3(cy * MathF.Sin(Radians(yaw)), sy, cy * MathF.Cos(Radians(yaw)));
            var view = LookAt(eye, target, Vector3.UnitY);
            var proj = Perspective(40f, w / (float)h, Math.Max(r * 0.01f, 1e-4f), r * 100 + dist);
            var mvp = Mul(proj, view);
            var colMajor = new float[16];
            for (int i = 0; i < 4; i++) for (int j = 0; j < 4; j++) colMajor[j * 4 + i] = mvp[i * 4 + j];
            var light = (eye - target) / Math.Max((eye - target).Length(), 1e-9f) + new Vector3(0.3f, 0.5f, 0f);
            g.UseProgram(prog);
            fixed (float* m = colMajor) g.UniformMatrix4fv(Uniform("mvp"), 1, 0, m);
            g.Uniform3f(Uniform("lightDir"), light.X, light.Y, light.Z);
            g.Uniform1i(Uniform("lit"), lit ? 1 : 0);
            g.Uniform1i(Uniform("tex"), 0);
            g.ActiveTexture(0x84C0);   // TEXTURE0
            int hasTex = Uniform("hasTex");
            foreach (var (vao, count, part, _) in parts)
            {
                bool has = glTex.TryGetValue(part.Material, out var t) && part.Uvs != null;
                g.Uniform1i(hasTex, has ? 1 : 0);
                if (has) g.BindTexture(0x0DE1, t);
                g.BindVertexArray(vao);
                g.DrawArrays(0x0004, 0, count);   // TRIANGLES
            }
            g.BindVertexArray(0);
            g.UseProgram(0);
        }
        // resolve into the window's framebuffer
        g.BindFramebuffer(0x8CA8, fbo);   // READ
        g.BindFramebuffer(0x8CA9, fb);    // DRAW
        g.BlitFramebuffer(0, 0, w, h, 0, 0, w, h, 0x4000, 0x2600);   // COLOR, NEAREST
        g.BindFramebuffer(0x8D40, fb);
        g.Disable(0x0B71);
        if (capture != null)
        {
            var px = new byte[w * h * 4];
            g.PixelStorei(0x0D05, 1);   // PACK_ALIGNMENT
            fixed (byte* p = px) g.ReadPixels(0, 0, w, h, 0x1908, 0x1401, p);   // RGBA, UNSIGNED_BYTE
            var flipped = new byte[px.Length];
            for (int y = 0; y < h; y++) Array.Copy(px, (h - 1 - y) * w * 4, flipped, y * w * 4, w * 4);
            var tcs = capture;
            capture = null;
            Dispatcher.UIThread.Post(() => tcs.TrySetResult(Bitmaps.FromBytes(flipped, w, h, 4)));
        }
    }

    protected override void OnOpenGlDeinit(GlInterface gl)
    {
        if (g == null) return;
        try
        {
            DeleteFramebuffer();
            dirtyMesh = false;
            var keep = model;
            model = null;
            UploadMesh();
            model = keep;
            foreach (var t in glTex.Values) { int id = t; g.DeleteTextures(1, &id); }
            glTex.Clear();
            if (prog != 0) g.DeleteProgram(prog);
        }
        catch (Exception e) when (e is InvalidOperationException or AccessViolationException) { }
        // a new context (the control re-attached) gets everything again
        prog = 0;
        GlReady = false;
        dirtyMesh = dirtyTex = true;
        g = null;
    }

    // ---- mouse
    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (e.ClickCount == 2) { ResetView(); return; }
        last = e.GetPosition(this);
        e.Pointer.Capture(this);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (last is not { } l || model == null) return;
        var p = e.GetPosition(this);
        var d = p - l;
        last = p;
        var props = e.GetCurrentPoint(this).Properties;
        if (props.IsLeftButtonPressed)
        {
            yaw -= (float)d.X * 0.5f;
            pitch = Math.Clamp(pitch + (float)d.Y * 0.5f, -89f, 89f);
        }
        else if (props.IsRightButtonPressed || props.IsMiddleButtonPressed)
        {
            float yr = Radians(yaw);
            var right = new Vector3(MathF.Cos(yr), 0, -MathF.Sin(yr));
            float k = dist * 0.0015f;
            target = target - right * (float)d.X * k + Vector3.UnitY * (float)d.Y * k;
        }
        RequestNextFrameRendering();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        last = null;
        e.Pointer.Capture(null);
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (model == null) return;
        dist *= MathF.Pow(0.9f, (float)e.Delta.Y);
        dist = Math.Max(model.Radius * 0.05f, dist);
        RequestNextFrameRendering();
        e.Handled = true;
    }
}

/// <summary>The OpenGL entry points the viewer uses, looked up through Avalonia's context.</summary>
public sealed unsafe class Gl
{
    public readonly delegate* unmanaged<int, int*, void> GetIntegerv;
    public readonly delegate* unmanaged<int, int> CreateShader;
    public readonly delegate* unmanaged<int, int, byte**, int*, void> ShaderSource;
    public readonly delegate* unmanaged<int, void> CompileShader;
    public readonly delegate* unmanaged<int, int, int*, void> GetShaderiv;
    public readonly delegate* unmanaged<int, int, int*, byte*, void> GetShaderInfoLog;
    public readonly delegate* unmanaged<int> CreateProgram;
    public readonly delegate* unmanaged<int, int, void> AttachShader;
    public readonly delegate* unmanaged<int, int, byte*, void> BindAttribLocation;
    public readonly delegate* unmanaged<int, void> LinkProgram;
    public readonly delegate* unmanaged<int, int, int*, void> GetProgramiv;
    public readonly delegate* unmanaged<int, int, int*, byte*, void> GetProgramInfoLog;
    public readonly delegate* unmanaged<int, void> UseProgram;
    public readonly delegate* unmanaged<int, void> DeleteProgram;
    public readonly delegate* unmanaged<int, byte*, int> GetUniformLocation;
    public readonly delegate* unmanaged<int, int, byte, float*, void> UniformMatrix4fv;
    public readonly delegate* unmanaged<int, float, float, float, void> Uniform3f;
    public readonly delegate* unmanaged<int, int, void> Uniform1i;
    public readonly delegate* unmanaged<int, int*, void> GenVertexArrays;
    public readonly delegate* unmanaged<int, void> BindVertexArray;
    public readonly delegate* unmanaged<int, int*, void> DeleteVertexArrays;
    public readonly delegate* unmanaged<int, int*, void> GenBuffers;
    public readonly delegate* unmanaged<int, int, void> BindBuffer;
    public readonly delegate* unmanaged<int, nint, void*, int, void> BufferData;
    public readonly delegate* unmanaged<int, int*, void> DeleteBuffers;
    public readonly delegate* unmanaged<int, void> EnableVertexAttribArray;
    public readonly delegate* unmanaged<int, int, int, byte, int, void*, void> VertexAttribPointer;
    public readonly delegate* unmanaged<int, int, int, void> DrawArrays;
    public readonly delegate* unmanaged<int, int*, void> GenTextures;
    public readonly delegate* unmanaged<int, int, void> BindTexture;
    public readonly delegate* unmanaged<int, int, int, int, int, int, int, int, void*, void> TexImage2D;
    public readonly delegate* unmanaged<int, int, int, void> TexParameteri;
    public readonly delegate* unmanaged<int, void> GenerateMipmap;
    public readonly delegate* unmanaged<int, int, void> PixelStorei;
    public readonly delegate* unmanaged<int, void> ActiveTexture;
    public readonly delegate* unmanaged<int, int*, void> DeleteTextures;
    public readonly delegate* unmanaged<int, int*, void> GenFramebuffers;
    public readonly delegate* unmanaged<int, int, void> BindFramebuffer;
    public readonly delegate* unmanaged<int, int*, void> DeleteFramebuffers;
    public readonly delegate* unmanaged<int, int> CheckFramebufferStatus;
    public readonly delegate* unmanaged<int, int, int, int, void> FramebufferRenderbuffer;
    public readonly delegate* unmanaged<int, int*, void> GenRenderbuffers;
    public readonly delegate* unmanaged<int, int, void> BindRenderbuffer;
    public readonly delegate* unmanaged<int, int*, void> DeleteRenderbuffers;
    public readonly delegate* unmanaged<int, int, int, int, void> RenderbufferStorage;
    public readonly delegate* unmanaged<int, int, int, int, int, void> RenderbufferStorageMultisample;
    public readonly delegate* unmanaged<int, int, int, int, int, int, int, int, int, int, void> BlitFramebuffer;
    public readonly delegate* unmanaged<int, int, int, int, int, int, void*, void> ReadPixels;
    public readonly delegate* unmanaged<int, int, int, int, void> Viewport;
    public readonly delegate* unmanaged<float, float, float, float, void> ClearColor;
    public readonly delegate* unmanaged<int, void> Clear;
    public readonly delegate* unmanaged<int, void> Enable;
    public readonly delegate* unmanaged<int, void> Disable;
    public readonly delegate* unmanaged<int, void> DepthFunc;

    public Gl(GlInterface gl)
    {
        nint P(string name)
        {
            nint p = gl.GetProcAddress(name);
            if (p == 0) throw new InvalidOperationException(name + " isn't available");
            return p;
        }
        GetIntegerv = (delegate* unmanaged<int, int*, void>)P("glGetIntegerv");
        CreateShader = (delegate* unmanaged<int, int>)P("glCreateShader");
        ShaderSource = (delegate* unmanaged<int, int, byte**, int*, void>)P("glShaderSource");
        CompileShader = (delegate* unmanaged<int, void>)P("glCompileShader");
        GetShaderiv = (delegate* unmanaged<int, int, int*, void>)P("glGetShaderiv");
        GetShaderInfoLog = (delegate* unmanaged<int, int, int*, byte*, void>)P("glGetShaderInfoLog");
        CreateProgram = (delegate* unmanaged<int>)P("glCreateProgram");
        AttachShader = (delegate* unmanaged<int, int, void>)P("glAttachShader");
        BindAttribLocation = (delegate* unmanaged<int, int, byte*, void>)P("glBindAttribLocation");
        LinkProgram = (delegate* unmanaged<int, void>)P("glLinkProgram");
        GetProgramiv = (delegate* unmanaged<int, int, int*, void>)P("glGetProgramiv");
        GetProgramInfoLog = (delegate* unmanaged<int, int, int*, byte*, void>)P("glGetProgramInfoLog");
        UseProgram = (delegate* unmanaged<int, void>)P("glUseProgram");
        DeleteProgram = (delegate* unmanaged<int, void>)P("glDeleteProgram");
        GetUniformLocation = (delegate* unmanaged<int, byte*, int>)P("glGetUniformLocation");
        UniformMatrix4fv = (delegate* unmanaged<int, int, byte, float*, void>)P("glUniformMatrix4fv");
        Uniform3f = (delegate* unmanaged<int, float, float, float, void>)P("glUniform3f");
        Uniform1i = (delegate* unmanaged<int, int, void>)P("glUniform1i");
        GenVertexArrays = (delegate* unmanaged<int, int*, void>)P("glGenVertexArrays");
        BindVertexArray = (delegate* unmanaged<int, void>)P("glBindVertexArray");
        DeleteVertexArrays = (delegate* unmanaged<int, int*, void>)P("glDeleteVertexArrays");
        GenBuffers = (delegate* unmanaged<int, int*, void>)P("glGenBuffers");
        BindBuffer = (delegate* unmanaged<int, int, void>)P("glBindBuffer");
        BufferData = (delegate* unmanaged<int, nint, void*, int, void>)P("glBufferData");
        DeleteBuffers = (delegate* unmanaged<int, int*, void>)P("glDeleteBuffers");
        EnableVertexAttribArray = (delegate* unmanaged<int, void>)P("glEnableVertexAttribArray");
        VertexAttribPointer = (delegate* unmanaged<int, int, int, byte, int, void*, void>)P("glVertexAttribPointer");
        DrawArrays = (delegate* unmanaged<int, int, int, void>)P("glDrawArrays");
        GenTextures = (delegate* unmanaged<int, int*, void>)P("glGenTextures");
        BindTexture = (delegate* unmanaged<int, int, void>)P("glBindTexture");
        TexImage2D = (delegate* unmanaged<int, int, int, int, int, int, int, int, void*, void>)P("glTexImage2D");
        TexParameteri = (delegate* unmanaged<int, int, int, void>)P("glTexParameteri");
        GenerateMipmap = (delegate* unmanaged<int, void>)P("glGenerateMipmap");
        PixelStorei = (delegate* unmanaged<int, int, void>)P("glPixelStorei");
        ActiveTexture = (delegate* unmanaged<int, void>)P("glActiveTexture");
        DeleteTextures = (delegate* unmanaged<int, int*, void>)P("glDeleteTextures");
        GenFramebuffers = (delegate* unmanaged<int, int*, void>)P("glGenFramebuffers");
        BindFramebuffer = (delegate* unmanaged<int, int, void>)P("glBindFramebuffer");
        DeleteFramebuffers = (delegate* unmanaged<int, int*, void>)P("glDeleteFramebuffers");
        CheckFramebufferStatus = (delegate* unmanaged<int, int>)P("glCheckFramebufferStatus");
        FramebufferRenderbuffer = (delegate* unmanaged<int, int, int, int, void>)P("glFramebufferRenderbuffer");
        GenRenderbuffers = (delegate* unmanaged<int, int*, void>)P("glGenRenderbuffers");
        BindRenderbuffer = (delegate* unmanaged<int, int, void>)P("glBindRenderbuffer");
        DeleteRenderbuffers = (delegate* unmanaged<int, int*, void>)P("glDeleteRenderbuffers");
        RenderbufferStorage = (delegate* unmanaged<int, int, int, int, void>)P("glRenderbufferStorage");
        RenderbufferStorageMultisample = (delegate* unmanaged<int, int, int, int, int, void>)P("glRenderbufferStorageMultisample");
        BlitFramebuffer = (delegate* unmanaged<int, int, int, int, int, int, int, int, int, int, void>)P("glBlitFramebuffer");
        ReadPixels = (delegate* unmanaged<int, int, int, int, int, int, void*, void>)P("glReadPixels");
        Viewport = (delegate* unmanaged<int, int, int, int, void>)P("glViewport");
        ClearColor = (delegate* unmanaged<float, float, float, float, void>)P("glClearColor");
        Clear = (delegate* unmanaged<int, void>)P("glClear");
        Enable = (delegate* unmanaged<int, void>)P("glEnable");
        Disable = (delegate* unmanaged<int, void>)P("glDisable");
        DepthFunc = (delegate* unmanaged<int, void>)P("glDepthFunc");
    }
}
