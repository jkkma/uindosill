using System.Diagnostics;

namespace Parakeet.Cli.Tests;

public sealed class DoctorCommandTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACancelledOrTimedOutProbeIsReapedBeforeReturning(bool cancelFromCaller)
    {
        var start = new ProcessStartInfo
        {
            FileName = OperatingSystem.IsWindows() ? "powershell.exe" : "/bin/sleep",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in OperatingSystem.IsWindows()
                     ? new[] { "-NoProfile", "-NonInteractive", "-Command", "Start-Sleep -Seconds 30" }
                     : ["30"])
        {
            start.ArgumentList.Add(argument);
        }

        using var child = Process.Start(start)!;
        using var cancellation = new CancellationTokenSource();
        try
        {
            var probe = DoctorCommand.ReadProbeAsync(
                child, cancelFromCaller ? TimeSpan.FromSeconds(10) : TimeSpan.FromMilliseconds(100), cancellation.Token);

            if (cancelFromCaller)
            {
                cancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => probe.WaitAsync(TimeSpan.FromSeconds(5)));
            }
            else
            {
                Assert.Contains("timed out", await probe.WaitAsync(TimeSpan.FromSeconds(5)), StringComparison.Ordinal);
            }

            Assert.True(child.HasExited);
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync();
            }
        }
    }
}
