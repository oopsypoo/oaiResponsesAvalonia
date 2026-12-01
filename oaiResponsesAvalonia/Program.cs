using Avalonia;
using oaiResponsesAvalonia.Services;
using System;

namespace oaiResponsesAvalonia;

sealed class Program
{
    /// <summary>
    /// Starts Avalonia's classic desktop lifetime with the configured application builder.
    /// </summary>
    [STAThread]
    public static void Main(string[] args)
    {
        RuntimeOptions.Configure(args);
        BuildAvaloniaApp()
            .StartWithClassicDesktopLifetime(RuntimeOptions.FilterFrameworkArguments(args));
    }

    /// <summary>
    /// Configures the application, platform detection, fonts, developer tools, and trace logging.
    /// </summary>
    public static AppBuilder BuildAvaloniaApp()
    {
        var builder = AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont();
#if DEBUG
        builder = builder.WithDeveloperTools();
#endif
        /* Need subscription to use developer tools
#if DEBUG
        builder = builder.WithDeveloperTools();
#endif
        */
        return builder.LogToTrace();
    }
}
