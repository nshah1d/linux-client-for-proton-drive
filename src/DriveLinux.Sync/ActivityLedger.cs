using System.Collections.Concurrent;
using Proton.Drive.Sdk.Sync.Shared;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Sdk.Sync.Shared.SyncActivity;

namespace DriveLinux.Sync;

/// <summary>An item the engine failed on, as it last reported, with the side it failed against.</summary>
public sealed record ItemFailure(string Path, string Side, FileSystemErrorCode Code, string? Message);

/// <summary>
/// One item of the engine's work as it last reported it: its path, the side it acts on, what it does, where it stands,
/// its size where known, how far it has got as a fraction, and when it was reported.
/// </summary>
public sealed record ItemActivity(string Path, string Side, string Kind, string Status, long? Size, double Progress, DateTimeOffset At);

/// <summary>
/// The engine's per-item activity for one root: the items currently failing, so a failure the engine is retrying with
/// backoff, or cannot get past at all, is visible in status rather than only in a log; and the items under way and the
/// most recently finished, so the app can show what is moving.
/// </summary>
/// <remarks>
/// An item stays listed from its failure until the same item succeeds, or until the engine no longer holds the item at
/// all, as when its file was deleted before it ever synchronised; nothing can retry such an item, so listing it would
/// report a failure for ever. Between attempts the engine reports a failing
/// item as skipped while its retry waits, so neither a skip nor a cancellation clears it. Network errors are also
/// counted, so a run can end once the link to Proton has failed; a timeout is not counted, because a request whose
/// answer was lost times out too and is settled within the run. The remote's refusals at the account's role are counted
/// as well, so a run ends at the first one rather than retrying a change the role will never allow.
/// </remarks>
internal sealed class ActivityLedger(TimeProvider? time = null)
{
    /// <summary>The most finished items kept, newest first, so a root that works for months holds a bounded list.</summary>
    public const int RecentLimit = 100;

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<(Replica Replica, long Id), ItemFailure> _failures = new();
    private readonly ConcurrentDictionary<(Replica Replica, long Id), ItemActivity> _inProgress = new();
    private readonly LinkedList<ItemActivity> _recent = new();
    private readonly Lock _recentGate = new();
    private long _networkFailures;
    private long _remoteRefusals;

    /// <summary>Gets how many item failures so far were a network error.</summary>
    public long NetworkFailures => Interlocked.Read(ref _networkFailures);

    /// <summary>Gets how many item failures so far were the remote refusing a change at the account's role.</summary>
    public long RemoteRefusals => Interlocked.Read(ref _remoteRefusals);

    public IReadOnlyList<ItemFailure> Failures => [.. _failures.Values.OrderBy(failure => failure.Path, StringComparer.Ordinal)];

    /// <summary>Gets the items under way, by path.</summary>
    public IReadOnlyList<ItemActivity> InProgress => [.. _inProgress.Values.OrderBy(item => item.Path, StringComparer.Ordinal)];

    /// <summary>Gets the most recently finished items, newest first, at most <see cref="RecentLimit"/>.</summary>
    public IReadOnlyList<ItemActivity> Recent
    {
        get
        {
            lock (_recentGate)
            {
                return [.. _recent];
            }
        }
    }

    public void Record(SyncActivityItem<long> item)
    {
        var key = (item.Replica, item.Id);
        var path = item.RelativeParentFolderPath.Length == 0 ? item.Name : $"{item.RelativeParentFolderPath}/{item.Name}";
        var activity = new ItemActivity(
            path,
            item.Replica.ToString(),
            item.ActivityType.ToString(),
            item.Status.ToString(),
            item.Size,
            item.Progress.Maximum > 0 ? Math.Clamp(item.Progress.Ratio, 0, 1) : 0,
            _time.GetUtcNow());
        if (item.Status == SyncActivityItemStatus.InProgress)
        {
            if (path.Length > 0)
            {
                _inProgress[key] = activity;
            }
        }
        else
        {
            _inProgress.TryRemove(key, out _);

            // Only work that ended with a result is listed as finished. The engine reports an item it passes over, such as
            // a file written too recently to upload yet, as skipped at every pass until it acts on it, and an item it
            // abandons as cancelled; listed, they would push every finished item out of the list.
            if (path.Length > 0 && item.Status is SyncActivityItemStatus.Succeeded or SyncActivityItemStatus.Warning or SyncActivityItemStatus.Failed)
            {
                lock (_recentGate)
                {
                    _recent.AddFirst(activity);
                    if (_recent.Count > RecentLimit)
                    {
                        _recent.RemoveLast();
                    }
                }
            }
        }

        switch (item.Status)
        {
            case SyncActivityItemStatus.Failed:
                _failures[key] = new ItemFailure(path, item.Replica.ToString(), item.ErrorCode, item.ErrorMessage);
                if (item.ErrorCode is FileSystemErrorCode.NetworkError)
                {
                    Interlocked.Increment(ref _networkFailures);
                }

                if (item.ErrorCode is FileSystemErrorCode.UnauthorizedAccess && item.Replica == Replica.Remote)
                {
                    Interlocked.Increment(ref _remoteRefusals);
                }

                break;

            case SyncActivityItemStatus.Succeeded:
                _failures.TryRemove(key, out _);
                break;
        }
    }

    /// <summary>Drops the failures, and the items under way, of items the engine no longer holds in any of its trees.</summary>
    public void ForgetUnheld(Func<long, bool> engineHolds)
    {
        foreach (var key in _failures.Keys.Where(key => !engineHolds(key.Id)).ToArray())
        {
            _failures.TryRemove(key, out _);
        }

        foreach (var key in _inProgress.Keys.Where(key => !engineHolds(key.Id)).ToArray())
        {
            _inProgress.TryRemove(key, out _);
        }
    }
}
