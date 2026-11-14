using Xunit;

namespace DriveLinux.Sync.Tests;

/// <summary>
/// The account's transfers have one budget. A root with nothing under way is always granted a transfer, further
/// transfers share a pool granted in the order asked, and the total never passes the roots plus the pool.
/// </summary>
public sealed class TransferBudgetTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task EveryRootIsGrantedOneTransferWhateverOthersHold()
    {
        var budget = new TransferBudget();
        var first = new List<IDisposable>();
        for (var index = 0; index < 1 + TransferBudget.Shared; index++)
        {
            first.Add(await budget.AcquireAsync(1, Cancel));
        }

        var waitingFirst = budget.AcquireAsync(1, Cancel);
        var second = await budget.AcquireAsync(2, Cancel).WaitAsync(TimeSpan.FromSeconds(5), Cancel);
        var waitingSecond = budget.AcquireAsync(2, Cancel);

        Assert.False(waitingFirst.IsCompleted);
        Assert.False(waitingSecond.IsCompleted);
        Assert.Equal(2 + TransferBudget.Shared, budget.InUse);

        first[^1].Dispose();
        var granted = await waitingFirst.WaitAsync(TimeSpan.FromSeconds(5), Cancel);
        Assert.False(waitingSecond.IsCompleted);

        granted.Dispose();
        (await waitingSecond.WaitAsync(TimeSpan.FromSeconds(5), Cancel)).Dispose();
        second.Dispose();
        foreach (var lease in first)
        {
            lease.Dispose();
        }

        Assert.Equal(0, budget.InUse);
    }

    [Fact]
    public async Task AWaitCancelledLeavesTheQueueAndReleasingTwiceCountsOnce()
    {
        var budget = new TransferBudget();
        var held = new List<IDisposable>();
        for (var index = 0; index < 1 + TransferBudget.Shared; index++)
        {
            held.Add(await budget.AcquireAsync(1, Cancel));
        }

        using var cancel = new CancellationTokenSource();
        var cancelled = budget.AcquireAsync(1, cancel.Token);
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        held[0].Dispose();
        held[0].Dispose();
        Assert.Equal(TransferBudget.Shared, budget.InUse);
        foreach (var lease in held)
        {
            lease.Dispose();
        }

        Assert.Equal(0, budget.InUse);
    }
}
