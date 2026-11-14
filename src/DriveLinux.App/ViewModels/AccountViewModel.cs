using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DriveLinux.App.Desktop;
using DriveLinux.App.Service;
using DriveLinux.App.Status;

namespace DriveLinux.App.ViewModels;

/// <summary>
/// Account, as the Windows client lays it out: who is signed in, the storage used, the account's own pages on Proton's
/// web, and signing out. Signing in opens the desktop's terminal on the installed launcher's sign-in, which shows Proton's
/// one-time address for the person to sign in at in a browser; signing out ends the session the service holds, through
/// the socket, once the person confirms. The account is read from Proton when the page is shown.
/// </summary>
public sealed partial class AccountViewModel(IServiceClient service, IDialogs dialogs, IDesktopActions desktop) : ObservableObject
{
    /// <summary>Proton's account pages, as the Windows client's configuration names them.</summary>
    internal static readonly Uri ManageAccountPage = new("https://account.proton.me/drive");
    internal static readonly Uri PlansPage = new("https://account.proton.me/drive/dashboard");
    internal static readonly Uri ChangePasswordPage = new("https://account.proton.me/drive/account-password");
    internal static readonly Uri SessionsPage = new("https://account.proton.me/drive/security#sessions");

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SignOutCommand))]
    private bool _signedIn;

    [ObservableProperty]
    private string _displayName = "Name unavailable";

    [ObservableProperty]
    private string? _address;

    [ObservableProperty]
    private string? _storageText;

    /// <summary>Takes the app's status: signed in while the service answers and no root reports the session ended.</summary>
    public void Update(AppStatus status) => SignedIn = status.Display is not (AppDisplayStatus.SignedOut or AppDisplayStatus.ServiceUnavailable or AppDisplayStatus.AnswerUnreadable);

    /// <summary>An account that is no longer signed in is no longer shown, so its name and storage never outlive its session.</summary>
    partial void OnSignedInChanged(bool value)
    {
        if (!value)
        {
            (DisplayName, Address, StorageText) = ("Name unavailable", null, null);
        }
    }

    public async Task RefreshAsync(CancellationToken cancellationToken)
    {
        var answer = SignedIn ? await service.SendAsync("account", null, null, cancellationToken).ConfigureAwait(true) : null;
        if (answer is { Completed: true, Result: JsonObject account })
        {
            Address = account.Text("address");
            DisplayName = account.Text("display_name") is { Length: > 0 } name ? name : Address ?? "Name unavailable";
            StorageText = account.Whole("used_bytes") is { } used && account.Whole("max_bytes") is { } max
                ? $"{Sizes.Format(used)} of {Sizes.Format(max)} used"
                : null;
            return;
        }

        // The session ended: nobody is signed in. Any other failure to read leaves who is signed in as it was, with no
        // storage shown, because a read that failed says nothing about the session.
        if (answer?.ErrorCode == "signed_out")
        {
            SignedIn = false;
            return;
        }

        StorageText = null;
    }

    [RelayCommand]
    private void ManageAccount() => desktop.OpenAddress(ManageAccountPage);

    [RelayCommand]
    private void SeePlans() => desktop.OpenAddress(PlansPage);

    [RelayCommand]
    private void ChangePassword() => desktop.OpenAddress(ChangePasswordPage);

    [RelayCommand]
    private void ManageSessions() => desktop.OpenAddress(SessionsPage);

    /// <summary>
    /// Opens a terminal on the launcher's sign-in, held open until Enter so its result can be read, or, where the desktop
    /// has no terminal the app can open, tells the person the command to run in one.
    /// </summary>
    [RelayCommand]
    private async Task SignInAsync()
    {
        if (!desktop.RunInTerminal(ServiceClient.InstalledLauncher, "sign-in", "--hold"))
        {
            await dialogs.InformAsync("Sign in from a terminal", [$"No terminal app was found to open for you. Open one and run: {ServiceClient.InstalledLauncher} sign-in"]).ConfigureAwait(true);
        }
    }

    /// <summary>Asks first, then ends the session the service holds; the folders stay as they are and sync stops.</summary>
    [RelayCommand(CanExecute = nameof(SignedIn))]
    private async Task SignOutAsync()
    {
        if (!await dialogs.ConfirmAsync("Sign out?", ["Sync stops until you sign in again with the same account. Your files stay on this computer and in Proton Drive."], "Sign out").ConfigureAwait(true))
        {
            return;
        }

        await service.AdmitAsync(dialogs, "sign_out", null, "Couldn't sign out").ConfigureAwait(true);
    }
}
