using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;

namespace CustomVnc;

static class Program
{
    public static int ExitCode;

    [STAThread]
    static int Main(string[] args)
    {
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            // The default Mac menu would keep Command+Q and Command+H here instead of sending them on.
            .With(new MacOSPlatformOptions { DisableDefaultApplicationMenuItems = true })
            .StartWithClassicDesktopLifetime(args);
        return ExitCode;
    }
}

class App : Application
{
    public override void Initialize()
    {
        Name = "customVNC";
        Styles.Add(new FluentTheme());
        var quit = new NativeMenuItem("Quit customVNC");
        quit.Click += (_, _) => (ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();
        NativeMenu.SetMenu(this, new NativeMenu { quit });
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            bool asking = Environment.GetEnvironmentVariable(AskPass.Variable) == "1";
            string question = desktop.Args is { Length: > 0 } a ? a[0] : "SSH password:";
            desktop.MainWindow = asking ? new AskPass(question) : new MainWindow();
        }
        base.OnFrameworkInitializationCompleted();
    }
}
