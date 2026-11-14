using DriveLinux.Local;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Shared.Extensions;

namespace DriveLinux.Sync;

/// <summary>How an object the verifier found differs between Proton and the engine's remote store.</summary>
public enum VerifierCandidateKind
{
    /// <summary>Proton lists the object in the folder, and the engine's store holds no child of its identity there.</summary>
    OnProtonOnly,

    /// <summary>The engine's store holds the object in the folder, and Proton does not list it there.</summary>
    InEngineOnly,

    /// <summary>Both hold the object in the folder, with a different name, kind or revision.</summary>
    Differs,

    /// <summary>A folder queued from its parent's listing that Proton reported gone, or not a folder, when it came to be listed.</summary>
    FolderGone,
}

/// <summary>Why a folder's listing could not be compared.</summary>
public enum VerifierGapReason
{
    /// <summary>Proton's listing could not be made faithfully: a name that could not be decrypted, a signature that did not verify, a child listed twice or under another folder, or two children of one name.</summary>
    Unfaithful,

    /// <summary>Proton refused the listing at the account's role.</summary>
    Refused,

    /// <summary>The engine's store no longer holds the folder, so there is nothing to compare its listing with.</summary>
    FolderNotHeld,

    /// <summary>The listing failed in a way no other reason names.</summary>
    Other,

    /// <summary>Proton limited the rate of requests.</summary>
    RateLimited,

    /// <summary>The network failed on this side, or the remote reported itself offline.</summary>
    NetworkFailure,

    /// <summary>Proton's servers failed or did not answer in time.</summary>
    ServerFailure,

    /// <summary>The account's session has ended.</summary>
    SessionEnded,

    /// <summary>Proton reported the root's own folder gone or not a folder; the walk waits rather than take the root itself for a difference.</summary>
    RootNotFound,
}

/// <summary>What one step of a walk did.</summary>
public enum VerifierStep
{
    /// <summary>A folder was listed and compared, or Proton reported it gone and it was recorded as a candidate.</summary>
    Listed,

    /// <summary>A folder's listing said something about the folder itself, and it was counted as a gap.</summary>
    Gap,

    /// <summary>A condition that says nothing about the folder stopped its listing, and it stays where it is.</summary>
    Wait,

    /// <summary>No folder remains: the walk is finished.</summary>
    Finished,
}

/// <summary>An object that differs between Proton and the engine's store, with the folder it was found in.</summary>
public sealed record VerifierCandidate(string Id, string Parent, VerifierCandidateKind Kind);

/// <summary>The outcome of one step of a walk, with the folder and reason where there was one.</summary>
/// <param name="Step">What the step did.</param>
/// <param name="Folder">The folder the step listed or stopped at, or null when the walk finished.</param>
/// <param name="Reason">Why a gap or a wait stopped the listing; null for any other step.</param>
/// <param name="Error">The failure's own text for a gap of the reason <see cref="VerifierGapReason.Other"/>, the one reason that does not say what failed; null for every other step.</param>
public sealed record VerifierStepResult(VerifierStep Step, string? Folder = null, VerifierGapReason? Reason = null, string? Error = null);

/// <summary>
/// What reading the due candidates again found: those both sides now agree on, those whose name Proton cannot read, those
/// still standing, and those kept for the next try because a read failed.
/// </summary>
public sealed record VerifierReadAgain(int Settled, int Unreadable, int Standing, int Kept);

