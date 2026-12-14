"""Verified, machine-local build of Linux Client for Proton Drive: its service and its desktop app, bound together.

Every input is checked before use: toolchain archives, and the trees extracted from them on every build, against
the digests in pins.json, upstream source archives, fetched from Proton's repositories on GitHub by the commit pins.json
pins, against their pinned digest and then against Proton's own repository, whose Git tree for that commit their extracted
content must hash to exactly, each patch to an upstream source against its pinned digest, the locally packed
Proton.Cryptography package against its pinned digest, and every package against the dependency locks kept in locks/. A patch is applied to
its extracted archive exactly, with no fuzz, and its package's label says it is patched, so patched bytes never pass
for upstream ones. The build tree is machine-local, never inside the source tree or the evidence directory and never on a
network or FUSE file system, so
toolchains, package caches and outputs stay on this machine's own disk, and a build tree that any account but the building user and root could
enter or replace is refused. The client's one native library, which gives every thread a large enough
alternate signal stack, is compiled from the client source with fixed hardening flags and shipped beside the service,
and the self-check and every test run with it preloaded, as the service runs. A successful build runs the service's
self-check and, with --test, this script's own tests and every test project, failing if any of them discovers no
tests. The self-check reaches no network beyond loopback where the host allows user namespaces, and the receipt records
whether it did; the tests run only inside those namespaces, so --test is refused before anything is built on a host
that refuses them. A pinned runtime its .NET channel has passed with a security release, or whose channel cannot be read, stops
the build unless --accept-runtime names it. It writes a receipt binding the client source, upstream archives and the patches applied to them, toolchain, the C compiler, locks, the packed
package, every output of the service and of the desktop app, the release laid out from them with the runtime they
share, the self-check result and any test results; the receipt and self-check are also copied into the evidence
directory's Builds. The evidence directory is the build root's own evidence/ unless --evidence names another.

Usage: python3 build.py [--build-root PATH] [--evidence PATH] [--test] [--update-locks] [--accept-runtime VERSION]
"""

import argparse
import datetime
import errno
import grp
import hashlib
import json
import os
import pwd
import re
import shutil
import signal
import stat
import struct
import subprocess
import sys
import tarfile
import tempfile
import urllib.request
import zipfile
from pathlib import Path

SOURCE_DIR = Path(__file__).resolve().parent.parent
PINS = json.loads((SOURCE_DIR / 'build' / 'pins.json').read_text())
# Under the building user's own cache unless --build-root names another, where nothing is shared or synchronised.
DEFAULT_BUILD_ROOT = Path.home() / '.cache' / 'proton-drive-linux-build'
SOLUTION = 'DriveLinux.slnx'
# File system types a build tree never lies on, with every FUSE type: each can change beneath the build or vanish part-way
# through it, and a toolchain's hundreds of thousands of small files would cross the link.
# The release is refused if it carries the build root's folder name, as a symbol file holds a path in parts, so a name that
# also occurs inside third-party assemblies fails only after the whole build. A short or all-letter name is such a name.
BUILD_ROOT_NAME_LENGTH = 12
REMOTE_FILE_SYSTEMS = ('nfs', 'nfs4', 'cifs', 'smb3', 'smbfs', 'afs', 'ceph', 'glusterfs', 'lustre', '9p', 'virtiofs')
LOCKS_DIR = SOURCE_DIR / 'locks'
# Inside the evidence directory: each build's receipt and self-check under its start time, and each record of the
# negative controls under the digest of the source tree they were run against.
BUILD_EVIDENCE = 'Builds'
CONTROL_EVIDENCE = 'Controls'
# Proton's organisation on GitHub. A vendored archive is accepted only from a repository there and only as the exact
# tree of the commit pins.json pins, read from GitHub, so an archive changed together with its pinned digest still cannot
# pass: Git names a tree by its content, and the source holds neither GitHub's answer nor a way to change it.
UPSTREAM_OWNER = 'ProtonDriveApps'
GITHUB_API = 'https://api.github.com'
SERVICE_OUTPUT = Path('src/DriveLinux.Service/bin/Release/net10.0/linux-x64')
REQUIRED_OUTPUTS = (
    'DriveLinux.Service', 'DriveLinux.Service.dll', 'DriveLinux.Service.deps.json', 'DriveLinux.Service.runtimeconfig.json',
    'Proton.Drive.Shared.dll', 'Proton.Drive.Sdk.Sync.Shared.dll', 'Proton.Drive.Sdk.Sync.Engine.dll',
    'Proton.Drive.Sdk.Sync.Adapter.dll', 'Proton.Drive.Sdk.Sync.DataAccess.dll', 'Proton.Sdk.dll',
    'Proton.Drive.Sdk.dll', 'Proton.Drive.Sdk.Account.dll', 'Proton.Cryptography.dll',
    'libproton_crypto.so', 'libe_sqlite3.so', 'libdrivelinux_altstack.so',
    'Deploy/drive-linux.service', 'Deploy/drive-linux', 'Deploy/drive-linux-setup', 'Deploy/proton-drive-linux.desktop',
    'Deploy/proton-drive-linux.svg', 'Deploy/openssl.cnf',
)
# The desktop app is part of every build and every installation, beside the service it reaches through the socket, so a
# build that leaves it out is refused rather than shipped as a service alone.
APP_OUTPUT = Path('src/DriveLinux.App/bin/Release/net10.0/linux-x64')
REQUIRED_APP_OUTPUTS = (
    'DriveLinux.App.dll', 'DriveLinux.App.deps.json', 'DriveLinux.App.runtimeconfig.json', 'Avalonia.dll',
    'Avalonia.X11.dll', 'Avalonia.Skia.dll', 'SkiaSharp.dll', 'libSkiaSharp.so', 'HarfBuzzSharp.dll', 'libHarfBuzzSharp.so',
    'Tmds.DBus.Protocol.dll',
)
# The one release every installation is made from, inside the build root: the service, the desktop app and the .NET
# runtime they share, laid out as an installation lays them out, every file bound by the receipt.
RELEASE = Path('release')
# The client's native library and how it is compiled. Every warning is an error, and the hardening flags give it stack
# protection, fortified libc calls, read-only relocations and no executable stack; it exports only sigaltstack. The
# linker writes no build ID, a hash of the output that would carry the compiler's ident into the bytes of a library
# whose ident is then removed.
NATIVE_SOURCE = Path('src/native/drivelinux_altstack.c')
NATIVE_LIBRARY = 'libdrivelinux_altstack.so'
# Where the library is compiled to inside the build tree; the service project ships it from there.
NATIVE_OUTPUT = Path('src/native/out')
C_COMPILER = '/usr/bin/gcc'
C_FLAGS = ('-std=c11', '-O2', '-fPIC', '-shared', '-Wall', '-Wextra', '-Werror', '-Wconversion', '-fstack-protector-strong',
           '-D_FORTIFY_SOURCE=3', '-Wl,-z,relro,-z,now,-z,noexecstack', '-Wl,--build-id=none')
# Files the service never loads, kept out of what it ships: the crypto package's static archive, which only linking uses,
# and XML documentation, which only an editor reads. Debug symbols stay, so a failure's stack trace names its line.
UNSHIPPED_SUFFIXES = ('.a', '.xml')
# The longest one test project may run, set well above the longest suite's run so only a run that has stopped making
# progress reaches it. Past it the whole run is stopped and the build fails naming the project, rather than waiting
# without end on a test that never finishes.
SUITE_TIME_LIMIT = 3 * 60 * 60
# The longest any other command the build runs may take: a restore, a build, a pack, a Go module download, a patch or a
# check, set well above the longest of them so only a command that has stopped making progress reaches it.
TOOL_TIME_LIMIT = 2 * 60 * 60
# How long a download may wait on any one read before it is refused; one that keeps receiving bytes takes as long as it needs.
DOWNLOAD_READ_TIMEOUT = 60
# The whole environment a patch runs in. patch reads VERSION_CONTROL, SIMPLE_BACKUP_SUFFIX, POSIXLY_CORRECT and
# QUOTING_STYLE among others, so a caller's environment could change what it writes; only a path and a fixed locale reach it.
PATCH_ENVIRONMENT = {'PATH': '/usr/bin:/bin', 'LC_ALL': 'C'}
# The one argument the build adds to the go build calls of dotnet-crypto's build/build-go.sh. The script exports GOFLAGS,
# CGO_LDFLAGS and CC itself, discarding whatever its caller sets, so the build makes the script's own linux/amd64 calls
# with the script's settings. The external linker binds immediately with full read-only relocations, which the script
# links without, and neither Go's build ID nor the linker's is written: both change when a distribution rebuilds its C
# compiler, whether or not the code that compiler generates does. The value holds a space, so it travels as an argument
# of its own and not in GOFLAGS, whose entries spaces separate.
CRYPTO_LINK_FLAGS = '-ldflags=-buildid= -extldflags=-Wl,-z,relro,-z,now,--build-id=none'
# The script's build modes and the file each writes for linux/amd64, in its order.
CRYPTO_GO_BUILDS = (('c-shared', 'libproton_crypto.so'), ('c-archive', 'libproton_crypto.a'))
# The section every object gcc compiles, and every start-up object it links in, names its compiler in, down to the
# distribution's package revision. Nothing reads it at run time.
COMPILER_IDENT_SECTION = '.comment'
OBJCOPY = '/usr/bin/objcopy'
# The sections that follow the build of a toolchain where a library's code does not: the compiler's ident, the linker's
# build ID and Go's. No native library the build makes may hold one.
BUILD_IDENTITY_SECTIONS = (COMPILER_IDENT_SECTION, '.note.gnu.build-id', '.note.go.buildid')
READELF = '/usr/bin/readelf'


