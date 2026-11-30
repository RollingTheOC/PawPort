using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using PawBridge.Spp;

namespace PawBridge.App;

/// <summary>One row of the layer tree.</summary>
public sealed class LayerItem(LayerNode node)
{
    public readonly LayerNode Node = node;
    public string Text = node.Name ?? "";
    public bool Dim;
    public readonly List<LayerItem> Children = [];
    public CheckBox? Visible, MaskOn;
    public Image? Thumb, Alpha, Mask;
    public TextBlock? Name;
    public Bitmap? ThumbBitmap, AlphaBitmap, MaskBitmap;   // kept for rows the tree builds later

    public void ShowThumbs()
    {
        if (Thumb != null && ThumbBitmap != null) Thumb.Source = ThumbBitmap;
        if (Alpha != null && AlphaBitmap != null) Alpha.Source = AlphaBitmap;
        if (Mask != null && MaskBitmap != null) Mask.Source = MaskBitmap;
    }
}

/// <summary>PawBridge's window: open a Painter project or PSD exports, look at the model and
/// the layer stack, choose what to keep, and export PawPaint bundles.</summary>
public sealed class MainWindow : Window
{
    public static readonly string[] ViewModes = ["Composite", "Selected layer", "Selected layer alpha", "Selected layer mask"];
    static readonly Dictionary<string, string> PrettyBlend = new() { ["pass_through"] = "Pass Through", ["linear_dodge"] = "Linear Dodge (Add)" };
    public static readonly Dictionary<string, string> ChannelLabels = new()
    {
        ["albedo"] = "Base Color", ["roughness"] = "Roughness", ["metallic"] = "Metallic",
        ["normal"] = "Normal", ["height"] = "Height", ["emission"] = "Emissive",
    };
    const int ThumbSize = 36;
    static readonly string[] ModelExts = [.. MeshLoader.Supported, ".fbx", ".dae"];

    readonly Settings settings = new();
    public Project? Project { get; private set; }
    public string? Source { get; private set; }
    public Model? Model { get; private set; }
    public bool ModelFromSpp { get; private set; }
    readonly Dictionary<string, Previewer> previewers = [];
    public LayerNode? Selected { get; private set; }
    readonly Dictionary<(string, string), ImageF> compCache = [];
    readonly object compGate = new();
    public readonly Dictionary<string, string> ExportNames = [];
    string? lastExport;
    int refreshGen;
    readonly DispatcherTimer refreshTimer;

    // controls
    public readonly ComboBox SetCombo = new() { MinWidth = 160 };
    public readonly ComboBox ChanCombo = new() { MinWidth = 120 };
    public readonly ComboBox ViewCombo = new() { ItemsSource = ViewModes, SelectedIndex = 0 };
    public readonly Button ExportButton = Look.Primary("Export to PawPaint...");
    public readonly TabControl Tabs = new();
    public readonly Viewer3D Viewer = new() { MinWidth = 320, MinHeight = 240 };
    public readonly TextureView TexView = new();
    public readonly TreeView Tree = new();
    public readonly TextBox LogBox = new() { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap, FontFamily = new FontFamily("Cascadia Mono,Consolas,DejaVu Sans Mono,monospace"), FontSize = 12 };
    readonly TextBlock status = new() { Margin = new Thickness(8, 2), Foreground = Look.Hint };
    readonly TextBlock glMessage = new() { TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(40), IsVisible = false };
    readonly CheckBox litCheck = new() { Content = "Lighting", IsChecked = true };
    readonly Control welcome;
    readonly Panel center = new();
    readonly Grid workspace;
    readonly Control layersPanel, logPanel;
    readonly GridSplitter layersSplitter, logSplitter;
    readonly List<Relay> needsProject = [];
    public readonly List<LayerItem> Items = [];
    public readonly Dictionary<int, LayerItem> ItemsByUid = [];

    public bool WelcomeShown => welcome.IsVisible;
    public bool LayersShown => layersPanel.IsVisible;
    public bool GlMessageShown => glMessage.IsVisible;
    public string StatusText => status.Text ?? "";
    public string WindowTitle => Title ?? "";

    public MainWindow()
    {
        Title = "PawBridge";
        Icon = Look.Icon();
        Width = settings.GetNumber("window/width") ?? 1400;
        Height = settings.GetNumber("window/height") ?? 860;
        if (settings.Get("window/state") == "Maximized") WindowState = WindowState.Maximized;
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);
        refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
        refreshTimer.Tick += (_, _) => { refreshTimer.Stop(); Refresh(); };

        // ---- actions
        var openSpp = new Relay(() => _ = OpenSpp());
        var openPsd = new Relay(() => _ = OpenPsds());
        var openModel = new Relay(() => _ = OpenModel());
        Relay export = new(() => _ = ExportDialogAsync(), () => Project != null);
        needsProject.Add(export);
        KeyBindings.Add(new KeyBinding { Gesture = new KeyGesture(Key.O, KeyModifiers.Control), Command = openSpp });
        KeyBindings.Add(new KeyBinding { Gesture = new KeyGesture(Key.O, KeyModifiers.Control | KeyModifiers.Shift), Command = openPsd });
        KeyBindings.Add(new KeyBinding { Gesture = new KeyGesture(Key.M, KeyModifiers.Control), Command = openModel });
        KeyBindings.Add(new KeyBinding { Gesture = new KeyGesture(Key.E, KeyModifiers.Control), Command = export });
        KeyBindings.Add(new KeyBinding { Gesture = new KeyGesture(Key.Q, KeyModifiers.Control), Command = new Relay(Close) });
        KeyBindings.Add(new KeyBinding { Gesture = new KeyGesture(Key.F1), Command = new Relay(() => _ = ShowHelp()) });

