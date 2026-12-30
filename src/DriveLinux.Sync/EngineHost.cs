using System.Collections.Immutable;
using System.Runtime.ExceptionServices;
using DriveLinux.Local;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Proton.Drive.Sdk.Sync.Adapter;
using Proton.Drive.Sdk.Sync.DataAccess;
using Proton.Drive.Sdk.Sync.DataAccess.Databases;
using Proton.Drive.Sdk.Sync.Engine;
using Proton.Drive.Sdk.Sync.Shared;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Sdk.Sync.Shared.Trees;
using Proton.Drive.Shared;
using Proton.Drive.Shared.Configuration;
using Proton.Drive.Shared.Repository;
using Proton.Drive.Shared.Threading;

namespace DriveLinux.Sync;

/// <summary>Outcome of driving the engine until it reports nothing left to detect or synchronise.</summary>
public sealed record PassReport(int Passes, bool Quiescent, string? Failure);

/// <summary>A child the engine's remote tree holds under a folder: its remote identity, name, kind and, for a file, revision.</summary>
public sealed record EngineRemoteChild(string Id, string Name, bool IsDirectory, string? RevisionId);

/// <summary>
/// A node the engine's remote store holds, by its remote identity, with the remote identity of the folder it lies in, or
/// null when that folder carries none, as nothing lies above the root.
/// </summary>
public sealed record EngineRemoteNode(string Id, string? ParentId, string Name, bool IsDirectory, string? RevisionId);

/// <summary>
/// The official engine slice, unmodified, over one root: its generic local and remote adapters, the engine and its three
/// SQLite databases in a state directory of their own. Constructor arguments, identity sources and name patterns are
/// those of Proton's Windows agent, so the engine runs as its authors configured it.
/// </summary>
public sealed class EngineHost : IAsyncDisposable
{
    /// <summary>The name the engine reserves for its temporary folder at the top of a root.</summary>
    public const string TempFolderName = "ProtonDriveTemp";

    /// <summary>The name the engine reserves for its backup folder at the top of a root.</summary>
    public const string BackupFolderName = "ProtonDriveBackup";

    /// <summary>The names the engine reserves at the top of a root that a person's own folder could carry, and so never synchronises.</summary>
    public static IReadOnlyCollection<string> ReservedTopLevelNames { get; } = [TempFolderName, BackupFolderName];

    /// <summary>
    /// The folder names the engine's adapters ignore at the top of a root: its own two and the recovery area, listed
    /// although the local client never reports it, so no configuration of the client can expose it to synchronisation.
    /// </summary>
    internal static ImmutableArray<string> SpecialFolderNames { get; } = [BackupFolderName, TempFolderName, RecoveryArea.FolderName];

    /// <summary>
    /// Whether the engine's adapters ignore an object of this name and kind, as the engine's own filter decides given
    /// <see cref="SpecialFolderNames"/>: another program's temporary name anywhere, or a special folder name at the top of a
    /// root, compared without regard to case.
    /// </summary>
    public static bool Ignores(string name, bool isDirectory, bool atRoot) =>
        IgnoredNames.IsTemporary(name, isDirectory) || (atRoot && SpecialFolderNames.Contains(name, StringComparer.OrdinalIgnoreCase));

    /// <summary>Delay Proton's Windows client uses between bulk-deletion detection rounds and synchronisation retries.</summary>
    public static readonly TimeSpan SynchronizationDelayInterval = TimeSpan.FromSeconds(5);

    internal const string NameClashConflictNamePattern = "{OriginalName} (# Name clash {CurrentDate} {RandomSuffix}C #){.Extension}";
    internal const string DeleteConflictNamePattern = "{OriginalName} (# Delete conflict {CurrentDate} {RandomSuffix}C #){.Extension}";
    internal const string TempUniqueNamePattern = "{OriginalName} (# Temporary renamed {CurrentDate} {RandomSuffix}R #){.Extension}";

