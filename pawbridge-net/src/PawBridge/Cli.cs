namespace PawBridge.App;

/// <summary>PawBridge without a window:
///   PawBridge convert PSD_DIR|FILE.spp OUT_DIR [options]</summary>
static class Cli
{
    const string Usage = """
        usage: PawBridge convert [-h] [--skip-hidden] [--hide HIDE] [--normal {opengl,directx}]
                                 [--materials MATERIALS] [--no-model] [--flat] psd_dir out_dir

        positional arguments:
          psd_dir               folder of Painter PSD exports, or a .spp project file
          out_dir

        options:
          -h, --help            show this help message and exit
          --skip-hidden         leave hidden layers out
          --hide HIDE           hide a layer by name (repeatable)
          --normal {opengl,directx}
                                normal map convention
          --materials MATERIALS
                                TextureSet=Material,... names to use in PawPaint
          --no-model            for an .spp, don't write model.obj
          --flat                for an .spp, export Painter's final result as one layer instead of rebuilding its layers
        """;

    static int Fail(string message)
    {
        Console.Error.WriteLine(Usage.Split('\n')[0].TrimEnd() + " ...");
        Console.Error.WriteLine("PawBridge convert: error: " + message);
        return 2;
    }

    public static int Convert(string[] args)
    {
        var positional = new List<string>();
        var hide = new List<string>();
        bool skipHidden = false, noModel = false, flat = false;
        string? normal = null, materials = null;
        for (int i = 0; i < args.Length; i++)
        {
            var a = args[i];
            string? Value()
            {
                int eq = a.IndexOf('=');
                if (a.StartsWith("--", StringComparison.Ordinal) && eq > 0) return a[(eq + 1)..];
                return i + 1 < args.Length ? args[++i] : null;
            }
            var name = a.StartsWith("--", StringComparison.Ordinal) && a.Contains('=') ? a[..a.IndexOf('=')] : a;
            switch (name)
            {
                case "-h": case "--help": Console.WriteLine(Usage); return 0;
                case "--skip-hidden": skipHidden = true; break;
                case "--no-model": noModel = true; break;
                case "--flat": flat = true; break;
                case "--hide": hide.Add(Value() ?? ""); break;
                case "--normal":
                    normal = Value();
                    if (normal is not ("opengl" or "directx")) return Fail($"argument --normal: invalid choice: '{normal}' (choose from 'opengl', 'directx')");
                    break;
                case "--materials": materials = Value(); break;
                default:
                    if (a.StartsWith("--", StringComparison.Ordinal)) return Fail("unrecognized arguments: " + a);
                    positional.Add(a);
                    break;
            }
        }
        if (positional.Count != 2) return Fail("the following arguments are required: psd_dir, out_dir");
        var (src, outDir) = (positional[0], positional[1]);
        Project proj;
        try
        {
            if (src.EndsWith(".spp", StringComparison.OrdinalIgnoreCase))
            {
                if (!File.Exists(src)) return Fail("no such file: " + src);
                proj = SppImport.Load(src, layers: !flat, log: Console.WriteLine);
            }
            else if (Directory.Exists(src)) proj = Project.FromFolder(src);
            else return Fail($"{src} is neither a folder of PSD exports nor an .spp file");
        }
        catch (Exception e) when (e is PawBridge.Spp.SppException or IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine("error: " + e.Message);
            return 1;
        }
        foreach (var w in proj.Warnings) Console.WriteLine("warning: " + w);
        if (proj.Sets.Count == 0) return 1;
        foreach (var ts in proj.Sets.Values)
            foreach (var n in ts.Nodes())
                if (n.Name != null && hide.Contains(n.Name)) n.UserVisible = false;
        var names = proj.Spp == null ? Names.CommonPrefixStrip(proj.SetNames) : proj.SetNames.ToDictionary(n => n, n => n);
        foreach (var pair in (materials ?? "").Split(','))
        {
            int eq = pair.IndexOf('=');
            if (eq >= 0) names[pair[..eq].Trim()] = pair[(eq + 1)..].Trim();
        }
        try
        {
            Bundle.ExportProject(proj, outDir, new Bundle.Options
            {
                Names = names, SkipHidden = skipHidden, NormalConvention = normal, WriteModel = !noModel, SppLayers = !flat,
            });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine("error: " + e.Message);
            return 1;
        }
        return 0;
    }
}
