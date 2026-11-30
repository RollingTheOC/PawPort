using System.Text.Json.Nodes;
using PawBridge.Spp;
using static PawBridge.Tests.Grid;
using Fx = PawBridge.Tests.MakeFixtures;
using SW = PawBridge.Tests.SppWriter;

namespace PawBridge.Tests;

/// <summary>End-to-end tests for PawBridge (no window needed), ported from the Python
/// version's tests/test_pawbridge.py, plus the window tests (GuiTests) and, given .spp files,
/// the checks on real projects (RealSpp).
///     PawBridge.Tests                     all tests, files in a new temp folder
///     PawBridge.Tests --spp FILE.spp ...  also check real Painter projects
///     PawBridge.Tests --only gui|core     one group
///     PawBridge.Tests --only fixtures --out DIR   only write the test files</summary>
static class Program
{
    static int failures;

    public static void Check(bool ok, string what)
    {
        if (ok) return;
        failures++;
        Console.WriteLine("FAILED: " + what);
        throw new CheckFailed(what);
    }

    sealed class CheckFailed(string m) : Exception(m);

    static int Main(string[] args)
    {
        var real = new List<string>();
        string? only = null, outDir = null;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--spp" && i + 1 < args.Length) real.Add(args[++i]);
            else if (args[i] == "--only" && i + 1 < args.Length) only = args[++i];
            else if (args[i] == "--out" && i + 1 < args.Length) outDir = args[++i];
        }
        var tmp = outDir ?? Path.Combine(Path.GetTempPath(), "pawbridge_tests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmp);
        if (only == "fixtures")   // just write the test files (for checking a build by hand or in CI)
        {
            MakeFixtures.Write(tmp);
            return 0;
        }
        var groups = new List<(string Name, Action Run)>();
        if (only is null or "core")
        {
            groups.Add(("core", () => CoreTests.Run(tmp)));
            groups.Add(("regressions", () => CoreTests.Regressions(tmp)));
            groups.Add(("sim", () => CoreTests.Sim(tmp)));
            groups.Add(("spp format 0", () => CoreTests.Spp(tmp, 0)));
            groups.Add(("spp format 1", () => CoreTests.Spp(tmp, 1)));
            groups.Add(("spp folders", () => CoreTests.SppFolders(tmp)));
        }
        if (only is null or "gui") groups.Add(("gui", () => GuiTests.Run(Path.Combine(tmp, "gui"))));
        foreach (var r in real) groups.Add(("real " + Path.GetFileName(r), () => RealSpp.Run(r)));
        foreach (var (name, run) in groups)
        {
            try
            {
                run();
                Console.WriteLine($"ok: {name}");
            }
            catch (CheckFailed) { Console.WriteLine($"FAILED: {name}"); }
            catch (Exception e)
            {
                failures++;
                Console.WriteLine($"FAILED: {name}: {e}");
            }
        }
        Console.WriteLine(failures == 0 ? $"ALL PAWBRIDGE TESTS PASSED (files in {tmp})" : $"{failures} FAILURE(S) (files in {tmp})");
        return failures == 0 ? 0 : 1;
    }
}

static class CoreTests
{
    const int S = Fx.S;
    static void Check(bool ok, string what) => Program.Check(ok, what);

    static double Q(double a) => Math.Round(Clip(a) * 255, MidpointRounding.ToEven) / 255.0;   // the PSD stores 8-bit values

    /// <summary>Body base color worked out by hand from the fixture definition.</summary>
    static double[] Reference(bool scratches = true, bool folderMask = true, bool glow = true)
    {
        var o = new double[S * S * 3];
        var b = Fx.Body;
        for (int i = 0; i < S * S; i++)
        {
            double x = Fx.Xx[i], y = Fx.Yy[i];
            double circle = Q(Clip(1.5 - Math.Sqrt(Math.Pow(x - 0.5, 2) + Math.Pow(y - 0.5, 2)) * 4));
            for (int c = 0; c < 3; c++)
            {
                double v = Q(b["base"][c]);
                if (scratches)
                {
                    double a = circle * Q(Clip(y * 1.4));
                    if (folderMask) a *= x < 0.75 ? 1 : 0;
                    v += (Q(b["scratch"][c]) - v) * a;
                }
                double ag = Q(Clip(x)) * (150 / 255.0);
                v += (v * Q(b["grime"][c]) - v) * ag;
                if (glow)
                {
                    double st = Q((Math.Sin(x * 40) > 0 ? 1 : 0) * (y > 0.6 ? 1 : 0) * 0.5);
                    v += (Blending.Blend("color_dodge", (float)v, (float)Q(b["glow"][c])) - v) * st;
                }
                o[i * 3 + c] = Clip(v);
            }
        }
        return o;
    }

    static double MaxErr(ImageF img, double[] want)
    {
        double e = 0;
        for (int i = 0; i < want.Length; i++) e = Math.Max(e, Math.Abs(img.Data[i] - want[i]));
        return e;
    }

