using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media;

namespace PawBridge.App;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        Resources["SystemAccentColor"] = Color.Parse("#d6783c");
        Resources["SystemAccentColorDark1"] = Color.Parse("#c06a33");
        Resources["SystemAccentColorLight1"] = Color.Parse("#e48a50");
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var win = new MainWindow();
            desktop.MainWindow = win;
            win.Opened += async (_, _) => await win.ApplyOptions(Program.Options);
        }
        base.OnFrameworkInitializationCompleted();
    }
}
