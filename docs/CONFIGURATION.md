# Linux Client for Proton Drive Configuration

Folder mappings, pauses, exclusions and bandwidth limits persist across restarts. Change them through the app or local control interface; direct database edits bypass validation. Desktop autostart is separate. `drive-linux call roots` lists registered folders and their identifiers.

## Folders and pauses

Initially no folders are registered. Select an existing local directory and a My files destination or usable shared folder. Missing My files folders are created at confirmation. The control interface can select My files itself explicitly. Overlapping mappings are refused. See [DriverControl.RootToAddAsync](../src/DriveLinux.Service/Control/DriverControl.cs) and [SyncDriver.RootAdmissions.cs](../src/DriveLinux.Sync/SyncDriver.RootAdmissions.cs).

Folders start unpaused. The app offers one, four or eight hours, 8 am tomorrow, or until resumed. Control callers can supply a future ISO 8601 `until` timestamp with a UTC offset, or omit it for an indefinite pause. Resume occurs at the first pass after expiry; transfers already under way can finish. See [PauseChoice.cs](../src/DriveLinux.App/ViewModels/PauseChoice.cs) and [SyncDriver.Apply](../src/DriveLinux.Sync/SyncDriver.cs).

## Transfer speeds

Upload and download are initially unlimited. Settings accepts enabled limits from 256 KB/s through 10 GB/s, using powers of 1,024 despite the labels: 1,024 KB/s means 1 MiB/s. **Save limits** saves both directions together.

Limits share file-transfer capacity across the account's roots and affect running transfers. Metadata requests remain outside the limit. Invalid values leave saved limits unchanged; the minimum avoids transfer timeouts.

Control callers use `set_bandwidth` with integer `upload_bytes_per_second` and `download_bytes_per_second`: `0` means unlimited; otherwise each accepts 262,144 through 10,737,418,240 bytes per second. `bandwidth` reads the current values. See [SettingsViewModel.cs](../src/DriveLinux.App/ViewModels/SettingsViewModel.cs), `Shown` and `Sent`, and [BandwidthLimits.cs](../src/DriveLinux.Sync/BandwidthLimits.cs), `Refusal`.

The small-file upload route is enabled automatically and has no setting. Its requests share the upload limit; larger files keep the streamed route. See [SmallUploadFeatureFlags.cs](../src/DriveLinux.Service/Remote/SmallUploadFeatureFlags.cs) and [ShapedTransfers.Shape](../src/DriveLinux.Service/Remote/ShapedTransfers.cs).

## Open on startup

This switch opens the app at desktop sign-in and is off without an autostart entry. Turning it off leaves the service running.

The entry is `autostart/proton-drive-linux.desktop` beneath an absolute `XDG_CONFIG_HOME`, or the account's `.config` directory otherwise. See [Autostart.ForThisUser](../src/DriveLinux.App/Desktop/Autostart.cs).

## Exclusion rules

Each root's rules start empty unless supplied at registration. Through the control interface, `exclusions` reads them and `set_exclusions` replaces the complete list for a `root_id`; `rules` is an array of strings. Use a fresh idempotency key for a new change and the same key when retrying that request.

Rules match case-sensitively in both directions. A matched folder excludes its descendants. The syntax is a subset of gitignore patterns, not a `.gitignore` file:

| Pattern | Match |
| --- | --- |
| `node_modules` | That name at any depth |
| `*.log` | Matching names at any depth |
| `/drafts` | That name directly below the sync root |
| `build/cache` | That path from the sync root |
| `tmp/` | Folders named `tmp` and their contents |
| `docs/**/old` | `old` beneath `docs`, across any number of intervening folders |

`*` matches within a name; `?` matches one UTF-16 code unit; a whole `**` segment crosses folders. Other characters are literal. Negation, comments and escaping are unsupported. Blank, duplicate, root-wide or malformed rules are refused. Up to 256 rules are accepted, each at most 1,024 UTF-16 code units. Invalid changes preserve the existing list. See [ExclusionRules.cs](../src/DriveLinux.Sync/ExclusionRules.cs), `Parse` and `Compile`.

Adding a rule leaves existing copies in place. Moving a synced item into an excluded folder instead removes its old counterpart through Trash or local recovery. Removing a rule includes the content again and differing versions can conflict. Changes apply between passes to both sides together. See [ExclusionFilter.cs](../src/DriveLinux.Sync/ExclusionFilter.cs) and [SyncDriver.Exclusions.cs](../src/DriveLinux.Sync/SyncDriver.Exclusions.cs).

Fixed temporary-name exclusions and reserved internal folders cannot be overridden. Activity lists items outside sync with their reasons. See [EngineHost.Ignores](../src/DriveLinux.Sync/EngineHost.cs).

## Service access to folders

The first sign-in's setup selects the Linux account and the existing desktop data folders the service may write. Additional directories are supplied through the launcher's `sign-in --writable` option, repeated for each directory. Setup retains previously recorded usable directories. This grants filesystem access; it does not register a sync folder.

The drop-in is `/etc/systemd/system/drive-linux.service.d/account.conf`. Setup reports unusable names or paths and refuses root, a different account, linked directories and protected system trees. Standard folders follow `user-dirs.dirs`; folders outside the home require an explicit writable-directory choice. See [drive-linux-setup](../src/DriveLinux.Service/Deploy/drive-linux-setup), `standard_trees`, `check_writable` and `main`. Key protection belongs in [Security](../SECURITY.md).

## Diagnostics

**Export diagnostics** in Settings shows the saved file's location. Exports retain identifying metadata despite credential redaction; review before sharing. See [DiagnosticsExport.Write](../src/DriveLinux.Service/Control/DiagnosticsExport.cs).

Stored-session recovery writes failed refresh answers to the service journal, including Proton's HTTP status, API code and message where supplied. These messages require no extra logging setting. See [RefusedSessionRecovery.cs](../src/DriveLinux.Service/Remote/RefusedSessionRecovery.cs) and [StoredSessionCheck.Describe](../src/DriveLinux.Service/Sessions/StoredSessionCheck.cs).

Two optional service environment variables enable extra logging. Both are off when unset:

| Variable | Accepted value and effect |
| --- | --- |
| `DRIVE_LINUX_ENGINE_LOG` | `Trace`, `Debug`, `Information`, `Warning`, `Error` or `Critical`, case-insensitive: writes that level and above to standard error. `None` or an unrecognised value disables it |
| `DRIVE_LINUX_TRACE` | Exactly `1`: traces remote calls, including identities and timings. Other values disable it |

Run `sudo systemctl edit drive-linux.service` and add the required `Environment=` lines under `[Service]`. For example:

```ini
[Service]
Environment=DRIVE_LINUX_ENGINE_LOG=Information
Environment=DRIVE_LINUX_TRACE=1
```

Save the drop-in, then run `sudo systemctl restart drive-linux.service` to apply it. Remove the added lines and restart to disable the extra logging. Exporting variables in an unrelated terminal does not change a running service. Engine logs can contain filenames. See [EngineLog.Factory](../src/DriveLinux.Service/Remote/EngineLog.cs) and [TracingDriveNodes.Enabled](../src/DriveLinux.Service/Remote/TracingDriveNodes.cs).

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