using System.Text.RegularExpressions;

namespace PawBridge;

/// <summary>Files that ship with PawBridge (the PawPaint importer plugin), and installing it
/// into PawPaint.</summary>
public static class Resources
{
    public const string PluginName = "substance_import.lua";

    /// <summary>PawPaint's importer for PawBridge bundles (substance_import.lua), or null.</summary>
    public static byte[]? PluginBytes()
    {
        using var s = typeof(Resources).Assembly.GetManifestResourceStream(PluginName);
        if (s == null) return null;
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    /// <summary>Steam folders to look in. home overrides the user's home folder (tests).</summary>
    static List<string> SteamRoots(string? home)
    {
        home ??= Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsWindows())
        {
            var roots = new List<string>();
            try
            {
                using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
                if (k?.GetValue("SteamPath") is string sp) roots.Add(sp);
            }
            catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException) { }
            foreach (var env in new[] { "ProgramFiles(x86)", "ProgramFiles" })
                if (Environment.GetEnvironmentVariable(env) is { Length: > 0 } pf) roots.Add(Path.Combine(pf, "Steam"));
            return roots;
        }
        if (OperatingSystem.IsMacOS())
            return [Path.Combine(home, "Library", "Application Support", "Steam")];
        return [Path.Combine(home, ".local", "share", "Steam"), Path.Combine(home, ".steam", "steam"),
                Path.Combine(home, ".var", "app", "com.valvesoftware.Steam", ".local", "share", "Steam")];
    }

    /// <summary>PawPaint 'scripts' folders in the Steam libraries on this machine, most likely first.</summary>
    public static List<string> PawPaintScriptsDirs(string? home = null)
    {
        var libraries = new List<string>();
        foreach (var root in SteamRoots(home))
        {
            libraries.Add(root);
            string text;
            try { text = File.ReadAllText(Path.Combine(root, "steamapps", "libraryfolders.vdf")); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            foreach (Match m in Regex.Matches(text, "\"path\"\\s+\"([^\"]+)\""))
                libraries.Add(m.Groups[1].Value.Replace(@"\\", @"\"));
        }
        var found = new List<string>();
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var lib in libraries)
        {
            var d = Path.Combine(lib, "steamapps", "common", "PawPaint", "scripts");
            if (!Directory.Exists(d)) continue;
            string real;
            try { real = new DirectoryInfo(d).ResolveLinkTarget(true)?.FullName ?? Path.GetFullPath(d); }
            catch (IOException) { real = Path.GetFullPath(d); }
            if (seen.Add(real.TrimEnd(Path.DirectorySeparatorChar))) found.Add(d);
        }
        return found;
    }

    /// <summary>Copies substance_import.lua into a PawPaint scripts folder (replacing an older
    /// copy). Returns the installed file's path.</summary>
    public static string InstallPlugin(string scriptsDir)
    {
        var bytes = PluginBytes() ?? throw new FileNotFoundException($"this copy of PawBridge doesn't include {PluginName}");
        if (!Directory.Exists(scriptsDir)) throw new DirectoryNotFoundException($"no such folder: {scriptsDir}");
        var dst = Path.Combine(scriptsDir, PluginName);
        File.WriteAllBytes(dst, bytes);
        return dst;
    }
}
