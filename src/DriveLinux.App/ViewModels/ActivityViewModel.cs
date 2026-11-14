using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DriveLinux.App.Service;
using DriveLinux.App.Status;

namespace DriveLinux.App.ViewModels;

/// <summary>
/// Activity: the app's one status with a pause and a resume for every folder, the items under way and recently
/// finished, the failures listed apart with the conflicts and the recovery area, and reading a folder again from
/// Proton. Every change goes through the socket as the service admits it, and what the service refuses is shown with
/// its own reason.
/// </summary>
public sealed partial class ActivityViewModel(IServiceClient service, IDialogs dialogs, TimeProvider time, TimeZoneInfo zone) : ObservableObject
{
    private List<(int Id, string Folder)> _roots = [];

    [ObservableProperty]
    private string _statusText = "Sync service isn't responding";

    [ObservableProperty]
    private string _statusIconKey = "Icon.Status.Error";

    [ObservableProperty]
    private string _statusBrushKey = "Brush.Negative";

    /// <summary>The pause's end as the Windows client shows it beside the status, or null while it runs or ends on its own.</summary>
    [ObservableProperty]
    private string? _pausedUntil;

    /// <summary>While synchronising, when the folders still working last synced, shown beside the status; otherwise null.</summary>
    [ObservableProperty]
    private string? _lastSynced;

    /// <summary>Why the status is what it is, in the service's own words, beneath the status line; null when nothing says.</summary>
    [ObservableProperty]
    private string? _statusReason;

    [ObservableProperty]
    private bool _everyRootPaused;

    [ObservableProperty]
    private bool _answered;

    [ObservableProperty]
    private bool _hasItems;

    [ObservableProperty]
    private bool _hasIssues;

    [ObservableProperty]
    private bool _hasConflicts;

    [ObservableProperty]
    private bool _hasRecovery;

    [ObservableProperty]
    private bool _hasCoverage;

    /// <summary>Whether anything is listed, so the page's placeholders stand only on an empty page.</summary>
    [ObservableProperty]
    private bool _hasContent;

    [ObservableProperty]
    private bool _showStopped;

    /// <summary>Whether pausing is offered: only while the service answers and some root still runs.</summary>
    [ObservableProperty]
    private bool _showPauseButton;

    [ObservableProperty]
    private bool _showPaused;

    /// <summary>Whether the page says the files are up to date: only on an empty page while the status says so.</summary>
    [ObservableProperty]
    private bool _showIdle;

    /// <summary>Whether the page says nothing is transferring: an empty page while the status is anything but up to date.</summary>
    [ObservableProperty]
    private bool _showQuiet;

    [ObservableProperty]
    private string _issuesHeading = "Sync issues (0)";

    [ObservableProperty]
    private string _conflictsHeading = "Conflicts (0)";

    [ObservableProperty]
    private string _recoveryHeading = "Kept copies (0)";

    [ObservableProperty]
    private string _coverageHeading = "Not synced (0)";

    /// <summary>What the sidebar's Activity entry counts: the failures and the conflicts waiting for a decision.</summary>
    [ObservableProperty]
    private int _attention;

    public ObservableCollection<ActivityItem> Items { get; } = [];

    public ObservableCollection<IssueRow> Issues { get; } = [];

    public ObservableCollection<ConflictRow> Conflicts { get; } = [];

    public ObservableCollection<RecoveryRow> Recovery { get; } = [];

    /// <summary>The items of every folder that are not synchronised, each with why, as the service reports them.</summary>
    public ObservableCollection<CoverageRow> Coverage { get; } = [];

    /// <summary>The items not synchronised, gathered under each reason, as the page lists them.</summary>
    public ObservableCollection<CoverageGroup> CoverageGroups { get; } = [];

    /// <summary>The roots that list failures, each offering to read its folder again from Proton.</summary>
    public ObservableCollection<ReadAgain> Retries { get; } = [];

