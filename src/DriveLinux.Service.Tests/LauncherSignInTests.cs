using System.Diagnostics;
using Xunit;

namespace DriveLinux.Service.Tests;

/// <summary>
/// The launcher's sign-in has the setup set the machine up first and stops at its refusal, then stops a running unit
/// before the command, runs it in the same transient unit as every other command, under the account, trees and hidden
/// keys the drop-in names, and starts the unit again on every exit through the restart trap, so a failed or interrupted
/// sign-in still leaves the installation running. A unit that was not running is left as it was found unless it is
/// enabled, in which case it is started whatever the sign-in's outcome. --hold keeps the terminal open until Enter is
/// pressed. The launcher runs here as a copy pointed at a temporary installation and drop-in, with stand-ins for sudo,
/// systemctl, systemd-run and the setup recording their arguments, so no root is needed and no real unit is touched.
/// </summary>
[Collection(nameof(ProcessWideCollections))]
public sealed class LauncherSignInTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("pdl-launcher-").FullName;
    private readonly string rendered;
    private readonly string log;
    private readonly string dropIn;
    private readonly string writable;

    public LauncherSignInTests()
    {
        var install = Path.Combine(directory, "install");
        writable = Path.Combine(directory, "writable");
        dropIn = Path.Combine(directory, "account.conf");
        rendered = Path.Combine(directory, "drive-linux");
        log = Path.Combine(directory, "log");
        var shipped = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Deploy", "drive-linux"));
        var text = shipped
            .Replace("install=/opt/drive-linux\n", $"install={install}\n")
            .Replace("account=/etc/systemd/system/drive-linux.service.d/account.conf\n", $"account={dropIn}\n");
        Assert.Equal(2, shipped.Split('\n').Zip(text.Split('\n')).Count(pair => pair.First != pair.Second));
        File.WriteAllText(rendered, text);
        WriteDropIn(writable);
        Directory.CreateDirectory(Path.Combine(directory, "bin"));
        StandIn("sudo", """
            exec "$@"
            """);
        var setup = Path.Combine(install, "service", "Deploy", "drive-linux-setup");
        Directory.CreateDirectory(Path.GetDirectoryName(setup)!);
        File.WriteAllText(setup, """
            #!/bin/sh
            echo drive-linux-setup >> "$STANDIN_LOG"
            for argument in "$@"; do echo "$argument" >> "$STANDIN_LOG"; done
            exit "${STANDIN_SETUP:-0}"
            """);
        File.SetUnixFileMode(setup, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        StandIn("systemctl", """
            echo systemctl >> "$STANDIN_LOG"
            for argument in "$@"; do echo "$argument" >> "$STANDIN_LOG"; done
            if [ "$1" = is-active ]; then
                [ "${STANDIN_ACTIVE:-0}" = 1 ]
            elif [ "$1" = is-enabled ]; then
                [ "${STANDIN_ENABLED:-0}" = 1 ]
            fi
            """);
        StandIn("systemd-run", """
            echo systemd-run >> "$STANDIN_LOG"
            for argument in "$@"; do echo "$argument" >> "$STANDIN_LOG"; done
            case "${STANDIN_OUTCOME:-ok}" in
                fail) exit 1 ;;
                interrupt) kill -INT "$PPID"; sleep 5; exit 130 ;;
                hangup) kill -HUP "$PPID"; sleep 5; exit 129 ;;
                *) exit 0 ;;
            esac
            """);
    }

    /// <summary>An active unit is stopped before the sign-in and started again after it, in that order.</summary>
    [Fact]
    public async Task ASignInStopsARunningUnitRunsAndStartsItAgainInThatOrder()
    {
        var run = await LaunchAsync("sign-in");

        Assert.Equal(0, run.Exit);
        string[] programs = ["drive-linux-setup", "systemctl", "systemctl", "systemd-run", "systemctl"];
        var calls = Calls();
        Assert.Equal(programs, calls.Select(call => call.Program));
        Assert.Equal(["is-active", "--quiet", "drive-linux.service"], calls[1].Arguments);
        Assert.Equal(["stop", "drive-linux.service"], calls[2].Arguments);
        Assert.Equal(["start", "drive-linux.service"], calls[4].Arguments);
    }

    /// <summary>The sign-in has the setup set the machine up first, for the calling account, with every folder given to it.</summary>
    [Fact]
    public async Task TheSignInHasTheSetupSetTheMachineUpForTheCallingAccountFirst()
    {
        var run = await LaunchAsync("sign-in --writable /data/one --hold --writable /data/two", input: "\n");

        Assert.Equal(0, run.Exit);
        var setup = Calls()[0];
        Assert.Equal("drive-linux-setup", setup.Program);
        Assert.Equal(["--account", Environment.UserName, "--writable", "/data/one", "--writable", "/data/two"], setup.Arguments);
    }

    /// <summary>A sign-in the setup refuses stops there: nothing is stopped, run or started, and the refusal's status is kept.</summary>
    [Fact]
    public async Task ASignInTheSetupRefusesStopsBeforeAnythingIsStopped()
    {
        var run = await LaunchAsync("sign-in", setup: "1");

        Assert.Equal(1, run.Exit);
        Assert.Equal(["drive-linux-setup"], Calls().Select(call => call.Program));
    }

    /// <summary>
    /// Every session command runs under the account, group, trees and hidden keys the drop-in names, each handed over as
    /// the setup wrote it, so a tree holding a space reaches systemd whole.
    /// </summary>
    [Fact]
    public async Task TheTransientUnitTakesItsAccountTreesAndHiddenKeysFromTheDropIn()
    {
        var spaced = Path.Combine(directory, "my folder");
        WriteDropIn($"\"{spaced}\" {writable}");

        await LaunchAsync("session-check");

        var unit = Calls().Single(call => call.Program == "systemd-run").Arguments;
        Assert.Contains("--uid=someone", unit);
        Assert.Contains("--gid=staff", unit);
        Assert.Contains($"BindPaths=\"{spaced}\" {writable}", unit);
        Assert.Contains($"InaccessiblePaths=-{directory}/.ssh -{directory}/.gnupg", unit);
    }

    /// <summary>A session command on a machine no sign-in has set up says to sign in first and starts nothing.</summary>
    [Fact]
    public async Task ASessionCommandBeforeAnySignInSaysToSignInFirst()
    {
        File.Delete(dropIn);

        var run = await LaunchAsync("session-check");

        Assert.Equal(2, run.Exit);
        Assert.Contains("Run drive-linux sign-in first", run.Error, StringComparison.Ordinal);
        Assert.Empty(Calls());
    }

    /// <summary>
    /// A launcher whose output is redirected hands the unit its own streams rather than a pseudo-terminal, so the unit sees
    /// the redirection and the sign-in address is never shown into it.
    /// </summary>
    [Fact]
    public async Task ARedirectedLauncherHandsTheUnitItsOwnStreams()
    {
        var run = await LaunchAsync("sign-in");

        Assert.Equal(0, run.Exit);
        var unit = Calls().Single(call => call.Program == "systemd-run");
        Assert.Contains("--pipe", unit.Arguments);
        Assert.DoesNotContain("--pty", unit.Arguments);
    }

    /// <summary>A launcher whose input and output are a terminal gives the unit a pseudo-terminal, as a person signing in needs.</summary>
    [Fact]
    public async Task ALauncherOnATerminalGivesTheUnitAPseudoTerminal()
    {
        var info = new ProcessStartInfo("/usr/bin/script")
        {
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
        };
        foreach (var argument in new[] { "--quiet", "--return", "--command", $"/bin/bash {rendered} sign-in", "/dev/null" })
        {
            info.ArgumentList.Add(argument);
        }

        info.Environment["PATH"] = Path.Combine(directory, "bin") + ":" + Environment.GetEnvironmentVariable("PATH");
        info.Environment["STANDIN_LOG"] = log;
        info.Environment["STANDIN_ACTIVE"] = "0";
        using var process = Process.Start(info) ?? throw new InvalidOperationException("script did not start");
        process.StandardInput.Close();
        var run = await FinishAsync(process);

        Assert.Equal(0, run.Exit);
        var unit = Calls().Single(call => call.Program == "systemd-run");
        Assert.Contains("--pty", unit.Arguments);
        Assert.DoesNotContain("--pipe", unit.Arguments);
    }

    /// <summary>A sign-in that fails still starts the unit again, and the failure's exit status is kept.</summary>
    [Fact]
    public async Task TheUnitIsStartedAgainAfterASignInThatFails()
    {
        var run = await LaunchAsync("sign-in", outcome: "fail");

        Assert.Equal(1, run.Exit);
        var calls = Calls();
        Assert.Equal("systemd-run", calls[3].Program);
        Assert.Equal(["start", "drive-linux.service"], calls[^1].Arguments);
    }

    /// <summary>A sign-in interrupted by the interrupt signal still starts the unit again.</summary>
    [Fact]
    public async Task TheUnitIsStartedAgainAfterASignInInterruptedByTheInterruptSignal()
    {
        var run = await LaunchAsync("sign-in", outcome: "interrupt");

        Assert.NotEqual(0, run.Exit);
        string[] programs = ["drive-linux-setup", "systemctl", "systemctl", "systemd-run", "systemctl"];
        Assert.Equal(programs, Calls().Select(call => call.Program));
    }

    /// <summary>
    /// A unit that was not running and is not enabled is neither stopped nor started; only the read-only checks are made.
    /// </summary>
    [Fact]
    public async Task AUnitThatWasNotRunningIsLeftAsItWasFound()
    {
        var run = await LaunchAsync("sign-in", active: "0");

        Assert.Equal(0, run.Exit);
        string[] programs = ["drive-linux-setup", "systemctl", "systemd-run", "systemctl"];
        var calls = Calls();
        Assert.Equal(programs, calls.Select(call => call.Program));
        Assert.Equal(["is-enabled", "--quiet", "drive-linux.service"], calls[3].Arguments);
    }

    /// <summary>
    /// A first sign-in on a machine whose unit is enabled, and so waiting for a stored session, starts the unit once the
    /// sign-in has succeeded.
    /// </summary>
    [Fact]
    public async Task ASuccessfulSignInStartsAnEnabledUnitThatWasNotRunning()
    {
        var run = await LaunchAsync("sign-in", active: "0", enabled: "1");

        Assert.Equal(0, run.Exit);
        string[] programs = ["drive-linux-setup", "systemctl", "systemd-run", "systemctl", "systemctl"];
        var calls = Calls();
        Assert.Equal(programs, calls.Select(call => call.Program));
        Assert.Equal(["start", "drive-linux.service"], calls[4].Arguments);
    }

    /// <summary>
    /// A sign-in refused because a session is stored already still starts an enabled unit that was not running, so
    /// signing in again brings up a service a closed window left stopped; with no session stored, the unit's own
    /// condition keeps it stopped.
    /// </summary>
    [Fact]
    public async Task ASignInRefusedOverAStoredSessionStillStartsTheEnabledUnit()
    {
        var run = await LaunchAsync("sign-in", active: "0", outcome: "fail", enabled: "1");

        Assert.Equal(1, run.Exit);
        string[] programs = ["drive-linux-setup", "systemctl", "systemd-run", "systemctl", "systemctl"];
        var calls = Calls();
        Assert.Equal(programs, calls.Select(call => call.Program));
        Assert.Equal(["start", "drive-linux.service"], calls[4].Arguments);
    }

    /// <summary>
    /// With --hold the sign-in starts the unit as soon as its command returns, then waits for a line on standard input
    /// before exiting, so the start never waits on the person.
    /// </summary>
    [Fact]
    public async Task HoldStartsTheUnitBeforeWaitingForALine()
    {
        using var process = Start("sign-in --hold");
        await HeldAsync();

        Assert.False(process.HasExited);
        Assert.Equal(["start", "drive-linux.service"], Calls()[^1].Arguments);
        await process.StandardInput.WriteLineAsync();
        await process.StandardInput.FlushAsync(TestContext.Current.CancellationToken);
        var run = await FinishAsync(process);

        Assert.Equal(0, run.Exit);
        Assert.Single(Calls(), call => call.Arguments.SequenceEqual(["start", "drive-linux.service"]));
    }

    /// <summary>
    /// A terminal closed while the sign-in holds for Enter hangs the launcher up, and the enabled unit a first sign-in
    /// started stays started, once.
    /// </summary>
    [Fact]
    public async Task AWindowClosedDuringTheHoldLeavesTheServiceStarted()
    {
        using var process = Start("sign-in --hold", active: "0", enabled: "1");
        await HeldAsync();
        using (var hangup = Process.Start("kill", ["-HUP", process.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)]))
        {
            await hangup.WaitForExitAsync(TestContext.Current.CancellationToken);
        }

        var run = await FinishAsync(process);

        Assert.Equal(129, run.Exit);
        string[] programs = ["drive-linux-setup", "systemctl", "systemd-run", "systemctl", "systemctl"];
        var calls = Calls();
        Assert.Equal(programs, calls.Select(call => call.Program));
        Assert.Equal(["start", "drive-linux.service"], calls[4].Arguments);
    }

    /// <summary>A terminal closed during the sign-in itself still starts the unit the launcher stopped, through the exit trap.</summary>
    [Fact]
    public async Task TheUnitIsStartedAgainWhenTheTerminalClosesDuringTheSignIn()
    {
        var run = await LaunchAsync("sign-in", outcome: "hangup");

        Assert.NotEqual(0, run.Exit);
        string[] programs = ["drive-linux-setup", "systemctl", "systemctl", "systemd-run", "systemctl"];
        var calls = Calls();
        Assert.Equal(programs, calls.Select(call => call.Program));
        Assert.Equal(["start", "drive-linux.service"], calls[4].Arguments);
    }

    /// <summary>
    /// Without --hold the sign-in exits with standard input an open pipe nothing is written to, so it never waits.
    /// </summary>
    [Fact]
    public async Task ASignInWithoutHoldDoesNotWaitForStandardInput()
    {
        var run = await LaunchAsync("sign-in");

        Assert.Equal(0, run.Exit);
        Assert.Equal(["start", "drive-linux.service"], Calls()[^1].Arguments);
    }

    /// <summary>
    /// The sign-in runs in the same transient unit as every other command: apart from the unit's name and the command
    /// itself, the arguments, confinement, credential and environment it passes are those of the exec path.
    /// </summary>
    [Fact]
    public async Task TheSignInRunsInTheSameTransientUnitAsEveryOtherCommand()
    {
        await LaunchAsync("sign-in");
        var signIn = Calls().Single(call => call.Program == "systemd-run").Arguments;
        File.Delete(log);
        await LaunchAsync("session-check");
        var check = Calls().Single(call => call.Program == "systemd-run").Arguments;

        Assert.Equal("--unit=drive-linux-sign-in", signIn.Single(argument => argument.StartsWith("--unit=", StringComparison.Ordinal)));
        Assert.Equal("--unit=drive-linux-session-check", check.Single(argument => argument.StartsWith("--unit=", StringComparison.Ordinal)));
        Assert.Equal(WithoutTheCommand(signIn, "sign-in"), WithoutTheCommand(check, "session-check"));
        Assert.Contains("LoadCredentialEncrypted=drive-linux-store-key:/etc/credstore.encrypted/drive-linux.cred", signIn);
        Assert.Contains(signIn, argument => argument.StartsWith("LD_PRELOAD=", StringComparison.Ordinal));
        Assert.Equal(["--state", "/var/lib/drive-linux", "--account", "proton"], signIn.TakeLast(4));
    }

    /// <summary>
    /// Commands other than sign-in reach the unit program with their own arguments and touch neither the setup nor any
    /// unit state, an unknown command or argument draws the usage line and runs nothing, and the direct call bypasses the
    /// unit programs entirely.
    /// </summary>
    [Fact]
    public async Task EveryOtherCommandRunsAsItAlwaysHas()
    {
        var check = await LaunchAsync("session-check");

        Assert.Equal(0, check.Exit);
        var calls = Calls();
        Assert.DoesNotContain(calls, call => call.Program is "systemctl" or "drive-linux-setup");
        var run = calls.Single(call => call.Program == "systemd-run");
        Assert.Equal("--unit=drive-linux-session-check", run.Arguments.Single(argument => argument.StartsWith("--unit=", StringComparison.Ordinal)));
        Assert.Equal(["session-check", "--state", "/var/lib/drive-linux", "--account", "proton"], run.Arguments.TakeLast(5));

        foreach (var arguments in new[] { "", "sign-in --other", "sign-in --writable", "session-check --hold" })
        {
            File.Delete(log);
            var usage = await LaunchAsync(arguments);
            Assert.Equal(2, usage.Exit);
            Assert.Contains("usage: drive-linux app | sign-in [--hold] [--writable <folder>]...", usage.Error, StringComparison.Ordinal);
            Assert.Empty(Calls());
        }

        File.Delete(log);
        var call = await LaunchAsync("call");
        Assert.Equal(127, call.Exit);
        Assert.Empty(Calls());
    }

    /// <summary>
    /// The launcher's app command opens the desktop app on the installation's own runtime, from the installation's
    /// desktop directory, as the calling user: no unit is started or touched, and nothing of the service is preloaded.
    /// </summary>
    [Fact]
    public async Task TheAppCommandRunsTheInstalledDesktopAppOnTheInstalledRuntime()
    {
        var runtime = Path.Combine(directory, "install", "runtime");
        Directory.CreateDirectory(runtime);
        var dotnet = Path.Combine(runtime, "dotnet");
        File.WriteAllText(dotnet, """
            #!/bin/sh
            echo "runtime=$DOTNET_ROOT preload=${LD_PRELOAD:-none}" >> "$STANDIN_LOG.app"
            for argument in "$@"; do echo "$argument" >> "$STANDIN_LOG.app"; done
            """);
        File.SetUnixFileMode(dotnet, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var run = await LaunchAsync("app");

        Assert.Equal(0, run.Exit);
        Assert.Empty(Calls());
        Assert.Equal([$"runtime={runtime} preload=none", Path.Combine(directory, "install", "desktop", "DriveLinux.App.dll")], File.ReadAllLines(log + ".app"));
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Writes a stand-in program into the directory placed first on the rendered launcher's PATH.</summary>
    private void StandIn(string name, string body)
    {
        var path = Path.Combine(directory, "bin", name);
        File.WriteAllText(path, "#!/bin/sh\n" + body + "\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    /// <summary>
    /// Starts the rendered launcher as a terminal starts it. A shell cannot trap a signal it inherits as ignored, and a
    /// run started in the background, or under nohup, ignores the interrupt or the hang-up, so both are reset to their
    /// defaults first; the launcher then exits on them as it does when a window is closed.
    /// </summary>
    private Process Start(string arguments, string active = "1", string outcome = "ok", string enabled = "0", string setup = "0")
    {
        var info = new ProcessStartInfo("/usr/bin/env")
        {
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
        };
        info.ArgumentList.Add("--default-signal=HUP,INT");
        info.ArgumentList.Add("/bin/bash");
        info.ArgumentList.Add(rendered);
        foreach (var argument in arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            info.ArgumentList.Add(argument);
        }
        info.Environment["PATH"] = Path.Combine(directory, "bin") + ":" + Environment.GetEnvironmentVariable("PATH");
        info.Environment["STANDIN_LOG"] = log;
        info.Environment["STANDIN_ACTIVE"] = active;
        info.Environment["STANDIN_OUTCOME"] = outcome;
        info.Environment["STANDIN_ENABLED"] = enabled;
        info.Environment["STANDIN_SETUP"] = setup;
        return Process.Start(info) ?? throw new InvalidOperationException("bash did not start");
    }

    private static async Task<(int Exit, string Error)> FinishAsync(Process process)
    {
        _ = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var error = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TimeSpan.FromSeconds(30));
        await process.WaitForExitAsync(cancellation.Token);
        return (process.ExitCode, await error);
    }

    private async Task<(int Exit, string Error)> LaunchAsync(string arguments, string active = "1", string outcome = "ok", string enabled = "0", string setup = "0", string input = "")
    {
        using var process = Start(arguments, active, outcome, enabled, setup);
        if (input.Length > 0)
        {
            await process.StandardInput.WriteAsync(input);
            await process.StandardInput.FlushAsync(TestContext.Current.CancellationToken);
        }

        return await FinishAsync(process);
    }

    /// <summary>Writes the drop-in the setup would write, for the account someone in the group staff with these trees.</summary>
    private void WriteDropIn(string trees) =>
        File.WriteAllText(dropIn, $"[Service]\nUser=someone\nGroup=staff\nBindPaths={trees}\nInaccessiblePaths=-{directory}/.ssh -{directory}/.gnupg\n");

    private static List<Call> Calls(string path)
    {
        var calls = new List<Call>();
        if (!File.Exists(path))
        {
            return calls;
        }
        foreach (var line in File.ReadAllLines(path))
        {
            if (line is "systemctl" or "systemd-run" or "drive-linux-setup")
            {
                calls.Add(new Call(line, []));
            }
            else
            {
                calls[^1].Arguments.Add(line);
            }
        }
        return calls;
    }

    private List<Call> Calls() => Calls(log);

    /// <summary>
    /// Waits until the launcher has started the unit, its last step before it holds for Enter, and a moment more for it
    /// to reach the hold. A fixed wait instead lets a slow machine deliver the test's signal before the hold it tests.
    /// </summary>
    private async Task HeldAsync()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TimeSpan.FromSeconds(30));
        while (!File.Exists(log) || !Calls().Any(call => call.Arguments.SequenceEqual(["start", "drive-linux.service"])))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(50), cancellation.Token);
        }

        await Task.Delay(TimeSpan.FromMilliseconds(250), cancellation.Token);
    }

    /// <summary>Drops the unit's name and the command token, leaving the transient unit's own definition.</summary>
    private static List<string> WithoutTheCommand(List<string> arguments, string command)
    {
        var withoutUnit = arguments.Where(argument => !argument.StartsWith("--unit=", StringComparison.Ordinal)).ToList();
        withoutUnit.RemoveAt(withoutUnit.IndexOf(command));
        return withoutUnit;
    }

    private sealed record Call(string Program, List<string> Arguments);
}