        // ---- menu
        MenuItem Item(string header, ICommand cmd, string? gesture = null, string? tip = null)
        {
            var mi = new MenuItem { Header = header, Command = cmd };
            if (gesture != null) mi.InputGesture = KeyGesture.Parse(gesture);
            if (tip != null) ToolTip.SetTip(mi, tip);
            return mi;
        }
        var litItem = new MenuItem { Header = "Lighting", ToggleType = MenuItemToggleType.CheckBox, IsChecked = true };
        litItem.Click += (_, _) => litCheck.IsChecked = litItem.IsChecked;
        litCheck.IsCheckedChanged += (_, _) => { litItem.IsChecked = litCheck.IsChecked == true; Viewer.SetLit(litCheck.IsChecked == true); };
        var showLayers = new MenuItem { Header = "Layers panel", ToggleType = MenuItemToggleType.CheckBox, IsChecked = true };
        var showLog = new MenuItem { Header = "Log", ToggleType = MenuItemToggleType.CheckBox, IsChecked = true };
        var menu = new Menu
        {
            Items =
            {
                new MenuItem
                {
                    Header = "_File",
                    Items =
                    {
                        Item("Open .spp...", openSpp, "Ctrl+O", "Open a Substance 3D Painter project file"),
                        Item("Open PSD folder...", openPsd, "Ctrl+Shift+O", "Open a folder of Painter's layered PSD exports"),
                        Item("Open model...", openModel, "Ctrl+M", "Open the model the textures belong to (OBJ, GLB, ...)"),
                        new Separator(),
                        Item("Export to PawPaint...", export, "Ctrl+E", "Write PawPaint layer bundles"),
                        new Separator(),
                        Item("Quit", new Relay(Close), "Ctrl+Q"),
                    },
                },
                new MenuItem
                {
                    Header = "_View",
                    Items =
                    {
                        litItem,
                        Item("Reset 3D view", new Relay(Viewer.ResetView)),
                        Item("Fit 2D texture", new Relay(TexView.Fit)),
                        new Separator(),
                        showLayers, showLog,
                    },
                },
                new MenuItem
                {
                    Header = "_Help",
                    Items =
                    {
                        Item("Getting work into PawPaint", new Relay(() => _ = ShowHelp()), "F1"),
                        Item("Install PawPaint Plugin...", new Relay(() => _ = InstallPlugin()), tip: "Copy the Substance Import plugin into PawPaint's scripts folder"),
                        new Separator(),
                        Item("About PawBridge", new Relay(() => _ = ShowAbout())),
                    },
                },
            },
        };

