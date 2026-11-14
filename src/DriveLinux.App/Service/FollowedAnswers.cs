using System.Text.Json.Nodes;

namespace DriveLinux.App.Service;

/// <summary>
/// Follows a request the service answers as still working to its outcome. The service answers every request that changes
/// state within a bound shorter than a request's deadline: with its outcome, or as accepted with the state <c>working</c>
/// while the work goes on. The same request is then asked again, with the same key, until the answer is anything else,
/// so every caller receives the outcome it would have waited for, and no answer is mistaken for the service not
/// responding while the service is still at work.
/// </summary>
/// <param name="service">The route each request is sent over.</param>
/// <param name="time">The clock the pause between asks is measured by.</param>
/// <param name="working">
/// Told the operation, with true, when a request is first answered as working, and with false once it settles or the
/// following ends. Each ask resumes on the caller's context, so a window's caller is told on its own thread.
/// </param>
public sealed class FollowedAnswers(IServiceClient service, TimeProvider time, Action<string, bool> working) : IServiceClient
{
    public bool SessionStored => service.SessionStored;

    /// <summary>How long the app waits before asking again about a request the service is still working on.</summary>
    public static TimeSpan AskAgain { get; } = TimeSpan.FromSeconds(1);

    public async Task<ServiceAnswer?> SendAsync(string operation, JsonObject? arguments, string? idempotencyKey, CancellationToken cancellationToken)
    {
        var answer = await service.SendAsync(operation, arguments, idempotencyKey, cancellationToken).ConfigureAwait(true);
        if (idempotencyKey is null || !IsWorking(answer))
        {
            return answer;
        }

        working(operation, true);
        try
        {
            while (IsWorking(answer))
            {
                await Task.Delay(AskAgain, time, cancellationToken).ConfigureAwait(true);
                answer = await service.SendAsync(operation, arguments?.DeepClone() as JsonObject, idempotencyKey, cancellationToken).ConfigureAwait(true);
            }

            return answer;
        }
        finally
        {
            working(operation, false);
        }
    }

    /// <summary>Whether an answer says the service is still working on the request; an answer of any other form is its outcome.</summary>
    internal static bool IsWorking(ServiceAnswer? answer) =>
        answer is { Class: "accepted", Result: JsonObject result }
        && result["state"] is JsonValue state && state.TryGetValue<string>(out var text) && text == "working";
}