class BuildError(Exception):
    """A verification or build step failed; the message names the step and the evidence."""


def digest(path, algorithm):
    hasher = hashlib.new(algorithm)
    with open(path, 'rb') as stream:
        for block in iter(lambda: stream.read(1 << 20), b''):
            hasher.update(block)
    return hasher.hexdigest()


def tree_digest(root):
    """Digest of every regular file's relative path and bytes, in sorted order, so equal trees hash equally."""
    hasher = hashlib.sha256()
    for path in sorted(p for p in root.rglob('*') if p.is_file()):
        hasher.update(str(path.relative_to(root)).encode() + b'\0')
        hasher.update(digest(path, 'sha256').encode() + b'\n')
    return hasher.hexdigest()


def wait_within(process, limit):
    """
    Waits for a process started in a group of its own and returns its exit code, or None when the limit passed first,
    once the whole group is stopped: the command and everything it started.
    """
    try:
        return process.wait(timeout=limit)
    except subprocess.TimeoutExpired:
        os.killpg(process.pid, signal.SIGKILL)
        process.wait()
        return None


def run(command, env, cwd=None, log=None, limit=TOOL_TIME_LIMIT):
    """Runs a tool command into its log and fails unless it exits 0 within the limit, naming the command either way."""
    with open(log, 'w') if log else open(os.devnull, 'w') as sink:
        process = subprocess.Popen(command, env=env, cwd=cwd, stdout=sink, stderr=subprocess.STDOUT, start_new_session=True)
        returncode = wait_within(process, limit)
    if returncode is None:
        raise BuildError(f'{" ".join(map(str, command))} did not finish within {limit / 60:g} minutes; see {log}')
    if returncode != 0:
        raise BuildError(f'{" ".join(map(str, command))} exited {returncode}; see {log}')


def fetch(url, destination, algorithm, expected):
    """
    Downloads once and re-verifies on every build, so a cached archive is never trusted by name alone. A read that waits
    longer than DOWNLOAD_READ_TIMEOUT refuses the download, and a download that fails leaves no partial file behind.
    """
    if not destination.exists():
        destination.parent.mkdir(parents=True, exist_ok=True)
        with tempfile.NamedTemporaryFile(dir=destination.parent, delete=False) as partial:
            try:
                with urllib.request.urlopen(url, timeout=DOWNLOAD_READ_TIMEOUT) as response:
                    shutil.copyfileobj(response, partial)
            except OSError as failure:
                os.unlink(partial.name)
                raise BuildError(f'{url} could not be downloaded: {failure}') from failure
        os.replace(partial.name, destination)
    actual = digest(destination, algorithm)
    if actual != expected:
        raise BuildError(f'{destination.name}: {algorithm} {actual} does not match the pinned {expected}')
    return actual


def extract(archive, destination, strip_first=False):
    """Extracts into an empty directory, refusing members that would land outside it."""
    if destination.exists():
        shutil.rmtree(destination)
    destination.mkdir(parents=True)
    with tarfile.open(archive) as bundle:
        members = []
        for member in bundle.getmembers():
            if strip_first:
                parts = Path(member.name).parts[1:]
                if not parts:
                    continue
                member.name = str(Path(*parts))
            members.append(member)
        bundle.extractall(destination, members=members, filter='data')


def private_group(gid, uid):
    """Whether a group holds no account but the user, as a user's private group does, so its bits admit no one else."""
    try:
        members = set(grp.getgrgid(gid).gr_mem)
        user = pwd.getpwuid(uid).pw_name
    except KeyError:
        return False
    return members <= {user} and all(account.pw_uid == uid for account in pwd.getpwall() if account.pw_gid == gid)


def carries_access_acl(path):
    """Whether a path carries an extended access ACL, whose named entries can grant what its mode bits do not show."""
    try:
        os.getxattr(path, 'system.posix_acl_access', follow_symlinks=False)
    except OSError as error:
        if error.errno in (errno.ENODATA, errno.ENOTSUP):
            return False
        raise
    return True


def confine_build_root(root):
    """
    Refuses a build root that an account other than the building user and root could change. Each directory from the
    file system's root down to it must be a real directory owned by root or the user, carry no access ACL, and give no
    other account write, unless it is sticky, where no other account may rename or remove an entry it does not own. The
    build root itself must be the user's and closed to every other account, so nothing beneath it can be reached by
    one whatever modes its files carry, and the caches inside need no walk. A group's bits count as the user's alone
    when the group holds no one else.
    """
    uid = os.getuid()
    for directory in [*reversed(root.parents), root]:
        info = os.lstat(directory)
        if not stat.S_ISDIR(info.st_mode):
            raise BuildError(f'{directory} is not a directory, so the build root cannot be shown to be the user\'s alone')
        if carries_access_acl(directory):
            raise BuildError(f'{directory} carries an access ACL, which can grant other accounts what its mode does not show')
        if directory == root:
            break
        if info.st_uid not in (0, uid):
            raise BuildError(f'{directory} belongs to uid {info.st_uid}, which could replace the build root')
        shared = info.st_mode & stat.S_IWOTH or (info.st_mode & stat.S_IWGRP and not private_group(info.st_gid, uid))
        if shared and not info.st_mode & stat.S_ISVTX:
            raise BuildError(f'{directory} ({stat.filemode(info.st_mode)}) can be written by other accounts, which could replace the build root')
    if info.st_uid != uid:
        raise BuildError(f'{root} belongs to uid {info.st_uid}, not to the building user')
    if info.st_mode & stat.S_IRWXO or (info.st_mode & stat.S_IRWXG and not private_group(info.st_gid, uid)):
        raise BuildError(f'{root} ({stat.filemode(info.st_mode)}) is open to other accounts; close it with chmod go= {root}')


def file_system_type(path, table=Path('/proc/self/mountinfo')):
    """The type of the file system a path lies on, which need not exist yet: that of the longest mount point holding it, the last mounted there."""
    found, kind = -1, ''
    for line in table.read_text().splitlines():
        before, after = line.split(' - ', 1)
        point = re.sub(r'\\([0-7]{3})', lambda escape: chr(int(escape[1], 8)), before.split()[4])
        if (str(path) == point or str(path).startswith(point.rstrip('/') + '/')) and len(point) >= found:
            found, kind = len(point), after.split()[0]
    return kind


def prepare_build_root(root, evidence=None):
    """
    Refuses a build root inside the source tree or the evidence directory, or holding the source tree, off this machine's
    own disks or open to other accounts, creating a missing one closed to them.
    """
    for kept in (SOURCE_DIR, evidence):
        if kept is not None and (root == kept or kept in root.parents):
            raise BuildError(f'the build root must lie outside {kept}, whose files may be synchronised or shared')
    if root in SOURCE_DIR.parents:
        raise BuildError(f'the build root must not hold the source tree {SOURCE_DIR}, which the build would copy into itself')
    if len(root.name) < BUILD_ROOT_NAME_LENGTH or root.name.isalpha():
        raise BuildError(f'the build root\'s folder name {root.name!r} would occur in the assemblies the release is searched for it in; '
                         f'name it with {BUILD_ROOT_NAME_LENGTH} characters or more and at least one that is no letter')
    kind = file_system_type(root)
    if kind.startswith('fuse') or kind in REMOTE_FILE_SYSTEMS:
        raise BuildError(f'the build root must be machine-local, and {root} lies on {kind}')
    root.mkdir(mode=0o700, parents=True, exist_ok=True)
    confine_build_root(root)
    (root / 'logs').mkdir(exist_ok=True)


