using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using DriveLinux.Local;
using DriveLinux.Testing;
using Microsoft.Extensions.Logging;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Xunit;

namespace DriveLinux.Sync.Tests;

/// <summary>
/// One real local root on the build machine's file system, one synthetic remote replica and the production engine host
/// over a private state directory. The replicas outlive host restarts, as storage and Proton outlive the service.
/// </summary>
internal sealed class World : IAsyncDisposable
{
    private static readonly string Base = Path.Combine(AppContext.BaseDirectory, "sync-worlds");
    private readonly LoggerFactory _loggerFactory;
    private long _nextRemoteId;
    private long _nextRevision;
    private int _remoteEffectMark;

    public World()
    {
        Container = Path.Combine(Base, Guid.NewGuid().ToString("N"));
        RootPath = Path.Combine(Container, "root");
        StateDirectory = Path.Combine(Container, "state");
        Directory.CreateDirectory(RootPath);
        Log = new MemoryLoggerProvider();
        _loggerFactory = new LoggerFactory([Log]);

        Binding = LocalRootBinding.Probe(RootPath);
        Coverage = new CoverageReport();
        Local = new LinuxFileSystemClient(
            Binding,
            new RootInfo<long>(1, VolumeId: 1, Binding.RootNodeId) { IsEnabled = true, LocalPath = RootPath },
            Coverage,
            new RecoveryArea(TimeProvider.System));
        LocalEvents = new InotifyEventLog(Local, volumeId: 1);

        RemoteTree = new SyntheticTree<string>(
            () => $"link-{Interlocked.Increment(ref _nextRemoteId)}",
            () => $"rev-{Interlocked.Increment(ref _nextRevision)}",
            DateTime.UtcNow);
        Remote = new SyntheticFileSystemClient<string>(
            "remote",
            RemoteTree,
            new RootInfo<string>(1, VolumeId: 1, RemoteTree.Root.Id) { IsEnabled = true },
            readsExposeContentStream: false,
            writesVerifyChecksum: true,
            deletionMovesToTrash: true)
        {
            CommitsDuringTransfer = true,
        };
        RemoteEvents = new SyntheticEventLog<string>(volumeId: 1);
    }

    public string Container { get; }

    public string RootPath { get; }

    public string StateDirectory { get; }

    public LocalRootBinding Binding { get; }

    public CoverageReport Coverage { get; }

    public LinuxFileSystemClient Local { get; }

    public InotifyEventLog LocalEvents { get; }

    public SyntheticTree<string> RemoteTree { get; }

    public SyntheticFileSystemClient<string> Remote { get; }

    public SyntheticEventLog<string> RemoteEvents { get; }

    public EngineDiagnostics Diagnostics { get; } = new();

    public MemoryLoggerProvider Log { get; }

    public EngineHost? Host { get; private set; }

    public static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>Deterministic content for a path and version, so every run writes identical bytes.</summary>
    public static byte[] Content(string path, int version, int length = 2048)
    {
        var seed = SHA256.HashData(Encoding.UTF8.GetBytes($"{path}#{version}"));
        var bytes = new byte[length];
        for (var offset = 0; offset < length; offset += seed.Length)
        {
            seed = SHA256.HashData(seed);
            seed.AsSpan(0, Math.Min(seed.Length, length - offset)).CopyTo(bytes.AsSpan(offset));
        }

        return bytes;
    }

    public static async Task<World> StartedAsync()
    {
        var world = new World();
        await world.StartHostAsync().ConfigureAwait(false);
        return world;
    }

    public string Full(string relativePath) => Path.Combine(RootPath, relativePath);

