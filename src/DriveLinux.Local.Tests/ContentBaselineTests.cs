using DriveLinux.Local.Native;
using Xunit;

namespace DriveLinux.Local.Tests;

/// <summary>
/// Where the stamp of a file's content starts, and what a baseline stored by a version that started every stamp at zero is
/// still taken for.
/// </summary>
public sealed class ContentBaselineTests
{
    private static readonly DateTime Pinned = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>An ordinary file's times are the same, so its identifier is no longer than its size and time need.</summary>
    [Fact]
    public async Task AnOrdinaryFileStartsAtZero()
    {
        using var tree = new TestTree();
        tree.Write("f.txt", "aaaa");

        Assert.EndsWith(":0", (await tree.FileInfoAsync("f.txt")).RevisionId, StringComparison.Ordinal);
    }

    /// <summary>A file given an earlier time starts at the nanoseconds between that time and the moment it was given it.</summary>
    [Fact]
    public async Task AFileGivenAnEarlierTimeStartsAtItsDistanceFromIt()
    {
        using var tree = new TestTree();
        tree.Write("f.txt", "aaaa");
        File.SetLastWriteTimeUtc(tree.Full("f.txt"), Pinned);
        var (size, modified, changed) = TimesOf(tree, "f.txt");

        Assert.Equal($"{size}:{modified}:{changed - modified}", (await tree.FileInfoAsync("f.txt")).RevisionId);
    }

    /// <summary>
    /// A file the watcher saw written starts where a listing would start it, so one put in place of another is told from it
    /// on a file system that records no birth time as well.
    /// </summary>
    [Fact]
    public async Task AFileFirstMetByAWriteStartsAtTheSameDistance()
    {
        using var tree = new TestTree();
        tree.Write("f.txt", "aaaa");
        File.SetLastWriteTimeUtc(tree.Full("f.txt"), Pinned);
        var (size, modified, changed) = TimesOf(tree, "f.txt");
        var listed = await tree.FileInfoAsync("f.txt");
        tree.Client.ContentBaselines.Forget(listed.Id);
        using var handle = File.OpenHandle(tree.Full("f.txt"));
        var written = tree.Client.Content.Advance(listed.Id, Linux.Stat(handle));

        Assert.Equal($"{size}:{modified}:{changed - modified}", written);
        Assert.Equal(listed.RevisionId, written);
    }

    /// <summary>
    /// A file that took its time from another, held at stamp zero with no digest, may be one whose replacement was never
    /// noticed. It is met anew, once, so the engine is told of content it has not been told of.
    /// </summary>
    [Fact]
    public async Task AFileThatMayHaveReplacedAnotherUnnoticedIsMetAnewOnce()
    {
        using var tree = new TestTree();
        tree.Write("f.txt", "aaaa");
        File.SetLastWriteTimeUtc(tree.Full("f.txt"), Pinned);
        var held = await StoredAtZeroAsync(tree, "f.txt", digest: null);
        var settled = 0;
        tree.Client.Content.WaitPastStamp = _ => settled++;

        var met = (await tree.FileInfoAsync("f.txt")).RevisionId;

        Assert.NotEqual(held, met);
        Assert.Equal(met, (await tree.FileInfoAsync("f.txt")).RevisionId);
        Assert.Equal(1, settled);
    }

    /// <summary>A file whose recorded digest shows its content was read keeps the identifier the engine holds, whatever its times.</summary>
    [Fact]
    public async Task AFileWithADigestKeepsTheIdentifierItWasStoredWith()
    {
        using var tree = new TestTree();
        tree.Write("f.txt", "aaaa");
        File.SetLastWriteTimeUtc(tree.Full("f.txt"), Pinned);
        var held = await StoredAtZeroAsync(tree, "f.txt", TestTree.Sha1Of("aaaa"u8.ToArray()));

        Assert.Equal(held, (await tree.FileInfoAsync("f.txt")).RevisionId);
    }

    /// <summary>
    /// A file no older than its own time replaced nothing of that time, though a rename has moved its status change time
    /// since, so it keeps the identifier the engine holds and a reorganised collection is not sent again by an upgrade.
    /// </summary>
    [Fact]
    public async Task ARenamedFileWithNoDigestKeepsTheIdentifierItWasStoredWith()
    {
        using var tree = new TestTree();
        tree.Write("f.txt", "aaaa");
        await tree.PastLastChangeAsync(tree.Full("f.txt"));
        File.Move(tree.Full("f.txt"), tree.Full("g.txt"));
        var held = await StoredAtZeroAsync(tree, "g.txt", digest: null);

        Assert.Equal(held, (await tree.FileInfoAsync("g.txt")).RevisionId);
    }

    /// <summary>Stores a file's baseline as it stands but at stamp zero, and returns the identifier the engine then holds.</summary>
    private static async Task<string> StoredAtZeroAsync(TestTree tree, string name, byte[]? digest)
    {
        var identity = (await tree.FileInfoAsync(name)).Id;
        var (size, modified, changed) = TimesOf(tree, name);
        Assert.True(changed > modified);
        tree.Client.ContentBaselines.Put(identity, new ContentBaseline(size, modified, changed, digest, Stamp: 0));
        return $"{size}:{modified}:0";
    }

    private static (long Size, long Modified, long Changed) TimesOf(TestTree tree, string name)
    {
        using var handle = File.OpenHandle(tree.Full(name));
        var stat = Linux.Stat(handle);
        return ((long)stat.Size, (stat.ModifiedSeconds * 1_000_000_000) + stat.ModifiedNanoseconds, (stat.ChangedSeconds * 1_000_000_000) + stat.ChangedNanoseconds);
    }
}
