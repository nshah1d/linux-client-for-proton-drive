using System.Diagnostics;
using DriveLinux.Testing;
using Xunit;
using static DriveLinux.Sync.Tests.DriverSteps;
using static DriveLinux.Sync.Tests.World;

namespace DriveLinux.Sync.Tests;

/// <summary>
/// Roots on real ext4 file systems held in image files on loop devices: the same drive unmounted and mounted again,
/// another drive at the same path, a block-level copy mounted beside its original, a file system outside the ext4
/// family, and a drive pulled out during a listing, an upload and a download. Mounting them needs root, so these run only
/// when DRIVE_LINUX_MOUNT_FIXTURES is 1, inside the private mount and network namespace the fixture runner provides; the
/// ordinary build skips them.
/// </summary>
public sealed class RealMountTests
{
    private static bool Enabled => Environment.GetEnvironmentVariable("DRIVE_LINUX_MOUNT_FIXTURES") == "1";

    /// <summary>
    /// The same file system unmounted and mounted again on another loop device is the registered source: nothing is sent
    /// or removed while it is away, and it reconnects without a rebind, read again whole, with nothing uploaded twice.
    /// </summary>
    [Fact]
    public async Task SameFileSystemMountedAgainReconnectsWithoutARebind()
    {
        Assert.SkipUnless(Enabled, "Real mount fixtures run only under the fixture runner");
        await using var world = new DriverWorld();
        using var disk = new LoopDisk(world.Container, "a");
        var path = world.RootPath("r");
        disk.Mount(path);
        var root = await SyncedAsync(world, ("a.txt", Content("a", 1)), ("d/b.txt", Content("b", 1)));
        var before = world.Driver!.LocalClient(root.Id).PinnedMount;

        disk.Unmount(path);
        var away = Assert.Single(await world.PassAsync());
        Assert.NotEqual(RootState.UpToDate, away.State);
        Assert.Empty(world.RemoteEffects(root));

        disk.Reattach();
        disk.Mount(path);
        File.WriteAllBytes(Path.Combine(path, "late.txt"), Content("late", 1));
        await SettleAsync(world, passes: 4);

        AssertSettled(world, root);
        Assert.NotEqual(before, world.Driver.LocalClient(root.Id).PinnedMount);
        Assert.Equal([("create-file", "late.txt")], world.RemoteEffects(root));
    }

    /// <summary>A different drive mounted at the root's path is refused, its files are neither sent nor removed, and the registered drive's return resumes the root.</summary>
    [Fact]
    public async Task DifferentDriveAtTheSamePathFailsClosed()
    {
        Assert.SkipUnless(Enabled, "Real mount fixtures run only under the fixture runner");
        await using var world = new DriverWorld();
        using var disk = new LoopDisk(world.Container, "a");
        using var other = new LoopDisk(world.Container, "b");
        var path = world.RootPath("r");
        disk.Mount(path);
        var root = await SyncedAsync(world, ("a.txt", Content("a", 1)));

        disk.Unmount(path);
        other.Mount(path);
        File.WriteAllBytes(Path.Combine(path, "foreign.txt"), Content("foreign", 1));
        for (var pass = 0; pass < 2; pass++)
        {
            Assert.Equal(RootState.StorageChanged, Assert.Single(await world.PassAsync()).State);
        }

        Assert.Empty(world.RemoteEffects(root));
        Assert.True(File.Exists(Path.Combine(path, "foreign.txt")));
        other.Unmount(path);

        disk.Mount(path);
        await SettleAsync(world, passes: 4);
        AssertSettled(world, root);
        Assert.Empty(world.RemoteEffects(root));
    }