    static LayerNode Find(TextureSet ts, string name) => ts.Nodes().First(n => n.Name == name);
    static JsonNode Json(string path) => JsonNode.Parse(File.ReadAllText(path))!;
    static Dictionary<string, JsonNode> ByName(JsonNode man) =>
        man["layers"]!.AsArray().GroupBy(l => (string)l!["name"]!).ToDictionary(g => g.Key, g => g.Last()!);
    static void Quiet(string _) { }

    public static void Run(string tmp)
    {
        Fx.Write(tmp);
        var psdDir = Path.Combine(tmp, "psd");

        // File names
        Check(Names.ParseFilename("Robot_Body_BaseColor.psd") is { Set: "Robot_Body", Channel: "albedo", Tile: 1001 }, "parse BaseColor");
        Check(Names.ParseFilename("Robot_Body_Normal_DirectX.1002.psd") == new Names.Parsed("Robot_Body", "normal", 1002, "directx"), "parse normal tile");
        Check(Names.ParseFilename("Hero_Skin_Opacity.psd")?.Channel == "opacity", "parse custom channel");

        var proj = Project.FromFolder(psdDir);
        Check(proj.SetNames.SequenceEqual(["Robot_Body", "Robot_Head"]), "texture sets: " + string.Join(",", proj.SetNames));
        var ts = proj.Sets["Robot_Body"];
        Check(ts.Channels.SequenceEqual(["albedo", "roughness", "height"]), "channels: " + string.Join(",", ts.Channels));
        var tree = ts.Nodes().Select(n => (n.Name, n.IsGroup, n.Parent?.Name)).ToList();
        Console.WriteLine("tree: " + string.Join(" ", tree));
        Check(tree.SequenceEqual([("Base", false, null), ("Wear", true, null), ("Scratches", false, "Wear"), ("Decal", false, "Wear"),
                                  ("Grime", false, null), ("Glow", false, null)]), "layer tree");
        Check(!Find(ts, "Decal").Visible, "Decal hidden");
        Check(Find(ts, "Wear").HasMask && Find(ts, "Scratches").HasMask && !Find(ts, "Base").HasMask, "masks");
        Check(Find(ts, "Grime").Blend["albedo"] == "multiply", "Grime multiply");
        Check(Find(ts, "Scratches").Sources.Keys.ToHashSet().SetEquals(["albedo", "roughness", "height"]), "Scratches channels");

        // Preview compositing matches the hand-worked result
        var pv = new Previewer(ts);
        double err = MaxErr(pv.Composite("albedo"), Reference());
        Console.WriteLine($"composite error {err:F4}");
        Check(err < 2 / 255.0, "composite error " + err);

        // Hiding a layer / turning off a folder mask
        Find(ts, "Scratches").UserVisible = false;
        double e2 = MaxErr(new Previewer(ts).Composite("albedo"), Reference(scratches: false));
        Find(ts, "Scratches").UserVisible = true;
        Find(ts, "Wear").MaskEnabled = false;
        double e3 = MaxErr(new Previewer(ts).Composite("albedo"), Reference(folderMask: false));
        Find(ts, "Wear").MaskEnabled = true;
        Find(ts, "Wear").UserVisible = false;
        double e4 = MaxErr(new Previewer(ts).Composite("albedo"), Reference(scratches: false));
        Find(ts, "Wear").UserVisible = true;
        Console.WriteLine($"toggle errors {e2:F4} {e3:F4} {e4:F4}");
        Check(Math.Max(e2, Math.Max(e3, e4)) < 2 / 255.0, "toggle errors");

        // Layer alpha comes through as alpha
        var rgba = new Previewer(ts).LayerRgba(Find(ts, "Scratches"), "albedo")!;
        double ae = 0;
        for (int i = 0; i < S * S; i++)
            ae = Math.Max(ae, Math.Abs(rgba.Data[i * 4 + 3] - Clip(1.5 - Math.Sqrt(Math.Pow(Fx.Xx[i] - 0.5, 2) + Math.Pow(Fx.Yy[i] - 0.5, 2)) * 4)));
        Check(ae < 2 / 255.0, "layer alpha " + ae);

        // Export, then rebuild PawPaint-style (Glow hidden: PawPaint has no Color Dodge)
        Find(ts, "Glow").UserVisible = false;
        var outDir = Path.Combine(tmp, "bundle");
        var index = Bundle.ExportProject(proj, outDir, new() { Names = new() { ["Robot_Body"] = "Body", ["Robot_Head"] = "Head" }, Log = Quiet });
        Check(index["textureSets"]!.AsArray().Select(t => (string)t!["name"]!).SequenceEqual(["Body", "Head"]), "index names");
        var man = Json(Path.Combine(outDir, "Body", "manifest.json"));
        var by = ByName(man);
        Check(by["Glow"]["visible"]!.GetValue<bool>() == false && by["Decal"]["visible"]!.GetValue<bool>() == false, "hidden layers exported off");
        Check((string)by["Grime"]["blendMode"]! == "Multiply" && Math.Abs(by["Grime"]["opacity"]!.GetValue<double>() - 150 / 255.0) < 1e-3, "Grime");
        Check(by["Scratches"]["parent"]!.GetValue<int>() == 2 && (string)man["layers"]![1]!["type"]! == "Folder", "Scratches in Wear");
        Check((string)by["Scratches"]["channelOverrides"]!["height"]!["blendMode"]! == "Replace", "height Replace");
        Check(man["substance"]!["notes"]!.AsArray().Any(n => ((string)n!).Contains("color_dodge")), "color_dodge note");
        var rebuilt = PawPaintSim.Composite(Path.Combine(outDir, "Body"), "albedo", S, S, [0.5f, 0.5f, 0.5f]);
        double e5 = MaxErr(rebuilt, Reference(glow: false));
        Console.WriteLine($"bundle rebuild error {e5:F4}");
        Check(e5 < 3 / 255.0, "bundle rebuild error " + e5);

        // A folder with a mode: its layers take the mode (PawPaint would blend the folder
        // over the whole texture).
        var wear = Find(ts, "Wear");
        var saved = wear.Blend;
        wear.Blend = new() { ["albedo"] = "multiply" };
        var out3 = Path.Combine(tmp, "bundle_folder_mode");
        Bundle.ExportProject(proj, out3, new() { Names = new() { ["Robot_Body"] = "Body" }, Only = ["Robot_Body"], Log = Quiet });
        var man3 = Json(Path.Combine(out3, "Body", "manifest.json"));
        var by3 = ByName(man3);
        Check((string)by3["Wear"]["blendMode"]! == "Normal" && (string)by3["Scratches"]["blendMode"]! == "Multiply", "folder mode pushed down");
        Check((string)by3["Scratches"]["channelOverrides"]!["height"]!["blendMode"]! == "Replace", "height stays Replace");
        Check((string)by3["Grime"]["blendMode"]! == "Multiply" && (string)by3["Base"]["blendMode"]! == "Normal", "others unchanged");
        Check(man3["substance"]!["notes"]!.AsArray().Any(n => ((string)n!).Contains("Wear") && ((string)n!).Contains("multiply")), "folder note");
        var pv3 = new Previewer(ts);
        var pushed = pv3.Composite("albedo");
        wear.Blend = saved;
        var sim3 = PawPaintSim.Composite(Path.Combine(out3, "Body"), "albedo", pv3.Pw, pv3.Ph, [0.5f, 0.5f, 0.5f]);
        Check(MaxErr(pushed, [.. sim3.Data.Select(v => (double)v)]) < 4 / 255.0, "preview shows the pushed mode");

        // skip-hidden leaves hidden layers out
        var out2 = Path.Combine(tmp, "bundle2");
        Bundle.ExportProject(proj, out2, new() { SkipHidden = true, Log = Quiet });
        var man2 = Json(Path.Combine(out2, "Robot_Body", "manifest.json"));
        Check(!man2["layers"]!.AsArray().Any(l => (string)l!["name"]! is "Glow" or "Decal"), "skip hidden");

        // 16-bit PNG writer
        var p16 = Path.Combine(tmp, "h.png");
        var ramp = new ImageF(300, 4, 4);
        for (int y = 0; y < 4; y++)
            for (int x = 0; x < 300; x++)
                for (int c = 0; c < 4; c++) ramp[y, x, c] = c < 3 ? x / 299f : 1f;
        Png.Write16(p16, ramp);
        var (back, depth) = Png.Read(p16);
        Check(depth == 16 && back.Channels == 4 && Math.Abs(back[2, 150, 0] - 150 / 299f) < 1 / 65535f * 2, "16-bit PNG round trip");

        // Model loading
        var model = MeshLoader.Load(Path.Combine(tmp, "robot.glb"));
        Console.WriteLine($"model materials: {string.Join(",", model.Materials)} {model.Triangles} triangles");
        Check(model.Materials.OrderBy(x => x).SequenceEqual(["Body", "Head"]), "glb materials");
        Check(model.Parts.All(p => p.Uvs != null), "glb uvs");
        Check(model.Triangles == 2 * 24 * 48 * 2, "glb triangles");
        // OBJ written by PawBridge loads back
        var objPath = Path.Combine(tmp, "robot.obj");
        MeshLoader.WriteObj(model, objPath);
        var again = MeshLoader.Load(objPath);
        Check(again.Triangles == model.Triangles && again.Materials.OrderBy(x => x).SequenceEqual(["Body", "Head"]), "obj round trip");
    }

