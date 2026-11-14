using System.Security.Cryptography;
using DriveLinux.Local.Native;

namespace DriveLinux.Local;

/// <summary>Replaces a small file so that after any crash it holds either its whole old content or its whole new content.</summary>
/// <remarks>
/// The directory is opened once, refusing a link anywhere in its path, so a file meant for the client's own state is never
/// written through a link into some other directory; everything after happens beneath that handle, through a
/// <see cref="Publication"/>:
/// the new content is written to a hidden temporary file created with the requested mode, flushed to storage, renamed
/// over the target, and the directory is flushed so the rename itself survives a power loss. A crash leaves at most a
/// hidden temporary file beside the target, which is never read; a failed write removes its own temporary file.
/// </remarks>
public static class DurableFile
{
    /// <param name="path">The file to replace, created where absent; its directory's path may hold no link.</param>
    /// <param name="content">The file's whole new content.</param>
    /// <param name="mode">The permission bits of the new file, applied before any content is written.</param>
    public static void Replace(string path, ReadOnlySpan<byte> content, uint mode)
    {
        var directoryPath = Path.GetDirectoryName(path) ?? throw new ArgumentException("The path needs a directory.", nameof(path));
        var name = Path.GetFileName(path);
        using var directory = Linux.OpenAt(null, directoryPath, Linux.OpenReadOnly | Linux.OpenDirectory | Linux.OpenNoFollow, Linux.ResolveNoLinks);
        using var publication = Publication.Begin(directory, $".{name}.{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6))}.tmp", mode);
        RandomAccess.Write(publication.File, content, fileOffset: 0);
        publication.Flush();
        publication.Close();
        publication.PublishReplacing(name);
        publication.FlushDirectory();
    }
}
