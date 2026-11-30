using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;

namespace PawBridge.App;

static class Look
{
    public static readonly Color Accent = Color.Parse("#d6783c");
    public static readonly IBrush AccentBrush = new SolidColorBrush(Accent);
    public static readonly IBrush Hint = new SolidColorBrush(Color.Parse("#9a9ca3"));
    public static readonly IBrush Gray = new SolidColorBrush(Color.FromRgb(130, 130, 130));
    public static readonly IBrush Warn = new SolidColorBrush(Color.FromRgb(220, 140, 60));
    public static readonly IBrush Bar = new SolidColorBrush(Color.Parse("#33363c"));
    public static readonly IBrush BarBorder = new SolidColorBrush(Color.Parse("#25272b"));
    public static readonly IBrush ViewBack = new SolidColorBrush(Color.FromRgb(40, 42, 46));

    public static TextBlock HintText(string text) => new() { Text = text, Foreground = Hint, TextWrapping = TextWrapping.Wrap };

    public static Button Primary(string text)
    {
        var b = new Button
        {
            Content = text, Background = AccentBrush, Foreground = Brushes.White, FontWeight = FontWeight.SemiBold,
            Padding = new Thickness(14, 5),
        };
        b.Classes.Add("accent");
        return b;
    }

    public static WindowIcon? Icon()
    {
        try { return new WindowIcon(AssetLoader.Open(new Uri("avares://PawBridge/Assets/pawbridge.png"))); }
        catch (Exception e) when (e is IOException or InvalidOperationException or FileNotFoundException) { return null; }
    }
}

sealed class Relay(Action run, Func<bool>? can = null) : ICommand
{
    public event EventHandler? CanExecuteChanged;
    public bool CanExecute(object? parameter) => can?.Invoke() ?? true;
    public void Execute(object? parameter) => run();
    public void Changed() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}

/// <summary>Images for the window, from RGB / RGBA / gray bytes.</summary>
static class Bitmaps
{
    public static WriteableBitmap FromBytes(byte[] px, int w, int h, int channels)
    {
        var bmp = new WriteableBitmap(new PixelSize(Math.Max(1, w), Math.Max(1, h)), new Vector(96, 96), PixelFormat.Rgba8888, AlphaFormat.Unpremul);
        using var fb = bmp.Lock();
        var row = new byte[w * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int s = (y * w + x) * channels;
                if (channels == 1) { row[x * 4] = row[x * 4 + 1] = row[x * 4 + 2] = px[s]; row[x * 4 + 3] = 255; }
                else
                {
                    row[x * 4] = px[s]; row[x * 4 + 1] = px[s + 1]; row[x * 4 + 2] = px[s + 2];
                    row[x * 4 + 3] = channels == 4 ? px[s + 3] : (byte)255;
                }
            }
            Marshal.Copy(row, 0, fb.Address + y * fb.RowBytes, w * 4);
        }
        return bmp;
    }

    public static WriteableBitmap FromImage(ImageF img) => FromBytes(Previewer.ToBytes(img), img.Width, img.Height, img.Channels);

    static float Checker(int y, int x, int size = 8) => 0.55f + 0.25f * ((y / size + x / size) % 2);

    /// <summary>RGBA over a checkerboard, as RGB.</summary>
    public static ImageF OverChecker(ImageF rgba)
    {
        var o = new ImageF(rgba.Width, rgba.Height, 3);
        for (int y = 0; y < rgba.Height; y++)
            for (int x = 0; x < rgba.Width; x++)
            {
                int i = y * rgba.Width + x;
                float a = rgba.Data[i * 4 + 3], c = Checker(y, x);
                for (int k = 0; k < 3; k++) o.Data[i * 3 + k] = rgba.Data[i * 4 + k] * a + c * (1 - a);
            }
        return o;
    }

    /// <summary>Every step-th pixel, so the longer side is about size.</summary>
    public static ImageF Thumb(ImageF img, int size = 36) => img.Strided(Math.Max(1, Math.Max(img.Width, img.Height) / size));
}