    /// <summary>Export bugs found and fixed after 1.0.0.</summary>
    public static void Regressions(string tmp)
    {
        int n = 16;
        var (yy2, xx2) = Mgrid(n);
        var full = Enumerable.Repeat(1.0, n * n).ToArray();

        // Texture sets whose names differ only in punctuation get their own bundle folders.
        var dirs = Bundle.BundleDirs(new() { ["A"] = "Robot Body", ["B"] = "Robot_Body", ["C"] = new string('x', 60), ["D"] = new string('x', 61) });
        Check(dirs["A"] == "Robot_Body" && dirs["B"] == "Robot_Body_2" && dirs["C"] == new string('x', 48) && dirs["D"] == new string('x', 44) + "_2",
              "bundle dirs " + string.Join(",", dirs));
        // Names are cut to PawPaint's 256-byte limit at a character boundary.
        Check(Bundle.ClipUtf8(new string('Ä', 200)) == new string('Ä', 128) && Bundle.ClipUtf8("abc") == "abc", "clip utf8");

        // File names: Mixed_AO, packed maps, UDIM tiles written before the channel.
        Check(Names.ParseFilename("Robot_Body_Mixed_AO.psd") is { Set: "Robot_Body", Channel: "ao" }, "Mixed_AO");
        var d = Path.Combine(tmp, "names");
        Directory.CreateDirectory(d);
        foreach (var f in new[] { "Hero_Skin_1001_BaseColor.psd", "Hero_Skin_1002_BaseColor.psd", "Prop_1200_BaseColor.psd", "Hero_Skin_OcclusionRoughnessMetallic.psd" })
            PsdWriter.Save(Path.Combine(d, f), (n, n), [new PsdWriter.L("Paint", LayerPx([0.5, 0.5, 0.5], full))]);
        var proj = Project.FromFolder(d);
        Check(proj.SetNames.SequenceEqual(["Hero_Skin", "Prop_1200"]), "udim sets " + string.Join(",", proj.SetNames));
        Check(proj.Sets["Hero_Skin"].Tiles.SequenceEqual([1001, 1002]), "udim tiles");
        Check(proj.Warnings.Any(w => w.Contains("packed map")), "packed map warning");

        // A PSD smaller than the rest of its set is scaled onto the set's canvas, mask included.
        d = Path.Combine(tmp, "sizes");
        Directory.CreateDirectory(d);
        PsdWriter.Save(Path.Combine(d, "M_Body_BaseColor.psd"), (2 * n, 2 * n),
                       [new PsdWriter.L("Paint", LayerPx([1, 0, 0], Enumerable.Repeat(1.0, 4 * n * n).ToArray()))]);
        PsdWriter.Save(Path.Combine(d, "M_Body_Roughness.psd"), (n, n),
                       [new PsdWriter.L("Paint", LayerPx([0.8], full), Mask: xx2.Select(x => x < 0.5 ? 1.0 : 0.0).ToArray())], gray: true);
        var outDir = Path.Combine(tmp, "sizes_out");
        Bundle.ExportProject(Project.FromFolder(d), outDir, new() { Log = Quiet });
        var L = Json(Path.Combine(outDir, "M_Body", "manifest.json"))["layers"]![0]!;
        var (rough, _) = Png.Read(Path.Combine(outDir, "M_Body", (string)L["channels"]!["roughness"]!));
        Check(rough.Width == 2 * n && rough.Height == 2 * n && LayerNode.ToRgba(rough).Data.Where((_, i) => i % 4 == 3).Min() >= 1f, "scaled roughness");
        var (mask, _) = Png.Read(Path.Combine(outDir, "M_Body", (string)L["masks"]![0]!["path"]!));
        bool leftOn = true, rightOff = true;
        for (int y = 0; y < 2 * n; y++)
            for (int x = 0; x < 2 * n; x++)
            {
                if (x < n - 2 && mask[y, x, 0] * 255 <= 200) leftOn = false;
                if (x > n + 1 && mask[y, x, 0] * 255 >= 50) rightOff = false;
            }
        Check(mask.Width == 2 * n && leftOn && rightOff, "scaled mask");

        // A Linear Dodge height layer adds its offset from mid gray, in the preview as in PawPaint.
        d = Path.Combine(tmp, "height");
        Directory.CreateDirectory(d);
        PsdWriter.Save(Path.Combine(d, "M_Body_Height.psd"), (n, n),
                       [new PsdWriter.L("Base", LayerPx([0.5], full)), new PsdWriter.L("Bump", LayerPx([0.7], full), "linear_dodge")], gray: true);
        proj = Project.FromFolder(d);
        var h = new Previewer(proj.Sets["M_Body"]).Composite("height");
        double mean = h.Data.Average(v => (double)v);
        Check(Math.Abs(mean - 0.7) < 2 / 255.0, "linear dodge preview " + mean);
        outDir = Path.Combine(tmp, "height_out");
        Bundle.ExportProject(proj, outDir, new() { Log = Quiet });
        var by = ByName(Json(Path.Combine(outDir, "M_Body", "manifest.json")));
        Check((string)by["Bump"]["channelOverrides"]!["height"]!["blendMode"]! == "Add", "Bump Add");
        Check((string)by["Base"]["channelOverrides"]!["height"]!["blendMode"]! == "Replace", "Base Replace");
        Console.WriteLine("regressions OK");
    }