def install_toolchain(root):
    """
    Installs each toolchain from its verified archive and proves on every build that its extracted tree is the tree
    pinned for that archive, so a tree changed in the build root is never built with. The marker beside
    each tree records only the archive it was extracted from, to decide whether to extract again, and vouches for nothing.
    """
    toolchain = root / 'toolchain'
    downloads = root / 'downloads'
    dotnet = PINS['dotnet']
    go = PINS['go']
    fetch(dotnet['url'], downloads / dotnet['archive'], 'sha512', dotnet['sha512'])
    fetch(go['url'], downloads / go['archive'], 'sha256', go['sha256'])
    trees = {}
    for name, pinned, strip in (('dotnet', dotnet, False), ('go', go, True)):
        tree = toolchain / name
        marker = toolchain / f'{name}.installed.json'
        archive_sha256 = digest(downloads / pinned['archive'], 'sha256')
        recorded = json.loads(marker.read_text()) if marker.exists() else {}
        if recorded.get('archive_sha256') != archive_sha256 or not tree.exists():
            extract(downloads / pinned['archive'], tree, strip_first=strip)
            marker.write_text(json.dumps({'archive_sha256': archive_sha256}) + '\n')
        actual = tree_digest(tree)
        if actual != pinned['tree_sha256']:
            raise BuildError(f'{name} toolchain tree is {actual}, not the tree {pinned["tree_sha256"]} pinned for {pinned["archive"]}')
        trees[name] = actual
    return {
        'dotnet_sdk': dotnet['sdk'],
        'dotnet_runtime': dotnet['runtime'],
        'dotnet_archive_sha512': dotnet['sha512'],
        'dotnet_tree_sha256': trees['dotnet'],
        'go': go['version'],
        'go_archive_sha256': go['sha256'],
        'go_tree_sha256': trees['go'],
    }


def environment(root):
    """Confines HOME, every cache and the toolchain to the build root and switches telemetry off."""
    toolchain = root / 'toolchain'
    env = {
        'PATH': f'{toolchain / "dotnet"}:{toolchain / "go" / "bin"}:/usr/bin:/bin',
        'HOME': str(root / 'home'),
        'DOTNET_ROOT': str(toolchain / 'dotnet'),
        'DOTNET_CLI_HOME': str(root / 'home'),
        'NUGET_PACKAGES': str(root / 'cache' / 'nuget'),
        'NUGET_HTTP_CACHE_PATH': str(root / 'cache' / 'nuget-http'),
        'DOTNET_CLI_TELEMETRY_OPTOUT': '1',
        'DOTNET_NOLOGO': '1',
        'DOTNET_SKIP_FIRST_TIME_EXPERIENCE': '1',
        'DOTNET_GENERATE_ASPNET_CERTIFICATE': 'false',
        # Resident MSBuild nodes and compiler servers outlive a build and keep running the bytes they loaded, so a
        # later build would compile with code its toolchain check never saw; every process starts fresh instead.
        'MSBUILDDISABLENODEREUSE': '1',
        'DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER': '1',
        'UseSharedCompilation': 'false',
        'GOPATH': str(root / 'cache' / 'gopath'),
        'GOMODCACHE': str(root / 'cache' / 'gomod'),
        'GOCACHE': str(root / 'cache' / 'gobuild'),
        'GOTOOLCHAIN': 'local',
        'GOTELEMETRY': 'off',
    }
    return env


def git_tree(directory):
    """
    The Git tree identity of a directory's content, every file included whatever ignore rules it carries, computed by git
    with an index kept outside the directory so nothing is added to it.
    """
    with tempfile.TemporaryDirectory() as git_dir:
        env = {'GIT_DIR': git_dir, 'GIT_WORK_TREE': str(directory), 'GIT_CONFIG_NOSYSTEM': '1', 'GIT_CONFIG_GLOBAL': '/dev/null',
               'HOME': git_dir, 'PATH': '/usr/bin:/bin'}
        try:
            for command in (['git', 'init', '-q'], ['git', '-c', 'core.autocrlf=false', '-c', 'core.fileMode=true', '-c', 'core.symlinks=true', 'add', '-A', '-f']):
                subprocess.run(command, env=env, cwd=directory, check=True, capture_output=True, timeout=TOOL_TIME_LIMIT)
            return subprocess.run(['git', 'write-tree'], env=env, cwd=directory, check=True, capture_output=True, text=True, timeout=TOOL_TIME_LIMIT).stdout.strip()
        except subprocess.TimeoutExpired as failure:
            raise BuildError(f'{directory}: git did not name its tree within {TOOL_TIME_LIMIT / 60:g} minutes') from failure


def upstream_tree(repository, commit):
    """The tree of a commit as GitHub serves it for the repository."""
    request = urllib.request.Request(f'{GITHUB_API}/repos/{repository}/git/commits/{commit}',
                                     headers={'Accept': 'application/vnd.github+json', 'User-Agent': 'drive-linux-build'})
    try:
        with urllib.request.urlopen(request, timeout=60) as response:
            answer = json.load(response)
    except (OSError, ValueError) as failure:
        raise BuildError(f'{repository}: GitHub could not give the tree of commit {commit}, so the archive cannot be proved: {failure}') from failure
    if not isinstance(answer, dict) or not isinstance(answer.get('tree'), dict):
        raise BuildError(f'{repository}: GitHub answered for commit {commit} without a tree')
    if answer.get('sha') != commit:
        raise BuildError(f'{repository}: GitHub answered for {answer.get("sha")}, not the recorded commit {commit}')
    return answer['tree']['sha']


DOTNET_CHANNEL = 'https://builds.dotnet.microsoft.com/dotnet/release-metadata/{channel}/releases.json'
CHANNEL_TIMEOUT = 60


def version_key(version):
    """A release version as numbers for ordering, its prerelease label set aside."""
    return tuple(int(part) for part in version.split('-')[0].split('.'))


def security_releases_after(metadata, pinned):
    """The security releases in a channel's release metadata newer than the pinned runtime, newest first."""
    newer = {release['release-version'] for release in metadata.get('releases', [])
             if release.get('security') and version_key(release['release-version']) > version_key(pinned)}
    return sorted(newer, key=version_key, reverse=True)


def check_runtime_channel(accepted):
    """
    Refuses a build on a runtime its channel has passed with a security release, and returns what the channel said for
    the receipt. The runtime ships inside the release and runs every request to Proton, so a fix Microsoft has
    published for it is not left out by default. A channel that cannot be read refuses the build likewise, because a
    build that cannot see the channel cannot say its runtime is current. Naming the pinned runtime in accepted builds
    on it all the same, and the receipt records that it was accepted.
    """
    pinned = PINS['dotnet']['runtime']
    channel = '.'.join(pinned.split('.')[:2])
    url = DOTNET_CHANNEL.format(channel=channel)
    taken = accepted == pinned
    try:
        with urllib.request.urlopen(url, timeout=CHANNEL_TIMEOUT) as response:
            metadata = json.loads(response.read())
    except (OSError, ValueError) as error:
        if taken:
            return {'channel': url, 'read': False, 'error': str(error), 'accepted_runtime': pinned}
        raise BuildError(f'the .NET {channel} release metadata at {url} could not be read ({error}), so the pinned runtime {pinned} '
                         f'cannot be shown current; build with --accept-runtime {pinned} to build on it regardless') from error
    behind = security_releases_after(metadata, pinned)
    if behind and not taken:
        raise BuildError(f'the pinned runtime {pinned} is behind the security release {behind[0]} of the .NET {channel} channel; '
                         f'pin that release, or build with --accept-runtime {pinned} to build on {pinned} regardless')
    return {
        'channel': url,
        'read': True,
        'latest_runtime': metadata.get('latest-runtime'),
        'latest_release_date': metadata.get('latest-release-date'),
        'security_releases_after_pin': behind,
        'accepted_runtime': pinned if taken else None,
    }


def archive_url(repository, commit):
    """Where GitHub's API serves the archive of one commit of a repository."""
    return f'{GITHUB_API}/repos/{repository}/tarball/{commit}'


