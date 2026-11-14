using DriveLinux.Local;
using DriveLinux.Testing;
using Microsoft.Extensions.Logging;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Xunit;
using static DriveLinux.Sync.Tests.World;

namespace DriveLinux.Sync.Tests;

/// <summary>
/// Real local roots with one synthetic remote folder each, a registry and the driver over a shared state directory.
/// The registry, roots and remote replicas outlive a driver, as they outlive a service restart.
/// </summary>
internal sealed class DriverWorld : IAsyncDisposable
{
    private static readonly string Base = Path.Combine(AppContext.BaseDirectory, "driver-worlds");
    private readonly MemoryLoggerProvider _engineLog = new();
    private readonly LoggerFactory _loggerFactory;
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _uncleanStops = new();
    private readonly Dictionary<int, Remote> _remotes = [];
    private readonly List<IAsyncDisposable> _abandoned = [];
    private long _nextId;
    private int _generation;
    private int _crashes;
    private CancellationTokenSource _alive = new();

    public DriverWorld()
    {
        _loggerFactory = new LoggerFactory([_engineLog]);
        Container = Path.Combine(Base, Guid.NewGuid().ToString("N"));
        StateDirectory = Path.Combine(Container, "state");
        Directory.CreateDirectory(StateDirectory);
        Registry = new RootRegistry(Path.Combine(StateDirectory, "registry.sqlite"));
    }

    public string Container { get; }

    public string StateDirectory { get; private set; }

    public RootRegistry Registry { get; private set; }

    /// <summary>
    /// Gets or sets the test for the transition at which the running driver crashes. Every change, listing and read the
    /// engine makes on either side, and the deletion guard's preservation, passes a point named
    /// <c>side:operation:phase:path</c> through it, with phase <c>before</c> or <c>after</c>, <c>writing</c> as a
    /// transfer's content begins, <c>opened</c> as a file is open for reading, or, for a remote commit whose answer is
    /// lost, <c>lost</c>; a lookup by identity passes none.
    /// </summary>
    public Func<string, bool>? CrashWhen { get; set; }

    /// <summary>Gets every named transition the drivers reached, in order, for a test to show what it could have crashed at.</summary>
    public System.Collections.Concurrent.ConcurrentQueue<string> Points { get; } = new();

    /// <summary>Gets the copy of the state directory taken at the crash, until the driver is restarted over it.</summary>
    public string? CrashedState { get; private set; }

    /// <summary>Raised when a root's synthetic remote client is created, so a test can configure it before the first pass.</summary>
    public event Action<SyntheticFileSystemClient<string>>? RemoteClientReady;

    public SyncDriver? Driver { get; private set; }

    public int? SupportedFiles { get; set; }

    /// <summary>
    /// Gets or sets what stands in for the inotify watches the user may hold, for drivers started afterwards: folders are
    /// planned against it and each root's watcher is refused past it. The kernel's own when null.
    /// </summary>
    public Func<long?>? UserWatchLimit { get; set; }

    /// <summary>The gate the driver hands every root's listings; null, as in most tests, lists without pacing.</summary>
    public ListingGate? ListingGate { get; set; }

    /// <summary>Gets or sets what receives the start's lines, and any root that did not stop cleanly, of drivers started afterwards.</summary>
    public Action<string>? LifecycleLog { get; set; }

    /// <summary>
    /// Gets or sets whether a root may fail to stop cleanly in this world. A driver's stop reports such a root rather than
    /// raising it, so every other test fails on one here, with the engine's rollbacks, and a fault at a stop stays visible.
    /// </summary>
    public bool ToleratesUncleanStop { get; set; }

    /// <summary>Gets or sets whether the synthetic remote compares an upload with its digest before committing, as Proton's uploader does.</summary>
    public bool RemoteVerifiesDigests { get; set; } = true;

    /// <summary>
    /// Gets or sets whether the synthetic remote reports the client's own changes back through its change feed, as Proton's
    /// volume feed does, for remotes created afterwards.
    /// </summary>
    public bool RemoteEchoesOwnChanges { get; set; }

    /// <summary>
    /// Gets or sets whether drivers started afterwards see each root's event source without its hand-over, as a source that
    /// takes none, so every route that hands differences over reads the root whole instead.
    /// </summary>
    public bool EventsTakeNoHandOver { get; set; }

    /// <summary>Gets the account session every root's remote side runs under; a test ends it to sign the account out.</summary>
    public TestSession Session { get; } = new();

    /// <summary>Gets the state of every root's link to the remote; a test counts a failure to fail the link.</summary>
    public TestLink Link { get; } = new();

    public string RootPath(string name) => Path.Combine(Container, name);

    /// <summary>Registers a root through the driver, with its remote folder filled beforehand by <paramref name="fillRemote"/>.</summary>
    public async Task<RegisteredRoot> RegisterThroughDriverAsync(string name, Action<SyntheticTree<string>> fillRemote)
    {
        Directory.CreateDirectory(RootPath(name));
        // Registry identifiers are assigned in sequence, so the next root's remote replica can be prepared first.
        var nextId = Registry.Roots().Count + 1;
        RemoteFor(new RegisteredRoot(nextId, LocalRootBinding.Probe(RootPath(name)), string.Empty, Paused: false));
        fillRemote(_remotes[nextId].Tree);
        return await Driver!.RegisterAsync(LocalRootBinding.Probe(RootPath(name)), $"remote-root-{name}", Cancel).ConfigureAwait(false);
    }

