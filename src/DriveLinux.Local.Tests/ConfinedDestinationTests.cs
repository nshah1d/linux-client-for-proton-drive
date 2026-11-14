using System.Text;
using DriveLinux.Testing;
using Xunit;
using static DriveLinux.Local.Tests.TestTree;

namespace DriveLinux.Local.Tests;

/// <summary>
/// The confined destination that restores and exports write through: names that are not one component, destinations
/// reached through links or inside a root, a destination exchanged after it was opened, and writes that fail.
/// </summary>
[Collection(nameof(ProcessLimits))]
public sealed class ConfinedDestinationTests
{
    private static readonly byte[] Content = Encoding.UTF8.GetBytes("recovered bytes");

    /// <summary>A name that is not exactly one path component is refused, and nothing is written anywhere.</summary>
    [Theory]
    [InlineData("../escaped.txt")]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("a/b.txt")]
    [InlineData("/absolute.txt")]
    [InlineData("nul\0name")]
    [InlineData("")]
    public async Task NameThatIsNotOneComponentIsRefused(string name)
    {
        using var place = new Place();
        using var destination = ConfinedDestination.Open(place.Destination, []);

        var refusal = await Assert.ThrowsAsync<RecoveryActionException>(() => destination.WriteFileAsync(name, Write, null, Cancel));
        var folder = Assert.Throws<RecoveryActionException>(() => destination.CreateDirectory(name));

        Assert.Equal(("invalid_name", "invalid_name"), (refusal.Code, folder.Code));
        Assert.Equal(place.Before, place.Everything());
    }

    /// <summary>A folder a restore makes never takes write for its group or others, even under a umask that allows it, here none at all.</summary>
    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    public void RestoredFolderNeverTakesSharedWrite()
    {
        using var place = new Place();
        using var umask = Os.Umask(0);
        using var destination = ConfinedDestination.Open(place.Destination, []);

        using (destination.CreateDirectory("made"))
        {
        }

        Assert.Equal((UnixFileMode)0, File.GetUnixFileMode(Path.Combine(place.Destination, "made")) & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite));
    }

    /// <summary>A destination that does not exist, as one outside the service's reach appears to it, is refused as missing.</summary>
    [Fact]
    public void MissingDestinationIsRefusedAsMissing()
    {
        using var place = new Place();

        var refusal = Assert.Throws<RecoveryActionException>(() => ConfinedDestination.Open(place.Destination + "-missing", []));

        Assert.Equal("invalid_destination", refusal.Code);
        Assert.Contains("doesn't exist", refusal.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// A root that cannot be opened for any reason but its absence, here a path that loops back to itself, refuses the
    /// destination, because the destination can no longer be proved to lie outside it.
    /// </summary>
    [Fact]
    public void RootThatCannotBeReadRefusesTheDestination()
    {
        using var place = new Place();
        var looping = Path.Combine(place.Container, "looping");
        File.CreateSymbolicLink(looping, looping);

        var refusal = Assert.Throws<RecoveryActionException>(() => ConfinedDestination.Open(place.Destination, [looping]));

        Assert.Equal("roots_unreadable", refusal.Code);
    }

    /// <summary>A name longer than Linux allows is refused before anything is created.</summary>
    [Fact]
    public async Task OversizedNameIsRefused()
    {
        using var place = new Place();
        using var destination = ConfinedDestination.Open(place.Destination, []);

        var refusal = await Assert.ThrowsAsync<RecoveryActionException>(() => destination.WriteFileAsync(new string('x', 256), Write, null, Cancel));

        Assert.Equal("invalid_name", refusal.Code);
        Assert.Equal(place.Before, place.Everything());
    }

    /// <summary>A destination that is a symbolic link, or lies beneath one, is refused.</summary>
    [Fact]
    public void DestinationReachedThroughALinkIsRefused()
    {
        using var place = new Place();
        var link = Path.Combine(place.Container, "link");
        File.CreateSymbolicLink(link, place.Destination);

        Assert.Equal("invalid_destination", Assert.Throws<RecoveryActionException>(() => ConfinedDestination.Open(link, [])).Code);
        Directory.CreateDirectory(Path.Combine(place.Destination, "sub"));
        Assert.Equal("invalid_destination", Assert.Throws<RecoveryActionException>(() => ConfinedDestination.Open(Path.Combine(link, "sub"), [])).Code);
    }

    /// <summary>A destination that is a root, or lies inside one, is refused.</summary>
    [Fact]
    public void DestinationInsideARootIsRefused()
    {
        using var place = new Place();
        Directory.CreateDirectory(Path.Combine(place.Root, "deep", "inside"));

        foreach (var path in new[] { place.Root, Path.Combine(place.Root, "deep", "inside") })
        {
            Assert.Equal("destination_inside_root", Assert.Throws<RecoveryActionException>(() => ConfinedDestination.Open(path, [place.Root])).Code);
        }
    }

    /// <summary>A destination path that is not canonical is refused rather than resolved.</summary>
    [Theory]
    [InlineData("relative/path")]
    [InlineData("/tmp/../tmp")]
    [InlineData("/tmp/")]
    public void NonCanonicalDestinationIsRefused(string path) =>
        Assert.Equal("invalid_destination", Assert.Throws<RecoveryActionException>(() => ConfinedDestination.Open(path, [])).Code);

    /// <summary>
    /// A destination exchanged for a link into a root after it was opened is not followed: writes go on into the directory
    /// that was opened and proved.
    /// </summary>
    [Fact]
    public async Task DestinationExchangedAfterOpeningIsNotFollowed()
    {
        using var place = new Place();
        using var destination = ConfinedDestination.Open(place.Destination, [place.Root]);
        var moved = Path.Combine(place.Container, "moved");
        Directory.Move(place.Destination, moved);
        File.CreateSymbolicLink(place.Destination, place.Root);

        await destination.WriteFileAsync("f.txt", Write, null, Cancel);

        Assert.Equal(Content, await File.ReadAllBytesAsync(Path.Combine(moved, "f.txt"), Cancel));
        Assert.Empty(Directory.GetFileSystemEntries(place.Root));
    }

    /// <summary>
    /// A destination moved into a root after it was opened is proved again before anything is written: the file and the
    /// folder are both refused, and nothing lands in the root.
    /// </summary>
    [Fact]
    public async Task DestinationMovedIntoARootAfterOpeningIsRefused()
    {
        using var place = new Place();
        using var destination = ConfinedDestination.Open(place.Destination, [place.Root]);
        var inside = Path.Combine(place.Root, "inside");
        Directory.Move(place.Destination, inside);

        var file = await Assert.ThrowsAsync<RecoveryActionException>(() => destination.WriteFileAsync("f.txt", Write, null, Cancel));
        var folder = Assert.Throws<RecoveryActionException>(() => destination.CreateDirectory("made"));

        Assert.Equal(("destination_inside_root", "destination_inside_root"), (file.Code, folder.Code));
        Assert.Empty(Directory.GetFileSystemEntries(inside));
    }

    /// <summary>A root registered around a destination already open refuses the next write into it.</summary>
    [Fact]
    public async Task RootRegisteredAroundAnOpenDestinationIsRefused()
    {
        using var place = new Place();
        var roots = new List<string>();
        using var destination = ConfinedDestination.Open(place.Destination, roots);
        roots.Add(place.Container);

        var refusal = await Assert.ThrowsAsync<RecoveryActionException>(() => destination.WriteFileAsync("f.txt", Write, null, Cancel));

        Assert.Equal("destination_inside_root", refusal.Code);
        Assert.Empty(Directory.GetFileSystemEntries(place.Destination));
    }

    /// <summary>A write that fails partway, or arrives with the wrong digest, leaves no temporary file and no file under the name.</summary>
    [Fact]
    public async Task FailedWritesLeaveNothing()
    {
        using var place = new Place();
        using var destination = ConfinedDestination.Open(place.Destination, []);

        await Assert.ThrowsAsync<IOException>(() => destination.WriteFileAsync("cut.txt", async (stream, token) =>
        {
            await stream.WriteAsync(Content, token);
            throw new IOException("the source went away");
        }, null, Cancel));
        var mismatch = await Assert.ThrowsAsync<RecoveryActionException>(() => destination.WriteFileAsync("bad.txt", Write, new byte[20], Cancel));

        Assert.Equal("integrity_failure", mismatch.Code);
        Assert.Empty(Directory.GetFileSystemEntries(place.Destination));
    }

    /// <summary>A written file is published under its name with the digest of what was written, and nothing is ever replaced.</summary>
    [Fact]
    public async Task WrittenFileIsPublishedAndNeverReplaces()
    {
        using var place = new Place();
        using var destination = ConfinedDestination.Open(place.Destination, []);

        var (bytes, sha1) = await destination.WriteFileAsync("f.txt", Write, DriveLinux.Testing.Sha1.Of(Content), Cancel);
        var again = await Assert.ThrowsAsync<RecoveryActionException>(() => destination.WriteFileAsync("f.txt", Write, null, Cancel));

        Assert.Equal((long)Content.Length, bytes);
        Assert.Equal(DriveLinux.Testing.Sha1.Of(Content), sha1.ToArray());
        Assert.Equal("destination_occupied", again.Code);
        Assert.Equal(["f.txt"], Directory.GetFileSystemEntries(place.Destination).Select(Path.GetFileName));
    }

    /// <summary>
    /// A root reached through a bind mount, an alias no path string shows, is still refused: the identity walk compares
    /// the destination's directories with the root's by device and inode.
    /// </summary>
    [Fact]
    public void RootReachedThroughABindMountIsRefused()
    {
        using var place = new Place();
        var alias = Path.Combine(place.Container, "alias");
        Directory.CreateDirectory(alias);
        Directory.CreateDirectory(Path.Combine(place.Root, "inside"));
        if (!Mount("--bind", place.Root, alias))
        {
            Assert.Skip("Bind mounts need a mount namespace this run does not hold");
        }

        try
        {
            Assert.Equal("destination_inside_root", Assert.Throws<RecoveryActionException>(() => ConfinedDestination.Open(Path.Combine(alias, "inside"), [place.Root])).Code);
        }
        finally
        {
            Mount("-l", alias, null, unmount: true);
        }
    }

    /// <summary>
    /// A folder inside a root mounted on its own at another path is refused as a destination: walking up from it never
    /// meets the root's directory, so it is found by where it lies on its storage.
    /// </summary>
    [Fact]
    public void FolderOfARootReachedThroughABindMountOfItAloneIsRefused()
    {
        using var place = new Place();
        var inside = Path.Combine(place.Root, "inside");
        var alias = Path.Combine(place.Container, "alias");
        Directory.CreateDirectory(inside);
        Directory.CreateDirectory(alias);
        Os.BindMount(inside, alias);
        try
        {
            Assert.Equal("destination_inside_root", Assert.Throws<RecoveryActionException>(() => ConfinedDestination.Open(alias, [place.Root])).Code);
            using var beside = ConfinedDestination.Open(place.Destination, [place.Root]);
        }
        finally
        {
            Os.Unmount(alias);
        }
    }

    private static bool Mount(string option, string source, string? target, bool unmount = false)
    {
        var start = new System.Diagnostics.ProcessStartInfo(unmount ? "umount" : "mount") { RedirectStandardError = true, RedirectStandardOutput = true };
        start.ArgumentList.Add(option);
        start.ArgumentList.Add(source);
        if (target is not null)
        {
            start.ArgumentList.Add(target);
        }

        try
        {
            using var process = System.Diagnostics.Process.Start(start)!;
            process.WaitForExit();
            return process.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static async Task Write(Stream stream, CancellationToken cancellationToken) => await stream.WriteAsync(Content, cancellationToken);

    /// <summary>A destination beside a stand-in root, and a record of everything in the container when the test began.</summary>
    private sealed class Place : IDisposable
    {
        public Place()
        {
            Container = Path.Combine(Path.GetTempPath(), $"pdl-confined-{Guid.NewGuid():N}");
            Destination = Path.Combine(Container, "destination");
            Root = Path.Combine(Container, "root");
            Directory.CreateDirectory(Destination);
            Directory.CreateDirectory(Root);
            Before = Everything();
        }

        public string Container { get; }

        public string Destination { get; }

        public string Root { get; }

        public string[] Before { get; }

        public string[] Everything() =>
            [.. Directory.GetFileSystemEntries(Path.GetDirectoryName(Container)!).Where(path => path.StartsWith(Container, StringComparison.Ordinal))
                .Concat(Directory.GetFileSystemEntries(Container, "*", SearchOption.AllDirectories)).Order(StringComparer.Ordinal)];

        public void Dispose() => Directory.Delete(Container, recursive: true);
    }
}
