using System.Globalization;
using System.Runtime.InteropServices;
using DriveLinux.Service.Control;
using DriveLinux.Service.Sessions;
using DriveLinux.Sync;

namespace DriveLinux.Service.Remote;

/// <summary>
/// The service: one process for one account, holding its state directory's lock and its stored session, synchronising
/// every registered root and answering the control socket until it is stopped. Roots are added and removed only through
/// the socket's planned operations. It tells systemd it is ready once the socket listens and before its roots start, and
/// that it is stopping when SIGTERM or SIGINT arrives.
/// </summary>
/// <remarks>
/// <para>
/// Starting a root settles what a stop left behind, and after a stop in the middle of heavy work that can mean many reads
/// of the remote; done before the ready signal, it could outlast systemd's start timeout, so the service would be killed
/// and started again into the same work without end. Signalled first, a slow start only delays the roots, a request that
/// needs them waits for them, and status reports none until each has passed.
/// </para>
/// <para>
/// The socket is control.sock in the runtime directory systemd gives the unit, or in drive-linux under the user's
/// runtime directory when it runs outside a unit, because a socket path may hold at most 108 bytes. Refreshed tokens the
/// store could not take are offered to it again at every look for work, until it takes them.
/// </para>
/// <para>
/// A session Proton ended by refusing its refresh is followed by a proof of the stored session, and a stored session
/// proved alive stops the service with a failing exit, so systemd starts it again onto the stored tokens.
/// </para>
/// </remarks>
internal static class Serve
{
    public const string SocketName = "control.sock";

    /// <summary>
    /// The remote folder a root to add names, for a request the control layer has already checked names exactly one: My
    /// files itself, by its identity; a path from My files, whose missing folders the commit creates; or a share, which
    /// is never created, and whose lookup reports what it refuses to the journal.
    /// </summary>
    internal static async Task<RemoteFolderTarget> ResolveAsync(IRemoteDrive folders, System.Text.Json.Nodes.JsonObject arguments, ITerminal terminal, CancellationToken cancellationToken)
    {
        if (arguments["my_files"] is not null)
        {
            var myFiles = await folders.MyFilesAsync(cancellationToken).ConfigureAwait(false);
            return new RemoteFolderTarget(myFiles.Uid, null, [], null);
        }

        if (arguments["remote_path"]?.GetValue<string>() is { } remotePath)
        {
            var found = await RemoteFolder.LookUpAsync(folders, remotePath, cancellationToken).ConfigureAwait(false);
            return new RemoteFolderTarget(found.Folder?.Uid, found.Under, found.Missing, found.Refusal);
        }

        var shared = await RemoteFolder.FindSharedAsync(folders, arguments["shared_name"]!.GetValue<string>(), terminal, cancellationToken).ConfigureAwait(false);
        return new RemoteFolderTarget(shared.Exit is null ? shared.Folder?.Uid : null, null, [], null);
    }

