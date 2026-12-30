using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DriveLinux.Local;
using DriveLinux.Service.Control;
using DriveLinux.Service.Sessions;
using DriveLinux.Sync;
using Xunit;

namespace DriveLinux.Service.Tests;

/// <summary>
/// The control socket and its protocol: who may connect, what a malformed or foreign request gets, what inspection
/// returns and leaves unchanged, how a caller tells an unreachable service from an unknown outcome, that one state
/// directory has one service, and that no secret leaves in a response.
/// </summary>
[Collection(nameof(ProcessWideCollections))]
public sealed class ControlTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task OwnerIsServedAndAnyOtherUserIsRefused()
    {
        using var place = new Place();
        await using (var served = Start(place.Socket("owner"), new EchoHandler(), Geteuid()))
        {
            var answer = await SendAsync(place.Socket("owner"), "version");
            Assert.Equal(ResultClass.Completed, answer.Class);
        }

        await using (var refusing = Start(place.Socket("other"), new EchoHandler(), Geteuid() + 1))
        {
            var answer = await SendAsync(place.Socket("other"), "version");
            Assert.Equal(ResultClass.Refused, answer.Class);
            Assert.Equal("peer_not_owner", answer.Error!.Code);
        }
    }

    /// <summary>
    /// A refusal the service writes before the request reaches it is reported as that refusal, never as an unknown
    /// outcome: the request here is larger than the socket buffers, so its write cannot finish before the refusing
    /// service closes the connection.
    /// </summary>
    [Fact]
    public async Task RefusalWrittenBeforeTheRequestIsDeliveredIsReported()
    {
        using var place = new Place();
        await using var refusing = Start(place.Socket("early"), new EchoHandler(), Geteuid() + 1);
        var request = Request("version") with { Arguments = new JsonObject { ["pad"] = new string('x', 8 << 20) } };

        var answer = await CommandClient.SendAsync(place.Socket("early"), request, TimeSpan.FromSeconds(10), Cancel);

        Assert.Equal(ResultClass.Refused, answer.Class);
        Assert.Equal("peer_not_owner", answer.Error!.Code);
    }

    [Fact]
    public async Task SocketAndItsDirectoryAreOwnerOnly()
    {
        using var place = new Place();
        await using var server = Start(place.Socket("modes"), new EchoHandler(), Geteuid());

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(Path.GetDirectoryName(place.Socket("modes"))!));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(place.Socket("modes")));
    }

    /// <summary>A protocol mismatch or a malformed line is refused with a typed error, and the connection stays usable.</summary>
    [Fact]
    public async Task MalformedLinesAndOtherVersionsAreRefusedAndTheConnectionStays()
    {
        using var place = new Place();
        await using var server = Start(place.Socket("lines"), new EchoHandler(), Geteuid());
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(place.Socket("lines")), Cancel);
        await using var stream = new NetworkStream(socket);
        using var reader = new StreamReader(stream);
        await using var writer = new StreamWriter(stream, new UTF8Encoding(false)) { NewLine = "\n", AutoFlush = true };

        await writer.WriteLineAsync("this is not json");
        Assert.Equal("malformed_request", Read(await reader.ReadLineAsync(Cancel)).Error!.Code);

        await writer.WriteLineAsync("""{"v":2,"id":"a","op":"version"}""");
        var other = Read(await reader.ReadLineAsync(Cancel));
        Assert.Equal((ResultClass.Refused, "unsupported_version", "a"), (other.Class, other.Error!.Code, other.RequestId));

        await writer.WriteLineAsync("""{"v":1,"id":"b","op":"version"}""");
        var answer = Read(await reader.ReadLineAsync(Cancel));
        Assert.Equal((ResultClass.Completed, "b"), (answer.Class, answer.RequestId));
    }

    /// <summary>An unreachable service is unavailable, and an answer lost after the request was sent is unknown.</summary>
    [Fact]
    public async Task UnreachableServiceIsUnavailableAndALostAnswerIsUnknown()
    {
        using var place = new Place();

        var unreachable = await SendAsync(place.Socket("nobody"), "version");
        Assert.Equal(ResultClass.Unavailable, unreachable.Class);
        Assert.Equal(50, Protocol.ExitCode(unreachable.Class));

        await using var server = Start(place.Socket("silent"), new SilentHandler(), Geteuid());
        var lost = await CommandClient.SendAsync(place.Socket("silent"), Request("status"), TimeSpan.FromSeconds(2), Cancel);
        Assert.Equal(ResultClass.Unknown, lost.Class);
        Assert.Equal(40, Protocol.ExitCode(lost.Class));
    }

    [Fact]
    public void EveryResultClassHasItsOwnExitCode()
    {
        var codes = Enum.GetValues<ResultClass>().Select(Protocol.ExitCode).ToArray();

        Assert.Equal(codes.Length, codes.Distinct().Count());
        Assert.DoesNotContain(Protocol.UsageExitCode, codes);
        Assert.DoesNotContain(Protocol.StateDirectoryUnusable, codes);
        Assert.NotEqual(Protocol.UsageExitCode, Protocol.StateDirectoryUnusable);
        Assert.Equal(0, Protocol.ExitCode(ResultClass.Completed));
    }

    /// <summary>A second service over the same state directory cannot start while the first runs.</summary>
    [Fact]
    public void OneStateDirectoryHasOneService()
    {
        using var place = new Place();
        using (var first = StateDirectoryLock.TryAcquire(place.State))
        {
            Assert.NotNull(first);
            Assert.Null(StateDirectoryLock.TryAcquire(place.State));
        }

        using var after = StateDirectoryLock.TryAcquire(place.State);
        Assert.NotNull(after);
    }

    /// <summary>
    /// A state directory reached through a link is refused: neither the service's lock nor a state file such as the
    /// session store is opened through it, so nothing meant for the client's own state lands in the directory it names.
    /// </summary>
    [Fact]
    public void AStateDirectoryReachedThroughALinkIsRefused()
    {
        using var place = new Place();
        var elsewhere = Path.Combine(place.Container, "elsewhere");
        Directory.CreateDirectory(elsewhere);
        var linked = Path.Combine(place.Container, "linked-state");
        Directory.CreateSymbolicLink(linked, elsewhere);

        Assert.Contains("is a symbolic link", Assert.Throws<StateDirectoryRefusedException>(() => StateDirectoryLock.TryAcquire(linked)).Message, StringComparison.Ordinal);
        Assert.ThrowsAny<Exception>(() => DurableFile.Replace(Path.Combine(linked, "session.store"), "sealed"u8, mode: 0x180));
        Assert.Empty(Directory.GetFileSystemEntries(elsewhere));
    }

    /// <summary>A state directory beneath a link is refused before anything is made through it, with the exit the unit does not restart on.</summary>
    [Fact]
    public void AStateDirectoryBeneathALinkIsRefusedAndMakesNothing()
    {
        using var place = new Place();
        var elsewhere = Path.Combine(place.Container, "elsewhere");
        Directory.CreateDirectory(elsewhere);
        var parent = Path.Combine(place.Container, "linked-parent");
        Directory.CreateSymbolicLink(parent, elsewhere);

        Assert.Throws<StateDirectoryRefusedException>(() => StateDirectoryLock.TryAcquire(Path.Combine(parent, "state")));

        Assert.Empty(Directory.GetFileSystemEntries(elsewhere));
    }

    /// <summary>A link where the lock file belongs is a refusal, not an unhandled failure the unit would restart into.</summary>
    [Fact]
    public void ALinkWhereTheLockFileBelongsIsRefused()
    {
        using var place = new Place();
        Directory.CreateDirectory(place.State);
        File.CreateSymbolicLink(Path.Combine(place.State, StateDirectoryLock.FileName), Path.Combine(place.Container, "elsewhere"));

        Assert.Throws<StateDirectoryRefusedException>(() => StateDirectoryLock.TryAcquire(place.State));
    }

    /// <summary>Damage stays until someone repairs it, so the unit must not restart into it; a store that could not be read may read next time.</summary>
    [Fact]
    public void OnlyDamageTheServiceCannotOutliveIsTheExitTheUnitDoesNotRestartOn()
    {
        Assert.True(Protocol.MeansStateUnusable(new StateDamagedException("journal", StoreCondition.Damaged)));
        Assert.True(Protocol.MeansStateUnusable(new StoreFromNewerBuildException("journal", 9, 1)));
        Assert.False(Protocol.MeansStateUnusable(new StateDamagedException("journal", StoreCondition.Unreadable)));
        Assert.False(Protocol.MeansStateUnusable(new InvalidOperationException()));
    }

    /// <summary>A damaged store is carried out to the exit its unit does not restart on, where any other failure of a command is retried every 30 seconds.</summary>
    [Theory]
    [InlineData("registry.sqlite")]
    [InlineData("journal.sqlite")]
    public async Task ADamagedStoreEndsTheServiceWithTheExitItsUnitDoesNotRestartOn(string store)
    {
        using var place = new Place();
        var credentials = Path.Combine(place.Container, "credentials");
        Directory.CreateDirectory(credentials);
        var key = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        File.WriteAllBytes(Path.Combine(credentials, SessionStore.CredentialName), key);
        Directory.CreateDirectory(place.State);
        new SessionStore(Path.Combine(place.State, "session.store"), key, "test", new Redactor()).Write(SessionContent.Fresh() with { AccessToken = "access", RefreshToken = "refresh", SessionId = "session", UserId = "user", Username = "me", ClientId = "client" });
        var sync = Path.Combine(place.State, "sync");
        Directory.CreateDirectory(sync);
        File.WriteAllText(Path.Combine(sync, store), "These bytes are no database, and no build could read them as one.");

        var (exit, error) = await ServeAsync(place.State, credentials);

        Assert.Contains("Can't use the app's saved data", error, StringComparison.Ordinal);
        Assert.Equal(Protocol.StateDirectoryUnusable, exit);
    }

    /// <summary>A directory where the lock file belongs stays so until someone repairs it, so it too is the exit the unit does not restart on.</summary>
    [Fact]
    public async Task ADirectoryWhereTheLockFileBelongsEndsTheServiceWithTheExitItsUnitDoesNotRestartOn()
    {
        using var place = new Place();
        Directory.CreateDirectory(Path.Combine(place.State, StateDirectoryLock.FileName));

        var (exit, error) = await ServeAsync(place.State, place.Container);

        Assert.Contains(StateDirectoryLock.FileName, error, StringComparison.Ordinal);
        Assert.Equal(Protocol.StateDirectoryUnusable, exit);
    }

    /// <summary>A full disk at start passes by itself, so the service ends with the ordinary failure its unit retries, neither aborting nor taking the exit the unit does not restart on.</summary>
    [Fact]
    public async Task AFullDiskAtStartEndsTheServiceWithAFailureItsUnitRetries()
    {
        using var place = new Place();
        var mount = Path.Combine(place.Container, "full");
        Directory.CreateDirectory(mount);
        DriveLinux.Testing.Os.MountTmpfs(mount, "nr_inodes=2");
        try
        {
            var state = Path.Combine(mount, "state");
            Directory.CreateDirectory(state);

            var (exit, error) = await ServeAsync(state, place.Container);

            Assert.Contains("Couldn't open the app's saved-data folder", error, StringComparison.Ordinal);
            Assert.Equal(Protocol.ExitCode(ResultClass.Failed), exit);
        }
        finally
        {
            DriveLinux.Testing.Os.Unmount(mount);
        }
    }

    private static async Task<(int Exit, string Error)> ServeAsync(string state, string credentials)
    {
        var runtime = Directory.CreateTempSubdirectory("pdl-run-");
        try
        {
            var start = new System.Diagnostics.ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "DriveLinux.Service"), ["serve", "--state", state, "--account", "test"])
            {
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                Environment = { ["CREDENTIALS_DIRECTORY"] = credentials, ["RUNTIME_DIRECTORY"] = runtime.FullName },
            };
            using var service = System.Diagnostics.Process.Start(start)!;
            var reading = service.StandardOutput.ReadToEndAsync(Cancel);
            var error = await service.StandardError.ReadToEndAsync(Cancel);
            var output = await reading;
            await service.WaitForExitAsync(Cancel);
            return (service.ExitCode, error + output);
        }
        finally
        {
            runtime.Delete(recursive: true);
        }
    }

    /// <summary>
    /// A file where the state directory belongs, or a link in its place, stops the service with a refusal naming the
    /// path and why, under the exit status its unit does not restart on, rather than an unhandled exception systemd
    /// restarts into the same failure; nothing is written where the link points.
    /// </summary>
    [Fact]
    public async Task AStateDirectoryThatCannotBeUsedStopsTheServiceWithItsReason()
    {
        using var place = new Place();
        var elsewhere = Path.Combine(place.Container, "elsewhere");
        Directory.CreateDirectory(elsewhere);
        var file = Path.Combine(place.Container, "state-file");
        File.WriteAllText(file, "not a directory");
        var link = Path.Combine(place.Container, "state-link");
        Directory.CreateSymbolicLink(link, elsewhere);

        foreach (var (state, reason) in new[] { (file, "isn't a folder"), (link, "is a symbolic link") })
        {
            var start = new System.Diagnostics.ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "DriveLinux.Service"), ["serve", "--state", state, "--account", "test"])
            {
                RedirectStandardError = true,
                RedirectStandardOutput = true,
            };
            using var service = System.Diagnostics.Process.Start(start)!;
            var error = await service.StandardError.ReadToEndAsync(Cancel);
            await service.WaitForExitAsync(Cancel);

            Assert.Contains($"Can't use the app's saved-data folder: {state} {reason}", error, StringComparison.Ordinal);
            Assert.Equal(Protocol.StateDirectoryUnusable, service.ExitCode);
        }

        Assert.Equal("not a directory", File.ReadAllText(file));
        Assert.Empty(Directory.GetFileSystemEntries(elsewhere));
    }

    /// <summary>
    /// Inspection reports the same state the driver holds and changes nothing in the journal or on the remote side.
    /// </summary>
    [Fact]
    public async Task InspectionReportsTheDriversStateAndChangesNothing()
    {
        using var place = new Place();
        await using var running = await RunningDriver.StartAsync(place);
        var effectsBefore = running.Remote.Effects.Count;
        var journalBefore = await File.ReadAllBytesAsync(Path.Combine(place.State, "journal.sqlite"), Cancel);
        await using var server = Start(place.Socket("driver"), new DriverControl(running.Driver), Geteuid());

        var roots = await SendAsync(place.Socket("driver"), "roots");
        var status = await SendAsync(place.Socket("driver"), "status");
        var conflicts = await SendAsync(place.Socket("driver"), "conflicts");
        var quarantines = await SendAsync(place.Socket("driver"), "quarantines");
        var unknown = await SendAsync(place.Socket("driver"), "make-coffee");

        var root = Assert.Single(roots.Result!.AsArray());
        Assert.Equal(running.Root.Epoch, root!["epoch"]!.GetValue<string>());
        var reported = Assert.Single(status.Result!.AsArray());
        var held = Assert.Single(running.Driver.LatestStatuses());
        Assert.Equal(JsonSerializer.SerializeToNode(held, Protocol.Json)!.ToJsonString(), reported!.ToJsonString());
        Assert.Equal("up_to_date", reported["state"]!.GetValue<string>());
        Assert.Empty(conflicts.Result!.AsArray());
        Assert.Empty(quarantines.Result!.AsArray());
        Assert.Equal((ResultClass.Refused, "unknown_operation"), (unknown.Class, unknown.Error!.Code));
        Assert.Equal(effectsBefore, running.Remote.Effects.Count);
        Assert.Equal(journalBefore, await File.ReadAllBytesAsync(Path.Combine(place.State, "journal.sqlite"), Cancel));
    }

    /// <summary>
    /// Status gives each running root's verifier under the names the off-site watchdog reads: once a walk has finished,
    /// when it began, when it finished and when a walk last finished, beside the folders and findings of the walk, and no
    /// problem, which is left out while there is none.
    /// </summary>
    [Fact]
    public async Task StatusGivesTheVerifierUnderTheNamesTheWatchdogReads()
    {
        using var place = new Place();
        await using var running = await RunningDriver.StartAsync(place);
        var control = new DriverControl(running.Driver);
        var pacer = new PressurePacer(new PressurePacerOptions(10, 10, 1, TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(20), Path.Combine(place.Container, "no-pressure")));

        JsonObject? verifier = null;
        using (var stop = new CancellationTokenSource())
        {
            var walks = running.Driver.RunWalksAsync(pacer, stop.Token);
            for (var look = 0; look < 300 && verifier?["finished_at"] is null; look++)
            {
                await Task.Delay(100, Cancel);
                var status = await control.HandleAsync(Request("status"), Cancel);
                verifier = Assert.Single(status.Result!.AsArray())!["verifier"]!.AsObject();
            }

            await stop.CancelAsync();
            await walks.WaitAsync(TimeSpan.FromSeconds(15), Cancel);
        }

        Assert.NotNull(verifier);
        Assert.All(
            ["began_at", "finished_at", "last_finished_at", "folders_listed", "folders_remaining", "reasons", "standing_gaps", "candidates", "handed_over"],
            name => Assert.True(verifier.ContainsKey(name), name));
        Assert.False(verifier.ContainsKey("problem"));
        Assert.Equal(verifier["finished_at"]!.GetValue<string>(), verifier["last_finished_at"]!.GetValue<string>());
        Assert.True(DateTimeOffset.TryParse(verifier["began_at"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture, out _));
        Assert.Equal((1L, 0L), (verifier["folders_listed"]!.GetValue<long>(), verifier["folders_remaining"]!.GetValue<long>()));
    }

    /// <summary>No registered secret, armoured key, bearer credential or secret-named value leaves in a response.</summary>
    [Fact]
    public async Task NoSecretLeavesInAResponse()
    {
        using var place = new Place();
        var redactor = new Redactor();
        const string Secret = "session-0f3c9a7e-very-secret";
        redactor.Register(Secret);
        await using var server = new ControlServer(place.Socket("leaky"), new LeakyHandler(Secret), redactor, Geteuid());
        server.Start();

        var completed = await SendAsync(place.Socket("leaky"), "leak");
        var failed = await SendAsync(place.Socket("leaky"), "fail");

        foreach (var text in new[] { JsonSerializer.Serialize(completed, Protocol.Json), JsonSerializer.Serialize(failed, Protocol.Json) })
        {
            Assert.DoesNotContain(Secret, text, StringComparison.Ordinal);
            Assert.DoesNotContain("BEGIN PGP PRIVATE KEY BLOCK", text, StringComparison.Ordinal);
            Assert.DoesNotContain("abc.def.ghi", text, StringComparison.Ordinal);
            Assert.DoesNotContain("plain-refresh-value", text, StringComparison.Ordinal);
            Assert.DoesNotContain("nested-password-value", text, StringComparison.Ordinal);
        }

        Assert.Equal(ResultClass.Completed, completed.Class);
        Assert.Equal(Redactor.Mask, completed.Result!["nested"]![0]!["password"]!.GetValue<string>());

        Assert.Equal("keep me", completed.Result!["note"]!.GetValue<string>());
        Assert.Equal(ResultClass.Failed, failed.Class);
    }

    /// <summary>
    /// A command waits up to ten minutes for a Trash listing, whose length is Proton's: a listing answered after 31 seconds,
    /// past the 30 every other operation is waited on, reaches the caller as completed rather than as an unknown outcome.
    /// </summary>
    [Fact]
    public async Task ACommandWaitsForATrashListingAsLongAsProtonTakes()
    {
        using var place = new Place();
        await using var server = Start(place.Socket("trash"), new SlowHandler(TimeSpan.FromSeconds(31)), Geteuid());

        var start = new System.Diagnostics.ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "DriveLinux.Service"), ["call", place.Socket("trash"), "trash", """{"root_id":8}"""])
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        using var command = System.Diagnostics.Process.Start(start)!;
        var output = await command.StandardOutput.ReadToEndAsync(Cancel);
        await command.WaitForExitAsync(Cancel);

        Assert.Contains("\"class\":\"completed\"", output, StringComparison.Ordinal);
        Assert.Equal(0, command.ExitCode);
    }

    private static ControlServer Start(string socket, IControlHandler handler, uint owner)
    {
        var server = new ControlServer(socket, handler, new Redactor(), owner);
        server.Start();
        return server;
    }

    private static ControlRequest Request(string operation) => new(Protocol.Version, Guid.NewGuid().ToString("N"), operation, Caller: "test");

    private static Task<ControlResponse> SendAsync(string socket, string operation) =>
        CommandClient.SendAsync(socket, Request(operation), TimeSpan.FromSeconds(10), Cancel);

    private static ControlResponse Read(string? line) => JsonSerializer.Deserialize<ControlResponse>(line!, Protocol.Json)!;

    /// <summary>The effective user, as the kernel reports it for this process.</summary>
    internal static uint Geteuid() =>
        uint.Parse(File.ReadLines("/proc/self/status").First(line => line.StartsWith("Uid:", StringComparison.Ordinal)).Split('\t', StringSplitOptions.RemoveEmptyEntries)[2], System.Globalization.CultureInfo.InvariantCulture);

    private sealed class EchoHandler : IControlHandler
    {
        public Task<ControlResponse> HandleAsync(ControlRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new ControlResponse(Protocol.Version, request.RequestId, ResultClass.Completed, new JsonObject { ["op"] = request.Operation }));
    }

    /// <summary>Answers after a delay, as a read of Proton that takes that long.</summary>
    private sealed class SlowHandler(TimeSpan delay) : IControlHandler
    {
        public async Task<ControlResponse> HandleAsync(ControlRequest request, CancellationToken cancellationToken)
        {
            await Task.Delay(delay, cancellationToken);
            return new ControlResponse(Protocol.Version, request.RequestId, ResultClass.Completed, new JsonArray());
        }
    }

    /// <summary>Never answers, as a service that stops between receiving a request and replying.</summary>
    private sealed class SilentHandler : IControlHandler
    {
        public async Task<ControlResponse> HandleAsync(ControlRequest request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("unreachable");
        }
    }

    private sealed class LeakyHandler(string secret) : IControlHandler
    {
        public Task<ControlResponse> HandleAsync(ControlRequest request, CancellationToken cancellationToken) =>
            request.Operation == "fail"
                ? throw new InvalidOperationException($"login failed for {secret} with Bearer abc.def.ghi")
                : Task.FromResult(new ControlResponse(Protocol.Version, request.RequestId, ResultClass.Completed, new JsonObject
                {
                    ["note"] = "keep me",
                    ["echo"] = $"session {secret} in text",
                    ["refresh_token"] = "plain-refresh-value",
                    ["key"] = "-----BEGIN PGP PRIVATE KEY BLOCK-----\nxyz\n-----END PGP PRIVATE KEY BLOCK-----",
                    ["header"] = "Authorization: Bearer abc.def.ghi",
                    ["nested"] = new JsonArray(new JsonObject { ["password"] = "nested-password-value", ["text"] = $"inside {secret}" }),
                }));
    }

}
