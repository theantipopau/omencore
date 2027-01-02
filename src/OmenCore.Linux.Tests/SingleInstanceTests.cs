using FluentAssertions;
using OmenCore.Avalonia.Services;

namespace OmenCore.Linux.Tests;

public class SingleInstanceTests
{
    [Fact]
    public void SecondCopy_IsRefused_AndAsksTheFirstToShow_UntilTheFirstEnds()
    {
        var directory = Path.Combine(Path.GetTempPath(), "omencore-single-" + Guid.NewGuid().ToString("N"));
        try
        {
            SingleInstance.TryAcquire(directory).Should().BeTrue();
            using var shown = new ManualResetEventSlim();
            SingleInstance.OnShowRequested(directory, shown.Set);

            SingleInstance.TryAcquire(directory).Should().BeFalse();
            shown.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();

            SingleInstance.Release();
            SingleInstance.TryAcquire(directory).Should().BeTrue();
        }
        finally
        {
            SingleInstance.Release();
            Directory.Delete(directory, recursive: true);
        }
    }
}