/// <summary>
/// One root's background check of Proton beyond its feed: a walk of the root's remote folder on Proton, one folder listing
/// at a time, each listing compared by remote identity with the children the engine's remote store holds under the same
/// folder. It never writes the engine's stores, never asks for a whole read, and hands nothing over; what it finds is kept
/// in its place.
/// </summary>
/// <param name="place">The walk's durable place: the folders still to list, the gaps, the counts and the differences found.</param>
/// <param name="proton">The engine's own remote client beneath the root's exclusion and uncertain-create listing filters, so a listing is what a whole read would hand the engine.</param>
/// <param name="engineChildren">The children the engine's remote store holds under a folder of this remote identity, or null when it holds no such folder.</param>
/// <param name="rootId">The remote identity of the root's folder.</param>
/// <param name="sessionEnded">Whether the account's session has ended.</param>
/// <param name="protonStates">Proton's nodes among some identities as they now stand, or null when the root has no inspector to read them.</param>
/// <param name="engineNodes">The engine's remote store's nodes among some remote identities.</param>
internal sealed class RemoteVerifier(
    VerifierPlace place,
    IFileSystemClient<string> proton,
    Func<string, Task<IReadOnlyList<EngineRemoteChild>?>> engineChildren,
    string rootId,
    Func<bool> sessionEnded,
    Func<IReadOnlyCollection<string>, CancellationToken, Task<IReadOnlyDictionary<string, RemoteNodeState>>>? protonStates,
    Func<IReadOnlyCollection<string>, Task<IReadOnlyDictionary<string, EngineRemoteNode>>> engineNodes)
{
    public VerifierPlace Place => place;

    /// <summary>The most candidates read again in one call to each side.</summary>
    private const int ReadAgainBatch = 100;

    /// <summary>
    /// Reads again, on both sides and by identity, the candidates found before <paramref name="foundBefore"/>, a batch at a
    /// time. A candidate both sides now agree on is dropped: neither holds it live, or both hold it in the same folder
    /// under the same name and kind and, for a file, at the same revision. One whose name Proton cannot read leaves the
    /// findings counted as an unfaithful listing, never handed over and never a whole read. One that still differs waits
    /// to be handed over. When a read fails, that batch and every later one are kept for the next try, as they are when
    /// the root has no inspector to read Proton by identity.
    /// </summary>
    /// <param name="foundBefore">The instant before which a candidate must have been found to be read: the driver gives the start of the root's last pass to end, so a whole pass has run since each one read was found.</param>
    /// <param name="cancellationToken">Cancels the reading at its read of Proton.</param>
    /// <remarks>Like a step of the walk, the reading counts for nobody.</remarks>
    public async Task<VerifierReadAgain> ReadAgainAsync(DateTimeOffset foundBefore, CancellationToken cancellationToken)
    {
        using var unattributed = WorkLedger.Attribute(null);
        int settledCount = 0, unreadableCount = 0, standingCount = 0;
        while (protonStates is not null && place.Due(foundBefore, ReadAgainBatch) is { Count: > 0 } due)
        {
            var ids = due.Select(candidate => candidate.Id).ToList();
            IReadOnlyDictionary<string, RemoteNodeState> onProton;
            IReadOnlyDictionary<string, EngineRemoteNode> inEngine;
            try
            {
                onProton = await protonStates(ids, cancellationToken).ConfigureAwait(false);
                inEngine = await engineNodes(ids).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                break;
            }

            var settled = new List<string>();
            var unreadable = new List<string>();
            var standing = new List<string>();
            foreach (var id in ids)
            {
                var proton = onProton.GetValueOrDefault(id);
                if (proton is { Trashed: false, Name: null })
                {
                    unreadable.Add(id);
                }
                else if (Agree(proton is { Trashed: false } ? proton : null, inEngine.GetValueOrDefault(id)))
                {
                    settled.Add(id);
                }
                else
                {
                    standing.Add(id);
                }
            }

            place.ReadAgain(settled, unreadable, standing);
            settledCount += settled.Count;
            unreadableCount += unreadable.Count;
            standingCount += standing.Count;
        }

        return new VerifierReadAgain(settledCount, unreadableCount, standingCount, place.Due(foundBefore, int.MaxValue).Count);
    }

    /// <summary>Whether Proton's live node and the engine's agree: neither holds one, or both hold it alike, a file at one revision.</summary>
    private static bool Agree(RemoteNodeState? live, EngineRemoteNode? engine) => (live, engine) switch
    {
        (null, null) => true,
        ({ } proton, { } held) => proton.ParentId == held.ParentId && proton.Name == held.Name && proton.IsDirectory == held.IsDirectory
            && (proton.IsDirectory || proton.RevisionId == held.RevisionId),
        _ => false,
    };

    /// <summary>Begins the walk again at the root's remote folder, keeping the candidates still waiting.</summary>
    public void BeginAgain() => place.BeginAgain(rootId);

    /// <summary>Lists and compares the next folder of the walk, or records the walk finished when none remains.</summary>
    /// <remarks>
    /// The step counts for nobody: the remote client counts into whatever attribution its caller's flow holds, and a walk
    /// started from inside a pass would otherwise count its listings as that pass's work and as a whole read's progress.
    /// </remarks>
    public async Task<VerifierStepResult> StepAsync(CancellationToken cancellationToken)
    {
        using var unattributed = WorkLedger.Attribute(null);
        if (place.Next() is not { } folder)
        {
            place.Finish();
            return new VerifierStepResult(VerifierStep.Finished);
        }

        if (sessionEnded())
        {
            return WaitAt(folder, VerifierGapReason.SessionEnded);
        }

        var atRoot = folder.Id == rootId;
        var listed = new List<NodeInfo<string>>();
        try
        {
            await foreach (var child in proton.EnumerateAsync(NodeInfo<string>.Directory().WithId(folder.Id).WithPath(folder.Path), cancellationToken).ConfigureAwait(false))
            {
                if (!EngineHost.Ignores(child.Name, child.IsDirectory(), atRoot))
                {
                    listed.Add(child);
                }
            }
        }
        catch (FileSystemClientException exception)
        {
            return Failed(folder, sessionEnded() ? null : exception.ErrorCode, atRoot, exception.Message);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return Failed(folder, sessionEnded() ? null : FileSystemErrorCode.Unknown, atRoot, exception.Message);
        }

        if (await engineChildren(folder.Id).ConfigureAwait(false) is not { } held)
        {
            return GapAt(folder, VerifierGapReason.FolderNotHeld);
        }

        place.Compared(folder, Descend(folder, listed, held), Compare(folder.Id, listed, held));
        return new VerifierStepResult(VerifierStep.Listed, folder.Id);
    }

    /// <summary>
    /// The objects that differ between Proton's listing of a folder and the engine's children of it, by remote identity: on
    /// Proton only, in the engine only, or on both with a different name, kind or, for a file, revision. A folder carries
    /// no revision, so none is compared for one.
    /// </summary>
    internal static List<VerifierCandidate> Compare(string folderId, IReadOnlyList<NodeInfo<string>> listed, IReadOnlyList<EngineRemoteChild> held)
    {
        var known = held.ToDictionary(child => child.Id, StringComparer.Ordinal);
        var candidates = new List<VerifierCandidate>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var child in listed)
        {
            var id = child.Id!;
            seen.Add(id);
            if (!known.TryGetValue(id, out var engine))
            {
                candidates.Add(new VerifierCandidate(id, folderId, VerifierCandidateKind.OnProtonOnly));
            }
            else if (engine.Name != child.Name || engine.IsDirectory != child.IsDirectory() || (!engine.IsDirectory && engine.RevisionId != child.RevisionId))
            {
                candidates.Add(new VerifierCandidate(id, folderId, VerifierCandidateKind.Differs));
            }
        }

        candidates.AddRange(held.Where(child => !seen.Contains(child.Id)).Select(child => new VerifierCandidate(child.Id, folderId, VerifierCandidateKind.InEngineOnly)));
        return candidates;
    }

    /// <summary>
    /// The child folders the walk lists next: those Proton lists in the folder that the engine also holds as folders there,
    /// each at the path Proton's names give it. A folder on one side alone is a candidate itself, and its contents have
    /// nothing on the other side to be compared with.
    /// </summary>
    internal static List<PendingFolder> Descend(PendingFolder folder, IReadOnlyList<NodeInfo<string>> listed, IReadOnlyList<EngineRemoteChild> held)
    {
        var heldFolders = held.Where(child => child.IsDirectory).Select(child => child.Id).ToHashSet(StringComparer.Ordinal);
        return [.. listed
            .Where(child => child.IsDirectory() && heldFolders.Contains(child.Id!))
            .Select(child => new PendingFolder(child.Id!, folder.Id, folder.Path.Length == 0 ? child.Name : $"{folder.Path}/{child.Name}", Tries: 0))];
    }

    /// <summary>
    /// What a failed listing means, from the contract's error code, or from an ended session when the code is null. A
    /// condition of the link, the servers or the session says nothing about the folder, which waits where it is with no try
    /// spent; so does the root's own folder reported gone or not a folder, since the root itself is never a difference. Any
    /// other folder Proton reports gone, or not a folder, is a candidate by its identity, and nothing is inferred from it. A
    /// listing refused as unfaithful, refused at the account's role, or failing otherwise is a gap.
    /// </summary>
    private VerifierStepResult Failed(PendingFolder folder, FileSystemErrorCode? code, bool atRoot, string error)
    {
        switch (code)
        {
            case null:
                return WaitAt(folder, VerifierGapReason.SessionEnded);
            case FileSystemErrorCode.RateLimited:
                return WaitAt(folder, VerifierGapReason.RateLimited);
            case FileSystemErrorCode.NetworkError or FileSystemErrorCode.Offline:
                return WaitAt(folder, VerifierGapReason.NetworkFailure);
            case FileSystemErrorCode.ServerError or FileSystemErrorCode.TimedOut:
                return WaitAt(folder, VerifierGapReason.ServerFailure);
            case FileSystemErrorCode.ObjectNotFound or FileSystemErrorCode.PathNotFound or FileSystemErrorCode.DirectoryNotFound or FileSystemErrorCode.MetadataMismatch when atRoot:
                return WaitAt(folder, VerifierGapReason.RootNotFound);
            case FileSystemErrorCode.ObjectNotFound or FileSystemErrorCode.PathNotFound or FileSystemErrorCode.DirectoryNotFound or FileSystemErrorCode.MetadataMismatch:
                place.Compared(folder, [], [new VerifierCandidate(folder.Id, folder.Parent, VerifierCandidateKind.FolderGone)]);
                return new VerifierStepResult(VerifierStep.Listed, folder.Id);
            case FileSystemErrorCode.IntegrityFailure:
                return GapAt(folder, VerifierGapReason.Unfaithful);
            case FileSystemErrorCode.UnauthorizedAccess:
                return GapAt(folder, VerifierGapReason.Refused);
            default:
                return GapAt(folder, VerifierGapReason.Other, error);
        }
    }

    private VerifierStepResult GapAt(PendingFolder folder, VerifierGapReason reason, string? error = null)
    {
        place.Gap(folder, reason);
        return new VerifierStepResult(VerifierStep.Gap, folder.Id, reason, error);
    }

    private VerifierStepResult WaitAt(PendingFolder folder, VerifierGapReason reason)
    {
        place.Waited(reason);
        return new VerifierStepResult(VerifierStep.Wait, folder.Id, reason);
    }
}