    /// <summary>
    /// A block-level copy mounted beside the original, here at a path with a space in it, makes the source ambiguous and
    /// the root waits with nothing sent; once the copy is gone the root carries on.
    /// </summary>
    [Fact]
    public async Task CopyMountedBesideItsOriginalIsAmbiguous()
    {
        Assert.SkipUnless(Enabled, "Real mount fixtures run only under the fixture runner");
        await using var world = new DriverWorld();
        using var disk = new LoopDisk(world.Container, "a");
        var path = world.RootPath("r");
        disk.Mount(path);
        var root = await SyncedAsync(world, ("a.txt", Content("a", 1)));

        using var copy = disk.CopyWhileMounted();
        var copyPath = Path.Combine(world.Container, "copy mount");
        Directory.CreateDirectory(copyPath);
        copy.Mount(copyPath);
        File.WriteAllBytes(Path.Combine(path, "b.txt"), Content("b", 1));
        var status = Assert.Single(await world.PassAsync());
        Assert.Equal(RootState.StorageAmbiguous, status.State);
        Assert.Empty(world.RemoteEffects(root));

        copy.Unmount(copyPath);
        await SettleAsync(world, passes: 4);
        AssertSettled(world, root);
        Assert.Equal([("create-file", "b.txt")], world.RemoteEffects(root));
    }

