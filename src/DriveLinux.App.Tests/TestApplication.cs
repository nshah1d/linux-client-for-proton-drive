using Avalonia;
using Avalonia.Headless;

[assembly: AvaloniaTestApplication(typeof(DriveLinux.App.Tests.TestApplication))]

namespace DriveLinux.App.Tests;

/// <summary>The app on Avalonia's headless platform, drawing with Skia so a rendered frame holds real pixels.</summary>
public static class TestApplication
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}