    /// <summary>The Windows client's pauses, each pausing every folder with its end.</summary>
    public IReadOnlyList<FolderPause> PauseOptions => [.. PauseChoice.All.Select(choice => new FolderPause(choice.Label, new AsyncRelayCommand(() => PauseAsync(choice))))];

    /// <summary>Reads the page's content with the app's status folded from the roots alone.</summary>
    public Task UpdateAsync(JsonArray? roots, CancellationToken cancellationToken) => UpdateAsync(roots, AppStatus.From(roots), cancellationToken);

    /// <summary>
    /// Reads the page's content: the activity of every root, the conflicts, each root's recovery area and the items it does
    /// not synchronise, under the app's one status.
    /// </summary>
    public async Task UpdateAsync(JsonArray? roots, AppStatus status, CancellationToken cancellationToken)
    {
        _roots = roots is null
            ? []
            : [.. roots.OfType<JsonObject>()
                .Where(root => root["root_id"] is not null)
                .Select(root => (Id: root.Identity("root_id") ?? throw AnswerFields.Missing(root, "root_id"), Folder: FolderOf(root.Text("path"))))];
        var folders = _roots.ToDictionary(root => root.Id, root => root.Folder);
        ClearLists();
        Answered = roots is not null;
        ShowStatus(status);
        EveryRootPaused = roots is { Count: > 0 } && roots.OfType<JsonObject>().All(root => root.Text("state") == "paused");
        PausedUntil = EveryRootPaused && roots is { } paused ? EndOfThePause(paused) : null;
        foreach (var (id, folder) in _roots)
        {
            var failed = roots!.OfType<JsonObject>().Single(root => root.Identity("root_id") == id)["failures"] as JsonArray ?? [];
            foreach (var issue in failed.OfType<JsonObject>())
            {
                Issues.Add(new IssueRow(id, folder, issue.Text("path") ?? string.Empty, issue.Text("message") ?? IssueRow.Why(issue.Text("code"))));
            }

            if (failed.OfType<JsonObject>().Any())
            {
                Retries.Add(new ReadAgain(folder, new AsyncRelayCommand(() => ReadAgainAsync(id, folder))));
            }

            var gaps = roots!.OfType<JsonObject>().Single(root => root.Identity("root_id") == id)["coverage"] as JsonArray ?? [];
            foreach (var gap in gaps.OfType<JsonObject>())
            {
                Coverage.Add(new CoverageRow(folder, gap.Text("relative_path") ?? string.Empty, CoverageRow.Why(gap.Text("kind"))));
            }
        }

        // One group for each reason, in the order each reason first appears, so a folder holding many links or temporary
        // files shows one line for them rather than burying everything else beneath them.
        foreach (var group in Coverage.GroupBy(row => row.Text))
        {
            CoverageGroups.Add(new CoverageGroup(group.Key, [.. group]));
        }

        await ReadActivityAsync(folders, cancellationToken).ConfigureAwait(true);
        await ReadConflictsAsync(folders, cancellationToken).ConfigureAwait(true);
        foreach (var (id, _) in _roots)
        {
            await ReadRecoveryAsync(id, folders, cancellationToken).ConfigureAwait(true);
        }

        ShowLists(status);
    }

    /// <summary>
    /// Shows an answer from the service that could not be read: the status and what was wrong with the answer, with
    /// nothing listed and nothing offered, since nothing in that answer can be trusted.
    /// </summary>
    public void ShowUnreadable(AppStatus status)
    {
        _roots = [];
        ClearLists();
        Answered = true;
        ShowStatus(status);
        EveryRootPaused = false;
        PausedUntil = null;
        ShowLists(status);
    }

    private void ClearLists()
    {
        Items.Clear();
        Issues.Clear();
        Conflicts.Clear();
        Recovery.Clear();
        Retries.Clear();
        Coverage.Clear();
        CoverageGroups.Clear();
    }

