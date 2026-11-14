using System.Text.Json;
using System.Text.Json.Nodes;
using DriveLinux.Local;
using DriveLinux.Service;
using DriveLinux.Service.Control;
using DriveLinux.Service.Remote;
using DriveLinux.Service.Sessions;

switch (args)
{
    case ["self-check"]:
        return await SelfCheck.RunAsync(Console.Out).ConfigureAwait(false);

    case ["call", var socket, var operation, .. var rest]:
        return await CallAsync(socket, operation, rest).ConfigureAwait(false);

    case ["sign-in", "--state", var state, "--account", var account]:
        return await SignInAsync(state, account).ConfigureAwait(false);

    case ["session-check", "--state", var state, "--account", var account]:
        return await SessionCommandAsync(state, account, (secrets, redactor) =>
            SessionCheck.RunAsync(new ProtonAccountService(), new ConsoleTerminal(), secrets, redactor, CancellationToken.None)).ConfigureAwait(false);

    case ["serve", "--state", var state, "--account", var account]:
        return await SessionCommandAsync(state, account, (secrets, redactor) =>
            RemoteCommandAsync(state, secrets, redactor, (drive, terminal) =>
                Serve.RunAsync(drive, (IDriveNodes)drive, state, secrets, redactor, terminal, CancellationToken.None))).ConfigureAwait(false);

    default:
        await Console.Error.WriteLineAsync(
            "usage: DriveLinux.Service self-check | call <socket> <operation> [<arguments as a JSON object>] [--key <idempotency key>] [--caller <label>]"
            + " | sign-in --state <directory> --account <name> | session-check --state <directory> --account <name> | serve --state <directory> --account <name>").ConfigureAwait(false);
        return Protocol.UsageExitCode;
}

// Runs a command against the remote Drive over the stored session. Tokens the session refreshes on the way are written
// to the store before the command reports success, and a command that cannot store them reports failure.
static async Task<int> RemoteCommandAsync(string state, SessionSecrets secrets, Redactor redactor, Func<IRemoteDrive, ITerminal, Task<int>> command)
{
    var terminal = new ConsoleTerminal();
    if (!secrets.HasSession)
    {
        terminal.WriteLine("You're signed out. Sign in to continue.");
        return Protocol.ExitCode(ResultClass.Refused);
    }

    var session = new ProtonAccountService().ResumeApiSession(secrets.Content, secrets.AccountCache());
    var durability = SessionDurability.Durable;
    var ended = false;
    session.TokenCredential.TokensRefreshed += (access, refresh) => durability = secrets.Rotate(access, refresh);
    session.Ended += () => ended = true;
    try
    {
        var clientId = secrets.Content.ClientId ?? throw new InvalidOperationException("The saved sign-in details are missing the app's identifier");
        var (cache, setAside) = await DriveCacheFile.OpenAsync(Path.Combine(state, "drive-cache.sqlite"), secrets.DriveCache, CancellationToken.None).ConfigureAwait(false);
        if (setAside is not null)
        {
            terminal.WriteLine($"Couldn't read the saved Proton Drive cache. It was set aside at {setAside} and will be rebuilt from Proton Drive.");
        }

        await using var drive = new ProtonRemoteDrive(session, cache, clientId);
        var exit = await command(drive, terminal).ConfigureAwait(false);
        if (durability == SessionDurability.AtRisk)
        {
            terminal.WriteLine("Couldn't save the updated sign-in details. The sign-in may be lost if the service stops.");
            return Protocol.ExitCode(ResultClass.Failed);
        }

        return exit;
    }
    catch (Exception exception) when (exception is not OperationCanceledException && !Protocol.MeansStateUnusable(exception))
    {
        terminal.WriteLine(ended
            ? "Proton Drive rejected the saved sign-in. Sign in again."
            : $"Couldn't complete the Proton Drive command: {redactor.Redact(FailureText.Describe(exception))}");
        if (durability == SessionDurability.AtRisk)
        {
            terminal.WriteLine("The updated sign-in details couldn't be saved either. The sign-in may be lost if the service stops.");
        }

        return Protocol.ExitCode(ResultClass.Failed);
    }
}

// A sign-in ended by a signal stops as a cancelled one does, which ends any session the server has already issued.
static async Task<int> SignInAsync(string state, string account)
{
    using var ended = new CancellationTokenSource();
    using var signals = new TerminationSignals(ended);
    try
    {
        return await SessionCommandAsync(state, account, (secrets, redactor) =>
            SignInFlow.RunAsync(new ProtonAccountService(), new ConsoleTerminal(), secrets, redactor, ended.Token)).ConfigureAwait(false);
    }
    catch (OperationCanceledException) when (ended.IsCancellationRequested)
    {
        await Console.Error.WriteLineAsync("Sign-in cancelled. Nothing was saved.").ConfigureAwait(false);
        return Protocol.ExitCode(ResultClass.Failed);
    }
}

