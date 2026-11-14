using System.Text.RegularExpressions;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Shared.IO;

namespace DriveLinux.Sync;

/// <summary>
/// The local client as the engine sees it for one root, recording as a conflict every folder or file the engine creates
/// or renames under a name of its own conflict patterns, a delete conflict or a name clash, so the copy is listed and
/// decided as an edit conflict is rather than appearing unannounced.
/// </summary>
/// <remarks>
/// The engine keeps an object changed on one side inside a folder deleted on the other by restoring it at the top of the
/// root under a delete-conflict name, and keeps one of two objects at one name under a name-clash name; both names are the
/// original with a marker before any extension. The copy is written on both sides through the clients, so the local
/// side's create or rename names each such copy once, and recording it there costs nothing per pass and nothing per file
/// of the tree. An edit conflict carries a marker of its own and is recorded where its sibling is kept, so it is not
/// recorded here. The record names the copy, where it stands for: the place a rename moved it from, or for a create,
/// which carries no earlier place, the original name in the copy's own folder; and the copy's local identity. Keeping
/// both is its only decision, because both versions already stand. A copy's name carries the day and a random suffix, so
/// one kept path is one copy: a copy written again at its path, as a restore or a rebinding downloads it, keeps the record
/// it has, decided or not.
/// </remarks>
public sealed partial class EngineConflictRecorder(IFileSystemClient<long> origin, OperationJournal journal, int rootId, TimeProvider time)
    : FileSystemClientDecoratorBase<long>(origin)
{
    /// <summary>The kind of conflict a copy the engine made is recorded as.</summary>
    public const string ConflictKind = "engine-conflict";

    public override async Task<NodeInfo<long>> CreateDirectoryAsync(NodeInfo<long> info, CancellationToken cancellationToken)
    {
        var created = await base.CreateDirectoryAsync(info, cancellationToken).ConfigureAwait(false);
        RecordIfACopy(info.Path ?? info.Name, created.Id);
        return created;
    }

    public override async Task<IDestinationRevision<long>> CreateFileAsync(
        NodeInfo<long> info,
        string? tempFileName,
        IThumbnailProvider thumbnailProvider,
        IFileMetadataProvider fileMetadataProvider,
        Action<Progress>? progressCallback,
        CancellationToken cancellationToken)
    {
        var revision = await base.CreateFileAsync(info, tempFileName, thumbnailProvider, fileMetadataProvider, progressCallback, cancellationToken).ConfigureAwait(false);
        return OriginalOf(info.Name) is null ? revision : new RecordedWhenFinished(revision, this, info.Path ?? info.Name);
    }

    public override async Task MoveAsync(NodeInfo<long> info, NodeInfo<long> destinationInfo, CancellationToken cancellationToken)
    {
        await base.MoveAsync(info, destinationInfo, cancellationToken).ConfigureAwait(false);

        // A copy moved to another folder keeps its name and is the copy already recorded; a rename onto a new conflict
        // name is a new copy, even when the name it leaves carries a marker of its own.
        var destination = DestinationPath(info, destinationInfo);
        if (!string.Equals(Path.GetFileName(destination), info.Name, StringComparison.Ordinal))
        {
            RecordIfACopy(destination, info.Id, movedFrom: info.Path);
        }
    }

    /// <summary>
    /// Where a move puts its node. The engine describes a rename within one folder by the new name with an empty path, and
    /// a move to another folder by the full path, so a rename's path is its source's folder with the new name.
    /// </summary>
    private static string DestinationPath(NodeInfo<long> source, NodeInfo<long> destination) =>
        string.IsNullOrEmpty(destination.Path)
            ? Path.Combine(Path.GetDirectoryName(source.Path ?? string.Empty) ?? string.Empty, destination.Name ?? string.Empty)
            : destination.Path;

    /// <summary>The name a copy stands for when <paramref name="name"/> carries one of the engine's conflict markers, otherwise null.</summary>
    public static string? OriginalOf(string? name) =>
        name is not null && ConflictName().Match(name) is { Success: true } match ? match.Groups["name"].Value + match.Groups["extension"].Value : null;

    private void RecordIfACopy(string path, long identity, string? movedFrom = null)
    {
        var name = Path.GetFileName(path);
        if (OriginalOf(name) is not { } original)
        {
            return;
        }

        var folder = Path.GetDirectoryName(path) is { Length: > 0 } parent ? parent + "/" : string.Empty;
        journal.Conflicts.RecordOnce(
            rootId,
            new ConflictFacts(ConflictKind, movedFrom ?? folder + original, path, string.Empty, identity, null, null, [ConflictActions.KeepBoth]),
            time.GetUtcNow());
    }

    // The name before the marker is empty for a copy of a file whose whole name is its extension, such as .bashrc.
    [GeneratedRegex(@"^(?<name>.*) \(# (?:Delete conflict|Name clash) \d{4}-\d{2}-\d{2} [0-9A-Za-z]+C #\)(?<extension>\.[^.]+)?$", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex ConflictName();

    /// <summary>A new file's revision that records its copy once the content is in place, so a failed download records nothing.</summary>
    private sealed class RecordedWhenFinished(IDestinationRevision<long> inner, EngineConflictRecorder recorder, string path) : DelegatingDestinationRevision<long>(inner)
    {
        public override async Task<NodeInfo<long>> FinishAsync(FileContentChecksum expectedChecksum, CancellationToken cancellationToken)
        {
            var finished = await Inner.FinishAsync(expectedChecksum, cancellationToken).ConfigureAwait(false);
            recorder.RecordIfACopy(path, finished.Id);
            return finished;
        }
    }
}
