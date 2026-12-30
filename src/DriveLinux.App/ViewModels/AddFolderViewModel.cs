using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace DriveLinux.App.ViewModels;

/// <summary>One folder shared with the account, as the shares read lists it: usable, or not with the reason.</summary>
public sealed record SharedChoice(string Name, bool Usable, string? Reason)
{
    public string Text => Usable ? Name : $"{Name}: {Reason}";
}

/// <summary>
/// Adding a folder: the local folder the person chose, and the Proton Drive folder it synchronises with, named by its path
/// from My files or chosen among the folders shared with the account. Nothing is planned until the person continues.
/// </summary>
public sealed partial class AddFolderViewModel(string localPath, Func<AddFolderViewModel, Task> plan, Action cancel) : ObservableObject
{
    /// <summary>What a folder's backup keeps and what it leaves out, as the add-folder page and its confirmation both say it.</summary>
    public const string WhatItKeeps = "Files and folders sync both ways with Proton Drive, including changes and deletions. Symbolic links, devices, temporary files from other apps and excluded items are left out. See Activity for the list.";

    public string LocalPath { get; } = localPath;

    /// <summary>The Proton Drive folder's path from My files, which starts as the local folder's own name.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ContinueCommand))]
    private string _remotePath = Path.GetFileName(localPath.TrimEnd('/'));

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ContinueCommand))]
    private bool _useShare;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ContinueCommand))]
    private SharedChoice? _share;

    [ObservableProperty]
    private string? _sharesNote;

    public ObservableCollection<SharedChoice> Shares { get; } = [];

    [RelayCommand(CanExecute = nameof(CanContinue))]
    private Task Continue() => plan(this);

    [RelayCommand]
    private void Cancel() => cancel();

    private bool CanContinue() => UseShare ? Share is { Usable: true } : RemotePath.Trim().Length > 0;
}
