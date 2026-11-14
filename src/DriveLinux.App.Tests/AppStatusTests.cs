using System.Text.Json.Nodes;
using DriveLinux.App.Status;
using Xunit;

namespace DriveLinux.App.Tests;

/// <summary>The app's one status follows every root's own, and never claims synced when a root does not.</summary>
public sealed class AppStatusTests
{
    [Fact]
    public void NoAnswerIsTheServiceNotRunning() => Assert.Equal(AppDisplayStatus.ServiceUnavailable, AppStatus.From(null).Display);

    /// <summary>No answer with no session stored is a computer waiting for its first sign-in, so it reads as signed out with the reason, never as a failing service.</summary>
    [Fact]
    public void NoAnswerWithNoSessionStoredIsWaitingForTheFirstSignIn()
    {
        var status = AppStatus.From(null, sessionStored: false);

        Assert.Equal(AppDisplayStatus.SignedOut, status.Display);
        Assert.Equal("Nobody has signed in on this computer yet", status.Reason);
    }

    [Theory]
    [InlineData("signed_out", AppDisplayStatus.SignedOut)]
    [InlineData("failed", AppDisplayStatus.SynchronizationError)]
    [InlineData("unwatchable", AppDisplayStatus.SynchronizationError)]
    [InlineData("source_unavailable", AppDisplayStatus.SynchronizationError)]
    [InlineData("storage_changed", AppDisplayStatus.SynchronizationError)]
    [InlineData("storage_ambiguous", AppDisplayStatus.SynchronizationError)]
    [InlineData("unreadable", AppDisplayStatus.SynchronizationError)]
    [InlineData("remote_unreachable", AppDisplayStatus.SynchronizationError)]
    [InlineData("changes_refused", AppDisplayStatus.SynchronizationWarning)]
    [InlineData("beyond_supported_size", AppDisplayStatus.SynchronizationWarning)]
    [InlineData("pending", AppDisplayStatus.Synchronizing)]
    [InlineData("paused", AppDisplayStatus.SynchronizationPaused)]
    [InlineData("up_to_date", AppDisplayStatus.Synchronized)]
    public void EachRootStateHasItsStatus(string state, AppDisplayStatus expected)
    {
        var status = AppStatus.From([Root(state, "/home/a")]);

        Assert.Equal(expected, status.Display);
    }

    /// <summary>The most serious root decides, and names itself; an unreachable remote is an error like any other.</summary>
    [Fact]
    public void TheMostSeriousRootDecides()
    {
        var status = AppStatus.From([Root("up_to_date", "/home/a"), Root("remote_unreachable", "/home/b"), Root("failed", "/home/c")]);

        Assert.Equal((AppDisplayStatus.SynchronizationError, "/home/b"), (status.Display, status.RootPath));
    }

    /// <summary>A root up to date but with failures listed is a warning, never synced.</summary>
    [Fact]
    public void FailuresAreNeverSynced()
    {
        var root = Root("up_to_date", "/home/a");
        root["failures"] = new JsonArray(new JsonObject { ["path"] = "x.txt" });

        Assert.Equal(AppDisplayStatus.SynchronizationWarning, AppStatus.From([root]).Display);
    }

    /// <summary>A pass under way is synchronising even while the last pass's state says up to date.</summary>
    [Fact]
    public void APassUnderWayIsSynchronising()
    {
        var root = Root("up_to_date", "/home/a");
        root["passing_since"] = "2026-10-21T00:00:00+00:00";

        Assert.Equal(AppDisplayStatus.Synchronizing, AppStatus.From([root]).Display);
    }

    /// <summary>Excluded objects and other coverage never make the status a warning.</summary>
    [Fact]
    public void CoverageIsNotAWarning()
    {
        var root = Root("up_to_date", "/home/a");
        root["coverage"] = new JsonArray(new JsonObject { ["relative_path"] = "build", ["kind"] = "excluded" });

        Assert.Equal(AppDisplayStatus.Synchronized, AppStatus.From([root]).Display);
    }

