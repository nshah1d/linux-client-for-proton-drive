using System.Text.Json.Nodes;
using DriveLinux.App.Service;
using Xunit;

namespace DriveLinux.App.Tests;

/// <summary>
/// Reading the service's answers: a field absent or null reads as nothing, and one of another kind is refused with the
/// answer's operation, the field's path and what it held, as the app's diagnostic shows it.
/// </summary>
public sealed class AnswerFieldsTests
{
    [Fact]
    public async Task AFieldOfAnotherKindIsNamedFromItsAnswer()
    {
        var conflicts = (await Named("conflicts", new JsonArray(new JsonObject { ["id"] = 1L }, new JsonObject { ["id"] = "two", ["kind"] = JsonValue.Create(true) })))!;

        Assert.Equal(1L, conflicts[0].Whole("id"));
        Assert.Equal("Couldn't read sync status: $.conflicts[1].id contains text; expected a whole number", Assert.Throws<UnreadableAnswerException>(() => conflicts[1].Whole("id")).Message);
        Assert.Equal("Couldn't read sync status: $.conflicts[1].kind contains true or false; expected text", Assert.Throws<UnreadableAnswerException>(() => conflicts[1].Text("kind")).Message);
    }

    [Fact]
    public async Task AbsentAndNullFieldsReadAsNothing()
    {
        var account = (await Named("account", new JsonObject { ["address"] = null }))!;

        Assert.Null(account.Text("address"));
        Assert.Null(account.Whole("used_bytes"));
        Assert.Null(((JsonNode?)null).Text("address"));
    }

    [Fact]
    public async Task AFieldOfSomethingThatIsNotAnObjectIsRefused()
    {
        var status = (await Named("status", new JsonArray("not a root")))!;

        Assert.Equal("Couldn't read sync status: $.status[0] contains text; expected an object", Assert.Throws<UnreadableAnswerException>(() => status[0].Identity("root_id")).Message);
        Assert.Equal("Sync status is missing $.status.root_id", AnswerFields.Missing(status, "root_id").Message);
    }

    private static async Task<JsonNode?> Named(string operation, JsonNode result) =>
        (await new NamedAnswers(new Fixed(result)).SendAsync(operation, null, null, CancellationToken.None))!.Result;

    private sealed class Fixed(JsonNode result) : IServiceClient
    {
        public Task<ServiceAnswer?> SendAsync(string operation, JsonObject? arguments, string? idempotencyKey, CancellationToken cancellationToken) =>
            Task.FromResult<ServiceAnswer?>(new("completed", result, null, null));
    }
}
