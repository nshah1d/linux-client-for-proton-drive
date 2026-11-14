using System.Text.Json.Nodes;
using Xunit;

namespace DriveLinux.Service.Tests;

public sealed class SelfCheckTests
{
    private static readonly string[] ExpectedChecks =
        ["engine_database", "sdk_cache", "openpgp_round_trip", "signal_stacks", "release_configuration", "http_body_logging_absent"];

    [Fact]
    public async Task EveryCheckRunsAndPasses()
    {
        var (exitCode, report) = await RunAsync().ConfigureAwait(true);

        Assert.Equal(0, exitCode);
        Assert.True(report["passed"]!.GetValue<bool>());
        var checks = report["checks"]!.AsObject();
        Assert.Equal(ExpectedChecks.Order(StringComparer.Ordinal), checks.Select(check => check.Key).Order(StringComparer.Ordinal));
        Assert.All(checks, check => Assert.True(check.Value!["passed"]!.GetValue<bool>(), check.Key));
    }

    /// <summary>One native SQLite library serves the engine and the SDK, and the Go cryptography library is mapped.</summary>
    [Fact]
    public async Task ProcessMapsOneNativeSqliteAndTheCryptographyLibrary()
    {
        var (_, report) = await RunAsync().ConfigureAwait(true);

        var libraries = report["native_libraries"]!.AsArray().Select(path => Path.GetFileName(path!.GetValue<string>())).ToArray();
        Assert.Single(libraries, name => name.Contains("sqlite", StringComparison.Ordinal));
        Assert.Contains("libproton_crypto.so", libraries);
    }

    /// <summary>The body-logging check sees the session's own log entries, so a pass cannot come from an empty capture.</summary>
    [Fact]
    public async Task HttpLoggingCheckObservesThePipeline()
    {
        var (_, report) = await RunAsync().ConfigureAwait(true);

        var check = report["checks"]!["http_body_logging_absent"]!;
        Assert.True(check["captured_entries"]!.GetValue<int>() > 0);
        Assert.Equal(0, check["entries_with_body"]!.GetValue<int>());
    }

    /// <summary>The service and every Proton assembly it ships report the Release configuration.</summary>
    [Fact]
    public async Task ReusedAssembliesAreRelease()
    {
        var (_, report) = await RunAsync().ConfigureAwait(true);

        var assemblies = report["checks"]!["release_configuration"]!["assemblies"]!.AsObject();
        Assert.Equal(10, assemblies.Count);
        Assert.All(assemblies, assembly => Assert.Equal("Release", assembly.Value!.GetValue<string>()));
    }

    private static async Task<(int ExitCode, JsonNode Report)> RunAsync()
    {
        using var output = new StringWriter();
        var exitCode = await SelfCheck.RunAsync(output).ConfigureAwait(true);
        return (exitCode, JsonNode.Parse(output.ToString())!);
    }
}
