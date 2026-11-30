using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using PawBridge.App;

namespace PawBridge.Tests;

/// <summary>Builds the app on Avalonia's headless platform (no screen needed).</summary>
public static class HeadlessApp
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<PawBridge.App.App>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}

/// <summary>Drives the PawBridge window without a screen (ported from tests/test_gui.py): the
/// welcome page, loading PSDs, a model and an .spp, that picking a layer leaves the 3D tab
/// alone, the export dialog's defaults and edits, an export through the window, the result
/// dialog, and installing the PawPaint plugin.</summary>
static class GuiTests
{
    static void Check(bool ok, string what) => Program.Check(ok, what);

    public static void Run(string tmp)
    {
        Directory.CreateDirectory(tmp);
        Environment.SetEnvironmentVariable("PAWBRIDGE_CONFIG_DIR", Path.Combine(tmp, "config"));   // keep settings out of the real config
        MakeFixtures.Write(tmp);
        using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessApp));
        // The async overload keeps the UI thread running until the steps are done.
        session.Dispatch<bool>(async () => { await Steps(tmp); return true; }, CancellationToken.None).GetAwaiter().GetResult();
    }

    static async Task Steps(string tmp)
    {
        var win = new MainWindow();
        win.Show();
        Check(win.WelcomeShown && !win.LayersShown, "welcome page first");
        Check(!win.ExportButton.Command!.CanExecute(null), "export disabled before anything is open");

        // PSD exports and a model
        await win.OpenPsds(Path.Combine(tmp, "psd"));
        await win.OpenModel(Path.Combine(tmp, "robot.glb"));
        Check(!win.WelcomeShown && win.Tabs.IsVisible && win.LayersShown, "workspace shown");
        Check(win.ExportButton.Command!.CanExecute(null), "export enabled");
        Check(win.SetCombo.ItemCount == 2 && win.Items.Count == 4, $"sets {win.SetCombo.ItemCount}, top-level layers {win.Items.Count}");
        var mm = win.MaterialMap();
        Check(mm.Count == 2 && mm["Body"] == "Robot_Body" && mm["Head"] == "Robot_Head", "material map " + string.Join(",", mm));

        // Picking (or ticking) a layer doesn't pull you out of the 3D view.
        win.Tabs.SelectedIndex = 0;
        var scratches = win.ItemsByUid.Values.First(i => i.Node.Name == "Scratches");
        win.Tree.SelectedItem = scratches;
        win.SetLayerVisible(scratches.Node, false);
        Check(win.Tabs.SelectedIndex == 0, "still on the 3D tab");
        Check(win.Selected?.Name == "Scratches" && !win.Selected.UserVisible, "selected and hidden");
        win.ShowLayer(scratches.Node, 3);   // double-click on the mask shows it in 2D
        Check(win.Tabs.SelectedIndex == 1 && win.ViewCombo.SelectedIndex == 3, "mask shown in 2D");
        win.SetLayerVisible(scratches.Node, true);

        // Export dialog: names come from the model's materials; edits are used.
        var outDir = Path.Combine(tmp, "export_psd");
        var dlg = new ExportDialog(win.Project!, win.DefaultNames(), outDir, false);
        var s = dlg.Settings();
        Check(s.Names.Count == 2 && s.Names["Robot_Body"] == "Body" && s.Names["Robot_Head"] == "Head", "default names " + string.Join(",", s.Names));
        Check(s.Only.SequenceEqual(["Robot_Body", "Robot_Head"]) && !s.SkipHidden && !s.WriteModel, "default settings");
        Check(!dlg.ModelCheck.IsVisible, "no mesh to write for PSD exports");
        dlg.Rows[1].Use.IsChecked = false;   // leave Robot_Head out
        dlg.Rows[0].Name.Text = "Hero Body";
        dlg.HiddenSkip.IsChecked = true;
        s = dlg.Settings();
        Check(s.Only.SequenceEqual(["Robot_Body"]) && s.Names["Robot_Body"] == "Hero Body" && s.SkipHidden, "edited settings");
        Check(await win.RunExport(s.OutDir, s.Names, s.Only, s.SkipHidden, showResult: false) == outDir, "export through the window");
        var index = JsonNode.Parse(File.ReadAllText(Path.Combine(outDir, "substance_export.json")))!;
        var sets = index["textureSets"]!.AsArray().Select(t => ((string)t!["name"]!, (string)t["bundle"]!)).ToList();
        Check(sets.SequenceEqual([("Hero Body", "Hero_Body")]), "index " + string.Join(",", sets));
        var man = JsonNode.Parse(File.ReadAllText(Path.Combine(outDir, "Hero_Body", "manifest.json")))!;
        Check(!man["layers"]!.AsArray().Any(l => (string)l!["name"]! == "Decal"), "hidden Decal left out");
        var report = new List<ExportReport> { new("Robot_Body", "Hero Body", "Hero_Body", man["layers"]!.AsArray().Count, []) };
        var result = new ExportResultDialog(outDir, report, index.AsObject());
        Check(result.CommandBox.Text == $"SubstanceImport.import({JsonSerializer.Serialize(outDir)})", "import command " + result.CommandBox.Text);

        // .spp: the mesh comes with it, and model.obj names match the bundles.
        await win.OpenSpp(Path.Combine(tmp, "robot.spp"));
        Check(win.ModelFromSpp && win.Project!.SetNames.SequenceEqual(["Body", "Eye Glass", "Head"]), "spp opened");
        // each mesh shows its own texture set, though the scene lists its materials in another order
        Check(win.Model!.Parts.Select(p => p.Material).SequenceEqual(["Body", "Head", "Eye Glass"]), "mesh parts");
        mm = win.MaterialMap();
        Check(mm.Count == 3 && mm["Body"] == "Body" && mm["Head"] == "Head" && mm["Eye Glass"] == "Eye Glass", "spp material map");
        var rust = win.ItemsByUid.Values.FirstOrDefault(i => i.Node.Name == "Rust");
        Check(rust?.Text.Contains("rust.sbsar") == true, "Rust listed with its procedural: " + rust?.Text);
        var dlg2 = win.NewExportDialog();
        Check(dlg2.Settings().WriteModel && dlg2.Settings().OutDir.EndsWith("robot_pawpaint"), "spp export defaults " + dlg2.Settings().OutDir);
        var out2 = Path.Combine(tmp, "export_spp");
        Check(await win.Export(out2) == out2, "spp export");
        index = JsonNode.Parse(File.ReadAllText(Path.Combine(out2, "substance_export.json")))!;
        var usemtl = File.ReadAllLines(Path.Combine(out2, "model.obj")).Where(l => l.StartsWith("usemtl ")).Select(l => l.Split(' ', 2)[1]).OrderBy(x => x).ToList();
        var bundles = index["textureSets"]!.AsArray().Select(t => (string)t!["name"]!).OrderBy(x => x).ToList();
        Check(bundles.SequenceEqual(usemtl) && usemtl.SequenceEqual(["Body", "Eye_Glass", "Head"]), "model.obj names match the bundles");

        // Opening PSDs after an .spp drops the .spp's mesh.
        await win.OpenPsds(Path.Combine(tmp, "psd"));
        Check(win.Model == null && !win.ModelFromSpp, "spp mesh dropped");

        // The PawPaint plugin ships with PawBridge: found in Steam libraries (a second library
        // listed in libraryfolders.vdf too), and installed over an older copy.
        var home = Path.Combine(tmp, "home");
        var steam = Path.Combine(home, ".local", "share", "Steam");
        var other = Path.Combine(tmp, "games", "SteamLibrary");
        var scripts = Path.Combine(other, "steamapps", "common", "PawPaint", "scripts");
        Directory.CreateDirectory(Path.Combine(steam, "steamapps"));
        Directory.CreateDirectory(scripts);
        File.WriteAllText(Path.Combine(steam, "steamapps", "libraryfolders.vdf"),
            $"\"libraryfolders\"\n{{\n\t\"0\"\n\t{{\n\t\t\"path\"\t\t\"{steam}\"\n\t}}\n\t\"1\"\n\t{{\n\t\t\"path\"\t\t\"{other}\"\n\t}}\n}}\n");
        if (!OperatingSystem.IsWindows())
        {
            var found = PawBridge.Resources.PawPaintScriptsDirs(home);
            Check(found.SequenceEqual([scripts]), "Steam libraries: " + string.Join(",", found));
        }
        File.WriteAllText(Path.Combine(scripts, "substance_import.lua"), "-- an older copy");
        var dst = await win.InstallPlugin(scripts);
        Check(dst == Path.Combine(scripts, "substance_import.lua"), "plugin installed at " + dst);
        Check(File.ReadAllBytes(dst!).SequenceEqual(PawBridge.Resources.PluginBytes()!), "plugin replaced");
        Check(PawBridge.Resources.PluginBytes()!.Length > 1000, "plugin shipped with the app");

        Console.WriteLine("3D view: " + (win.Viewer.GlReady ? "ok" : "no OpenGL here (headless)"));
        win.Close();
        Console.WriteLine("GUI tests passed");
    }
}
