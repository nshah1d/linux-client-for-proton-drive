using System.Net;
using System.Reflection;
using System.Text;
using DriveLinux.Service.Remote;
using DriveLinux.Service.Sessions;
using Proton.Sdk.Caching;
using Xunit;

namespace DriveLinux.Service.Tests;

/// <summary>The remote drive over a session resumed through the real account module, with Proton answered by a fake.</summary>
public sealed class ProtonRemoteDriveSessionTests
{
    private const string SignedOutReason = "Signed out on this computer. Sign in again to sync";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>
    /// A sign-out after Proton refused the session's refresh is recorded as a sign-out, although the account module then
    /// reports the end without raising it, so the refused session's recovery stops rather than resuming the session.
    /// </summary>
    [Fact]
    public async Task ASignOutAfterARefusedRefreshIsRecordedAsASignOut()
    {
        var refreshes = new Count();
        var (session, drive) = Resume(refreshes);

        await Assert.ThrowsAsync<Proton.Sdk.Api.ProtonApiException>(() => session.TokenCredential.GetRefreshedAccessTokenAsync("access", Cancel));
        Assert.Equal(ProtonRemoteDrive.RefusedReason, drive.Ended);

        await drive.EndSessionAsync();

        Assert.Equal(SignedOutReason, drive.Ended);
        Assert.Equal(1, refreshes.Value);
    }

    /// <summary>The Drive client the remote drive builds carries the client's feature flags, so the small-file route is on.</summary>
    [Fact]
    public void TheDriveClientCarriesTheSmallFileRoute()
    {
        var (_, drive) = Resume(new Count());

        var client = typeof(ProtonRemoteDrive).GetField("_client", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(drive)!;
        var flags = client.GetType().GetProperty("FeatureFlagProvider", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance)!.GetValue(client);

        Assert.Same(SmallUploadFeatureFlags.Instance, flags);
    }

    private static (Proton.Drive.Sdk.Account.ProtonApiSession Session, ProtonRemoteDrive Drive) Resume(Count refreshes)
    {
        var service = new ProtonAccountService(() => new RefusingRefresh(refreshes));
        var stored = SessionContent.Fresh() with { SessionId = "session", AccessToken = "access", RefreshToken = "refresh", UserId = "user", Scopes = ["full"] };
        var session = service.ResumeApiSession(stored, new InMemoryCacheRepository());
        return (session, new ProtonRemoteDrive(session, new InMemoryCacheRepository(), "client-uid"));
    }

    /// <summary>How many refreshes Proton was asked for, across every handler the session's clients build.</summary>
    private sealed class Count
    {
        public int Value { get; set; }
    }

    /// <summary>Proton refusing the session's refresh token with its invalid-token answer, and answering nothing else.</summary>
    private sealed class RefusingRefresh(Count refreshes) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri?.AbsolutePath.EndsWith("/auth/v4/refresh", StringComparison.Ordinal) == true)
            {
                refreshes.Value++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("{\"Code\":10013,\"Error\":\"Invalid refresh token\"}", Encoding.UTF8, "application/json"),
                    RequestMessage = request,
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized) { RequestMessage = request });
        }
    }
}