    /// <summary>The status line: its words, its drawing and colour, when the folders still working last synced, and why.</summary>
    private void ShowStatus(AppStatus status)
    {
        StatusText = status.Text;
        (StatusIconKey, StatusBrushKey) = (status.IconKey, status.BrushKey);
        LastSynced = status.LastSynced(time, zone);
        StatusReason = status.Reason;
    }

    /// <summary>
    /// What the lists hold and which placeholder stands on an empty page. The page says the files are up to date only
    /// while the status does, so a folder still settling never reads as finished beneath its own reason; an answer that
    /// could not be read offers no pause and no placeholder.
    /// </summary>
    private void ShowLists(AppStatus status)
    {
        var unreadable = status.Display == AppDisplayStatus.AnswerUnreadable;
        HasItems = Items.Count > 0;
        HasIssues = Issues.Count > 0;
        HasConflicts = Conflicts.Count > 0;
        HasRecovery = Recovery.Count > 0;
        HasCoverage = Coverage.Count > 0;
        HasContent = HasItems || HasIssues || HasConflicts || HasRecovery || HasCoverage;
        ShowStopped = !Answered;
        ShowPauseButton = Answered && !EveryRootPaused && !unreadable;
        ShowPaused = Answered && !HasContent && EveryRootPaused;
        ShowIdle = Answered && !HasContent && !EveryRootPaused && status.Display is (AppDisplayStatus.Synchronized or AppDisplayStatus.NoFolders);
        ShowQuiet = Answered && !HasContent && !EveryRootPaused && !ShowIdle && !unreadable;
        IssuesHeading = $"Sync issues ({Issues.Count})";
        ConflictsHeading = $"Conflicts ({Conflicts.Count})";
        RecoveryHeading = $"Kept copies ({Recovery.Count})";
        CoverageHeading = $"Not synced ({Coverage.Count})";
        Attention = Issues.Count + Conflicts.Count;
    }

    /// <summary>Pauses every folder until the chosen end, or with no end where the choice is to pause until resumed.</summary>
    public async Task PauseAsync(PauseChoice choice)
    {
        foreach (var (id, _) in _roots)
        {
            var arguments = new JsonObject { ["root_id"] = id };
            if (choice.Until(time.GetLocalNow(), zone) is { } until)
            {
                arguments["until"] = until.ToString("O", CultureInfo.InvariantCulture);
            }

            await service.AdmitAsync(dialogs, "pause", arguments, "Couldn't pause sync").ConfigureAwait(true);
        }
    }

    [RelayCommand]
    private async Task ResumeAsync()
    {
        foreach (var (id, _) in _roots)
        {
            await service.AdmitAsync(dialogs, "resume", new JsonObject { ["root_id"] = id }, "Couldn't resume sync").ConfigureAwait(true);
        }
    }

    /// <summary>Reads one folder in full from Proton again, once the person confirms it.</summary>
    public async Task ReadAgainAsync(int rootId, string folder)
    {
        if (!await dialogs.ConfirmAsync("Check folder again?", [$"Check all files in \"{folder}\" against Proton Drive and sync it again."], "Check again").ConfigureAwait(true))
        {
            return;
        }

        await service.AdmitAsync(dialogs, "reconcile", new JsonObject { ["root_id"] = rootId }, "Couldn't check the folder again").ConfigureAwait(true);
    }

    internal Task ResolveAsync(ConflictRow conflict, string action) =>
        service.AdmitAsync(dialogs, "resolve_conflict", new JsonObject { ["root_id"] = conflict.RootId, ["conflict_id"] = conflict.Id, ["action"] = action }, "Couldn't resolve the conflict");

    /// <summary>Copies a recovery entry's bytes out through the destination the person chose.</summary>
    internal Task ExportAsync(RecoveryRow entry, string destination) =>
        service.AdmitAsync(dialogs, "export_recovery", new JsonObject { ["root_id"] = entry.RootId, ["entry_id"] = entry.EntryId, ["destination"] = destination }, "Couldn't export the kept copy");

