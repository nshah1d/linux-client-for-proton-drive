using System.Security.Cryptography;
using DriveLinux.Local.Native;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Xunit;

namespace DriveLinux.Local.Tests;

/// <summary>
/// A fresh root on the build machine's own file system with a client bound to it. Roots live beside the test binaries,
/// which the build tree replaces on every build.
/// </summary>
internal sealed class TestTree : IDisposable
{
    private static readonly string Base = Path.Combine(AppContext.BaseDirectory, "test-roots");

    /// <param name="time">The clock the recovery area reads, the system's unless a test steps its own.</param>
    public TestTree(TimeProvider? time = null)
    {
        Container = Path.Combine(Base, Guid.NewGuid().ToString("N"));
        RootPath = Path.Combine(Container, "root");
        Directory.CreateDirectory(RootPath);
        Binding = LocalRootBinding.Probe(RootPath);
        RootInfo = new RootInfo<long>(Id: 1, VolumeId: 1, NodeId: Binding.RootNodeId);
        Coverage = new CoverageReport();
        Client = new LinuxFileSystemClient(Binding, RootInfo, Coverage, new RecoveryArea(time ?? TimeProvider.System));
    }

    public string Container { get; }

    public string RootPath { get; }

    public LocalRootBinding Binding { get; }

    public RootInfo<long> RootInfo { get; }

    public CoverageReport Coverage { get; }

    public LinuxFileSystemClient Client { get; }

    public long RootId => Binding.RootNodeId;

    public static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public NodeInfo<long> RootNode => NodeInfo<long>.Directory().WithId(RootId).WithRoot(RootInfo);

    public static NodeInfo<long> FileAt(string relativePath) => NodeInfo<long>.File().WithPath(relativePath).WithName(Path.GetFileName(relativePath));

    public static NodeInfo<long> DirectoryAt(string relativePath) => NodeInfo<long>.Directory().WithPath(relativePath).WithName(Path.GetFileName(relativePath));

    public string Full(string relativePath) => Path.Combine(RootPath, relativePath);

    public void Write(string relativePath, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Full(relativePath))!);
        File.WriteAllText(Full(relativePath), content);
    }

    /// <summary>
    /// Returns once the file system stamps a change later than the last one made to a file, which a file beside the root
    /// shows by being written until it does.
    /// </summary>
    public async Task PastLastChangeAsync(string path)
    {
        var last = ChangedAt(path);
        var clock = Path.Combine(Container, "clock");
        do
        {
            await File.WriteAllTextAsync(clock, "tick", Cancel);
        }
        while (ChangedAt(clock) <= last);
    }

    public Task<NodeInfo<long>> FileInfoAsync(string relativePath) => Client.GetInfoAsync(FileAt(relativePath), Cancel);

    public Task<NodeInfo<long>> DirectoryInfoAsync(string relativePath) => Client.GetInfoAsync(DirectoryAt(relativePath), Cancel);

    public async Task<List<NodeInfo<long>>> ListAsync(NodeInfo<long> directory)
    {
        var children = new List<NodeInfo<long>>();
        await foreach (var child in Client.EnumerateAsync(directory, Cancel))
        {
            children.Add(child);
        }

        return children;
    }

    public string[] TemporaryFiles(string relativeDirectory = "") =>
        Directory.GetFiles(Path.Combine(RootPath, relativeDirectory), ".~*-Temp-*.tmp").Select(Path.GetFileName).ToArray()!;

    public static async Task<FileSystemErrorCode> FailureOf(Func<Task> request)
    {
        var failure = await Assert.ThrowsAsync<FileSystemClientException<long>>(request);
        return failure.ErrorCode;
    }

    public static FileContentChecksum VerifiedSha1(byte[] content) => new() { Sha1 = Sha1Of(content), Sha1Verified = true };

    /// <summary>SHA-1 is the digest Proton records for file content, so the tests compare against it.</summary>
    public static byte[] Sha1Of(byte[] content)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        hash.AppendData(content);
        return hash.GetHashAndReset();
    }

    private static DateTime ChangedAt(string path)
    {
        using var handle = File.OpenHandle(path);
        return Linux.Stat(handle).ChangedUtc;
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Container, recursive: true);
        }
        catch (IOException)
        {
            // A test that failed with a mount still in place leaves its tree; the next build replaces the directory.
        }
    }
}