def prepare_vendor(root):
    """
    Fetches each pinned upstream archive by its commit into the build root, once, and checks it against its pinned digest
    on every build, proves the extracted content is the tree of that commit in Proton's repository on GitHub, then
    applies its pinned patches. GitHub does not promise an archive's bytes stay the same, so an archive it serves
    differently fails its digest and the build stops, rather than building from bytes nobody pinned.
    """
    # GitHub's answer for each commit is kept in the machine-local build root, so builds made in quick succession stay
    # within GitHub's unauthenticated request limit; every build still hashes its own tree.
    known_path = root / 'upstream_trees.json'
    known_trees = json.loads(known_path.read_text()) if known_path.exists() else {}
    record = []
    for repository, pinned in PINS['sources']['repositories'].items():
        if not repository.startswith(f'{UPSTREAM_OWNER}/'):
            raise BuildError(f'{repository} is not one of Proton\'s repositories')
        name = repository.split('/')[1]
        archive = root / 'downloads' / f'{name}-{pinned["commit"]}.tar.gz'
        fetch(archive_url(repository, pinned['commit']), archive, 'sha256', pinned['archive_sha256'])
        destination = root / 'vendor' / name
        extract(archive, destination, strip_first=True)
        files = sum(1 for path in destination.rglob('*') if path.is_file())
        tree = git_tree(destination)
        key = f'{repository}@{pinned["commit"]}'
        expected = known_trees.get(key) or upstream_tree(repository, pinned['commit'])
        if tree != expected:
            raise BuildError(f'{repository}: the extracted content is Git tree {tree}, but commit {pinned["commit"]} is tree {expected} on GitHub')
        known_trees[key] = expected
        known_path.write_text(json.dumps(known_trees, indent=1, sort_keys=True) + '\n')
        patches = apply_patches(repository, destination, root / 'logs')
        record.append({'repository': repository, 'commit': pinned['commit'], 'archive_sha256': pinned['archive_sha256'], 'git_tree': tree, 'files': files, 'patches': patches})
    return record


def apply_patches(repository, destination, logs):
    """
    Applies the patches pinned for one repository to its extracted tree, in order, each only when its digest is the pinned
    one and only when it applies exactly, so a patch never lands on upstream code it was not written against.
    """
    applied = []
    for patch in PINS.get('patches', []):
        if patch['repository'] != repository:
            continue
        path = SOURCE_DIR / patch['file']
        if digest(path, 'sha256') != patch['sha256']:
            raise BuildError(f'{patch["file"]} differs from its pinned digest')
        run(['patch', '-p1', '--forward', '--batch', '--fuzz=0', '--no-backup-if-mismatch', '-i', str(path)], dict(PATCH_ENVIRONMENT),
            cwd=destination, log=logs / f'patch_{path.stem}.log')
        applied.append({'file': patch['file'], 'sha256': patch['sha256']})
    return applied


def lock_paths(root):
    return sorted(path.relative_to(root) for path in root.glob('**/packages.lock.json') if 'cache' not in path.parts)


def place_locks(root, update):
    """Copies the preserved locks into the build tree; without them a build is refused unless locks are being updated."""
    preserved = sorted(path.relative_to(LOCKS_DIR) for path in LOCKS_DIR.glob('**/packages.lock.json')) if LOCKS_DIR.exists() else []
    if not preserved and not update:
        raise BuildError(f'no dependency locks in {LOCKS_DIR}; run once with --update-locks to create them')
    if not update:
        for relative in preserved:
            (root / relative).parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(LOCKS_DIR / relative, root / relative)
    return preserved


def preserve_locks(root, preserved, update):
    """Keeps the build's locks in the source tree, and proves a locked build left them byte for byte unchanged."""
    produced = lock_paths(root)
    if update:
        if LOCKS_DIR.exists():
            shutil.rmtree(LOCKS_DIR)
        for relative in produced:
            (LOCKS_DIR / relative).parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(root / relative, LOCKS_DIR / relative)
    elif set(produced) != set(preserved):
        raise BuildError('the restored projects do not match the preserved dependency locks')
    else:
        for relative in produced:
            if digest(root / relative, 'sha256') != digest(LOCKS_DIR / relative, 'sha256'):
                raise BuildError(f'{relative} changed during a locked restore')
    return {str(relative): digest(root / relative, 'sha256') for relative in produced}


def restore_flags(update):
    return ['-p:RestorePackagesWithLockFile=true'] + ([] if update else ['--locked-mode'])


def build_crypto(root, env, update):
    """Builds the Go library for linux-x64 and packs Proton.Cryptography under its source-commit label."""
    pins = PINS['proton_cryptography']
    commit = PINS['sources']['repositories'][pins['source_repository']]['commit']
    # The label names the source commit as its first identifier after "src", and any later identifier marks the patches.
    suffix = pins['label'].split('-src.')[1].split('.')[0]
    if not commit.startswith(suffix):
        raise BuildError(f'crypto label {pins["label"]} does not name source commit {commit}')
    crypto = root / 'vendor' / 'dotnet-crypto'
    logs = root / 'logs'
    run(['go', 'mod', 'download'], env, cwd=crypto / 'src' / 'go', log=logs / 'go_mod_download.log')
    run(['go', 'mod', 'verify'], env, cwd=crypto / 'src' / 'go', log=logs / 'go_mod_verify.log')
    for mode, command in crypto_go_commands(crypto):
        run(command, crypto_environment(env), cwd=crypto, log=logs / f'build_go_{mode}.log')
        remove_compiler_ident(Path(command[-1]), logs)
        require_no_build_identity(Path(command[-1]))
    feed = root / 'feed'
    if feed.exists():
        shutil.rmtree(feed)
    feed.mkdir()
    project = 'src/dotnet/Proton.Cryptography.csproj'
    run(['dotnet', 'restore', project, *restore_flags(update), *config_flags(root)], env, cwd=crypto, log=logs / 'restore_crypto.log')
    # The path map and continuous-integration build keep the build root out of the assembly, the Go library carries
    # neither a build ID nor the C compiler's ident, and normalising the archive removes pack-time timestamps, so every
    # build root packs identical bytes. The pinned digest and the dependency locks each refuse any other package.
    run(['dotnet', 'pack', project, '-c', 'Release', '--no-restore', f'-p:Version={pins["label"]}', '-p:ContinuousIntegrationBuild=true',
         '-p:Deterministic=true', f'-p:PathMap={crypto}=/_/', '--output', str(feed)],
        env, cwd=crypto, log=logs / 'pack_crypto.log')
    package = feed / f'Proton.Cryptography.{pins["label"]}.nupkg'
    normalise_package(package)
    package_sha256 = check_package_pin(pins, digest(package, 'sha256'))
    forget_cached_package(root, 'Proton.Cryptography', pins['label'])
    native = crypto / 'bin' / 'runtimes' / 'linux-x64' / 'native' / 'libproton_crypto.so'
    require_bind_now(native)
    return {'label': pins['label'], 'source_commit': commit, 'package_sha256': package_sha256, 'native_sha256': digest(native, 'sha256')}


def crypto_go_commands(crypto):
    """
    The go build calls build/build-go.sh makes for linux/amd64, by build mode, each with the build's link flags and
    writing, as its last argument, where the package collects them.
    """
    output = crypto / 'bin' / 'runtimes' / 'linux-x64' / 'native'
    output.mkdir(parents=True, exist_ok=True)
    return [(mode, ['go', 'build', '-C', str(crypto / 'src' / 'go'), f'-buildmode={mode}', CRYPTO_LINK_FLAGS, '-o', str(output / name)])
            for mode, name in CRYPTO_GO_BUILDS]


def crypto_environment(env):
    """The environment build/build-go.sh gives go build for linux/amd64."""
    return {**env, 'GOFLAGS': '-trimpath', 'CGO_ENABLED': '1', 'CGO_LDFLAGS': '-s -w',
            'GOOS': 'linux', 'GOARCH': 'amd64', 'CC': 'x86_64-linux-gnu-gcc'}


def remove_compiler_ident(library, logs):
    """
    Removes the C compiler's ident from a native library, or from every member of a static archive, in place. With it
    in, the packed Proton.Cryptography, and so its pinned digest, would change whenever a distribution revised its
    compiler package, and a host carrying another revision of the same compiler could not build the pinned package;
    the client's own library would differ between two such hosts in the same way.
    """
    run([OBJCOPY, f'--remove-section={COMPILER_IDENT_SECTION}', str(library)], {'PATH': '/usr/bin:/bin'}, log=logs / f'remove_ident_{library.name}.log')


