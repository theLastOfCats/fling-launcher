using Avalonia.Headless.XUnit;
using FlingLauncher.Tests;

namespace FlingLauncher.Tests;

public class SkeletonTests
{
    [AvaloniaFact]
    public void Scratch_home_is_wired()
    {
        TestAppBuilder.ResetHome();
        Assert.StartsWith(TestAppBuilder.Home, TestAppBuilder.DataDir, StringComparison.Ordinal);
    }
}