    public void WriteLocal(string relativePath, byte[] content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Full(relativePath))!);
        File.WriteAllBytes(Full(relativePath), content);
    }

    public async Task StartHostAsync()
    {
        Host = new EngineHost(StateDirectory, Local, LocalEvents, Remote, RemoteEvents, _loggerFactory, Diagnostics, () => Local.Listings);
        await Host.StartAsync(Cancel).ConfigureAwait(false);
    }

    /// <summary>Stops the host cleanly and starts a new one over the same state directory and replicas.</summary>
    public async Task RestartHostAsync()
    {
        await StopHostAsync().ConfigureAwait(false);
        await StartHostAsync().ConfigureAwait(false);
    }

    /// <summary>Stops the host cleanly; nothing watches the root until the next start.</summary>
    public async Task StopHostAsync()
    {
        await Host!.DisposeAsync().ConfigureAwait(false);
        Host = null;
    }

    /// <summary>Runs the engine until it settles, with local changes found by the watcher.</summary>
    public async Task<PassReport> SyncAsync(int maxPasses = 40)
    {
        var report = await Host!.RunUntilQuiescentAsync(maxPasses, Cancel).ConfigureAwait(false);
        Assert.Null(report.Failure);
        Assert.True(
            report.Quiescent,
            $"the engine did not settle within {maxPasses} passes, with {string.Join(" and ", Host.Outstanding())}; last logged:\n{string.Join('\n', Log.Entries.TakeLast(12))}");
        return report;
    }

    /// <summary>
    /// Path-to-digest map of the real local tree, read directly from disk, without the recovery area and without symbolic
    /// links.
    /// </summary>
    public SortedDictionary<string, string> LocalSnapshot()
    {
        var map = new SortedDictionary<string, string>(StringComparer.Ordinal);
        Walk(RootPath);
        return map;

        void Walk(string directory)
        {
            foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
            {
                var relative = Path.GetRelativePath(RootPath, entry.FullName);
                if (relative == RecoveryArea.FolderName || entry.LinkTarget is not null)
                {
                    continue;
                }

                if (entry is DirectoryInfo)
                {
                    map[relative] = "dir";
                    Walk(entry.FullName);
                }
                else if (Os.IsRegularFile(entry.FullName))
                {
                    map[relative] = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(entry.FullName)));
                }
            }
        }
    }

    public SortedDictionary<string, string> RemoteSnapshot() => RemoteTree.Snapshot();

    public void AssertConverged() => Assert.Equal(LocalSnapshot(), RemoteSnapshot());

    /// <summary>The remote replica's committed effects since the previous call.</summary>
    public (string Operation, string Path)[] RemoteEffects()
    {
        var effects = Remote.Effects.Skip(_remoteEffectMark).ToArray();
        _remoteEffectMark += effects.Length;
        return effects;
    }

    /// <summary>Adds a file on the web side, creating missing folders, and publishes the remote events for it.</summary>
    public SyntheticNode<string> WebAddFile(string relativePath, byte[] content)
    {
        var parent = RemoteTree.Root;
        var entries = new List<EventLogEntry<string>>();
        var parts = relativePath.Split('/');
        foreach (var name in parts[..^1])
        {
            var next = parent.Children.FirstOrDefault(child => child.Name == name);
            if (next is null)
            {
                next = RemoteTree.Folder(parent, name);
                entries.Add(Remote.EntryFor(next, EventLogChangeType.Created));
            }

            parent = next;
        }

        var file = RemoteTree.File(parent, parts[^1], content);
        entries.Add(Remote.EntryFor(file, EventLogChangeType.Created));
        RemoteEvents.Push([.. entries]);
        return file;
    }

    /// <summary>Moves a node to the web Trash and publishes its deletion.</summary>
    public void WebDelete(string relativePath)
    {
        var node = RemoteTree.FindPath(RemoteTree.Root, relativePath) ?? throw new InvalidOperationException($"No remote node at {relativePath}");
        var entry = Remote.EntryFor(node, EventLogChangeType.Deleted);
        RemoteTree.Remove(node);
        RemoteEvents.Push(entry);
    }

    public SyntheticNode<string>? RemoteNode(string relativePath) => RemoteTree.FindPath(RemoteTree.Root, relativePath);

    public async ValueTask DisposeAsync()
    {
        if (Host is not null)
        {
            await Host.DisposeAsync().ConfigureAwait(false);
        }

        LocalEvents.Dispose();
        _loggerFactory.Dispose();
        try
        {
            Directory.Delete(Container, recursive: true);
        }
        catch (IOException)
        {
            // A world left behind is replaced with the test binaries on the next build.
        }
    }
}

/// <summary>Keeps every warning and error the engine logs, with its category, for assertions and diagnosis.</summary>
internal sealed class MemoryLoggerProvider : ILoggerProvider
{
    public ConcurrentQueue<string> Entries { get; } = new();

    public ILogger CreateLogger(string categoryName) => new MemoryLogger(this, categoryName);

    public void Dispose()
    {
    }

    private sealed class MemoryLogger(MemoryLoggerProvider provider, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                provider.Entries.Enqueue($"{logLevel} {category}: {formatter(state, exception)}");
            }
        }
    }
}