    /// <summary>The emulator against what PawPaint itself exported (a live test, 2026-11-29).</summary>
    public static void Sim(string tmp)
    {
        var d = Path.Combine(tmp, "sim_check");
        Directory.CreateDirectory(Path.Combine(d, "maps"));
        string Solid(string name, int r, int g, int b)
        {
            Png.Write8(Path.Combine(d, "maps", name), ImageF.Filled(8, 8, [r / 255f, g / 255f, b / 255f, 1f]));
            return "maps/" + name;
        }
        JsonArray MaskOf(string name, int left = 0, int right = 16)
        {
            var m = new ImageF(16, 16, 1);
            for (int y = 0; y < 16; y++) for (int x = left; x < right; x++) m[y, x, 0] = 1;
            Png.Write16(Path.Combine(d, "maps", name), m);
            return [new JsonObject { ["path"] = "maps/" + name }];
        }
        string gray = Solid("g.png", 128, 128, 128), yellow = Solid("y.png", 255, 255, 0), red = Solid("r.png", 255, 0, 0),
               blue = Solid("b.png", 0, 0, 255), lty = Solid("ly.png", 204, 204, 51);
        Png.Write16(Path.Combine(d, "maps", "h060.png"), ImageF.Filled(8, 8, [0.6f]));
        Png.Write16(Path.Combine(d, "maps", "h025.png"), ImageF.Filled(8, 8, [0.25f]));
        JsonObject Base() => new()
        {
            ["type"] = "Fill", ["name"] = "Base", ["channels"] = new JsonObject { ["albedo"] = gray, ["height"] = "maps/h060.png" },
            ["channelOverrides"] = new JsonObject { ["height"] = new JsonObject { ["blendMode"] = "Replace" } },
        };
        ImageF RunSim(JsonArray layers, string channel = "albedo", float[]? def = null)
        {
            layers.Insert(0, Base());
            File.WriteAllText(Path.Combine(d, "manifest.json"), new JsonObject { ["format"] = "pawpaint-layer-bundle", ["version"] = 1, ["layers"] = layers }.ToJsonString());
            var img = PawPaintSim.Composite(d, channel, 16, 16, def ?? [0.5f, 0.5f, 0.5f]);
            for (int i = 0; i < img.Data.Length; i++) img.Data[i] = MathF.Round(img.Data[i] * 255);
            return img;
        }
        void Near(ImageF img, int y, int x, params int[] want)
        {
            for (int c = 0; c < want.Length; c++)
                Check(Math.Abs(img[y, x, c] - want[c]) <= 2, $"sim at {y},{x}: {img[y, x, c]} vs {want[c]}");
        }
        JsonObject Fill(string name, int parent, JsonObject channels, string? blend = null, JsonArray? masks = null)
        {
            var o = new JsonObject { ["type"] = "Fill", ["name"] = name, ["parent"] = parent };
            if (blend != null) o["blendMode"] = blend;
            o["channels"] = channels;
            if (masks != null) o["masks"] = masks;
            return o;
        }
        // Normal folder, Multiply layer inside: multiplies what's below the folder.
        Near(RunSim([new JsonObject { ["type"] = "Folder", ["name"] = "F" }, Fill("m", 2, new() { ["albedo"] = yellow }, "Multiply")]), 8, 8, 128, 128, 0);
        // Normal folder at 50%, red then blue on the left half: each layer at 50%.
        var r = RunSim([new JsonObject { ["type"] = "Folder", ["name"] = "F", ["opacity"] = 0.5 }, Fill("r", 2, new() { ["albedo"] = red }),
                        Fill("b", 2, new() { ["albedo"] = blue }, masks: MaskOf("l.png", 0, 8))]);
        Near(r, 8, 2, 96, 32, 159);
        Near(r, 8, 13, 191, 64, 64);
        // Normal folder, Screen layer inside.
        Near(RunSim([new JsonObject { ["type"] = "Folder", ["name"] = "F" }, Fill("s", 2, new() { ["albedo"] = lty }, "Screen")]), 8, 8, 229, 229, 154);
        // A Multiply folder blends its content over everything: black outside its layer.
        r = RunSim([new JsonObject { ["type"] = "Folder", ["name"] = "F", ["blendMode"] = "Multiply" },
                    Fill("y", 2, new() { ["albedo"] = yellow }, masks: MaskOf("l2.png", 0, 8))]);
        Near(r, 8, 2, 128, 128, 0);
        Near(r, 8, 13, 0, 0, 0);
        // A Screen folder leaves the outside alone.
        r = RunSim([new JsonObject { ["type"] = "Folder", ["name"] = "F", ["blendMode"] = "Screen" },
                    Fill("y", 2, new() { ["albedo"] = lty }, masks: MaskOf("l3.png", 0, 8))]);
        Near(r, 8, 2, 229, 229, 154);
        Near(r, 8, 13, 128, 128, 128);
        // Fill height over 0.6: Replace with 0.25 gives 64, Add gives 89.
        foreach (var (mode, want) in new[] { ("Replace", 64), ("Add", 89) })
        {
            var h = RunSim([new JsonObject
            {
                ["type"] = "Fill", ["name"] = "h", ["channels"] = new JsonObject { ["height"] = "maps/h025.png" },
                ["channelOverrides"] = new JsonObject { ["height"] = new JsonObject { ["blendMode"] = mode } },
            }], "height", [0.5f]);
            Near(h, 8, 8, want);
        }
        Console.WriteLine("emulator matches PawPaint's measured blending");
    }

