using System.Collections.ObjectModel;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using DriveLinux.App.Service;

namespace DriveLinux.App.ViewModels;

/// <summary>
/// Shared with me: the folders shared with the account, as the shares read lists them. A usable one is synced by adding
/// it as a folder on My computer, the shared folder already chosen; one that cannot be used shows the service's reason.
/// The shares are read from Proton, so the page reads them when it is shown, never on the window's status cadence.
/// </summary>
public sealed partial class SharedWithMeViewModel(IServiceClient service, Func<string, string, Task> addShare) : ObservableObject
{
    [ObservableProperty]
    private bool _loaded;

    /// <summary>Why the shares could not be read, in the service's own words, or null once they were.</summary>
    [ObservableProperty]
    private string? _failure;

    [ObservableProperty]
    private bool _isEmpty;

    [ObservableProperty]
    private bool _hasShares;

    public ObservableCollection<SharedChoice> Shares { get; } = [];

    /// <summary>Starts syncing a usable share into the local folder the person chose, on My computer's add step.</summary>
    public Task SyncAsync(SharedChoice share, string localPath) => share.Usable ? addShare(localPath, share.Name) : Task.CompletedTask;

    public async Task RefreshAsync(CancellationToken cancellationToken)
    {
        var answer = await service.SendAsync("shares", null, null, cancellationToken).ConfigureAwait(true);
        Shares.Clear();
        if (answer is { Completed: true, Result: JsonArray list })
        {
            foreach (var share in list.OfType<JsonObject>().Where(share => share["name"] is not null))
            {
                Shares.Add(new SharedChoice(share.Text("name") ?? throw AnswerFields.Missing(share, "name"), share.Flag("usable") == true, share.Text("reason")));
            }

            Failure = null;
        }
        else
        {
            Failure = ServiceAnswers.Refusal(answer);
        }

        IsEmpty = Failure is null && Shares.Count == 0;
        HasShares = Shares.Count > 0;
        Loaded = true;
    }
}
