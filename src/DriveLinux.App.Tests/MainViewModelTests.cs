using System.Text.Json.Nodes;
using DriveLinux.App.Service;
using DriveLinux.App.Status;
using DriveLinux.App.ViewModels;
using Xunit;

namespace DriveLinux.App.Tests;

/// <summary>The main window's state: the page area holds My computer only while that page is chosen, and a dialog that
/// arrives over another answers the first as cancelled.</summary>
public sealed class MainViewModelTests
{
    /// <summary>The page area holds the page that is selected: Activity when the app opens, My computer only on that page.</summary>
    [Fact]
    public void ThePageAreaHoldsThePageThatIsSelected()
    {
        var model = new MainViewModel(new NoService());
        var activity = model.Navigation.Single(item => item.Page == AppPage.Activity);
        var myComputer = model.Navigation.Single(item => item.Page == AppPage.MyComputer);

        Assert.Same(model.Activity, model.CurrentPage);
        myComputer.IsSelected = true;
        Assert.Same(model.MyComputer, model.CurrentPage);
        activity.IsSelected = false;
        Assert.Same(model.MyComputer, model.CurrentPage);
        activity.IsSelected = true;
        Assert.Same(model.Activity, model.CurrentPage);
        Assert.Single(model.Navigation, item => item.IsSelected);
    }

    /// <summary>A second dialog answers the first as cancelled, and when it is answered the window holds no dialog.</summary>
    [Fact]
    public async Task ASecondDialogDismissesTheFirstAsCancelled()
    {
        var model = new MainViewModel(new NoService());

        var first = model.ConfirmAsync("Remove folder?", ["One line."], "Remove folder");
        var firstDialog = model.Dialog;
        var second = model.InformAsync("Sync service", ["Another line."]);

        Assert.NotNull(firstDialog);
        Assert.NotSame(firstDialog, model.Dialog);
        Assert.False(await first);

        model.Dialog!.DismissCommand.Execute(null);
        await second;
        Assert.Null(model.Dialog);
    }

    /// <summary>
    /// An answer the app cannot read, a root whose fields have other types than the service writes, leaves the refresh
    /// that read it finished and the status saying the answer cannot be read, rather than ending the app at every tick.
    /// </summary>
    [Fact]
    public async Task AnAnswerOfTheWrongShapeIsShownRatherThanEndingTheRefresh()
    {
        var model = new MainViewModel(new WrongShape());

        await model.RefreshAsync(CancellationToken.None);
        await model.RefreshAsync(CancellationToken.None);

        Assert.Equal(AppDisplayStatus.AnswerUnreadable, model.Status.Display);
        Assert.False(model.Account.SignedIn);
        Assert.Equal("Couldn't read sync status", model.Status.Text);
    }

    /// <summary>
    /// Activity says what the sidebar says of an answer the app cannot read, with what was wrong beneath it, and lists and
    /// offers nothing: neither the status from before the answer nor a pause or placeholder drawn from it.
    /// </summary>
    [Fact]
    public async Task AnUnreadableAnswerReachesActivity()
    {
        var model = new MainViewModel(new WrongShape());

        await model.RefreshAsync(CancellationToken.None);

        Assert.Equal("Couldn't read sync status", model.Activity.StatusText);
        Assert.NotNull(model.Activity.StatusReason);
        Assert.Equal((false, false, false, false, false, false), (model.Activity.ShowStopped, model.Activity.ShowPauseButton, model.Activity.ShowPaused,
            model.Activity.ShowIdle, model.Activity.ShowQuiet, model.Activity.HasContent));
    }

    /// <summary>
    /// The diagnostic of an answer the app cannot read names the answer, the field and what it held, so it says where the
    /// app and the service disagree rather than repeating a reader's own words.
    /// </summary>
    [Fact]
    public async Task AnUnreadableAnswerNamesItsAnswerAndField()
    {
        var model = new MainViewModel(new WrongShape());

        await model.RefreshAsync(CancellationToken.None);

        Assert.Equal("Couldn't read sync status: $.status[0].root_id contains text; expected a whole number", model.Status.Reason);
        Assert.Equal(model.Status.Reason, model.Activity.StatusReason);
    }

    /// <summary>
    /// A page read when it is shown keeps the status refresh's boundary: an answer it cannot read is shown with the field it
    /// failed on, on the page where it has a failure line and as the app's status, never left in an unobserved task.
    /// </summary>
    [Fact]
    public void AnUnreadablePageAnswerIsShownWithItsField()
    {
        var model = new MainViewModel(new WrongShares());

        model.Navigation.Single(item => item.Page == AppPage.SharedWithMe).IsSelected = true;

        Assert.Equal("Couldn't read sync status: $.shares[0].name contains a number; expected text", model.SharedWithMe.Failure);
        Assert.Equal(AppDisplayStatus.AnswerUnreadable, model.Status.Display);
        Assert.Equal(model.SharedWithMe.Failure, model.Status.Reason);
    }

    private sealed class WrongShares : IServiceClient
    {
        public Task<ServiceAnswer?> SendAsync(string operation, JsonObject? arguments, string? idempotencyKey, CancellationToken cancellationToken) =>
            Task.FromResult<ServiceAnswer?>(operation == "shares" ? new("completed", new JsonArray(new JsonObject { ["name"] = 42 }), null, null) : null);
    }

    private sealed class WrongShape : IServiceClient
    {
        public Task<ServiceAnswer?> SendAsync(string operation, JsonObject? arguments, string? idempotencyKey, CancellationToken cancellationToken) =>
            Task.FromResult<ServiceAnswer?>(operation switch
            {
                "status" => new("completed", new JsonArray(new JsonObject { ["root_id"] = "one", ["state"] = 5, ["path"] = new JsonArray("x"), ["failures"] = new JsonObject() }), null, null),
                "session" => new("completed", new JsonObject { ["signed_in"] = true }, null, null),
                _ => null,
            });
    }

    private sealed class NoService : IServiceClient
    {
        public Task<ServiceAnswer?> SendAsync(string operation, JsonObject? arguments, string? idempotencyKey, CancellationToken cancellationToken) =>
            Task.FromResult<ServiceAnswer?>(null);
    }
}