    /// <summary>Only every root paused is paused; one paused beside one up to date is synced.</summary>
    [Fact]
    public void SomeRootsPausedIsNotPaused() =>
        Assert.Equal(AppDisplayStatus.Synchronized, AppStatus.From([Root("paused", "/home/a"), Root("up_to_date", "/home/b")]).Display);

    /// <summary>
    /// Every root not paused that last found Proton out of reach makes the app offline, with the first one's reason, while
    /// a pass runs again as well; beside a root whose latest pass did not, the app is still syncing.
    /// </summary>
    [Fact]
    public void EveryRootNotPausedFindingProtonOutOfReachIsOffline()
    {
        static JsonObject Unreached(string path)
        {
            var root = Root("pending", path);
            root["offline"] = true;
            root["reason"] = "Couldn't reach Proton Drive. Nothing was synced. Sync will try again: no route to host";
            return root;
        }

        var passing = Unreached("/home/b");
        passing["passing_since"] = "2026-11-12T03:00:00Z";

        var offline = AppStatus.From([Unreached("/home/a"), passing, Root("paused", "/home/c")]);
        var mixed = AppStatus.From([Unreached("/home/a"), Root("pending", "/home/b")]);

        Assert.Equal((AppDisplayStatus.Offline, "Offline"), (offline.Display, offline.Text));
        Assert.StartsWith("Couldn't reach Proton Drive", offline.Reason, StringComparison.Ordinal);
        Assert.Equal(AppDisplayStatus.Synchronizing, mixed.Display);
    }

    /// <summary>
    /// No folder is a state of its own, never synced; a session read answered as ended is signed out with its reason,
    /// whatever the roots say and when there are none; a session read not answered leaves the roots to decide.
    /// </summary>
    [Fact]
    public void NoFoldersAndAnEndedSessionAreTheirOwnStates()
    {
        var ended = new JsonObject { ["signed_in"] = false, ["reason"] = "Signed out on this computer. Sign in again to sync" };
        var standing = new JsonObject { ["signed_in"] = true, ["reason"] = null };

        var none = AppStatus.From([], standing);
        var endedWithNone = AppStatus.From([], ended);
        var endedWithRoots = AppStatus.From([Root("up_to_date", "/home/a")], ended);

        Assert.Equal((AppDisplayStatus.NoFolders, "No folders added"), (none.Display, none.Text));
        Assert.Equal((AppDisplayStatus.SignedOut, ended["reason"]!.GetValue<string>()), (endedWithNone.Display, endedWithNone.Reason));
        Assert.Equal(AppDisplayStatus.SignedOut, endedWithRoots.Display);
        Assert.Equal(AppDisplayStatus.Synchronized, AppStatus.From([Root("up_to_date", "/home/a")], null).Display);
    }

    /// <summary>
    /// Synchronising names the first root still working that says why, and the oldest time a root still working last
    /// settled, so one wedged for a day is never hidden behind one that settled a minute ago; with any such root that has
    /// not reported a time, none is claimed.
    /// </summary>
    [Fact]
    public void SynchronisingSaysWhyAndWhenTheFoldersStillWorkingLastSettled()
    {
        var settledLong = Root("pending", "/home/a");
        settledLong["last_settled_at"] = "2026-11-01T11:11:00+00:00";
        settledLong["reason"] = "The pass used all 40 engine passes it is given before the root settled; the next pass continues";
        var settledRecently = Root("pending", "/home/b");
        settledRecently["last_settled_at"] = "2026-11-02T04:10:00+00:00";
        var done = Root("up_to_date", "/home/c");
        done["last_settled_at"] = "2026-10-01T00:00:00+00:00";

        var status = AppStatus.From([settledRecently, settledLong, done]);

        Assert.Equal((AppDisplayStatus.Synchronizing, "/home/a"), (status.Display, status.RootPath));
        Assert.StartsWith("The pass used all 40 engine passes", status.Reason, StringComparison.Ordinal);
        Assert.Equal(DateTimeOffset.Parse("2026-11-01T11:11:00+00:00", System.Globalization.CultureInfo.InvariantCulture), status.LastSettledAt);
        Assert.Null(AppStatus.From([settledLong.DeepClone(), Root("pending", "/home/d")]).LastSettledAt);
    }

