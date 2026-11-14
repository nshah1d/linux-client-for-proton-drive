using System.Collections.ObjectModel;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using DriveLinux.App.Desktop;
using DriveLinux.App.Service;

namespace DriveLinux.App.ViewModels;

/// <summary>
/// My computer: the folders this computer synchronises, each with its state and its menu, and adding a folder. Every
/// change goes through the socket as the service admits it: a pause or resume with its own key, a removal by its plan
/// and the plan's digest, an addition the same way. What the service refuses is shown with its own reason.
/// </summary>
public sealed partial class MyComputerViewModel(IServiceClient service, IDialogs dialogs, IDesktopActions desktop, TimeProvider time, TimeZoneInfo zone) : ObservableObject, IFolderActions
{
    /// <summary>How long a plan is followed before the person is told it has not finished; a plan that waits on Proton may never answer.</summary>
    internal TimeSpan PlanFollowedFor { get; init; } = TimeSpan.FromMinutes(10);

    [ObservableProperty]
    private AddFolderViewModel? _adding;

    [ObservableProperty]
    private bool _hasFolders;

    public ObservableCollection<FolderViewModel> Folders { get; } = [];

    /// <summary>Takes the roots' status: folders are updated in place, added and removed by root, in the service's order.</summary>
    public void Update(JsonArray? status)
    {
        var roots = status?.OfType<JsonObject>().Where(root => root["root_id"] is not null).ToList() ?? [];
        var ids = roots.Select(root => root.Identity("root_id") ?? throw AnswerFields.Missing(root, "root_id")).ToList();
        foreach (var gone in Folders.Where(folder => !ids.Contains(folder.RootId)).ToList())
        {
            Folders.Remove(gone);
        }

        for (var index = 0; index < roots.Count; index++)
        {
            var folder = Folders.FirstOrDefault(candidate => candidate.RootId == ids[index]);
            if (folder is null)
            {
                folder = new FolderViewModel(ids[index], this);
                Folders.Insert(Math.Min(index, Folders.Count), folder);
            }

            folder.Update(roots[index], zone);
        }

        HasFolders = Folders.Count > 0;
    }

    public void Open(FolderViewModel folder) => desktop.OpenFolder(folder.Path);

    public Task PauseAsync(FolderViewModel folder, PauseChoice choice)
    {
        var arguments = new JsonObject { ["root_id"] = folder.RootId };
        if (choice.Until(time.GetLocalNow(), zone) is { } until)
        {
            arguments["until"] = until.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        }

        return service.AdmitAsync(dialogs, "pause", arguments, "Couldn't pause sync");
    }

    public Task ResumeAsync(FolderViewModel folder) =>
        service.AdmitAsync(dialogs, "resume", new JsonObject { ["root_id"] = folder.RootId }, "Couldn't resume sync");

    /// <summary>
    /// Plans the removal, shows what the plan says stays and what is still open, and removes the folder against that plan
    /// only once the person confirms. Removing stops synchronisation alone: both folders stay as they are.
    /// </summary>
    public async Task RemoveAsync(FolderViewModel folder)
    {
        var planned = await service.SendAsync("plan_remove_root", new JsonObject { ["root_id"] = folder.RootId }, null, CancellationToken.None).ConfigureAwait(true);
        if (planned is not { Completed: true, Result: JsonObject { } answer } || answer["plan"] is not JsonObject plan || answer.Text("digest") is not { } digest)
        {
            await dialogs.InformAsync("Couldn't remove folder", [ServiceAnswers.Refusal(planned)]).ConfigureAwait(true);
            return;
        }

        List<string> lines = [$"Stop syncing \"{folder.Name}\"? The files stay on this computer and in Proton Drive."];
        if (plan["open_conflicts"] is JsonArray { Count: > 0 } conflicts)
        {
            lines.Add(conflicts.Count == 1 ? "1 conflict still needs a decision." : $"{conflicts.Count} conflicts still need a decision.");
        }

        if (plan["recovery_entries"] is JsonArray { Count: > 0 } kept)
        {
            lines.Add(kept.Count == 1 ? "1 kept copy stays in the folder." : $"{kept.Count} kept copies stay in the folder.");
        }

        if (!await dialogs.ConfirmAsync("Remove folder?", lines, "Remove folder").ConfigureAwait(true))
        {
            return;
        }

        await service.AdmitAsync(dialogs, "remove_root", new JsonObject { ["root_id"] = folder.RootId, ["plan_digest"] = digest }, "Couldn't remove folder").ConfigureAwait(true);
    }

