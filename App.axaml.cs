using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using FluxDM.Engine;

namespace FluxDM;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            DownloadManager.Instance.Initialize();
            desktop.MainWindow = new MainWindow(Program.StartupRequest);
        }

        base.OnFrameworkInitializationCompleted();
    }
}
