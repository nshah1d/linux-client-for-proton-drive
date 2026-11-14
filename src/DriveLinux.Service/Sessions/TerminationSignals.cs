using System.Runtime.InteropServices;

namespace DriveLinux.Service.Sessions;

/// <summary>
/// Cancels a source when a terminal command is asked to end, by Ctrl+C, a closed terminal or a stop, so what the command
/// began can be ended rather than left behind when the process goes.
/// </summary>
internal sealed class TerminationSignals : IDisposable
{
    private readonly PosixSignalRegistration[] _registrations;

    public TerminationSignals(CancellationTokenSource cancelled)
    {
        _registrations = [.. new[] { PosixSignal.SIGINT, PosixSignal.SIGTERM, PosixSignal.SIGHUP }.Select(signal => PosixSignalRegistration.Create(signal, context =>
        {
            context.Cancel = true;
            cancelled.Cancel();
        }))];
    }

    public void Dispose()
    {
        foreach (var registration in _registrations)
        {
            registration.Dispose();
        }
    }
}
