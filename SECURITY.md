# Linux Client for Proton Drive Security

Linux Client for Proton Drive synchronises selected local folders with a personal Proton Drive account. Synchronisation carries edits and deletions in both directions. Keep an independent backup.

## Trust and sign-in

Security depends on Linux, systemd, Proton and Proton's SDK. Applications running under the service's Linux account have full control of synchronisation. Root can access local files and service memory.

Sign-in uses Proton's browser page. The client receives session tokens and encryption-key material. Keep the one-time sign-in link private: possession can expose the session. Connections to Proton use certificate validation and public-key pinning. File encryption and verification use Proton's SDK; failed download verification rejects the transfer. See [SignIn.cs](src/DriveLinux.Service/Sessions/SignIn.cs), [ProtonAccountService.cs](src/DriveLinux.Service/Sessions/ProtonAccountService.cs) and [ProtonRemoteDrive.cs](src/DriveLinux.Service/Remote/ProtonRemoteDrive.cs).

A refused refresh leaves folders signed out while the service checks the stored session again, with waits that grow to an hour. If Proton accepts it and the new tokens are stored, the service restarts to resume synchronisation. Signing out on this computer stops recovery, including action on a check already under way. See [RefusedSessionRecovery.cs](src/DriveLinux.Service/Remote/RefusedSessionRecovery.cs), [StoredSessionCheck.cs](src/DriveLinux.Service/Sessions/StoredSessionCheck.cs) and `EndSessionAsync` in [ProtonRemoteDrive.cs](src/DriveLinux.Service/Remote/ProtonRemoteDrive.cs).

## Confinement and saved data

At the first sign-in, the setup creates the session-store key from 32 random bytes. `systemd-creds` seals the key to the machine's TPM 2.0 and host key, or the host key alone without a TPM. No PCR binding (boot measurements) is used. An unopenable key is replaced, requiring a fresh sign-in. The service sees the system read-only and every home as empty except folders named in the setup's drop-in; private state and runtime directories remain writable. The account's `.ssh` and `.gnupg` remain hidden. See [drive-linux-setup](src/DriveLinux.Service/Deploy/drive-linux-setup) and [drive-linux.service](src/DriveLinux.Service/Deploy/drive-linux.service).

Session tokens and account secrets are stored with AES-256-GCM encryption. The Drive cache is encrypted separately. Local synced files, recovery copies and sync databases remain unencrypted by the client; databases can expose names and paths. Use disk encryption against offline access and check folder permissions, including inherited access rules. See [SessionStore.cs](src/DriveLinux.Service/Sessions/SessionStore.cs) and [FilePermissions.cs](src/DriveLinux.Local/FilePermissions.cs).

## Local control

The desktop app controls the service through a local Unix socket. Socket permissions and kernel peer credentials restrict access to the service's Linux account. Request sizes, connection counts, waiting times and queued work are limited. Confirmation steps prevent accidental destructive actions; malicious applications under the same account retain control.

After a lost response, check the recorded operation before retrying. See [ControlServer.cs](src/DriveLinux.Service/Control/ControlServer.cs) and [DriverControl.cs](src/DriveLinux.Service/Control/DriverControl.cs).

## Files, deletions and recovery

File access checks the registered storage and stays beneath the sync folder without following symbolic links or crossing nested mounts. Invalid names are refused. Missing or replaced storage stops synchronisation. Downloads are written completely before publication. See [ConfinedRoot.cs](src/DriveLinux.Local/ConfinedRoot.cs) and [Publication.cs](src/DriveLinux.Local/Publication.cs).

Small uploads hold at most 128 KiB of source content in memory so the SDK can rewind it. Every pass checks the root, the opened source file and the content digest before handing over the completing bytes; a refusal survives a rewind. Larger uploads remain streamed through the same checks. See [ReplayableGuardedContent.cs](src/DriveLinux.Sync/ReplayableGuardedContent.cs), [GuardedContent.cs](src/DriveLinux.Sync/GuardedContent.cs) and [DestructiveCommitGate.cs](src/DriveLinux.Sync/DestructiveCommitGate.cs).

Deleting every file inside a verified sync folder can empty the remote folder without a mass-deletion prompt. Recovery preserves local content during client-managed removals, including unique local changes affected by confirmed remote deletions. The recovery budget is 8 GiB per synced folder and holds further removals when full. Kept copies are stored under `.ProtonDriveLinux` at the top of each synced folder, excluded from synchronisation. Deleting that folder destroys copies that may exist nowhere else. Activity offers export and discard for kept copies, and restore for conflicts that support it. Recovery shares the sync folder's disk and can be lost with the disk. A kept hard-linked file still shares its content with any names left on disk; an in-place write through one of them changes the kept copy too. See [DeletionGuard.cs](src/DriveLinux.Sync/DeletionGuard.cs), [RecoveryArea.cs](src/DriveLinux.Local/RecoveryArea.cs), [ServiceDriver.cs](src/DriveLinux.Service/Remote/ServiceDriver.cs) and [ActivityViewModel.cs](src/DriveLinux.App/ViewModels/ActivityViewModel.cs).

Permanent removal from Proton Trash requires a reviewed plan, explicit confirmation and a single-use deletion code. Keep the code private. Cancellation cannot reverse a completed deletion. See [SyncDriver.TrashRecovery.cs](src/DriveLinux.Sync/SyncDriver.TrashRecovery.cs).

Concurrent changes can still escape checks between validation and action. Export live databases or take a consistent snapshot before synchronising applications with related files.

## Privacy and diagnostics

SDK telemetry is disabled. Recovery content and diagnostic exports are excluded from synchronisation. Diagnostic exports omit file contents and session material, but can contain account details, filenames, paths and activity. Credential redaction leaves identifying metadata visible. Review exports before sharing. Engine logging and remote-call tracing require explicit activation. See [DiagnosticsExport.cs](src/DriveLinux.Service/Control/DiagnosticsExport.cs).

## Reporting a Vulnerability

Report vulnerabilities through GitHub's private vulnerability reporting in the repository's Security tab. If that route is unavailable, use the contact route at [nauman.cc](https://www.nauman.cc). Do not open a public issue for an undisclosed vulnerability.

Include the affected file and function, the conditions required, the observed consequence and a minimal reproduction where safe. Keep credentials, live configuration and private data out of the report.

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

Licensed under the [GNU General Public License v3.0](LICENSE).