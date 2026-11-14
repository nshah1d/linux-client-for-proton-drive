using DriveLinux.App.Desktop;
using Xunit;

namespace DriveLinux.App.Tests;

/// <summary>
/// Which terminal a command opens in, found on the search path in the stated order and started, and the arguments it is
/// given.
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class DesktopActionsTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("pdl-terminals-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private string Place(string name)
    {
        var path = Path.Combine(_directory, name);
        File.WriteAllText(path, string.Empty);
        return path;
    }

    /// <summary>The first terminal of the stated order present on the search path takes the command, with its own way of running one.</summary>
    [Fact]
    public void TheFirstTerminalFoundTakesTheCommandItsOwnWay()
    {
        Place("xterm");
        var konsole = Place("konsole");

        var command = DesktopActions.TerminalCommands($"/nonexistent:{_directory}", "/opt/drive-linux/drive-linux", ["sign-in", "--hold"]).First();

        Assert.Equal(konsole, command.Terminal);
        Assert.Equal(["-e", "/opt/drive-linux/drive-linux", "sign-in", "--hold"], command.Arguments);
    }

    /// <summary>A terminal that runs what follows it, with nothing between, is given the command alone.</summary>
    [Fact]
    public void ATerminalThatRunsWhatFollowsItIsGivenTheCommandAlone()
    {
        var foot = Place("foot");

        var command = DesktopActions.TerminalCommands(_directory, "/opt/drive-linux/drive-linux", ["sign-in"]).First();

        Assert.Equal(foot, command.Terminal);
        Assert.Equal(["/opt/drive-linux/drive-linux", "sign-in"], command.Arguments);
    }

    /// <summary>A terminal on the search path that cannot be started gives way to the next one found, which takes the command.</summary>
    [Fact]
    public void ATerminalThatCannotBeStartedGivesWayToTheNext()
    {
        Place("xdg-terminal-exec");
        var ran = Path.Combine(_directory, "ran");
        var working = Place("x-terminal-emulator");
        File.WriteAllText(working, $"#!/bin/sh\necho \"$@\" > '{ran}.part' && mv '{ran}.part' '{ran}'\n");
        File.SetUnixFileMode(working, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        Assert.True(DesktopActions.RunInTerminal(_directory, "/opt/drive-linux/drive-linux", "sign-in"));

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!File.Exists(ran) && DateTime.UtcNow < deadline)
        {
            Thread.Sleep(20);
        }

        Assert.Equal("-e /opt/drive-linux/drive-linux sign-in\n", File.ReadAllText(ran));
    }

    /// <summary>Where every known terminal on the search path fails to start, none is said to have opened, so the caller can say so.</summary>
    [Fact]
    public void TerminalsThatAllFailToStartOpenNone()
    {
        Place("xdg-terminal-exec");
        Place("xterm");

        Assert.False(DesktopActions.RunInTerminal(_directory, "/opt/drive-linux/drive-linux", "sign-in"));
    }

    /// <summary>A search path holding none of the known terminals finds none, so the caller can say so.</summary>
    [Fact]
    public void NoKnownTerminalOnTheSearchPathFindsNone()
    {
        Place("not-a-terminal");

        Assert.Empty(DesktopActions.TerminalCommands(_directory, "/opt/drive-linux/drive-linux", ["sign-in"]));
        Assert.Empty(DesktopActions.TerminalCommands(null, "/opt/drive-linux/drive-linux", ["sign-in"]));
    }
}