        // ---- toolbar
        Button ToolButton(string text, ICommand cmd, string tip)
        {
            var b = new Button { Content = text, Command = cmd, Background = Brushes.Transparent };
            ToolTip.SetTip(b, tip);
            return b;
        }
        SetCombo.SelectionChanged += (_, _) => OnSetChanged();
        ChanCombo.SelectionChanged += (_, _) => OnChannelChanged();
        ExportButton.Command = export;
        ToolTip.SetTip(ExportButton, "Write PawPaint layer bundles (Ctrl+E)");
        var toolbar = new DockPanel { Margin = new Thickness(6, 4) };
        var tleft = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 4,
            Children =
            {
                ToolButton("Open .spp...", openSpp, "Open a Substance 3D Painter project file (Ctrl+O)"),
                ToolButton("Open PSD folder...", openPsd, "Open a folder of Painter's layered PSD exports (Ctrl+Shift+O)"),
                ToolButton("Open model...", openModel, "Open the model the textures belong to (Ctrl+M)"),
                new Border { Width = 1, Background = Look.BarBorder, Margin = new Thickness(6, 4) },
                new TextBlock { Text = "Texture set", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0) },
                SetCombo,
                new TextBlock { Text = "Channel", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 4, 0) },
                ChanCombo,
            },
        };
        DockPanel.SetDock(ExportButton, Dock.Right);
        toolbar.Children.Add(ExportButton);
        toolbar.Children.Add(tleft);

        // ---- center: welcome page, or the 3D and 2D tabs
        welcome = BuildWelcome(openSpp, openPsd);
        var reset = new Button { Content = "Reset view" };
        reset.Click += (_, _) => Viewer.ResetView();
        Viewer.Failed += OnGlFailed;
        var page3d = Page(Bar(litCheck, reset, null, Look.HintText("Left-drag: orbit   Right-drag: pan   Wheel: zoom   Double-click: reset")),
                          new Panel { Children = { Viewer, glMessage } });
        var fit = new Button { Content = "Fit" };
        fit.Click += (_, _) => TexView.Fit();
        ViewCombo.SelectionChanged += (_, _) => Update2D();
        var page2d = Page(Bar(new TextBlock { Text = "Show", VerticalAlignment = VerticalAlignment.Center }, ViewCombo, fit, null,
                              Look.HintText("Wheel: zoom   Drag: pan   Double-click: fit   Double-click a layer to see it here")), TexView);
        Tabs.Items.Add(new TabItem { Header = "3D model", Content = page3d });
        Tabs.Items.Add(new TabItem { Header = "2D texture", Content = page2d });
        Tabs.SelectionChanged += (_, _) => Update2D();

        // ---- layers panel
        Tree.Styles.Add(new Style(x => x.OfType<TreeViewItem>()) { Setters = { new Setter(TreeViewItem.IsExpandedProperty, true) } });
        // Rows fit the panel: long names are cut short instead of pushing the columns away.
        ScrollViewer.SetHorizontalScrollBarVisibility(Tree, Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled);
        Tree.ItemTemplate = new FuncTreeDataTemplate<LayerItem>((item, _) => BuildRow(item), item => item.Children);
        Tree.SelectionChanged += (_, _) =>
        {
            // Selecting (or ticking) a layer never switches tabs; double-click shows it in 2D.
            Selected = (Tree.SelectedItem as LayerItem)?.Node;
            Update2D();
        };
        var showAll = new Button { Content = "Show all" };
        showAll.Click += (_, _) => SetAll(true);
        var hideAll = new Button { Content = "Hide all" };
        hideAll.Click += (_, _) => SetAll(false);
        var resetVis = new Button { Content = "Reset" };
        ToolTip.SetTip(resetVis, "Back to the visibility and masks the file was saved with");
        resetVis.Click += (_, _) => ResetVisibility();
        var lp = new DockPanel { Margin = new Thickness(4) };
        var lhead = new TextBlock { Text = "Layers  (tick = visible, Mask tick = mask on)", Margin = new Thickness(4, 2, 4, 6), FontWeight = FontWeight.SemiBold };
        DockPanel.SetDock(lhead, Dock.Top);
        lp.Children.Add(lhead);
        var lbuttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 6, 0, 0), Children = { showAll, hideAll, resetVis } };
        DockPanel.SetDock(lbuttons, Dock.Bottom);
        lp.Children.Add(lbuttons);
        lp.Children.Add(Tree);
        layersPanel = lp;
        layersPanel.IsVisible = false;   // shown once something is open

        logPanel = new DockPanel
        {
            Children = { new TextBlock { Text = "Log", Margin = new Thickness(6, 2), FontWeight = FontWeight.SemiBold, [DockPanel.DockProperty] = Dock.Top }, LogBox },
        };
        showLayers.Click += (_, _) => { layersPanel.IsVisible = showLayers.IsChecked && Project != null; UpdateSplitters(); };
        showLog.Click += (_, _) => { logPanel.IsVisible = showLog.IsChecked; UpdateSplitters(); };

        // ---- layout
        workspace = new Grid { ColumnDefinitions = new ColumnDefinitions("600,4,*"), RowDefinitions = new RowDefinitions("*,4,140") };
        layersSplitter = new GridSplitter { ResizeDirection = GridResizeDirection.Columns, Background = Look.BarBorder };
        logSplitter = new GridSplitter { ResizeDirection = GridResizeDirection.Rows, Background = Look.BarBorder };
        Grid.SetColumn(layersPanel, 0);
        Grid.SetColumn(layersSplitter, 1);
        Grid.SetColumn(center, 2);
        Grid.SetRow(logSplitter, 1);
        Grid.SetColumnSpan(logSplitter, 3);
        Grid.SetRow(logPanel, 2);
        Grid.SetColumnSpan(logPanel, 3);
        center.Children.Add(welcome);
        center.Children.Add(Tabs);
        Tabs.IsVisible = false;
        workspace.Children.Add(layersPanel);
        workspace.Children.Add(layersSplitter);
        workspace.Children.Add(center);
        workspace.Children.Add(logSplitter);
        workspace.Children.Add(logPanel);
        UpdateSplitters();

        var root = new DockPanel();
        DockPanel.SetDock(menu, Dock.Top);
        root.Children.Add(menu);
        var tb = new Border { Child = toolbar, Background = Look.Bar, BorderBrush = Look.BarBorder, BorderThickness = new Thickness(0, 0, 0, 1) };
        DockPanel.SetDock(tb, Dock.Top);
        root.Children.Add(tb);
        DockPanel.SetDock(status, Dock.Bottom);
        root.Children.Add(status);
        root.Children.Add(workspace);
        Content = root;

        UpdateEnabled();
        status.Text = "Open a Painter project (.spp) or a folder of Painter PSD exports.";
        Log($"PawBridge {AppInfo.Version} ready. Open a .spp project, or a folder of Painter PSD exports (Painter: File > Export Textures, file type PSD).");
        Closing += (_, _) =>
        {
            settings.Set("window/state", WindowState == WindowState.Maximized ? "Maximized" : "Normal");
            if (WindowState == WindowState.Normal)
            {
                settings.Set("window/width", Width);
                settings.Set("window/height", Height);
            }
        };
    }

    // ---------------------------------------------------------------- layout helpers
    static Control Bar(params Control?[] items)
    {
        var row = new DockPanel { Margin = new Thickness(8, 3) };
        bool right = false;
        var left = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var rightPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var c in items)
        {
            if (c == null) { right = true; continue; }
            if (c is TextBlock t) t.VerticalAlignment = VerticalAlignment.Center;
            (right ? rightPanel : left).Children.Add(c);
        }
        DockPanel.SetDock(rightPanel, Dock.Right);
        row.Children.Add(rightPanel);
        row.Children.Add(left);
        return new Border { Child = row, Background = Look.Bar, BorderBrush = Look.BarBorder, BorderThickness = new Thickness(0, 0, 0, 1) };
    }

    static Control Page(Control bar, Control body)
    {
        var p = new DockPanel();
        DockPanel.SetDock(bar, Dock.Top);
        p.Children.Add(bar);
        p.Children.Add(body);
        return p;
    }

    static Control BuildWelcome(ICommand openSpp, ICommand openPsd)
    {
        var lay = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, Spacing = 10 };
        lay.Children.Add(new TextBlock { Text = "PawBridge", FontSize = 34, FontWeight = FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Center });
        lay.Children.Add(new TextBlock { Text = "Bring Substance 3D Painter work into PawPaint.", HorizontalAlignment = HorizontalAlignment.Center });
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 22, 0, 12) };
        foreach (var (text, cmd) in new[]
        {
            ("Open a Painter project (.spp)\nPainter's final textures and the mesh,\nread straight from the file", openSpp),
            ("Open a folder of PSD exports\nEvery layer as its own PawPaint layer\n(File > Export Textures, PSD, in Painter)", openPsd),
        })
            row.Children.Add(new Button { Content = new TextBlock { Text = text, FontSize = 15 }, Command = cmd, Padding = new Thickness(22, 14), MinWidth = 280 });
        lay.Children.Add(row);
        lay.Children.Add(new TextBlock { Text = "You can also drop a .spp file, a PSD folder or a model (OBJ, GLB) on this window.", Foreground = Look.Hint, HorizontalAlignment = HorizontalAlignment.Center });
        return lay;
    }

    void UpdateSplitters()
    {
        layersSplitter.IsVisible = layersPanel.IsVisible;
        workspace.ColumnDefinitions[0].Width = layersPanel.IsVisible ? new GridLength(Math.Max(workspace.ColumnDefinitions[0].ActualWidth, 600)) : new GridLength(0);
        logSplitter.IsVisible = logPanel.IsVisible;
        workspace.RowDefinitions[2].Height = logPanel.IsVisible ? new GridLength(Math.Max(workspace.RowDefinitions[2].ActualHeight, 140)) : new GridLength(0);
    }

    void UpdateEnabled()
    {
        bool loaded = Project != null;
        foreach (var r in needsProject) r.Changed();
        SetCombo.IsEnabled = ChanCombo.IsEnabled = loaded;
    }

    void ShowWorkspace()
    {
        welcome.IsVisible = false;
        Tabs.IsVisible = true;
        if (Project != null) layersPanel.IsVisible = true;
        UpdateSplitters();
    }

    // ---------------------------------------------------------------- utils
    public void Log(string msg)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => Log(msg));
            return;
        }
        var text = LogBox.Text ?? "";
        if (text.Length > 400_000) text = text[^300_000..];
        LogBox.Text = text + (text.Length > 0 ? "\n" : "") + msg;
        LogBox.CaretIndex = LogBox.Text.Length;
    }

    public TextureSet? CurrentSet => Project != null && SetCombo.SelectedItem is string s ? Project.Sets.GetValueOrDefault(s) : null;
    public string? Channel => ChanCombo.SelectedItem is ComboBoxItem { Tag: string ch } ? ch : null;

    string StartDir(string key) => settings.Get("dirs/" + key) is { } d && Directory.Exists(d) ? d : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    void RememberDir(string key, string path) => settings.Set("dirs/" + key, Directory.Exists(path) ? path : Path.GetDirectoryName(path));

    async Task Error(string title, Exception e)
    {
        Log($"error: {title}: {e.Message}\n{e}");
        await MessageBox.Show(this, "PawBridge", $"{title}:\n{e.Message}");
    }

    void OnGlFailed(string msg)
    {
        Log("warning: " + msg);
        glMessage.Text = $"The 3D preview isn't available on this system.\n\n{msg}\n\nThe 2D texture view and the export still work.";
        glMessage.IsVisible = true;
        Viewer.IsVisible = false;
    }

    /// <summary>Shows a note in the 3D tab when no OpenGL context ever came (software rendering).</summary>
    async Task CheckGlSoon()
    {
        await Task.Delay(3000);
        if (!Viewer.GlReady && !Viewer.GlFailed && Viewer.IsEffectivelyVisible && !glMessage.IsVisible)
            OnGlFailed("no OpenGL context was available to the window");
    }

    async Task<T> Busy<T>(string title, string text, Func<ProgressWindow, T> work, bool cancelable = false)
    {
        var pw = new ProgressWindow(title, text, cancelable);
        IsEnabled = false;
        if (IsVisible) pw.Show(this);
        try { return await Task.Run(() => work(pw)); }
        finally
        {
            pw.Finish();
            IsEnabled = true;
        }
    }

    async Task<string?> PickFolder(string title, string key)
    {
        var res = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title, SuggestedStartLocation = await StorageProvider.TryGetFolderFromPathAsync(StartDir(key)),
        });
        return res.Count > 0 ? res[0].TryGetLocalPath() : null;
    }

    async Task<string?> PickFile(string title, string key, string filterName, string[] patterns)
    {
        var res = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title, AllowMultiple = false,
            SuggestedStartLocation = await StorageProvider.TryGetFolderFromPathAsync(StartDir(key)),
            FileTypeFilter = [new FilePickerFileType(filterName) { Patterns = patterns }, FilePickerFileTypes.All],
        });
        return res.Count > 0 ? res[0].TryGetLocalPath() : null;
    }

    // ---------------------------------------------------------------- loading
    public async Task OpenPsds(string? folder = null)
    {
        folder ??= await PickFolder("Folder with Painter PSD exports", "psd");
        if (folder == null) return;
        RememberDir("psd", folder);
        Project proj;
        try
        {
            proj = await Busy("Opening PSD exports", "Reading PSDs...", pw =>
                Project.FromFolder(folder, (i, n, name) => pw.Report("Reading " + name, i, n)));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            await Error("Couldn't read the folder", e);
            return;
        }
        if (proj.Sets.Count == 0)
        {
            foreach (var w in proj.Warnings) Log("warning: " + w);
            await MessageBox.Show(this, "PawBridge", "No Painter PSD exports found in\n" + folder, "Expected names like Robot_Body_BaseColor.psd");
            return;
        }
        if (ModelFromSpp)   // the previous project's mesh doesn't belong to these PSDs
        {
            Model = null;
            ModelFromSpp = false;
            Viewer.SetModel(null);
        }
        InstallProject(proj, folder);
    }

    public async Task OpenSpp(string? path = null)
    {
        path ??= await PickFile("Substance Painter project", "spp", "Painter projects", ["*.spp"]);
        if (path == null) return;
        RememberDir("spp", path);
        Project proj;
        try
        {
            proj = await Busy("Opening a Painter project", $"Reading {Path.GetFileName(path)}...", pw =>
                SppImport.Load(path, (_, _, text) => pw.Report(text + "..."), log: Log));
        }
        catch (Exception e) when (e is SppException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            await Error("Couldn't read the .spp", e);
            return;
        }
        InstallProject(proj, path);
        try
        {
            Model = MeshLoader.FromSpp(proj.Spp!);
            ModelFromSpp = true;
            Viewer.SetModel(Model);
            Log($"mesh: {Model.Triangles} triangles, {Model.Parts.Count} parts");
        }
        catch (InvalidDataException e) { Log("warning: " + e.Message); }
        foreach (var ts in proj.Sets.Values)
        {
            var rb = ts.Rebuild;
            if (rb?.Stats != null)
            {
                Log($"{ts.Name}: {rb.Leaves.Count} Painter layers rebuilt; together they match Painter's result to within 1/255 on {Py.F(100 * rb.Stats.Within1, 1)}% of texels, within 4/255 on {Py.F(100 * rb.Stats.Within4, 1)}%");
                continue;
            }
            Log($"{ts.Name}: Painter layers (not rebuilt, listed for reference):");
            foreach (var n in ts.Nodes())
                if (n.Reference && n.Parent is { Reference: true })
                    Log($"    {new string(' ', 2 * (n.Path().Count(c => c == '/') - 1))}{n.Name}{(n.Note.Length > 0 && n.Note != "folder" ? ": " + n.Note : "")}");
        }
        Refresh();
        _ = CheckGlSoon();
    }

    void InstallProject(Project proj, string source)
    {
        foreach (var w in proj.Warnings) Log("warning: " + w);
        Project = proj;
        Source = source;
        previewers.Clear();
        foreach (var (name, ts) in proj.Sets) previewers[name] = new Previewer(ts);
        lock (compGate) compCache.Clear();
        ExportNames.Clear();
        lastExport = null;
        Selected = null;
        bool isSpp = proj.Spp != null;
        foreach (var name in proj.SetNames)
        {
            var ts = proj.Sets[name];
            var (w, h) = ts.SizeOrDefault;
            Log($"{name}: {w}x{h}, channels {string.Join(", ", ts.Channels)}" + (isSpp ? "" : $", {ts.Nodes().Count} layers, tiles [{string.Join(", ", ts.Tiles)}]"));
        }
        SetCombo.ItemsSource = proj.SetNames.ToList();
        SetCombo.SelectedIndex = 0;
        UpdateEnabled();
        ShowWorkspace();
        OnSetChanged();
        Title = "PawBridge - " + Path.GetFileName(Path.TrimEndingDirectorySeparator(source));
        status.Text = $"Loaded {proj.Sets.Count} texture set(s) from {source}";
    }

    public async Task OpenModel(string? path = null)
    {
        path ??= await PickFile("Model", "model", "Models", [.. ModelExts.Select(e => "*" + e)]);
        if (path == null) return;
        RememberDir("model", path);
        Model m;
        try { m = await Task.Run(() => MeshLoader.Load(path)); }
        catch (Exception e) when (e is InvalidDataException or IOException or FormatException or UnauthorizedAccessException or System.Text.Json.JsonException or IndexOutOfRangeException or ArgumentException)
        {
            await Error("Couldn't load the model", e);
            return;
        }
        Model = m;
        ModelFromSpp = false;
        Viewer.SetModel(m);
        Log($"model {Path.GetFileName(path)}: {m.Triangles} triangles, materials: {string.Join(", ", m.Materials)}");
        if (m.Parts.Any(p => p.Uvs == null)) Log("warning: part of the model has no UVs, so it shows without texture");
        ShowWorkspace();
        Tabs.SelectedIndex = 0;
        Update3D();
        _ = CheckGlSoon();
    }

    // ---------------------------------------------------------------- drag and drop
    static string? KindOf(string path)
    {
        if (Directory.Exists(path)) return "psd";
        var low = path.ToLowerInvariant();
        if (low.EndsWith(".spp")) return "spp";
        if (low.EndsWith(".psd") || low.EndsWith(".psb")) return "psd-file";
        if (ModelExts.Any(low.EndsWith)) return "model";
        return null;
    }

