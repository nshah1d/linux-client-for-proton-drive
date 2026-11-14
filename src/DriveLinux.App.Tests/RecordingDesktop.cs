using DriveLinux.App.Desktop;

namespace DriveLinux.App.Tests;

/// <summary>A desktop that records every action asked of it, with a terminal to open or, when told so, none.</summary>
internal sealed class RecordingDesktop(bool hasTerminal = true) : IDesktopActions
{
    public List<string> Opened { get; } = [];

    public List<Uri> Addresses { get; } = [];

    public string? Terminal { get; private set; }

    public IReadOnlyList<string>? TerminalArguments { get; private set; }

    public void OpenFolder(string path) => Opened.Add(path);

    public void OpenAddress(Uri address) => Addresses.Add(address);

    public bool RunInTerminal(string program, params string[] arguments)
    {
        if (!hasTerminal)
        {
            return false;
        }

        Terminal = program;
        TerminalArguments = arguments;
        return true;
    }
}
