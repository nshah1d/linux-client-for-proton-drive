using System.Diagnostics;
using System.Globalization;
using DriveLinux.Local;
using DriveLinux.Service.Control;
using Proton.Cryptography.Pgp;
using Xunit;

namespace DriveLinux.Service.Tests;

/// <summary>
/// The serialised collection for tests that act on or measure the whole process: those that suspend every thread over
/// and over, those that read what the whole managed heap retains, which any test running beside them would change, those
/// that send the process a signal, whose handler shares the process with every test running beside it, and those that
/// start another program: until it becomes that program, the child holds every descriptor this process has open, which a
/// lock or an unmount in a test beside it would meet as a file in use.
/// </summary>
[CollectionDefinition(nameof(ProcessWideCollections), DisableParallelization = true)]
public sealed class ProcessWideCollections;

/// <summary>
/// Every thread handles signals on an alternate stack large enough for the runtime's thread suspension handler, which
/// Proton's cryptography moves onto that stack when it loads. These run in a process with libdrivelinux_altstack.so
/// preloaded, as the service runs; without it the floor test fails, and the stress test can end the whole process.
/// They run alone, because the stress test's continuous collections stall every other test in the process meanwhile.
/// </summary>
[Collection(nameof(ProcessWideCollections))]
public sealed class SignalStackTests
{
    private const long Page = 4096;

    /// <summary>The usable part of the alternate stack the runtime installs on each thread, above its guard page.</summary>
    private const long RuntimeStack = 12 * 1024;

    /// <summary>The calling thread, pool threads and dedicated threads all handle signals on a stack of the required size.</summary>
    [Fact]
    public async Task EveryKindOfThreadHasTheRequiredAlternateStack()
    {
        var sizes = new System.Collections.Concurrent.ConcurrentBag<long> { SignalStacks.CurrentThread };
        await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() => sizes.Add(SignalStacks.CurrentThread))));
        var dedicated = new Thread(() => sizes.Add(SignalStacks.CurrentThread));
        dedicated.Start();
        dedicated.Join();

        Assert.All(sizes, size => Assert.True(size >= SignalStacks.Required, $"A thread has a {size}-byte alternate signal stack"));
    }

    /// <summary>
    /// Loading Proton's cryptography moves the runtime's suspension signal onto the alternate stack. If a later Go runtime
    /// stops doing so, this fails, and whether the preloaded library is still needed is reviewed.
    /// </summary>
    [Fact]
    public void ProtonCryptographyMovesTheSuspensionSignalOntoTheAlternateStack()
    {
        using var key = PgpPrivateKey.Generate("Signal stack", "signal-stack@example.invalid", KeyGenerationAlgorithm.Default);

        Assert.True(SignalStacks.SuspensionSignalOnAlternateStack);
    }

    /// <summary>
    /// Threads that start and end give back both alternate stacks: the replacement the preloaded library installed and
    /// the smaller one the runtime allocated and believes it installed.
    /// </summary>
    [Fact]
    public void ThreadsThatEndReturnTheirAlternateStacks()
    {
        var before = (Replacement: GuardedMappings(SignalStacks.Required), Runtime: GuardedMappings(RuntimeStack));
        for (var batch = 0; batch < 50; batch++)
        {
            var threads = Enumerable.Range(0, 20).Select(_ => new Thread(() => GC.KeepAlive(SignalStacks.CurrentThread))).ToList();
            threads.ForEach(thread => thread.Start());
            threads.ForEach(thread => thread.Join());
        }

        Thread.Sleep(500);
        var after = (Replacement: GuardedMappings(SignalStacks.Required), Runtime: GuardedMappings(RuntimeStack));

        Assert.True(after.Replacement - before.Replacement < 20, $"Replacement stacks went from {before.Replacement} to {after.Replacement} over 1,000 threads");
        Assert.True(after.Runtime - before.Runtime < 20, $"Runtime stacks went from {before.Runtime} to {after.Runtime} over 1,000 threads");
    }

    /// <summary>
    /// Collections forced continuously while sixteen threads call into Proton's cryptography, the conditions under which
    /// the runtime's suspension handler overflowed a 16 KiB alternate stack, leave the process running.
    /// </summary>
    [Fact]
    public async Task CollectionsWhileThreadsCallIntoProtonCryptographyLeaveTheProcessRunning()
    {
        using var key = PgpPrivateKey.Generate("Signal stack", "signal-stack@example.invalid", KeyGenerationAlgorithm.Default);
        using var publicKey = key.ToPublic();
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        var encrypted = 0L;
        var workers = Enumerable.Range(0, 16).Select(_ => Task.Factory.StartNew(
            () =>
            {
                var plaintext = new byte[256];
                while (DateTime.UtcNow < until)
                {
                    PgpEncrypter.Encrypt(plaintext, publicKey);
                    Interlocked.Increment(ref encrypted);
                }
            },
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default)).ToArray();

        var collections = 0;
        while (DateTime.UtcNow < until)
        {
            GC.Collect(0, GCCollectionMode.Forced, blocking: true);
            collections++;
        }

        await Task.WhenAll(workers);
        Assert.True(collections > 100 && Interlocked.Read(ref encrypted) > 100, $"{collections} collections and {encrypted} encryptions ran");
    }

    /// <summary>
    /// The service started without the library refuses before it touches its state directory, and names what is missing;
    /// every session command starts the same way.
    /// </summary>
    [Fact]
    public async Task TheServiceRefusesToStartWithoutTheLibrary()
    {
        var state = Directory.CreateTempSubdirectory("drive-linux-unpreloaded-");
        try
        {
            var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "DriveLinux.Service"), ["serve", "--state", state.FullName, "--account", "test"])
            {
                RedirectStandardError = true,
                RedirectStandardOutput = true,
            };
            start.Environment.Remove("LD_PRELOAD");
            using var service = Process.Start(start)!;
            var error = await service.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
            await service.WaitForExitAsync(TestContext.Current.CancellationToken);

            Assert.Equal(Protocol.ExitCode(ResultClass.Refused), service.ExitCode);
            Assert.Contains("libdrivelinux_altstack.so", error, StringComparison.Ordinal);
            Assert.Empty(Directory.EnumerateFileSystemEntries(state.FullName));
        }
        finally
        {
            state.Delete(recursive: true);
        }
    }

    /// <summary>
    /// Counts the process's read-write mappings of exactly <paramref name="size"/> bytes that sit directly above a
    /// one-page inaccessible guard, the shape of an alternate signal stack.
    /// </summary>
    private static int GuardedMappings(long size)
    {
        var regions = File.ReadLines("/proc/self/maps").Select(line => line.Split(' ', 3)).Select(parts =>
        {
            var range = parts[0].Split('-');
            return (Start: long.Parse(range[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture), End: long.Parse(range[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture), Mode: parts[1]);
        }).ToList();

        return regions.Zip(regions.Skip(1)).Count(pair =>
            pair.First.Mode == "---p" && pair.First.End - pair.First.Start == Page &&
            pair.Second.Start == pair.First.End && pair.Second.Mode == "rw-p" && pair.Second.End - pair.Second.Start == size);
    }
}
