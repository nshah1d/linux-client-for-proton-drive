# Linux Client for Proton Drive Architecture

Linux Client for Proton Drive synchronises existing local folders with a personal Proton Drive account. Ordinary files remain fully present on disk, without a virtual drive or on-demand provider. v1 targets amd64 systems (x86_64: 64-bit Intel or AMD) running Ubuntu 24.04 or Debian 12 onwards, with local ext4 sync folders.

The kernel must provide never-reused mount identities, available in Linux 6.8 or an equivalent backport. Without them the client refuses the root. See [ConfinedRoot.OpenRegisteredRoot](../src/DriveLinux.Local/ConfinedRoot.cs) and [statx(2)](https://man7.org/linux/man-pages/man2/statx.2.html).

Proton Docs and Sheets appear as empty `.protondoc` and `.protonsheet` placeholder files, not offline document exports. Content written into them stays local and is refused for upload. See [RemoteFileSystemClient.CreateRevisionAsync](../src/DriveLinux.Service/Remote/RemoteFileSystemClient.cs).

## Components

The desktop app and service are separate processes. Closing the app leaves synchronisation running. One service holds one Proton account and several registered folders, called roots in the code.

| Component | Responsibility |
| --- | --- |
| [DriveLinux.App](../src/DriveLinux.App/) | Avalonia desktop interface, activity, folder choices, account details, settings and tray |
| [DriveLinux.Service](../src/DriveLinux.Service/) | Browser sign-in, Proton SDK connection, local control socket and scheduling |
| [DriveLinux.Sync](../src/DriveLinux.Sync/) | Root registry, operations, recovery decisions and a host for Proton's generic synchronisation engine |
| [DriveLinux.Local](../src/DriveLinux.Local/) | Linux filesystem access, change watching, complete download publication and kept copies |

The app and commands share one local JSON interface. The app never loads Proton's cryptography. [Serve.RunAsync](../src/DriveLinux.Service/Remote/Serve.cs) joins the service components; [SyncDriver.Assemble](../src/DriveLinux.Sync/SyncDriver.cs) puts the client's checks around the engine's interfaces. [Proton engine and SDK](PROTON_ENGINE_AND_SDK.md) describes those adaptations.

## Synchronisation flow

A root pairs local storage with one Proton folder by identity. Registration refuses overlapping mappings. Adding or removing a root produces a plan and rechecks it at confirmation; removal leaves both folders' files in place. See [SyncDriver.RootAdmissions.cs](../src/DriveLinux.Sync/SyncDriver.RootAdmissions.cs), `PlanAddRootAsync` and `AdmitRemoveRootAsync`.

Local events and Proton's change feed enter separate engine adapters. The engine compares recorded state and requests file operations; the client applies exclusions, storage checks and recovery around them. Downloads finish in a temporary file before publication, keeping incomplete content out of the destination. See [EngineHost.RunUntilQuiescentAsync](../src/DriveLinux.Sync/EngineHost.cs) and [LocalDestinationRevision.cs](../src/DriveLinux.Local/LocalDestinationRevision.cs).

The client records each file's size, modification time, filesystem status change time and, when read, a content digest. If the status change time moves while size and modification time stay the same, it reads the content and compares the digest; a different digest or no saved digest marks a change. For newly encountered content, the comparison also uses the interval between status change time and modification time, so replacing a file with another of exactly the same size and date is detected. A write notification for a file with one name marks a change directly. See `Observe` and `Advance` in [ContentBaselines.cs](../src/DriveLinux.Local/ContentBaselines.cs) and `ReadEntry` in [LinuxFileSystemClient.cs](../src/DriveLinux.Local/LinuxFileSystemClient.cs).

The local watcher reports readable changes and watches new folders whatever else the same batch holds (`Resolve` and `TrackDirectory` in [InotifyEventLog.cs](../src/DriveLinux.Local/InotifyEventLog.cs)). A name the client cannot synchronise or read also causes it to request a full scan (`ReadEntry` in [LinuxFileSystemClient.cs](../src/DriveLinux.Local/LinuxFileSystemClient.cs) and `Resolve` in `InotifyEventLog.cs`). Each folder's watch is placed before its names are read (`Directories` in `LinuxFileSystemClient.cs`). A failed batch or lost events cause every watch to be placed again (`GetEventsAsync` and `Drain` in `InotifyEventLog.cs`).

A hard-linked file synchronises as an ordinary file under each name. No folder listing is refused for a hard link. Proton Drive has no links: each name is a separate file there, takes its own space and restores as a separate file. An in-place edit through one name is uploaded to Proton Drive under that name first, and under the others after the next full scan. A full scan is due an hour after the last began, or after twenty times its duration if longer (`NextVerification` in [ServiceHost.cs](../src/DriveLinux.Service/ServiceHost.cs)). Renaming a file on disk while it has other hard-link names creates a new file on Proton Drive and puts the old one in Trash. A downloaded revision replaces only its own local name, leaving the others with their existing content. See `IdentityAt` and `OpenChild` in [ConfinedRoot.cs](../src/DriveLinux.Local/ConfinedRoot.cs), `OfName` in [LocalRootBinding.cs](../src/DriveLinux.Local/LocalRootBinding.cs) and `CommitRevision` in [LocalDestinationRevision.cs](../src/DriveLinux.Local/LocalDestinationRevision.cs).

Making or removing a hard link moves the file's status change time, so the client reads its content once more to check whether it changed, even when the other name is outside the synced folder. Names in one synced folder share that content record, so the same unchanged file is read once for the check. A snapshot tool that links a whole collection every night causes the collection to be read every night. See `Observe` in [ContentBaselines.cs](../src/DriveLinux.Local/ContentBaselines.cs) and `ToInfo` in [LinuxFileSystemClient.cs](../src/DriveLinux.Local/LinuxFileSystemClient.cs).

The service enables the SDK's `DriveSmallFileUpload` flag for eligible files and revisions. The commit gate holds source content of at most 128 KiB in memory so it can be rewound; larger content or content without a reported length stays streamed. Each pass checks the root, the opened source file and its digest before the completing bytes are handed over, and a refusal survives a rewind. The SDK selects the single-request route using its own size and encryption-overhead checks. See [SmallUploadFeatureFlags.cs](../src/DriveLinux.Service/Remote/SmallUploadFeatureFlags.cs), [ReplayableGuardedContent.cs](../src/DriveLinux.Sync/ReplayableGuardedContent.cs) and [DestructiveCommitGate.cs](../src/DriveLinux.Sync/DestructiveCommitGate.cs).

## Progress, verification and failure

Roots have separate schedules and can progress concurrently. Local changes prompt work; remote checks continue between changes, failures back off, and background listing slows under machine pressure. [ServiceHost.cs](../src/DriveLinux.Service/ServiceHost.cs), `RunAsync`, owns scheduling.

Periodic scans of entire local folders find changes missed by notifications. A scan itself places no watches. A scan leaves out a new file named like an editor's temporary save until the watcher has read it. This applies only in watched folders and only when the name it extends may belong to a file; a name known to belong to a folder does not qualify. See `MayBeForming` in [InotifyEventLog.cs](../src/DriveLinux.Local/InotifyEventLog.cs), `MayBeFile` in [LinuxFileSystemClient.cs](../src/DriveLinux.Local/LinuxFileSystemClient.cs) and [ServiceHost.cs](../src/DriveLinux.Service/ServiceHost.cs). A paced [remote verifier](../src/DriveLinux.Sync/RemoteVerifier.cs) checks beyond Proton's feed and returns confirmed differences to the engine. A manual full check can delay that root's local detection while the remote traversal runs.

Status describes the latest completed pass and identifies one still running. Up-to-date status does not mean every item is supported or background verification has complete coverage. A verifier problem can leave ordinary sync running. [ActivityViewModel.cs](../src/DriveLinux.App/ViewModels/ActivityViewModel.cs) shows issues, conflicts, kept copies and excluded or unsupported items separately.

Missing or replaced storage stops the root. A directory the client cannot read faithfully keeps its previous listing, preventing omissions from becoming deletions. Symbolic links, special files and nested mounts are outside supported coverage. Registration checks available directory watches and estimated memory capacity. See [LinuxFileSystemClient.ReadChildren](../src/DriveLinux.Local/LinuxFileSystemClient.cs) and `RefuseBeyondItsLimits` in the root-admission code.

When Proton refuses the running session's refresh, the service immediately checks the stored refresh token. Further refusals leave folders signed out and schedule another check after 5, 10, 20 and 40 minutes, then hourly. An inconclusive check is retried after five minutes. Acceptance requests a service restart only after the new tokens are stored. Signing out stops recovery, including action on a check already under way. Failed checks log Proton's HTTP status, API code and message where supplied. See [RefusedSessionRecovery.cs](../src/DriveLinux.Service/Remote/RefusedSessionRecovery.cs), [StoredSessionCheck.cs](../src/DriveLinux.Service/Sessions/StoredSessionCheck.cs), [ProtonRemoteDrive.EndSessionAsync](../src/DriveLinux.Service/Remote/ProtonRemoteDrive.cs) and [Serve.RunAsync](../src/DriveLinux.Service/Remote/Serve.cs).

## Conflicts and recovery

Competing edits retain a separately synchronising conflict copy. Confirmed remote deletions preserve unique local changes before applying the deletion. When a download replaces a file, the old file waits under a hidden name beside the new one, and its receipt follows the folder wherever it is renamed or moved within the synced folder. The old file is removed only once no program has it open and it is unchanged; what a program has saved into it returns under an edit-conflict name and synchronises separately (see `FollowDirectory` and `SettleKeptPrevious` in [DownloadReceipts.cs](../src/DriveLinux.Local/DownloadReceipts.cs)). Client-managed local removals use a kept-copy area; remote removals use Proton Trash. Kept copies are excluded from sync and share the root's disk. See [DeletionGuard.cs](../src/DriveLinux.Sync/DeletionGuard.cs) and [RecoveryActions.cs](../src/DriveLinux.Local/RecoveryActions.cs) for explicit export, restore and discard operations.

Remote attempts and download receipts survive restarts. After another replacement or a rebuild of damaged sync data, a receipt stays open for a later pass, after which the old file is compared and then removed or given back. When the service stops after putting a downloaded version in place and before the engine has recorded it, the next start puts the previous file back in place, so the engine downloads the version again. The downloaded file is removed only while no program holds it and its content is unchanged (see `RecoverAtStart` and `SettleHeld` in [LocalCommitReceipts.cs](../src/DriveLinux.Sync/LocalCommitReceipts.cs), and `RollBackRevision` and `RemoveCommittedFromKeptName` in [DownloadReceipts.cs](../src/DriveLinux.Local/DownloadReceipts.cs)). Lost upload answers are checked before retrying. Control changes carry an idempotency key; acceptance alone is not completion. Pauses allow transfers already under way to finish. See [AttemptGuard.cs](../src/DriveLinux.Sync/AttemptGuard.cs), [LocalCommitReceipts.cs](../src/DriveLinux.Sync/LocalCommitReceipts.cs) and [DriverControl.cs](../src/DriveLinux.Service/Control/DriverControl.cs).

Synchronisation propagates edits and deletions and cannot replace an independent backup. The security boundaries and remaining concurrent-change limits are described in [Security](../SECURITY.md).

## Runtime and saved state

The launcher uses the bundled runtime under `/opt/drive-linux`. First sign-in runs setup through `sudo` to record the Linux account and writable folders in `/etc/systemd/system/drive-linux.service.d/account.conf` and prepare the sealed store key. The static unit requires that drop-in and a stored session. See [drive-linux-setup](../src/DriveLinux.Service/Deploy/drive-linux-setup), `main`, and [drive-linux.service](../src/DriveLinux.Service/Deploy/drive-linux.service).

Service data lives under `/var/lib/drive-linux`. The session store retains account secrets; the encrypted Drive cache is disposable. The `sync` directory holds the root registry and operation journal, plus per-root engine state, content baselines and verifier progress. Those stores are not interchangeable caches. If saved file comparison data is damaged, it is kept aside and every file is checked again; some may be uploaded once more. See [SessionSecrets.cs](../src/DriveLinux.Service/Sessions/SessionSecrets.cs) and [SyncDriver.Assemble](../src/DriveLinux.Sync/SyncDriver.cs).

## Build and verification

[build.py](../build/build.py), `prepare_vendor`, fetches Proton's three archives by commit from GitHub's API and checks their hashes and extracted Git trees. [Pins](../build/pins.json) also bind the toolchains, the patches and the packed cryptography package, and [locks](../locks/) bind every other package. A receipt identifies the build's inputs and outputs. The build compiles Proton's cryptography library, shared and static, and the client's own `libdrivelinux_altstack.so` without a build ID, removes the C compiler's ident from each output and from every member of the static archive, and refuses one that still holds an ident or build ID. A distribution's compiler package revision therefore does not reach the pinned cryptography digest through them. Native libraries that NuGet packages supply also ship in the package, and the build does not link them. See `CRYPTO_LINK_FLAGS`, `remove_compiler_ident` and `require_no_build_identity` in [build.py](../build/build.py).

From the repository root, `python3 build/build.py` builds into `~/.cache/proton-drive-linux-build/`, leaving the `.deb` and `receipt.json` there. The build checks Microsoft's runtime channel before compiling: a newer security release or an unreadable channel stops it unless `--accept-runtime <pinned version>` explicitly accepts the pinned runtime. See `check_runtime_channel` in [build.py](../build/build.py).

`python3 build/build.py --test` runs the build's Python tests and the App, Local, Service and Sync test projects. Tests require `acl` and unprivileged user namespaces, with mount namespaces for filesystem cases. `require_isolation` refuses a tested build before compilation if the host forbids them. Ubuntu's AppArmor restriction can be lifted until reboot with `sudo sysctl -w kernel.apparmor_restrict_unprivileged_userns=0`; this reduces host-wide protection, so use a suitable test machine.

Driver tests use real directories and a synthetic remote. The separate [negative controls](../build/negative_controls.py) insert defects into the build copy and require tests to reject them; they are not part of `--test`. Optional mount and scale cases require separate fixtures. Installation belongs in [Deployment](DEPLOYMENT.md).

## Release workflow

An SSH-signed tag named `v<version>` triggers [release.yml](../.github/workflows/release.yml). [verify_tag.py](../build/verify_tag.py), `check`, admits it only in the repository named by [release-trust.json](../.github/release-trust.json), at the package's version and with a signature from an allowed signer within its validity window. The trust root names the repository, signer workflow and permitted keys. An empty signer list refuses every release tag.

The workflow builds through `build.py` on GitHub's `ubuntu-24.04` runner, attests the `.deb` and receipt, then publishes the release. A fork uses the same mechanism after replacing the trust root with its own repository, workflow and signer. Each release page carries the `.deb`, `receipt.json` binding build inputs and output digests, `attestation.sigstore.json`, Proton's three pinned source archives and the cryptography patch, alongside GitHub's source archives of the tag.

Verify the downloaded package against the release workflow and tag with the command in [Deployment](DEPLOYMENT.md#install); adding `--bundle attestation.sigstore.json` uses the accompanying downloaded bundle. Two builds of the same tree differ in bytes, because Proton's SDK generates its logging members in a varying order and because `build_identity` and `build_solution` pass each build's own identity to the client's projects as `DriveLinuxBuild`, which [Directory.Build.props](../src/Directory.Build.props) reads into the assemblies' informational version, so the client's assemblies carry the identity of the build that made them and the receipt binds the bytes of the build it describes.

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