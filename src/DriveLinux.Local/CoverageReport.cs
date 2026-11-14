using System.Collections.Concurrent;

namespace DriveLinux.Local;

/// <summary>Why part of a root is not being synchronised.</summary>
public enum CoverageGapKind
{
    /// <summary>A directory holds the mount point of another file system.</summary>
    MountBoundary,

    /// <summary>A directory holds a file with more than one name, which would give two paths one identity.</summary>
    HardLink,

    /// <summary>A directory or one of its entries cannot be read.</summary>
    Unreadable,

    /// <summary>A directory holds a name that is not valid UTF-8, which the engine's string paths cannot represent.</summary>
    InvalidName,

    /// <summary>
    /// A directory holds names that differ only in letter case. The engine's trees compare names without regard to
    /// case, so it would treat them as one name and rename one of the files to a name-clash copy.
    /// </summary>
    CaseCollision,

    /// <summary>A symlink, device, socket or pipe, which is never synchronised.</summary>
    UnsupportedObject,

    /// <summary>
    /// A file or folder at the top of the root with a name Proton's engine reserves for its own folders, which it never
    /// synchronises in either direction.
    /// </summary>
    ReservedName,

    /// <summary>
    /// A file or folder whose name Proton's engine takes for another program's temporary file wherever it stands, which it
    /// never synchronises in either direction.
    /// </summary>
    TemporaryName,

    /// <summary>A file or folder one of the root's exclusion rules keeps out of synchronisation in both directions.</summary>
    Excluded,
}

/// <summary>A path relative to its root and the reason it is not synchronised.</summary>
public sealed record CoverageGap(string RelativePath, CoverageGapKind Kind);

/// <summary>
/// The parts of one root the local client is not synchronising, so status can show them instead of leaving them silent.
/// </summary>
public sealed class CoverageReport
{
    private readonly ConcurrentDictionary<string, CoverageGap> _gaps = new(StringComparer.Ordinal);

    public IReadOnlyCollection<CoverageGap> Gaps => _gaps.Values.OrderBy(gap => gap.RelativePath, StringComparer.Ordinal).ToArray();

    internal void Record(string relativePath, CoverageGapKind kind) => _gaps[relativePath] = new CoverageGap(relativePath, kind);

    /// <summary>Forgets what one path reported, once the object there is gone or can be synchronised.</summary>
    internal void Forget(string relativePath) => _gaps.TryRemove(relativePath, out _);

    /// <summary>Forgets what a directory and its entries reported when last read, before the directory is read again.</summary>
    internal void ClearDirectory(string relativePath)
    {
        foreach (var key in _gaps.Keys)
        {
            if (Path.GetDirectoryName(key) == relativePath || key == relativePath)
            {
                _gaps.TryRemove(key, out _);
            }
        }
    }
}
