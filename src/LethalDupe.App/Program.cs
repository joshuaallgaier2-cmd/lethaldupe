using Avalonia;
using LethalDupe.Core;

namespace LethalDupe;

sealed class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        Launch.Args = args;
        if (args.Any(arg => arg is "--self-test"))
        {
            if (OperatingSystem.IsWindows())
                WindowsConsole.Attach();
            return SelfTest.Run(Console.Out);
        }

        if (args.Any(arg => arg is "--version" or "-v"))
        {
            Console.WriteLine("lethaldupe " + AppVersion.Current);
            return 0;
        }

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        return 0;
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}

public static class Launch
{
    public static string[] Args { get; set; } = [];
    public static bool Sample => Args.Any(arg => arg is "--sample");
}

public static class AppVersion
{
    public static string Current { get; } =
        typeof(AppVersion).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
}

static class WindowsConsole
{
    public static void Attach()
    {
        if (OperatingSystem.IsWindows())
            AllocConsole();
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool AllocConsole();
}
