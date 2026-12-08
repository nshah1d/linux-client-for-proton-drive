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
        var (recovery, proofs, lines, clock) = Recovery(ProtonRemoteDrive.RefusedReason, StoredSessionProof.Alive);

        await TickUntilSettledAsync(recovery, proofs);
        clock.Now += RefusedSessionRecovery.LongestWait;
        recovery.Tick(Cancel);

        Assert.True(recovery.RestartRequested);
        Assert.Single(proofs);
        Assert.Contains(lines, line => line.Contains("restarts to resume", StringComparison.Ordinal));
    }

    /// <summary>
    /// A stored session Proton refuses stays signed out with no restart, and is proved again after a wait that doubles from
    /// five minutes to an hour and stays there, never sooner, for as long as Proton refuses it.
    /// </summary>
    [Fact]
    public async Task RefusedStoredSessionIsProvedAgainOnAGrowingWait()
    {
        var (recovery, proofs, lines, clock) = Recovery(ProtonRemoteDrive.RefusedReason, StoredSessionProof.Ended);
        var waits = new List<double>();

        await TickUntilSettledAsync(recovery, proofs);
        for (var proof = 2; proof <= 7; proof++)
        {
            var started = clock.Now;
            for (var minute = 0; proofs.Count < proof && minute < 120; minute++)
            {
                clock.Now += TimeSpan.FromMinutes(1);
                recovery.Tick(Cancel);
            }

            Assert.Equal(proof, proofs.Count);
            waits.Add((clock.Now - started).TotalMinutes);
            await Task.Yield();
            recovery.Tick(Cancel);
        }

        Assert.Equal([5, 10, 20, 40, 60, 60], waits);
        Assert.False(recovery.RestartRequested);
        Assert.Contains(lines, line => line.Contains("(refusal 7)", StringComparison.Ordinal) && line.Contains("in 60 minutes", StringComparison.Ordinal));
    }

    /// <summary>A stored session Proton refused and later accepts asks for the restart, the case a refusal held as final would have lost.</summary>
    [Fact]
    public async Task StoredSessionRefusedThenAcceptedAsksForARestart()
    {
        var verdicts = new Queue<StoredSessionProof>([StoredSessionProof.Ended, StoredSessionProof.Ended, StoredSessionProof.Alive]);
        var (recovery, proofs, _, clock) = Recovery(ProtonRemoteDrive.RefusedReason, _ => verdicts.Dequeue());

        await TickUntilSettledAsync(recovery, proofs);
        Assert.False(recovery.RestartRequested);
        for (var round = 0; !recovery.RestartRequested && round < 10; round++)
        {
            clock.Now += RefusedSessionRecovery.LongestWait;
            recovery.Tick(Cancel);
            await Task.Yield();
            recovery.Tick(Cancel);
        }

        Assert.True(recovery.RestartRequested);
        clock.Now += RefusedSessionRecovery.LongestWait;
        recovery.Tick(Cancel);
        Assert.Equal(3, proofs.Count);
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

    /// <summary>The waits after one to seven refusals in a row.</summary>
    [Fact]
    public void WaitsDoubleToAnHour()
    {
        var minutes = Enumerable.Range(1, 7).Select(refusals => RefusedSessionRecovery.WaitAfterRefusals(refusals).TotalMinutes);

        Assert.Equal([5, 10, 20, 40, 60, 60, 60], minutes);
        Assert.Equal(RefusedSessionRecovery.LongestWait, RefusedSessionRecovery.WaitAfterRefusals(int.MaxValue));
    }

    /// <summary>A proof still running is waited for: ticks meanwhile start no second proof, and its verdict is acted on once it arrives.</summary>
    [Fact]
    public void AProofStillRunningIsWaitedFor()
    {
        var pending = new TaskCompletionSource<StoredSessionProof>();
        var (recovery, proofs, _, clock) = Recovery(ProtonRemoteDrive.RefusedReason, (_, _) => pending.Task);

        recovery.Tick(Cancel);
        for (var tick = 0; tick < 5; tick++)
        {
            clock.Now += RefusedSessionRecovery.LongestWait;
            recovery.Tick(Cancel);
        }

        Assert.Single(proofs);
        Assert.False(recovery.RestartRequested);
        pending.SetResult(StoredSessionProof.Alive);
        recovery.Tick(Cancel);
        Assert.True(recovery.RestartRequested);
        Assert.Single(proofs);
    }

    /// <summary>A proof that fails before Proton answers says why in the log, and is made again after the retry.</summary>
    [Fact]
    public void AFailedProofIsLoggedWithItsReasonAndMadeAgain()
    {
        var (recovery, proofs, lines, clock) = Recovery(
            ProtonRemoteDrive.RefusedReason,
            (_, _) => Task.FromException<StoredSessionProof>(new InvalidOperationException("The saved sign-in details are missing the session identifier")));

        recovery.Tick(Cancel);
        recovery.Tick(Cancel);
        Assert.Contains(lines, line => line.Contains("InvalidOperationException: The saved sign-in details are missing the session identifier", StringComparison.Ordinal));

        clock.Now += RefusedSessionRecovery.Retry;
        recovery.Tick(Cancel);
        Assert.Equal(2, proofs.Count);
    }

    /// <summary>What Proton answered a refused proof reaches the service's log through the recovery.</summary>
    [Fact]
    public void ProtonsAnswerToARefusedProofIsLogged()
    {
        var (recovery, _, lines, _) = Recovery(ProtonRemoteDrive.RefusedReason, (_, answer) =>
        {
            answer("HTTP 400, code 10013: Invalid refresh token");
            return Task.FromResult(StoredSessionProof.Ended);
        });

        recovery.Tick(Cancel);
        recovery.Tick(Cancel);

        Assert.Contains("Proton answered the stored session's refresh with HTTP 400, code 10013: Invalid refresh token", lines);
    }

    /// <summary>A sign-out on this computer while a proof runs stops the recovery: the proof's acceptance asks for no restart.</summary>
    [Fact]
    public void ASignOutDuringAProofStopsTheRecovery()
    {
        var pending = new TaskCompletionSource<StoredSessionProof>();
        var state = new ChangingState { Ended = ProtonRemoteDrive.RefusedReason };
        var proofs = new List<int>();
        var recovery = new RefusedSessionRecovery(
            (_, _) =>
            {
                proofs.Add(proofs.Count);
                return pending.Task;
            },
            state,
            _ => { },
            new ManualClock());

        recovery.Tick(Cancel);
        state.Ended = "Signed out on this computer. Sign in again to sync";
        pending.SetResult(StoredSessionProof.Alive);
        recovery.Tick(Cancel);

        Assert.False(recovery.RestartRequested);
        Assert.Single(proofs);
    }

    private static (RefusedSessionRecovery Recovery, List<int> Proofs, List<string> Lines, ManualClock Clock) Recovery(string? ended, StoredSessionProof proof) =>
        Recovery(ended, _ => proof);

    private static (RefusedSessionRecovery Recovery, List<int> Proofs, List<string> Lines, ManualClock Clock) Recovery(string? ended, Func<int, StoredSessionProof> verdict) =>
        Recovery(ended, (count, _) => Task.FromResult(verdict(count)));

    private static (RefusedSessionRecovery Recovery, List<int> Proofs, List<string> Lines, ManualClock Clock) Recovery(string? ended, Func<int, Action<string>, Task<StoredSessionProof>> proof)
    {
        var proofs = new List<int>();
        var lines = new List<string>();
        var clock = new ManualClock();
        var recovery = new RefusedSessionRecovery(
            (_, answer) =>
            {
                proofs.Add(proofs.Count);
                return proof(proofs.Count, answer);
            },
            new EndedState(ended),
            lines.Add,
            clock);
        return (recovery, proofs, lines, clock);
    }

    private sealed class ChangingState : ISessionState
    {
        public string? Ended { get; set; }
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
