using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Sift.App.Engine;
using Sift.App.Models;
using Sift.App.Services;
using Sift.App.ViewModels;
using Sift.App.Views;

namespace Sift.App;

public sealed class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var window = new MainWindow();
            var store = new SettingsStore(SettingsStore.DefaultPath());
            MainViewModel? vm = null;
            var launcher = new ProcessEngineLauncher(() => EnginePathResolver.Resolve(vm?.Settings.EnginePath));
            var engine = new EngineClient(launcher);
            vm = new MainViewModel(engine, new AvaloniaScheduler(), new SystemShell(),
                new AvaloniaClipboard(window), new SystemPlatform(), store);
            window.Attach(vm, FolderRules.FromArgs(desktop.Args ?? Array.Empty<string>()));
            desktop.MainWindow = window;
        }
        base.OnFrameworkInitializationCompleted();
    }
}
