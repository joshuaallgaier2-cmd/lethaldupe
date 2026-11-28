using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using LethalDupe.Services;
using LethalDupe.ViewModels;
using LethalDupe.Views;

namespace LethalDupe;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            IAppSession session = Launch.Sample ? new SampleAppSession() : new HostAppSession();
            desktop.MainWindow = new MainWindow
            {
                DataContext = new ShellViewModel(session),
            };
        }

        base.OnFrameworkInitializationCompleted();
    }
}
