using System.Collections.Concurrent;

namespace DriveLinux.Local;

/// <summary>
/// New files the watcher holds back while their writers form them, by the directory that holds each and its name, so a
/// listing of that directory leaves them out exactly as the watcher's own reports do.
/// </summary>
/// <remarks>
/// A save writes a temporary file beside the original and renames it over the original. Shown to the engine before the
/// rename, the temporary file becomes an object of its own, and the rename then reaches the engine as a move over the
/// original: the original's remote node is trashed and the saved file starts a new one. The engine lists a directory
/// whenever one of its local operations finds the directory changed under it, and every whole read lists them all, so a
/// hold that only the watcher's reports honoured was passed by every listing. Only a name the watcher has never
/// described to the engine, in a directory whose children it has seen listed in full, is recorded here, and describing the
/// name ends its record. A listing still shows an object the engine's store holds that has since been renamed onto a
/// recorded name, so a recorded name left out holds nothing that store knows of.
/// </remarks>
public sealed class FormingFiles
{
    private readonly ConcurrentDictionary<(long DirectoryId, string Name), byte> _names = new();

    public int Count => _names.Count;

    public void Hold(long directoryId, string name) => _names[(directoryId, name)] = 0;

    public void Release(long directoryId, string name) => _names.TryRemove((directoryId, name), out _);

    public bool IsHeld(long directoryId, string name) => _names.ContainsKey((directoryId, name));

    public void Clear() => _names.Clear();
}
