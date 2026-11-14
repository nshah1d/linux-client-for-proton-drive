using DriveLinux.Local;
using DriveLinux.Sync;
using DriveLinux.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Xunit;

namespace DriveLinux.Service.Tests;

/// <summary>
/// A directory for one test's sockets and state, under the system's temporary directory because a socket path may
/// hold at most 108 bytes.
/// </summary>
internal sealed class Place : IDisposable
{
    public Place()
    {
        Container = Path.Combine(Path.GetTempPath(), $"pdl-{Guid.NewGuid().ToString("N")[..12]}");
        Directory.CreateDirectory(Container);
    }

    public string Container { get; }

    public string State => Path.Combine(Container, "state");

    public string Socket(string name) => Path.Combine(Container, "run", $"{name}.sock");

    public void Dispose()
    {
        try
        {
            Directory.Delete(Container, recursive: true);
        }
        catch (IOException)
        {
            // A tree that cannot be removed, as one still holding a mount, is left behind.
        }
    }
}

/// <summary>
/// A driver over one real root and a synthetic remote, synchronised once. The remote and the state directory outlive a
/// restart, as Proton and the disk outlive the service.
/// </summary>
internal sealed class RunningDriver : IAsyncDisposable
{
    private readonly Place _place;
    private readonly SyntheticEventLog<string> _events;
    private readonly SyntheticRemoteInspector _inspector;

    private RunningDriver(Place place, SyncDriver driver, RootRegistry registry, SyntheticTree<string> tree, SyntheticFileSystemClient<string> remote, SyntheticEventLog<string> events, SyntheticRemoteInspector inspector)
    {
        _place = place;
        Driver = driver;
        Registry = registry;
        Tree = tree;
        Remote = remote;
        _events = events;
        _inspector = inspector;
    }

    public SyncDriver Driver { get; }

    public RootRegistry Registry { get; }

    public SyntheticTree<string> Tree { get; }

    public SyntheticFileSystemClient<string> Remote { get; }

    /// <summary>Gets the remote event source, whose whole reads delivered a test counts.</summary>
    public SyntheticEventLog<string> Events => _events;

    public RegisteredRoot Root => Registry.Roots().Single();

    public string RootPath => Path.Combine(_place.Container, "root");

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public static async Task<RunningDriver> StartAsync(Place place, IRemoteTrash? trash = null)
    {
        var rootPath = Path.Combine(place.Container, "root");
        Directory.CreateDirectory(rootPath);
        await File.WriteAllTextAsync(Path.Combine(rootPath, "a.txt"), "a", Cancel);
        Directory.CreateDirectory(place.State);
        long next = 0;
        var tree = new SyntheticTree<string>(() => $"link-{Interlocked.Increment(ref next)}", () => $"rev-{Interlocked.Increment(ref next)}", DateTime.UtcNow);
        var remote = new SyntheticFileSystemClient<string>("remote", tree, new RootInfo<string>(1, VolumeId: 1, tree.Root.Id) { IsEnabled = true }, false, true, true) { CommitsDuringTransfer = true };
        var inspector = new SyntheticRemoteInspector(tree, remote);
        var events = new SyntheticEventLog<string>(volumeId: 1)
        {
            // A difference handed over becomes the entry a feed change about its node gives, by the real source's rules.
            Resolve = difference => (tree.Find(difference.Id), tree.FindTrashed(difference.Id)) switch
            {
                (null, null) => new EventLogEntry<string>(EventLogChangeType.Deleted) { Id = difference.Id, ParentId = difference.Parent },
                (null, { } trashed) => remote.EntryFor(trashed, EventLogChangeType.Deleted),
                ({ } live, _) when inspector.NameUnreadableFor?.Invoke(live.Id) == true => null,
                ({ } live, _) => remote.EntryFor(live, EventLogChangeType.ChangedOrMoved),
            },
        };
        var running = await OpenAsync(place, tree, remote, events, inspector, trash);
        await running.Driver.RegisterAsync(LocalRootBinding.Probe(rootPath), "remote-root", Cancel);
        Assert.Equal(RootState.UpToDate, Assert.Single(await running.PassAsync()).State);
        return running;
    }

    /// <summary>Stops this driver cleanly and starts another over the same state directory and remote.</summary>
    public async Task<RunningDriver> RestartAsync()
    {
        await DisposeAsync();
        return await OpenAsync(_place, Tree, Remote, _events, _inspector);
    }

    public Task<IReadOnlyList<RootStatus>> PassAsync() => Driver.PassAsync(maxEnginePasses: 40, Cancel);

    /// <summary>Deletes a node on the web side, to Trash, and publishes the deletion.</summary>
    public void WebDelete(string relativePath)
    {
        var node = Tree.FindPath(Tree.Root, relativePath) ?? throw new InvalidOperationException($"No remote node at {relativePath}");
        var entry = Remote.EntryFor(node, EventLogChangeType.Deleted);
        Tree.Remove(node);
        _events.Push(entry);
    }

    public async ValueTask DisposeAsync()
    {
        await Driver.DisposeAsync();
        Registry.Dispose();
    }

    private static async Task<RunningDriver> OpenAsync(Place place, SyntheticTree<string> tree, SyntheticFileSystemClient<string> remote, SyntheticEventLog<string> events, SyntheticRemoteInspector inspector, IRemoteTrash? trash = null)
    {
        var registry = new RootRegistry(Path.Combine(place.State, "registry.sqlite"));
        var driver = new SyncDriver(place.State, registry, _ => new RemoteReplica(remote, events, tree.Root.Id, inspector, Trash: trash), NullLoggerFactory.Instance, TimeProvider.System);
        await driver.StartAsync(Cancel);
        return new RunningDriver(place, driver, registry, tree, remote, events, inspector);
    }
}