    /// <summary>
    /// Starts adding the local folder the person chose, reading the shares so one can be chosen; a share named here is
    /// chosen already, as Shared with me starts it.
    /// </summary>
    public async Task BeginAddAsync(string localPath, string? shareName = null)
    {
        var adding = new AddFolderViewModel(localPath, PlanAddAsync, () => Adding = null);
        Adding = adding;
        var shares = await service.SendAsync("shares", null, null, CancellationToken.None).ConfigureAwait(true);
        if (shares is { Completed: true, Result: JsonArray list })
        {
            foreach (var share in list.OfType<JsonObject>().Where(share => share["name"] is not null))
            {
                adding.Shares.Add(new SharedChoice(share.Text("name") ?? throw AnswerFields.Missing(share, "name"), share.Flag("usable") == true, share.Text("reason")));
            }

            adding.SharesNote = adding.Shares.Count == 0 ? "No folders are shared with you." : null;
            if (shareName is not null && adding.Shares.FirstOrDefault(share => share.Name == shareName) is { } chosen)
            {
                adding.UseShare = true;
                adding.Share = chosen;
            }
        }
        else
        {
            adding.SharesNote = $"Couldn't load shared folders: {ServiceAnswers.Refusal(shares)}";
        }
    }

    /// <summary>Plans the addition, shows the plan's two folders, and adds the folder against the plan once confirmed.</summary>
    private async Task PlanAddAsync(AddFolderViewModel adding)
    {
        var arguments = new JsonObject { ["path"] = adding.LocalPath };
        var remote = adding.UseShare ? adding.Share!.Name : adding.RemotePath.Trim().Trim('/');
        arguments[adding.UseShare ? "shared_name" : "remote_path"] = remote;
        ServiceAnswer? planned;
        using var followed = new CancellationTokenSource(PlanFollowedFor, time);
        try
        {
            planned = await service.SendAsync("plan_add_root", (JsonObject)arguments.DeepClone(), Guid.NewGuid().ToString("N"), followed.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (followed.IsCancellationRequested)
        {
            await dialogs.InformAsync("Couldn't add folder", ["This is taking longer than expected. Try adding the folder again in a few minutes."]).ConfigureAwait(true);
            return;
        }

        if (planned is not { Completed: true, Result: JsonObject { } answer } || answer.Text("digest") is not { } digest)
        {
            await dialogs.InformAsync("Couldn't add folder", [ServiceAnswers.Refusal(planned)]).ConfigureAwait(true);
            return;
        }

        var where = adding.UseShare ? $"the shared folder \"{remote}\""
            : answer["plan"]?["remote_create"] is JsonObject ? $"\"{remote}\" in My files, which will be created when you add the folder"
            : $"\"{remote}\" in My files";
        if (!await dialogs.ConfirmAsync("Add folder?", [$"\"{adding.LocalPath}\" will be synced with {where}.", AddFolderViewModel.WhatItKeeps], "Add folder").ConfigureAwait(true))
        {
            return;
        }

        arguments["plan_digest"] = digest;
        if (await service.AdmitAsync(dialogs, "add_root", arguments, "Couldn't add folder").ConfigureAwait(true))
        {
            Adding = null;
        }
    }
}
