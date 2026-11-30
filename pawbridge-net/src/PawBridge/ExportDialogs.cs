using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;

namespace PawBridge.App;

public sealed record ExportSettings(string OutDir, List<string> Only, Dictionary<string, string> Names, bool SkipHidden,
                             string? Normal, bool WriteModel, bool SppLayers);

/// <summary>Where to write the bundles, under which PawPaint material names, and how.</summary>
public sealed class ExportDialog : Window
{
    public readonly TextBox OutEdit;
    public readonly List<(string Set, CheckBox Use, TextBox Name)> Rows = [];
    public readonly RadioButton HiddenOff, HiddenSkip;
    public readonly ComboBox NormalCombo, LayersCombo;
    public readonly CheckBox ModelCheck;

    public ExportDialog(Project project, Dictionary<string, string> names, string outDir, bool hasMesh)
    {
        Title = "Export to PawPaint";
        Icon = Look.Icon();
        Width = 760;
        var sets = project.SetNames.ToList();
        Height = Math.Min(720, 360 + 34 * sets.Count);
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        bool isSpp = project.Spp != null;
        var lay = new DockPanel { Margin = new Thickness(16) };

        var top = new StackPanel { Spacing = 6 };
        top.Children.Add(new TextBlock { Text = "Output folder", FontWeight = FontWeight.Bold });
        OutEdit = new TextBox { Text = outDir };
        var browse = new Button { Content = "Browse..." };
        browse.Click += async (_, _) => await Browse();
        var row = new DockPanel();
        DockPanel.SetDock(browse, Dock.Right);
        row.Children.Add(browse);
        browse.Margin = new Thickness(6, 0, 0, 0);
        row.Children.Add(OutEdit);
        top.Children.Add(row);
        top.Children.Add(new TextBlock { Text = "Texture sets", FontWeight = FontWeight.Bold, Margin = new Thickness(0, 8, 0, 0) });
        DockPanel.SetDock(top, Dock.Top);
        lay.Children.Add(top);

        var bottom = new StackPanel { Spacing = 8 };
        bottom.Children.Add(Look.HintText(isSpp
            ? "Each texture set is imported into the PawPaint material with this name. model.obj uses the same names, so they match when you open it in PawPaint."
            : "Each texture set is imported into the PawPaint material with this name, so use the material names of the model you'll open in PawPaint."));
        var opts = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto"), Margin = new Thickness(0, 6, 0, 0) };
        void AddOpt(int r, string label, Control c)
        {
            var l = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 4, 12, 4) };
            Grid.SetRow(l, r);
            Grid.SetRow(c, r);
            Grid.SetColumn(c, 1);
            opts.Children.Add(l);
            opts.Children.Add(c);
        }
        HiddenOff = new RadioButton { Content = "Export them switched off (turn them on in PawPaint)", IsChecked = true, GroupName = "hidden" };
        HiddenSkip = new RadioButton { Content = "Leave them out", GroupName = "hidden" };
        AddOpt(0, "Hidden layers:", new StackPanel { Children = { HiddenOff, HiddenSkip } });
        NormalCombo = new ComboBox { ItemsSource = new[] { "Auto (from the file names)", "OpenGL", "DirectX" }, SelectedIndex = 0, MinWidth = 220 };
        bool hasNormal = sets.Any(s => project.Sets[s].Kinds.ContainsKey("normal"));
        NormalCombo.IsEnabled = hasNormal;
        if (!hasNormal) ToolTip.SetTip(NormalCombo, "No texture set has a normal map");
        AddOpt(1, "Normal maps:", NormalCombo);
        ModelCheck = new CheckBox { Content = "Write model.obj (the mesh from the .spp, to open in PawPaint)", IsChecked = hasMesh, IsVisible = hasMesh };
        if (hasMesh) AddOpt(2, "Model:", ModelCheck);
        LayersCombo = new ComboBox
        {
            ItemsSource = new[] { "Painter's layers, rebuilt (each with its own mask)", "Painter's final result only (one layer per texture set)" },
            SelectedIndex = 0, MinWidth = 220,
        };
        ToolTip.SetTip(LayersCombo, "Rebuilt layers keep Painter's names, folders, colours and blend modes; their masks are worked out from Painter's final result. The final result is exact but flat.");
        bool rebuilt = sets.Any(s => project.Sets[s].Rebuild != null);
        LayersCombo.IsVisible = rebuilt;
        if (rebuilt) AddOpt(3, "Layers:", LayersCombo);
        bottom.Children.Add(opts);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) };
        var ok = Look.Primary("Export");
        ok.IsDefault = true;
        ok.Click += async (_, _) => await Accept();
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        cancel.Click += (_, _) => Close(null);
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        bottom.Children.Add(buttons);
        DockPanel.SetDock(bottom, Dock.Bottom);
        lay.Children.Add(bottom);

        var table = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*,Auto,Auto") };
        void Cell(int r, int c, Control ctl)
        {
            Grid.SetRow(ctl, r);
            Grid.SetColumn(ctl, c);
            ctl.Margin = new Thickness(4, 2);
            table.Children.Add(ctl);
        }
        table.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        string[] heads = ["Texture set", "PawPaint material", "Size", "Layers"];
        for (int c = 0; c < 4; c++) Cell(0, c, new TextBlock { Text = heads[c], Foreground = Look.Hint });
        for (int r = 0; r < sets.Count; r++)
        {
            var s = sets[r];
            var ts = project.Sets[s];
            table.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var use = new CheckBox { Content = s, IsChecked = true };
            ToolTip.SetTip(use, "Untick to leave this texture set out");
            var name = new TextBox { Text = names.GetValueOrDefault(s, s) };
            ToolTip.SetTip(name, "The PawPaint material this texture set is imported into");
            var (w, h) = ts.SizeOrDefault;
            var size = $"{w} x {h}" + (ts.Tiles.Count > 1 ? $", {ts.Tiles.Count} UDIM tiles" : "");
            int leaves = ts.Nodes().Count(n => !n.IsGroup && !n.Reference);
            Cell(r + 1, 0, use);
            Cell(r + 1, 1, name);
            Cell(r + 1, 2, new TextBlock { Text = size, VerticalAlignment = VerticalAlignment.Center });
            Cell(r + 1, 3, new TextBlock { Text = leaves.ToString(), VerticalAlignment = VerticalAlignment.Center });
            Rows.Add((s, use, name));
        }
        lay.Children.Add(new ScrollViewer { Content = table, Margin = new Thickness(0, 4) });
        Content = lay;
    }

    async Task Browse()
    {
        var start = OutEdit.Text?.Trim() is { Length: > 0 } t ? t : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var startDir = Directory.Exists(start) ? start : Path.GetDirectoryName(start);
        var res = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Write the PawPaint bundle to",
            SuggestedStartLocation = startDir != null ? await StorageProvider.TryGetFolderFromPathAsync(startDir) : null,
        });
        if (res.Count > 0 && res[0].TryGetLocalPath() is { } p) OutEdit.Text = p;
    }

    public ExportSettings Settings()
    {
        var only = new List<string>();
        var names = new Dictionary<string, string>();
        foreach (var (s, use, name) in Rows)
        {
            names[s] = (name.Text ?? "").Trim();
            if (use.IsChecked == true) only.Add(s);
        }
        var outDir = (OutEdit.Text ?? "").Trim();
        if (outDir.StartsWith('~')) outDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + outDir[1..];
        return new ExportSettings(outDir, only, names, HiddenSkip.IsChecked == true,
                                  NormalCombo.SelectedIndex switch { 1 => "opengl", 2 => "directx", _ => null },
                                  ModelCheck.IsChecked == true, LayersCombo.SelectedIndex == 0);
    }

    async Task Accept()
    {
        var s = Settings();
        string? problem = null;
        if (s.OutDir.Length == 0) problem = "Choose an output folder.";
        else if (File.Exists(s.OutDir)) problem = $"{s.OutDir} is a file, not a folder.";
        else if (s.Only.Count == 0) problem = "Tick at least one texture set.";
        else if (s.Only.Any(t => s.Names[t].Length == 0)) problem = "Give every ticked texture set a PawPaint material name.";
        if (problem != null)
        {
            await MessageBox.Show(this, "Export to PawPaint", problem);
            return;
        }
        Close(s);
    }
}

