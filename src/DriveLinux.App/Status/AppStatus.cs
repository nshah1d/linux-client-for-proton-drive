using System.Globalization;
using System.Text.Json.Nodes;

namespace DriveLinux.App.Status;

/// <summary>The app's one display status, as Proton's Windows client names them, plus the service not answering.</summary>
public enum AppDisplayStatus
{
    ServiceUnavailable,
    SignedOut,
    SynchronizationError,
    Offline,
    SynchronizationWarning,
    SynchronizationPaused,
    Synchronizing,
    Synchronized,

    /// <summary>The service answers and the session stands, but no folder is synchronised.</summary>
    NoFolders,

    /// <summary>The service answered in a form this app cannot read, as a service of another version may.</summary>
    AnswerUnreadable,
}

/// <summary>
/// The app's status: what it shows, which root it names when one root decides it, and why; while synchronising, the
/// oldest time a root still working last settled, when every such root reports one.
/// </summary>
public sealed record AppStatus(AppDisplayStatus Display, string? RootPath, string? Reason, DateTimeOffset? LastSettledAt = null)
{
    private static readonly string[] StorageUnproved = ["source_unavailable", "storage_changed", "storage_ambiguous", "unreadable"];

    /// <summary>
    /// Folds every root's status into one, the first rule that applies deciding: no answer, the session ended, a root
    /// signed out, an error, a refusal or size limit, no root at all, every root paused, every root not paused unable to
    /// reach Proton, work under way, failures listed, and only then synchronised. It is never synchronised unless every
    /// root that is not paused says up to date with nothing failing; excluded objects and other coverage never make it a
    /// warning, because they are the person's own choice or are not failures, and each folder and Activity list them.
    /// </summary>
    /// <param name="roots">Every root's status as the service answered, or null when it did not answer.</param>
    /// <param name="session">
    /// The service's session read, which says whether the session stands even when no root runs to report it; null when it
    /// was not answered, and the roots then decide alone.
    /// </param>
    /// <param name="sessionStored">
    /// Whether a session is stored; a service that does not answer and has none is waiting for the first sign-in.
    /// </param>
    public static AppStatus From(JsonArray? roots, JsonObject? session = null, bool sessionStored = true)
    {
        if (roots is null)
        {
            return sessionStored
                ? new AppStatus(AppDisplayStatus.ServiceUnavailable, null, null)
                : new AppStatus(AppDisplayStatus.SignedOut, null, "Nobody has signed in on this computer yet");
        }

        if (Flag(session?["signed_in"]) is false)
        {
            return new AppStatus(AppDisplayStatus.SignedOut, null, TextOf(session!["reason"]));
        }

        // A field of another type than the one expected reads as absent, so an unexpected answer can only make the status
        // less certain: a root whose state cannot be read is never counted up to date.
        var all = roots.OfType<JsonObject>().Select(root => new RootReading(
            State: TextOf(root["state"]) ?? string.Empty,
            Path: TextOf(root["path"]),
            Reason: TextOf(root["reason"]),
            Failing: root["failures"] is JsonArray failures && failures.Count > 0,
            Passing: root["passing_since"] is not null,
            Offline: Flag(root["offline"]) is true,
            LastSettled: Time(root["last_settled_at"]))).ToArray();

        if (all.FirstOrDefault(root => root.State == "signed_out") is { State.Length: > 0 } signedOut)
        {
            return new AppStatus(AppDisplayStatus.SignedOut, signedOut.Path, signedOut.Reason);
        }

        // The remote being unreachable means the remote folder is gone or its share was withdrawn, so it is an error
        // naming its root, not a link that failed.
        if (all.FirstOrDefault(root => root.State is "failed" or "unwatchable" or "remote_unreachable" || StorageUnproved.Contains(root.State)) is { State.Length: > 0 } failed)
        {
            return new AppStatus(AppDisplayStatus.SynchronizationError, failed.Path, failed.Reason);
        }

        if (all.FirstOrDefault(root => root.State is "changes_refused" or "beyond_supported_size") is { State.Length: > 0 } refused)
        {
            return new AppStatus(AppDisplayStatus.SynchronizationWarning, refused.Path, refused.Reason);
        }

        if (all.Length == 0)
        {
            return new AppStatus(AppDisplayStatus.NoFolders, null, null);
        }

        if (all.All(root => root.State == "paused"))
        {
            return new AppStatus(AppDisplayStatus.SynchronizationPaused, null, null);
        }

        // The link to Proton is the account's, so where every root not paused last found Proton out of reach the app is
        // offline, a pass running now included, since a root's state is its latest pass's until the next one ends.
        var active = all.Where(root => root.State != "paused").ToArray();
        if (active.All(root => root.Offline))
        {
            return new AppStatus(AppDisplayStatus.Offline, null, active[0].Reason);
        }

        var working = all.Where(root => root.State is not ("up_to_date" or "paused") || root.Passing).ToArray();
        if (all.Any(root => root.State is "pending" or "starting" || root.Passing))
        {
            return Synchronizing(working);
        }

        if (all.FirstOrDefault(root => root.Failing) is { State.Length: > 0 } failing)
        {
            return new AppStatus(AppDisplayStatus.SynchronizationWarning, failing.Path, null);
        }

        return working.Length == 0 ? new AppStatus(AppDisplayStatus.Synchronized, null, null) : Synchronizing(working);

        // The first root still working that says why names itself, and the oldest last settled time stands for them all,
        // so a root wedged for a day is never hidden behind one that settled a minute ago.
        static AppStatus Synchronizing(RootReading[] working)
        {
            var reasoned = working.FirstOrDefault(root => root.Reason is not null);
            var settled = working.Length > 0 && working.All(root => root.LastSettled is not null) ? working.Min(root => root.LastSettled) : null;
            return new AppStatus(AppDisplayStatus.Synchronizing, reasoned.Path, reasoned.Reason, settled);
        }
    }