def require_no_build_identity(library):
    """
    Refuses a native library, or a static archive with any member, that holds the compiler's ident or a build ID, read
    from the sections the file itself lists. The link flags and the removal are what keep them out; this is the proof
    on the bytes that ship, so a toolchain that stops honouring a flag stops the build that first meets it, where the
    library's digest would otherwise follow the host unnoticed until the host's compiler was next revised.
    """
    listed = subprocess.run([READELF, '--wide', '--section-headers', str(library)], env={'PATH': '/usr/bin:/bin', 'LC_ALL': 'C'},
                            capture_output=True, text=True, check=False, timeout=TOOL_TIME_LIMIT)
    names = set(re.findall(r'^\s*\[\s*\d+\]\s+(\S+)', listed.stdout, re.MULTILINE))
    if listed.returncode != 0 or not names:
        raise BuildError(f'{library.name}: its sections could not be read, so it cannot be shown to hold no build ID or compiler ident: {listed.stderr.strip()}')
    held = sorted(names.intersection(BUILD_IDENTITY_SECTIONS))
    if held:
        raise BuildError(f'{library.name} holds {", ".join(held)}, which follow the build of the toolchain and not the library\'s code')


# The ELF values the dynamic loader reads for immediate binding, from glibc's elf/elf.h
# (https://github.com/bminor/glibc/blob/04e750e75b73957cf1c791535a3f4319534a52fc/elf/elf.h): a DT_BIND_NOW entry, DF_BIND_NOW in DT_FLAGS or DF_1_NOW in
# DT_FLAGS_1 each binds an object immediately, as elf/get-dynamic-info.h translates them
# (https://github.com/bminor/glibc/blob/04e750e75b73957cf1c791535a3f4319534a52fc/elf/get-dynamic-info.h).
PT_LOAD, PT_DYNAMIC = 1, 2
DT_NULL, DT_BIND_NOW, DT_FLAGS, DT_FLAGS_1 = 0, 24, 30, 0x6FFFFFFB
DF_BIND_NOW, DF_1_NOW = 0x8, 0x1


def require_bind_now(library):
    """
    Refuses a native library the dynamic loader would bind lazily: bound lazily, its global offset table stays writable
    for the life of the process, where immediate binding lets the loader make it read-only.
    """
    try:
        image = library.read_bytes()
    except OSError as failure:
        raise BuildError(f'{library.name} could not be read: {failure}') from failure
    if not binds_immediately(library.name, image):
        raise BuildError(f'{library.name} is linked for lazy binding, so its relocations stay writable once loaded')


def binds_immediately(name, image):
    """
    Whether a 64-bit little-endian ELF object binds immediately. The dynamic array is read where the loader reads it:
    at the address the dynamic segment names, inside the one loaded segment that maps it from the file, up to its
    terminating entry, with a tag it repeats taken at its last entry, as the loader keeps it. No text in the object, a
    dependency's name included, can stand in for a flag.
    """
    if len(image) < 64 or image[:4] != b'\x7fELF' or image[4] != 2 or image[5] != 1:
        raise BuildError(f'{name} is not a 64-bit little-endian ELF object, so how it binds cannot be read')
    try:
        (table,) = struct.unpack_from('<Q', image, 32)
        entry_size, count = struct.unpack_from('<HH', image, 54)
        if entry_size < 40:
            raise BuildError(f'{name} declares program headers of {entry_size} bytes, shorter than an ELF64 program header')
        segments = [struct.unpack_from('<I4xQQ8xQ', image, table + index * entry_size) for index in range(count)]
        dynamic = [(address, size) for kind, _, address, size in segments if kind == PT_DYNAMIC]
        if len(dynamic) != 1:
            raise BuildError(f'{name} has {len(dynamic)} dynamic segments, where a shared library has one')
        address, size = dynamic[0]
        mapped = [offset + address - start for kind, offset, start, length in segments
                  if kind == PT_LOAD and start <= address and address + size <= start + length]
        if len(mapped) != 1:
            raise BuildError(f'{name} has its dynamic segment inside {len(mapped)} loaded parts of the file rather than one')
        tags = {}
        for position in range(mapped[0], mapped[0] + size - 15, 16):
            tag, value = struct.unpack_from('<qQ', image, position)
            if tag == DT_NULL:
                break
            tags[tag] = value
    except struct.error as failure:
        raise BuildError(f'{name}: its program headers or dynamic section run past the end of the file') from failure
    return DT_BIND_NOW in tags or (tags.get(DT_FLAGS, 0) & DF_BIND_NOW) != 0 or (tags.get(DT_FLAGS_1, 0) & DF_1_NOW) != 0


def check_package_pin(pins, package_sha256):
    """
    Accepts the packed Proton.Cryptography only as its pinned digest. A pin that is missing or empty refuses the build
    too, naming the digest packed, so a new package is pinned as a deliberate change rather than taken because nothing
    named it.
    """
    pinned = pins.get('package_sha256')
    if not pinned:
        raise BuildError(f'Proton.Cryptography has no pinned digest in pins.json; this build packed {package_sha256}, which is pinned only as a deliberate change')
    if package_sha256 != pinned:
        raise BuildError(f'Proton.Cryptography rebuilt as {package_sha256}, not the pinned {pinned}')
    return package_sha256


def forget_cached_package(root, name, version):
    """
    Removes one version of a package from the build root's NuGet cache, so the next restore takes it from the feed. NuGet
    reuses a cached version without reading any source, so a package packed again under the same label, by another
    toolchain, would otherwise be built against as the bytes the cache already held while the receipt names the feed's.
    """
    cached = root / 'cache' / 'nuget' / name.lower() / version.lower()
    if cached.exists():
        shutil.rmtree(cached)


def normalise_package(package):
    """Rewrites the package with fixed entry times and attributes, since the pack step stamps each entry with the clock."""
    normalised = package.with_suffix('.normalised')
    with zipfile.ZipFile(package) as source, zipfile.ZipFile(normalised, 'w') as target:
        for entry in source.infolist():
            fixed = zipfile.ZipInfo(entry.filename, date_time=(1980, 1, 1, 0, 0, 0))
            fixed.compress_type = zipfile.ZIP_DEFLATED
            fixed.external_attr = 0o644 << 16
            fixed.create_system = 3
            target.writestr(fixed, source.read(entry.filename))
    os.replace(normalised, package)


def config_flags(root):
    """Names the client's NuGet configuration for every restore.

    Without it each project reads the configuration nearest its own directory, and the vendored SDK carries one that
    maps Proton packages to a source it never defines, so its projects resolve only from whatever the package cache
    already holds and a clean build root cannot restore.
    """
    return ['--configfile', str(root / 'src' / 'nuget.config')]


def source_digest(src):
    """
    The digest of a client source tree as the build copies it: every file but those under a directory named bin or obj,
    the native library compiled into src/native/out, and the packages.lock.json a restore writes beside each project,
    which the build places from Source/locks after this digest and binds apart. A tree a development loop has built and
    tested so hashes as the tree it was copied from.
    """
    hasher = hashlib.sha256()
    built = src / NATIVE_OUTPUT.relative_to('src')
    files = (path for path in src.rglob('*')
             if path.is_file() and path.name != 'packages.lock.json'
             and not {'bin', 'obj'} & set(path.relative_to(src).parts[:-1]) and built not in path.parents)
    for path in sorted(files):
        hasher.update(str(path.relative_to(src)).encode() + b'\0')
        hasher.update(digest(path, 'sha256').encode() + b'\n')
    return hasher.hexdigest()


def control_record(evidence, tree_sha256):
    """Where the record of the negative controls run against a source tree is filed in the evidence directory."""
    return evidence / CONTROL_EVIDENCE / f'{tree_sha256}.json'


def sync_source(root):
    """Copies the client source into the build root so restore and build output stay out of the project."""
    destination = root / 'src'
    if destination.exists():
        shutil.rmtree(destination)
    shutil.copytree(SOURCE_DIR / 'src', destination, ignore=shutil.ignore_patterns('bin', 'obj'))
    return source_digest(destination)