// Opens the account's session store in a state directory with the key systemd delivered, holding the directory's lock
// so no service or other command uses the store meanwhile, and runs a session command over it.
static async Task<int> SessionCommandAsync(string state, string account, Func<SessionSecrets, Redactor, Task<int>> command)
{
    // A session command loads Proton's cryptography, which moves the runtime's thread suspension signal onto each
    // thread's alternate stack; without the preloaded library that makes those stacks large enough, the process can die
    // mid-operation, so it does not start.
    if (!SignalStacks.CurrentThreadSufficient)
    {
        await Console.Error.WriteLineAsync($"This process has {SignalStacks.CurrentThread} bytes of signal-stack space and needs {SignalStacks.Required}. Start it through the installed service or launcher to load libdrivelinux_altstack.so.").ConfigureAwait(false);
        return Protocol.ExitCode(ResultClass.Refused);
    }

    StateDirectoryLock? held;
    try
    {
        held = StateDirectoryLock.TryAcquire(state);
    }
    catch (StateDirectoryRefusedException refusal)
    {
        // A state directory that cannot be used stays so until someone repairs it, so the exit status is one the unit
        // does not restart on, where any other failure is retried.
        await Console.Error.WriteLineAsync($"Can't use the app's saved-data folder: {refusal.Message}").ConfigureAwait(false);
        return Protocol.StateDirectoryUnusable;
    }
    catch (IOException exception)
    {
        // A full disk or the like passes by itself, so this is the ordinary failure the unit retries.
        await Console.Error.WriteLineAsync($"Couldn't open the app's saved-data folder: {exception.Message}").ConfigureAwait(false);
        return Protocol.ExitCode(ResultClass.Failed);
    }

    using var hold = held;
    if (held is null)
    {
        await Console.Error.WriteLineAsync("The app's saved-data folder is in use. Stop the other process before using its sign-in details.").ConfigureAwait(false);
        return Protocol.ExitCode(ResultClass.Refused);
    }

    StateDirectoryModes.Tighten(state);

    // Nothing the process holds can be dumped or read by another process of the user from here on, and every line the
    // command writes, to standard output or error, is redacted.
    ProcessProtection.Seal();
    var redactor = new Redactor();
    using var redacted = RedactedOutput.Install(redactor);
    try
    {
        var key = SessionStore.LoadKey(Environment.GetEnvironmentVariable("CREDENTIALS_DIRECTORY"));
        using var store = new SessionStore(Path.Combine(state, "session.store"), key, account, redactor);
        System.Security.Cryptography.CryptographicOperations.ZeroMemory(key);
        return await command(new SessionSecrets(store), redactor).ConfigureAwait(false);
    }
    catch (Exception exception) when (Protocol.MeansStateUnusable(exception))
    {
        await Console.Error.WriteLineAsync($"Can't use the app's saved data: {exception.Message}").ConfigureAwait(false);
        return Protocol.StateDirectoryUnusable;
    }
    catch (SessionStoreLockedException exception)
    {
        await Console.Error.WriteLineAsync($"Couldn't unlock the saved sign-in details: {exception.Message}").ConfigureAwait(false);
        return Protocol.ExitCode(ResultClass.Failed);
    }
}

static async Task<int> CallAsync(string socket, string operation, string[] rest)
{
    JsonObject? arguments = null;
    string? key = null;
    var caller = "command";
    for (var index = 0; index < rest.Length; index++)
    {
        switch (rest[index])
        {
            case "--key" when index + 1 < rest.Length:
                key = rest[++index];
                break;
            case "--caller" when index + 1 < rest.Length:
                caller = rest[++index];
                break;
            case var text when arguments is null && text.StartsWith('{'):
                try
                {
                    arguments = JsonNode.Parse(text) as JsonObject;
                }
                catch (JsonException exception)
                {
                    await Console.Error.WriteLineAsync($"Enter the arguments as a JSON object: {exception.Message}").ConfigureAwait(false);
                    return Protocol.UsageExitCode;
                }

                break;
            default:
                await Console.Error.WriteLineAsync($"Unrecognised argument: {rest[index]}").ConfigureAwait(false);
                return Protocol.UsageExitCode;
        }
    }

    var request = new ControlRequest(Protocol.Version, Guid.NewGuid().ToString("N"), operation, key, arguments, caller);
    var response = await CommandClient.SendAsync(socket, request, Protocol.AnswerWait(operation), CancellationToken.None).ConfigureAwait(false);
    await Console.Out.WriteLineAsync(JsonSerializer.Serialize(response, Protocol.Json)).ConfigureAwait(false);
    return Protocol.ExitCode(response.Class);
}
