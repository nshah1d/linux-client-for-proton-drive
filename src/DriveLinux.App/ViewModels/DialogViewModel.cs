using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace DriveLinux.App.ViewModels;

/// <summary>Asks the person to confirm an action, or tells them why one was refused.</summary>
public interface IDialogs
{
    /// <summary>Shows a question with a confirming and a cancelling choice; true only when the person confirms.</summary>
    Task<bool> ConfirmAsync(string title, IReadOnlyList<string> lines, string confirm);

    /// <summary>Shows a message with one choice that closes it.</summary>
    Task InformAsync(string title, IReadOnlyList<string> lines);
}

/// <summary>
/// One dialog drawn over the main window, as the Windows client's confirmations are: a title, its lines, and either a
/// confirming and a cancelling button or a single OK. Closing it any way but confirming answers false.
/// </summary>
public sealed partial class DialogViewModel(string title, IReadOnlyList<string> lines, string? confirm) : ObservableObject
{
    private readonly TaskCompletionSource<bool> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public string Title { get; } = title;

    public IReadOnlyList<string> Lines { get; } = lines;

    /// <summary>The confirming button's text, or null for a message closed with OK alone.</summary>
    public string? Confirm { get; } = confirm;

    public bool IsQuestion => Confirm is not null;

    public string Close => IsQuestion ? "Cancel" : "OK";

    public Task<bool> Answer => _answer.Task;

    [RelayCommand]
    private void Accept() => _answer.TrySetResult(true);

    [RelayCommand]
    private void Dismiss() => _answer.TrySetResult(false);
}
