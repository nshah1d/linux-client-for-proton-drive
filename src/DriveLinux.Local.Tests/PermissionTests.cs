using System.Buffers.Binary;
using System.Text;
using DriveLinux.Local.Native;
using DriveLinux.Testing;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Xunit;
using static DriveLinux.Local.Tests.TestTree;

namespace DriveLinux.Local.Tests;

/// <summary>
/// The permissions of downloaded files: owner-only while written, the replaced file's own permissions for a revision,
/// and for a new file what an ordinary program creating it in that directory would get, a default ACL included, without
/// write for its group or others unless that ACL grants it.
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
[Collection(nameof(ProcessLimits))]
public sealed class PermissionTests
{
    private const string AccessAcl = "system.posix_acl_access";
    private const string DefaultAcl = "system.posix_acl_default";

    private static readonly byte[] Content = Encoding.UTF8.GetBytes("private bytes");

    /// <summary>The temporary file holding a download's plaintext is readable by its owner alone while it is written.</summary>
    [Fact]
    public async Task TemporaryFileIsOwnerOnlyWhileWritten()
    {
        using var tree = new TestTree();

        await using var revision = await tree.Client.CreateFileAsync(FileAt("new.txt").WithParentId(tree.RootId), null, null!, null!, null, Cancel);
        await revision.WriteContentAsync(new MemoryStream(Content), FileContentChecksum.Empty, Cancel);

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(tree.Full(Assert.Single(tree.TemporaryFiles()))));
    }

    /// <summary>A revision of a restrictive file keeps its mode, whatever the process's umask.</summary>
    [Theory]
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserWrite)]
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead)]
    [InlineData(UnixFileMode.UserRead)]
    public async Task RevisionKeepsTheReplacedFilesMode(UnixFileMode mode)
    {
        using var tree = new TestTree();
        tree.Write("f.txt", "old");
        File.SetUnixFileMode(tree.Full("f.txt"), mode);

        await ReviseAsync(tree, "f.txt");

        Assert.Equal(Content, await File.ReadAllBytesAsync(tree.Full("f.txt"), Cancel));
        Assert.Equal(mode, File.GetUnixFileMode(tree.Full("f.txt")));
    }

    /// <summary>A revision of a file with an access ACL keeps the ACL as well as the mode.</summary>
    [Fact]
    public async Task RevisionKeepsTheReplacedFilesAcl()
    {
        using var tree = new TestTree();
        tree.Write("f.txt", "old");
        var acl = Acl((UserObject, 6, Undefined), (GroupObject, 4, Undefined), (Group, 4, OwnGroup()), (Mask, 4, Undefined), (Other, 0, Undefined));
        SetAttribute(tree.Full("f.txt"), AccessAcl, acl);

        await ReviseAsync(tree, "f.txt");

        Assert.Equal(acl, GetAttribute(tree.Full("f.txt"), AccessAcl));
    }

    /// <summary>
    /// A revision of a file without an access ACL, in a directory whose default ACL names a group, takes no ACL: the
    /// temporary file the kernel gave that ACL to loses it, so no entry the original lacked reads the revision. The entry
    /// names the process's own group because the tests' user namespace maps no other identifier; any named entry reaches
    /// the temporary file the same way.
    /// </summary>
    [Fact]
    public async Task RevisionOfAFileWithoutAnAclTakesNoneFromTheDirectorysDefault()
    {
        using var tree = new TestTree();
        Directory.CreateDirectory(tree.Full("shared"));
        tree.Write("shared/f.txt", "old");
        File.SetUnixFileMode(tree.Full("shared/f.txt"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
        SetAttribute(tree.Full("shared"), DefaultAcl, Acl((UserObject, 6, Undefined), (GroupObject, 4, Undefined), (Group, 4, OwnGroup()), (Mask, 4, Undefined), (Other, 0, Undefined)));
        Assert.Null(GetAttribute(tree.Full("shared/f.txt"), AccessAcl));

        await ReviseAsync(tree, "shared/f.txt");

        Assert.Equal(Content, await File.ReadAllBytesAsync(tree.Full("shared/f.txt"), Cancel));
        Assert.Null(GetAttribute(tree.Full("shared/f.txt"), AccessAcl));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead, File.GetUnixFileMode(tree.Full("shared/f.txt")));
    }

    /// <summary>
    /// A new file in a directory without a default ACL takes read and write for everyone, masked by the umask, and never
    /// write for its group or others, even under a umask that allows it, here none at all.
    /// </summary>
    [Fact]
    public async Task NewFileTakesTheOrdinaryModeUnderTheUmaskButNeverSharedWrite()
    {
        using var tree = new TestTree();
        using var umask = Os.Umask(0);

        await CreateAsync(tree, "new.txt");

        var mode = File.GetUnixFileMode(tree.Full("new.txt"));
        Assert.Equal((UnixFileMode)(0x1B6 & ~Linux.ProcessUmask() & ~0x12u), mode);
        Assert.Equal((UnixFileMode)0, mode & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite));
    }

    /// <summary>
    /// A new folder takes the ordinary mode masked by the umask, and never write for its group or others, even under a
    /// umask that allows it, here none at all.
    /// </summary>
    [Fact]
    public async Task NewFolderNeverTakesSharedWrite()
    {
        using var tree = new TestTree();
        using var umask = Os.Umask(0);

        await tree.Client.CreateDirectoryAsync(DirectoryAt("made").WithParentId(tree.RootId), Cancel);

        var mode = File.GetUnixFileMode(tree.Full("made"));
        Assert.Equal((UnixFileMode)(0x1FF & ~Linux.ProcessUmask() & ~0x12u), mode);
        Assert.Equal((UnixFileMode)0, mode & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite));
    }

    /// <summary>A new file in a directory with a default ACL takes the permissions the kernel gives a file created there.</summary>
    [Fact]
    public async Task NewFileInheritsTheDirectorysDefaultAcl()
    {
        using var tree = new TestTree();
        Directory.CreateDirectory(tree.Full("shared"));
        SetAttribute(tree.Full("shared"), DefaultAcl, Acl((UserObject, 6, Undefined), (GroupObject, 4, Undefined), (Other, 0, Undefined)));
        File.WriteAllText(tree.Full("shared/by-a-program.txt"), "made the ordinary way");

        await CreateAsync(tree, "shared/new.txt");

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead, File.GetUnixFileMode(tree.Full("shared/new.txt")));
        Assert.Equal(File.GetUnixFileMode(tree.Full("shared/by-a-program.txt")), File.GetUnixFileMode(tree.Full("shared/new.txt")));
        Assert.Equal(["by-a-program.txt", "new.txt"], Directory.GetFiles(tree.Full("shared")).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    private const ushort UserObject = 0x01;
    private const ushort GroupObject = 0x04;
    private const ushort Group = 0x08;
    private const ushort Mask = 0x10;
    private const ushort Other = 0x20;

    /// <summary>The identifier of an entry that names no particular user or group.</summary>
    private const uint Undefined = uint.MaxValue;

    private static async Task ReviseAsync(TestTree tree, string path)
    {
        var original = await tree.FileInfoAsync(path);
        await using var revision = await tree.Client.CreateRevisionAsync(original, Content.Length, original.LastWriteTimeUtc, null, null!, null!, null, Cancel);
        await revision.WriteContentAsync(new MemoryStream(Content), FileContentChecksum.Empty, Cancel);
        await revision.FinishAsync(FileContentChecksum.Empty, Cancel);
    }

    private static async Task CreateAsync(TestTree tree, string path)
    {
        var parent = Path.GetDirectoryName(path) is { Length: > 0 } folder ? (await tree.Client.GetInfoAsync(NodeInfo<long>.Directory().WithPath(folder).WithName(folder), Cancel)).Id : tree.RootId;
        await using var revision = await tree.Client.CreateFileAsync(FileAt(path).WithParentId(parent), null, null!, null!, null, Cancel);
        await revision.WriteContentAsync(new MemoryStream(Content), FileContentChecksum.Empty, Cancel);
        await revision.FinishAsync(FileContentChecksum.Empty, Cancel);
    }

    /// <summary>A POSIX ACL as the kernel stores it in an extended attribute: version 2, then each entry's tag, permissions and identifier.</summary>
    private static byte[] Acl(params (ushort Tag, ushort Permissions, uint Id)[] entries)
    {
        var acl = new byte[4 + (8 * entries.Length)];
        BinaryPrimitives.WriteUInt32LittleEndian(acl, 2);
        for (var index = 0; index < entries.Length; index++)
        {
            var entry = acl.AsSpan(4 + (8 * index));
            BinaryPrimitives.WriteUInt16LittleEndian(entry, entries[index].Tag);
            BinaryPrimitives.WriteUInt16LittleEndian(entry[2..], entries[index].Permissions);
            BinaryPrimitives.WriteUInt32LittleEndian(entry[4..], entries[index].Id);
        }

        return acl;
    }

    private static uint OwnGroup() =>
        uint.Parse(File.ReadLines("/proc/self/status").First(line => line.StartsWith("Gid:", StringComparison.Ordinal)).Split('\t', StringSplitOptions.RemoveEmptyEntries)[1], System.Globalization.CultureInfo.InvariantCulture);

    private static void SetAttribute(string path, string name, byte[] value)
    {
        using var handle = Linux.OpenAt(null, path, Linux.OpenReadOnly | Linux.OpenPathOnly | Linux.OpenCloseOnExec, 0);
        Linux.SetAttribute(handle, name, value);
    }

    private static byte[]? GetAttribute(string path, string name)
    {
        using var handle = Linux.OpenAt(null, path, Linux.OpenReadOnly | Linux.OpenPathOnly | Linux.OpenCloseOnExec, 0);
        return Linux.GetAttribute(handle, name);
    }
}
