using Avalonia;
using Avalonia.Headless;

[assembly: AvaloniaTestApplication(typeof(Sparkie.App.Tests.TestAppBuilder))]

namespace Sparkie.App.Tests;

public static class TestAppBuilder
{
    // Real Skia rendering (not headless drawing) so screenshots show what Windows users would see.
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
        .UseSkia()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
        .WithInterFont();
}
