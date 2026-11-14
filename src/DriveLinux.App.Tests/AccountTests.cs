using System.Text.Json.Nodes;
using DriveLinux.App.Service;
using DriveLinux.App.Status;
using DriveLinux.App.ViewModels;
using Xunit;

namespace DriveLinux.App.Tests;

/// <summary>
/// Account over recording stand-ins: the account read mapped into the page, sign in running the launcher's sign-in
/// exactly, sign out asked first and sent with a key or not at all, a refusal shown, both actions offered in their
/// own states, each web page opening its exact address, and the page wired as Settings and About are.
/// </summary>
public sealed class AccountTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>A completed account answer gives the name, the address and the used-space line; anything else reads as unknown.</summary>
    [Fact]
    public async Task TheAccountReadIsMappedIntoThePage()
    {
        var page = new AccountViewModel(new Service(Completed()), new Dialogs(), new RecordingDesktop()) { SignedIn = true };

        await page.RefreshAsync(Cancel);

        Assert.Equal(("Test Person", "person@example.invalid", "200 GB of 500 GB used"), (page.DisplayName, page.Address, page.StorageText));

        foreach (var answer in new ServiceAnswer?[] { new("completed", new JsonObject(), null, null), new("refused", null, "unreachable", "Proton could not be reached"), null })
        {
            var unknown = new AccountViewModel(new Service(answer), new Dialogs(), new RecordingDesktop()) { SignedIn = true };
            await unknown.RefreshAsync(Cancel);
            Assert.Equal(("Name unavailable", (string?)null, (string?)null), (unknown.DisplayName, unknown.Address, unknown.StorageText));
        }

        var signedOutService = new Service(Completed());
        var signedOut = new AccountViewModel(signedOutService, new Dialogs(), new RecordingDesktop());
        await signedOut.RefreshAsync(Cancel);
        Assert.Equal(("Name unavailable", (string?)null, (string?)null), (signedOut.DisplayName, signedOut.Address, signedOut.StorageText));
        Assert.DoesNotContain(signedOutService.Sent, sent => sent.Operation == "account");
    }

    /// <summary>Sign in opens the desktop's terminal on the installed launcher's sign-in, held open for its result.</summary>
    [Fact]
    public void SignInRunsTheLaunchersSignInInATerminal()
    {
        var desktop = new RecordingDesktop();
        var page = new AccountViewModel(new Service(Completed()), new Dialogs(), desktop);

        page.SignInCommand.Execute(null);

        Assert.Equal(ServiceClient.InstalledLauncher, desktop.Terminal);
        Assert.Equal<IReadOnlyList<string>>(["sign-in", "--hold"], desktop.TerminalArguments!);
    }

    /// <summary>Sign out asks first: confirmed it sends sign_out under a key, cancelled it sends nothing.</summary>
    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task SignOutAsksFirstAndSendsWithAKeyOnlyWhenConfirmed(bool confirmed, int sends)
    {
        var service = new Service(Completed());
        var dialogs = new Dialogs(confirmed);
        var page = new AccountViewModel(service, dialogs, new RecordingDesktop()) { SignedIn = true };

        await page.SignOutCommand.ExecuteAsync(null);

        Assert.Equal(sends, service.Sent.Count(sent => sent.Operation == "sign_out"));
        var question = Assert.Single(dialogs.Shown);
        Assert.Equal(("Sign out?", "Sign out"), (question.Title, question.Confirm));
        if (sends == 1)
        {
            Assert.NotNull(service.Sent.Single(sent => sent.Operation == "sign_out").Key);
        }
    }

    /// <summary>A sign out the service refuses is shown with the service's own words.</summary>
    [Fact]
    public async Task ARefusedSignOutIsShownWithTheServicesReason()
    {
        var refused = new Service(Completed(), refusedSignOut: true);
        var dialogs = new Dialogs(answer: true);
        var page = new AccountViewModel(refused, dialogs, new RecordingDesktop()) { SignedIn = true };

        await page.SignOutCommand.ExecuteAsync(null);

        Assert.Equal(2, dialogs.Shown.Count);
        var shown = dialogs.Shown.Last();
        Assert.Equal(("Couldn't sign out", "The session is still held"), (shown.Title, shown.Lines[0]));
    }

    /// <summary>Sign out is offered only while signed in: neither a signed-out status nor a silent service is signed in.</summary>
    [Theory]
    [InlineData(AppDisplayStatus.Synchronized, true)]
    [InlineData(AppDisplayStatus.Synchronizing, true)]
    [InlineData(AppDisplayStatus.SignedOut, false)]
    [InlineData(AppDisplayStatus.ServiceUnavailable, false)]
    public void SignInAndSignOutFollowTheService(AppDisplayStatus display, bool signedIn)
    {
        var page = new AccountViewModel(new Service(Completed()), new Dialogs(), new RecordingDesktop());

        page.Update(new AppStatus(display, null, null));

        Assert.Equal(signedIn, page.SignedIn);
        Assert.Equal(signedIn, page.SignOutCommand.CanExecute(null));
    }

    /// <summary>Every web page opens the exact address the view model holds, as the Windows client's configuration names them.</summary>
    [Fact]
    public void EveryWebPageOpensItsExactAddress()
    {
        var desktop = new RecordingDesktop();
        var page = new AccountViewModel(new Service(Completed()), new Dialogs(), desktop);

        page.ManageAccountCommand.Execute(null);
        page.SeePlansCommand.Execute(null);
        page.ChangePasswordCommand.Execute(null);
        page.ManageSessionsCommand.Execute(null);

        Assert.Equal(
        [
            AccountViewModel.ManageAccountPage,
            AccountViewModel.PlansPage,
            AccountViewModel.ChangePasswordPage,
            AccountViewModel.SessionsPage,
        ], desktop.Addresses);
    }

    /// <summary>The page is wired as Settings and About are: held by the main model, drawn for its page, read when shown while signed in, and updated by each refresh.</summary>
    [Fact]
    public async Task ThePageIsWiredAsSettingsAndAboutAre()
    {
        var service = new Service(Completed()) { Roots = Roots("up_to_date") };
        var model = new MainViewModel(service);
        await model.RefreshAsync(Cancel);
        Assert.True(model.Account.SignedIn);
        var reads = service.Sent.Count(sent => sent.Operation == "account");

        model.Navigation.Single(item => item.Page == AppPage.Account).IsSelected = true;
        Assert.Same(model.Account, model.CurrentPage);
        await model.Account.RefreshAsync(Cancel);
        Assert.Equal(reads + 2, service.Sent.Count(sent => sent.Operation == "account"));

        service.Roots = Roots("signed_out");
        await model.RefreshAsync(Cancel);
        Assert.False(model.Account.SignedIn);
    }

    /// <summary>A sign-out clears the account from the page and its storage from the sidebar; a sign-in while the page is shown reads the account again.</summary>
    [Fact]
    public async Task ASignOutClearsTheAccountShownAndASignInReadsItAgain()
    {
        var service = new Service(Completed()) { Roots = Roots("up_to_date") };
        var model = new MainViewModel(service);
        await model.RefreshAsync(Cancel);
        model.Navigation.Single(item => item.Page == AppPage.Account).IsSelected = true;
        await model.Account.RefreshAsync(Cancel);
        Assert.Equal("Test Person", model.Account.DisplayName);
        Assert.Equal("200 GB of 500 GB used", model.StorageText);

        service.Roots = Roots("signed_out");
        await model.RefreshAsync(Cancel);
        Assert.Equal(("Name unavailable", (string?)null, (string?)null), (model.Account.DisplayName, model.Account.Address, model.Account.StorageText));
        Assert.Equal("Storage info unavailable", model.StorageText);

        var reads = service.Sent.Count(sent => sent.Operation == "account");
        service.Roots = Roots("up_to_date");
        await model.RefreshAsync(Cancel);
        Assert.Equal(reads + 2, service.Sent.Count(sent => sent.Operation == "account"));
        Assert.Equal("Test Person", model.Account.DisplayName);
        Assert.Equal("200 GB of 500 GB used", model.StorageText);
    }

    /// <summary>
    /// A session that ends while no folder runs signs the account out: the session read says so where no root can, the
    /// status is signed out and the account shown is cleared. An account read refused as signed out does the same.
    /// </summary>
    [Fact]
    public async Task ASessionThatEndsWithNoFoldersSignsTheAccountOut()
    {
        var service = new Service(Completed()) { Roots = [], Session = new JsonObject { ["signed_in"] = true } };
        var model = new MainViewModel(service);
        await model.RefreshAsync(Cancel);
        await model.Account.RefreshAsync(Cancel);
        Assert.Equal((AppDisplayStatus.NoFolders, true, "Test Person"), (model.Status.Display, model.Account.SignedIn, model.Account.DisplayName));

        service.Session = new JsonObject { ["signed_in"] = false, ["reason"] = "Signed out on this computer. Sign in again to sync" };
        await model.RefreshAsync(Cancel);

        Assert.Equal((AppDisplayStatus.SignedOut, false, "Name unavailable"), (model.Status.Display, model.Account.SignedIn, model.Account.DisplayName));

        var refused = new MainViewModel(new Service(new ServiceAnswer("refused", null, "signed_out", "Signed out")) { Roots = [], Session = new JsonObject { ["signed_in"] = true } });
        await refused.RefreshAsync(Cancel);
        await refused.Account.RefreshAsync(Cancel);
        Assert.False(refused.Account.SignedIn);
    }

    /// <summary>An account read that fails without the session ending keeps who is signed in, and shows no storage.</summary>
    [Fact]
    public async Task AnAccountReadThatFailsKeepsWhoIsSignedIn()
    {
        var service = new Service(Completed()) { Roots = Roots("up_to_date") };
        var model = new MainViewModel(service);
        await model.RefreshAsync(Cancel);
        await model.Account.RefreshAsync(Cancel);

        service.Account = new ServiceAnswer("refused", null, "account_unavailable", "The account could not be read from Proton");
        await model.Account.RefreshAsync(Cancel);

        Assert.Equal((true, "Test Person", (string?)null), (model.Account.SignedIn, model.Account.DisplayName, model.Account.StorageText));
    }

    private static JsonObject Answer() => new()
    {
        ["display_name"] = "Test Person",
        ["address"] = "person@example.invalid",
        ["used_bytes"] = 214_748_364_800L,
        ["max_bytes"] = 536_870_912_000L,
    };

    /// <summary>The account read's completed answer, carrying the payload above.</summary>
    private static ServiceAnswer Completed() => new("completed", Answer(), null, null);

    private static JsonArray Roots(string state) => [new JsonObject { ["root_id"] = 1, ["path"] = "/home/user/Documents", ["state"] = state, ["failures"] = new JsonArray() }];

    /// <summary>Answers every request as told, recording what was sent; status answers the roots the test has set, or nothing at all.</summary>
    private sealed class Service(ServiceAnswer? account, bool refusedSignOut = false) : IServiceClient
    {
        public JsonArray? Roots { get; set; }

        /// <summary>The session read's answer, or null for a service that does not answer it.</summary>
        public JsonObject? Session { get; set; }

        public ServiceAnswer? Account { get; set; } = account;

        public List<(string Operation, JsonObject? Arguments, string? Key)> Sent { get; } = [];

        public Task<ServiceAnswer?> SendAsync(string operation, JsonObject? arguments, string? idempotencyKey, CancellationToken cancellationToken)
        {
            Sent.Add((operation, arguments?.DeepClone() as JsonObject, idempotencyKey));
            return Task.FromResult<ServiceAnswer?>(operation switch
            {
                "account" => Account,
                "session" => Session is { } session ? new ServiceAnswer("completed", session.DeepClone(), null, null) : null,
                "sign_out" when refusedSignOut => new ServiceAnswer("refused", null, "session_held", "The session is still held"),
                "status" => Roots is { } roots ? new ServiceAnswer("completed", roots.DeepClone(), null, null) : null,
                "activity" or "conflicts" or "recovery" => new ServiceAnswer("completed", new JsonArray(), null, null),
                _ => new ServiceAnswer("accepted", new JsonObject(), null, null),
            });
        }
    }

    /// <summary>Where the desktop has no terminal the app can open, Sign in tells the person the command to run in one.</summary>
    [Fact]
    public void SignInWithNoTerminalTellsThePersonTheCommand()
    {
        var dialogs = new Dialogs();
        var page = new AccountViewModel(new Service(Completed()), dialogs, new RecordingDesktop(hasTerminal: false));

        page.SignInCommand.Execute(null);

        var (title, lines, confirm) = Assert.Single(dialogs.Shown);
        Assert.Equal("Sign in from a terminal", title);
        Assert.Null(confirm);
        Assert.Contains($"{ServiceClient.InstalledLauncher} sign-in", Assert.Single(lines), StringComparison.Ordinal);
    }

    /// <summary>Answers every question as told, recording what was asked.</summary>
    private sealed class Dialogs(bool answer = true) : IDialogs
    {
        public List<(string Title, IReadOnlyList<string> Lines, string? Confirm)> Shown { get; } = [];

        public Task<bool> ConfirmAsync(string title, IReadOnlyList<string> lines, string confirm)
        {
            Shown.Add((title, lines, confirm));
            return Task.FromResult(answer);
        }

        public Task InformAsync(string title, IReadOnlyList<string> lines)
        {
            Shown.Add((title, lines, null));
            return Task.CompletedTask;
        }
    }
}
