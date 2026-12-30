# Linux Client for Proton Drive

![C#](https://img.shields.io/badge/C%23-14-512BD4?style=for-the-badge&logo=dotnet&logoColor=white)
![C](https://img.shields.io/badge/C-C11-555555?style=for-the-badge&logo=c&logoColor=white)
![Python](https://img.shields.io/badge/Python-3.11+-3776AB?style=for-the-badge&logo=python&logoColor=white)
![Go](https://img.shields.io/badge/Go-1.27.5-00ADD8?style=for-the-badge&logo=go&logoColor=white)
![SQLite](https://img.shields.io/badge/SQLite-3-003B57?style=for-the-badge&logo=sqlite&logoColor=white)
![Runtime Dependencies](https://img.shields.io/badge/Runtime_Dependencies-13_system_packages-4FC08D?style=for-the-badge)
![Licence](https://img.shields.io/badge/Licence-GPL--3.0-0078D4?style=for-the-badge)

An independent, unofficial Linux client for Proton Drive. This project is not affiliated with, endorsed by or officially supported by Proton AG. Proton and Proton Drive are trademarks of Proton AG.

The client keeps selected existing folders in continuous two-way sync with a personal Proton Drive account. Ordinary files remain available locally. A background system service does the work; the desktop app shows activity and provides control.

[Proton's published command-line client](https://github.com/ProtonDriveApps/sdk/blob/99a87d6637885d27b03a9bb11d2ecede29653bda/cli/README.md) provides command-driven transfers and scripting. This client monitors registered folders and carries later edits, moves and deletions between the computer and Proton Drive automatically. Synchronisation propagates deletions too: keep an independent backup.

---

## What It Does

- Synchronises local ext4 folders with a destination in My files or a usable shared folder.
- Keeps ordinary files fully local, with uploads, downloads, moves and renames handled in the background.
- Sends eligible small files and revisions with their metadata in one upload request; larger files use the existing streamed route.
- Checks a stored session again after Proton refuses its refresh and resumes synchronisation if Proton later accepts it. Signing out stops this recovery.
- Retains conflict copies and local kept copies, with explicit recovery decisions.
- Shows sync issues and items outside supported coverage instead of presenting them as successfully synchronised.
- Provides per-folder pauses and exclusions, account-wide transfer limits and optional desktop autostart.

Proton Docs and Sheets are empty local placeholders, not offline exports. Hard-linked files synchronise as ordinary files under each name, taking separate space on Proton Drive and restoring as separate files. Symbolic links, special files and nested mounts are outside supported coverage. The service continues when the desktop app closes; tray availability depends on the desktop.

---

## Architecture

The Avalonia desktop app controls a .NET service through a local Unix socket. The service hosts Proton's generic synchronisation engine and SDK, with Linux filesystem access, root verification, recovery records and restart handling in the client's own components. [The Proton engine and SDK reference](docs/PROTON_ENGINE_AND_SDK.md) explains that division.

Full architecture reference: [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md)

---

## Requirements

v1 supports amd64 systems (x86_64: 64-bit Intel or AMD) on Ubuntu 24.04 or Debian 12 onwards, with ext4 sync folders. The kernel must provide never-reused mount identities, available in Linux 6.8 or an equivalent backport. Ubuntu 24.04 supplies 6.8. Debian 12's stock 6.1 kernel lacks this capability; install the 6.12 kernel from bookworm-backports before registering folders.

APT installs the package's 13 declared system dependencies, including systemd 250 or later, Python 3 and sudo. The .NET runtime is bundled. First sign-in needs sudo access, a terminal and a browser; the desktop app needs a graphical session. Available disk space must accommodate the selected local content and kept copies.

Building from source needs amd64, Python 3.11 or later, `build-essential`, `git`, `patch` and `iproute2`, with `dpkg-deb` available. The build compiles the client's native library with the host's `/usr/bin/gcc` and Proton's cryptography library with the host's C compiler, linker and C library, removes the C compiler's ident from each output with `/usr/bin/objcopy` and checks each with `/usr/bin/readelf`. It accepts the packed `Proton.Cryptography` package only as the digest named in `build/pins.json`. The release is built on GitHub's `ubuntu-24.04` runner; a host whose C toolchain emits different bytes packs a different package, and the build stops at the pin with the digest it packed. Network access is required to fetch the pinned .NET SDK, Go, Proton source archives and package dependencies. Tests also need `acl` and unprivileged user namespaces. These are build and test requirements, separate from package installation.

---

## Quick Start

Download `proton-drive-linux_1.6.0_amd64.deb` from the project's [release page](https://github.com/nshah1d/linux-client-for-proton-drive/releases). Verify it with GitHub CLI before installation:

```sh
gh attestation verify proton-drive-linux_1.6.0_amd64.deb \
  --repo nshah1d/linux-client-for-proton-drive \
  --signer-workflow nshah1d/linux-client-for-proton-drive/.github/workflows/release.yml \
  --source-ref refs/tags/v1.6.0
```

The release page also carries `attestation.sigstore.json`; add `--bundle attestation.sigstore.json` to verify against that downloaded bundle. After successful verification, run these commands from the directory containing the package:

```sh
sudo apt install ./proton-drive-linux_1.6.0_amd64.deb
drive-linux sign-in
drive-linux app
```

Setup runs through sudo, which asks for the Linux account's password. Open the link shown in the terminal in a browser and complete Proton's sign-in there. Keep the link private. The service starts after the session is stored. The app's **Sign in** action offers the same flow through a terminal.

The installed app is laid out as:

```text
/opt/drive-linux/
├── drive-linux
├── desktop/
├── runtime/
└── service/
```

In **My computer**, choose **Add folder**, select the local folder and Proton destination, then review and confirm the mapping. A directory outside the setup's standard data folders needs writable access before it can be used. Full first-use and additional-directory instructions are in [Deployment](docs/DEPLOYMENT.md).

For a source build, clone the repository and run the build from its root:

```sh
git clone https://github.com/nshah1d/linux-client-for-proton-drive.git
cd linux-client-for-proton-drive
python3 build/build.py
```

The build checks the downloaded toolchains and Proton archives against `build/pins.json` and writes the `.deb` and `receipt.json` under `~/.cache/proton-drive-linux-build/`. Install that `.deb` through APT, then use the same sign-in flow above. If the pinned .NET runtime is behind a security release, or its release channel cannot be read, the build stops. `--accept-runtime <pinned version>` builds on that pinned runtime regardless; it does not update the runtime.

Run the build and tests with:

```sh
python3 build/build.py --test
```

Tests use unprivileged user and mount namespaces. If Ubuntu's AppArmor restriction refuses them, the build reports it. The following host-wide change lifts that restriction until the next boot, reducing that protection for other unprivileged processes too:

```sh
sudo sysctl -w kernel.apparmor_restrict_unprivileged_userns=0
```

Make that change only on a machine where the reduced protection is acceptable. `build/negative_controls.py` is a separate tool that inserts defects and requires tests to catch them; `--test` does not run it. See [Architecture](docs/ARCHITECTURE.md) for the release and verification mechanisms.

---

## Directory Layout

```text
.
├── .github/
│   ├── workflows/
│   │   └── release.yml
│   └── release-trust.json
├── src/
│   ├── DriveLinux.App/
│   ├── DriveLinux.Local/
│   ├── DriveLinux.Service/
│   ├── DriveLinux.Sync/
│   ├── DriveLinux.Testing/
│   ├── DriveLinux.App.Tests/
│   ├── DriveLinux.Local.Tests/
│   ├── DriveLinux.Service.Tests/
│   ├── DriveLinux.Sync.Tests/
│   ├── native/
│   └── DriveLinux.slnx
├── build/
│   ├── build.py
│   ├── pins.json
│   ├── verify_tag.py
│   ├── negative_controls.py
│   ├── test_build.py
│   ├── test_setup.py
│   ├── test_verify_tag.py
│   ├── debian/
│   └── patches/
├── locks/
├── docs/
│   ├── ARCHITECTURE.md
│   ├── CONFIGURATION.md
│   ├── DEPLOYMENT.md
│   └── PROTON_ENGINE_AND_SDK.md
├── README.md
├── SECURITY.md
├── LICENSE
└── THIRD_PARTY_NOTICES
```

`.github` holds the release workflow and its trust root. `src` holds the app, service, filesystem and synchronisation code with tests and the native runtime helper. `build` holds the build and its pins, the tag check, the negative controls, the package scripts, the source patch and their tests; `locks` pins package resolution. The root notices file preserves the full supplier texts.

---

## Licence and service

Linux Client for Proton Drive is distributed under the GNU General Public License, version 3 (GPL-3.0). Third-party components retain their own copyright notices and licence terms. The complete licence and third-party notices accompany each release.

This is a third-party application not officially supported by Proton.

Use of Proton Drive remains subject to Proton's account requirements, Terms of Service and applicable third-party integration rules. The software licence grants no right to bypass Proton's access controls, usage limits or service policies. Proton may change the service or restrict incompatible or non-compliant clients.

See [Proton's Terms of Service](https://proton.me/legal/terms), the pinned [SDK integration guidance](https://github.com/ProtonDriveApps/sdk/blob/99a87d6637885d27b03a9bb11d2ecede29653bda/README.md#usage-guidelines-for-personal-projects) and [third-party notices](THIRD_PARTY_NOTICES). Ports to other distributions are welcome for consideration.

Linux Client for Proton Drive
Copyright (C) 2026 Nauman Shahid

This program is free software: it can be redistributed and/or modified under the terms of the GNU General Public License, version 3, as published by the Free Software Foundation.

This program is distributed in the hope that it will be useful, but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the GNU General Public License for more details.

A copy of the GNU General Public License accompanies this program. It is also available at https://www.gnu.org/licenses/gpl-3.0.html.

This software contains cryptographic functionality. Publication and redistribution remain subject to applicable export-control and sanctions law. The software licence does not grant an exemption from those laws.

---

## Configuration

Settings holds desktop autostart and transfer-speed limits. Folder mappings, pauses and exclusions belong to the service and persist across restarts. Additional writable directories are selected at sign-in; filesystem access and registration for sync are separate choices.

Full configuration reference: [docs/CONFIGURATION.md](docs/CONFIGURATION.md)

---

## Deployment

The `.deb` installs the whole app and enables its system service. The first sign-in creates the account-specific setup and session. APT handles updates, removal and purge; synced folders stay in place.

Full deployment reference: [docs/DEPLOYMENT.md](docs/DEPLOYMENT.md)

---

## Security

The service verifies registered storage, uses a confined filesystem view and keeps saved sign-in material encrypted under a sealed key. Ordinary synced files and recovery copies remain unencrypted by the client. Diagnostic exports retain identifying metadata despite credential redaction. Review the trust boundaries and recovery limits before choosing folders.

Full security reference: [SECURITY.md](SECURITY.md)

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