    /// <summary>A synthetic .spp read, exported and checked. fmt: the Painter document format.</summary>
    public static void Spp(string tmpRoot, int fmt)
    {
        var tmp = Path.Combine(tmpRoot, "spp_format" + fmt);
        Directory.CreateDirectory(tmp);
        var path = Path.Combine(tmp, "check.spp");
        var want = Fx.BuildSpp(path, fmt: fmt);
        int size = want.Size;
        var blobs = Container.Open(path);
        var parser = new SppDocParser(blobs["paint/document.bin"]);
        parser.ParseFile();
        Check(parser.P == blobs["paint/document.bin"].Length && parser.Warnings.Count == 0, "writer and reader agree");
        Check(parser.Version.Format == fmt, "document format");
        Check(!Container.Open(path, Container.Needed).Keys.Any(k => k.StartsWith("resources/")), "resources not read");

        var proj = SppImport.Load(path);
        Check(proj.SetNames.SequenceEqual(["Body", "Eye Glass", "Head"]), "sets " + string.Join(",", proj.SetNames));
        // Meshes find their texture set through the scene's own material list (by uid, then name).
        var sp = proj.Spp!;
        Check(sp.Meshes.Select(sp.MaterialNameOfMesh).SequenceEqual(["Body", "Head", "Eye Glass"]), "mesh -> texture set");
        Check(MeshLoader.FromSpp(sp).Parts.Select(p => p.Material).SequenceEqual(["Body", "Head", "Eye Glass"]), "model parts");
        // Only the cache entries Painter lists count (format 1 projects keep stale ones from older saves)
        var cached = sp.Materials.ToDictionary(m => m.Name, m => string.Join(",", m.Cached.Keys.OrderBy(x => x)));
        Check(cached["Body"] == "albedo,height,normal,roughness,specular" && cached["Head"] == "albedo" && cached["Eye Glass"] == "albedo",
              "cached channels " + string.Join(" ", cached));
        var headMap = sp.Materials.First(m => m.Name == "Head").Cached["albedo"].Load();
        for (int i = 0; i < size * size; i++)
            for (int c = 0; c < 3; c++)
                if (Math.Abs(headMap.Data[i * 4 + c] * 255 - want.HeadBc[i * 4 + c]) > 0.5) { Check(false, "Head albedo"); }
        var (bare, mats) = Assbin.ReadScene(SW.Assbin([Fx.Quad(0, 0) with { Name = "q" }]));
        Check(bare.Count == 1 && mats.Count == 0, "assbin without a material list");
        var body = proj.Sets["Body"];
        Check(body.Kinds["specular"] == "color" && body.Kinds["height"] == "signed", "kinds");
        var notes = body.Nodes().ToDictionary(nd => nd.Name!, nd => nd.Note);
        Check(notes["Scratches"].Contains("3 brush stroke(s)") && notes["Scratches"].Contains("polygon fill"), "Scratches note: " + notes["Scratches"]);
        Check(notes["Rust"].Contains("rust.sbsar"), "Rust note");
        Check(proj.Warnings.Any(w => w.Contains("metallic")), "metallic warning");

        var outDir = Path.Combine(tmp, "spp_bundle");
        var index = Bundle.ExportProject(proj, outDir, new() { Names = proj.SetNames.ToDictionary(s => s, s => s), Log = Quiet, SppLayers = false });
        Check(index["textureSets"]!.AsArray().Select(t => (string)t!["name"]!).SequenceEqual(["Body", "Eye_Glass", "Head"]), "index names");
        var man = Json(Path.Combine(outDir, "Body", "manifest.json"));
        Check(man["layers"]!.AsArray().Select(l => (string)l!["name"]!).SequenceEqual(["Painter result (exact)"]), "flat layers");
        Check(man["substance"]!["notes"]!.AsArray().Count == 0 && (string)man["substance"]!["source"]! == "spp", "flat substance");
        Check(man["channels"]!.ToJsonString() == "[{\"id\":\"specular\",\"name\":\"Specular\",\"kind\":\"color\"}]", "custom channels " + man["channels"]);
        var L = man["layers"]![0]!;
        Check(L["channelOverrides"]!["height"]!.ToJsonString() == "{\"blendMode\":\"Replace\"}", "height override");
        byte[] Bytes(string rel, int comps)
        {
            var (img, _) = Png.Read(Path.Combine(outDir, "Body", rel));
            Check(img.Channels == comps, rel + " channels " + img.Channels);
            return img.Data.Select(v => (byte)Math.Round(v * 255)).ToArray();
        }
        Check(Bytes((string)L["channels"]!["albedo"]!, 4).SequenceEqual(want.Bc), "albedo pixels");
        var specOut = Bytes((string)L["channels"]!["specular"]!, 4);
        Check(Enumerable.Range(0, size * size).All(i => specOut[i * 4] == want.Spec[i * 3] && specOut[i * 4 + 1] == want.Spec[i * 3 + 1] && specOut[i * 4 + 2] == want.Spec[i * 3 + 2]), "specular pixels");
        var roughOut = Bytes((string)L["channels"]!["roughness"]!, 4);
        Check(Enumerable.Range(0, size * size).All(i => roughOut[i * 4] == want.Rough[i]), "roughness pixels");
        var normalOut = Bytes((string)L["channels"]!["normal"]!, 4);
        Check(Enumerable.Range(0, size * size).All(i => normalOut[i * 4] == want.Normal[i * 3] && normalOut[i * 4 + 1] == want.Normal[i * 3 + 1] && normalOut[i * 4 + 2] == want.Normal[i * 3 + 2]), "normal pixels");
        var (heightImg, hdepth) = Png.Read(Path.Combine(outDir, "Body", (string)L["channels"]!["height"]!));
        Check(hdepth == 16 && Enumerable.Range(0, size * size).All(i => Math.Abs(heightImg.Data[i * 4] - (0.5 + 0.5 * want.Height[i])) < 2 / 65535.0), "height pixels");

        var obj = File.ReadAllLines(Path.Combine(outDir, "model.obj"));
        var counts = new[] { "v", "vt", "vn" }.ToDictionary(k => k, k => obj.Count(l => l.StartsWith(k + " ")));
        foreach (var line in obj.Where(l => l.StartsWith("f ")))
            foreach (var corner in line.Split(' ').Skip(1))
            {
                var parts = corner.Split('/');
                string[] keys = ["v", "vt", "vn"];
                for (int k = 0; k < parts.Length; k++)
                    if (parts[k].Length > 0) Check(int.Parse(parts[k]) >= 1 && int.Parse(parts[k]) <= counts[keys[k]], "obj index " + line);
            }
        var usemtl = obj.Where(l => l.StartsWith("usemtl ")).Select(l => l.Split(' ', 2)[1]).ToList();
        Check(usemtl.SequenceEqual(["Body", "Head", "Eye_Glass"]), "usemtl " + string.Join(",", usemtl));
        Check(MeshLoader.Load(Path.Combine(outDir, "model.obj")).Triangles == 6, "model.obj triangles");

        // Painter's layers, rebuilt: the stack as Painter had it, masks solved from the cache.
        var lay = Path.Combine(tmp, "spp_layers");
        Bundle.ExportProject(proj, lay, new() { Names = proj.SetNames.ToDictionary(s => s, s => s), Log = Quiet });
        man = Json(Path.Combine(lay, "Body", "manifest.json"));
        var names = man["layers"]!.AsArray().Select(l => (string)l!["name"]!).ToList();
        // No layer paints Specular, so its Painter value goes in a bottom base layer.
        Check(names.SequenceEqual(["Painter base values", "Base", "Wear", "Scratches", "Grime", "Painter result (exact)"]), "rebuilt layers " + string.Join(",", names));
        var by = ByName(man);
        var bas = by["Painter base values"];
        Check((string)bas["type"]! == "Fill" && bas["channels"]!.AsObject().Select(kv => kv.Key).SequenceEqual(["specular"]) && bas["masks"] == null, "base layer");
        Check((string)by["Wear"]["type"]! == "Folder" && by["Scratches"]["parent"]!.GetValue<int>() == 3, "Wear folder");
        Check((string)by["Grime"]["blendMode"]! == "Multiply" && by["Grime"]["masks"] != null && by["Base"]["masks"] == null, "Grime");
        Check(by["Scratches"]["channelOverrides"]!["height"]!.ToJsonString() == "{\"blendMode\":\"Replace\"}", "Scratches height");
        Check(by["Painter result (exact)"]["visible"]!.GetValue<bool>() == false, "result hidden");
        Check(new[] { "Base", "Scratches", "Grime" }.All(nm => (string)by[nm]["type"]! == "Fill"), "fill layers");
        Check((string)by["Painter result (exact)"]["type"]! == "Paint", "result paint");
        Check(by["Painter result (exact)"]["substance"]!.ToJsonString() == "{\"role\":\"painterResult\"}", "result role");
        Check((string)by["Wear"]["blendMode"]! == "Normal", "Wear normal");
        Check(((string)man["substance"]!["notes"]![0]!).Contains("within 4/255"), "accuracy note");
        var bodyDir = Path.Combine(lay, "Body");
        foreach (var (nm, tol) in new[] { ("Scratches", 0.03), ("Grime", 0.1) })
        {
            var (got, _) = Png.Read(Path.Combine(bodyDir, (string)by[nm]["masks"]![0]!["path"]!));
            double e = 0;
            for (int i = 0; i < size * size; i++) e += Math.Abs(got.Data[i] - want.Masks[nm][i]);
            e /= size * size;
            Check(e < tol, $"{nm} mask error {e}");
        }
        var albedo = PawPaintSim.Composite(bodyDir, "albedo", size, size, [0.5f, 0.5f, 0.5f]);
        int within = 0;
        for (int i = 0; i < size * size; i++)
        {
            double st = Enumerable.Range(0, 3).Max(c => Math.Abs(albedo.Data[i * 3 + c] - want.Bc[i * 4 + c] / 255.0)) * 255;
            if (st <= 4.01) within++;
        }
        double frac = within / (double)(size * size);
        Check(frac > 0.99, "albedo within 4 steps " + frac);
        var roughSim = PawPaintSim.Composite(bodyDir, "roughness", size, size, [0.5f]);
        Check(Enumerable.Range(0, size * size).Max(i => Math.Abs(roughSim.Data[i] - want.Rough[i] / 255.0)) < 1.5 / 255, "roughness composite");
        var specSim = PawPaintSim.Composite(bodyDir, "specular", size, size, [0f, 0f, 0f]);
        Check(Enumerable.Range(0, size * size * 3).Max(k => Math.Abs(specSim.Data[k] - want.Spec[k] / 255.0)) < 1.5 / 255, "specular composite");
        var heightSim = PawPaintSim.Composite(bodyDir, "height", size, size, [0.5f]);
        var hsteps = Enumerable.Range(0, size * size).Select(i => Math.Abs(heightSim.Data[i] - (0.5 + 0.5 * want.Height[i])) * 255).ToList();
        // One mask serves both channels where two soft layers overlap: albedo (mixed as sRGB in
        // PawPaint, linear in Painter) and height (linear in both) can't both be exact there.
        Check(hsteps.Count(s => s <= 4.01) / (double)hsteps.Count > 0.95 && hsteps.Max() < 10, "height composite");
        Console.WriteLine($".spp layers rebuilt (format {fmt}): albedo within 4 steps on {100 * frac:F1}% of texels");
    }