    internal Task ExportAsync(ConflictRow conflict, string destination) =>
        service.AdmitAsync(dialogs, "export_recovery", new JsonObject { ["root_id"] = conflict.RootId, ["entry_id"] = EntryOf(conflict.KeptPath), ["destination"] = destination }, "Couldn't export the kept copy");

    /// <summary>Discards a recovery entry for good, once the person confirms it; the version in Proton Drive stays.</summary>
    public async Task DiscardAsync(RecoveryRow entry)
    {
        if (!await dialogs.ConfirmAsync("Discard kept copy?", [$"Permanently delete the kept copy of \"{entry.OriginalPath}\"?", "The version in Proton Drive stays as it is."], "Discard").ConfigureAwait(true))
        {
            return;
        }

        await service.AdmitAsync(dialogs, "discard_recovery", new JsonObject { ["root_id"] = entry.RootId, ["entry_id"] = entry.EntryId, ["original_path"] = entry.OriginalPath }, "Couldn't discard the kept copy").ConfigureAwait(true);
    }

    public async Task DiscardAsync(ConflictRow conflict)
    {
        if (!await dialogs.ConfirmAsync("Discard kept copy?", [$"Permanently delete the kept copy of \"{conflict.OriginalPath}\" and close this conflict?", "The version in Proton Drive stays as it is."], "Discard").ConfigureAwait(true))
        {
            return;
        }

        await service.AdmitAsync(dialogs, "discard_recovery", new JsonObject { ["root_id"] = conflict.RootId, ["entry_id"] = EntryOf(conflict.KeptPath), ["original_path"] = conflict.OriginalPath }, "Couldn't discard the kept copy").ConfigureAwait(true);
    }

    /// <summary>The items under way first, then the most recently finished, as each root's activity read lists them.</summary>
    private async Task ReadActivityAsync(Dictionary<int, string> folders, CancellationToken cancellationToken)
    {
        var answer = await service.SendAsync("activity", null, null, cancellationToken).ConfigureAwait(true);
        if (answer is not { Completed: true, Result: JsonArray roots })
        {
            return;
        }

        var now = time.GetLocalNow();
        foreach (var root in roots.OfType<JsonObject>())
        {
            if (root.Identity("root_id") is not { } id || !folders.TryGetValue(id, out var folder))
            {
                continue;
            }

            foreach (var field in new[] { "in_progress", "recent" })
            {
                if (root[field] is not JsonArray items)
                {
                    continue;
                }

                foreach (var item in items.OfType<JsonObject>())
                {
                    var made = MakeItem(item, folder, now);
                    if (made is { })
                    {
                        Items.Add(made);
                    }
                }
            }
        }
    }

    private async Task ReadConflictsAsync(Dictionary<int, string> folders, CancellationToken cancellationToken)
    {
        var answer = await service.SendAsync("conflicts", null, null, cancellationToken).ConfigureAwait(true);
        if (answer is not { Completed: true, Result: JsonArray conflicts })
        {
            return;
        }

        foreach (var conflict in conflicts.OfType<JsonObject>())
        {
            if (conflict.Identity("root_id") is not { } id || !folders.TryGetValue(id, out var folder))
            {
                continue;
            }

            Conflicts.Add(new ConflictRow(
                conflict.Whole("id") ?? 0,
                id,
                folder,
                conflict.Text("kind") ?? string.Empty,
                conflict.Text("original_path") ?? string.Empty,
                conflict.Text("recovery_path") ?? string.Empty,
                conflict.Text("local_sha1"),
                conflict.Text("remote_sha1"),
                [.. (conflict["actions"] as JsonArray ?? []).Select(action => action.AsText()).OfType<string>()],
                this));
        }
    }