    /// <summary>
    /// A file system outside the ext4 family is refused at registration even when it reports inode generations, because
    /// what its identifier means has not been established.
    /// </summary>
    [Fact]
    public void FileSystemOutsideTheExt4FamilyIsRefused()
    {
        Assert.SkipUnless(Enabled, "Real mount fixtures run only under the fixture runner");
        var container = Path.Combine(AppContext.BaseDirectory, "real-mounts", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(container);
        try
        {
            using var disk = new LoopDisk(container, "x", fileSystem: "xfs");
            var path = Path.Combine(container, "mounted");
            disk.Mount(path);
            try
            {
                var refusal = Assert.Throws<DriveLinux.Local.LocalRootException>(() => DriveLinux.Local.LocalRootBinding.Probe(path));

                // XFS_SUPER_MAGIC, the type statfs reports for XFS: https://man7.org/linux/man-pages/man2/statfs.2.html
                Assert.Contains("file system type 0x58465342", refusal.Message, StringComparison.Ordinal);
                Assert.Contains("ext4-family file systems (0xef53) only", refusal.Message, StringComparison.Ordinal);
            }
            finally
            {
                disk.Unmount(path);
            }
        }
        finally
        {
            Directory.Delete(container, recursive: true);
        }
    }

    /// <summary>A drive pulled out while the root is being listed sends no removal for what the listing could not see, and the root converges when it returns.</summary>
    [Fact]
    public async Task DrivePulledDuringAListingRemovesNothing()
    {
        Assert.SkipUnless(Enabled, "Real mount fixtures run only under the fixture runner");
        await using var world = new DriverWorld();
        using var disk = new LoopDisk(world.Container, "a");
        var path = world.RootPath("r");
        disk.Mount(path);
        var root = await SyncedAsync(world, ("d/a.txt", Content("a", 1)), ("e/b.txt", Content("b", 1)));

        File.WriteAllBytes(Path.Combine(path, "d/new.txt"), Content("new", 1));
        await world.RestartDriverAsync();
        await PullAtAsync(world, disk, path, "local:enumerate:before:e");

        Assert.DoesNotContain(world.RemoteEffects(root), effect => effect.Operation is "trash" or "delete");
        await ReconnectAndSettleAsync(world, disk, path);
        AssertSettled(world, root);
        Assert.Equal(2 + 1, world.RemoteTree(root).Snapshot().Count(entry => entry.Value != "dir"));
    }

    /// <summary>
    /// A drive pulled out while a file is being uploaded commits nothing read across the removal; after it returns the file
    /// is uploaded once with its exact content.
    /// </summary>
    [Fact]
    public async Task DrivePulledDuringAnUploadCommitsNothingReadAcrossIt()
    {
        Assert.SkipUnless(Enabled, "Real mount fixtures run only under the fixture runner");
        await using var world = new DriverWorld();
        using var disk = new LoopDisk(world.Container, "a");
        var path = world.RootPath("r");
        disk.Mount(path);
        var root = await SyncedAsync(world, ("kept.txt", Content("kept", 1)));

        File.WriteAllBytes(Path.Combine(path, "up.bin"), Content("up", 1, 512 * 1024));
        await PullAtAsync(world, disk, path, "local:read:opened:up.bin");

        Assert.Null(world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "up.bin"));
        await ReconnectAndSettleAsync(world, disk, path);
        AssertSettled(world, root);
        Assert.Single(world.RemoteEffects(root), effect => effect == ("create-file", "up.bin"));
        Assert.Equal(Content("up", 1, 512 * 1024), world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "up.bin")!.Content);
    }

    /// <summary>
    /// A drive pulled out as a download is about to be placed writes nothing to it and leaves no temporary file; after it
    /// returns the file is downloaded once.
    /// </summary>
    [Fact]
    public async Task DrivePulledDuringADownloadWritesNothing()
    {
        Assert.SkipUnless(Enabled, "Real mount fixtures run only under the fixture runner");
        await using var world = new DriverWorld();
        using var disk = new LoopDisk(world.Container, "a");
        var path = world.RootPath("r");
        disk.Mount(path);
        var root = await SyncedAsync(world, ("kept.txt", Content("kept", 1)));

        world.WebAdd(root, "down.txt", Content("down", 1));
        await PullAtAsync(world, disk, path, "local:create-file:before:down.txt");

        Assert.DoesNotContain("local:create-file:after:down.txt", world.Points);
        await ReconnectAndSettleAsync(world, disk, path);
        AssertSettled(world, root);
        Assert.Equal(Content("down", 1), await File.ReadAllBytesAsync(Path.Combine(path, "down.txt"), Cancel));
        Assert.Empty(Directory.GetFiles(path, ".~*"));
        Assert.Single(world.Points, point => point == "local:create-file:after:down.txt");
    }

    /// <summary>
    /// A drive pulled out and plugged straight back in while a download waits to be placed: the root is the same source
    /// on a new mount, so the waiting download commits nothing; the next pass reads the root again and downloads once.
    /// </summary>
    [Fact]
    public async Task WorkFromBeforeAReconnectionCannotCommitAfterIt()
    {
        Assert.SkipUnless(Enabled, "Real mount fixtures run only under the fixture runner");
        await using var world = new DriverWorld();
        using var disk = new LoopDisk(world.Container, "a");
        var path = world.RootPath("r");
        disk.Mount(path);
        var root = await SyncedAsync(world, ("a.txt", Content("a", 1)));

        var done = false;
        world.CrashWhen = point =>
        {
            if (!done && point == "local:create-revision:before:a.txt")
            {
                done = true;
                disk.Detach(path);
                disk.Mount(path);
            }

            return false;
        };
        world.WebEdit(root, "a.txt", Content("a-web", 2));
        await world.PassAsync();

        Assert.True(done);
        Assert.DoesNotContain("local:create-revision:after:a.txt", world.Points);
        Assert.Equal(Content("a", 1), await File.ReadAllBytesAsync(Path.Combine(path, "a.txt"), Cancel));
        await SettleAsync(world, passes: 4);
        AssertSettled(world, root);
        Assert.Equal(Content("a-web", 2), await File.ReadAllBytesAsync(Path.Combine(path, "a.txt"), Cancel));
        Assert.Single(world.Points, point => point == "local:create-revision:after:a.txt");
        Assert.Empty(Directory.GetFiles(path, "*(# *"));
    }

    /// <summary>Detaches the drive at the first transition matching <paramref name="point"/>, as pulling it out does, and runs the pass it falls in.</summary>
    private static async Task PullAtAsync(DriverWorld world, LoopDisk disk, string path, string point)
    {
        var pulled = false;
        world.CrashWhen = candidate =>
        {
            if (!pulled && candidate.StartsWith(point, StringComparison.Ordinal))
            {
                pulled = true;
                disk.Detach(path);
            }

            return false;
        };

        await world.PassAsync();
        world.CrashWhen = null;
        Assert.True(pulled, $"the pass never reached {point}; it reached {string.Join(", ", world.Points.Distinct())}");
    }

    private static async Task ReconnectAndSettleAsync(DriverWorld world, LoopDisk disk, string path)
    {
        Assert.NotEqual(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        disk.Mount(path);
        await SettleAsync(world, passes: 4);
    }

    private static void AssertSettled(DriverWorld world, RegisteredRoot root)
    {
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
        Assert.DoesNotContain(world.Driver!.Journal.Attempts.All(root.Id), attempt => attempt.State is AttemptState.Uncertain or AttemptState.Dispatched);
    }

    /// <summary>
    /// A file system in an image file attached to a loop device, as a removable drive: mounted, unmounted cleanly,
    /// detached as if pulled out, or attached again on another loop device.
    /// </summary>
    private sealed class LoopDisk : IDisposable
    {
        private readonly string _image;
        private readonly HashSet<string> _mounts = new(StringComparer.Ordinal);
        private string _device;
        private bool _prepared;

        public LoopDisk(string directory, string name, string fileSystem = "ext4")
            : this(Path.Combine(directory, $"{name}.img"))
        {
            using (var image = File.Create(_image))
            {
                // A sparse image: mkfs.xfs refuses file systems below 300 MiB, and ext4 needs far less.
                image.SetLength((fileSystem == "ext4" ? 64L : 320L) * 1024 * 1024);
            }

            Run(fileSystem == "ext4" ? "mkfs.ext4" : $"mkfs.{fileSystem}", fileSystem == "ext4" ? ["-q", "-F", _image] : ["-q", "-f", _image]);
            _device = Attach();
        }

        private LoopDisk(string image)
        {
            _image = image;
            _device = string.Empty;
        }

        /// <summary>Copies the image block for block, after flushing, and attaches the copy to a loop device of its own.</summary>
        public LoopDisk CopyWhileMounted()
        {
            Run("sync", []);
            var copy = new LoopDisk(Path.ChangeExtension(_image, ".copy.img")) { _prepared = true };
            File.Copy(_image, copy._image);
            copy._device = copy.Attach();
            return copy;
        }

        public void Mount(string path)
        {
            Directory.CreateDirectory(path);
            Run("mount", ["-t", "auto", _device, path]);
            _mounts.Add(path);
            if (!_prepared)
            {
                // The empty lost+found mkfs creates would otherwise be synchronised as an ordinary folder.
                var lostFound = Path.Combine(path, "lost+found");
                if (Directory.Exists(lostFound))
                {
                    Directory.Delete(lostFound);
                }

                _prepared = true;
            }
        }

        public void Unmount(string path)
        {
            Run("umount", [path]);
            _mounts.Remove(path);
        }

        /// <summary>Detaches the mount at once while open handles keep working, as pulling the drive out appears until those handles close.</summary>
        public void Detach(string path)
        {
            Os.DetachMount(path);
            _mounts.Remove(path);
        }

        /// <summary>Attaches the image to a new loop device before releasing the old one, so the drive returns with another device number.</summary>
        public void Reattach()
        {
            var previous = _device;
            _device = Attach();
            Run("losetup", ["-d", previous]);
        }

        public void Dispose()
        {
            foreach (var path in _mounts)
            {
                Os.DetachMount(path);
            }

            Run("losetup", ["-d", _device]);
        }

        private string Attach() => Run("losetup", ["--find", "--show", _image]).Trim();

        private static string Run(string tool, string[] arguments)
        {
            var start = new ProcessStartInfo(tool) { RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var argument in arguments)
            {
                start.ArgumentList.Add(argument);
            }

            using var process = Process.Start(start) ?? throw new InvalidOperationException($"{tool} did not start");
            var output = process.StandardOutput.ReadToEnd();
            var error = process.StandardError.ReadToEnd();
            process.WaitForExit();
            return process.ExitCode == 0 ? output : throw new InvalidOperationException($"{tool} {string.Join(' ', arguments)} failed: {error.Trim()}");
        }
    }
}