    /// <summary>The last settled time reads as the time alone on the day it is now and with its date otherwise, in the person's zone.</summary>
    [Fact]
    public void TheLastSettledTimeReadsInThePersonsZone()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("Plus4", TimeSpan.FromHours(4), "Plus4", "Plus4");
        var now = new FixedTime(DateTimeOffset.Parse("2026-11-02T04:30:00+00:00", System.Globalization.CultureInfo.InvariantCulture));
        var today = new AppStatus(AppDisplayStatus.Synchronizing, null, null, DateTimeOffset.Parse("2026-11-02T04:10:00+00:00", System.Globalization.CultureInfo.InvariantCulture));
        var earlier = today with { LastSettledAt = DateTimeOffset.Parse("2026-10-31T11:11:00+00:00", System.Globalization.CultureInfo.InvariantCulture) };

        Assert.Equal("Last synced 08:10", today.LastSynced(now, zone));
        Assert.Equal("Last synced 31 Oct 15:11", earlier.LastSynced(now, zone));
        Assert.Null((today with { LastSettledAt = null }).LastSynced(now, zone));
    }

    /// <summary>The drawing and colour each status is shown with, in the sidebar and on Activity alike.</summary>
    [Theory]
    [InlineData(AppDisplayStatus.Synchronized, "Icon.Status.Synchronized", "Brush.Positive")]
    [InlineData(AppDisplayStatus.Synchronizing, "Icon.Status.Synchronizing", "Brush.Primary")]
    [InlineData(AppDisplayStatus.SynchronizationPaused, "Icon.Fluent.Pause", "Brush.Primary")]
    [InlineData(AppDisplayStatus.NoFolders, "Icon.InfoCircle", "Brush.Primary")]
    [InlineData(AppDisplayStatus.SynchronizationWarning, "Icon.Status.Warning", "Brush.Warning")]
    [InlineData(AppDisplayStatus.Offline, "Icon.Status.Offline", "Brush.Warning")]
    [InlineData(AppDisplayStatus.SynchronizationError, "Icon.Status.Error", "Brush.Negative")]
    [InlineData(AppDisplayStatus.SignedOut, "Icon.Status.Error", "Brush.Negative")]
    [InlineData(AppDisplayStatus.ServiceUnavailable, "Icon.Status.Error", "Brush.Negative")]
    [InlineData(AppDisplayStatus.AnswerUnreadable, "Icon.Status.Error", "Brush.Negative")]
    public void EachStatusHasItsDrawingAndColour(AppDisplayStatus display, string icon, string brush)
    {
        var status = new AppStatus(display, null, null);

        Assert.Equal((icon, brush), (status.IconKey, status.BrushKey));
    }

    /// <summary>
    /// A field of another type than expected reads as absent, so an unexpected answer only makes the status less certain:
    /// a root whose state is not text is never synced, and a session flag that is not a boolean is not a sign-out.
    /// </summary>
    [Fact]
    public void AFieldOfTheWrongTypeNeverMakesARootSynced()
    {
        var root = Root("up_to_date", "/home/a");
        root["state"] = 1;
        root["reason"] = new JsonObject();
        root["last_settled_at"] = 12;

        var status = AppStatus.From([root], new JsonObject { ["signed_in"] = "no" });

        Assert.Equal(AppDisplayStatus.Synchronizing, status.Display);
        Assert.Null(status.Reason);
        Assert.Null(status.LastSettledAt);
    }

    private static JsonObject Root(string state, string path) => new() { ["root_id"] = 1, ["path"] = path, ["state"] = state, ["failures"] = new JsonArray() };

    private sealed class FixedTime(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