    private async Task ReadRecoveryAsync(int rootId, Dictionary<int, string> folders, CancellationToken cancellationToken)
    {
        var answer = await service.SendAsync("recovery", new JsonObject { ["root_id"] = rootId }, null, cancellationToken).ConfigureAwait(true);
        if (answer is not { Completed: true, Result: JsonArray entries })
        {
            return;
        }

        foreach (var entry in entries.OfType<JsonObject>())
        {
            var manifest = entry["manifest"] as JsonObject;
            var recovered = DateTimeOffset.TryParse(manifest.Text("recovered_at_utc"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var at);
            Recovery.Add(new RecoveryRow(
                entry.Text("id") ?? string.Empty,
                rootId,
                folders[rootId],
                manifest.Text("original_path") ?? string.Empty,
                manifest.Whole("size") is { } size ? Sizes.Format(size) : string.Empty,
                recovered ? at.ToString("d MMM HH:mm", CultureInfo.InvariantCulture) : string.Empty,
                this));
        }
    }

    /// <summary>One item of work as the page lists it: an arrow for its direction, a drawing for where it stands, and the Windows client's columns.</summary>
    private static ActivityItem? MakeItem(JsonObject item, string folder, DateTimeOffset now)
    {
        var path = item.Text("path");
        if (path is null)
        {
            return null;
        }

        var side = item.Text("side") ?? "Local";
        var kind = item.Text("kind") ?? string.Empty;
        var state = item.Text("status") ?? string.Empty;
        var finished = state is not "InProgress";
        var (icon, brush) = state switch
        {
            "Succeeded" => ("Icon.Status.Synchronized", "Brush.Positive"),
            "InProgress" => ("Icon.Status.Synchronizing", "Brush.Primary"),
            "Warning" => ("Icon.Status.Warning", "Brush.Warning"),
            "Failed" => ("Icon.Status.Error", "Brush.Negative"),
            _ => ("Icon.Status.Cancelled", "Brush.SecondaryText"),
        };
        var where = state == "InProgress" && item.Real("progress") is { } progress && progress > 0
            ? $"{Math.Round(progress * 100):0}%" : finished ? Elapsed(item.Text("at"), now) : string.Empty;
        // Proton's engine reports an upload against the remote replica and a download against the local one, and the
        // Windows client draws its arrow up for the remote replica, down for the local.
        return new ActivityItem(
            side == "Remote",
            side == "Remote" ? "Icon.Fluent.ArrowUp" : "Icon.Fluent.ArrowDown",
            icon,
            brush,
            LeafOf(path),
            folder,
            item.Whole("size") is { } size ? Sizes.Format(size) : string.Empty,
            where,
            TypeText(side, kind, state));
    }

    /// <summary>
    /// The words for what an item does or did, as its type's tooltip carries them, by the replica it acts on and where it
    /// stands. Only an item that succeeded reads as done; one that failed, stopped because its file was in use, was skipped
    /// or was cancelled says so.
    /// </summary>
    /// <param name="side">The replica the engine reports the item against: <c>Local</c>, or the remote one.</param>
    /// <param name="kind">The engine's activity type, such as <c>Upload</c>.</param>
    /// <param name="state">The engine's activity status, such as <c>Succeeded</c>.</param>
    internal static string TypeText(string side, string kind, string state)
    {
        if (!Wordings.TryGetValue(kind, out var words))
        {
            return kind;
        }

        var local = side == "Local";
        if (state == "InProgress")
        {
            return local ? words.LocalDoing : words.RemoteDoing;
        }

        if (state == "Succeeded")
        {
            return local ? words.LocalDone : words.RemoteDone;
        }

        return state switch
        {
            "Failed" => $"{words.Noun} failed",
            // The engine reports a warning only when the file was in use, its sharing violation.
            "Warning" => $"{words.Noun} stopped: the file was in use",
            "Skipped" => $"{words.Noun} skipped",
            "Cancelled" => $"{words.Noun} cancelled",
            _ => words.Noun,
        };
    }

    /// <summary>One activity type's words: under way and done on each replica, and the noun an unfinished outcome names.</summary>
    private sealed record Wording(string LocalDoing, string LocalDone, string RemoteDoing, string RemoteDone, string Noun);

    /// <summary>The words of every activity type the engine reports.</summary>
    private static readonly Dictionary<string, Wording> Wordings = new(StringComparer.Ordinal)
    {
        ["Upload"] = new("Uploading to Proton Drive", "Uploaded to Proton Drive", "Uploading to Proton Drive", "Uploaded to Proton Drive", "Upload"),
        ["Download"] = new("Downloading from Proton Drive", "Downloaded from Proton Drive", "Downloading from Proton Drive", "Downloaded from Proton Drive", "Download"),
        ["Create"] = new("Creating", "Created", "Creating on Proton Drive", "Created on Proton Drive", "Create"),
        ["Delete"] = new("Deleting", "Deleted", "Moving to Proton Drive Trash", "Moved to Proton Drive Trash", "Delete"),
        ["Move"] = new("Moving", "Moved", "Moving on Proton Drive", "Moved on Proton Drive", "Move"),
        ["Rename"] = new("Renaming", "Renamed", "Renaming on Proton Drive", "Renamed on Proton Drive", "Rename"),
        ["FetchUpdates"] = new("Checking for updates", "Updates checked", "Checking for updates from Proton Drive", "Updates checked from Proton Drive", "Update check"),
    };

    /// <summary>The Windows client's elapsed words, from a moment ago to days ago.</summary>
    private static string Elapsed(string? at, DateTimeOffset now)
    {
        if (!DateTimeOffset.TryParse(at, CultureInfo.InvariantCulture, DateTimeStyles.None, out var finished))
        {
            return string.Empty;
        }

        var age = now - finished;
        return age < TimeSpan.FromMinutes(1) ? "a moment ago"
            : age < TimeSpan.FromMinutes(2) ? "a minute ago"
            : age < TimeSpan.FromHours(1) ? $"{age.TotalMinutes:0} minutes ago"
            : age < TimeSpan.FromHours(2) ? "an hour ago"
            : age < TimeSpan.FromHours(24) ? $"{age.TotalHours:0} hours ago"
            : age < TimeSpan.FromDays(2) ? "a day ago"
            : $"{age.TotalDays:0} days ago";
    }

    /// <summary>
    /// The earliest end among the paused roots' reasons, in the desktop's zone and the Windows client's "(until …)"
    /// form; null where any root's pause names no time.
    /// </summary>
    private string? EndOfThePause(JsonArray roots)
    {
        const string Prefix = "Paused until ";
        DateTimeOffset? earliest = null;
        foreach (var root in roots.OfType<JsonObject>())
        {
            var reason = root.Text("reason");
            if (reason is null || !reason.StartsWith(Prefix, StringComparison.Ordinal)
                || !DateTimeOffset.TryParse(reason[Prefix.Length..], CultureInfo.InvariantCulture, DateTimeStyles.None, out var until))
            {
                return null;
            }

            earliest = earliest is null || until < earliest ? until : earliest;
        }

        return earliest is { } end ? $"(until {TimeZoneInfo.ConvertTime(end, zone).ToString("d MMM HH:mm", CultureInfo.InvariantCulture)})" : null;
    }

    private static string FolderOf(string? path) => LeafOf(path ?? string.Empty) is { Length: > 0 } leaf ? leaf : path ?? string.Empty;

    private static string LeafOf(string path) => path.Split('/', StringSplitOptions.RemoveEmptyEntries) is [.., { } leaf] ? leaf : path;

    /// <summary>The entry identity in a recovery path of the form area/entries/entry/name, as the service writes it.</summary>
    private static string EntryOf(string recoveryPath) => recoveryPath.Split('/') is [_, _, { } entry, ..] ? entry : string.Empty;
}

/// <summary>One item of the engine's work as Activity lists it: its direction and state as drawings, and the Windows client's columns.</summary>
public sealed record ActivityItem(bool Up, string DirectionIconKey, string IconKey, string BrushKey, string Name, string Folder, string SizeText, string WhereText, string TypeText);

/// <summary>The parts of a path within a folder that a row shows: the item's own name, and where in the folder it is.</summary>
internal static class PathParts
{
    public static string Name(string path) => path.Split('/', StringSplitOptions.RemoveEmptyEntries) is [.., { } leaf] ? leaf : path;

