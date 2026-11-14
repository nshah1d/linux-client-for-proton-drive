using System.Diagnostics;
using System.Globalization;
using DriveLinux.Service.Sessions;
using Xunit;

namespace DriveLinux.Service.Tests;

/// <summary>A terminal command asked to end by a signal is cancelled, so it can end what it began.</summary>
[Collection(nameof(ProcessWideCollections))]
public sealed class TerminationSignalsTests
{
    /// <summary>A closed terminal sends a hangup, which ends a command the same way Ctrl+C does.</summary>
    [Fact]
    public void AHangupCancelsTheCommand()
    {
        using var ended = new CancellationTokenSource();
        using (new TerminationSignals(ended))
        {
            using var hangup = Process.Start("kill", ["-HUP", Environment.ProcessId.ToString(CultureInfo.InvariantCulture)]);
            hangup.WaitForExit();

            Assert.True(ended.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(10)));
        }
    }
}
