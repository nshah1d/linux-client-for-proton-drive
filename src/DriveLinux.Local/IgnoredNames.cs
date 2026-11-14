using System.Text.RegularExpressions;

namespace DriveLinux.Local;

/// <summary>
/// The names Proton's engine never synchronises wherever they stand in a root, as its exclusion filter fixes them, so the
/// client can report each object so named rather than leave it silent.
/// </summary>
/// <remarks>
/// The engine ignores a file whose extension or prefix marks it as a temporary file of a browser, an office program or a
/// transfer, and two folders another sync client uses for its transfers, comparing names as below. It keeps no state for
/// such an object, so a synchronised object given one of these names is deleted on the other side. The client's own
/// download names match these rules on purpose and are its unfinished work rather than anyone's content, so they are told
/// apart and never reported. The lists must equal the engine's; a test reads the engine's own and fails when they differ.
/// </remarks>
public static partial class IgnoredNames
{
    /// <summary>Gets the extensions the engine ignores on a file, compared without regard to case.</summary>
    public static IReadOnlyCollection<string> FileExtensions { get; } = [".crdownload", ".download", ".partial", ".part", ".temp", ".tmp", ".~tmp"];

    /// <summary>Gets the folder names the engine ignores, compared without regard to case.</summary>
    public static IReadOnlyCollection<string> FolderNames { get; } = [".tmp.driveupload", ".tmp.drivedownload"];

    /// <summary>Whether the engine ignores an object of this name and type wherever it stands in a root.</summary>
    public static bool IsTemporary(string name, bool isDirectory) => isDirectory
        ? FolderNames.Contains(name, StringComparer.OrdinalIgnoreCase)
        : (name.StartsWith('~') && name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
            || name.StartsWith("~$", StringComparison.Ordinal)
            || name.StartsWith(".~", StringComparison.Ordinal)
            || FileExtensions.Contains(Path.GetExtension(name), StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether a file name is one the client gives a download before publishing it, by <see cref="LinuxFileSystemClient.TempFileNamePattern"/>.</summary>
    public static bool IsOwnTemporary(string name) => OwnTemporaryName().IsMatch(name);

    // The pattern's random suffix is six digits or lowercase Latin letters, as the engine's name factory makes it.
    [GeneratedRegex(@"^\.~.*-Temp-[0-9a-z]{6}\.tmp$", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex OwnTemporaryName();
}
