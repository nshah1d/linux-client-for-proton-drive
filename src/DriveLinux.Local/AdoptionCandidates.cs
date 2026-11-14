using System.Collections.Concurrent;

namespace DriveLinux.Local;

/// <summary>
/// Local files held back from the engine while a new root's first synchronisation decides whether each is the same file
/// as the remote one at its path.
/// </summary>
/// <remarks>
/// The engine cannot tell two independently created files apart from two different files: it compares content versions
/// it assigns itself, so a file present on both sides before the first pass becomes a name clash and a duplicate. While
/// a file is held back, the engine sees only the remote copy and downloads it onto the held name; the local client then
/// adopts the existing file if the downloaded bytes are identical, or releases it to the engine's conflict handling if
/// they differ. Holding back a file the engine has never seen cannot read as a deletion, because the engine has no node
/// for it.
/// </remarks>
public sealed class AdoptionCandidates
{
    private readonly ConcurrentDictionary<string, byte> _paths = new(StringComparer.Ordinal);

    /// <summary>Raised when one held file is released, so the engine can be told to read it at the next detection.</summary>
    public event EventHandler? Released;

    public bool IsEmpty => _paths.IsEmpty;

    public IReadOnlyCollection<string> Paths => _paths.Keys.Order(StringComparer.Ordinal).ToArray();

    public void Hold(string relativePath) => _paths[relativePath] = 0;

    public bool IsHeld(string relativePath) => _paths.ContainsKey(relativePath);

    /// <summary>Releases a file to the engine; returns whether it was held.</summary>
    public bool Release(string relativePath)
    {
        var released = _paths.TryRemove(relativePath, out _);
        if (released)
        {
            Released?.Invoke(this, EventArgs.Empty);
        }

        return released;
    }

    public void ReleaseAll() => _paths.Clear();
}
