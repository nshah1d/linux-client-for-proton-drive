using DriveLinux.App.Service;
using DriveLinux.App.Status;
using DriveLinux.App.ViewModels;
using System.Text.Json.Nodes;
using Xunit;

namespace DriveLinux.App.Tests;

/// <summary>A computer where nobody has signed in yet, whose service is held back until a session is stored.</summary>
public sealed class FirstRunTests
{
    /// <summary>The app reads a silent service with no session stored as waiting for the first sign-in, never as a failing service.</summary>
    [Fact]
    public async Task ASilentServiceWithNoSessionStoredReadsAsSignedOut()
    {
        var model = new MainViewModel(new Silent(), new RecordingDesktop(), TimeProvider.System, TimeZoneInfo.Utc);

        await model.RefreshAsync(TestContext.Current.CancellationToken);

        Assert.Equal(AppDisplayStatus.SignedOut, model.Status.Display);
    }

    /// <summary>A service that answers nothing, on a computer with no session stored.</summary>
    private sealed class Silent : IServiceClient
    {
        public bool SessionStored => false;

        public Task<ServiceAnswer?> SendAsync(string operation, JsonObject? arguments, string? idempotencyKey, CancellationToken cancellationToken) =>
            Task.FromResult<ServiceAnswer?>(null);
    }
}