    /// <summary>The status for an answer the app could not read, naming what was wrong with it.</summary>
    public static AppStatus Unreadable(string what) => new(AppDisplayStatus.AnswerUnreadable, null, what);

    /// <summary>
    /// When the roots still working last settled, in the person's time zone: the time alone on the day it is now, the
    /// date and time otherwise; null when that is not known, which is every status but synchronising, the only one
    /// <see cref="From"/> gives a time.
    /// </summary>
    public string? LastSynced(TimeProvider time, TimeZoneInfo zone)
    {
        if (LastSettledAt is not { } settled)
        {
            return null;
        }

        var local = TimeZoneInfo.ConvertTime(settled, zone);
        var today = TimeZoneInfo.ConvertTime(time.GetUtcNow(), zone).Date;
        return local.Date == today
            ? $"Last synced {local.ToString("HH:mm", CultureInfo.InvariantCulture)}"
            : $"Last synced {local.ToString("d MMM HH:mm", CultureInfo.InvariantCulture)}";
    }

    /// <summary>One root's status as the fold reads it.</summary>
    private readonly record struct RootReading(string State, string? Path, string? Reason, bool Failing, bool Passing, bool Offline, DateTimeOffset? LastSettled);

    private static string? TextOf(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static bool? Flag(JsonNode? node) => node is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : null;

    private static DateTimeOffset? Time(JsonNode? node) =>
        TextOf(node) is { } text && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) ? at : null;

    /// <summary>The status as the app words it, in Proton's wording.</summary>
    public string Text => Display switch
    {
        AppDisplayStatus.ServiceUnavailable => "Sync service isn't responding",
        AppDisplayStatus.SignedOut => "Signed out",
        AppDisplayStatus.SynchronizationError => "Sync failed",
        AppDisplayStatus.Offline => "Offline",
        AppDisplayStatus.SynchronizationWarning => "Some items couldn't sync",
        AppDisplayStatus.SynchronizationPaused => "Sync paused",
        AppDisplayStatus.Synchronizing => "Syncing",
        AppDisplayStatus.NoFolders => "No folders added",
        AppDisplayStatus.AnswerUnreadable => "Couldn't read sync status",
        _ => "Up to date",
    };

    /// <summary>The drawing beside the status: a tick when synced, arrows while synchronising, and so on.</summary>
    public string IconKey => Display switch
    {
        AppDisplayStatus.Synchronized => "Icon.Status.Synchronized",
        AppDisplayStatus.Synchronizing => "Icon.Status.Synchronizing",
        AppDisplayStatus.SynchronizationPaused => "Icon.Fluent.Pause",
        AppDisplayStatus.SynchronizationWarning => "Icon.Status.Warning",
        AppDisplayStatus.Offline => "Icon.Status.Offline",
        AppDisplayStatus.NoFolders => "Icon.InfoCircle",
        _ => "Icon.Status.Error",
    };

    /// <summary>The colour of the status drawing; the status text itself is always drawn in the text colour.</summary>
    public string BrushKey => Display switch
    {
        AppDisplayStatus.Synchronized => "Brush.Positive",
        AppDisplayStatus.Synchronizing or AppDisplayStatus.SynchronizationPaused or AppDisplayStatus.NoFolders => "Brush.Primary",
        AppDisplayStatus.SynchronizationWarning or AppDisplayStatus.Offline => "Brush.Warning",
        _ => "Brush.Negative",
    };
}