/// <summary>Remembered window size and folders (a JSON file in the user's settings folder).</summary>
sealed class Settings
{
    readonly string path;
    readonly JsonObject data;

    public Settings()
    {
        var dir = Environment.GetEnvironmentVariable("PAWBRIDGE_CONFIG_DIR")
                  ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PawBridge");
        path = Path.Combine(dir, "settings.json");
        try { data = JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { data = []; }
    }

    public string? Get(string key) => data[key]?.GetValue<string>();
    public double? GetNumber(string key) => data[key] is JsonValue v && v.TryGetValue<double>(out var d) ? d : null;

    public void Set(string key, object? value)
    {
        data[key] = value switch { null => null, string s => s, double d => d, int i => i, bool b => b, _ => value.ToString() };
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, data.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}

/// <summary>A message with buttons; the result is the clicked button's text (null if closed).</summary>
sealed class MessageBox : Window
{
    MessageBox(string title, string text, string? detail, string[] buttons, int defaultButton)
    {
        Title = title;
        Icon = Look.Icon();
        SizeToContent = SizeToContent.WidthAndHeight;
        MaxWidth = 640;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var panel = new StackPanel { Margin = new Thickness(20), Spacing = 12 };
        panel.Children.Add(new SelectableTextBlock { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 600 });
        if (detail != null)
            panel.Children.Add(new SelectableTextBlock { Text = detail, TextWrapping = TextWrapping.Wrap, MaxWidth = 600, Foreground = Look.Hint });
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        for (int i = 0; i < buttons.Length; i++)
        {
            var label = buttons[i];
            var b = i == defaultButton ? Look.Primary(label) : new Button { Content = label };
            b.IsDefault = i == defaultButton;
            b.Click += (_, _) => Close(label);
            row.Children.Add(b);
        }
        panel.Children.Add(row);
        Content = panel;
    }

    public static Task<string?> Show(Window owner, string title, string text, string? detail = null, string[]? buttons = null, int defaultButton = 0)
    {
        var box = new MessageBox(title, text, detail, buttons ?? ["OK"], defaultButton);
        return box.ShowDialog<string?>(owner);
    }
}

/// <summary>A small window that says what's happening, with an optional Cancel.</summary>
sealed class ProgressWindow : Window
{
    readonly TextBlock label = new() { TextWrapping = TextWrapping.Wrap, MinWidth = 380, MaxWidth = 480 };
    readonly ProgressBar bar = new() { Minimum = 0, Maximum = 1, IsIndeterminate = true, Height = 6 };
    public volatile bool Canceled;
    bool done;

    public ProgressWindow(string title, string text, bool cancelable)
    {
        Title = title;
        Icon = Look.Icon();
        SizeToContent = SizeToContent.WidthAndHeight;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        label.Text = text;
        var panel = new StackPanel { Margin = new Thickness(20), Spacing = 12 };
        panel.Children.Add(label);
        panel.Children.Add(bar);
        if (cancelable)
        {
            var cancel = new Button { Content = "Cancel", HorizontalAlignment = HorizontalAlignment.Right };
            cancel.Click += (_, _) => { Canceled = true; cancel.IsEnabled = false; label.Text += "\nCanceling..."; };
            panel.Children.Add(cancel);
        }
        Content = panel;
        Closing += (_, e) => { if (!done) e.Cancel = true; };   // closed by the work, not by the user
    }

    public void Report(string text, int i = -1, int n = -1) => Dispatcher.UIThread.Post(() =>
    {
        label.Text = text;
        if (n > 0)
        {
            bar.IsIndeterminate = false;
            bar.Maximum = n;
            bar.Value = Math.Min(i, n);
        }
    });

    public void Finish()
    {
        done = true;
        Close();
    }
}
