using System.Runtime.InteropServices;
using Avalonia;

namespace PawBridge.App;

/// <summary>PawBridge: turns Substance 3D Painter projects and layered PSD exports into
/// PawPaint layer bundles.
///   PawBridge [--psd DIR] [--spp FILE] [--model FILE]      open the app
///   PawBridge convert PSD_DIR|FILE.spp OUT_DIR             no window</summary>
public static class Program
{
    public static GuiOptions Options = new();

    [STAThread]
    public static int Main(string[] args)
    {
        AttachConsole();
        if (args.Length > 0 && args[0] == "convert")
            return Cli.Convert(args[1..]);
        var parsed = GuiOptions.Parse(args);
        if (parsed == null) return 2;
        Options = parsed;
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .With(new X11PlatformOptions { RenderingMode = [X11RenderingMode.Glx, X11RenderingMode.Egl, X11RenderingMode.Software] })
            .With(new Win32PlatformOptions { RenderingMode = [Win32RenderingMode.AngleEgl, Win32RenderingMode.Wgl, Win32RenderingMode.Software] })
            .LogToTrace();

    [DllImport("kernel32.dll")]
    static extern bool AttachConsole(int processId);

    [DllImport("kernel32.dll")]
    static extern nint GetStdHandle(int which);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern nint CreateFileW(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    /// <summary>The Windows build is a windowed app, so `PawBridge.exe convert` started from a
    /// console would print nothing. Write to that console, unless the output already goes
    /// somewhere (redirected to a file or a pipe).</summary>
    static void AttachConsole()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            nint h = GetStdHandle(-11);   // STD_OUTPUT_HANDLE
            if (h != 0 && h != -1) return;
            if (!AttachConsole(-1)) return;   // ATTACH_PARENT_PROCESS
            nint con = CreateFileW("CONOUT$", 0xC0000000, 3, 0, 3, 0, 0);   // read/write, shared, OPEN_EXISTING
            if (con == 0 || con == -1) return;
            var w = new StreamWriter(new FileStream(new Microsoft.Win32.SafeHandles.SafeFileHandle(con, true), FileAccess.Write)) { AutoFlush = true };
            Console.SetOut(w);
            Console.SetError(w);
        }
        catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException or IOException) { }
    }
}

public sealed class GuiOptions
{
    public string? Psd, Spp, Model, Screenshot;
    public List<string> Hide = [];
    public string Tab = "3d";

    public static GuiOptions? Parse(string[] args)
    {
        var o = new GuiOptions();
        for (int i = 0; i < args.Length; i++)
        {
            string? Next() => i + 1 < args.Length ? args[++i] : null;
            switch (args[i])
            {
                case "--psd": o.Psd = Next(); break;
                case "--spp": o.Spp = Next(); break;
                case "--model": o.Model = Next(); break;
                case "--hide": if (Next() is { } h) o.Hide.Add(h); break;
                case "--screenshot": o.Screenshot = Next(); break;
                case "--tab": o.Tab = Next() == "2d" ? "2d" : "3d"; break;
                case "-h":
                case "--help":
                    Console.WriteLine("usage: PawBridge [--psd DIR] [--spp FILE.spp] [--model FILE] [--hide NAME] [--tab {3d,2d}] [--screenshot PNG]\n" +
                                      "       PawBridge convert PSD_DIR|FILE.spp OUT_DIR [options]   (PawBridge convert --help)");
                    return null;
                default:
                    // a file or folder opened with the app (double-click, "Open with")
                    var a = args[i];
                    if (a.EndsWith(".spp", StringComparison.OrdinalIgnoreCase)) o.Spp = a;
                    else if (Directory.Exists(a)) o.Psd = a;
                    else if (File.Exists(a)) o.Model = a;
                    else
                    {
                        Console.Error.WriteLine("PawBridge: unknown argument " + a);
                        return null;
                    }
                    break;
            }
        }
        return o;
    }
}
