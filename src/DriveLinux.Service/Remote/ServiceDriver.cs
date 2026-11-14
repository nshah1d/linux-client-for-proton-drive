using DriveLinux.Local;
using DriveLinux.Sync;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;

namespace DriveLinux.Service.Remote;

/// <summary>
/// The driver over Proton for every registered root: each root's adapter, event source, inspector and Trash operations
/// address the remote folder that root is registered against, over the remote Drive with its link watched, traced when
/// <see cref="TracingDriveNodes.Variable"/> asks for it, and with the engine logging as <see cref="EngineLog.Variable"/>
/// asks.
/// </summary>
internal static class ServiceDriver
{
    /// <summary>The resident memory a root costs for each of its files, measured offline at about 4.2 KiB, almost all of it Proton's sync engine holding the tree in memory.</summary>
    internal const long BytesPerFile = 4_301;

    /// <summary>The memory kept for what does not follow the files: the 401 MB a 2 GiB transfer peaked at, and the runtime's own.</summary>
    internal const long WorkingBytes = 1L << 30;

    /// <summary>
    /// The files every root together may hold within a memory ceiling: beyond them the service would be killed at its
    /// limit and restarted again and again, every root stopped with it, which is the one failure a bound must not create.
    /// A ceiling of null leaves the size unbounded. A small machine keeps half its ceiling for what does not follow the
    /// files, since a fixed gibibyte would leave a ceiling of one gibibyte room for none.
    /// </summary>
    internal static int? SupportedFilesWithin(long? ceiling) =>
        ceiling is not { } bytes ? null : (int)Math.Clamp((bytes - Math.Min(WorkingBytes, bytes / 2)) / BytesPerFile, 0, int.MaxValue);

    /// <summary>The most bytes one root's recovery area may hold before moves into it wait for an explicit decision.</summary>
    public const long RecoveryBytesPerRoot = 8L << 30;

    /// <summary>
    /// How listings yield to the machine: held for at most two seconds while CPU or I/O has stalled some task for ten per
    /// cent of the time, or memory for one, each as the kernel's recent trend over ten seconds. Measured on a machine with
    /// a rotating disk, an idle machine stays well below each, every core busy brings CPU to about ten and one competing
    /// reader of the disk brings I/O to about sixteen; any stall on memory means the kernel has had to reclaim. Readings
    /// that cannot be read cost a pause of 50 ms instead.
    /// </summary>
    public static readonly PressurePacerOptions ListingPacing = new(
        CpuThreshold: 10,
        IoThreshold: 10,
        MemoryThreshold: 1,
        Floor: TimeSpan.FromSeconds(2),
        FallbackPause: TimeSpan.FromMilliseconds(50),
        Poll: TimeSpan.FromMilliseconds(250));

    /// <summary>How many listings pass for each one that waits on the pacer: at the two-second floor, a whole read of a root of tens of thousands of folders gains at most minutes under pressure without end.</summary>
    public const int ListingsPerPace = 100;

    /// <summary>
    /// How the background verifier's walk yields to the machine: before every listing, held at the listings' thresholds
    /// for at most ten seconds, so pressure without end holds each listing ten seconds and never stops the walk.
    /// Readings that cannot be read cost a pause of two seconds before each listing, a slow pace rather than full speed.
    /// </summary>
    public static readonly PressurePacerOptions WalkPacing = ListingPacing with
    {
        Floor = TimeSpan.FromSeconds(10),
        FallbackPause = TimeSpan.FromSeconds(2),
    };

    public static SyncDriver Create(string syncState, RootRegistry registry, IDriveNodes drive)
    {
        var attempts = new AttemptScope();
        var link = new LinkWatch(TracingDriveNodes.Enabled ? new TracingDriveNodes(drive, Console.Error) : drive);
        IDriveNodes nodes = link;
        var driver = new SyncDriver(
            syncState,
            registry,
            root =>
            {
                // One root's client and event source share what they hold of its folders; the inspector holds nothing.
                var placements = new FolderPlacements(TimeProvider.System);
                return new RemoteReplica(
                    new RemoteFileSystemClient(nodes, new RootInfo<string>(root.Id, VolumeId: 1, root.RemoteRootId) { IsEnabled = true }, attempts, placements: placements),
                    new RemoteEventLog(nodes, root.RemoteRootId, volumeId: 1, placements),
                    root.RemoteRootId,
                    new DriveInspector(nodes, root.RemoteRootId, attempts),
                    Trash: new RemoteTrash(nodes, root.RemoteRootId),
                    Session: drive as ISessionState,
                    Link: link);
            },
            EngineLog.Factory(Console.Error, Environment.GetEnvironmentVariable(EngineLog.Variable)),
            TimeProvider.System)
        {
            SupportedFiles = SupportedFilesWithin(MemoryCeiling.Read() ?? MemoryCeiling.HalfOfTheMachine()),
            ListingGate = new ListingGate(new PressurePacer(ListingPacing), ListingsPerPace),
            // The limits the HTTP pipeline of every Proton request reads, so a change through the socket reaches them.
            Bandwidth = BandwidthLimits.Process,
        };
        driver.SetRecoveryBudget(RecoveryBytesPerRoot);
        return driver;
    }
}
