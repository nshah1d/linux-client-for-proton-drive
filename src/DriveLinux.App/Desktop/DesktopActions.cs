using System.ComponentModel;
using System.Diagnostics;

namespace DriveLinux.App.Desktop;

/// <summary>What the app asks of the desktop: a folder in the file manager, a page in the browser, a command in a terminal.</summary>
public interface IDesktopActions
{
    void OpenFolder(string path);

    void OpenAddress(Uri address);

    /// <summary>Opens a terminal running one command, which the person reads and answers there.</summary>
    /// <returns>False when none of the terminals the app knows how to give a command to could be started.</returns>
    bool RunInTerminal(string program, params string[] arguments);
}

/// <summary>
/// The desktop's own handlers: xdg-open for a folder or an address, and for a command the first terminal that starts among
/// those the app knows how to give one to. Each is started without a shell, so no path or argument is ever parsed as
/// shell text.
/// </summary>
public sealed class DesktopActions : IDesktopActions
{
    /// <summary>
    /// The terminals tried for a command, in order, each with the arguments after which it runs the command and its
    /// arguments: the launcher of the proposed XDG default-terminal specification,
    /// https://github.com/Vladimir-csp/xdg-terminal-exec, then Debian's alternative, then the terminals desktops ship, each
    /// as its own manual page or, for Konsole, its command-line definition gives it.
    /// </summary>
    internal static readonly IReadOnlyList<(string Name, string[] Prefix)> Terminals =
    [
        ("xdg-terminal-exec", []),
        ("x-terminal-emulator", ["-e"]),
        ("ptyxis", ["--"]),
        ("gnome-terminal", ["--"]),
        ("konsole", ["-e"]),
        ("xfce4-terminal", ["-x"]),
        ("kitty", []),
        ("alacritty", ["-e"]),
        ("foot", []),
        ("xterm", ["-e"]),
    ];

    public void OpenFolder(string path) => Start("xdg-open", path);

    public void OpenAddress(Uri address) => Start("xdg-open", address.AbsoluteUri);

    public bool RunInTerminal(string program, params string[] arguments) =>
        RunInTerminal(Environment.GetEnvironmentVariable("PATH"), program, arguments);

    /// <summary>
    /// Runs the command in the first known terminal on the search path that starts. A terminal present but not startable,
    /// as one without its execute permission, gives way to the next.
    /// </summary>
    /// <returns>False when none of them could be started.</returns>
    internal static bool RunInTerminal(string? searchPath, string program, params string[] arguments)
    {
        foreach (var (terminal, terminalArguments) in TerminalCommands(searchPath, program, arguments))
        {
            try
            {
                Start(terminal, terminalArguments);
                return true;
            }
            catch (Win32Exception)
            {
            }
        }

        return false;
    }

    /// <summary>Every known terminal on the search path, in the stated order, each with the arguments that make it run the command.</summary>
    internal static IEnumerable<(string Terminal, string[] Arguments)> TerminalCommands(string? searchPath, string program, IReadOnlyList<string> arguments)
    {
        var directories = (searchPath ?? string.Empty).Split(':', StringSplitOptions.RemoveEmptyEntries);
        foreach (var (name, prefix) in Terminals)
        {
            if (directories.Select(directory => Path.Combine(directory, name)).FirstOrDefault(File.Exists) is { } terminal)
            {
                yield return (terminal, [.. prefix, program, .. arguments]);
            }
        }
    }

    private static void Start(string program, params string[] arguments)
    {
        var start = new ProcessStartInfo(program) { UseShellExecute = false };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var _ = Process.Start(start);
    }
}