    public static async Task<int> RunAsync(IRemoteDrive folders, IDriveNodes drive, string stateDirectory, SessionSecrets secrets, Redactor redactor, ITerminal terminal, CancellationToken cancellationToken)
    {
        if (SocketPath() is not { } socket)
        {
            terminal.WriteLine("Neither RUNTIME_DIRECTORY nor XDG_RUNTIME_DIR is set, so there is no place for the control socket; nothing is started.");
            return Protocol.ExitCode(ResultClass.Refused);
        }

        var syncState = Path.Combine(stateDirectory, "sync");
        Directory.CreateDirectory(syncState);
        using var registry = new RootRegistry(Path.Combine(syncState, "registry.sqlite"));
        await using var driver = ServiceDriver.Create(syncState, registry, drive);

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        void OnSignal(PosixSignalContext context)
        {
            context.Cancel = true;
            SystemdNotify.Send("STOPPING=1");
            stop.Cancel();
        }

        using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, OnSignal);
        using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, OnSignal);

        Task<RemoteFolderTarget> Resolve(System.Text.Json.Nodes.JsonObject arguments, CancellationToken token) => ResolveAsync(folders, arguments, terminal, token);

        Task<string> Create(string under, IReadOnlyList<string> names, CancellationToken token) => RemoteFolder.CreatePathAsync(folders, under, names, token);

        var diagnostics = new DiagnosticsExport(redactor, Path.Combine(stateDirectory, "diagnostics"), TimeProvider.System);
        await using var server = new ControlServer(socket, new DriverControl(driver, Resolve, diagnostics, folders as IAccountReader, folders, folders as ISessionEnder, folders as ISessionState, Create), redactor, EffectiveUser());
        server.AcceptFailed += failure => terminal.WriteLine($"control socket could not accept a connection ({failure.Message}); accepting again");
        server.Start();
        SystemdNotify.Send("READY=1");
        driver.LifecycleLog = terminal.WriteLine;
        terminal.WriteLine($"control socket {socket}; starting {registry.Roots().Count} roots");
        try
        {
            await driver.StartAsync(stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            terminal.WriteLine("stopped");
            return Protocol.ExitCode(ResultClass.Completed);
        }

        terminal.WriteLine($"serving {registry.Roots().Count} roots");

        var recovery = new RefusedSessionRecovery(
            (token, answer) => StoredSessionCheck.RunAsync(new ProtonAccountService(), secrets, token, answer),
            folders as ISessionState,
            terminal.WriteLine,
            TimeProvider.System);
        var atRiskReported = false;
        void EveryTick()
        {
            recovery.Tick(stop.Token);
            if (recovery.RestartRequested && !stop.IsCancellationRequested)
            {
                stop.Cancel();
            }

            if (secrets.Durability != SessionDurability.AtRisk)
            {
                atRiskReported = false;
                return;
            }

            if (secrets.Retry() == SessionDurability.AtRisk && !atRiskReported)
            {
                atRiskReported = true;
                terminal.WriteLine("Refreshed tokens could not be stored; they are offered to the store again until it takes them.");
            }
        }

        var log = new TerminalWriter(terminal);
        await new ServiceHost(driver, ServiceTiming.Default, log, TimeProvider.System, EveryTick, new DriveLinux.Local.PressurePacer(ServiceDriver.WalkPacing)).RunAsync(stop.Token).ConfigureAwait(false);
        terminal.WriteLine("stopped");

        // An exit that reports failure is what makes systemd start the unit again, here onto the stored session proved alive.
        return Protocol.ExitCode(recovery.RestartRequested ? ResultClass.Failed : ResultClass.Completed);
    }

    /// <summary>The control socket's path: in the unit's runtime directory, else in the user's, else none.</summary>
    internal static string? SocketPath()
    {
        // systemd separates several runtime directories with colons; the first is the unit's own.
        if (Environment.GetEnvironmentVariable("RUNTIME_DIRECTORY") is { Length: > 0 } unit)
        {
            return Path.Combine(unit.Split(':')[0], SocketName);
        }

        return Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") is { Length: > 0 } user
            ? Path.Combine(user, "drive-linux", SocketName)
            : null;
    }

    /// <summary>The user this process runs as, the only one whose connections the socket serves.</summary>
    private static uint EffectiveUser() =>
        uint.Parse(
            File.ReadLines("/proc/self/status").First(line => line.StartsWith("Uid:", StringComparison.Ordinal)).Split('\t', StringSplitOptions.RemoveEmptyEntries)[2],
            CultureInfo.InvariantCulture);

    /// <summary>Lines written to the log reach the service's terminal, which systemd records in the journal.</summary>
    private sealed class TerminalWriter(ITerminal terminal) : TextWriter
    {
        public override System.Text.Encoding Encoding => System.Text.Encoding.UTF8;

        public override void WriteLine(string? value) => terminal.WriteLine(value ?? string.Empty);

        public override Task WriteLineAsync(string? value)
        {
            terminal.WriteLine(value ?? string.Empty);
            return Task.CompletedTask;
        }
    }
}
