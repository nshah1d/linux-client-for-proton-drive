using System.Text.Json.Nodes;
using DriveLinux.App.Service;
using DriveLinux.App.ViewModels;
using Xunit;

namespace DriveLinux.App.Tests;

/// <summary>
/// Shared with me and the reads the window makes of Proton: the shares read into the page when it is shown, a usable
/// share synced through My computer's add step with the share already chosen, and the account read at its own interval,
/// never on the status cadence.
/// </summary>
public sealed class SharedWithMeTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>Usable and unusable shares are listed with the service's reason; a refusal or no share has its own state.</summary>
    [Fact]
    public async Task TheSharesAreReadIntoThePage()
    {
        var page = new SharedWithMeViewModel(new Recording(), (_, _) => Task.CompletedTask);

        await page.RefreshAsync(Cancel);

        Assert.Equal([("Team", true, (string?)null), ("Old", false, "This folder is in Trash")], page.Shares.Select(share => (share.Name, share.Usable, share.Reason)));
        Assert.Equal((true, false, (string?)null), (page.HasShares, page.IsEmpty, page.Failure));

        var refused = new SharedWithMeViewModel(new Recording { Shares = null }, (_, _) => Task.CompletedTask);
        await refused.RefreshAsync(Cancel);
        Assert.Equal((false, false, "The shares could not be read from Proton: unreachable"), (refused.HasShares, refused.IsEmpty, refused.Failure));

        var none = new SharedWithMeViewModel(new Recording { Shares = [] }, (_, _) => Task.CompletedTask);
        await none.RefreshAsync(Cancel);
        Assert.Equal((false, true, (string?)null), (none.HasShares, none.IsEmpty, none.Failure));
    }

    /// <summary>Only a usable share starts the add step, with the local folder and the share's name.</summary>
    [Fact]
    public async Task OnlyAUsableShareIsSynced()
    {
        var started = new List<(string, string)>();
        var page = new SharedWithMeViewModel(new Recording(), (path, name) =>
        {
            started.Add((path, name));
            return Task.CompletedTask;
        });

        await page.SyncAsync(new SharedChoice("Team", true, null), "/home/user/Team");
        await page.SyncAsync(new SharedChoice("Old", false, "This folder is in Trash"), "/home/user/Old");

        Assert.Equal([("/home/user/Team", "Team")], started);
    }

    /// <summary>
    /// Showing Shared with me reads the shares, and syncing one moves to My computer with the add step open on that
    /// share, the local folder the person chose and the share already selected.
    /// </summary>
    [Fact]
    public async Task SyncingAShareOpensMyComputersAddStepWithTheShareChosen()
    {
        var service = new Recording();
        var model = new MainViewModel(service, new RecordingDesktop(), new Clock(), TimeZoneInfo.Utc);

        model.Navigation.Single(item => item.Page == AppPage.SharedWithMe).IsSelected = true;
        Assert.Same(model.SharedWithMe, model.CurrentPage);
        Assert.Contains("shares", service.Sent);
        await model.SharedWithMe.RefreshAsync(Cancel);

        await model.SharedWithMe.SyncAsync(model.SharedWithMe.Shares[0], "/home/user/Team");

        Assert.Same(model.MyComputer, model.CurrentPage);
        var adding = model.MyComputer.Adding!;
        Assert.Equal(("/home/user/Team", true, "Team"), (adding.LocalPath, adding.UseShare, adding.Share?.Name));
    }

    /// <summary>
    /// The account is read at the first answer, not again within its interval however often status is read, again once
    /// the interval has passed, and afresh as soon as the service answers after it stopped.
    /// </summary>
    [Fact]
    public async Task TheAccountIsReadAtItsOwnIntervalNotOnTheStatusCadence()
    {
        var service = new Recording();
        var clock = new Clock();
        var model = new MainViewModel(service, new RecordingDesktop(), clock, TimeZoneInfo.Utc);

        await model.RefreshAsync(Cancel);
        clock.Advance(TimeSpan.FromSeconds(5));
        await model.RefreshAsync(Cancel);
        clock.Advance(MainViewModel.AccountInterval - TimeSpan.FromSeconds(10));
        await model.RefreshAsync(Cancel);
        Assert.Equal(1, service.Sent.Count(operation => operation == "account"));
        Assert.Equal("200 GB of 500 GB used", model.StorageText);

        clock.Advance(TimeSpan.FromSeconds(10));
        await model.RefreshAsync(Cancel);
        Assert.Equal(2, service.Sent.Count(operation => operation == "account"));

        service.Down = true;
        await model.RefreshAsync(Cancel);
        Assert.Equal("Storage info unavailable", model.StorageText);
        service.Down = false;
        await model.RefreshAsync(Cancel);
        Assert.Equal(3, service.Sent.Count(operation => operation == "account"));
    }

    /// <summary>
    /// A service answering one up-to-date root, the account and two shares, recording every operation it answers; while it
    /// is down it answers nothing and records nothing.
    /// </summary>
    private sealed class Recording : IServiceClient
    {
        public List<string> Sent { get; } = [];

        public bool Down { get; set; }

        public JsonArray? Shares { get; init; } = new(
            new JsonObject { ["name"] = "Team", ["usable"] = true, ["reason"] = null },
            new JsonObject { ["name"] = "Old", ["usable"] = false, ["reason"] = "This folder is in Trash" });

        public Task<ServiceAnswer?> SendAsync(string operation, JsonObject? arguments, string? idempotencyKey, CancellationToken cancellationToken)
        {
            if (Down)
            {
                return Task.FromResult<ServiceAnswer?>(null);
            }

            Sent.Add(operation);
            return Task.FromResult<ServiceAnswer?>(operation switch
            {
                "status" => new ServiceAnswer("completed", new JsonArray(new JsonObject { ["root_id"] = 1, ["path"] = "/home/user/Documents", ["state"] = "up_to_date", ["failures"] = new JsonArray() }), null, null),
                "account" => new ServiceAnswer("completed", new JsonObject { ["address"] = "person@example.invalid", ["used_bytes"] = 214_748_364_800L, ["max_bytes"] = 536_870_912_000L }, null, null),
                "shares" when Shares is { } shares => new ServiceAnswer("completed", shares.DeepClone(), null, null),
                "shares" => new ServiceAnswer("refused", null, "remote_unavailable", "The shares could not be read from Proton: unreachable"),
                _ => new ServiceAnswer("completed", new JsonArray(), null, null),
            });
        }
    }

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 10, 21, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
