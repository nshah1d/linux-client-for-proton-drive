using System.Text.Json.Nodes;
using DriveLinux.App.Service;

namespace DriveLinux.App.ViewModels;

/// <summary>How a page sends the service a change it must admit, and what it shows a person when the service refuses one.</summary>
internal static class ServiceAnswers
{
    /// <summary>Sends one admitted operation with a new key; true when the service accepted it, its refusal shown otherwise.</summary>
    public static async Task<bool> AdmitAsync(this IServiceClient service, IDialogs dialogs, string operation, JsonObject? arguments, string failureTitle)
    {
        var answer = await service.SendAsync(operation, arguments, Guid.NewGuid().ToString("N"), CancellationToken.None).ConfigureAwait(true);
        if (answer?.Class == "accepted")
        {
            return true;
        }

        await dialogs.InformAsync(failureTitle, [Refusal(answer)]).ConfigureAwait(true);
        return false;
    }

    /// <summary>The service's own account of a refusal or failure, or that it did not answer.</summary>
    public static string Refusal(ServiceAnswer? answer) => answer switch
    {
        null => "The sync service isn't responding.",
        { ErrorMessage: { } message } => message,
        { Result: JsonObject { } operation } when operation.Text("result") is { } result => result,
        _ => "The sync service couldn't finish this request.",
    };
}
