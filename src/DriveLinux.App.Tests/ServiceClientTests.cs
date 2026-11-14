using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using DriveLinux.App.Service;
using Xunit;

namespace DriveLinux.App.Tests;

/// <summary>The app's socket client: one request line out, one answer line back, and no answer read as none.</summary>
public sealed class ServiceClientTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>A request reaches the socket as one line of the protocol, and the answer line is read back.</summary>
    [Fact]
    public async Task ARequestAndItsAnswerCrossTheSocket()
    {
        var path = Path.Combine(Directory.CreateTempSubdirectory("app-socket-").FullName, "control.sock");
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(path));
        listener.Listen(1);
        string? received = null;
        var server = Task.Run(async () =>
        {
            using var connection = await listener.AcceptAsync(Cancel);
            await using var stream = new NetworkStream(connection);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            received = await reader.ReadLineAsync(Cancel);
            await stream.WriteAsync(Encoding.UTF8.GetBytes("""{"v":1,"id":"x","class":"completed","result":[{"state":"up_to_date"}]}""" + "\n"), Cancel);
        }, Cancel);

        var answer = await new ServiceClient(path).SendAsync("status", null, null, Cancel);
        await server;

        var request = JsonNode.Parse(received!)!;
        Assert.Equal(("status", 1, "app"), (request["op"]!.GetValue<string>(), request["v"]!.GetValue<int>(), request["caller"]!.GetValue<string>()));
        Assert.True(answer!.Completed);
        Assert.Equal("up_to_date", answer.Result!.AsArray()[0]!["state"]!.GetValue<string>());
    }

    /// <summary>A socket nobody listens on is no answer, never an error the app must handle.</summary>
    [Fact]
    public async Task NoServiceIsNoAnswer() =>
        Assert.Null(await new ServiceClient($"/tmp/absent-{Guid.NewGuid():N}.sock").SendAsync("status", null, null, Cancel));

    /// <summary>A refusal carries its code and message; a line that is not an answer is none.</summary>
    [Fact]
    public void AnswersAreReadAsTheyAre()
    {
        var refused = ServiceClient.Parse("""{"v":1,"id":"x","class":"refused","error":{"code":"unknown_root","message":"No root"}}""");

        Assert.Equal(("refused", "unknown_root", "No root"), (refused!.Class, refused.ErrorCode, refused.ErrorMessage));
        Assert.Null(ServiceClient.Parse("not json"));
        Assert.Null(ServiceClient.Parse("""{"v":1}"""));
    }
}