def build_native(root):
    """Compiles the client's native library from the synced source and returns its record for the receipt."""
    if not Path(C_COMPILER).is_file():
        raise BuildError(f'the C compiler {C_COMPILER} is not installed')
    source = root / NATIVE_SOURCE
    library = root / NATIVE_OUTPUT / NATIVE_LIBRARY
    library.parent.mkdir(parents=True, exist_ok=True)
    version = subprocess.run([C_COMPILER, '--version'], capture_output=True, text=True, check=True, timeout=TOOL_TIME_LIMIT).stdout.splitlines()[0]
    run([C_COMPILER, *C_FLAGS, f'-ffile-prefix-map={root}=/_/', '-o', str(library), str(source), '-ldl', '-lpthread'],
        {'PATH': '/usr/bin:/bin'}, log=root / 'logs' / 'build_native.log')
    remove_compiler_ident(library, root / 'logs')
    require_no_build_identity(library)
    require_bind_now(library)
    return {'compiler': version, 'flags': list(C_FLAGS), 'source_sha256': digest(source, 'sha256'), 'library_sha256': digest(library, 'sha256')}


def preloaded(root, env):
    """The build environment with the client's native library preloaded, as the unit and the launcher preload it."""
    return {**env, 'LD_PRELOAD': str(root / SERVICE_OUTPUT / NATIVE_LIBRARY)}


def build_identity(evidence_name, source_digest):
    """
    The version every client assembly carries: the build's evidence name and the first twelve characters of its source
    digest, so the service's version answer and the app's About name exactly the build and the tree it was made from.
    """
    return f'{evidence_name}+{source_digest[:12]}'


def build_solution(root, env, update, identity=None):
    logs = root / 'logs'
    label = PINS['proton_cryptography']['label']
    solution = root / 'src' / SOLUTION
    common = [f'-p:GoCryptoVersion={label}']
    # Only the client's projects read DriveLinuxBuild, in src/Directory.Build.props; Proton's vendored projects keep
    # the versions their own builds give them.
    stamp = [f'-p:DriveLinuxBuild={identity}'] if identity else []
    run(['dotnet', 'restore', str(solution), *restore_flags(update), *config_flags(root), *common], env, log=logs / 'restore.log')
    # Mapping the build root to a fixed prefix keeps it out of every assembly and symbol file, and every build, the release
    # workflow's included, is a continuous-integration build, so stored source paths are normalised the same way on every
    # machine. Proton.Drive.Sdk still differs between builds because its logging source generator emits members in a
    # varying order, so the receipt binds the hashes of this build's outputs rather than claiming them reproducible.
    run(['dotnet', 'build', str(solution), '-c', 'Release', '--no-restore', *common, *stamp, f'-p:PathMap={root}=/_/', '-p:ContinuousIntegrationBuild=true',
         '-flp:logfile=' + str(logs / 'build.log') + ';verbosity=normal'],
        env, log=logs / 'build_console.log')
    console = (logs / 'build_console.log').read_text()
    warnings = int(re.findall(r'(\d+) Warning\(s\)', console)[-1])
    errors = int(re.findall(r'(\d+) Error\(s\)', console)[-1])
    if warnings or errors:
        raise BuildError(f'build reported {warnings} warnings and {errors} errors')
    debug_outputs = [str(path.relative_to(root)) for path in root.glob('**/bin/Debug') if 'cache' not in path.parts]
    if debug_outputs:
        raise BuildError(f'Debug outputs were produced: {debug_outputs}')
    return {'warnings': warnings, 'errors': errors, **collect_outputs(root)}


def output_files(output, required, name):
    """Every file of one shipped output with its digest; refuses a missing required file or one nothing ever loads."""
    missing = [file for file in required if not (output / file).is_file()]
    if missing:
        raise BuildError(f'expected outputs missing from {output}: {missing}')
    unshipped = [str(path.relative_to(output)) for path in sorted(output.rglob('*')) if path.is_file() and path.suffix in UNSHIPPED_SUFFIXES]
    if unshipped:
        raise BuildError(f'outputs the {name} never loads were shipped: {unshipped}')
    return {str(path.relative_to(output)): digest(path, 'sha256') for path in sorted(output.rglob('*')) if path.is_file()}


def collect_outputs(root):
    """
    Binds every file the service and the desktop app ship, and the dependency graph the service's deps file declares;
    refuses either output with a required file missing.
    """
    files = output_files(root / SERVICE_OUTPUT, REQUIRED_OUTPUTS, 'service')
    app_files = output_files(root / APP_OUTPUT, REQUIRED_APP_OUTPUTS, 'desktop app')
    deps = json.loads((root / SERVICE_OUTPUT / 'DriveLinux.Service.deps.json').read_text())
    libraries = {name: {'type': entry['type'], 'sha512': entry.get('sha512')} for name, entry in sorted(deps['libraries'].items())}
    return {'output_dir': str(SERVICE_OUTPUT), 'outputs': files, 'resolved_libraries': libraries,
            'app_output_dir': str(APP_OUTPUT), 'app_outputs': app_files}


def assemble_release(root, runtime_version):
    """
    Lays out the release in the build root, `service/`, `desktop/` and `runtime/`, from this build's own outputs and the
    verified toolchain's runtime, and returns every file's digest. The app is built once and every machine installs from
    this directory alone, its bytes checked against the receipt, so no machine ever needs a build of its own. A link
    anywhere in it is refused, because the installer copies it as root and never follows one.
    """
    release = root / RELEASE
    if release.exists():
        shutil.rmtree(release)
    shutil.copytree(root / SERVICE_OUTPUT, release / 'service', symlinks=True)
    shutil.copytree(root / APP_OUTPUT, release / 'desktop', symlinks=True)
    dotnet = root / 'toolchain' / 'dotnet'
    runtime = release / 'runtime'
    runtime.mkdir(parents=True)
    shutil.copy2(dotnet / 'dotnet', runtime / 'dotnet')
    shutil.copytree(dotnet / 'host', runtime / 'host', symlinks=True)
    framework = Path('shared') / 'Microsoft.NETCore.App' / runtime_version
    shutil.copytree(dotnet / framework, runtime / framework, symlinks=True)
    linked = [str(path.relative_to(release)) for path in sorted(release.rglob('*')) if path.is_symlink()]
    if linked:
        raise BuildError(f'the release holds links, which no installation follows: {linked[:5]}')
    carrying = files_carrying_build_root(release, root)
    whole = [name for name, held in carrying if held == 'path']
    if whole:
        raise BuildError(f'the release carries the build root {root} in {whole[:5]}; no shipped file may name a path of the machine that built it')
    if carrying:
        raise BuildError(f'the release carries the build root\'s folder name {root.name!r} in {[name for name, _ in carrying][:5]}, as a symbol file holds '
                         'a path in parts or any file a common word; no shipped file may name a path of the machine that built it, and a build root '
                         'named as other text is cannot be told from one, so it needs a name no shipped file holds')
    files = {str(path.relative_to(release)): digest(path, 'sha256') for path in sorted(release.rglob('*')) if path.is_file()}
    return {'dir': str(RELEASE), 'runtime_version': runtime_version, 'files': files}


def files_carrying_build_root(release, root):
    """
    The files under the release that carry the build root, each with what it holds: 'path' for the root's whole path, or
    'name' for its own directory name alone, which is how a symbol file stores each document's path, in separate parts.
    Each is sought in UTF-8 and in the UTF-16 a .NET string is held in.
    """
    whole = [str(root).encode(encoding) for encoding in ('utf-8', 'utf-16-le')]
    name = [root.name.encode(encoding) for encoding in ('utf-8', 'utf-16-le')]
    carrying = []
    for path in sorted(release.rglob('*')):
        if path.is_file():
            content = path.read_bytes()
            if any(needle in content for needle in whole):
                carrying.append((str(path.relative_to(release)), 'path'))
            elif any(needle in content for needle in name):
                carrying.append((str(path.relative_to(release)), 'name'))
    return carrying


