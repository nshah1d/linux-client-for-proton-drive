using DriveLinux.Service.Remote;
using DriveLinux.Service.Sessions;
using DriveLinux.Sync;
using Xunit;

namespace DriveLinux.Service.Tests;

/// <summary>The service's answer to Proton refusing its session's refresh: a proof of the stored session, and what follows it.</summary>
public sealed class RefusedSessionRecoveryTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>A stored session proved alive asks for the restart that resumes on it, and nothing is proved again.</summary>
    [Fact]
    public async Task StoredSessionProvedAliveAsksForARestart()
    {
        var (recovery, proofs, lines, _) = Recovery(ProtonRemoteDrive.RefusedReason, StoredSessionProof.Alive);

        await TickUntilSettledAsync(recovery, proofs);

        Assert.True(recovery.RestartRequested);
        Assert.Single(proofs);
        Assert.Contains(lines, line => line.Contains("restarts to resume", StringComparison.Ordinal));
    }

    /// <summary>A stored session proved ended leaves the roots signed out, asks for no restart and is not proved again.</summary>
    [Fact]
    public async Task StoredSessionProvedEndedStaysSignedOut()
    {
        var (recovery, proofs, lines, _) = Recovery(ProtonRemoteDrive.RefusedReason, StoredSessionProof.Ended);

        await TickUntilSettledAsync(recovery, proofs);
        recovery.Tick(Cancel);

        Assert.False(recovery.RestartRequested);
        Assert.Single(proofs);
        Assert.Contains(lines, line => line.Contains("stays signed out", StringComparison.Ordinal));
    }

    /// <summary>An unproved stored session is proved again only once the retry has passed.</summary>
    [Fact]
    public async Task UnprovedStoredSessionIsProvedAgainAfterTheRetry()
    {
        var (recovery, proofs, _, clock) = Recovery(ProtonRemoteDrive.RefusedReason, StoredSessionProof.Unproved);

        await TickUntilSettledAsync(recovery, proofs);
        recovery.Tick(Cancel);
        Assert.Single(proofs);

        clock.Now += RefusedSessionRecovery.Retry;
        recovery.Tick(Cancel);
        Assert.Equal(2, proofs.Count);
        Assert.False(recovery.RestartRequested);
    }

    /// <summary>A session ended by signing out from this computer, or one still running, is never proved.</summary>
    [Fact]
    public void SessionSignedOutHereOrStillRunningIsNeverProved()
    {
        foreach (var reason in new[] { "Signed out on this computer. Sign in again to sync", null })
        {
            var (recovery, proofs, _, _) = Recovery(reason, StoredSessionProof.Alive);
            recovery.Tick(Cancel);
            Assert.Empty(proofs);
        }
    }

    private static (RefusedSessionRecovery Recovery, List<int> Proofs, List<string> Lines, ManualClock Clock) Recovery(string? ended, StoredSessionProof proof)
    {
        var proofs = new List<int>();
        var lines = new List<string>();
        var clock = new ManualClock();
        var recovery = new RefusedSessionRecovery(
            _ =>
            {
                proofs.Add(proofs.Count);
                return Task.FromResult(proof);
            },
            new EndedState(ended),
            lines.Add,
            clock);
        return (recovery, proofs, lines, clock);
    }

    /// <summary>Ticks until the proof begun by the first tick has been acted on.</summary>
    private static async Task TickUntilSettledAsync(RefusedSessionRecovery recovery, List<int> proofs)
    {
        recovery.Tick(Cancel);
        Assert.Single(proofs);
        await Task.Yield();
        recovery.Tick(Cancel);
    }

    private sealed class EndedState(string? ended) : ISessionState
    {
        public string? Ended { get; } = ended;
    }

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 10, 31, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