#pragma warning disable CS0618 // DragEventArgs.Data: its replacement isn't in every 11.x release
    static List<string> DroppedPaths(DragEventArgs e) =>
        e.Data.GetFiles()?.Select(f => f.TryGetLocalPath()).OfType<string>().ToList() ?? [];
#pragma warning restore CS0618

    void OnDragOver(object? sender, DragEventArgs e) =>
        e.DragEffects = DroppedPaths(e).Any(p => KindOf(p) != null) ? DragDropEffects.Copy : DragDropEffects.None;

    async void OnDrop(object? sender, DragEventArgs e)
    {
        // Projects first, so a model dropped with them is shown with their textures.
        foreach (var p in DroppedPaths(e).OrderBy(p => KindOf(p) == "model"))
        {
            switch (KindOf(p))
            {
                case "spp": await OpenSpp(p); break;
                case "psd": await OpenPsds(p); break;
                case "psd-file": await OpenPsds(Path.GetDirectoryName(p)); break;
                case "model": await OpenModel(p); break;
            }
        }
    }

    // ---------------------------------------------------------------- tree
    void OnSetChanged()
    {
        var ts = CurrentSet;
        if (ts == null) return;
        var cur = Channel;
        var items = ts.Channels.Select(ch => new ComboBoxItem { Content = ChannelLabels.GetValueOrDefault(ch, ch), Tag = ch }).ToList();
        ChanCombo.ItemsSource = items;
        int i = items.FindIndex(it => (string)it.Tag! == cur);
        ChanCombo.SelectedIndex = i >= 0 ? i : 0;
        BuildTree();
        Refresh();
    }

    void OnChannelChanged()
    {
        if (CurrentSet == null || Channel == null) return;
        BuildTree();
        Refresh();
    }

    public void BuildTree()
    {
        Items.Clear();
        ItemsByUid.Clear();
        var ts = CurrentSet;
        if (ts == null) { Tree.ItemsSource = null; return; }
        var ch = Channel ?? "albedo";
        LayerItem Add(LayerNode node)
        {
            var it = new LayerItem(node);
            string Short(string note) => note.Length > 60 ? note[..60] : note;
            if (node.IsGroup)
            {
                it.Text = node.Name ?? "";
                it.Dim = node.Reference;
            }
            else if (node.Reference)   // an .spp layer recipe: listed, not converted
            {
                if (node.Note.Length > 0) it.Text = node.Name + "  - " + Short(node.Note);
                it.Dim = true;
            }
            else if (node.Sources.Count > 0 && !node.Sources.ContainsKey(ch))
            {
                it.Text = node.Note.Length > 0 ? node.Name + "  - " + Short(node.Note) : $"{node.Name}  (no {ChannelLabels.GetValueOrDefault(ch, ch)})";
                it.Dim = true;
            }
            ItemsByUid[node.Uid] = it;
            for (int k = node.Children.Count - 1; k >= 0; k--) it.Children.Add(Add(node.Children[k]));   // top layer first, like Painter
            return it;
        }
        for (int k = ts.Root.Children.Count - 1; k >= 0; k--) Items.Add(Add(ts.Root.Children[k]));
        Tree.ItemsSource = Items.ToList();
        _ = FillThumbnails(ts, Channel);
    }

    Control BuildRow(LayerItem item)
    {
        var node = item.Node;
        var ch = Channel ?? "albedo";
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,46,70,120,48"), Background = Brushes.Transparent };
        var vis = new CheckBox { IsChecked = node.UserVisible, IsEnabled = !node.Reference, MinWidth = 0, Margin = new Thickness(0, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center };
        vis.IsCheckedChanged += (_, _) => { node.UserVisible = vis.IsChecked == true; Changed(); };
        item.Visible = vis;
        Grid.SetColumn(vis, 0);
        grid.Children.Add(vis);
        if (node.IsGroup)
        {
            var folder = new PathIcon
            {
                Data = Avalonia.Media.Geometry.Parse("M1,3 L6,3 L8,5 L15,5 L15,14 L1,14 Z"), Width = 18, Height = 16,
                Foreground = node.Reference ? Look.Gray : Look.Hint, Margin = new Thickness(9, 1, 15, 1),
            };
            Grid.SetColumn(folder, 1);
            grid.Children.Add(folder);
        }
        else
        {
            item.Thumb = new Image { Width = ThumbSize, Height = ThumbSize, Margin = new Thickness(0, 1, 6, 1) };
            Grid.SetColumn(item.Thumb, 1);
            grid.Children.Add(item.Thumb);
        }
        var name = new TextBlock { Text = item.Text, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        item.Name = name;
        if (node.IsGroup) name.FontWeight = FontWeight.Bold;
        if (item.Dim) name.Foreground = Look.Gray;
        if (node.Note.Length > 0) ToolTip.SetTip(name, node.Note);
        Grid.SetColumn(name, 2);
        grid.Children.Add(name);
        if (!node.IsGroup && !node.Reference)
        {
            item.Alpha = new Image { Width = ThumbSize, Height = ThumbSize, Margin = new Thickness(4, 1) };
            ToolTip.SetTip(item.Alpha, "Layer alpha (white = painted)");
            item.Alpha.DoubleTapped += (_, e) => { ShowInTwoD(node, 2); e.Handled = true; };
            Grid.SetColumn(item.Alpha, 3);
            grid.Children.Add(item.Alpha);
        }
        if (node.HasMask)
        {
            item.Mask = new Image { Width = ThumbSize, Height = ThumbSize, Margin = new Thickness(2, 1) };
            var maskOn = new CheckBox { IsChecked = node.MaskEnabled, MinWidth = 0, VerticalAlignment = VerticalAlignment.Center };
            maskOn.IsCheckedChanged += (_, _) => { node.MaskEnabled = maskOn.IsChecked == true; Changed(); };
            item.MaskOn = maskOn;
            var mrow = new StackPanel { Orientation = Orientation.Horizontal, Children = { item.Mask, maskOn } };
            ToolTip.SetTip(mrow, "Layer mask (tick to use it)");
            item.Mask.DoubleTapped += (_, e) => { ShowInTwoD(node, 3); e.Handled = true; };
            Grid.SetColumn(mrow, 4);
            grid.Children.Add(mrow);
        }
        if (!node.Reference)
        {
            var mode = node.BlendFor(ch);
            var blend = new TextBlock
            {
                Text = PrettyBlend.GetValueOrDefault(mode) ?? Bundle.TitleWords(mode.Replace('_', ' ')), VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6, 0),
            };
            if (!Bundle.BlendToPawPaint.ContainsKey(mode))
            {
                blend.Foreground = Look.Warn;
                ToolTip.SetTip(blend, "PawPaint has no such blend mode; exported as Normal");
            }
            Grid.SetColumn(blend, 5);
            grid.Children.Add(blend);
            var op = new TextBlock { Text = $"{Py.Round0(node.OpacityFor(ch) * 100)}%", VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
            Grid.SetColumn(op, 6);
            grid.Children.Add(op);
        }
        grid.DoubleTapped += (_, _) => { if (!node.IsGroup) ShowInTwoD(node, 1); };
        item.ShowThumbs();
        return grid;
    }

    /// <summary>Thumbnails, made off the window's thread.</summary>
    async Task FillThumbnails(TextureSet ts, string? ch)
    {
        if (ch == null || !previewers.TryGetValue(ts.Name, out var pv)) return;
        int gen = refreshGen;
        var items = ItemsByUid.Values.ToList();
        foreach (var item in items)
        {
            var node = item.Node;
            if (node.Reference || (node.IsGroup && !node.HasMask)) continue;
            var thumbs = await Task.Run(() =>
            {
                WriteableBitmap? color = null, alpha = null, mask = null;
                byte[]? colorPx = null, alphaPx = null, maskPx = null;
                (int, int) cs = default, ms = default;
                if (!node.IsGroup && pv.LayerRgba(node, ch) is { } rgba)
                {
                    var t = Bitmaps.Thumb(rgba, ThumbSize);
                    colorPx = Previewer.ToBytes(Bitmaps.OverChecker(t));
                    alphaPx = Previewer.ToBytes(t.Channel(3));
                    cs = (t.Width, t.Height);
                }
                if (node.HasMask && pv.LayerMask(node) is { } m)
                {
                    var t = Bitmaps.Thumb(m, ThumbSize);
                    maskPx = Previewer.ToBytes(t);
                    ms = (t.Width, t.Height);
                }
                return (colorPx, alphaPx, cs, maskPx, ms, color, alpha, mask);
            });
            if (Channel != ch || CurrentSet != ts) return;   // the tree changed meanwhile
            if (thumbs.colorPx != null)
            {
                item.ThumbBitmap = Bitmaps.FromBytes(thumbs.colorPx, thumbs.cs.Item1, thumbs.cs.Item2, 3);
                item.AlphaBitmap = Bitmaps.FromBytes(thumbs.alphaPx!, thumbs.cs.Item1, thumbs.cs.Item2, 1);
            }
            if (thumbs.maskPx != null) item.MaskBitmap = Bitmaps.FromBytes(thumbs.maskPx, thumbs.ms.Item1, thumbs.ms.Item2, 1);
            item.ShowThumbs();
        }
        _ = gen;
    }

    void Changed()
    {
        if (CurrentSet is { } ts)
            lock (compGate)
                foreach (var k in compCache.Keys.Where(k => k.Item1 == ts.Name).ToList()) compCache.Remove(k);
        refreshTimer.Stop();
        refreshTimer.Start();
    }

    /// <summary>Shows a layer in the 2D tab: 1 its pixels, 2 its alpha, 3 its mask (a double-click).</summary>
    public void ShowLayer(LayerNode node, int mode) => ShowInTwoD(node, mode);

    void ShowInTwoD(LayerNode node, int mode)
    {
        if (node.IsGroup) return;
        Selected = node;
        ViewCombo.SelectedIndex = mode == 3 && !node.HasMask ? 1 : mode;
        Tabs.SelectedIndex = 1;
        Update2D();
    }

    public void SetAll(bool on)
    {
        if (CurrentSet is not { } ts) return;
        foreach (var n in ts.Nodes()) if (!n.Reference) n.UserVisible = on;
        lock (compGate) compCache.Clear();
        BuildTree();
        Refresh();
    }

    public void ResetVisibility()
    {
        if (CurrentSet is not { } ts) return;
        foreach (var n in ts.Nodes())
        {
            n.UserVisible = n.Visible;
            n.MaskEnabled = !n.MaskDisabledInPsd;
        }
        lock (compGate) compCache.Clear();
        BuildTree();
        Refresh();
    }

    /// <summary>Used by --hide on the command line and by tests.</summary>
    public int SetVisibleByName(string name, bool on)
    {
        int hits = 0;
        foreach (var ts in Project?.Sets.Values ?? Enumerable.Empty<TextureSet>())
            foreach (var n in ts.Nodes())
                if (n.Name == name && !n.Reference)
                {
                    n.UserVisible = on;
                    hits++;
                }
        lock (compGate) compCache.Clear();
        BuildTree();
        Refresh();
        return hits;
    }

    /// <summary>Ticks or unticks a layer, as its checkbox does (whether or not its row is on screen).</summary>
    public void SetLayerVisible(LayerNode node, bool on)
    {
        if (ItemsByUid.TryGetValue(node.Uid, out var item) && item.Visible != null) item.Visible.IsChecked = on;
        else
        {
            node.UserVisible = on;
            Changed();
        }
    }

    public void Select(LayerNode node)
    {
        if (ItemsByUid.TryGetValue(node.Uid, out var item)) Tree.SelectedItem = item;
        Selected = node;
        Update2D();
    }

    // ---------------------------------------------------------------- views
    ImageF? CompositeOf(string set, string ch)
    {
        lock (compGate) if (compCache.TryGetValue((set, ch), out var c)) return c;
        var ts = Project!.Sets[set];
        if (!ts.Kinds.ContainsKey(ch)) return null;
        var img = previewers[set].Composite(ch);
        lock (compGate) compCache[(set, ch)] = img;
        return img;
    }

    public void Refresh()
    {
        Update2D();
        Update3D();
    }

    public async void Update2D()
    {
        var ts = CurrentSet;
        var ch = Channel;
        if (ts == null || ch == null || !previewers.TryGetValue(ts.Name, out var pv)) return;
        int mode = Math.Max(0, ViewCombo.SelectedIndex);
        var node = Selected;
        int gen = ++refreshGen;
        var img = await Task.Run(() =>
        {
            if (mode == 0 || node == null) return CompositeOf(ts.Name, ch);
            if (mode == 1) return node.IsGroup ? null : pv.LayerRgba(node, ch) is { } r ? Bitmaps.OverChecker(r) : null;
            if (mode == 2) return node.IsGroup ? null : pv.LayerRgba(node, ch)?.Channel(3);
            return node.HasMask ? pv.LayerMask(node) : null;
        });
        if (gen != refreshGen) return;   // something newer is being drawn
        if (img == null)
        {
            img = ImageF.Filled(pv.Pw, pv.Ph, [45 / 255f, 45 / 255f, 45 / 255f]);
            if (Tabs.SelectedIndex == 1)
                status.Text = $"Nothing to show for '{node?.Name ?? ""}' in {ChannelLabels.GetValueOrDefault(ch, ch)}";
        }
        TexView.SetImage(Bitmaps.FromImage(img));
    }

    /// <summary>model material -> texture set name: the set with the same name, else the shortest
    /// one ending with the material's name (Robot_Body, not Robot_UpperBody, for Body).</summary>
    public Dictionary<string, string> MaterialMap()
    {
        if (Project == null || Model == null) return [];
        var sets = Project.SetNames.ToList();
        var outMap = new Dictionary<string, string>();
        foreach (var mat in Model.Materials)
        {
            var exact = sets.Where(s => string.Equals(s, mat, StringComparison.OrdinalIgnoreCase)).ToList();
            var hits = exact.Count > 0 ? exact : sets.Where(s => Names.MatchMaterial(s, [mat]) != null).ToList();
            if (hits.Count > 0) outMap[mat] = hits.OrderBy(h => h.Length).First();
        }
        if (outMap.Count == 0 && sets.Count == 1) outMap = Model.Materials.ToDictionary(m => m, _ => sets[0]);
        return outMap;
    }

    public async void Update3D()
    {
        if (Project == null || Model == null) return;
        var ch = Channel ?? "albedo";
        var map = MaterialMap();
        var model = Model;
        var tex = await Task.Run(() =>
        {
            var t = new Dictionary<string, (byte[], int, int)>();
            foreach (var (mat, s) in map)
            {
                var img = CompositeOf(s, ch) ?? CompositeOf(s, "albedo");
                if (img != null) t[mat] = (Previewer.ToBytes(img), img.Width, img.Height);
            }
            return t;
        });
        if (model != Model) return;
        var unmatched = Model.Materials.Where(m => !tex.ContainsKey(m)).ToList();
        if (unmatched.Count > 0) status.Text = "No texture set for material(s): " + string.Join(", ", unmatched);
        Viewer.SetTextures(tex);
    }

    // ---------------------------------------------------------------- export
    /// <summary>texture set -> the PawPaint material name to import it into.</summary>
    public Dictionary<string, string> DefaultNames()
    {
        if (Project == null) return [];
        var sets = Project.SetNames.ToList();
        Dictionary<string, string> names;
        if (Project.Spp != null) names = sets.ToDictionary(s => s, s => ObjWriter.ObjName(s));   // as model.obj will name them
        else
        {
            names = [];
            if (Model != null)
                foreach (var (mat, s) in MaterialMap()) names.TryAdd(s, mat);
            var stripped = Names.CommonPrefixStrip(sets);
            foreach (var s in sets) names.TryAdd(s, stripped[s]);
        }
        foreach (var (s, n) in ExportNames) if (names.ContainsKey(s)) names[s] = n;
        return names;
    }

    public string DefaultOutDir()
    {
        if (lastExport != null) return lastExport;
        if (Source == null) return Path.Combine(StartDir("export"), "pawpaint_export");
        var src = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Source));
        return Path.Combine(Path.GetDirectoryName(src) ?? ".", Path.GetFileNameWithoutExtension(src) + "_pawpaint");
    }

    public ExportDialog NewExportDialog() =>
        new(Project!, DefaultNames(), DefaultOutDir(), Project!.Spp is { Meshes.Count: > 0 });

    public async Task<string?> ExportDialogAsync()
    {
        if (Project == null)
        {
            await MessageBox.Show(this, "PawBridge", "Open a .spp project or a PSD folder first.");
            return null;
        }
        var dlg = NewExportDialog();
        var s = await dlg.ShowDialog<ExportSettings?>(this);
        if (s == null) return null;
        foreach (var (k, v) in s.Names) ExportNames[k] = v;
        settings.Set("dirs/export", Path.GetDirectoryName(s.OutDir));
        return await RunExport(s.OutDir, s.Names, s.Only, s.SkipHidden, s.Normal, s.WriteModel, true, s.SppLayers);
    }

    /// <summary>Exports with the default names and options.</summary>
    public Task<string?> Export(string outDir) => RunExport(outDir, DefaultNames(), showResult: false);

    public async Task<string?> RunExport(string outDir, Dictionary<string, string> names, List<string>? only = null, bool skipHidden = false,
                                         string? normal = null, bool writeModel = true, bool showResult = true, bool sppLayers = true)
    {
        var project = Project!;
        var report = new List<ExportReport>();
        System.Text.Json.Nodes.JsonObject index;
        try
        {
            index = await Busy("Export to PawPaint", "Exporting...", pw =>
            {
                string current = "";
                int si = 0, sn = 0;
                return Bundle.ExportProject(project, outDir, new Bundle.Options
                {
                    Names = names, Only = only, SkipHidden = skipHidden, NormalConvention = normal, WriteModel = writeModel,
                    Log = Log, Report = report, SppLayers = sppLayers,
                    OnSet = (i, n, name) => (current, si, sn) = (name, i, n),
                    Progress = (i, n, name) =>
                    {
                        pw.Report($"{current} (texture set {si} of {sn})\nLayer {i} of {n}: {name}", i, n);
                        return !pw.Canceled;
                    },
                });
            }, cancelable: true);
        }
        catch (ExportCancelledException)
        {
            Log($"Export canceled. {outDir} is incomplete; export again before importing it.");
            status.Text = "Export canceled";
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or PawBridge.Psd.PsdException or SppException)
        {
            await Error("Export failed", e);
            return null;
        }
        lastExport = outDir;
        status.Text = "Exported to " + outDir;
        if (showResult) await new ExportResultDialog(outDir, report, index).ShowDialog(this);
        return outDir;
    }

    // ---------------------------------------------------------------- help
    async Task ShowHelp() => await MessageBox.Show(this, "Getting work into PawPaint",
        "1. Open your work\n" +
        "A .spp project gives Painter's layers (rebuilt), its final textures and the mesh, read straight from the file. " +
        "A folder of PSD exports (Painter: File > Export Textures, file type PSD, a preset with separate maps) gives every layer as its own PawPaint layer; open your model too.\n\n" +
        "2. Choose what to keep\n" +
        "Untick layers or masks in the Layers panel. What you see is what gets exported.\n\n" +
        "3. Export to PawPaint (Ctrl+E)\n" +
        "Pick a folder and the PawPaint material each texture set goes into.\n\n" +
        "4. Import in PawPaint\n" +
        "Open the model (model.obj for a .spp), run Plugins > Substance Import..., paste the folder, press Enter and click Import. " +
        "The plugin is substance_import.lua: Help > Install PawPaint Plugin... puts it in PawPaint's scripts folder.");

    /// <summary>Copies PawPaint's importer for these bundles (substance_import.lua, shipped with
    /// PawBridge) into PawPaint's scripts folder. folder: skip the questions (tests).</summary>
    public async Task<string?> InstallPlugin(string? folder = null)
    {
        const string title = "Install PawPaint Plugin";
        bool ask = folder == null;
        if (PawBridge.Resources.PluginBytes() == null)
        {
            await MessageBox.Show(this, title, "This copy of PawBridge doesn't include substance_import.lua. It's in pawpaint-plugin/pawpaint/scripts in the PawPort source.");
            return null;
        }
        if (folder == null)
        {
            var found = PawBridge.Resources.PawPaintScriptsDirs();
            if (found.Count > 0)
            {
                var choice = await MessageBox.Show(this, title, "Copy substance_import.lua into PawPaint's scripts folder?",
                                                   found[0] + "\n\nAn older copy there is replaced.", ["Install", "Choose Another Folder...", "Cancel"]);
                if (choice == "Install") folder = found[0];
                else if (choice != "Choose Another Folder...") return null;
            }
            if (folder == null)
            {
                var res = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
                {
                    Title = "PawPaint's scripts folder (Steam: PawPaint > Manage > Browse local files)",
                    SuggestedStartLocation = await StorageProvider.TryGetFolderFromPathAsync(found.Count > 0 ? found[0] : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)),
                });
                folder = res.Count > 0 ? res[0].TryGetLocalPath() : null;
                if (folder == null) return null;
            }
        }
        string dst;
        try { dst = PawBridge.Resources.InstallPlugin(folder); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            await Error("Couldn't install the PawPaint plugin", e);
            return null;
        }
        Log("PawPaint plugin installed: " + dst);
        if (ask)
            await MessageBox.Show(this, title,
                $"Installed {dst}.\n\nRestart PawPaint, then use Plugins > Substance Import.... If it isn't in the Plugins menu, pick substance_import.lua as a script to run each time PawPaint starts, or add this line to scripts/autoload.lua:\n\ndofile(\"{dst.Replace('\\', '/')}\")");
        return dst;
    }

    async Task ShowAbout() => await MessageBox.Show(this, "About PawBridge",
        $"PawBridge {AppInfo.Version}\nTurns Substance 3D Painter projects and layered PSD exports into PawPaint layer bundles, on Windows and Linux.");

    // ---------------------------------------------------------------- start-up options and screenshots
    public async Task ApplyOptions(GuiOptions o)
    {
        if (o.Psd != null) await OpenPsds(o.Psd);
        if (o.Spp != null) await OpenSpp(o.Spp);
        if (o.Model != null) await OpenModel(o.Model);
        foreach (var name in o.Hide) SetVisibleByName(name, false);
        if (o.Tab == "2d") Tabs.SelectedIndex = 1;
        if (o.Screenshot != null)
        {
            await Task.Delay(1500);
            await SaveScreenshot(o.Screenshot);
            Close();
        }
    }

    public async Task SaveScreenshot(string path)
    {
        double scale = RenderScaling;
        var size = new PixelSize((int)(Bounds.Width * scale), (int)(Bounds.Height * scale));
        using var rtb = new RenderTargetBitmap(size, new Vector(96 * scale, 96 * scale));
        rtb.Render(this);
        // The window render doesn't include the OpenGL view; paint it in.
        if (Tabs.SelectedIndex == 0 && Viewer.IsEffectivelyVisible && await Viewer.CaptureAsync() is { } gl)
        {
            var at = Viewer.TranslatePoint(new Point(0, 0), this) ?? new Point(0, 0);
            using var ctx = rtb.CreateDrawingContext(false);
            ctx.DrawImage(gl, new Rect(at, Viewer.Bounds.Size));
        }
        rtb.Save(path);
    }
}

static class AppInfo
{
    public static string Version =>
        (typeof(AppInfo).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .FirstOrDefault() as System.Reflection.AssemblyInformationalVersionAttribute)?.InformationalVersion.Split('+')[0] ?? "?";
}