    /// <summary>The folder's name followed by the item's parent within it, so an item at the top of a folder still says where it is.</summary>
    public static string Where(string folder, string path) =>
        path.TrimEnd('/').LastIndexOf('/') is var slash and > 0 ? $"{folder}/{path[..slash]}" : folder;
}

/// <summary>One failing item as status lists it, with the service's own account of why, or its code in words where it gives none.</summary>
public sealed record IssueRow(int RootId, string Folder, string Path, string Text)
{
    public string Name => PathParts.Name(Path);

    public string Where => PathParts.Where(Folder, Path);

    /// <summary>A failure's code in words, for a failure the service reports with no account of its own.</summary>
    public static string Why(string? code) => code switch
    {
        "identity_mismatch" or "metadata_mismatch" => "Changed during sync. It will sync again once the changes settle",
        "path_not_found" or "object_not_found" or "directory_not_found" => "Moved or deleted before it could sync",
        "local_storage_error" => "Couldn't write to this folder",
        "unauthorized_access" => "You don't have permission to make this change in Proton Drive",
        "free_space_exceeded" => "There isn't enough space for this item",
        "network_error" or "timed_out" or "offline" => "Couldn't reach Proton Drive. Sync will try again",
        "server_error" or "rate_limited" => "Proton Drive asked us to wait. Sync will try again later",
        "integrity_failure" => "The transferred file didn't match. Sync will try again",
        null or "" => "Couldn't sync this item",
        _ => $"Couldn't sync this item ({code.Replace('_', ' ')})",
    };
}

/// <summary>The items not synchronised for one reason, counted, as one line the person opens to see them.</summary>
public sealed record CoverageGroup(string Text, IReadOnlyList<CoverageRow> Rows)
{
    public string Heading => $"{Text} ({Rows.Count})";
}

/// <summary>One item a folder does not synchronise: where it is and why, in words.</summary>
public sealed record CoverageRow(string Folder, string Path, string Text)
{
    /// <summary>The item as its row shows it: its folder's name, then its path within the folder.</summary>
    public string Shown => $"{Folder}/{Path}";

