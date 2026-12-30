# Linux Client for Proton Drive Deployment

## Requirements

v1 ships as an amd64 `.deb` (x86_64: 64-bit Intel or AMD) for Ubuntu 24.04 and Debian 12 onwards. Sync folders must use ext4. The filesystem checks require never-reused mount identities, provided by Linux 6.8 or an equivalent backport; a kernel without them refuses the root. Ubuntu 24.04 supplies 6.8. On Debian 12, install the 6.12 kernel from bookworm-backports; the stock 6.1 kernel lacks the required capability. See [ConfinedRoot.OpenRegisteredRoot](../src/DriveLinux.Local/ConfinedRoot.cs).

APT supplies the declared system dependencies, including systemd 250 or later, Python 3 and sudo. The .NET runtime is bundled. The service runs independently of desktop login; the app needs a graphical session, and sign-in needs a terminal and browser. Keep an independent backup of synchronised data.

## Install

From the directory containing the downloaded package, verify its provenance with GitHub CLI before installation:

```sh
gh attestation verify proton-drive-linux_1.6.0_amd64.deb \
  --repo nshah1d/linux-client-for-proton-drive \
  --signer-workflow nshah1d/linux-client-for-proton-drive/.github/workflows/release.yml \
  --source-ref refs/tags/v1.6.0
```

The release's downloaded `attestation.sigstore.json` can be supplied with `--bundle attestation.sigstore.json`. After successful verification:

```sh
sudo apt install ./proton-drive-linux_1.6.0_amd64.deb
```

The package installs root-owned application files and these entry points:

| Location | Purpose |
| --- | --- |
| `/opt/drive-linux/` | Desktop app, service, launcher and bundled runtime |
| `/usr/bin/drive-linux` | Link to the installed launcher |
| `/usr/lib/systemd/system/drive-linux.service` | System service unit |
| `/usr/share/applications/proton-drive-linux.desktop` | Desktop menu entry |
| `/usr/share/icons/hicolor/scalable/apps/proton-drive-linux.svg` | App icon |
| `/usr/share/doc/proton-drive-linux/` | `LICENSE` and `THIRD_PARTY_NOTICES` |

The unit is enabled but stays stopped until the account setup and a stored session exist. Installation requires no Proton account details. See [build.py](../build/build.py), `pack_deb`, and [postinst](../build/debian/postinst).

## First sign-in

Open the app from the menu or with `drive-linux app` and select **Sign in**. The app opens a terminal. The same flow can run directly:

```sh
drive-linux sign-in
```

First, sudo asks for the Linux account's password so the root-owned setup can prepare the machine. Open the displayed one-time link in a browser and enter Proton's password and any second factor there, not into the setup. Keep the link private. The service starts once the completed session is stored.

Setup writes `/etc/systemd/system/drive-linux.service.d/account.conf` for the calling account. It grants access to existing Desktop, Documents, Downloads, Music, Pictures, Public and Videos directories, using the desktop's configured names, and keeps `.ssh` and `.gnupg` hidden. It creates the store key sealed to the TPM and host key, or the host key alone without a TPM, with no PCR binding. An unopenable key is replaced at a later sign-in, which starts afresh. The service uses one Linux account per machine and refuses sign-in from another.

For a directory outside the standard data folders, add writable access at sign-in. If `/mnt/data` is the chosen existing directory:

```sh
drive-linux sign-in --writable /mnt/data
```

Repeat `--writable` for further directories. This grants access only; select **Add folder** in **My computer** to register a local folder against its Proton destination. Review both locations before confirmation. See [drive-linux-setup](../src/DriveLinux.Service/Deploy/drive-linux-setup), `main`, [the launcher](../src/DriveLinux.Service/Deploy/drive-linux) and [MyComputerViewModel.cs](../src/DriveLinux.App/ViewModels/MyComputerViewModel.cs).

## Service state

Inspect the unit and the service's reported folder status with:

```sh
systemctl status drive-linux.service
drive-linux call status
```

A running unit alone does not establish that every folder is up to date. Activity shows current work, failures, conflicts and items outside synchronisation. Service data is under `/var/lib/drive-linux`; the control socket is `/run/drive-linux/control.sock`. Use [Configuration](CONFIGURATION.md) for settings and [Security](../SECURITY.md) for data protection and diagnostic-sharing limits.

After Proton refuses a refresh, folders stay signed out while the service checks the stored session immediately, then after waits of 5, 10, 20 and 40 minutes, then hourly while refusals continue. The service restarts to resume synchronisation once Proton accepts the session and the new tokens are stored. Signing out stops this recovery. Inspect the checks and Proton's refusal details with `journalctl -u drive-linux.service`. See [RefusedSessionRecovery.cs](../src/DriveLinux.Service/Remote/RefusedSessionRecovery.cs) and [Serve.RunAsync](../src/DriveLinux.Service/Remote/Serve.cs).

## Update

Install the newer `.deb` with the same `sudo apt install` command, using its actual filename. A running service restarts onto the new files; a stopped service stays stopped. The desktop app loads the new version when reopened. Updates replace the installation at `/opt/drive-linux`. See [postinst](../build/debian/postinst).

Upgrading from 1.5.2, 1.5.1, 1.5.0 or 1.0.0 to 1.6.0 keeps the saved session, folder mappings, pauses, exclusions and transfer limits. Existing engine stores remain compatible; no folder registration or fresh sign-in is required solely for the upgrade. Small-file uploads and stored-session recovery need no configuration change. The stored state can still be opened by 1.5.2. If 1.5.2 is installed again, it refuses folders holding hard-linked files and holds back deletions elsewhere in that synced folder; Proton Drive keeps what was already uploaded. See [RootRegistry.cs](../src/DriveLinux.Sync/RootRegistry.cs), [EngineSchema.cs](../src/DriveLinux.Sync/EngineSchema.cs), [SessionStore.cs](../src/DriveLinux.Service/Sessions/SessionStore.cs) and [build/pins.json](../build/pins.json).

At the first full scan after the upgrade, the client uploads once more files that an earlier version may have missed: those created on this disk later than their own modification date, whose content the client has no record of having read. This includes collections copied with their dates preserved, such as photographs, then sorted into new folders under an earlier version. The upload can be large, once. Other files are not uploaded again for the upgrade. An edit already missed in a downloaded file is uploaded when that file changes again. Folders refused by earlier versions because of hard links start uploading; every linked name becomes a separate file taking its own space on Proton Drive. See `Observe` in [ContentBaselines.cs](../src/DriveLinux.Local/ContentBaselines.cs), `ReadChildren` in [LinuxFileSystemClient.cs](../src/DriveLinux.Local/LinuxFileSystemClient.cs) and `ChangedOrMoved` in [InotifyEventLog.cs](../src/DriveLinux.Local/InotifyEventLog.cs).

## Remove or purge

Remove the application with:

```sh
sudo apt remove proton-drive-linux
```

Removal asks a running service to end its session at Proton, then stops the service and removes the app. If Proton sign-out fails, the script reports that the session needs revoking in Proton's account settings. If the service is stopped at removal and a saved session exists, revoke that session in Proton's account settings. Saved local service data remains after ordinary removal. See [prerm](../build/debian/prerm).

Purge also deletes the saved service data, sealed key and account drop-in:

```sh
sudo apt purge proton-drive-linux
```

Neither operation deletes synced folders on the computer or in Proton Drive. Kept copies inside those folders remain too. Purge removes the client's saved mappings and recovery records from its state directory, so reinstalling after purge requires fresh setup and registration. See [postrm](../build/debian/postrm).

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