    /// <summary>Path-to-digest map of a real local root, read directly from disk, without the recovery area.</summary>
    public SortedDictionary<string, string> LocalSnapshot(string name)
    {
        var root = RootPath(name);
        var map = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(root, entry);
            if (relative == RecoveryArea.FolderName || relative.StartsWith(RecoveryArea.FolderName + "/", StringComparison.Ordinal))
            {
                continue;
            }

            map[relative] = Directory.Exists(entry)
                ? "dir"
                : Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(entry)));
        }

        return map;
    }

    /// <summary>
    /// Registers a root through the driver against its synthetic remote's own root identity, as a real root records its
    /// remote folder's identity, so a folder inside it can be named by the identity its tree gives it.
    /// </summary>
    public async Task<(RegisteredRoot Root, SyntheticTree<string> Tree)> RegisterByTreeIdentityAsync(string name, Action<SyntheticTree<string>> fillRemote)
    {
        Directory.CreateDirectory(RootPath(name));
        var nextId = Registry.Roots().Count + 1;
        RemoteFor(new RegisteredRoot(nextId, LocalRootBinding.Probe(RootPath(name)), string.Empty, Paused: false));
        var tree = _remotes[nextId].Tree;
        fillRemote(tree);
        return (await Driver!.RegisterAsync(LocalRootBinding.Probe(RootPath(name)), tree.Root.Id, Cancel).ConfigureAwait(false), tree);
    }

    /// <summary>The identifier the registry gives the next root, which no root has held, retired ones included.</summary>
    public int NextRootId() => 1 + Registry.Roots().Select(root => root.Id).Concat(Registry.Retired().Select(root => root.Id)).DefaultIfEmpty(0).Max();

    /// <summary>
    /// Creates the synthetic remote folder the next root will be given, filled by <paramref name="fillRemote"/>, so a
    /// root can be added through a plan and its commit over a remote that already holds files.
    /// </summary>
    public SyntheticTree<string> PrepareNextRemote(string name, Action<SyntheticTree<string>> fillRemote)
    {
        Directory.CreateDirectory(RootPath(name));
        var nextId = NextRootId();
        RemoteFor(new RegisteredRoot(nextId, LocalRootBinding.Probe(RootPath(name)), string.Empty, Paused: false));
        fillRemote(_remotes[nextId].Tree);
        return _remotes[nextId].Tree;
    }

    /// <summary>The synthetic remote client of the root with this identifier, created beforehand by <see cref="PrepareNextRemote"/>.</summary>
    public SyntheticFileSystemClient<string> RemoteClient(int rootId) => _remotes[rootId].Client;

    public RegisteredRoot Register(string name)
    {
        Directory.CreateDirectory(RootPath(name));
        var remoteRootId = $"remote-root-{name}";
        return Registry.Register(LocalRootBinding.Probe(RootPath(name)), remoteRootId, DateTimeOffset.UtcNow);
    }

    public void Write(string root, string relativePath, byte[] content)
    {
        var path = Path.Combine(RootPath(root), relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
    }

    public async Task StartDriverAsync()
    {
        var generation = _generation;
        Driver = new SyncDriver(StateDirectory, Registry, root => RemoteFor(root, generation), _loggerFactory, TimeProvider.System)
        {
            SupportedFiles = SupportedFiles,
            UserWatchLimit = UserWatchLimit,
            ListingGate = ListingGate,
            LocalClientDecorator = local => new CrashingClient<long>(local, this, "local", generation),
            RemoteClientDecorator = remote => new CrashingClient<string>(remote, this, "engine-remote", generation),
        };
        Driver.DeletionGuardPreserved += () => Point("guard:preserved:after:", generation);
        Driver.Step = step => Point($"step:{step}:after:", generation);
        Driver.LifecycleLog = line =>
        {
            if (line.Contains(SyncDriver.UncleanStop, StringComparison.Ordinal))
            {
                _uncleanStops.Enqueue(line);
            }

            LifecycleLog?.Invoke(line);
        };
        await Driver.StartAsync(Cancel).ConfigureAwait(false);
    }

    /// <summary>Copies the state directory as it stands on disk, without SQLite's shared-memory index.</summary>
    public string CopyState()
    {
        var copy = Path.Combine(Container, $"state-copy-{++_crashes}");
        foreach (var file in Directory.EnumerateFiles(StateDirectory, "*", SearchOption.AllDirectories))
        {
            if (file.EndsWith("-shm", StringComparison.Ordinal))
            {
                continue;
            }

            var target = Path.Combine(copy, Path.GetRelativePath(StateDirectory, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }

        return copy;
    }

    /// <summary>Stops the driver cleanly and releases the registry, as the service does when it stops.</summary>
    public async Task StopDriverAsync()
    {
        await Driver!.DisposeAsync().ConfigureAwait(false);
        Driver = null;
        Registry.Dispose();
        RequireCleanStop();
    }

    /// <summary>Fails the test on a root that did not stop cleanly, once, naming what the engine rolled back.</summary>
    private void RequireCleanStop()
    {
        var unclean = _uncleanStops.ToArray();
        _uncleanStops.Clear();
        if (unclean.Length > 0 && !ToleratesUncleanStop && !_alive.IsCancellationRequested)
        {
            var rollbacks = _engineLog.Entries.Where(entry => entry.Contains("rolled", StringComparison.OrdinalIgnoreCase));
            throw new InvalidOperationException(string.Join(Environment.NewLine, [.. unclean, .. rollbacks]));
        }
    }

    /// <summary>Opens the registry in a state directory and starts a driver over it, as the service does when it starts.</summary>
    public async Task StartFromStateAsync(string stateDirectory)
    {
        StateDirectory = stateDirectory;
        Registry = new RootRegistry(Path.Combine(StateDirectory, "registry.sqlite"));
        await StartDriverAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Starts a new driver over the state copied at the crash, against the same local roots and remote replicas. The
    /// crashed driver is never asked to do anything again, and its clients refuse every request.
    /// </summary>
    public async Task RestartAfterCrashAsync()
    {
        _abandoned.Add(Driver!);
        _abandoned.Add(new DisposingRegistry(Registry));
        _generation++;
        StateDirectory = CrashedState ?? throw new InvalidOperationException("No crash has happened");
        CrashedState = null;
        Registry = new RootRegistry(Path.Combine(StateDirectory, "registry.sqlite"));
        _alive = new CancellationTokenSource();
        await StartDriverAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// A transition reached by the driver of a generation: a driver that has crashed fails every request, and the running
    /// driver crashes here if <see cref="CrashWhen"/> names the point.
    /// </summary>
    internal void Point(string point, int generation)
    {
        if (generation != _generation || _alive.IsCancellationRequested)
        {
            throw new CrashedException();
        }

        if (point.Length > 0)
        {
            Points.Enqueue(point);
        }

        if (CrashWhen?.Invoke(point) == true)
        {
            Crash();
            throw new CrashedException();
        }
    }

    public async Task RestartDriverAsync()
    {
        await Driver!.DisposeAsync().ConfigureAwait(false);
        RequireCleanStop();
        await StartDriverAsync().ConfigureAwait(false);
    }

    /// <summary>Runs one driver pass; a pass the crash cut short returns no statuses.</summary>
    public async Task<IReadOnlyList<RootStatus>> PassAsync()
    {
        using var running = CancellationTokenSource.CreateLinkedTokenSource(Cancel, _alive.Token);
        try
        {
            var statuses = await Driver!.PassAsync(maxEnginePasses: 40, running.Token).ConfigureAwait(false);
            foreach (var failed in statuses.Where(status => status.State == RootState.Failed))
            {
                TestContext.Current.TestOutputHelper?.WriteLine($"root {failed.RootId} failed: {failed.Reason}");
            }

            return statuses;
        }
        catch (OperationCanceledException) when (_alive.IsCancellationRequested)
        {
            return [];
        }
    }

    /// <summary>Adds a file on the web side and publishes its creation.</summary>
    public SyntheticNode<string> WebAdd(RegisteredRoot root, string name, byte[] content)
    {
        var remote = _remotes[root.Id];
        var node = remote.Tree.File(remote.Tree.Root, name, content);
        remote.Events.Push(remote.Client.EntryFor(node, EventLogChangeType.Created));
        return node;
    }

    /// <summary>Publishes an update for a node, live or trashed, as a delayed or replayed remote event would.</summary>
    public void PublishChanged(RegisteredRoot root, SyntheticNode<string> node)
    {
        var remote = _remotes[root.Id];
        remote.Events.Push(remote.Client.EntryFor(node, EventLogChangeType.Changed));
    }

    /// <summary>Publishes the same update for a node several times in one batch, as a feed that carries every change to it does.</summary>
    public void PublishChangedInOneBatch(RegisteredRoot root, SyntheticNode<string> node, int times)
    {
        var remote = _remotes[root.Id];
        remote.Events.Push([.. Enumerable.Repeat(remote.Client.EntryFor(node, EventLogChangeType.Changed), times)]);
    }

    /// <summary>Publishes an update for each of several nodes in one batch.</summary>
    public void PublishChangedInOneBatch(RegisteredRoot root, IEnumerable<SyntheticNode<string>> nodes)
    {
        var remote = _remotes[root.Id];
        remote.Events.Push([.. nodes.Select(node => remote.Client.EntryFor(node, EventLogChangeType.Changed))]);
    }

    /// <summary>Restores a node from the web's Trash to the root folder and publishes its return.</summary>
    public void WebRestore(RegisteredRoot root, SyntheticNode<string> node)
    {
        var remote = _remotes[root.Id];
        remote.Tree.Restore(node, remote.Tree.Root);
        remote.Events.Push(remote.Client.EntryFor(node, EventLogChangeType.Created));
    }

    /// <summary>Writes a new revision on the web side and publishes the change.</summary>
    public void WebEdit(RegisteredRoot root, string relativePath, byte[] content)
    {
        var remote = _remotes[root.Id];
        var node = remote.Tree.FindPath(remote.Tree.Root, relativePath) ?? throw new InvalidOperationException($"No remote node at {relativePath}");
        remote.Tree.Write(node, content);
        remote.Events.Push(remote.Client.EntryFor(node, EventLogChangeType.Changed));
    }

    /// <summary>
    /// Renames a node on the web side within its folder and publishes the change as Proton's metadata update, which the
    /// remote event client reports as changed or moved.
    /// </summary>
    public void WebRename(RegisteredRoot root, string relativePath, string newName)
    {
        var remote = _remotes[root.Id];
        var node = remote.Tree.FindPath(remote.Tree.Root, relativePath) ?? throw new InvalidOperationException($"No remote node at {relativePath}");
        remote.Tree.Move(node, node.Parent!, newName);
        remote.Events.Push(remote.Client.EntryFor(node, EventLogChangeType.ChangedOrMoved));
    }

    public SyntheticTree<string> RemoteTree(RegisteredRoot root) => _remotes[root.Id].Tree;

    public (string Operation, string Path)[] RemoteEffects(RegisteredRoot root) => _remotes[root.Id].TakeEffects();

    public SyntheticFileSystemClient<string> RemoteClient(RegisteredRoot root) => _remotes[root.Id].Client;

    public SyntheticRemoteInspector Inspector(RegisteredRoot root) => _remotes[root.Id].Inspector;

    public SyntheticEventLog<string> Events(RegisteredRoot root) => _remotes[root.Id].Events;

    public SyntheticRemoteTrash Trash(RegisteredRoot root) => _remotes[root.Id].Trash;

    /// <summary>Publishes the creation event Proton's event log carries for a node, whoever created it.</summary>
    public void PublishCreated(RegisteredRoot root, SyntheticNode<string> node)
    {
        var remote = _remotes[root.Id];
        remote.Events.Push(remote.Client.EntryFor(node, EventLogChangeType.Created));
    }

    /// <summary>Deletes a node on the web side, to Trash, and publishes the deletion event.</summary>
    public void WebDelete(RegisteredRoot root, string relativePath)
    {
        var remote = _remotes[root.Id];
        var node = remote.Tree.FindPath(remote.Tree.Root, relativePath) ?? throw new InvalidOperationException($"No remote node at {relativePath}");
        var entry = remote.Client.EntryFor(node, EventLogChangeType.Deleted);
        remote.Tree.Remove(node);
        remote.Events.Push(entry);
    }

    /// <summary>Reports a node as gone from where it was while it still stands on the remote, as a move out of view does.</summary>
    public void ReportMovedOutOfView(RegisteredRoot root, string relativePath)
    {
        var remote = _remotes[root.Id];
        var node = remote.Tree.FindPath(remote.Tree.Root, relativePath) ?? throw new InvalidOperationException($"No remote node at {relativePath}");
        remote.Events.Push(remote.Client.EntryFor(node, EventLogChangeType.DeletedOrMovedFrom));
    }

    /// <summary>Deletes several nodes on the web and reports them in one batch, as Proton's feed reports changes read together.</summary>
    public void WebDeleteTogether(RegisteredRoot root, IEnumerable<string> relativePaths)
    {
        var remote = _remotes[root.Id];
        var nodes = relativePaths.Select(path => remote.Tree.FindPath(remote.Tree.Root, path) ?? throw new InvalidOperationException($"No remote node at {path}")).ToList();
        var entries = nodes.Select(node => remote.Client.EntryFor(node, EventLogChangeType.Deleted)).ToArray();
        foreach (var node in nodes)
        {
            remote.Tree.Remove(node);
        }

        remote.Events.Push(entries);
    }

    public async ValueTask DisposeAsync()
    {
        Exception? uncleanStop = null;
        if (Driver is not null)
        {
            await Driver.DisposeAsync().ConfigureAwait(false);
            try
            {
                RequireCleanStop();
            }
            catch (InvalidOperationException exception)
            {
                // Raised only once the world below is released.
                uncleanStop = exception;
            }
        }

        // Crashed drivers are released only now, after every assertion, and their clients refuse any request.
        foreach (var abandoned in _abandoned)
        {
            await abandoned.DisposeAsync().ConfigureAwait(false);
        }

        Registry.Dispose();
        _loggerFactory.Dispose();
        try
        {
            Directory.Delete(Container, recursive: true);
        }
        catch (IOException)
        {
            // A world left behind is replaced with the test binaries on the next build.
        }

        if (uncleanStop is not null)
        {
            throw uncleanStop;
        }
    }

    private RemoteReplica RemoteFor(RegisteredRoot root) => RemoteFor(root, _generation);

    /// <summary>
    /// Copies the state directory exactly as it stands on disk, as a killed process leaves it, and cancels the running
    /// pass. SQLite's shared-memory index is left behind, as a reboot loses it; the database and its log are enough.
    /// </summary>
    private void Crash()
    {
        CrashWhen = null;
        CrashedState = CopyState();
        _alive.Cancel();
    }

    private bool CrashOnLostAnswer(string operation, string path)
    {
        if (CrashWhen?.Invoke($"remote:{operation}:lost:{path}") != true)
        {
            return false;
        }

        Points.Enqueue($"remote:{operation}:lost:{path}");
        Crash();
        return true;
    }

    private RemoteReplica RemoteFor(RegisteredRoot root, int generation)
    {
        if (!_remotes.TryGetValue(root.Id, out var remote))
        {
            var tree = new SyntheticTree<string>(() => $"link-{Interlocked.Increment(ref _nextId)}", () => $"rev-{Interlocked.Increment(ref _nextId)}", DateTime.UtcNow);
            var client = new SyntheticFileSystemClient<string>(
                $"remote-{root.Id}",
                tree,
                new RootInfo<string>(root.Id, VolumeId: 1, tree.Root.Id) { IsEnabled = true },
                readsExposeContentStream: false,
                writesVerifyChecksum: RemoteVerifiesDigests,
                deletionMovesToTrash: true)
            {
                CommitsDuringTransfer = true,
            };
            client.LoseResponseAfterCommit = CrashOnLostAnswer;
            var events = new SyntheticEventLog<string>(volumeId: 1);
            if (RemoteEchoesOwnChanges)
            {
                client.Echo = entry => events.Push(entry);
            }

            var trash = new SyntheticRemoteTrash(tree, node => events.Push(client.EntryFor(node, EventLogChangeType.Created)));
            var inspector = new SyntheticRemoteInspector(tree, client);

            // A difference handed over becomes the entry the real source gives for its node read by identity: deleted under
            // the folder it was seen in when the node is gone for good, deleted as it stood when it or a folder above it is
            // in Trash, none when its name cannot be read, and changed or moved, with its place and revision, otherwise.
            events.Resolve = difference => (tree.Find(difference.Id), tree.FindTrashed(difference.Id)) switch
            {
                (null, null) => new EventLogEntry<string>(EventLogChangeType.Deleted) { Id = difference.Id, ParentId = difference.Parent },
                (null, { } trashed) => client.EntryFor(trashed, EventLogChangeType.Deleted),
                ({ } live, _) when inspector.NameUnreadableFor?.Invoke(live.Id) == true => null,
                ({ } live, _) => client.EntryFor(live, EventLogChangeType.ChangedOrMoved),
            };
            remote = new Remote(tree, client, events, inspector, trash);
            _remotes[root.Id] = remote;
            RemoteClientReady?.Invoke(client);
        }

        IEventLogClient<string> source = EventsTakeNoHandOver ? new EventLogWithoutHandOver<string>(remote.Events) : remote.Events;
        return new RemoteReplica(new CrashingClient<string>(remote.Client, this, "remote", generation), source, remote.Tree.Root.Id, remote.Inspector, Trash: remote.Trash, Session: Session, Link: Link);
    }

    private sealed class Remote(SyntheticTree<string> tree, SyntheticFileSystemClient<string> client, SyntheticEventLog<string> events, SyntheticRemoteInspector inspector, SyntheticRemoteTrash trash)
    {
        private int _mark;

        public SyntheticRemoteTrash Trash { get; } = trash;

        public SyntheticRemoteInspector Inspector { get; } = inspector;

        public SyntheticTree<string> Tree { get; } = tree;

        public SyntheticFileSystemClient<string> Client { get; } = client;

        public SyntheticEventLog<string> Events { get; } = events;

        public (string Operation, string Path)[] TakeEffects()
        {
            var effects = Client.Effects.Skip(_mark).ToArray();
            _mark += effects.Length;
            return effects;
        }
    }
}

/// <summary>An account session whose end a test sets, as Proton refusing its refresh would.</summary>
internal sealed class TestSession : ISessionState
{
    public string? Ended { get; set; }
}

/// <summary>A link to the remote whose failures a test counts, as a read timing out over a dead link would.</summary>
internal sealed class TestLink : ILinkState
{
    public long Failures { get; set; }

    public string? LastFailure { get; set; }
}

/// <summary>
/// The driver over its roots: disposal waiting for work under way, starts and restarts, adoption at registration and the
/// registry's refusals, roots missing or replaced, the commit gate, reconciles, pass budgets, pausing, and one root
/// failing beside another.
/// </summary>
public sealed class DriverTests
{
    /// <summary>
    /// Disposing the driver while a pass is held in a transfer waits for that pass to end before any engine closes its
    /// databases, so the pass ends whole and the disposal raises nothing; a database closed under the running pass would
    /// race its open transaction.
    /// </summary>
    [Fact]
    public async Task DisposingTheDriverWaitsForThePassUnderWay()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        await world.StartDriverAsync();
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.RemoteClient(root).ReadGate = path =>
        {
            if (path != "big.txt")
            {
                return null;
            }

            reached.TrySetResult();
            return release.Task;
        };
        world.RemoteTree(root).File(world.RemoteTree(root).Root, "big.txt", "big"u8.ToArray());

        var passing = world.PassAsync();
        await reached.Task.WaitAsync(TimeSpan.FromMinutes(2), Cancel);
        var disposing = world.Driver!.DisposeAsync().AsTask();
        await Task.Delay(TimeSpan.FromSeconds(1), Cancel);
        var disposedWhilePassing = disposing.IsCompleted;
        release.SetResult();

        await disposing;
        Assert.False(disposedWhilePassing);
        await passing;
    }

    /// <summary>
    /// Disposing the driver while an admission is under way waits for it to settle before the journal closes. No root's
    /// step gate holds an admission, so the admissions lock alone keeps the disposal from closing the journal beneath it.
    /// </summary>
    [Fact]
    public async Task DisposingTheDriverWaitsForAnAdmissionUnderWay()
    {
        await using var world = new DriverWorld();
        world.Register("r");
        await world.StartDriverAsync();
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        world.CrashWhen = point =>
        {
            if (point == "step:set_bandwidth:admitted:after:" && reached.TrySetResult())
            {
                release.Wait(TimeSpan.FromMinutes(2), Cancel);
            }

            return false;
        };

        var admitting = Task.Run(() => world.Driver!.AdmitSetBandwidthAsync(BandwidthLimits.Floor, 0, "bandwidth-held", "{}", "test", Cancel), Cancel);
        await reached.Task.WaitAsync(TimeSpan.FromMinutes(2), Cancel);
        var disposing = world.Driver!.DisposeAsync().AsTask();
        await Task.Delay(TimeSpan.FromSeconds(1), Cancel);
        var disposedWhileAdmitting = disposing.IsCompleted;
        release.Set();

        Assert.False(disposedWhileAdmitting);
        Assert.Equal(OperationState.Completed, (await admitting).State);
        await disposing;
    }

    /// <summary>
    /// Disposing the driver while a pass starts a root that could not start before waits for that start to end. No root's
    /// step gate holds a start, so the driver's pass lock alone keeps the disposal from closing the journal and the stores
    /// beneath it.
    /// </summary>
    [Fact]
    public async Task DisposingTheDriverWaitsForARootStartingInAPass()
    {
        await using var world = new DriverWorld();
        world.Register("a");
        var later = world.Register("b");
        await world.StartDriverAsync();
        await world.PassAsync();
        await world.StopDriverAsync();
        var state = Path.Combine(world.StateDirectory, "roots", later.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Directory.Move(state, state + ".aside");
        File.WriteAllText(state, "a file where the root's state directory belongs");
        await world.StartFromStateAsync(world.StateDirectory);
        File.Delete(state);
        Directory.Move(state + ".aside", state);

        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        world.LifecycleLog = line =>
        {
            if (line.StartsWith($"root {later.Id} ", StringComparison.Ordinal) && line.Contains(": starting: ", StringComparison.Ordinal) && reached.TrySetResult())
            {
                release.Wait(TimeSpan.FromMinutes(2), Cancel);
            }
        };

        // The pass runs into the start without yielding, so it is run off the test's thread, which the hold would otherwise stop.
        var passing = Task.Run(world.PassAsync, Cancel);
        await reached.Task.WaitAsync(TimeSpan.FromMinutes(2), Cancel);
        var disposing = world.Driver!.DisposeAsync().AsTask();
        await Task.Delay(TimeSpan.FromSeconds(1), Cancel);
        var disposedWhileStarting = disposing.IsCompleted;
        release.Set();

        Assert.False(disposedWhileStarting);
        await disposing;
        await passing;
    }

    /// <summary>
    /// A download cut off as a killed process cuts it, its temporary file written and never committed or removed, leaves
    /// nothing behind once the service starts again; the file it was writing arrives whole from the remote.
    /// </summary>
    [Fact]
    public async Task TemporaryFileAKilledDownloadLeavesIsRemovedAtTheNextStart()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        await world.StartDriverAsync();
        await world.PassAsync();
        var abandoned = await world.Driver!.LocalClient(root.Id).CreateFileAsync(
            NodeInfo<long>.File().WithPath("late.bin").WithName("late.bin").WithParentId(root.Binding.RootNodeId), null, null!, null!, null, Cancel);
        await abandoned.WriteContentAsync(new MemoryStream(Content("late", 1)), FileContentChecksum.Empty, Cancel);
        Assert.Single(Directory.EnumerateFiles(world.RootPath("r"), ".~*"));

        await world.RestartDriverAsync();

        Assert.Empty(Directory.EnumerateFiles(world.RootPath("r"), ".~*"));
        world.WebAdd(root, "late.bin", Content("late", 1));
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
    }

    /// <summary>
    /// A file whose new revision the remote refuses as read-only, as the remote client refuses one for a Proton-native
    /// document's placeholder, fails alone: the failure is listed with the root pending, the local bytes stay, the remote
    /// copy keeps its content, and the root's other change still reaches the remote in the same pass.
    /// </summary>
    [Fact]
    public async Task AnEditTheRemoteRefusesAsReadOnlyFailsAloneAndTheRootCarriesOn()
    {
        await using var world = new DriverWorld();
        world.RemoteClientReady += client => client.RefusesRevisionsOf = name => name.EndsWith(".protondoc", StringComparison.Ordinal);
        var root = world.Register("r");
        await world.StartDriverAsync();
        await world.PassAsync();
        world.WebAdd(root, "Plan.protondoc", []);
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);

        var placeholder = Path.Combine(world.RootPath("r"), "Plan.protondoc");
        await File.WriteAllBytesAsync(placeholder, "typed"u8.ToArray(), Cancel);
        await File.WriteAllBytesAsync(Path.Combine(world.RootPath("r"), "beside.txt"), "beside"u8.ToArray(), Cancel);
        var status = Assert.Single(await world.PassAsync());

        var failure = Assert.Single(status.Failures);
        Assert.Equal(("Plan.protondoc", FileSystemErrorCode.ReadOnlyFile), (failure.Path, failure.Code));
        Assert.Equal(RootState.Pending, status.State);
        Assert.Equal("typed"u8.ToArray(), await File.ReadAllBytesAsync(placeholder, Cancel));
        var tree = world.RemoteTree(root);
        Assert.Empty(tree.FindPath(tree.Root, "Plan.protondoc")!.Content);
        Assert.Equal("beside"u8.ToArray(), tree.FindPath(tree.Root, "beside.txt")?.Content);
    }

    /// <summary>
    /// A placeholder written to and then emptied again is back in step with its document: its failure clears, the root
    /// settles up to date, and nothing is ever written to the remote document.
    /// </summary>
    [Fact]
    public async Task AnEmptiedPlaceholderComesBackInStepWithNothingSent()
    {
        await using var world = new DriverWorld();
        world.RemoteClientReady += client => client.RefusesRevisionsOf = name => name.EndsWith(".protondoc", StringComparison.Ordinal);
        var root = world.Register("r");
        await world.StartDriverAsync();
        await world.PassAsync();
        world.WebAdd(root, "Plan.protondoc", []);
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        var placeholder = Path.Combine(world.RootPath("r"), "Plan.protondoc");
        await File.WriteAllBytesAsync(placeholder, "typed"u8.ToArray(), Cancel);
        Assert.Equal(FileSystemErrorCode.ReadOnlyFile, Assert.Single(Assert.Single(await world.PassAsync()).Failures).Code);

        await File.WriteAllBytesAsync(placeholder, [], Cancel);

        // The engine waits out a failed item's retry delay in real time before it reads the file again.
        var status = Assert.Single(await world.PassAsync());
        for (var pass = 0; pass < 20 && status.State != RootState.UpToDate; pass++)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), Cancel);
            status = Assert.Single(await world.PassAsync());
        }

        Assert.Equal(RootState.UpToDate, status.State);
        Assert.Empty(status.Failures);
        Assert.Empty(await File.ReadAllBytesAsync(placeholder, Cancel));
        Assert.DoesNotContain(world.RemoteEffects(root), effect => effect.Operation == "write-revision");
        var tree = world.RemoteTree(root);
        Assert.Empty(tree.FindPath(tree.Root, "Plan.protondoc")!.Content);
    }

    /// <summary>
    /// A downloaded file renamed on the web after a restart is renamed locally and never uploaded again: the download
    /// leaves the file's digest in its content baseline, so the status change the rename makes is judged by the bytes.
    /// </summary>
    [Fact]
    public async Task DownloadedFileRenamedOnTheWebAfterARestartUploadsNothing()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        await world.StartDriverAsync();
        await world.PassAsync();
        world.WebAdd(root, "web.bin", Content("web", 1));
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        Assert.Equal(Content("web", 1), await File.ReadAllBytesAsync(Path.Combine(world.RootPath("r"), "web.bin"), Cancel));
        world.RemoteEffects(root);

        await world.RestartDriverAsync();
        world.WebRename(root, "web.bin", "renamed.bin");
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        await world.RestartDriverAsync();
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);

        Assert.Equal(Content("web", 1), await File.ReadAllBytesAsync(Path.Combine(world.RootPath("r"), "renamed.bin"), Cancel));
        Assert.DoesNotContain(world.RemoteEffects(root), effect => effect.Operation is "write-revision" or "create-file");
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
    }

    /// <summary>
    /// A file adopted at registration because it was identical on both sides keeps the digest that proved it, so a web
    /// rename after a restart moves it locally and uploads nothing.
    /// </summary>
    [Fact]
    public async Task AdoptedFileRenamedOnTheWebAfterARestartUploadsNothing()
    {
        await using var world = new DriverWorld();
        await world.StartDriverAsync();
        world.Write("r", "same.bin", Content("same", 1, 30_000));
        var root = await world.RegisterThroughDriverAsync("r", remote => remote.File(remote.Root, "same.bin", Content("same", 1, 30_000)));
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        world.RemoteEffects(root);

        await world.RestartDriverAsync();
        world.WebRename(root, "same.bin", "renamed.bin");
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        await world.RestartDriverAsync();
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);

        Assert.DoesNotContain(world.RemoteEffects(root), effect => effect.Operation is "write-revision" or "create-file");
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
    }

    /// <summary>
    /// The remote event source records its cursor in the engine's remote adapter database, where it survives a restart
    /// with the tree it describes, and a root whose remote changes cannot be read is pending with the reason, never up to date.
    /// </summary>
    [Fact]
    public async Task RemoteEventCursorLivesInTheEnginesRemoteDatabase()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "a.txt", Content("a", 1));
        await world.StartDriverAsync();
        await world.PassAsync();
        world.WebAdd(root, "web.txt", Content("web", 1));
        await world.PassAsync();

        var events = world.Events(root);
        var acknowledged = events.AcknowledgedBatches;
        Assert.True(acknowledged > 0);
        Assert.Equal(acknowledged, events.CursorStore!.Get<int>(SyntheticEventLog<string>.CursorKey));

        await world.RestartDriverAsync();
        Assert.Equal(acknowledged, events.CursorStore!.Get<int>(SyntheticEventLog<string>.CursorKey));

        events.Problem = "Proton's changes could not be read";
        var status = Assert.Single(await world.PassAsync());
        Assert.Equal((RootState.Pending, "Proton's changes could not be read"), (status.State, status.Reason));

        events.Problem = null;
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
    }

    [Fact]
    public async Task RegistryRefusesOverlappingRootsAndDoubleMappings()
    {
        await using var world = new DriverWorld();
        var outer = world.Register("data");
        Directory.CreateDirectory(Path.Combine(world.RootPath("data"), "inner"));
        Directory.CreateDirectory(world.RootPath("database"));

        Assert.Throws<RootRegistrationException>(() => world.Registry.Register(LocalRootBinding.Probe(Path.Combine(world.RootPath("data"), "inner")), "remote-other", DateTimeOffset.UtcNow));
        Assert.Throws<RootRegistrationException>(() => world.Registry.Register(LocalRootBinding.Probe(world.RootPath("database")), outer.RemoteRootId, DateTimeOffset.UtcNow));
        Assert.Equal(2, world.Registry.Register(LocalRootBinding.Probe(world.RootPath("database")), "remote-database", DateTimeOffset.UtcNow).Id);
    }

    /// <summary>At registration, files identical on both sides are adopted, and both versions of differing ones are kept.</summary>
    [Fact]
    public async Task RegistrationAdoptsIdenticalFilesAndKeepsBothOfDifferingOnes()
    {
        await using var world = new DriverWorld();
        await world.StartDriverAsync();
        world.Write("r", "same/x.bin", Content("x", 1, 30_000));
        world.Write("r", "differs.txt", Content("local", 1));
        world.Write("r", "local-only.txt", Content("only", 1));
        var localIdentityBefore = File.GetLastWriteTimeUtc(Path.Combine(world.RootPath("r"), "same/x.bin"));

        var root = await world.RegisterThroughDriverAsync("r", remote =>
        {
            var same = remote.Folder(remote.Root, "same");
            remote.File(same, "x.bin", Content("x", 1, 30_000));
            remote.File(remote.Root, "differs.txt", Content("remote", 1, Content("local", 1).Length));
            remote.File(remote.Root, "remote-only.txt", Content("remote-only", 1));
        });
        var status = Assert.Single(await world.PassAsync());

        Assert.Equal(RootState.UpToDate, status.State);
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
        var effects = world.RemoteEffects(root);
        Assert.DoesNotContain(effects, effect => effect is { Operation: "create-file", Path: "same/x.bin" });
        Assert.Contains(effects, effect => effect is { Operation: "create-file", Path: "local-only.txt" });
        Assert.Equal(localIdentityBefore, File.GetLastWriteTimeUtc(Path.Combine(world.RootPath("r"), "same/x.bin")));
        Assert.Equal(2, world.LocalSnapshot("r").Keys.Count(path => path.StartsWith("differs", StringComparison.Ordinal)));
        Assert.Empty(world.Registry.AdoptionHolds(root.Id));
    }

    [Fact]
    public async Task RestartWithTheRecordedMappingUploadsNothing()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "a.txt", Content("a", 1));
        await world.StartDriverAsync();
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        world.RemoteEffects(root);

        await world.RestartDriverAsync();
        var status = Assert.Single(await world.PassAsync());

        Assert.Equal(RootState.UpToDate, status.State);
        Assert.Empty(world.RemoteEffects(root));
        Assert.Equal(root.Binding, Assert.Single(world.Registry.Roots()).Binding);
    }

    [Fact]
    public async Task RootMissingAtStartupIsReportedAndNothingIsRecreatedOrRemoved()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "a.txt", Content("a", 1));
        await world.StartDriverAsync();
        await world.PassAsync();
        var remoteBefore = world.RemoteTree(root).Snapshot();
        await world.Driver!.DisposeAsync();

        Directory.Move(world.RootPath("r"), world.RootPath("r-away"));
        await world.StartDriverAsync();
        var status = Assert.Single(await world.PassAsync());

        Assert.Equal(RootState.SourceUnavailable, status.State);
        Assert.False(Directory.Exists(world.RootPath("r")));
        Assert.Equal(remoteBefore, world.RemoteTree(root).Snapshot());
    }

    [Fact]
    public async Task EmptyMountpointAndForeignStorageChangeNothingUntilTheRootReturns()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "a.txt", Content("a", 1));
        await world.StartDriverAsync();
        await world.PassAsync();
        var remoteBefore = world.RemoteTree(root).Snapshot();
        world.RemoteEffects(root);

        Os.MountTmpfs(world.RootPath("r"));
        try
        {
            Assert.Equal(RootState.StorageChanged, Assert.Single(await world.PassAsync()).State);
        }
        finally
        {
            Os.Unmount(world.RootPath("r"));
        }

        Directory.Move(world.RootPath("r"), world.RootPath("r-real"));
        world.Write("r", "foreign.txt", Content("foreign", 1));
        Assert.Equal(RootState.StorageChanged, Assert.Single(await world.PassAsync()).State);
        Directory.Delete(world.RootPath("r"), recursive: true);
        Directory.Move(world.RootPath("r-real"), world.RootPath("r"));

        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        Assert.Empty(world.RemoteEffects(root));
        Assert.Equal(remoteBefore, world.RemoteTree(root).Snapshot());
    }

    [Fact]
    public async Task DeletionIntentWaitsWhileTheRootIsReplacedAndSettlesWhenItReturns()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "gone.txt", Content("g", 1));
        world.Write("r", "kept.txt", Content("k", 1));
        await world.StartDriverAsync();
        await world.PassAsync();
        world.RemoteEffects(root);

        File.Delete(Path.Combine(world.RootPath("r"), "gone.txt"));
        Directory.Move(world.RootPath("r"), world.RootPath("r-away"));
        Directory.CreateDirectory(world.RootPath("r"));
        Assert.Equal(RootState.StorageChanged, Assert.Single(await world.PassAsync()).State);
        Assert.Empty(world.RemoteEffects(root));

        Directory.Delete(world.RootPath("r"));
        Directory.Move(world.RootPath("r-away"), world.RootPath("r"));
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);

        Assert.Equal("trash", Assert.Single(world.RemoteEffects(root)).Operation);
        Assert.Equal("kept.txt", Assert.Single(world.RemoteTree(root).Snapshot().Keys));
    }

    [Fact]
    public async Task CommitGateRefusesRemovalWhileUnprovedAndPassesItWhenProved()
    {
        var tree = new SyntheticTree<string>(() => Guid.NewGuid().ToString("N"), () => null, DateTime.UtcNow);
        var file = tree.File(tree.Root, "f.txt", Content("f", 1));
        var client = new SyntheticFileSystemClient<string>("remote", tree, new RootInfo<string>(1, 1, tree.Root.Id), false, true, true) { CommitsDuringTransfer = true };
        var allowed = false;
        var gate = new DestructiveCommitGate(client, () => allowed);
        var info = NodeInfo<string>.File().WithId(file.Id).WithName("f.txt").WithPath("f.txt").WithParentId(tree.Root.Id);

        var refusal = await Assert.ThrowsAsync<FileSystemClientException<string>>(() => gate.DeleteAsync(info, Cancel));
        Assert.Equal(FileSystemErrorCode.Offline, refusal.ErrorCode);
        Assert.Contains("f.txt", tree.Snapshot().Keys);

        allowed = true;
        await gate.DeleteAsync(info, Cancel);
        Assert.Empty(tree.Snapshot());
    }

    /// <summary>
    /// A revision's removal waits while the deletion guard holds remote events back, as every other remote change does,
    /// and passes once nothing is held.
    /// </summary>
    [Fact]
    public async Task CommitGateRefusesARevisionRemovalWhileRemoteEventsAreHeld()
    {
        var tree = new SyntheticTree<string>(() => Guid.NewGuid().ToString("N"), () => null, DateTime.UtcNow);
        var file = tree.File(tree.Root, "f.txt", Content("f", 1));
        var client = new SyntheticFileSystemClient<string>("remote", tree, new RootInfo<string>(1, 1, tree.Root.Id), false, true, true) { CommitsDuringTransfer = true };
        var held = true;
        var gate = new DestructiveCommitGate(client, () => true, remoteEventsHeld: () => held);
        var info = NodeInfo<string>.File().WithId(file.Id).WithName("f.txt").WithPath("f.txt").WithParentId(tree.Root.Id);

        var refusal = await Assert.ThrowsAsync<FileSystemClientException<string>>(() => gate.DeleteRevisionAsync(info, Cancel));
        Assert.Equal(FileSystemErrorCode.Offline, refusal.ErrorCode);

        held = false;
        var passed = await Record.ExceptionAsync(() => gate.DeleteRevisionAsync(info, Cancel));
        Assert.False(passed is FileSystemClientException<string> { ErrorCode: FileSystemErrorCode.Offline });
    }

    /// <summary>
    /// An admitted operation whose argument has the wrong JSON type fails as invalid instead of staying accepted, and the
    /// service starts again over its journal with the root synchronising.
    /// </summary>
    [Fact]
    public async Task AnOperationWithArgumentsOfTheWrongTypeFailsAndNeverStopsAStart()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "a.txt", Content("a", 1));
        await world.StartDriverAsync();
        await world.PassAsync();

        var poisoned = world.Driver!.Admit("cancel", root.Id, "poisoned", """{"operation_id":{}}""", "test", expectedGeneration: null);
        Assert.Equal(OperationState.Failed, world.Driver.Journal.Operations.Find(poisoned.OperationId)!.State);
        Assert.StartsWith("invalid_arguments", world.Driver.Journal.Operations.Find(poisoned.OperationId)!.Result, StringComparison.Ordinal);

        await world.StopDriverAsync();
        await world.StartFromStateAsync(world.StateDirectory);
        world.Write("r", "b.txt", Content("b", 1));
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        Assert.Contains("b.txt", world.RemoteTree(root).Snapshot().Keys);
    }

    /// <summary>
    /// A reconcile, the app's "Check folder again", reads Proton again: a remote file the feed never reported is
    /// found, and the reconcile completes only once that whole read has been processed and the root is up to date.
    /// </summary>
    [Fact]
    public async Task AReconcileReadsProtonWholeAndFindsWhatTheFeedNeverReported()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "a.txt", Content("a", 1));
        await world.StartDriverAsync();
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);

        var tree = world.RemoteTree(root);
        tree.File(tree.Root, "unreported.txt", Content("unreported", 1));
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        Assert.False(File.Exists(Path.Combine(world.RootPath("r"), "unreported.txt")));

        var reconcile = world.Driver!.Admit("reconcile", root.Id, "reconcile-r", "{}", "test", expectedGeneration: null);
        for (var pass = 0; pass < 3 && world.Driver.Journal.Operations.Find(reconcile.OperationId)!.State != OperationState.Completed; pass++)
        {
            await world.PassAsync();
        }

        Assert.Equal(OperationState.Completed, world.Driver.Journal.Operations.Find(reconcile.OperationId)!.State);
        Assert.Equal(Content("unreported", 1), await File.ReadAllBytesAsync(Path.Combine(world.RootPath("r"), "unreported.txt"), Cancel));
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
    }

    /// <summary>
    /// A root that has not settled says why: a pass that used every engine pass it was given is reported pending with that
    /// reason and what the engine still had, beside when the pass ended and when the root last settled, and the last
    /// settled time survives a restart.
    /// </summary>
    [Fact]
    public async Task APassThatEndsOnItsBudgetSaysSoAndTheLastSettledTimeSurvivesARestart()
    {
        await using var world = new DriverWorld();
        world.Register("r");
        world.Write("r", "a.txt", Content("a", 1));
        await world.StartDriverAsync();
        var settled = Assert.Single(await world.PassAsync());
        Assert.Equal(RootState.UpToDate, settled.State);
        Assert.NotNull(settled.LastSettledAt);
        Assert.Equal(settled.PassEndedAt, settled.LastSettledAt);

        world.Write("r", "b.txt", Content("b", 1));
        var budget = Assert.Single(await world.Driver!.PassAsync(maxEnginePasses: 1, Cancel));
        Assert.Equal(RootState.Pending, budget.State);
        Assert.StartsWith("Still syncing after the first check", budget.Reason, StringComparison.Ordinal);
        Assert.EndsWith(". Sync will continue", budget.Reason, StringComparison.Ordinal);
        Assert.NotNull(budget.PassEndedAt);
        Assert.Equal(settled.LastSettledAt, budget.LastSettledAt);

        world.Write("r", "c.txt", Content("c", 1));
        await world.StopDriverAsync();
        await world.StartFromStateAsync(world.StateDirectory);
        var restarted = Assert.Single(await world.Driver!.PassAsync(maxEnginePasses: 1, Cancel));
        Assert.Equal(RootState.Pending, restarted.State);
        Assert.Equal(settled.LastSettledAt, restarted.LastSettledAt);
    }

    [Fact]
    public async Task OneFailingRootLeavesTheOtherSynchronising()
    {
        await using var world = new DriverWorld();
        var failing = world.Register("a");
        var healthy = world.Register("b");
        world.Write("a", "a.txt", Content("a", 1));
        world.Write("b", "b.txt", Content("b", 1));
        await world.StartDriverAsync();
        await world.PassAsync();

        Directory.Move(world.RootPath("a"), world.RootPath("a-away"));
        world.Write("b", "new.txt", Content("new", 1));
        var statuses = await world.PassAsync();

        Assert.Equal(RootState.SourceUnavailable, statuses.Single(status => status.RootId == failing.Id).State);
        Assert.Equal(RootState.UpToDate, statuses.Single(status => status.RootId == healthy.Id).State);
        Assert.Contains("new.txt", world.RemoteTree(healthy).Snapshot().Keys);
    }

    [Fact]
    public async Task RemovedRootDirectoryKeepsItsMappingAndItsRemoteCopy()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "d/a.txt", Content("a", 1));
        await world.StartDriverAsync();
        await world.PassAsync();
        var remoteBefore = world.RemoteTree(root).Snapshot();
        world.RemoteEffects(root);

        Directory.Delete(world.RootPath("r"), recursive: true);
        var status = Assert.Single(await world.PassAsync());

        Assert.Equal(RootState.SourceUnavailable, status.State);
        Assert.Single(world.Registry.Roots());
        Assert.Empty(world.RemoteEffects(root));
        Assert.Equal(remoteBefore, world.RemoteTree(root).Snapshot());
        Assert.False(Directory.Exists(world.RootPath("r")));
    }

    [Fact]
    public async Task PausedRootDispatchesNothingUntilResumedAndStaysPausedAcrossRestart()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "gone.txt", Content("g", 1));
        await world.StartDriverAsync();
        await world.PassAsync();
        world.RemoteEffects(root);

        world.Driver!.Pause(root.Id);
        File.Delete(Path.Combine(world.RootPath("r"), "gone.txt"));
        Assert.Equal(RootState.Paused, Assert.Single(await world.PassAsync()).State);
        await world.RestartDriverAsync();
        Assert.Equal(RootState.Paused, Assert.Single(await world.PassAsync()).State);
        Assert.Empty(world.RemoteEffects(root));

        world.Driver.Resume(root.Id);
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        Assert.Equal("trash", Assert.Single(world.RemoteEffects(root)).Operation);
    }
}
