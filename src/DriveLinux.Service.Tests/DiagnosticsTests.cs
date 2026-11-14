using System.Text.Json.Nodes;
using DriveLinux.Service.Control;
using DriveLinux.Testing;
using Xunit;

namespace DriveLinux.Service.Tests;

/// <summary>
/// A diagnostics export holds the service's versions and what its socket answers, readable by its
/// user alone, outside every root, and with no registered secret or credential in it.
/// </summary>
public sealed class DiagnosticsTests
{
    private const string Secret = "a-session-token-that-must-never-leave";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>The export holds every read and its versions, in a file and directory only the service's user can read.</summary>
    [Fact]
    public async Task TheExportHoldsTheSocketsReadsAndItsVersions()
    {
        using var place = new Place();
        await using var running = await RunningDriver.StartAsync(place);
        var directory = Path.Combine(place.State, "diagnostics");
        var control = new DriverControl(running.Driver, diagnostics: new DiagnosticsExport(new Redactor(), directory, TimeProvider.System));

        var answer = await control.HandleAsync(Request("export_diagnostics"), Cancel);

        Assert.Equal(ResultClass.Completed, answer.Class);
        var path = answer.Result!["path"]!.GetValue<string>();
        Assert.Equal(directory, Path.GetDirectoryName(path));
        var export = JsonNode.Parse(await File.ReadAllTextAsync(path, Cancel))!.AsObject();
        foreach (var section in DiagnosticsExport.Reads)
        {
            Assert.True(export.ContainsKey(section), section);
        }

        Assert.Equal(running.Root.Id, export["status"]!.AsArray().Single()!["root_id"]!.GetValue<int>());
        Assert.NotNull(export["operations"]![running.Root.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        Assert.NotNull(export["versions"]!["service"]);
        Assert.NotEmpty(export["versions"]!["proton"]!.AsObject());
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(directory));
    }

    /// <summary>Each request writes a new file, so only the newest stand, however many were asked for.</summary>
    [Fact]
    public async Task OnlyTheNewestExportsAreKept()
    {
        using var place = new Place();
        await using var running = await RunningDriver.StartAsync(place);
        var directory = Path.Combine(place.State, "diagnostics");
        Directory.CreateDirectory(directory);
        string Earlier(int index) => Path.Combine(directory, $"drive-linux-diagnostics-20200101T000000{index:D3}Z.json");
        for (var index = 0; index < DiagnosticsExport.MostKept + 2; index++)
        {
            await File.WriteAllTextAsync(Earlier(index), "{}", Cancel);
        }

        await File.WriteAllTextAsync(Path.Combine(directory, "drive-linux-diagnostics-19990101T000000000Z.json.new"), "{}", Cancel);
        var control = new DriverControl(running.Driver, diagnostics: new DiagnosticsExport(new Redactor(), directory, TimeProvider.System));
        var path = (await control.HandleAsync(Request("export_diagnostics"), Cancel)).Result!["path"]!.GetValue<string>();

        Assert.Equal(DiagnosticsExport.MostKept, Directory.GetFiles(directory).Length);
        Assert.Empty(Directory.GetFiles(directory, "*.new"));
        Assert.True(File.Exists(path));
        Assert.False(File.Exists(Earlier(0)));
        Assert.True(File.Exists(Earlier(DiagnosticsExport.MostKept + 1)));
    }

    /// <summary>The activity read answers each root's finished work: the root's first upload is listed by its path.</summary>
    [Fact]
    public async Task ActivityListsARootsFinishedWork()
    {
        using var place = new Place();
        await using var running = await RunningDriver.StartAsync(place);
        var control = new DriverControl(running.Driver);

        var answer = await control.HandleAsync(Request("activity"), Cancel);

        Assert.Equal(ResultClass.Completed, answer.Class);
        var root = Assert.Single(answer.Result!.AsArray())!;
        Assert.Equal(running.Root.Id, root["root_id"]!.GetValue<int>());
        Assert.Contains(root["recent"]!.AsArray(), item => item!["path"]!.GetValue<string>() == "a.txt" && item["status"]!.GetValue<string>() == "Succeeded");
    }

    /// <summary>A registered secret that reaches any answer is masked in the export, and never written.</summary>
    [Fact]
    public async Task ARegisteredSecretIsNeverWritten()
    {
        using var place = new Place();
        await using var running = await RunningDriver.StartAsync(place);
        var redactor = new Redactor();
        redactor.Register(Secret);
        // The secret is made to reach an answer by naming a reconcile's caller with it.
        running.Driver.Admit("reconcile", running.Root.Id, "reconcile-secret", "{}", Secret, expectedGeneration: null);
        var control = new DriverControl(running.Driver, diagnostics: new DiagnosticsExport(redactor, Path.Combine(place.State, "diagnostics"), TimeProvider.System));

        var answer = await control.HandleAsync(Request("export_diagnostics"), Cancel);

        var text = await File.ReadAllTextAsync(answer.Result!["path"]!.GetValue<string>(), Cancel);
        Assert.DoesNotContain(Secret, text, StringComparison.Ordinal);
        Assert.Contains(Redactor.Mask, text, StringComparison.Ordinal);
    }

    /// <summary>
    /// The search an export passes before it is written finds every kind of secret the redactor removes, and finds none
    /// once the text is redacted.
    /// </summary>
    [Theory]
    [InlineData(Secret)]
    [InlineData("-----BEGIN PGP PRIVATE KEY BLOCK-----\nabc\n-----END PGP PRIVATE KEY BLOCK-----")]
    [InlineData("Authorization: Bearer abc.def-ghi")]
    public void TheSearchFindsWhatRedactionRemoves(string raw)
    {
        var redactor = new Redactor();
        redactor.Register(Secret);
        var text = $"before {raw} after";

        Assert.True(redactor.Holds(text));
        Assert.False(redactor.Holds(redactor.Redact(text)));
    }

    /// <summary>
    /// A credential after Bearer or Basic is masked in a header, in a token's own shape and as a long generated run;
    /// ordinary words after those words, and a folder named Basic in an item's path, are left exactly as they were, and
    /// the search an export passes agrees with the redaction on each.
    /// </summary>
    [Fact]
    public void ACredentialIsMaskedAndOrdinaryTextAfterBasicOrBearerIsLeftAlone()
    {
        var redactor = new Redactor();
        string[] credentials =
        [
            "Authorization: Basic dXNlcjpwYXNz",
            "with Bearer abc.def.ghi",
            "token Bearer 7f3a9c2e41b84d5f9e0a6c1b2d3e4f50",
            "header Basic QWxhZGRpbjpvcGVuIHNlc2FtZTEyMw==",
        ];
        foreach (var raw in credentials)
        {
            var redacted = redactor.Redact(raw);
            Assert.Contains(Redactor.Mask, redacted, StringComparison.Ordinal);
            Assert.True(redactor.Holds(raw), raw);
            Assert.False(redactor.Holds(redacted), redacted);
        }

        string[] ordinary =
        [
            "Basic installation of the drivers",
            "Basic Recipes/Soups/lentil.txt",
            "/mnt/archive/Basic Recipes 2026/Collection2026/index.md",
            "Bearer of the news",
        ];
        foreach (var raw in ordinary)
        {
            Assert.Equal(raw, redactor.Redact(raw));
            Assert.False(redactor.Holds(raw), raw);
        }
    }

    /// <summary>A diagnostics directory inside a root is refused, so an export is never synchronised.</summary>
    [Fact]
    public async Task AnExportIsNeverWrittenIntoARoot()
    {
        using var place = new Place();
        await using var running = await RunningDriver.StartAsync(place);
        var inside = Path.Combine(running.RootPath, "diagnostics");
        var control = new DriverControl(running.Driver, diagnostics: new DiagnosticsExport(new Redactor(), inside, TimeProvider.System));

        var answer = await control.HandleAsync(Request("export_diagnostics"), Cancel);

        Assert.Equal((ResultClass.Refused, "export_failed"), (answer.Class, answer.Error!.Code));
        Assert.False(Directory.Exists(inside));
    }

    /// <summary>
    /// A diagnostics directory that reaches a folder of a root through a bind mount, at a path that shares nothing with
    /// the root's, is refused as well, and nothing is created in the root.
    /// </summary>
    [Fact]
    public async Task AnExportIsNeverWrittenIntoARootThroughAnotherPath()
    {
        using var place = new Place();
        await using var running = await RunningDriver.StartAsync(place);
        var folder = Path.Combine(running.RootPath, "folder");
        var alias = Path.Combine(place.Container, "alias");
        Directory.CreateDirectory(folder);
        Directory.CreateDirectory(alias);
        Os.BindMount(folder, alias);
        try
        {
            var control = new DriverControl(running.Driver, diagnostics: new DiagnosticsExport(new Redactor(), Path.Combine(alias, "diagnostics"), TimeProvider.System));

            var answer = await control.HandleAsync(Request("export_diagnostics"), Cancel);

            Assert.Equal((ResultClass.Refused, "export_failed"), (answer.Class, answer.Error!.Code));
            Assert.Empty(Directory.GetFileSystemEntries(folder));
        }
        finally
        {
            Os.Unmount(alias);
        }
    }

    private static ControlRequest Request(string operation) =>
        new(Protocol.Version, Guid.NewGuid().ToString("N"), operation, null, null, "test");
}
