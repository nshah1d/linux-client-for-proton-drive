using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DriveLinux.App.Desktop;
using DriveLinux.App.Service;

namespace DriveLinux.App.ViewModels;

/// <summary>
/// About: the app's profile, its name with the credit and its links, each opened in the desktop's browser; the statement
/// every part of this client makes, that it is a third-party application Proton does not support; and the Windows
/// client's current version, here for the app and for the service it talks to, with the protocol they share and the
/// runtime the app runs on. Updating belongs to the installer, so there is no update status.
/// </summary>
public sealed partial class AboutViewModel(IServiceClient service, IDesktopActions desktop) : ObservableObject
{
    /// <summary>The same words the sign-in command shows before it asks for anything.</summary>
    public const string Disclaimer = "This is a third-party application not officially supported by Proton.";

    /// <summary>The app's name as its menu entry and window title give it.</summary>
    public const string Name = "Linux Client for Proton Drive";

    /// <summary>The credit's links, in their order, each opened in the desktop's browser.</summary>
    public IReadOnlyList<AboutLinkChoice> Links { get; } =
        [.. About.Links.Select(link => new AboutLinkChoice(link.Label, link.Support, new RelayCommand(() => desktop.OpenAddress(link.Address))))];

    public string AppVersion { get; } = typeof(AboutViewModel).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";

    public string Runtime { get; } = RuntimeInformation.FrameworkDescription;

    [ObservableProperty]
    private string _serviceVersion = "Sync service isn't responding";

    [ObservableProperty]
    private string? _protocol;

    public async Task RefreshAsync(CancellationToken cancellationToken)
    {
        var answer = await service.SendAsync("version", null, null, cancellationToken).ConfigureAwait(true);
        if (answer is { Completed: true, Result: JsonObject version })
        {
            ServiceVersion = version.Text("service") ?? "unknown";
            Protocol = version["protocol"]?.ToJsonString();
        }
        else
        {
            ServiceVersion = "Sync service isn't responding";
            Protocol = null;
        }
    }
}

/// <summary>A link of the credit as the About page shows it, a compact chip; the support link takes the accent colour.</summary>
public sealed record AboutLinkChoice(string Label, bool Support, IRelayCommand Open);