PACKAGE = 'proton-drive-linux'
# What the release needs on a machine of the Debian and Ubuntu family: the libraries its ELF files name, the libraries
# .NET and Avalonia load by name at run time as their own published lists give them, systemd 250 for systemd-creds and
# LoadCredentialEncrypted=, python3 for the setup and sudo for the launcher's sign-in. Ubuntu 24.04 names OpenSSL
# libssl3t64 and Debian 12 libssl3.
PACKAGE_DEPENDS = (
    'libc6 (>= 2.34)', 'libgcc-s1', 'libstdc++6', 'libfontconfig1', 'libx11-6', 'libice6', 'libsm6',
    'ca-certificates', 'libssl3t64 | libssl3', 'tzdata', 'systemd (>= 250)', 'python3', 'sudo',
)
APP_VERSION_SOURCE = Path('src/DriveLinux.Service/Sessions/SignIn.cs')
# Each file systemd and the desktop look for, copied from the release to where they look, with its mode.
PACKAGE_PLACEMENTS = (
    ('opt/drive-linux/service/Deploy/drive-linux', 'opt/drive-linux/drive-linux', 0o755),
    ('opt/drive-linux/service/Deploy/drive-linux.service', 'usr/lib/systemd/system/drive-linux.service', 0o644),
    ('opt/drive-linux/service/Deploy/proton-drive-linux.desktop', 'usr/share/applications/proton-drive-linux.desktop', 0o644),
    ('opt/drive-linux/service/Deploy/proton-drive-linux.svg', 'usr/share/icons/hicolor/scalable/apps/proton-drive-linux.svg', 0o644),
)
PACKAGE_DOCUMENTS = ('LICENSE', 'THIRD_PARTY_NOTICES')
MAINTAINER_SCRIPTS = ('postinst', 'prerm', 'postrm')
PACKAGE_DESCRIPTION = (
    'Linux Client for Proton Drive\n'
    ' An independent, unofficial Linux client for Proton Drive.\n'
    ' It keeps chosen folders in two-way sync with a personal Proton Drive account,\n'
    ' through a confined system service and a desktop app.\n'
    ' This project is not affiliated with, endorsed by or officially supported by\n'
    ' Proton AG. Proton and Proton Drive are trademarks of Proton AG.\n'
)


def package_version(source):
    """The version the package carries: the semver of the identifier the client names itself to Proton by, its one source."""
    found = re.search(r'AppVersion = "external-drive-drive_linux@(\d+\.\d+\.\d+)"', (source / APP_VERSION_SOURCE).read_text())
    if not found:
        raise BuildError(f'{APP_VERSION_SOURCE} names no version in its AppVersion, so the package has none to carry')
    return found[1]


def pack_deb(root, source, version, epoch):
    """
    Packs the laid-out release as the .deb a machine of the Debian and Ubuntu family installs, and returns its name, version,
    dependencies and SHA-256. The release goes under /opt/drive-linux as built, each file systemd and the desktop read goes
    where they read it, and the licence and notices go with the package's documents. Every file belongs to root; one the
    build made executable is 0755 and every other 0644, so the modes follow the build and not the build root's umask; and
    the archive's times are the build's own, from `epoch`.
    """
    stage = root / 'package'
    if stage.exists():
        shutil.rmtree(stage)
    shutil.copytree(root / RELEASE, stage / 'opt' / 'drive-linux', symlinks=True)
    for origin, destination, _ in PACKAGE_PLACEMENTS:
        (stage / destination).parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(stage / origin, stage / destination)
    documents = stage / 'usr' / 'share' / 'doc' / PACKAGE
    documents.mkdir(parents=True)
    for name in PACKAGE_DOCUMENTS:
        if not (source / name).is_file():
            raise BuildError(f'the source carries no {name}, which the package ships with its documents')
        shutil.copyfile(source / name, documents / name)
    (stage / 'usr' / 'bin').mkdir(parents=True)
    for path in [stage, *stage.rglob('*')]:
        path.chmod(0o755 if path.is_dir() or path.stat().st_mode & 0o111 else 0o644)
    for _, destination, mode in PACKAGE_PLACEMENTS:
        (stage / destination).chmod(mode)
    (stage / 'opt' / 'drive-linux' / 'service' / 'Deploy' / 'drive-linux-setup').chmod(0o755)
    # The launcher's own messages name `drive-linux`, so the command is on every account's path; the launcher names its
    # installation by its fixed place, so it runs the same through the link. The link is made after the modes are set,
    # since setting a mode through a link would set its target's.
    (stage / 'usr' / 'bin' / 'drive-linux').symlink_to('/opt/drive-linux/drive-linux')
    installed = sum(path.stat().st_size for path in stage.rglob('*') if path.is_file() and not path.is_symlink())
    control = stage / 'DEBIAN'
    control.mkdir(mode=0o755)
    for name in MAINTAINER_SCRIPTS:
        shutil.copyfile(source / 'build' / 'debian' / name, control / name)
        (control / name).chmod(0o755)
    (control / 'control').write_text(
        f'Package: {PACKAGE}\nVersion: {version}\nArchitecture: amd64\nMaintainer: Nauman Shahid\n'
        f'Installed-Size: {-(-installed // 1024)}\nDepends: {", ".join(PACKAGE_DEPENDS)}\nSection: net\nPriority: optional\n'
        f'Homepage: https://github.com/nshah1d/linux-client-for-proton-drive\nDescription: {PACKAGE_DESCRIPTION}')
    (control / 'control').chmod(0o644)
    output = root / f'{PACKAGE}_{version}_amd64.deb'
    run(['dpkg-deb', '--root-owner-group', '-Zxz', '--build', str(stage), str(output)],
        {'PATH': '/usr/bin:/bin', 'SOURCE_DATE_EPOCH': str(epoch)}, log=root / 'logs' / 'package.log')
    return {'file': output.name, 'version': version, 'depends': list(PACKAGE_DEPENDS), 'sha256': digest(output, 'sha256')}


def isolated(command, mounts=False):
    """Wraps a command in new user and network namespaces with loopback up, and a mount namespace when asked.

    Returns the command and whether isolation was available. The network namespace keeps every check from reaching
    anything beyond loopback; the mount namespace lets tests mount file systems without privileges on the host.
    """
    flags = '-rmn' if mounts else '-rn'
    if subprocess.run(['unshare', flags, 'true'], capture_output=True, check=False, timeout=TOOL_TIME_LIMIT).returncode != 0:
        return command, False
    return ['unshare', flags, 'sh', '-c', 'ip link set lo up && exec "$@"', 'sh', *command], True


def require_isolation():
    """
    Refuses a tested build before anything is built on a host that refuses the namespaces the tests run in: the mount
    tests mount file systems inside them and fail outside them by design, so the run could only fail after the build.
    """
    if not isolated(['true'], mounts=True)[1]:
        raise BuildError('this host refuses unprivileged user namespaces, which the tests run in to mount file systems; '
                         'Ubuntu restricts them through AppArmor, and sudo sysctl -w kernel.apparmor_restrict_unprivileged_userns=0 '
                         'lifts that until the next boot')


def run_self_check(root, env):
    """Runs the built service's self-check with loopback as the only network, where the host allows it."""
    executable = root / SERVICE_OUTPUT / 'DriveLinux.Service'
    command, network_isolated = isolated([str(executable), 'self-check'])
    completed = subprocess.run(command, env=env, capture_output=True, text=True, check=False, timeout=TOOL_TIME_LIMIT)
    (root / 'logs' / 'self_check.json').write_text(completed.stdout)
    try:
        report = json.loads(completed.stdout)
    except json.JSONDecodeError as failure:
        raise BuildError(f'self-check produced no report ({completed.returncode}): {completed.stderr.strip()}') from failure
    report['network_isolated'] = network_isolated
    if completed.returncode != 0 or not report.get('passed'):
        raise BuildError('self-check failed; see logs/self_check.json')
    # The libraries the check loaded are recorded under the prefix the path map gives the assemblies, so the receipt, which
    # ships beside the release, names no path of the machine that built it.
    prefix = f'{root}/'
    report['native_libraries'] = ['/_/' + path[len(prefix):] if path.startswith(prefix) else path for path in report.get('native_libraries', [])]
    return report


def run_pipeline_tests(root):
    """Runs this script's own tests and fails unless they discover and pass at least one test."""
    log = root / 'logs' / 'test_build_pipeline.log'
    with open(log, 'w') as sink:
        completed = subprocess.run([sys.executable, '-B', '-m', 'unittest', 'discover', '-s', str(SOURCE_DIR / 'build'), '-p', 'test_*.py'],
                                   stdout=sink, stderr=subprocess.STDOUT, check=False, timeout=SUITE_TIME_LIMIT)
    ran = re.findall(r'^Ran (\d+) tests?', log.read_text(), re.MULTILINE)
    if completed.returncode != 0 or not ran or int(ran[-1]) == 0:
        raise BuildError(f'build pipeline tests did not pass; see {log}')
    return {'total': int(ran[-1]), 'failed': 0}


