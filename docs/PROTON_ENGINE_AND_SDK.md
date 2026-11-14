# Linux Client for Proton Drive: Proton Engine and SDK

The client runs Proton's generic synchronisation engine and Drive SDK from pinned source, without changing either. Linux filesystem adapters and the service host supply the behaviour around them. The cryptography wrapper carries one source patch.

The revisions in [build/pins.json](../build/pins.json) are:

| Upstream repository | Commit |
| --- | --- |
| ProtonDriveApps/windows-drive, generic engine and adapters | `ba24801b8e566b6d0967b602d90832389152efe7` |
| ProtonDriveApps/sdk, Drive SDK and account module | `8ffae007b0fbb8bcef53514719d6f093bb32dcf9` |
| ProtonDriveApps/dotnet-crypto, cryptography wrapper and Go backend | `d7b330494fd600a45ca3c5ca29434cfc9acf72c3` |

The comparisons below concern those commits, not every Proton app or a later release. Client confinement, key protection and socket security belong in [Security](../SECURITY.md).

## Conflicts and deletions

The engine's [edit-conflict policy](https://github.com/ProtonDriveApps/windows-drive/blob/ba24801b8e566b6d0967b602d90832389152efe7/sync/cs/src/Proton.Drive.Sdk.Sync.Engine/ConflictResolution/EditConflictResolutionPipeline.cs), `Resolve`, chooses the remote edit and requests a local backup. The client implements that request as an edit-conflict sibling that synchronises separately, preserving both versions. See [LocalDestinationRevision.cs](../src/DriveLinux.Local/LocalDestinationRevision.cs) and [ConflictTests.cs](../src/DriveLinux.Sync.Tests/ConflictTests.cs).

The engine's [delete-conflict policy](https://github.com/ProtonDriveApps/windows-drive/blob/ba24801b8e566b6d0967b602d90832389152efe7/sync/cs/src/Proton.Drive.Sdk.Sync.Engine/ConflictResolution/DeleteConflictResolutionPipeline.cs), `ResolveDeletion`, restores an object edited while deleted. The client checks confirmed remote deletions first and preserves unique local bytes in recovery before delivering the deletion to the engine. This keeps the remote deletion in effect while leaving the local edit available for a decision. Unreadable evidence holds the deletion. See [DeletionGuard.cs](../src/DriveLinux.Sync/DeletionGuard.cs) and [GuardTests.cs](../src/DriveLinux.Sync.Tests/GuardTests.cs).

## Lost answers and delayed notifications

The engine's [propagation pipeline](https://github.com/ProtonDriveApps/windows-drive/blob/ba24801b8e566b6d0967b602d90832389152efe7/sync/cs/src/Proton.Drive.Sdk.Sync.Engine/Propagation/NodePropagationPipeline.cs) records an operation after the adapter returns and removes settled deletions from its reconciliation trees. An upload can therefore reach Proton before its result reaches the engine; a later notification also needs context beyond the engine's current trees.

The client journals remote attempts and includes their identity in signed file metadata. Before repeating an uncertain upload, it checks whether Proton already holds the matching result. Separate removal records stop delayed notifications from resurrecting objects still in Trash, while allowing deliberate restores to return. See [AttemptGuard.cs](../src/DriveLinux.Sync/AttemptGuard.cs), [SuppressionFilter.cs](../src/DriveLinux.Sync/SuppressionFilter.cs), [CrashTests.cs](../src/DriveLinux.Sync.Tests/CrashTests.cs) and [SuppressionTests.cs](../src/DriveLinux.Sync.Tests/SuppressionTests.cs).

## Names and engine stores