    // Values from the shipped application configuration of Proton's Windows client, so retry pacing and concurrency match its defaults.
    private const int MaxNumberOfConcurrentFileTransfers = 4;
    private static readonly TimeSpan MaxLocalFileAccessRetryInterval = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan MaxRemoteFileAccessRetryInterval = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan MaxFileRevisionCreationInterval = TimeSpan.FromMinutes(8);
    private static readonly TimeSpan MinDelayBeforeFileUpload = TimeSpan.FromSeconds(4);

    /// <summary>
    /// Pause between passes that end with work outstanding. Proton's Windows agent ticks every two seconds and its per-item
    /// retry limiter starts at five seconds, so back-to-back passes would only observe the limiter.
    /// </summary>
    private static readonly TimeSpan PassInterval = TimeSpan.FromSeconds(1);

    private readonly RemoteAdapterDatabase _remoteDatabase;
    private readonly LocalAdapterDatabase _localDatabase;
    private readonly SyncEngineDatabase _engineDatabase;
    private readonly string[] _storePaths;
    private readonly GenericAdapter<long, string> _remoteAdapter;
    private readonly GenericAdapter<long, long> _localAdapter;
    private readonly SyncEngine<long> _engine;
    private readonly SerialScheduler _engineScheduler = new();
    private readonly Func<(long Completed, long Held)>? _localListings;
    private bool _started;

    public EngineHost(
        string stateDirectory,
        IFileSystemClient<long> localClient,
        IEventLogClient<long> localEvents,
        IFileSystemClient<string> remoteClient,
        IEventLogClient<string> remoteEvents,
        ILoggerFactory loggerFactory,
        EngineDiagnostics diagnostics,
        Func<(long Completed, long Held)>? localListings = null)
    {
        _localListings = localListings;
        Directory.CreateDirectory(stateDirectory);

        var appConfig = new AppConfig();
        appConfig.FolderNames.TempFolderName = TempFolderName;
        appConfig.FolderNames.BackupFolderName = BackupFolderName;
        appConfig.FolderNames.TrashFolderName = "ProtonDriveTrash";

        var scheduler = new DriverScheduler();
        var clock = new SystemClock();
        var flags = new DefaultFeatureFlags();
        var identitySource = new ConcurrentIdentitySource();

        var specialFolderNames = SpecialFolderNames;

        _storePaths = [Path.Combine(stateDirectory, "RemoteAdapter.sqlite"), Path.Combine(stateDirectory, "LocalAdapter.sqlite"), Path.Combine(stateDirectory, "SyncEngine.sqlite")];
        _remoteDatabase = new RemoteAdapterDatabase(new DatabaseConfig(_storePaths[0]));
        _localDatabase = new LocalAdapterDatabase(new DatabaseConfig(_storePaths[1]));
        _engineDatabase = new SyncEngineDatabase(new DatabaseConfig(_storePaths[2]));

        _remoteAdapter = new GenericAdapter<long, string>(
            loggerFactory,
            Replica.Remote,
            appConfig,
            scheduler,
            _remoteDatabase.AdapterTreeRepository,
            _remoteDatabase.NodeLinkRepository,
            _remoteDatabase.DirtyTreeRepository,
            _remoteDatabase.StateMaintenanceTreeRepository,
            _remoteDatabase.DetectedUpdateRepository,
            _remoteDatabase.PropertyRepository,
            _remoteDatabase,
            identitySource,
            new ConcurrentIdentitySource(),
            new EvenIdentitySource(),
            new FittedNameFactory<long>(LinuxFileSystemClient.TempFileNamePattern),
            specialFolderNames,
            MaxRemoteFileAccessRetryInterval,
            MaxFileRevisionCreationInterval,
            minDelayBeforeFileUpload: TimeSpan.Zero,
            SynchronizationDelayInterval,
            remoteClient,
            remoteEvents,
            clock,
            diagnostics,
            diagnostics,
            flags,
            diagnostics);

        _localAdapter = new GenericAdapter<long, long>(
            loggerFactory,
            Replica.Local,
            appConfig,
            scheduler,
            _localDatabase.AdapterTreeRepository,
            _localDatabase.NodeLinkRepository,
            _localDatabase.DirtyTreeRepository,
            _localDatabase.StateMaintenanceTreeRepository,
            _localDatabase.DetectedUpdateRepository,
            _localDatabase.PropertyRepository,
            _localDatabase,
            identitySource,
            new ConcurrentIdentitySource(),
            new OddIdentitySource(),
            new FittedNameFactory<long>(LinuxFileSystemClient.TempFileNamePattern),
            specialFolderNames,
            MaxLocalFileAccessRetryInterval,
            maxFileRevisionCreationInterval: TimeSpan.Zero,
            MinDelayBeforeFileUpload,
            SynchronizationDelayInterval,
            localClient,
            localEvents,
            clock,
            diagnostics,
            diagnostics,
            flags,
            diagnostics);

        _engine = new SyncEngine<long>(
            MaxNumberOfConcurrentFileTransfers,
            loggerFactory,
            _remoteAdapter,
            _localAdapter,
            _engineDatabase.SyncedTreeRepository,
            _engineDatabase.LocalUpdateTreeRepository,
            _engineDatabase.RemoteUpdateTreeRepository,
            _engineDatabase.PropagationTreeRepository,
            _engineDatabase.LocalSyncedUpdateRepository,
            _engineDatabase.PropertyRepository,
            _engineDatabase,
            identitySource,
            new ConcurrentIdentitySource(),
            new FittedNameFactory<long>(NameClashConflictNamePattern),
            new FittedNameFactory<long>(DeleteConflictNamePattern),
            new FittedNameFactory<long>(TempUniqueNamePattern),
            _engineScheduler);

        _remoteAdapter.SyncActivityChanged += (_, change) => Activity.Record(change.Item);
        _localAdapter.SyncActivityChanged += (_, change) => Activity.Record(change.Item);
        RemoteProperties = new ScheduledProperties(_remoteDatabase.PropertyRepository, _remoteAdapter.SyncScheduler);
    }