    /// <summary>Why an item is not synchronised, for each kind the service reports, and the kind itself for one it does not know.</summary>
    public static string Why(string? kind) => kind switch
    {
        "excluded" => "Excluded by this folder's rules",
        "unsupported_object" => "Links, devices, sockets and pipes can't sync",
        "temporary_name" => "Temporary files from other apps",
        "reserved_name" => "Names reserved by Proton Drive",
        "case_collision" => "Names that differ only in capital letters",
        "invalid_name" => "Names with unsupported characters (invalid UTF-8)",
        "hard_link" => "Hard links (one file with several names)",
        "mount_boundary" => "Another drive is mounted here",
        "unreadable" => "Couldn't read this item",
        null => "Not synced",
        _ => kind,
    };
}

/// <summary>One root's offer to read its folder again from Proton.</summary>
public sealed record ReadAgain(string Folder, IAsyncRelayCommand Command);

/// <summary>
/// One conflict waiting for a decision: both versions by their paths, and the actions the service accepts for it. Export
/// asks the desktop for a destination before it sends.
/// </summary>
public sealed partial class ConflictRow(long id, int rootId, string folder, string kind, string originalPath, string keptPath, string? localSha1, string? remoteSha1, IReadOnlyList<string> actions, ActivityViewModel page)
{
    public long Id { get; } = id;

