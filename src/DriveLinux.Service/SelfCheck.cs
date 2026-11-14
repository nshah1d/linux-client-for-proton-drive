using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using DriveLinux.Local;
using DriveLinux.Service.Sessions;
using DriveLinux.Sync;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Proton.Cryptography.Pgp;
using Proton.Drive.Sdk.Account;
using Proton.Drive.Sdk.Account.Authentication;
using Proton.Drive.Sdk.Account.Users;
using Proton.Drive.Sdk.Sync.DataAccess;
using Proton.Drive.Sdk.Sync.DataAccess.Databases;
using Proton.Sdk.Telemetry;

namespace DriveLinux.Service;

/// <summary>
/// Proves that the engine's and the SDK's managed and native dependencies resolve together on this machine, that every
/// reused assembly is a Release build, that every thread's alternate signal stack is large enough once Proton's
/// cryptography has loaded, and that the production HTTP path keeps response bodies out of the logs.
/// </summary>
/// <remarks>
/// The engine and the SDK each bring their own SQLite provider package line, so a single process can end up with
/// either one native SQLite library serving both or two libraries loaded side by side. Every SQLite and Proton
/// native library the process maps is reported, so that difference is visible rather than inferred.
/// </remarks>
internal static class SelfCheck
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    /// <summary>Runs every check, writes a JSON report to <paramref name="output"/> and returns 0 only if all pass.</summary>
    public static async Task<int> RunAsync(TextWriter output)
    {
        var workDirectory = Directory.CreateTempSubdirectory("drive-linux-self-check-");
        var checks = new JsonObject();

        try
        {
            checks["engine_database"] = Check(() => EngineDatabase(workDirectory.FullName));
            checks["sdk_cache"] = Check(() => SdkCache(workDirectory.FullName));
            checks["openpgp_round_trip"] = Check(OpenPgpRoundTrip);
            checks["signal_stacks"] = await CheckAsync(SignalStacksAsync).ConfigureAwait(false);
            checks["release_configuration"] = Check(ReleaseConfiguration);
            checks["http_body_logging_absent"] = await CheckAsync(HttpBodyLoggingAbsentAsync).ConfigureAwait(false);
        }
        finally
        {
            workDirectory.Delete(recursive: true);
        }

        var passed = checks.All(check => check.Value!["passed"]!.GetValue<bool>());
        var report = new JsonObject
        {
            ["passed"] = passed,
            ["runtime"] = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
            ["rid"] = System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier,
            ["checks"] = checks,
            ["native_libraries"] = new JsonArray(MappedNativeLibraries().Select(path => (JsonNode)path).ToArray()),
        };

        await output.WriteLineAsync(report.ToJsonString(Indented)).ConfigureAwait(false);
        return passed ? 0 : 1;
    }

    private static JsonObject Check(Func<JsonObject> check)
    {
        try
        {
            var observed = check();
            observed["passed"] = true;
            return observed;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return new JsonObject { ["passed"] = false, ["error"] = $"{exception.GetType().FullName}: {exception.Message}" };
        }
    }

    private static async Task<JsonObject> CheckAsync(Func<Task<JsonObject>> check)
    {
        try
        {
            var observed = await check().ConfigureAwait(false);
            observed["passed"] = true;
            return observed;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return new JsonObject { ["passed"] = false, ["error"] = $"{exception.GetType().FullName}: {exception.Message}" };
        }
    }

    /// <summary>Loads the service and every Proton assembly it ships, and fails unless each was compiled in Release.</summary>
    private static JsonObject ReleaseConfiguration()
    {
        string[] required =
        [
            "DriveLinux.Service", "Proton.Drive.Shared", "Proton.Drive.Sdk.Sync.Shared", "Proton.Drive.Sdk.Sync.Engine",
            "Proton.Drive.Sdk.Sync.Adapter", "Proton.Drive.Sdk.Sync.DataAccess", "Proton.Sdk", "Proton.Drive.Sdk",
            "Proton.Drive.Sdk.Account", "Proton.Cryptography",
        ];

        var configurations = new JsonObject();
        foreach (var name in required)
        {
            var assembly = Assembly.Load(name);
            configurations[name] = assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()?.Configuration ?? "unknown";
        }

        var notRelease = configurations.Where(pair => pair.Value!.GetValue<string>() != "Release").Select(pair => pair.Key).ToArray();
        if (notRelease.Length > 0)
        {
            throw new InvalidOperationException($"Assemblies not built in Release: {string.Join(", ", notRelease)}");
        }

        return new JsonObject { ["assemblies"] = configurations };
    }

    /// <summary>
    /// Sends one authenticated request through the account module's production HTTP pipeline to a loopback endpoint
    /// with trace logging enabled, and fails if the response body reaches any log entry or the body-logging handler
    /// logs at all.
    /// </summary>
    /// <remarks>
    /// The account module adds a body-logging handler only in its Debug configuration. The captured log must still
    /// contain the session's own entries, which proves the capture is wired rather than silently empty.
    /// </remarks>
    private static async Task<JsonObject> HttpBodyLoggingAbsentAsync()
    {
        var marker = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        using var listener = new HttpListener();
        var port = FreeLoopbackPort();
        var baseAddress = new Uri($"http://127.0.0.1:{port}/");
        listener.Prefixes.Add(baseAddress.ToString());
        listener.Start();
        var serve = Task.Run(async () =>
        {
            var context = await listener.GetContextAsync().ConfigureAwait(false);
            var body = System.Text.Encoding.UTF8.GetBytes($$"""{"Code":1000,"Scopes":["full"],"Marker":"{{marker}}"}""");
            context.Response.ContentType = "application/json";
            context.Response.ContentLength64 = body.Length;
            await context.Response.OutputStream.WriteAsync(body).ConfigureAwait(false);
            context.Response.Close();
        });

        var telemetry = new CapturingTelemetry();
        var session = ProtonApiSession.Resume(
            (SessionId)"self-check-session",
            "self-check",
            (UserId)"self-check-user",
            "self-check-access",
            "self-check-refresh",
            ["full"],
            isWaitingForSecondFactorCode: false,
            PasswordMode.Single,
            baseAddress,
            "drive-linux-self-check@0.0.0",
            new ProtonClientOptions { Telemetry = telemetry });

        await session.RefreshScopesAsync(CancellationToken.None).ConfigureAwait(false);
        await serve.ConfigureAwait(false);
        listener.Stop();

        var entries = telemetry.Entries.ToArray();
        var leaked = entries.Where(entry => entry.Contains(marker, StringComparison.Ordinal) || entry.Contains("HttpBodyLoggingHandler", StringComparison.Ordinal)).ToArray();
        if (entries.Length == 0)
        {
            throw new InvalidOperationException("The capturing logger received no entries, so the check cannot see the pipeline.");
        }

        if (leaked.Length > 0)
        {
            throw new InvalidOperationException($"{leaked.Length} log entries contain the response body or come from the body-logging handler.");
        }

        return new JsonObject { ["captured_entries"] = entries.Length, ["entries_with_body"] = 0 };
    }

    private static int FreeLoopbackPort()
    {
        var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    /// <summary>Creates, migrates and closes the engine's own database through its data-access layer.</summary>
    private static JsonObject EngineDatabase(string directory)
    {
        var path = Path.Combine(directory, "SyncEngine.sqlite");
        var database = new SyncEngineDatabase(new DatabaseConfig(path));
        database.Open();
        database.Close();

        using var connection = new SqliteConnection(SqliteConnections.For(path, SqliteOpenMode.ReadOnly));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT sqlite_version(), (SELECT COUNT(*) FROM sqlite_master WHERE type = 'table')";
        using var reader = command.ExecuteReader();
        reader.Read();
        return new JsonObject { ["sqlite_version"] = reader.GetString(0), ["tables"] = reader.GetInt64(1) };
    }

    /// <summary>Writes and reads an entry through the Drive cache's SQLite file across a close and reopen.</summary>
    private static JsonObject SdkCache(string directory)
    {
        var path = Path.Combine(directory, "cache.sqlite");
        var value = RandomNumberGenerator.GetBytes(1024);

        using (var cache = DriveCacheStore.OpenFile(path))
        {
            cache.Set("self-check", value);
        }

        using (var cache = DriveCacheStore.OpenFile(path))
        {
            var read = cache.TryGet("self-check") ?? throw new InvalidOperationException("The cached entry was not persisted.");
            if (!read.AsSpan().SequenceEqual(value))
            {
                throw new InvalidOperationException("The cached entry changed across reopen.");
            }
        }

        return new JsonObject { ["bytes"] = value.Length };
    }

    /// <summary>Generates a key and round-trips 64 KiB through the Go cryptography library.</summary>
    private static JsonObject OpenPgpRoundTrip()
    {
        var plaintext = RandomNumberGenerator.GetBytes(64 * 1024);
        using var key = PgpPrivateKey.Generate("Self check", "self-check@example.invalid", KeyGenerationAlgorithm.Default);
        var ciphertext = PgpEncrypter.Encrypt(plaintext, key.ToPublic());
        var decrypted = PgpDecrypter.Decrypt(ciphertext, key);
        if (!decrypted.AsSpan().SequenceEqual(plaintext))
        {
            throw new InvalidOperationException("Decrypted bytes differ from the plaintext.");
        }

        return new JsonObject { ["plaintext_bytes"] = plaintext.Length, ["ciphertext_bytes"] = ciphertext.Count };
    }

    /// <summary>
    /// Reads the alternate signal stack of this thread and of eight threads the runtime creates for it, after Proton's
    /// cryptography has loaded, and fails unless each reaches <see cref="SignalStacks.Required"/>; also reports whether
    /// the library moved the runtime's suspension signal onto those stacks.
    /// </summary>
    private static async Task<JsonObject> SignalStacksAsync()
    {
        var sizes = new System.Collections.Concurrent.ConcurrentDictionary<int, long>();
        sizes[Environment.CurrentManagedThreadId] = SignalStacks.CurrentThread;
        using var together = new Barrier(8);
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Factory.StartNew(
            () =>
            {
                together.SignalAndWait(TimeSpan.FromSeconds(10));
                sizes[Environment.CurrentManagedThreadId] = SignalStacks.CurrentThread;
            },
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default))).ConfigureAwait(false);
        var smallest = sizes.Values.Min();
        if (smallest < SignalStacks.Required)
        {
            throw new InvalidOperationException($"A thread has a {smallest}-byte alternate signal stack, below the {SignalStacks.Required} bytes libdrivelinux_altstack.so installs; it is not preloaded.");
        }

        return new JsonObject
        {
            ["threads"] = sizes.Count,
            ["smallest_bytes"] = smallest,
            ["suspension_signal_on_alternate_stack"] = SignalStacks.SuspensionSignalOnAlternateStack,
        };
    }

    private static IEnumerable<string> MappedNativeLibraries() =>
        File.ReadLines("/proc/self/maps")
            .Select(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? string.Empty)
            .Where(path => path.EndsWith(".so", StringComparison.Ordinal) && (path.Contains("sqlite", StringComparison.Ordinal) || path.Contains("proton", StringComparison.Ordinal) || path.Contains("drivelinux", StringComparison.Ordinal)))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal);

    /// <summary>Telemetry whose loggers accept every level and keep each rendered entry with its category.</summary>
    private sealed class CapturingTelemetry : ITelemetry
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Entries { get; } = new();

        public ILogger GetLogger(string name) => new CapturingLogger(this, name);

        public void RecordMetric(IMetricEvent metricEvent)
        {
        }

        private sealed class CapturingLogger(CapturingTelemetry owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                owner.Entries.Enqueue($"{category} {logLevel}: {formatter(state, exception)}");
        }
    }
}