    /// <summary>Painter folders with a mode and an opacity, rebuilt for PawPaint's pass-through folders.</summary>
    public static void SppFolders(string tmp)
    {
        var path = Path.Combine(tmp, "folders.spp");
        var want = Fx.BuildSppFolders(path);
        int size = want.Size;
        var proj = SppImport.Load(path);
        var outDir = Path.Combine(tmp, "spp_folders");
        Bundle.ExportProject(proj, outDir, new() { Names = new() { ["Shade"] = "Shade" }, Log = Quiet });
        var d = Path.Combine(outDir, "Shade");
        var man = Json(Path.Combine(d, "manifest.json"));
        var by = ByName(man);
        var names = man["layers"]!.AsArray().Select(l => (string)l!["name"]!).ToList();
        Check(names.SequenceEqual(["Base", "Tint", "Shadow", "Soft", "Spot", "Coat", "Painter result (exact)"]), "folder layers " + string.Join(",", names));
        // The Multiply folder is exported Normal; its layer multiplies instead.
        Check((string)by["Tint"]["blendMode"]! == "Normal" && (string)by["Shadow"]["blendMode"]! == "Multiply", "Tint/Shadow modes");
        Check(man["substance"]!["notes"]!.AsArray().Any(n => ((string)n!).Contains("Tint") && ((string)n!).Contains("Multiply")), "Tint note");
        // The 50% folder keeps its opacity, and Spot's mask isn't dimmed by it a second time.
        Check(Math.Abs(by["Soft"]["opacity"]!.GetValue<double>() - 0.5) < 1e-4 && by["Spot"]["opacity"]!.GetValue<double>() == 1.0, "Soft/Spot opacity");
        foreach (var nm in new[] { "Shadow", "Spot" })
        {
            var (got, _) = Png.Read(Path.Combine(d, (string)by[nm]["masks"]![0]!["path"]!));
            double e = 0;
            for (int i = 0; i < size * size; i++) e += Math.Abs(got.Data[i] - want.Masks[nm][i]);
            Check(e / (size * size) < 0.02, $"{nm} mask error {e / (size * size)}");
        }
        // Coat's mask is all on: written 8x8, which saves PawPaint ~85 MB of video memory at 4K.
        var (coat, cdepth) = Png.Read(Path.Combine(d, (string)by["Coat"]["masks"]![0]!["path"]!));
        Check(coat.Width == 8 && coat.Height == 8 && cdepth == 16 && coat.Min() >= 1f, "Coat 8x8 mask");
        var albedo = PawPaintSim.Composite(d, "albedo", size, size, [0.5f, 0.5f, 0.5f]);
        int within = Enumerable.Range(0, size * size).Count(i =>
            Enumerable.Range(0, 3).Max(c => Math.Abs(albedo.Data[i * 3 + c] - want.Bc[i * 4 + c] / 255.0)) * 255 <= 4.01);
        double frac = within / (double)(size * size);
        Check(frac > 0.99, "folders albedo " + frac);
        var rough = PawPaintSim.Composite(d, "roughness", size, size, [0.5f]);
        Check(Enumerable.Range(0, size * size).Max(i => Math.Abs(rough.Data[i] - want.Rough[i] / 255.0)) < 1.5 / 255, "folders roughness");
        var metal = PawPaintSim.Composite(d, "metallic", size, size, [0f]);
        Check(metal.Data.Max(v => Math.Abs(v - 1)) < 1 / 255.0, "folders metallic");
        Console.WriteLine($".spp folders: Multiply folder and 50% folder rebuilt, albedo within 4 steps on {100 * frac:F1}%");
    }
}
