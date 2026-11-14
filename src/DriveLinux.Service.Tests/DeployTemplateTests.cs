using System.Text.RegularExpressions;
using Xunit;

namespace DriveLinux.Service.Tests;

/// <summary>
/// The unit, the launcher and the menu entry ship with the build as the package installs them, and every file they name
/// inside the application exists in the build's output where they name it, so the unit never points at a file the
/// installation lacks.
/// </summary>
public sealed partial class DeployTemplateTests
{
    [Theory]
    [InlineData("drive-linux.service")]
    [InlineData("drive-linux")]
    public void EveryApplicationFileATemplateNamesIsShipped(string template)
    {
        var text = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Deploy", template));
        var named = ApplicationPath().Matches(text).Select(match => match.Groups[1].Value).Distinct().ToArray();

        Assert.Contains("DriveLinux.Service.dll", named);
        Assert.All(named, relative => Assert.True(File.Exists(Path.Combine(AppContext.BaseDirectory, relative)), $"{template} names {relative}, which the build does not ship"));
    }

    /// <summary>
    /// The unit and the launcher never set RestrictSUIDSGID, under which systemd refuses openat2 with ENOSYS because it
    /// cannot read the mode inside its argument; every confined open the client makes is an openat2.
    /// </summary>
    [Theory]
    [InlineData("drive-linux.service")]
    [InlineData("drive-linux")]
    public void NoTemplateRefusesOpenat2(string template)
    {
        var text = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Deploy", template));

        Assert.DoesNotMatch(@"(?m)^[^#]*RestrictSUIDSGID=(yes|true|1)", text);
    }

    /// <summary>
    /// The unit and every process the launcher starts preload the build's native library, without which the service can
    /// die once Proton's cryptography has loaded and refuses to start.
    /// </summary>
    [Theory]
    [InlineData("drive-linux.service", 1)]
    [InlineData("drive-linux", 2)]
    public void EveryProcessPreloadsTheNativeLibrary(string template, int processes)
    {
        var text = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Deploy", template));

        Assert.Equal(processes, Preload().Count(text));
    }

    /// <summary>The service's memory is bounded as a share of the machine it runs on, so no fixed number decides how large a root may be.</summary>
    [Fact]
    public void TheUnitBoundsTheServicesMemoryAsAShareOfTheMachine()
    {
        var text = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Deploy", "drive-linux.service"));

        Assert.Matches("(?m)^MemoryHigh=50%$", text);
        Assert.Matches("(?m)^MemoryMax=75%$", text);
    }

    /// <summary>The unit bounds the service's tasks and descriptors at the values set from the measured envelope.</summary>
    [Theory]
    [InlineData("TasksMax=256")]
    [InlineData("LimitNOFILE=4096")]
    public void TheUnitBoundsItsResources(string line)
    {
        var text = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Deploy", "drive-linux.service"));

        Assert.Matches($"(?m)^{Regex.Escape(line)}$", text);
    }

    /// <summary>The unit puts other system services ahead of the service when the processor is contended.</summary>
    [Theory]
    [InlineData("CPUWeight=20")]
    [InlineData("Nice=10")]
    public void TheUnitYieldsTheProcessorToOtherSystemServices(string line)
    {
        var text = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Deploy", "drive-linux.service"));

        Assert.Matches($"(?m)^{Regex.Escape(line)}$", text);
    }

    /// <summary>
    /// Every session command the launcher runs as a transient unit is bounded as the service is: each memory, task and
    /// descriptor ceiling the unit sets is passed to the transient unit with the same value.
    /// </summary>
    [Fact]
    public void TheLauncherBoundsItsSessionCommandsAsTheUnitBoundsTheService()
    {
        var unit = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Deploy", "drive-linux.service"));
        var launcher = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Deploy", "drive-linux"));
        var ceilings = Regex.Matches(unit, @"(?m)^((?:MemoryHigh|MemoryMax|TasksMax|LimitNOFILE)=\S+)$").Select(match => match.Groups[1].Value).ToList();

        Assert.Equal(4, ceilings.Count);
        Assert.All(ceilings, ceiling => Assert.Contains($"-p {ceiling} ", launcher, StringComparison.Ordinal));
    }

    /// <summary>The unit does not restart on the refusal of a state directory that cannot be used, which no restart repairs.</summary>
    [Fact]
    public void TheUnitDoesNotRestartIntoAnUnusableStateDirectory()
    {
        var text = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Deploy", "drive-linux.service"));

        Assert.Matches($"(?m)^RestartPreventExitStatus={Control.Protocol.StateDirectoryUnusable}$", text);
        Assert.Matches("(?m)^Restart=on-failure$", text);
    }

    /// <summary>
    /// The service and every process the launcher starts see each home as an empty read-only tree, with only the trees
    /// the account's drop-in names bound back writable, and no broader writable path, so nothing else a user holds or runs
    /// is reachable from them. The unit binds no tree of its own; the drop-in adds them.
    /// </summary>
    [Theory]
    [InlineData("drive-linux.service", 0)]
    [InlineData("drive-linux", 1)]
    public void TheWritableViewIsOnlyTheDropInsTrees(string template, int binds)
    {
        var text = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Deploy", template));

        Assert.Equal(1, Regex.Count(text, @"(?m)^[^#\n]*ProtectHome=tmpfs"));
        Assert.Equal(binds, Regex.Count(text, @"(?m)^BindPaths=|-p ""BindPaths="));
        Assert.Equal(binds, Regex.Count(text, @"-p ""BindPaths=\$trees"""));
        Assert.DoesNotMatch(@"(?m)^[^#\n]*(ReadWritePaths|BindReadOnlyPaths|ProtectHome=(no|false|read-only|0))", text);
    }

