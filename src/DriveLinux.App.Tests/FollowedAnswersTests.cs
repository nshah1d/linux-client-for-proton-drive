using System.Text.Json.Nodes;
using DriveLinux.App.Service;
using DriveLinux.App.ViewModels;
using Xunit;

namespace DriveLinux.App.Tests;

/// <summary>
/// A request the service answers as still working is asked again under its key until it settles, so its caller hears
/// the outcome rather than the service not responding, and the window names what is still working while it waits.
/// </summary>
public sealed class FollowedAnswersTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>
    /// Two working answers are followed by the outcome: the same request is asked three times under its one key, with
    /// its arguments each time, and the caller is told when the work began and when it settled.
    /// </summary>
    [Fact]
    public async Task AWorkingAnswerIsFollowedUnderItsKeyToTheOutcome()
    {
        var service = new Answers(Working(), Working(), Settled("completed"));
        var told = new List<(string, bool)>();
        var followed = new FollowedAnswers(service, TimeProvider.System, (operation, started) => told.Add((operation, started)));

        var answer = await followed.SendAsync("add_root", new JsonObject { ["path"] = "/home/user/Notes" }, "add-1", Cancel);

        Assert.Equal("completed", answer!.Result!["state"]!.GetValue<string>());
        Assert.Equal(3, service.Asked.Count);
        Assert.All(service.Asked, asked => Assert.Equal(("add_root", "add-1", "/home/user/Notes"), (asked.Operation, asked.Key, asked.Path)));
        Assert.Equal([("add_root", true), ("add_root", false)], told);
    }

    /// <summary>A working answer to a request without a key is its outcome, since nothing can be asked about it again.</summary>
    [Fact]
    public async Task AKeylessRequestIsNeverFollowed()
    {
        var service = new Answers(Working(), Settled("completed"));
        var followed = new FollowedAnswers(service, TimeProvider.System, (_, _) => Assert.Fail("a keyless request was followed"));

        var answer = await followed.SendAsync("export_diagnostics", null, null, Cancel);

        Assert.True(FollowedAnswers.IsWorking(answer));
        Assert.Single(service.Asked);
    }

    /// <summary>While a pause is still working the line beneath the status names it, and once it settles the line goes.</summary>
    [Fact]
    public async Task TheWindowNamesARequestStillWorkingUntilItSettles()
    {
        string? seen = null;
        MainViewModel? model = null;
        var service = new Answers(Working(), Settled("completed")) { OnAsk = () => seen ??= model!.WorkingDetail };
        model = new MainViewModel(service, new RecordingDesktop(), TimeProvider.System, TimeZoneInfo.Utc);

        await model.MyComputer.PauseAsync(new FolderViewModel(1, model.MyComputer), PauseChoice.All[0]);

        Assert.Equal(MainViewModel.WorkingOn("pause"), seen);
        Assert.Null(model.WorkingDetail);
    }

    private static ServiceAnswer Working() => new("accepted", new JsonObject { ["state"] = "working", ["idempotency_key"] = "add-1" }, null, null);

    private static ServiceAnswer Settled(string state) => new("accepted", new JsonObject { ["state"] = state }, null, null);

    /// <summary>A service giving its answers in turn and recording each request it was asked.</summary>
    private sealed class Answers(params ServiceAnswer[] answers) : IServiceClient
    {
        private int _next;

        public List<(string Operation, string? Key, string? Path)> Asked { get; } = [];

        public Action? OnAsk { get; init; }

        public Task<ServiceAnswer?> SendAsync(string operation, JsonObject? arguments, string? idempotencyKey, CancellationToken cancellationToken)
        {
            if (operation is not ("add_root" or "pause" or "export_diagnostics"))
            {
                return Task.FromResult<ServiceAnswer?>(null);
            }

            if (Asked.Count > 0)
            {
                OnAsk?.Invoke();
            }

            Asked.Add((operation, idempotencyKey, arguments?["path"]?.GetValue<string>()));
            return Task.FromResult<ServiceAnswer?>(answers[Math.Min(_next++, answers.Length - 1)]);
        }
    }
}
