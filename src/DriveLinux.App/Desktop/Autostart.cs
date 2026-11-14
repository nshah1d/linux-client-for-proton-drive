using DriveLinux.App.Service;

namespace DriveLinux.App.Desktop;

/// <summary>Whether the app opens when the person signs in to the desktop.</summary>
public interface IAutostart
{
    bool IsEnabled { get; }

    void SetEnabled(bool enabled);
}

/// <summary>
/// The desktop's own autostart: an entry in the XDG autostart directory, which every freedesktop session reads at sign-in.
/// It opens the app alone, by the command and arguments it is given; the service runs as its own unit whether or not the
/// app opens. Turning it off removes only the entry this app wrote, found by its fixed name.
/// </summary>
public sealed class XdgAutostart(string directory, string executable, params string[] arguments) : IAutostart
{
    private const string EntryName = "proton-drive-linux.desktop";

    /// <summary>
    /// The autostart directory under XDG_CONFIG_HOME, or ~/.config where it is not set, opening the app through the
    /// installed launcher's `app` command, the same command the menu entry runs. The process's own executable is the
    /// runtime's host, which cannot open the app by itself.
    /// </summary>
    public static XdgAutostart ForThisUser()
    {
        var config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } set && Path.IsPathRooted(set)
            ? set
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        return new XdgAutostart(Path.Combine(config, "autostart"), ServiceClient.InstalledLauncher, "app");
    }

    private string Entry => Path.Combine(directory, EntryName);

    /// <summary>
    /// One argument of a desktop entry's Exec line: quoted, with the characters the specification reserves inside quotes
    /// escaped by a backslash, every backslash then doubled for the string type, and a percent sign doubled so it is
    /// never read as a field code. A control character is refused: a line break would end the Exec line and begin a key of
    /// its own, and no quoting the specification defines keeps it inside the argument.
    /// </summary>
    /// <exception cref="ArgumentException">The argument holds a control character.</exception>
    internal static string QuotedArgument(string argument)
    {
        if (argument.Any(char.IsControl))
        {
            throw new ArgumentException("The path holds a control character, which an autostart entry cannot carry", nameof(argument));
        }

        var quoted = new System.Text.StringBuilder();
        foreach (var character in argument)
        {
            if (character is '"' or '`' or '$' or '\\')
            {
                quoted.Append('\\');
            }

            quoted.Append(character);
        }

        return "\"" + quoted.ToString().Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "%%", StringComparison.Ordinal) + "\"";
    }

    public bool IsEnabled => File.Exists(Entry);

    public void SetEnabled(bool enabled)
    {
        if (!enabled)
        {
            File.Delete(Entry);
            return;
        }

        var exec = string.Join(' ', new[] { executable }.Concat(arguments).Select(QuotedArgument));
        Directory.CreateDirectory(directory);
        File.WriteAllText(Entry, $"""
            [Desktop Entry]
            Type=Application
            Name=Linux Client for Proton Drive
            Comment=Sync folders with Proton Drive
            Exec={exec}
            Terminal=false
            X-GNOME-Autostart-enabled=true

            """);
    }
}