The engine compares child names without regard to case. Its [generated-name factory](https://github.com/ProtonDriveApps/windows-drive/blob/ba24801b8e566b6d0967b602d90832389152efe7/sync/cs/src/Proton.Drive.Sdk.Sync.Shared/FileNameFactory%7BTId%7D.cs) limits names by .NET string length. The client refuses case collisions and fits generated names to ext4's UTF-8 byte limit without splitting characters. Its watcher also coordinates temporary-save holds with listings so an editor's atomic save can remain an edit of the existing remote file. See [FittedNameFactory.cs](../src/DriveLinux.Local/FittedNameFactory.cs), [InotifyEventLog.cs](../src/DriveLinux.Local/InotifyEventLog.cs), [NameFittingTests.cs](../src/DriveLinux.Local.Tests/NameFittingTests.cs) and [SaveThroughRenameTests.cs](../src/DriveLinux.Sync.Tests/SaveThroughRenameTests.cs).

The upstream [database configuration](https://github.com/ProtonDriveApps/windows-drive/blob/ba24801b8e566b6d0967b602d90832389152efe7/sync/cs/src/Proton.Drive.Sdk.Sync.DataAccess/DatabaseConfig.cs) leaves journal mode to SQLite. The host selects write-ahead logging before the engine opens its stores and schedules queries on their owning schedulers. A faulted store causes the root's engine host to reopen for a later pass. The engine still holds file trees in memory, so supported root size depends on available memory. See [EngineHost.cs](../src/DriveLinux.Sync/EngineHost.cs), `UseWriteAheadLog` and `On`, and [EngineStoreSchedulingTests.cs](../src/DriveLinux.Sync.Tests/EngineStoreSchedulingTests.cs).

## SDK cache and session lifetime

The SDK's [SQLite cache](https://github.com/ProtonDriveApps/sdk/blob/8ffae007b0fbb8bcef53514719d6f093bb32dcf9/client/cs/src/Proton.Sdk/Caching/SqliteCacheRepository.cs), `TryGet`, commits an access-time update on a cache hit. The client supplies a compatible store whose reads do not write, skips unchanged values and evicts by last write. Frequently read, long-unchanged data can consequently be evicted and fetched again. See [DriveCacheStore.cs](../src/DriveLinux.Service/Sessions/DriveCacheStore.cs), [UnchangedWritesSkipped.cs](../src/DriveLinux.Service/Sessions/UnchangedWritesSkipped.cs) and [DriveCacheStoreTests.cs](../src/DriveLinux.Service.Tests/DriveCacheStoreTests.cs).

The account module's key passphrases need durable storage rather than disposable cache entries. The client stores them separately without eviction. The account module reports token rotation through a [host callback](https://github.com/ProtonDriveApps/sdk/blob/8ffae007b0fbb8bcef53514719d6f093bb32dcf9/incubating/account/cs/src/Proton.Drive.Sdk.Account/Authentication/TokenCredential.cs); the client persists the changed pair and reports failed storage as an at-risk session, retrying the write. A restart before that write succeeds can require sign-in again. See [SessionSecrets.cs](../src/DriveLinux.Service/Sessions/SessionSecrets.cs) and [SessionTests.cs](../src/DriveLinux.Service.Tests/SessionTests.cs).

## Transfer completion

The SDK's [RevisionWriter.WriteAsync](https://github.com/ProtonDriveApps/sdk/blob/8ffae007b0fbb8bcef53514719d6f093bb32dcf9/client/cs/src/Proton.Drive.Sdk/Nodes/Upload/RevisionWriter.cs) commits an upload while writing its content. The client's engine adapter therefore treats that write as the commit boundary. Checks of the source and its digest run before the completing bytes are handed over; a failure discovered afterwards cannot undo the upload. SDK encryption and integrity verification remain in place. See [GuardedContent.cs](../src/DriveLinux.Sync/GuardedContent.cs), [RemoteRevisions.cs](../src/DriveLinux.Service/Remote/RemoteRevisions.cs) and [RemoteAdapterTests.UploadGuard.cs](../src/DriveLinux.Service.Tests/RemoteAdapterTests.UploadGuard.cs).

## Cryptography integration

The pinned [armour decoder](https://github.com/ProtonDriveApps/dotnet-crypto/blob/d7b330494fd600a45ca3c5ca29434cfc9acf72c3/src/dotnet/Pgp/PgpArmorDecoder.cs) and corresponding encoder free stream handles only on failure. The client's [pinned patch](../build/patches/dotnet-crypto/0001-armour-codecs-free-their-stream-handles.patch) frees them on success too, preventing retained streams from accumulating. The package label distinguishes the patched build. [ArmourHandleTests.cs](../src/DriveLinux.Service.Tests/ArmourHandleTests.cs) checks retention.

Proton's native Go cryptography backend shares a process with .NET. The client preloads an [alternate signal-stack library](../src/native/drivelinux_altstack.c) for that runtime interaction; service and session commands refuse startup without a sufficient stack. This changes runtime integration, not Proton's encryption format. See the pinned [Go build](https://github.com/ProtonDriveApps/dotnet-crypto/blob/d7b330494fd600a45ca3c5ca29434cfc9acf72c3/build/build-go.sh) and [SignalStackTests.cs](../src/DriveLinux.Service.Tests/SignalStackTests.cs).

---

<div align="center">
<br>

**_Architected by Nauman Shahid_**

<br>

[![Portfolio](https://img.shields.io/badge/Portfolio-nauman.cc-000000?style=for-the-badge&logo=googlechrome&logoColor=white)](https://www.nauman.cc)
[![GitHub](https://img.shields.io/badge/GitHub-nshah1d-181717?style=for-the-badge&logo=github&logoColor=white)](https://github.com/nshah1d)
[![LinkedIn](https://img.shields.io/badge/LinkedIn-Connect-0A66C2?style=for-the-badge&logo=linkedin&logoColor=white)](https://www.linkedin.com/in/nshah1d/)

</div>
<br>

Licensed under the [GNU General Public License v3.0](../LICENSE).