    /// <summary>
    /// The menu entry opens the app through the installed launcher's app command, the same command the autostart entry
    /// runs, and names the icon the installation ships beside it.
    /// </summary>
    [Fact]
    public void TheMenuEntryOpensTheAppThroughTheLauncherWithItsIcon()
    {
        var entry = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Deploy", "proton-drive-linux.desktop"));
        var icon = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Deploy", "proton-drive-linux.svg"));

        Assert.Equal("[Desktop Entry]", entry[0]);
        Assert.Contains("Type=Application", entry);
        Assert.Contains("Name=Linux Client for Proton Drive", entry);
        Assert.Contains("Exec=/opt/drive-linux/drive-linux app", entry);
        Assert.Contains("Icon=proton-drive-linux", entry);
        Assert.StartsWith("<svg ", icon, StringComparison.Ordinal);
    }

    /// <summary>
    /// The unit is wanted by the multi-user target, so the package's enabling starts it at every boot, and only once a
    /// session is stored in the state directory it serves, since `serve` refuses to run without one and an unconditional
    /// start would fail and restart until someone signed in.
    /// </summary>
    [Fact]
    public void TheUnitStartsAtBootOnceASessionIsStored()
    {
        var lines = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Deploy", "drive-linux.service"));
        var state = Regex.Match(string.Join('\n', lines), @"(?m)^ExecStart=.* serve --state (\S+) ").Groups[1].Value;

        Assert.Equal(["[Install]", "WantedBy=multi-user.target"], lines.SkipWhile(line => line != "[Install]").Where(line => line.Length > 0));
        Assert.Contains($"ConditionPathExists={state}/session.store", lines.TakeWhile(line => line != "[Service]"));
        Assert.Equal("/var/lib/drive-linux", state);
    }

    /// <summary>
    /// The menu entry claims the app's window by the class Avalonia's X11 backend gives it, its entry assembly's name, so
    /// the desktop shows the running app under the entry's name and icon rather than as an unknown window.
    /// </summary>
    [Fact]
    public void TheMenuEntryClaimsTheAppsWindow()
    {
        var entry = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Deploy", "proton-drive-linux.desktop"));

        Assert.Contains("StartupWMClass=DriveLinux.App", entry);
    }

    /// <summary>What ships names no account, home or workspace: the setup writes the account into the drop-in at sign-in.</summary>
    [Fact]
    public void NoTemplateNamesAnAccountOrAHome() =>
        Assert.All(Templates, template => Assert.DoesNotMatch(@"/home/|/mnt/|(?:User|Group|--uid|--gid)=[A-Za-z0-9]", Template(template)));

    /// <summary>
    /// The unit carries no account line of its own and does not start without the account's drop-in, which names the
    /// account, its trees and its hidden keys, rather than run as root.
    /// </summary>
    [Fact]
    public void TheUnitStartsOnlyWithTheAccountsDropIn()
    {
        var lines = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Deploy", "drive-linux.service"));

        Assert.Contains($"ConditionPathExists={DropIn}", lines.TakeWhile(line => line != "[Service]"));
        Assert.DoesNotContain(lines, line => Regex.IsMatch(line, "^(User|Group|BindPaths|InaccessiblePaths)="));
    }

    /// <summary>Every session command the launcher starts runs under the account, trees and hidden keys of the drop-in the unit needs.</summary>
    [Fact]
    public void TheLauncherTakesItsAccountFromTheDropInTheUnitNeeds()
    {
        var text = Template("drive-linux");

        Assert.Matches($"(?m)^account={Regex.Escape(DropIn)}$", text);
        Assert.Contains("--uid=\"$user\" --gid=\"$group\"", text, StringComparison.Ordinal);
        Assert.Contains("-p \"InaccessiblePaths=$hidden\"", text, StringComparison.Ordinal);
    }

    /// <summary>Nothing fills a placeholder once the package installs these files, so one left in would reach the system as a literal name.</summary>
    [Fact]
    public void NoFileHoldsAPlaceholder() =>
        Assert.All(Templates, template => Assert.DoesNotMatch("@[A-Z_]+@", Template(template)));

    private const string DropIn = "/etc/systemd/system/drive-linux.service.d/account.conf";

    private static readonly string[] Templates = ["drive-linux.service", "drive-linux", "proton-drive-linux.desktop"];

    private static string Template(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Deploy", name));

    [GeneratedRegex(@"(?m)^[^#\n]*LD_PRELOAD=""?(?:/opt/drive-linux|\$install)/service/libdrivelinux_altstack\.so")]
    private static partial Regex Preload();

    [GeneratedRegex(@"(?:/opt/drive-linux|\$install)/service/([^\s""']+)")]
    private static partial Regex ApplicationPath();
}