    public int RootId { get; } = rootId;

    public string Folder { get; } = folder;

    public string OriginalPath { get; } = originalPath;

    public string KeptPath { get; } = keptPath;

    public string Name => PathParts.Name(OriginalPath);

    public string Where => PathParts.Where(Folder, OriginalPath);

    /// <summary>What happened, in a sentence, for each kind of conflict the service records.</summary>
    public string Explanation => kind switch
    {
        "web-deletion" => "Deleted from Proton Drive while this copy had changes. The changed copy was kept under Kept copies",
        "edit-conflict" => "Changed here and in Proton Drive. Both versions were kept",
        "engine-conflict" when KeptPath.Contains("(# Name clash ", StringComparison.Ordinal) => "This name was already taken in Proton Drive. This copy was kept with a new name",
        "engine-conflict" when KeptPath.Contains("(# Delete conflict ", StringComparison.Ordinal) => "Changed here inside a folder deleted from Proton Drive. This copy was kept with a new name at the top of the synced folder",
        _ => "Both versions are kept until you decide",
    };

    /// <summary>Where the competing copy is kept, as the row's second line says it.</summary>
    public string KeptText => $"Kept as {KeptPath}";

    public string? LocalSha1 { get; } = localSha1;

    public string? RemoteSha1 { get; } = remoteSha1;

    /// <summary>The SHA-1 of each version where the service states it, as one line beneath both paths.</summary>
    public string Digests => (LocalSha1, RemoteSha1) switch
    {
        ({ } local, { } remote) => $"This computer SHA-1 {local}, Proton Drive SHA-1 {remote}",
        ({ } local, null) => $"This computer SHA-1 {local}",
        _ => string.Empty,
    };

    public bool OffersRestore { get; } = actions.Contains("resolve_conflict:restore", StringComparer.Ordinal);

    public bool OffersKeepBoth { get; } = actions.Contains("resolve_conflict:keep_both", StringComparer.Ordinal);

    public bool OffersExport { get; } = actions.Contains("export_recovery", StringComparer.Ordinal);

    public bool OffersDiscard { get; } = actions.Contains("discard_recovery", StringComparer.Ordinal);

    // Each command acts on the row it belongs to: the page's lists are emptied while a refresh reads, and an entry's
    // identifier is unique only within its root.
    public IAsyncRelayCommand RestoreCommand => field ??= new AsyncRelayCommand(() => page.ResolveAsync(this, "restore"));

    public IAsyncRelayCommand KeepBothCommand => field ??= new AsyncRelayCommand(() => page.ResolveAsync(this, "keep_both"));

    public IAsyncRelayCommand DiscardCommand => field ??= new AsyncRelayCommand(() => page.DiscardAsync(this));
}

/// <summary>One entry of a root's recovery area: what it holds, how big it is and when it was kept, exported or discarded by its commands.</summary>
public sealed partial class RecoveryRow(string entryId, int rootId, string folder, string originalPath, string sizeText, string recoveredText, ActivityViewModel page)
{
    public string EntryId { get; } = entryId;

    public int RootId { get; } = rootId;

    public string Folder { get; } = folder;

    public string OriginalPath { get; } = originalPath;

    public string Name => PathParts.Name(OriginalPath);

    public string Where => PathParts.Where(Folder, OriginalPath);

    public string SizeText { get; } = sizeText;

    public string RecoveredText { get; } = recoveredText;

    /// <summary>Where it came from, its size and when it was kept, as the row's second line says them.</summary>
    public string DetailText => string.Join(" · ", new[] { Where, SizeText, RecoveredText.Length > 0 ? $"kept {RecoveredText}" : string.Empty }.Where(part => part.Length > 0));

    public IAsyncRelayCommand DiscardCommand => field ??= new AsyncRelayCommand(() => page.DiscardAsync(this));
}