    /// <summary>
    /// Puts one of the engine's databases in write-ahead logging before the engine opens it. The engine opens them with
    /// SQLite's default rollback journal, which writes every page a commit changes twice, once to the journal and once to
    /// the database, and syncs both; in write-ahead logging each page is written once, and a commit is as durable under the
    /// same synchronous setting. The mode is kept in the file, so a database already in it is left as it is. The engine's
    /// databases move only as their whole directory, so the log always travels with its database.
    /// </summary>
    /// <exception cref="InvalidOperationException">SQLite would not put the database in write-ahead logging.</exception>
    private static void UseWriteAheadLog(string path)
    {
        using var connection = new SqliteConnection(SqliteConnections.For(path));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode = WAL";
        if (command.ExecuteScalar() as string != "wal")
        {
            throw new InvalidOperationException($"Couldn't prepare the saved sync database at {path} for use");
        }
    }

    /// <summary>The items the engine is currently failing on, on either side.</summary>
    internal ActivityLedger Activity { get; } = new();

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        foreach (var path in _storePaths)
        {
            UseWriteAheadLog(path);
        }

        _engineDatabase.Open();
        _remoteDatabase.Open();
        _localDatabase.Open();

        _engine.Initialize();

        await _remoteAdapter.ConnectAsync(cancellationToken).ConfigureAwait(false);
        await _localAdapter.ConnectAsync(cancellationToken).ConfigureAwait(false);
        _started = true;
    }

    /// <summary>
    /// Runs detection then synchronisation, in the order Proton's Windows agent runs them, until a pass that synchronised
    /// nothing finds that neither adapter has anything to detect or synchronise and the engine holds no pending update,
    /// directories the local client holds from its listings counting as nothing left to detect, or until
    /// <paramref name="maxPasses"/> is reached.
    /// </summary>
    /// <param name="maxPasses">The most passes the run takes before it ends with work still outstanding.</param>
    /// <param name="cancellationToken">Ends the engine's detection, its synchronisation and the wait between passes.</param>
    /// <param name="stopWhen">Checked before each pass; when it holds, the run ends with work still outstanding.</param>
    public async Task<PassReport> RunUntilQuiescentAsync(int maxPasses, CancellationToken cancellationToken, Func<bool>? stopWhen = null)
    {
        for (var pass = 1; pass <= maxPasses; pass++)
        {
            if (stopWhen?.Invoke() == true)
            {
                return new PassReport(pass - 1, Quiescent: false, Failure: null);
            }

            WorkLedger.Count(WorkKind.EnginePasses);
            var listingsBefore = _localListings?.Invoke();
            var synchronised = false;
            try
            {
                await _remoteAdapter.DetectUpdatesAsync(cancellationToken).ConfigureAwait(false);
                await _localAdapter.DetectUpdatesAsync(cancellationToken).ConfigureAwait(false);

                if (HasWorkToSynchronize())
                {
                    await _engine.SynchronizeAsync(cancellationToken).ConfigureAwait(false);
                    synchronised = true;
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                return new PassReport(pass, Quiescent: false, $"{exception.GetType().FullName}: {exception.Message}");
            }

            if (!HasWorkToSynchronize() && !_remoteAdapter.HasUpdatesToDetect &&
                (!_localAdapter.HasUpdatesToDetect || OnlyHeldDirectoriesRemain(listingsBefore)))
            {
                if (!synchronised)
                {
                    return new PassReport(pass, Quiescent: true, Failure: null);
                }

                // Detection ran before synchronising, so whatever synchronising put on disk, such as an edit-conflict
                // sibling, and whatever changed locally meanwhile, is unread until detection runs again. The watcher
                // has already queued those events, so it runs at once rather than after the interval.
                continue;
            }

            await Task.Delay(PassInterval, cancellationToken).ConfigureAwait(false);
        }

        return new PassReport(maxPasses, Quiescent: false, Failure: null);
    }

    /// <summary>
    /// Runs work on an engine store's connection on the scheduler that owns it, and waits for the answer. A connection is
    /// not safe for two threads at once, and the engine goes on working on its stores after a run returns: each adapter's
    /// handler of synchronised changes runs on its scheduler in the background, and an adapter leaves its transaction open
    /// between units. A command run beside that work is refused when the connection's transaction changes under it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Waiting on a scheduler from inside one of its own units never ends, so this is only for callers outside the engine's
    /// units. A batch's processed callback runs inside one and takes <see cref="RemotePropertiesOnScheduler"/>.
    /// </para>
    /// <para>
    /// On an adapter's scheduler a unit that throws rolls back the transaction it shares with the engine's work, and the
    /// store then refuses every later one. So a question that fails is carried out of its unit and raised here, and costs
    /// the engine nothing.
    /// </para>
    /// </remarks>
    private static T On<T>(IScheduler scheduler, Func<T> work)
    {
        var (answer, failure) = scheduler.Schedule(Guarded(work)).GetAwaiter().GetResult();
        failure?.Throw();
        return answer;
    }

    /// <summary>
    /// <see cref="On"/> awaited rather than waited on, for a caller that runs beside the engine for hours and must not hold
    /// a thread while the scheduler finishes the engine's own units.
    /// </summary>
    private static async Task<T> OnAsync<T>(IScheduler scheduler, Func<T> work)
    {
        var (answer, failure) = await scheduler.Schedule(Guarded(work)).ConfigureAwait(false);
        failure?.Throw();
        return answer;
    }

    /// <summary>The work with any failure caught inside the unit and returned beside the answer, so the unit itself never throws.</summary>
    private static Func<(T Answer, ExceptionDispatchInfo? Failure)> Guarded<T>(Func<T> work) => () =>
    {
        try
        {
            return (work(), null);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return (default!, ExceptionDispatchInfo.Capture(exception));
        }
    };

    /// <summary>
    /// Whether the engine's local tree holds an object with this local identity, at this name where one is given, read from
    /// the engine's own database through the engine's repository. It is asked only while no run of the engine is under way,
    /// so a run cannot change the answer.
    /// </summary>
    public bool KnowsLocalObject(long identity, int volumeId, string? name = null) =>
        On(_localAdapter.SyncScheduler, () => _localDatabase.AdapterTreeRepository.NodeByAltId(new LooseCompoundAltIdentity<long> { VolumeId = volumeId, ItemId = identity }) is { } node
            && (name is null || node.Name == name));

    /// <summary>
    /// The remote identity the engine has synchronised a local object with: the local adapter's node for the identity,
    /// the synced tree's node under that node's identifier, whose alternative identifier is the remote adapter's node,
    /// and that node's remote identity. Null when the engine holds no such pairing. Asked, like
    /// <see cref="KnowsLocalObject"/>, only while no run is under way.
    /// </summary>
    public string? RemoteIdentityOfLocal(long identity, int volumeId)
    {
        var local = On(_localAdapter.SyncScheduler, () => _localDatabase.AdapterTreeRepository.NodeByAltId(new LooseCompoundAltIdentity<long> { VolumeId = volumeId, ItemId = identity }));
        var synced = local is null ? null : On(_engineScheduler, () => _engineDatabase.SyncedTreeRepository.NodeById(local.Id));
        var remote = synced is null ? null : On(_remoteAdapter.SyncScheduler, () => _remoteDatabase.AdapterTreeRepository.NodeById(synced.AltId));
        return remote?.AltId.ItemId;
    }

    /// <summary>
    /// The local identity the engine has synchronised a remote node with: the remote adapter's node for the identity, the
    /// synced tree's node whose alternative identifier is that node, and the local adapter's node under the synced node's
    /// identifier. Null when the engine holds no such pairing. Asked, like <see cref="KnowsLocalObject"/>, only while no
    /// run is under way.
    /// </summary>
    public long? LocalIdentityOfRemote(string identity, int volumeId)
    {
        var remote = On(_remoteAdapter.SyncScheduler, () => _remoteDatabase.AdapterTreeRepository.NodeByAltId(new LooseCompoundAltIdentity<string> { VolumeId = volumeId, ItemId = identity }));
        var synced = remote is null ? null : On(_engineScheduler, () => _engineDatabase.SyncedTreeRepository.NodeByAltId(remote.Id));
        var local = synced is null ? null : On(_localAdapter.SyncScheduler, () => _localDatabase.AdapterTreeRepository.NodeById(synced.Id));
        return local?.AltId.ItemId;
    }

    /// <summary>
    /// Whether the engine's remote tree holds a node with this remote identity, and the revision it holds for it. Asked,
    /// like <see cref="KnowsLocalObject"/>, only while no run is under way.
    /// </summary>
    public (bool Known, string? RevisionId) RemoteObject(string identity, int volumeId) =>
        On(_remoteAdapter.SyncScheduler, () => _remoteDatabase.AdapterTreeRepository.NodeByAltId(new LooseCompoundAltIdentity<string> { VolumeId = volumeId, ItemId = identity }) is { } node
            ? (true, node.RevisionId)
            : (false, (string?)null));

    /// <summary>
    /// The children the engine's remote tree holds under the folder with this remote identity, read in one unit on the
    /// scheduler that owns the store's connection and kept as a list there, or null when the tree holds no folder of that
    /// identity. A child without a remote identity, such as the placeholder the engine keeps for a node it copied, is left
    /// out, because nothing on Proton can be matched to it. Asked beside the engine's runs, so the answer is the tree as the
    /// engine's own units have left it at that moment.
    /// </summary>
    public Task<IReadOnlyList<EngineRemoteChild>?> RemoteChildrenAsync(string folderId, int volumeId) =>
        OnAsync<IReadOnlyList<EngineRemoteChild>?>(_remoteAdapter.SyncScheduler, () =>
        {
            var tree = _remoteDatabase.AdapterTreeRepository;
            if (tree.NodeByAltId(new LooseCompoundAltIdentity<string> { VolumeId = volumeId, ItemId = folderId }) is not { Type: Proton.Drive.Sdk.Sync.Shared.Trees.FileSystem.NodeType.Directory } folder)
            {
                return null;
            }

            return [.. tree.Children(folder)
                .Where(child => !string.IsNullOrEmpty(child.AltId.ItemId))
                .Select(child => new EngineRemoteChild(child.AltId.ItemId!, child.Name, child.Type == Proton.Drive.Sdk.Sync.Shared.Trees.FileSystem.NodeType.Directory, child.RevisionId))];
        });

    /// <summary>
    /// The nodes the engine's remote tree holds among these remote identities, each with the remote identity of the folder
    /// it lies in, its name, kind and revision, read in one unit on the scheduler that owns the store's connection. An
    /// identity the tree does not hold is left out. Asked beside the engine's runs, so the answer is the tree as the
    /// engine's own units have left it at that moment.
    /// </summary>
    public Task<IReadOnlyDictionary<string, EngineRemoteNode>> RemoteNodesAsync(IReadOnlyCollection<string> identities, int volumeId) =>
        OnAsync<IReadOnlyDictionary<string, EngineRemoteNode>>(_remoteAdapter.SyncScheduler, () =>
        {
            var tree = _remoteDatabase.AdapterTreeRepository;
            var nodes = new Dictionary<string, EngineRemoteNode>(StringComparer.Ordinal);
            foreach (var identity in identities)
            {
                if (tree.NodeByAltId(new LooseCompoundAltIdentity<string> { VolumeId = volumeId, ItemId = identity }) is { } node)
                {
                    var parent = tree.NodeById(node.ParentId)?.AltId.ItemId;
                    nodes[identity] = new EngineRemoteNode(identity, string.IsNullOrEmpty(parent) ? null : parent, node.Name, node.Type == Proton.Drive.Sdk.Sync.Shared.Trees.FileSystem.NodeType.Directory, node.RevisionId);
                }
            }

            return nodes;
        });

    /// <summary>
    /// Whether any of the engine's trees, local, remote or synchronised, holds a node with this engine identity. Asked,
    /// like <see cref="KnowsLocalObject"/>, only while no run is under way.
    /// </summary>
    public bool HoldsNode(long id) =>
        On(_localAdapter.SyncScheduler, () => _localDatabase.AdapterTreeRepository.NodeById(id) is not null)
        || On(_remoteAdapter.SyncScheduler, () => _remoteDatabase.AdapterTreeRepository.NodeById(id) is not null)
        || On(_engineScheduler, () => _engineDatabase.SyncedTreeRepository.NodeById(id) is not null);

    /// <summary>
    /// The folders the engine's remote tree holds, which a whole read of the root lists, counted in the store's tree table
    /// on the scheduler that owns its connection.
    /// </summary>
    public long RemoteFolderCount() =>
        On(_remoteAdapter.SyncScheduler, () =>
        {
            using var command = _remoteDatabase.Connection.CreateCommand();
            command.CommandText = $"SELECT COUNT(*) FROM AdapterTree WHERE Type = {(int)Proton.Drive.Sdk.Sync.Shared.Trees.FileSystem.NodeType.Directory}";
            return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
        });

    /// <summary>
    /// Gets whether the engine's remote adapter still has updates to detect, as it has while a whole read of the root is
    /// unfinished. Read only while no run is under way.
    /// </summary>
    public bool RemoteHasUpdatesToDetect => _remoteAdapter.HasUpdatesToDetect;

    /// <summary>
    /// Gets the remote adapter database's property store, where a remote event source keeps its cursor, for any caller
    /// outside the engine's units: each read and write runs on the store's scheduler.
    /// </summary>
    public IPropertyRepository RemoteProperties { get; }

    /// <summary>Gets the same store for a batch's processed callback, which the engine runs on the store's scheduler.</summary>
    public IPropertyRepository RemotePropertiesOnScheduler => _remoteDatabase.PropertyRepository;

    /// <summary>
    /// Gets which of the engine's three stores, "local", "remote" or "engine", it has marked faulty, the first found, or
    /// null while none is. The engine marks a store after any transaction it rolls back and after a begin or a commit that
    /// fails, and the store then refuses every later transaction for as long as it lives; nothing resets the mark, so
    /// only the new stores a new host opens start clear.
    /// </summary>
    public string? FaultedStore =>
        _localDatabase.IsFaulty ? "local" : _remoteDatabase.IsFaulty ? "remote" : _engineDatabase.IsFaulty ? "engine" : null;

    /// <summary>
    /// Stops in the order Proton's Windows agent stops in, so every scheduled transaction is committed before the databases close, and
    /// closes all three whatever a step meets. A store the engine has faulted, after a transaction it rolled back, refuses
    /// every later one, so nothing more can be committed to it. Every step is still tried and every database closed before
    /// the first failure is raised, so one faulted store never leaves another open.
    /// </summary>
    public async Task StopAsync()
    {
        if (!_started)
        {
            return;
        }

        _started = false;
        Exception? first = null;
        foreach (var step in new Func<Task>[] { _remoteAdapter.DisconnectAsync, _localAdapter.DisconnectAsync, _engine.WaitForCompletionAsync })
        {
            try
            {
                await step().ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                first ??= exception;
            }
        }

        foreach (var database in new Database[] { _remoteDatabase, _localDatabase, _engineDatabase })
        {
            try
            {
                database.Close();
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                first ??= exception;
            }
        }

        if (first is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(first);
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await StopAsync().ConfigureAwait(false);
        }
        finally
        {
            _localAdapter.Dispose();
            _remoteAdapter.Dispose();
        }
    }

    /// <summary>
    /// A directory the local client holds stays dirty for the engine and is retried on every pass, so local detection
    /// never empties while it is held. A pass that listed no directory successfully and was refused at least one held
    /// directory has done all it can; the held directories are reported through the local client's coverage report.
    /// </summary>
    private bool OnlyHeldDirectoriesRemain((long Completed, long Held)? before)
    {
        if (before is not { } start || _localListings is null)
        {
            return false;
        }

        var end = _localListings();
        return end.Completed == start.Completed && end.Held > start.Held;
    }

    /// <summary>
    /// What the engine still had to do when its last run ended, as the conditions that run checked before it could
    /// settle; empty when it had nothing. Read only while no run is under way.
    /// </summary>
    public IReadOnlyList<string> Outstanding()
    {
        var left = new List<string>(3);
        if (_localAdapter.HasUpdatesToDetect)
        {
            left.Add("local changes to check");
        }

        if (_remoteAdapter.HasUpdatesToDetect)
        {
            left.Add("Proton Drive changes to check");
        }

        if (HasWorkToSynchronize())
        {
            left.Add("changes to apply");
        }

        return left;
    }

    /// <summary>A property store whose every read and write runs on the scheduler that owns its connection.</summary>
    private sealed class ScheduledProperties(IPropertyRepository store, IScheduler scheduler) : IPropertyRepository
    {
        public IEnumerable<string> GetKeys() => On(scheduler, () => store.GetKeys().ToList());

        public T? Get<T>(string key) => On(scheduler, () => store.Get<T>(key));

        public void Set<T>(string key, T? value) => On(scheduler, () =>
        {
            store.Set(key, value);
            return true;
        });
    }

    private bool HasWorkToSynchronize() =>
        _localAdapter.HasUpdatesToSynchronize ||
        _remoteAdapter.HasUpdatesToSynchronize ||
        _engine.HasNewUpdatesToSynchronize ||
        _engine.HasOldUpdatesToSynchronize;
}