# The tests that may skip in a build's run: the real mount fixtures, proved against the release by the fixture runner,
# which mounts loop-device file systems; the envelope and adversarial scaling cases, proved by the scaling runs, which
# name their file counts and directories; and the recovery area's cost measurement, a reading for decisions rather than a
# check of the release, which runs only when DRIVE_LINUX_RECOVERY_SCALE names its entry counts. Any other skip fails.
OPTIONAL_TESTS = (
    'DriveLinux.Sync.Tests.RealMountTests.',
    'DriveLinux.Sync.Tests.EnvelopeScaleTests.',
    'DriveLinux.Sync.Tests.AdversarialScalingTests.',
    'DriveLinux.Local.Tests.RecoveryScaleTests.',
)


def read_test_summary(summary, project, returncode=0):
    """
    Reads the counts a Microsoft Testing Platform run prints and refuses a run that found nothing, failed, exited non-zero,
    ran no test, printed counts that do not add up, or skipped a test that is not one of the optional gates. The detailed
    output names each skipped test, and the names are kept, so a receipt shows which gates this run left to their runners.
    """
    counts = {name: re.findall(rf'^\s*{name}: (\d+)$', summary, re.MULTILINE) for name in ('total', 'failed', 'succeeded', 'skipped')}
    if not all(counts.values()):
        raise BuildError(f'{project}: no test summary was printed')
    total, failed, succeeded, skipped = (int(counts[name][-1]) for name in ('total', 'failed', 'succeeded', 'skipped'))
    if total == 0:
        raise BuildError(f'{project}: the run discovered no tests')
    if failed != 0:
        raise BuildError(f'{project}: {failed} of {total} tests failed')
    if returncode != 0:
        raise BuildError(f'{project}: the test executable exited {returncode}')
    if succeeded + skipped != total:
        raise BuildError(f'{project}: {succeeded} succeeded and {skipped} skipped do not make the {total} tests discovered')
    if succeeded == 0:
        raise BuildError(f'{project}: no test ran; all {total} were skipped')
    named = re.findall(r'^skipped (.+) \([^()]*\)$', summary, re.MULTILINE)
    if len(named) != skipped:
        raise BuildError(f'{project}: {skipped} tests were skipped but {len(named)} are named in the output')
    mandatory = [name for name in named if not name.startswith(OPTIONAL_TESTS)]
    if mandatory:
        raise BuildError(f'{project}: tests that must run were skipped: {mandatory}')
    return {'total': total, 'failed': 0, 'succeeded': succeeded, 'skipped': skipped, 'skipped_tests': sorted(named)}


def test_command(project):
    """The command that runs one test project, naming every finished test in its log, so a log that stops growing means a run that stopped."""
    return ['dotnet', 'run', '--project', str(project), '-c', 'Release', '--no-build', '--', '--no-progress', '--output', 'Detailed']


def run_bounded(command, env, log, name, limit=SUITE_TIME_LIMIT):
    """
    Runs a command into its log in a process group of its own and returns its exit code. Past the limit the whole group
    is stopped, the runner and the test process it started alike, and the build fails naming the run.
    """
    with open(log, 'w') as sink:
        process = subprocess.Popen(command, env=env, stdout=sink, stderr=subprocess.STDOUT, start_new_session=True)
        returncode = wait_within(process, limit)
    if returncode is None:
        raise BuildError(f'{name}: the test run did not finish within {limit / 60:g} minutes; see {log}')
    return returncode


def run_dotnet_tests(root, env):
    """Runs every test project as its own Microsoft Testing Platform executable, isolated, and records each summary."""
    projects = sorted((root / 'src').glob('*.Tests/*.Tests.csproj'))
    if not projects:
        raise BuildError('a test run was requested but no test project exists')
    listed = set(re.findall(r'<Project Path="([^"]+)"', (root / 'src' / SOLUTION).read_text()))
    unlisted = [str(project.relative_to(root / 'src')) for project in projects if str(project.relative_to(root / 'src')) not in listed]
    if unlisted:
        raise BuildError(f'test projects are not in the solution, so they were never built: {unlisted}')
    results = {}
    for project in projects:
        log = root / 'logs' / f'test_{project.stem}.log'
        command, namespaced = isolated(test_command(project), mounts=True)
        returncode = run_bounded(command, env, log, project.stem)
        results[project.stem] = {**read_test_summary(log.read_text(), project.stem, returncode), 'isolated': namespaced}
    return results


def run_tests(root, env):
    return {'build_pipeline': run_pipeline_tests(root), **run_dotnet_tests(root, env)}


def main():
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument('--build-root', type=Path, default=DEFAULT_BUILD_ROOT)
    parser.add_argument('--evidence', type=Path,
                        help='where receipts are filed, under Builds; the build root\'s evidence/ by default')
    parser.add_argument('--test', action='store_true', help='run the test projects after building')
    parser.add_argument('--update-locks', action='store_true', help='restore without locks and preserve the new ones')
    parser.add_argument('--accept-runtime', metavar='VERSION',
                        help='build on the pinned runtime, named exactly, though its channel has a newer security release or cannot be read')
    args = parser.parse_args()
    root = args.build_root.resolve()
    evidence = (args.evidence or root / 'evidence').resolve()
    prepare_build_root(root, evidence)
    if args.test:
        require_isolation()

    started =datetime.datetime.now().astimezone().isoformat(timespec='seconds')
    evidence_name = started.replace(':', '').replace('-', '')[:15]
    runtime_channel = check_runtime_channel(args.accept_runtime)
    toolchain = install_toolchain(root)
    env = environment(root)
    # Ends any server an earlier build left running, now that the toolchain it would be replaced from is verified.
    run(['dotnet', 'build-server', 'shutdown'], env, log=root / 'logs' / 'build_server_shutdown.log')
    vendor = prepare_vendor(root)
    source_sha256 = sync_source(root)
    preserved = place_locks(root, args.update_locks)
    crypto = build_crypto(root, env, args.update_locks)
    native = build_native(root)
    identity = build_identity(evidence_name, source_sha256)
    build = build_solution(root, env, args.update_locks, identity)
    locks = preserve_locks(root, preserved, args.update_locks)
    release = assemble_release(root, toolchain['dotnet_runtime'])
    self_check = run_self_check(root, preloaded(root, env))
    package = pack_deb(root, SOURCE_DIR, package_version(SOURCE_DIR), int(datetime.datetime.fromisoformat(started).timestamp()))
    tests = run_tests(root, preloaded(root, env)) if args.test else None

    receipt = {
        'started_at': started,
        'finished_at': datetime.datetime.now().astimezone().isoformat(timespec='seconds'),
        'host': os.uname().nodename,
        'source_dir': str(SOURCE_DIR),
        'source_tree_sha256': source_sha256,
        'version': identity,
        'build_script_sha256': digest(Path(__file__), 'sha256'),
        'pins_sha256': digest(SOURCE_DIR / 'build' / 'pins.json', 'sha256'),
        'runtime_channel': runtime_channel,
        'toolchain': toolchain,
        'vendor': vendor,
        'proton_cryptography': crypto,
        'native': native,
        'locks': locks,
        'locks_updated': args.update_locks,
        'build': build,
        'release': release,
        'package': package,
        'self_check': self_check,
        'tests': tests,
    }
    (root / 'receipt.json').write_text(json.dumps(receipt, indent=1) + '\n')
    filed = evidence / BUILD_EVIDENCE / evidence_name
    filed.mkdir(parents=True, exist_ok=False)
    shutil.copy2(root / 'receipt.json', filed / 'receipt.json')
    shutil.copy2(root / 'logs' / 'self_check.json', filed / 'self_check.json')
    print(json.dumps({'receipt': str(filed / 'receipt.json'), 'outputs': len(build['outputs']), 'app_outputs': len(build['app_outputs']), 'release_files': len(release['files']), 'package': package['file'], 'self_check': self_check['passed'], 'tests': tests}))
    return 0


if __name__ == '__main__':
    try:
        sys.exit(main())
    except BuildError as failure:
        print(f'build failed: {failure}', file=sys.stderr)
        sys.exit(1)
    except subprocess.TimeoutExpired as failure:
        print(f'build failed: {" ".join(map(str, failure.cmd))} did not finish within {failure.timeout / 60:g} minutes', file=sys.stderr)
        sys.exit(1)