/// <summary>What was written, anything worth knowing, and how to import it in PawPaint.</summary>
public sealed class ExportResultDialog : Window
{
    public readonly TextBox CommandBox;

    public static string LuaString(string s) =>
        JsonSerializer.Serialize(s, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    public ExportResultDialog(string outDir, List<ExportReport> report, JsonObject index)
    {
        Title = "Exported to PawPaint";
        Icon = Look.Icon();
        Width = 700;
        Height = 520;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var lay = new DockPanel { Margin = new Thickness(16) };
        var top = new StackPanel { Spacing = 8 };
        var written = report.Count(r => r.Layers > 0);
        top.Children.Add(new TextBlock { Text = $"Wrote {written} texture set(s) to:", FontWeight = FontWeight.Bold });
        var path = new TextBox { Text = outDir, IsReadOnly = true };
        var copy = new Button { Content = "Copy path" };
        copy.Click += async (_, _) => await Copy(outDir);
        var open = new Button { Content = "Open folder" };
        open.Click += async (_, _) => await Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(outDir));
        var row = new DockPanel();
        var btns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(6, 0, 0, 0), Children = { copy, open } };
        DockPanel.SetDock(btns, Dock.Right);
        row.Children.Add(btns);
        row.Children.Add(path);
        top.Children.Add(row);
        var lines = new List<string>();
        var notes = new List<string>();
        foreach (var r in report)
        {
            lines.Add(r.Layers > 0
                ? $"{r.TextureSet}  →  material “{r.Name}”: {r.Layers} layer(s){(r.Notes.Count > 0 ? $", {r.Notes.Count} note(s)" : "")}"
                : $"{r.TextureSet}: nothing to export, left out");
            notes.AddRange(r.Notes.Select(n => $"{r.TextureSet}: {n}"));
        }
        bool hasModel = index["model"] != null;
        if (hasModel) lines.Add("model.obj: the mesh, with those material names");
        top.Children.Add(new SelectableTextBlock { Text = string.Join("\n", lines) });
        if (notes.Count > 0) top.Children.Add(new TextBlock { Text = "Notes", FontWeight = FontWeight.Bold });
        DockPanel.SetDock(top, Dock.Top);
        lay.Children.Add(top);

        var bottom = new StackPanel { Spacing = 8, Margin = new Thickness(0, 8, 0, 0) };
        bottom.Children.Add(new TextBlock { Text = "Next, in PawPaint", FontWeight = FontWeight.Bold });
        bottom.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Text = $"1. {(hasModel ? "Open model.obj from that folder" : "Open your model (its material names must be the ones above)")}.\n" +
                   "2. Run Plugins > Substance Import..., paste the folder path, press Enter, then click Import.\n" +
                   "Or run this in PawPaint's Script Console (F2):",
        });
        var command = $"SubstanceImport.import({LuaString(outDir)})";
        CommandBox = new TextBox { Text = command, IsReadOnly = true };
        var copyCmd = new Button { Content = "Copy command", Margin = new Thickness(6, 0, 0, 0) };
        copyCmd.Click += async (_, _) => await Copy(command);
        var crow = new DockPanel();
        DockPanel.SetDock(copyCmd, Dock.Right);
        crow.Children.Add(copyCmd);
        crow.Children.Add(CommandBox);
        bottom.Children.Add(crow);
        var close = new Button { Content = "Close", HorizontalAlignment = HorizontalAlignment.Right, IsDefault = true, IsCancel = true };
        close.Click += (_, _) => Close();
        bottom.Children.Add(close);
        DockPanel.SetDock(bottom, Dock.Bottom);
        lay.Children.Add(bottom);
        if (notes.Count > 0)
            lay.Children.Add(new TextBox { Text = string.Join("\n", notes), IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap });
        else lay.Children.Add(new Panel());
        Content = lay;
    }

    async Task Copy(string text)
    {
        if (Clipboard != null) await Clipboard.SetTextAsync(text);
    }
}
