"""Tests for the verification steps in build.py that do not need a toolchain or network."""

import hashlib
import io
import json
import os
import re
import stat
import struct
import subprocess
import sys
import tarfile
import tempfile
import time
import unittest
import zipfile
from pathlib import Path
from types import SimpleNamespace
from unittest import mock

# The build directory holds source only. This keeps build.py's compiled cache out of it; this module's own cache is
# kept out by running the tests with -B, as build.py does.
sys.dont_write_bytecode = True
sys.path.insert(0, str(Path(__file__).resolve().parent))
import build  # noqa: E402


def write_tar(path, members, top=None):
    with tarfile.open(path, 'w:gz') as bundle:
        for name, data in members.items():
            info = tarfile.TarInfo(f'{top}/{name}' if top else name)
            info.size = len(data)
            bundle.addfile(info, io.BytesIO(data))


class TemporaryDirectoryTest(unittest.TestCase):
    def setUp(self):
        self._directory = tempfile.TemporaryDirectory()
        self.root = Path(self._directory.name)

    def tearDown(self):
        self._directory.cleanup()


class TreeDigestTests(TemporaryDirectoryTest):
    def tree(self, name, files):
        root = self.root / name
        for relative, data in files.items():
            (root / relative).parent.mkdir(parents=True, exist_ok=True)
            (root / relative).write_bytes(data)
        return root

    def test_equal_trees_hash_equally(self):
        self.assertEqual(build.tree_digest(self.tree('a', {'x/y': b'1', 'z': b'2'})),
                         build.tree_digest(self.tree('b', {'z': b'2', 'x/y': b'1'})))

    def test_changed_bytes_change_the_digest(self):
        self.assertNotEqual(build.tree_digest(self.tree('a', {'x': b'1'})), build.tree_digest(self.tree('b', {'x': b'2'})))

    def test_renamed_file_changes_the_digest(self):
        self.assertNotEqual(build.tree_digest(self.tree('a', {'x': b'1'})), build.tree_digest(self.tree('b', {'y': b'1'})))


class ExtractTests(TemporaryDirectoryTest):
    def test_strips_the_top_directory(self):
        archive = self.root / 'a.tar.gz'
        write_tar(archive, {'inner/file': b'data'}, top='project-1.0')
        build.extract(archive, self.root / 'out', strip_first=True)
        self.assertEqual((self.root / 'out' / 'inner' / 'file').read_bytes(), b'data')

    def test_refuses_a_member_outside_the_destination(self):
        archive = self.root / 'a.tar.gz'
        write_tar(archive, {'../escaped': b'data'})
        with self.assertRaises(tarfile.OutsideDestinationError):
            build.extract(archive, self.root / 'out')
        self.assertFalse((self.root / 'escaped').exists())

    def test_replaces_existing_content(self):
        archive = self.root / 'a.tar.gz'
        write_tar(archive, {'kept': b'1'})
        (self.root / 'out').mkdir()
        (self.root / 'out' / 'stale').write_bytes(b'0')
        build.extract(archive, self.root / 'out')
        self.assertEqual(sorted(p.name for p in (self.root / 'out').iterdir()), ['kept'])


class NormalisePackageTests(TemporaryDirectoryTest):
    def package(self, name, stamp):
        path = self.root / name
        with zipfile.ZipFile(path, 'w') as bundle:
            for entry, data in (('b.nuspec', b'spec'), ('lib/a.dll', b'\x00' * 4096), ('[Content_Types].xml', b'types')):
                bundle.writestr(zipfile.ZipInfo(entry, date_time=stamp), data)
        return path

    def test_packages_differing_only_in_entry_times_become_identical(self):
        first = self.package('first.nupkg', (2026, 10, 14, 4, 0, 0))
        second = self.package('second.nupkg', (2026, 10, 14, 5, 30, 12))
        self.assertNotEqual(first.read_bytes(), second.read_bytes())
        build.normalise_package(first)
        build.normalise_package(second)
        self.assertEqual(first.read_bytes(), second.read_bytes())

    def test_entries_keep_their_order_and_bytes(self):
        path = self.package('p.nupkg', (2026, 10, 14, 4, 0, 0))
        build.normalise_package(path)
        with zipfile.ZipFile(path) as bundle:
            self.assertEqual(bundle.namelist(), ['b.nuspec', 'lib/a.dll', '[Content_Types].xml'])
            self.assertEqual(bundle.read('lib/a.dll'), b'\x00' * 4096)
            self.assertIsNone(bundle.testzip())


class ForgetCachedPackageTests(TemporaryDirectoryTest):
    def test_only_the_named_version_leaves_the_cache(self):
        cache = self.root / 'cache' / 'nuget' / 'proton.cryptography'
        (cache / '0.31.0-src.d7b33049.pdl-1' / 'lib').mkdir(parents=True)
        (cache / '0.31.0-src.d7b33049.pdl-1' / 'lib' / 'a.dll').write_bytes(b'old')
        (cache / '0.30.0-src.aaaaaaaa').mkdir(parents=True)
        build.forget_cached_package(self.root, 'Proton.Cryptography', '0.31.0-src.d7b33049.PDL-1')
        self.assertEqual(sorted(path.name for path in cache.iterdir()), ['0.30.0-src.aaaaaaaa'])

    def test_a_version_never_cached_is_nothing_to_forget(self):
        build.forget_cached_package(self.root, 'Proton.Cryptography', '0.31.0-src.d7b33049.pdl-1')
        self.assertFalse((self.root / 'cache').exists())

    def test_packing_the_crypto_package_forgets_its_cached_copy(self):
        pins = build.PINS['proton_cryptography']
        cached = self.root / 'cache' / 'nuget' / 'proton.cryptography' / pins['label'].lower()
        cached.mkdir(parents=True)
        with mock.patch.object(build, 'run'), mock.patch.object(build, 'normalise_package'), mock.patch.object(build, 'require_bind_now'), \
                mock.patch.object(build, 'require_no_build_identity'), mock.patch.object(build, 'digest', return_value=pins['package_sha256']):
            build.build_crypto(self.root, {}, update=False)
        self.assertFalse(cached.exists())


class InstallToolchainTests(TemporaryDirectoryTest):
    def setUp(self):
        super().setUp()
        downloads = self.root / 'build' / 'downloads'
        downloads.mkdir(parents=True)
        write_tar(downloads / 'dotnet.tar.gz', {'dotnet': b'host', 'sdk/x.dll': b'sdk'})
        write_tar(downloads / 'go.tar.gz', {'bin/go': b'go'}, top='go')
        self.pins = {
            'dotnet': {'archive': 'dotnet.tar.gz', 'url': 'unused', 'sha512': 'unused', 'sdk': '0', 'runtime': '0',
                       'tree_sha256': self.extracted_digest(downloads / 'dotnet.tar.gz', False)},
            'go': {'archive': 'go.tar.gz', 'url': 'unused', 'sha256': 'unused', 'version': '0',
                   'tree_sha256': self.extracted_digest(downloads / 'go.tar.gz', True)},
        }
        self.patches = [mock.patch.object(build, 'PINS', self.pins), mock.patch.object(build, 'fetch', lambda *arguments: None)]
        for patch in self.patches:
            patch.start()

    def extracted_digest(self, archive, strip):
        """The digest of an archive's tree extracted apart from the build root, as a pin records it."""
        apart = self.root / 'apart' / archive.name
        build.extract(archive, apart, strip_first=strip)
        return build.tree_digest(apart)

    def tearDown(self):
        for patch in self.patches:
            patch.stop()
        super().tearDown()

    def test_unchanged_trees_are_reused(self):
        first = build.install_toolchain(self.root / 'build')
        self.assertEqual(build.install_toolchain(self.root / 'build'), first)
        self.assertEqual((first['dotnet_tree_sha256'], first['go_tree_sha256']), (self.pins['dotnet']['tree_sha256'], self.pins['go']['tree_sha256']))

    def test_a_changed_file_in_a_reused_tree_is_refused(self):
        build.install_toolchain(self.root / 'build')
        (self.root / 'build' / 'toolchain' / 'dotnet' / 'sdk' / 'x.dll').write_bytes(b'tampered')
        with self.assertRaisesRegex(build.BuildError, 'dotnet toolchain tree is [0-9a-f]{64}, not the tree'):
            build.install_toolchain(self.root / 'build')

    def test_an_added_file_in_a_reused_tree_is_refused(self):
        build.install_toolchain(self.root / 'build')
        (self.root / 'build' / 'toolchain' / 'go' / 'bin' / 'extra').write_bytes(b'')
        with self.assertRaisesRegex(build.BuildError, 'go toolchain tree is [0-9a-f]{64}, not the tree'):
            build.install_toolchain(self.root / 'build')

    def test_a_tree_changed_with_its_marker_is_refused(self):
        build.install_toolchain(self.root / 'build')
        toolchain = self.root / 'build' / 'toolchain'
        (toolchain / 'dotnet' / 'sdk' / 'x.dll').write_bytes(b'tampered')
        marker = json.loads((toolchain / 'dotnet.installed.json').read_text())
        marker['tree_sha256'] = build.tree_digest(toolchain / 'dotnet')
        (toolchain / 'dotnet.installed.json').write_text(json.dumps(marker))
        with self.assertRaisesRegex(build.BuildError, 'dotnet toolchain tree is [0-9a-f]{64}, not the tree'):
            build.install_toolchain(self.root / 'build')

    def test_an_archive_whose_tree_is_not_the_pinned_one_is_refused_at_its_first_extraction(self):
        self.pins['go']['tree_sha256'] = '0' * 64
        with self.assertRaisesRegex(build.BuildError, f'go toolchain tree is [0-9a-f]{{64}}, not the tree {"0" * 64} pinned for go.tar.gz'):
            build.install_toolchain(self.root / 'build')

    def test_both_shipped_pins_name_a_tree(self):
        pins = json.loads((build.SOURCE_DIR / 'build' / 'pins.json').read_text())
        for name in ('dotnet', 'go'):
            self.assertRegex(pins[name].get('tree_sha256', ''), '^[0-9a-f]{64}$')


class LockTests(TemporaryDirectoryTest):
    def setUp(self):
        super().setUp()
        self.locks = self.root / 'locks'
        self.build_root = self.root / 'build'
        self.patch = mock.patch.object(build, 'LOCKS_DIR', self.locks)
        self.patch.start()

    def tearDown(self):
        self.patch.stop()
        super().tearDown()

    def lock(self, base, project, content):
        path = base / project / 'packages.lock.json'
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(content)

    def test_a_locked_build_without_preserved_locks_is_refused(self):
        with self.assertRaisesRegex(build.BuildError, 'no dependency locks'):
            build.place_locks(self.build_root, update=False)

    def test_an_update_preserves_the_produced_locks(self):
        self.lock(self.build_root, 'src/A', '{"a": 1}')
        preserved = build.place_locks(self.build_root, update=True)
        build.preserve_locks(self.build_root, preserved, update=True)
        self.assertEqual((self.locks / 'src/A/packages.lock.json').read_text(), '{"a": 1}')

    def test_a_locked_build_that_leaves_locks_unchanged_passes(self):
        self.lock(self.locks, 'src/A', '{"a": 1}')
        preserved = build.place_locks(self.build_root, update=False)
        recorded = build.preserve_locks(self.build_root, preserved, update=False)
        self.assertEqual(recorded, {'src/A/packages.lock.json': hashlib.sha256(b'{"a": 1}').hexdigest()})

    def test_a_lock_changed_during_a_locked_build_is_refused(self):
        self.lock(self.locks, 'src/A', '{"a": 1}')
        preserved = build.place_locks(self.build_root, update=False)
        self.lock(self.build_root, 'src/A', '{"a": 2}')
        with self.assertRaisesRegex(build.BuildError, 'changed during a locked restore'):
            build.preserve_locks(self.build_root, preserved, update=False)

    def test_a_project_without_a_preserved_lock_is_refused(self):
        self.lock(self.locks, 'src/A', '{"a": 1}')
        preserved = build.place_locks(self.build_root, update=False)
        self.lock(self.build_root, 'src/B', '{"b": 1}')
        with self.assertRaisesRegex(build.BuildError, 'do not match the preserved dependency locks'):
            build.preserve_locks(self.build_root, preserved, update=False)

    def test_locks_under_the_package_cache_are_ignored(self):
        self.lock(self.build_root, 'cache/nuget/x', '{}')
        self.lock(self.build_root, 'src/A', '{}')
        self.assertEqual(build.lock_paths(self.build_root), [Path('src/A/packages.lock.json')])


class CollectOutputsTests(TemporaryDirectoryTest):
    def output(self, names, app=None):
        directory = self.root / build.SERVICE_OUTPUT
        directory.mkdir(parents=True)
        for name in names:
            (directory / name).parent.mkdir(parents=True, exist_ok=True)
            (directory / name).write_bytes(name.encode())
        deps = {'libraries': {'Proton.Sdk/1.0.0': {'type': 'project'}, 'Polly/8.0.0': {'type': 'package', 'sha512': 'sha512-x'}}}
        (directory / 'DriveLinux.Service.deps.json').write_text(json.dumps(deps))
        app_directory = self.root / build.APP_OUTPUT
        app_directory.mkdir(parents=True)
        for name in build.REQUIRED_APP_OUTPUTS if app is None else app:
            (app_directory / name).write_bytes(name.encode())

    def test_a_build_without_the_desktop_app_is_refused(self):
        self.output([name for name in build.REQUIRED_OUTPUTS if name != 'DriveLinux.Service.deps.json'], app=[])
        with self.assertRaisesRegex(build.BuildError, 'DriveLinux.App.dll'):
            build.collect_outputs(self.root)

    def test_the_desktop_app_is_bound_beside_the_service(self):
        self.output([name for name in build.REQUIRED_OUTPUTS if name != 'DriveLinux.Service.deps.json'])
        collected = build.collect_outputs(self.root)
        self.assertEqual(collected['app_output_dir'], str(build.APP_OUTPUT))
        self.assertEqual(set(collected['app_outputs']), set(build.REQUIRED_APP_OUTPUTS))
        self.assertEqual(collected['app_outputs']['DriveLinux.App.dll'], hashlib.sha256(b'DriveLinux.App.dll').hexdigest())

    def test_the_menu_entry_icon_and_launcher_are_required_outputs(self):
        for name in ('Deploy/drive-linux.service', 'Deploy/drive-linux', 'Deploy/proton-drive-linux.desktop', 'Deploy/proton-drive-linux.svg'):
            self.assertIn(name, build.REQUIRED_OUTPUTS)

    def test_a_missing_required_output_is_refused(self):
        self.output([name for name in build.REQUIRED_OUTPUTS if name not in ('libproton_crypto.so', 'DriveLinux.Service.deps.json')])
        with self.assertRaisesRegex(build.BuildError, 'libproton_crypto.so'):
            build.collect_outputs(self.root)

    def test_a_file_the_service_never_loads_is_refused(self):
        self.output([name for name in build.REQUIRED_OUTPUTS if name != 'DriveLinux.Service.deps.json'] + ['libproton_crypto.a'])
        with self.assertRaisesRegex(build.BuildError, 'libproton_crypto.a'):
            build.collect_outputs(self.root)

    def test_every_shipped_file_and_resolved_library_is_bound(self):
        self.output([name for name in build.REQUIRED_OUTPUTS if name != 'DriveLinux.Service.deps.json'] + ['runtimes/extra.so'])
        collected = build.collect_outputs(self.root)
        self.assertEqual(len(collected['outputs']), len(build.REQUIRED_OUTPUTS) + 1)
        self.assertEqual(collected['outputs']['runtimes/extra.so'], hashlib.sha256(b'runtimes/extra.so').hexdigest())
        self.assertEqual(collected['resolved_libraries']['Polly/8.0.0'], {'type': 'package', 'sha512': 'sha512-x'})


class AssembleReleaseTests(TemporaryDirectoryTest):
    def layout(self):
        for directory, names in ((build.SERVICE_OUTPUT, ['DriveLinux.Service.dll', 'Deploy/drive-linux']), (build.APP_OUTPUT, ['DriveLinux.App.dll'])):
            for name in names:
                (self.root / directory / name).parent.mkdir(parents=True, exist_ok=True)
                (self.root / directory / name).write_bytes(name.encode())
        dotnet = self.root / 'toolchain' / 'dotnet'
        for name in ('dotnet', 'host/fxr/10.0.13/libhostfxr.so', 'shared/Microsoft.NETCore.App/10.0.13/System.Private.CoreLib.dll',
                     'shared/Microsoft.NETCore.App/10.0.12/old.dll', 'sdk/10.0.402/dotnet.dll'):
            (dotnet / name).parent.mkdir(parents=True, exist_ok=True)
            (dotnet / name).write_bytes(name.encode())

    def test_the_release_holds_the_service_the_desktop_app_and_the_runtime_alone(self):
        self.layout()
        release = build.assemble_release(self.root, '10.0.13')
        self.assertEqual(set(release['files']), {
            'service/DriveLinux.Service.dll', 'service/Deploy/drive-linux', 'desktop/DriveLinux.App.dll', 'runtime/dotnet',
            'runtime/host/fxr/10.0.13/libhostfxr.so', 'runtime/shared/Microsoft.NETCore.App/10.0.13/System.Private.CoreLib.dll'})
        self.assertEqual(release['files']['desktop/DriveLinux.App.dll'], hashlib.sha256(b'DriveLinux.App.dll').hexdigest())
        self.assertEqual(release['runtime_version'], '10.0.13')

    def test_a_link_in_the_release_is_refused(self):
        self.layout()
        (self.root / build.APP_OUTPUT / 'elsewhere').symlink_to('/etc/passwd')
        with self.assertRaisesRegex(build.BuildError, 'links'):
            build.assemble_release(self.root, '10.0.13')

    def refused_carrying(self, name, content):
        self.layout()
        (self.root / build.APP_OUTPUT / name).write_bytes(content)
        with self.assertRaisesRegex(build.BuildError, 'carries the build root'):
            build.assemble_release(self.root, '10.0.13')

    def test_symbols_naming_the_build_root_in_parts_are_refused(self):
        self.refused_carrying('DriveLinux.App.pdb', b'\x05home\x02me\x03tmp' + bytes([len(self.root.name)]) + self.root.name.encode() + b'\x09App.axaml')

    def test_an_assembly_holding_the_build_root_as_a_string_is_refused(self):
        self.refused_carrying('DriveLinux.App.dll', str(self.root).encode('utf-16-le'))

    def test_a_file_naming_a_path_under_the_build_root_is_refused(self):
        self.refused_carrying('DriveLinux.App.json', f'"{self.root}/src/x"'.encode())

    def refusal(self, name, content):
        self.layout()
        (self.root / build.APP_OUTPUT / name).write_bytes(content)
        with self.assertRaises(build.BuildError) as raised:
            build.assemble_release(self.root, '10.0.13')
        return str(raised.exception)

    def test_a_refusal_for_the_whole_path_names_the_path(self):
        message = self.refusal('DriveLinux.App.json', f'"{self.root}/src/x"'.encode())
        self.assertIn(f'carries the build root {self.root} in', message)
        self.assertNotIn('folder name', message)

    def test_a_refusal_for_the_folder_name_alone_names_the_name_and_claims_no_path(self):
        message = self.refusal('DriveLinux.App.dll', b'\x00' + self.root.name.encode('utf-16-le') + b'\x00')
        self.assertIn(f'folder name {self.root.name!r}', message)
        self.assertNotIn(str(self.root), message)


class PackageTests(TemporaryDirectoryTest):
    """The .deb packed from a laid-out release, read back with dpkg-deb as apt would read it."""

    def setUp(self):
        super().setUp()
        self.source = self.root / 'source'
        signin = self.source / build.APP_VERSION_SOURCE
        signin.parent.mkdir(parents=True)
        signin.write_text('    public const string AppVersion = "external-drive-drive_linux@1.2.3";\n')
        for name in build.PACKAGE_DOCUMENTS:
            (self.source / name).write_text(f'{name} text\n')
        (self.source / 'build' / 'debian').mkdir(parents=True)
        for name in build.MAINTAINER_SCRIPTS:
            (self.source / 'build' / 'debian' / name).write_text(f'#!/bin/sh\necho {name}\n')
        release = self.root / 'build-root' / build.RELEASE
        deploy = release / 'service' / 'Deploy'
        deploy.mkdir(parents=True)
        for name in ('drive-linux', 'drive-linux-setup', 'drive-linux.service', 'proton-drive-linux.desktop', 'proton-drive-linux.svg'):
            (deploy / name).write_text(f'{name}\n')
            (deploy / name).chmod(0o600)
        (release / 'service' / 'DriveLinux.Service').write_text('apphost\n')
        (release / 'service' / 'DriveLinux.Service').chmod(0o700)
        (release / 'desktop').mkdir()
        (release / 'desktop' / 'DriveLinux.App.dll').write_text('app\n')
        (release / 'desktop' / 'DriveLinux.App.dll').chmod(0o600)
        (self.root / 'build-root' / 'logs').mkdir()
        self.epoch = 1_763_000_000

    def pack(self):
        return build.pack_deb(self.root / 'build-root', self.source, build.package_version(self.source), self.epoch)

    def listing(self, package):
        """Each member's path mapped to its mode, owner and time, and a link's target, as dpkg-deb lists them."""
        lines = subprocess.run(['dpkg-deb', '-c', str(package)], capture_output=True, text=True, check=True).stdout.splitlines()
        members = {}
        for line in lines:
            fields = line.split(None, 5)
            path, _, target = fields[5].partition(' -> ')
            members[path] = (fields[0], fields[1], f'{fields[3]} {fields[4]}', target)
        return members

    def test_the_version_is_the_one_the_client_names_itself_to_proton_by(self):
        self.assertEqual('1.2.3', build.package_version(self.source))
        (self.source / build.APP_VERSION_SOURCE).write_text('nothing here\n')
        with self.assertRaisesRegex(build.BuildError, 'names no version'):
            build.package_version(self.source)

    def test_the_package_carries_the_release_the_unit_the_entry_and_the_documents_owned_by_root(self):
        package = self.root / 'build-root' / self.pack()['file']

        members = self.listing(package)
        expected = {
            './opt/drive-linux/drive-linux': '-rwxr-xr-x',
            './opt/drive-linux/service/Deploy/drive-linux-setup': '-rwxr-xr-x',
            './opt/drive-linux/service/DriveLinux.Service': '-rwxr-xr-x',
            './opt/drive-linux/desktop/DriveLinux.App.dll': '-rw-r--r--',
            './usr/lib/systemd/system/drive-linux.service': '-rw-r--r--',
            './usr/share/applications/proton-drive-linux.desktop': '-rw-r--r--',
            './usr/share/icons/hicolor/scalable/apps/proton-drive-linux.svg': '-rw-r--r--',
            './usr/share/doc/proton-drive-linux/LICENSE': '-rw-r--r--',
            './usr/share/doc/proton-drive-linux/THIRD_PARTY_NOTICES': '-rw-r--r--',
        }
        for path, mode in expected.items():
            self.assertEqual(mode, members[path][0], path)
        self.assertEqual('/opt/drive-linux/drive-linux', members['./usr/bin/drive-linux'][3])
        self.assertEqual({'drwxr-xr-x'}, {mode for path, (mode, _, _, _) in members.items() if path.endswith('/')})
        self.assertTrue(all(owner == 'root/root' for _, owner, _, _ in members.values()))
        stamp = time.strftime('%Y-%m-%d %H:%M', time.localtime(self.epoch))
        self.assertTrue(all(when == stamp for _, _, when, _ in members.values()))

    def test_the_control_file_names_the_version_the_dependencies_and_the_unofficial_status(self):
        package = self.root / 'build-root' / self.pack()['file']

        fields = subprocess.run(['dpkg-deb', '-f', str(package), 'Package', 'Version', 'Architecture', 'Depends', 'Description'],
                                capture_output=True, text=True, check=True).stdout
        self.assertIn('Package: proton-drive-linux\n', fields)
        self.assertIn('Version: 1.2.3\n', fields)
        self.assertIn('Architecture: amd64\n', fields)
        self.assertIn(f'Depends: {", ".join(build.PACKAGE_DEPENDS)}\n', fields)
        self.assertIn('systemd (>= 250)', fields)
        self.assertIn('not affiliated with, endorsed by or officially supported by', fields)
        self.assertEqual('proton-drive-linux_1.2.3_amd64.deb', package.name)

    def test_the_maintainer_scripts_are_carried_executable(self):
        package = self.root / 'build-root' / self.pack()['file']
        extracted = self.root / 'control'

        subprocess.run(['dpkg-deb', '-e', str(package), str(extracted)], check=True)

        for name in build.MAINTAINER_SCRIPTS:
            self.assertEqual(f'#!/bin/sh\necho {name}\n', (extracted / name).read_text())
            self.assertEqual(0o755, (extracted / name).stat().st_mode & 0o777)

    def test_a_source_without_its_licence_is_refused_before_anything_is_packed(self):
        (self.source / 'LICENSE').unlink()

        with self.assertRaisesRegex(build.BuildError, 'carries no LICENSE'):
            self.pack()
        self.assertEqual([], list((self.root / 'build-root').glob('*.deb')))


class SelfCheckTests(TemporaryDirectoryTest):
    def test_the_libraries_the_check_loaded_are_recorded_without_the_build_root(self):
        (self.root / 'logs').mkdir()
        loaded = [f'{self.root}/src/DriveLinux.Service/bin/Release/net10.0/linux-x64/libe_sqlite3.so', '/usr/lib/x86_64-linux-gnu/libssl.so.3']
        answer = subprocess.CompletedProcess([], 0, stdout=json.dumps({'passed': True, 'native_libraries': loaded}), stderr='')
        from unittest import mock
        with mock.patch.object(build, 'isolated', lambda command, mounts=False: (command, True)), \
                mock.patch.object(build.subprocess, 'run', return_value=answer):
            report = build.run_self_check(self.root, env={})
        self.assertEqual(report['native_libraries'], ['/_/src/DriveLinux.Service/bin/Release/net10.0/linux-x64/libe_sqlite3.so', '/usr/lib/x86_64-linux-gnu/libssl.so.3'])
        self.assertNotIn(str(self.root), json.dumps(report))


class NativeLibraryTests(unittest.TestCase):
    def test_the_native_library_is_a_required_output(self):
        self.assertIn(build.NATIVE_LIBRARY, build.REQUIRED_OUTPUTS)

    def test_the_self_check_and_tests_run_with_the_shipped_library_preloaded(self):
        env = build.preloaded(Path('/b'), {'PATH': '/usr/bin'})
        self.assertEqual(env['LD_PRELOAD'], str(Path('/b') / build.SERVICE_OUTPUT / build.NATIVE_LIBRARY))
        self.assertEqual(env['PATH'], '/usr/bin')

    def test_the_library_is_compiled_with_every_warning_an_error_and_hardened(self):
        for flag in ('-Werror', '-fstack-protector-strong', '-D_FORTIFY_SOURCE=3', '-Wl,-z,relro,-z,now,-z,noexecstack'):
            self.assertIn(flag, build.C_FLAGS)

    def test_no_stack_is_replaced_where_the_exit_key_cannot_be_made(self):
        # The harness asks for a 16 KiB stack and prints the size installed, after taking every thread key the process may
        # hold when given a second argument, so the library's own key cannot then be created.
        harness = '''
#include <dlfcn.h>
#include <pthread.h>
#include <signal.h>
#include <stdio.h>
int main(int argc, char **argv)
{
    pthread_key_t key;
    if (argc > 2)
        while (pthread_key_create(&key, NULL) == 0)
            ;
    void *library = dlopen(argv[1], RTLD_NOW | RTLD_GLOBAL);
    if (library == NULL)
        return 2;
    int (*shim)(const stack_t *, stack_t *) = (int (*)(const stack_t *, stack_t *))dlsym(library, "sigaltstack");
    static char small[16384];
    stack_t asked = {.ss_sp = small, .ss_size = sizeof small, .ss_flags = 0};
    stack_t installed;
    if (shim(&asked, NULL) != 0 || shim(NULL, &installed) != 0)
        return 3;
    printf("%zu\\n", installed.ss_size);
    return 0;
}
'''
        with tempfile.TemporaryDirectory() as directory:
            work = Path(directory)
            library = work / build.NATIVE_LIBRARY
            (work / 'harness.c').write_text(harness)
            subprocess.run([build.C_COMPILER, *build.C_FLAGS, '-o', str(library), str(build.SOURCE_DIR / build.NATIVE_SOURCE), '-ldl', '-lpthread'],
                           check=True, capture_output=True)
            subprocess.run([build.C_COMPILER, '-o', str(work / 'harness'), str(work / 'harness.c'), '-ldl', '-lpthread'], check=True, capture_output=True)
            replaced = subprocess.run([str(work / 'harness'), str(library)], capture_output=True, text=True, check=True).stdout.strip()
            kept = subprocess.run([str(work / 'harness'), str(library), 'exhaust'], capture_output=True, text=True, check=True).stdout.strip()
        self.assertEqual((replaced, kept), ('1048576', '16384'))

    def test_restoring_the_stack_a_query_returned_keeps_it_mapped(self):
        # A signal taken on a stack that was unmapped ends the process, so a handled signal is the proof the stack stands.
        # The harness then disables the stack, which must still report the stack its caller first asked for and release
        # the replacement.
        harness = '''
#include <dlfcn.h>
#include <signal.h>
#include <stdio.h>
static volatile int handled;
static void handler(int number)
{
    (void)number;
    handled = 1;
}
int main(int argc, char **argv)
{
    (void)argc;
    void *library = dlopen(argv[1], RTLD_NOW | RTLD_GLOBAL);
    if (library == NULL)
        return 2;
    int (*shim)(const stack_t *, stack_t *) = (int (*)(const stack_t *, stack_t *))dlsym(library, "sigaltstack");
    struct sigaction action = {0};
    action.sa_handler = handler;
    action.sa_flags = SA_ONSTACK;
    sigaction(SIGUSR1, &action, NULL);
    static char small[16384];
    stack_t asked = {.ss_sp = small, .ss_size = sizeof small, .ss_flags = 0};
    stack_t saved;
    if (shim(&asked, NULL) != 0 || shim(NULL, &saved) != 0 || shim(&saved, NULL) != 0)
        return 3;
    raise(SIGUSR1);
    stack_t off = {.ss_sp = NULL, .ss_size = 4096, .ss_flags = SS_DISABLE};
    stack_t was;
    if (shim(&off, &was) != 0)
        return 4;
    printf("%d %zu\\n", handled, was.ss_size);
    return 0;
}
'''
        with tempfile.TemporaryDirectory() as directory:
            work = Path(directory)
            library = work / build.NATIVE_LIBRARY
            (work / 'harness.c').write_text(harness)
            subprocess.run([build.C_COMPILER, *build.C_FLAGS, '-o', str(library), str(build.SOURCE_DIR / build.NATIVE_SOURCE), '-ldl', '-lpthread'],
                           check=True, capture_output=True)
            subprocess.run([build.C_COMPILER, '-o', str(work / 'harness'), str(work / 'harness.c'), '-ldl', '-lpthread'], check=True, capture_output=True)
            completed = subprocess.run([str(work / 'harness'), str(library)], capture_output=True, text=True, check=False)
        self.assertEqual((completed.returncode, completed.stdout.strip()), (0, '1 16384'))


class BuildIdentityTests(unittest.TestCase):
    def test_the_identity_names_the_evidence_and_the_source(self):
        self.assertEqual('20261022T153512+c690dac7f7e1', build.build_identity('20261022T153512', 'c690dac7f7e13b0fcadfa53bd63b9af5b841327fae314e8526fddd78b990eaee'))

    def test_the_solution_build_carries_the_identity_and_restore_does_not(self):
        calls = []
        with mock.patch.object(build, 'run', side_effect=lambda command, env, log: calls.append(command)), \
                mock.patch.object(build, 'collect_outputs', return_value={}), \
                mock.patch.object(build.Path, 'read_text', return_value='0 Warning(s)\n0 Error(s)\n'):
            build.build_solution(Path('/tmp/root'), {}, False, '20261022T153512+c690dac7f7e1')
        restore, solution = calls
        self.assertNotIn('-p:DriveLinuxBuild=20261022T153512+c690dac7f7e1', restore)
        self.assertIn('-p:DriveLinuxBuild=20261022T153512+c690dac7f7e1', solution)
        self.assertIn('-p:ContinuousIntegrationBuild=true', solution)

    def test_a_build_without_an_identity_passes_none(self):
        calls = []
        with mock.patch.object(build, 'run', side_effect=lambda command, env, log: calls.append(command)), \
                mock.patch.object(build, 'collect_outputs', return_value={}), \
                mock.patch.object(build.Path, 'read_text', return_value='0 Warning(s)\n0 Error(s)\n'):
            build.build_solution(Path('/tmp/root'), {}, False)
        self.assertFalse([argument for command in calls for argument in command if argument.startswith('-p:DriveLinuxBuild')])

    def test_the_client_projects_take_the_identity_as_their_informational_version(self):
        props = (build.SOURCE_DIR / 'src' / 'Directory.Build.props').read_text()
        self.assertIn("<PropertyGroup Condition=\"'$(DriveLinuxBuild)' != ''\">", props)
        self.assertIn('<InformationalVersion>$(DriveLinuxBuild)</InformationalVersion>', props)


class RunTestsTests(TemporaryDirectoryTest):
    def test_a_requested_run_with_no_test_project_is_refused(self):
        (self.root / 'src' / 'DriveLinux.Service').mkdir(parents=True)
        (self.root / 'logs').mkdir()
        with self.assertRaisesRegex(build.BuildError, 'no test project exists'):
            build.run_dotnet_tests(self.root, {})

    def test_a_test_project_missing_from_the_solution_is_refused(self):
        for project in ('A.Tests', 'B.Tests'):
            (self.root / 'src' / project).mkdir(parents=True)
            (self.root / 'src' / project / f'{project}.csproj').write_text('<Project />')
        (self.root / 'src' / build.SOLUTION).write_text('<Solution>\n  <Project Path="A.Tests/A.Tests.csproj" />\n</Solution>\n')
        (self.root / 'logs').mkdir()
        with self.assertRaisesRegex(build.BuildError, r"never built: \['B.Tests/B.Tests.csproj'\]"):
            build.run_dotnet_tests(self.root, {})

    def test_a_summary_reporting_zero_tests_is_refused(self):
        with self.assertRaisesRegex(build.BuildError, 'discovered no tests'):
            build.read_test_summary('Test run summary: Passed!\n  total: 0\n  failed: 0\n  succeeded: 0\n  skipped: 0\n', 'Example')

    def test_a_failing_exit_code_is_refused_whatever_the_summary_says(self):
        with self.assertRaisesRegex(build.BuildError, 'exited 3'):
            build.read_test_summary('Test run summary: Passed!\n  total: 4\n  failed: 0\n  succeeded: 4\n  skipped: 0\n', 'Example', returncode=3)

    def test_a_summary_reporting_a_failure_is_refused(self):
        with self.assertRaisesRegex(build.BuildError, 'failed'):
            build.read_test_summary('Test run summary: Failed!\n  total: 3\n  failed: 1\n  succeeded: 2\n  skipped: 0\n', 'Example')

    def test_a_run_whose_every_test_skipped_is_refused(self):
        skipped = ''.join(f'skipped DriveLinux.Sync.Tests.RealMountTests.Case{index} (0ms)\n' for index in range(10))
        with self.assertRaisesRegex(build.BuildError, 'no test ran; all 10 were skipped'):
            build.read_test_summary(skipped + 'Test run summary: Passed!\n  total: 10\n  failed: 0\n  succeeded: 0\n  skipped: 10\n', 'Example')

    def test_counts_that_do_not_add_up_are_refused(self):
        with self.assertRaisesRegex(build.BuildError, 'do not make the 10 tests discovered'):
            build.read_test_summary('Test run summary: Passed!\n  total: 10\n  failed: 0\n  succeeded: 4\n  skipped: 0\n', 'Example')

    def test_a_skipped_test_outside_the_optional_gates_is_refused(self):
        summary = ('skipped DriveLinux.Local.Tests.ConfinedDestinationTests.RootReachedThroughABindMountIsRefused (0ms)\n'
                   '  Bind mounts need a mount namespace this run does not hold\n'
                   'Test run summary: Passed!\n  total: 4\n  failed: 0\n  succeeded: 3\n  skipped: 1\n')
        with self.assertRaisesRegex(build.BuildError, 'tests that must run were skipped: .*RootReachedThroughABindMountIsRefused'):
            build.read_test_summary(summary, 'Example')

    def test_a_skip_the_output_does_not_name_is_refused(self):
        with self.assertRaisesRegex(build.BuildError, '1 tests were skipped but 0 are named'):
            build.read_test_summary('Test run summary: Passed!\n  total: 4\n  failed: 0\n  succeeded: 3\n  skipped: 1\n', 'Example')

    def test_optional_gates_that_skipped_are_named_in_the_summary(self):
        summary = ('skipped DriveLinux.Sync.Tests.RealMountTests.DrivePulledDuringAListingRemovesNothing (0ms)\n'
                   '  Real mount fixtures run only under the fixture runner\n'
                   'skipped DriveLinux.Sync.Tests.EnvelopeScaleTests.CostsFollowTheTreeAndSettleAfterCollection (0ms)\n'
                   'Test run summary: Passed!\n  total: 6\n  failed: 0\n  succeeded: 4\n  skipped: 2\n')
        self.assertEqual(build.read_test_summary(summary, 'Example'), {
            'total': 6, 'failed': 0, 'succeeded': 4, 'skipped': 2,
            'skipped_tests': ['DriveLinux.Sync.Tests.EnvelopeScaleTests.CostsFollowTheTreeAndSettleAfterCollection',
                              'DriveLinux.Sync.Tests.RealMountTests.DrivePulledDuringAListingRemovesNothing']})

    def test_the_recovery_measurement_may_skip_and_is_named(self):
        summary = ('skipped DriveLinux.Local.Tests.RecoveryScaleTests.MassDeletionCostAgainstTheAreaSize (0ms)\n'
                   '  The recovery measurement runs only when DRIVE_LINUX_RECOVERY_SCALE names entry counts\n'
                   'Test run summary: Passed!\n  total: 4\n  failed: 0\n  succeeded: 3\n  skipped: 1\n')
        self.assertEqual(build.read_test_summary(summary, 'Example')['skipped_tests'],
                         ['DriveLinux.Local.Tests.RecoveryScaleTests.MassDeletionCostAgainstTheAreaSize'])

    def test_a_summary_without_counts_is_refused(self):
        with self.assertRaisesRegex(build.BuildError, 'no test summary'):
            build.read_test_summary('crashed before reporting\n', 'Example')

    def test_every_finished_test_is_named_in_the_log(self):
        self.assertEqual(build.test_command(Path('A.Tests/A.Tests.csproj'))[-2:], ['--output', 'Detailed'])

    def test_a_run_within_its_limit_returns_its_exit_code(self):
        self.assertEqual(build.run_bounded(['sh', '-c', 'exit 3'], dict(os.environ), self.root / 'run.log', 'Example', limit=30), 3)

    def test_a_run_past_its_limit_is_stopped_whole_and_refused(self):
        marker = self.root / 'child.pid'
        command = ['sh', '-c', f'sleep 30 & echo $! > {marker}; wait']
        started = time.monotonic()
        with self.assertRaisesRegex(build.BuildError, 'Example: the test run did not finish within'):
            build.run_bounded(command, dict(os.environ), self.root / 'run.log', 'Example', limit=1)
        self.assertLess(time.monotonic() - started, 15)
        child = Path(f'/proc/{marker.read_text().strip()}/stat')
        for _ in range(50):
            try:
                if child.read_text().split()[2] == 'Z':
                    break
            except (FileNotFoundError, ProcessLookupError):
                break
            time.sleep(0.1)
        else:
            self.fail("the run's background child outlived the stop")

    def test_a_passing_summary_is_read(self):
        summary = build.read_test_summary('Test run summary: Passed!\n  total: 4\n  failed: 0\n  succeeded: 4\n  skipped: 0\n', 'Example')
        self.assertEqual(summary, {'total': 4, 'failed': 0, 'succeeded': 4, 'skipped': 0, 'skipped_tests': []})


class ApplyPatchesTests(TemporaryDirectoryTest):
    PATCH = (b'--- a/lib/code.cs\n+++ b/lib/code.cs\n@@ -1,3 +1,3 @@\n first\n-catch\n+finally\n last\n')

    def setUp(self):
        super().setUp()
        self.tree = self.root / 'tree'
        (self.tree / 'lib').mkdir(parents=True)
        (self.tree / 'lib' / 'code.cs').write_bytes(b'first\ncatch\nlast\n')
        self.source = self.root / 'source'
        (self.source / 'patches').mkdir(parents=True)
        (self.source / 'patches' / 'fix.patch').write_bytes(self.PATCH)
        self.logs = self.root / 'logs'
        self.logs.mkdir()

    def apply(self, sha256=None, repository='Owner/repo'):
        pins = {'patches': [{'repository': 'Owner/repo', 'file': 'patches/fix.patch', 'sha256': sha256 or hashlib.sha256(self.PATCH).hexdigest()}]}
        with mock.patch.object(build, 'PINS', pins), mock.patch.object(build, 'SOURCE_DIR', self.source):
            return build.apply_patches(repository, self.tree, self.logs)

    def test_a_pinned_patch_is_applied_and_recorded(self):
        applied = self.apply()
        self.assertEqual(b'first\nfinally\nlast\n', (self.tree / 'lib' / 'code.cs').read_bytes())
        self.assertEqual([{'file': 'patches/fix.patch', 'sha256': hashlib.sha256(self.PATCH).hexdigest()}], applied)

    def test_a_patch_differing_from_its_pinned_digest_is_refused(self):
        with self.assertRaisesRegex(build.BuildError, 'pinned digest'):
            self.apply(sha256='0' * 64)
        self.assertEqual(b'first\ncatch\nlast\n', (self.tree / 'lib' / 'code.cs').read_bytes())

    def test_a_patch_that_does_not_apply_exactly_is_refused(self):
        (self.tree / 'lib' / 'code.cs').write_bytes(b'first\ncatch\nchanged upstream\n')
        with self.assertRaises(build.BuildError):
            self.apply()

    def test_another_repository_is_left_alone(self):
        self.assertEqual([], self.apply(repository='Owner/other'))
        self.assertEqual(b'first\ncatch\nlast\n', (self.tree / 'lib' / 'code.cs').read_bytes())


class GitTreeTests(TemporaryDirectoryTest):
    def test_a_directory_hashes_to_the_tree_git_names_for_it(self):
        (self.root / 'd').mkdir()
        (self.root / 'a').write_bytes(b'one')
        (self.root / 'd' / 'b').write_bytes(b'two')
        (self.root / 'd' / 'b').chmod(0o755)
        # The tree git itself writes for a = "one" and an executable d/b = "two".
        self.assertEqual('8e8e794bab8c4fd2dae5939c7ca3f5fb2c018f02', build.git_tree(self.root))
        self.assertEqual(['a', 'd'], sorted(path.name for path in self.root.iterdir()))


class PrepareVendorTests(TemporaryDirectoryTest):
    """An upstream archive is used only when its content is the tree Proton's repository holds for the recorded commit."""

    HONEST = {'src/code.cs': b'honest\n', 'README.md': b'readme\n'}

    def setUp(self):
        super().setUp()
        honest = self.root / 'honest'
        for name, data in self.HONEST.items():
            (honest / name).parent.mkdir(parents=True, exist_ok=True)
            (honest / name).write_bytes(data)
        self.upstream = build.git_tree(honest)
        self.build_root = self.root / 'build'
        (self.build_root / 'logs').mkdir(parents=True)

    def prepare(self, members, repository='ProtonDriveApps/sdk', pinned_sha256=None):
        """Runs the vendor step over an archive GitHub serves for the pinned commit, recording each URL fetched."""
        # Written once a test, since the gzip header carries the time it was written and a second copy would differ.
        served = self.root / 'served.tar.gz'
        if not served.exists():
            write_tar(served, members, top='ProtonDriveApps-sdk-ccccccc')
        archive_sha256 = pinned_sha256 or hashlib.sha256(served.read_bytes()).hexdigest()
        pins = {'sources': {'repositories': {repository: {'commit': 'c' * 40, 'archive_sha256': archive_sha256}}}, 'patches': []}
        self.fetched = []

        def serve(url, timeout):
            self.fetched.append(url)
            return open(served, 'rb')

        with mock.patch.object(build, 'PINS', pins), mock.patch.object(build.urllib.request, 'urlopen', serve), \
                mock.patch.object(build, 'upstream_tree', lambda repository, commit: self.upstream):
            return build.prepare_vendor(self.build_root)

    def test_the_commits_own_tree_is_used(self):
        record = self.prepare(self.HONEST)
        self.assertEqual(self.upstream, record[0]['git_tree'])
        self.assertEqual(b'honest\n', (self.build_root / 'vendor' / 'sdk' / 'src' / 'code.cs').read_bytes())

    def test_the_archive_is_fetched_by_its_pinned_commit_from_protons_repository(self):
        self.prepare(self.HONEST)
        self.assertEqual([f'https://api.github.com/repos/ProtonDriveApps/sdk/tarball/{"c" * 40}'], self.fetched)
        self.assertTrue((self.build_root / 'downloads' / f'sdk-{"c" * 40}.tar.gz').is_file())

    def test_an_archive_fetched_once_is_checked_again_and_not_fetched_again(self):
        self.prepare(self.HONEST)
        self.prepare(self.HONEST)
        self.assertEqual([], self.fetched)

    def test_an_archive_other_than_the_pinned_one_is_refused_before_it_is_extracted(self):
        with self.assertRaisesRegex(build.BuildError, 'does not match the pinned'):
            self.prepare(self.HONEST, pinned_sha256='d' * 64)
        self.assertFalse((self.build_root / 'vendor' / 'sdk').exists())

    def test_an_archive_changed_with_its_pinned_digest_is_refused(self):
        with self.assertRaisesRegex(build.BuildError, 'is tree'):
            self.prepare({'src/code.cs': b'trojaned\n', 'README.md': b'readme\n'})

    def test_a_repository_outside_protons_is_refused(self):
        with self.assertRaisesRegex(build.BuildError, "not one of Proton's repositories"):
            self.prepare(self.HONEST, repository='Someone/sdk')

    def test_every_vendored_repository_is_pinned_by_commit_and_archive(self):
        for repository, pinned in build.PINS['sources']['repositories'].items():
            self.assertRegex(pinned['commit'], r'^[0-9a-f]{40}$', repository)
            self.assertRegex(pinned['archive_sha256'], r'^[0-9a-f]{64}$', repository)


class BoundedCommandTests(TemporaryDirectoryTest):
    """No command or download the build makes can hold it without end."""

    def test_a_tool_command_past_its_limit_is_stopped_with_everything_it_started(self):
        started = self.root / 'started.pid'
        command = ['sh', '-c', f'sleep 60 & echo $! > {started}; wait']
        with self.assertRaisesRegex(build.BuildError, 'did not finish within'):
            build.run(command, dict(os.environ), log=self.root / 'run.log', limit=1)
        child = int(started.read_text())
        for _ in range(50):
            try:
                os.kill(child, 0)
            except ProcessLookupError:
                break
            time.sleep(0.1)
        else:
            self.fail('the command\'s own child outlived the limit')

    def test_a_failing_tool_command_names_its_exit_code(self):
        with self.assertRaisesRegex(build.BuildError, 'exited 3'):
            build.run(['sh', '-c', 'exit 3'], dict(os.environ), log=self.root / 'run.log')

    def test_a_download_waits_at_most_the_read_timeout(self):
        seen = {}

        def answer(url, timeout=None):
            seen['timeout'] = timeout
            response = mock.MagicMock()
            response.__enter__.return_value = io.BytesIO(b'archive')
            return response

        with mock.patch.object(build.urllib.request, 'urlopen', side_effect=answer):
            build.fetch('https://example.invalid/a.tar.gz', self.root / 'a.tar.gz', 'sha256', hashlib.sha256(b'archive').hexdigest())
        self.assertEqual(build.DOWNLOAD_READ_TIMEOUT, seen['timeout'])

    def test_a_failed_download_leaves_no_partial_file(self):
        with mock.patch.object(build.urllib.request, 'urlopen', side_effect=TimeoutError('timed out')):
            with self.assertRaisesRegex(build.BuildError, 'could not be downloaded'):
                build.fetch('https://example.invalid/a.tar.gz', self.root / 'downloads' / 'a.tar.gz', 'sha256', '0' * 64)
        self.assertEqual([], list((self.root / 'downloads').iterdir()))


class PatchEnvironmentTests(TemporaryDirectoryTest):
    def test_a_patch_runs_with_a_path_and_a_fixed_locale_alone(self):
        """The caller's VERSION_CONTROL or POSIXLY_CORRECT would change what patch writes, so none of it reaches patch."""
        patch_file = self.root / 'build' / 'patches' / 'fix.patch'
        patch_file.parent.mkdir(parents=True)
        patch_file.write_bytes(b'patch\n')
        pins = {'patches': [{'repository': 'ProtonDriveApps/sdk', 'file': 'build/patches/fix.patch', 'sha256': hashlib.sha256(b'patch\n').hexdigest()}]}
        seen = []
        with mock.patch.object(build, 'PINS', pins), mock.patch.object(build, 'SOURCE_DIR', self.root), \
                mock.patch.object(build, 'run', side_effect=lambda command, env, cwd=None, log=None: seen.append(env)), \
                mock.patch.dict(os.environ, {'VERSION_CONTROL': 'numbered', 'POSIXLY_CORRECT': '1'}):
            build.apply_patches('ProtonDriveApps/sdk', self.root, self.root)
        self.assertEqual([build.PATCH_ENVIRONMENT], seen)


def link_shared(directory, name, *flags, source='int one(void) { return 1; }\n', against=()):
    """A shared library gcc links from one line of C with the given flags, against the given libraries."""
    code = directory / f'{name}.c'
    code.write_text(source)
    library = directory / f'lib{name}.so'
    subprocess.run(['/usr/bin/gcc', '-shared', '-fPIC', *flags, '-o', str(library), str(code), *map(str, against)], check=True)
    return library


def external_link_flags():
    """What the Go library's link hands the external linker, read out of the one argument the build adds to go build."""
    option, _, value = build.CRYPTO_LINK_FLAGS.partition('=')
    handed = [part.removeprefix('-extldflags=') for part in value.split() if part.startswith('-extldflags=')]
    if option != '-ldflags' or len(handed) != 1:
        raise AssertionError(f'{build.CRYPTO_LINK_FLAGS!r} is not one -ldflags argument holding one -extldflags')
    return handed[0]


def section_names(path):
    """The names of the sections readelf lists for an object, or for every member of a static archive."""
    listed = subprocess.run(['readelf', '--wide', '--section-headers', str(path)], capture_output=True, text=True, check=True).stdout
    return re.findall(r'^\s*\[\s*\d+\]\s+(\.\S+)', listed, re.MULTILINE)


class BindNowTests(TemporaryDirectoryTest):
    """Every native library the build makes itself is bound immediately, and the build proves it from the library."""

    def link(self, name, *flags, source='int one(void) { return 1; }\n', against=()):
        return link_shared(self.root, name, *flags, source=source, against=against)

    @staticmethod
    def with_entry(library, tag, value, replacement):
        """A copy of the library with one dynamic entry, which it must hold exactly once, replaced by another."""
        image = library.read_bytes()
        entry = struct.pack('<qQ', tag, value)
        if image.count(entry) != 1:
            raise AssertionError(f'{library.name} holds the entry {tag:#x} = {value:#x} {image.count(entry)} times')
        changed = library.with_name(f'changed_{library.name}')
        changed.write_bytes(image.replace(entry, struct.pack('<qQ', *replacement)))
        return changed

    def test_the_go_library_is_built_with_immediate_binding(self):
        """On a library gcc links with the very flags the Go link hands the external linker."""
        environment = build.crypto_environment({'PATH': '/usr/bin:/bin'})
        self.assertEqual('/usr/bin:/bin', environment['PATH'])
        self.assertEqual('-trimpath', environment['GOFLAGS'])
        self.assertEqual('-s -w', environment['CGO_LDFLAGS'])
        self.assertIn('-z,relro', external_link_flags())
        build.require_bind_now(self.link('handed', external_link_flags()))
        with self.assertRaisesRegex(build.BuildError, 'lazy binding'):
            build.require_bind_now(self.link('without', external_link_flags().replace('-z,now', '-z,lazy')))

    def test_the_go_library_is_built_by_go_build_itself_not_by_its_script(self):
        """The script exports its own GOFLAGS, so run through it the link flags never reach the linker."""
        with tempfile.TemporaryDirectory() as directory, mock.patch.object(build, 'run') as run, \
                mock.patch.object(build, 'normalise_package'), mock.patch.object(build, 'require_bind_now'), \
                mock.patch.object(build, 'require_no_build_identity'), mock.patch.object(build, 'forget_cached_package'), \
                mock.patch.object(build, 'digest', return_value=build.PINS['proton_cryptography']['package_sha256']):
            build.build_crypto(Path(directory), {'PATH': '/usr/bin:/bin'}, update=False)
        commands = [call.args[0] for call in run.call_args_list]
        self.assertFalse(any('build-go.sh' in ' '.join(map(str, command)) for command in commands))
        builds = [call for call in run.call_args_list if call.args[0][:2] == ['go', 'build']]
        self.assertEqual(['-buildmode=c-shared', '-buildmode=c-archive'], [call.args[0][4] for call in builds])
        self.assertTrue(all(build.CRYPTO_LINK_FLAGS in call.args[0] and call.args[1]['GOFLAGS'] == '-trimpath' for call in builds))

    def test_a_real_library_linked_with_immediate_binding_reads_as_bound(self):
        """On libraries gcc links both ways, so the check reads what the loader reads."""
        build.require_bind_now(self.link('now', '-Wl,-z,now'))
        with self.assertRaisesRegex(build.BuildError, 'lazy binding'):
            build.require_bind_now(self.link('lazy', '-Wl,-z,lazy'))

    def test_a_lazy_library_whose_dependency_is_named_like_a_flag_is_refused(self):
        """A dependency's name is any string, a newline included, so a name that reads as a FLAGS entry binds nothing."""
        for index, soname in enumerate(('weird (FLAGS) filler BIND_NOW.so', 'weird\n 0x000000000000001e (FLAGS)              BIND_NOW')):
            dependency = self.link(f'named{index}', f'-Wl,-soname,{soname}', source='int p(void) { return 1; }\n')
            library = self.link(f'user{index}', '-Wl,-z,lazy', source='int p(void); int q(void) { return p(); }\n', against=[dependency])
            with self.assertRaisesRegex(build.BuildError, 'lazy binding'):
                build.require_bind_now(library)

    def test_each_entry_the_loader_reads_binds_immediately(self):
        """DF_BIND_NOW in DT_FLAGS, DF_1_NOW in DT_FLAGS_1 and a DT_BIND_NOW entry each bind immediately; none of them, nothing does."""
        flags_1_only = self.with_entry(self.link('now', '-Wl,-z,now'), build.DT_FLAGS, build.DF_BIND_NOW, (build.DT_FLAGS, 0))
        self.assertTrue(build.binds_immediately(flags_1_only.name, flags_1_only.read_bytes()))
        neither = self.with_entry(flags_1_only, build.DT_FLAGS_1, build.DF_1_NOW, (build.DT_FLAGS_1, 0))
        self.assertFalse(build.binds_immediately(neither.name, neither.read_bytes()))
        legacy = self.with_entry(neither, build.DT_FLAGS, 0, (build.DT_BIND_NOW, 0))
        self.assertTrue(build.binds_immediately(legacy.name, legacy.read_bytes()))

    def test_a_file_that_is_no_elf_object_or_is_cut_short_is_refused(self):
        not_elf = self.root / 'libnot.so'
        not_elf.write_bytes(b'#!/bin/sh\n' + bytes(64))
        with self.assertRaisesRegex(build.BuildError, 'not a 64-bit little-endian ELF object'):
            build.require_bind_now(not_elf)
        cut = self.root / 'libcut.so'
        cut.write_bytes(self.link('whole', '-Wl,-z,now').read_bytes()[:200])
        with self.assertRaisesRegex(build.BuildError, 'run past the end of the file'):
            build.require_bind_now(cut)


class CompilerIdentTests(TemporaryDirectoryTest):
    """The native libraries the build makes carry neither a build ID nor the C compiler's ident."""

    def archive(self, name):
        """A static archive of two objects gcc compiles, as a c-archive build collects the objects cgo compiles."""
        members = []
        for member in ('first', 'second'):
            code = self.root / f'{member}.c'
            code.write_text(f'int {member}(void) {{ return 1; }}\n')
            members.append(self.root / f'{member}.o')
            subprocess.run(['/usr/bin/gcc', '-c', '-fPIC', '-o', str(members[-1]), str(code)], check=True)
        archive = self.root / f'lib{name}.a'
        subprocess.run(['ar', 'rc', str(archive), *map(str, members)], check=True)
        return archive

    def test_the_external_linker_writes_no_build_id_with_the_flags_the_go_link_hands_it(self):
        self.assertIn('.note.gnu.build-id', section_names(link_shared(self.root, 'asked', '-Wl,--build-id')))
        self.assertNotIn('.note.gnu.build-id', section_names(link_shared(self.root, 'handed', '-Wl,--build-id', external_link_flags())))

    def test_the_go_link_is_asked_for_an_empty_build_id(self):
        self.assertIn('-buildid=', build.CRYPTO_LINK_FLAGS.partition('=')[2].split())

    def test_the_ident_is_removed_from_a_library_and_from_every_member_of_an_archive(self):
        library = link_shared(self.root, 'made', '-Wl,-z,now')
        archive = self.archive('made')
        self.assertEqual(1, section_names(library).count(build.COMPILER_IDENT_SECTION))
        self.assertEqual(2, section_names(archive).count(build.COMPILER_IDENT_SECTION))
        linked = section_names(library)
        for output in (library, archive):
            build.remove_compiler_ident(output, self.root)
            self.assertNotIn(build.COMPILER_IDENT_SECTION, section_names(output))
        self.assertEqual([name for name in linked if name != build.COMPILER_IDENT_SECTION], section_names(library))
        build.require_bind_now(library)
        members = subprocess.run(['ar', 't', str(archive)], capture_output=True, text=True, check=True).stdout.split()
        self.assertEqual(['first.o', 'second.o'], members)

    def test_the_clients_own_library_is_built_without_a_build_id_or_the_ident_and_bound_as_shipped(self):
        (self.root / build.NATIVE_SOURCE).parent.mkdir(parents=True)
        (self.root / build.NATIVE_SOURCE).write_bytes((build.SOURCE_DIR / build.NATIVE_SOURCE).read_bytes())
        (self.root / 'logs').mkdir()
        record = build.build_native(self.root)
        library = self.root / build.NATIVE_OUTPUT / build.NATIVE_LIBRARY
        self.assertNotIn('.note.gnu.build-id', section_names(library))
        self.assertNotIn(build.COMPILER_IDENT_SECTION, section_names(library))
        self.assertEqual(hashlib.sha256(library.read_bytes()).hexdigest(), record['library_sha256'])

    def test_each_output_loses_its_ident_and_is_proved_free_of_both_as_soon_as_it_is_built_and_before_the_package_is_packed(self):
        steps = []
        with tempfile.TemporaryDirectory() as directory, \
                mock.patch.object(build, 'run', side_effect=lambda command, *_, **__: steps.append(command)), \
                mock.patch.object(build, 'require_no_build_identity', side_effect=lambda library: steps.append(['proved', str(library)])), \
                mock.patch.object(build, 'normalise_package'), mock.patch.object(build, 'require_bind_now'), \
                mock.patch.object(build, 'forget_cached_package'), \
                mock.patch.object(build, 'digest', return_value=build.PINS['proton_cryptography']['package_sha256']):
            build.build_crypto(Path(directory), {'PATH': '/usr/bin:/bin'}, update=False)
        removals = [index for index, step in enumerate(steps) if step[0] == build.OBJCOPY]
        self.assertEqual([name for _, name in build.CRYPTO_GO_BUILDS], [Path(steps[index][-1]).name for index in removals])
        for index in removals:
            self.assertEqual(['go', 'build'], steps[index - 1][:2])
            self.assertEqual(steps[index - 1][-1], steps[index][-1])
            self.assertIn(f'--remove-section={build.COMPILER_IDENT_SECTION}', steps[index])
            self.assertEqual(['proved', steps[index][-1]], steps[index + 1])
        packed = next(index for index, step in enumerate(steps) if step[:2] == ['dotnet', 'pack'])
        self.assertLess(max(removals) + 1, packed)

    def test_a_library_or_an_archive_member_holding_the_ident_or_either_build_id_is_refused(self):
        clean = link_shared(self.root, 'clean', '-Wl,--build-id=none')
        build.remove_compiler_ident(clean, self.root)
        build.require_no_build_identity(clean)
        with self.assertRaisesRegex(build.BuildError, r'libident\.so holds \.comment, which follow'):
            build.require_no_build_identity(link_shared(self.root, 'ident', '-Wl,--build-id=none'))
        linked = link_shared(self.root, 'linked', '-Wl,--build-id')
        build.remove_compiler_ident(linked, self.root)
        with self.assertRaisesRegex(build.BuildError, r'liblinked\.so holds \.note\.gnu\.build-id, which follow'):
            build.require_no_build_identity(linked)
        (self.root / 'note').write_bytes(b'\x00' * 16)
        stamped = self.root / 'libstamped.so'
        subprocess.run(['objcopy', '--add-section', f'.note.go.buildid={self.root / "note"}', str(clean), str(stamped)], check=True)
        with self.assertRaisesRegex(build.BuildError, r'libstamped\.so holds \.note\.go\.buildid, which follow'):
            build.require_no_build_identity(stamped)
        archive = self.archive('members')
        with self.assertRaisesRegex(build.BuildError, r'libmembers\.a holds \.comment, which follow'):
            build.require_no_build_identity(archive)
        build.remove_compiler_ident(archive, self.root)
        build.require_no_build_identity(archive)

    def test_a_file_whose_sections_cannot_be_read_is_refused(self):
        (self.root / 'libnot.so').write_bytes(b'#!/bin/sh\n')
        for unreadable in (self.root / 'libnot.so', self.root / 'libabsent.so'):
            with self.assertRaisesRegex(build.BuildError, 'its sections could not be read'):
                build.require_no_build_identity(unreadable)

    def test_an_archive_with_one_member_that_cannot_be_read_is_refused_though_every_other_member_is_clean(self):
        archive = self.archive('partly')
        build.remove_compiler_ident(archive, self.root)
        build.require_no_build_identity(archive)
        (self.root / 'text.o').write_bytes(b'not an object\n')
        subprocess.run(['ar', 'r', str(archive), str(self.root / 'text.o')], check=True)
        listed = subprocess.run(['readelf', '--wide', '--section-headers', str(archive)], capture_output=True, text=True, check=False)
        # readelf fails on the one member and still lists the others' sections, none of them an identity, so only its
        # exit status tells this archive from a clean one.
        self.assertNotEqual(listed.returncode, 0)
        self.assertIn('.text', re.findall(r'^\s*\[\s*\d+\]\s+(\.\S+)', listed.stdout, re.MULTILINE))
        with self.assertRaisesRegex(build.BuildError, r'libpartly\.a: its sections could not be read'):
            build.require_no_build_identity(archive)

    def test_a_library_with_no_section_table_is_refused(self):
        bare = link_shared(self.root, 'bare', '-Wl,--build-id=none')
        subprocess.run(['objcopy', '--strip-section-headers', str(bare)], check=True)
        # readelf succeeds on it and lists nothing, so only the empty listing tells it from a library proved clean.
        self.assertEqual(section_names(bare), [])
        with self.assertRaisesRegex(build.BuildError, r'libbare\.so: its sections could not be read'):
            build.require_no_build_identity(bare)

    def test_the_clients_own_library_is_refused_when_its_link_writes_a_build_id(self):
        (self.root / build.NATIVE_SOURCE).parent.mkdir(parents=True)
        (self.root / build.NATIVE_SOURCE).write_bytes((build.SOURCE_DIR / build.NATIVE_SOURCE).read_bytes())
        (self.root / 'logs').mkdir()
        with mock.patch.object(build, 'C_FLAGS', tuple(flag for flag in build.C_FLAGS if flag != '-Wl,--build-id=none')):
            with self.assertRaisesRegex(build.BuildError, r'holds \.note\.gnu\.build-id'):
                build.build_native(self.root)


class ControlRecordTests(TemporaryDirectoryTest):
    """The source digest the negative controls are recorded under, and the control runner's checks of its own controls."""

    CONTROLS = [('first', 'A.cs', [('a', 'b')], 'P.Tests', ['T1']), ('second', 'B.cs', [('c', 'd')], 'P.Tests', ['T2'])]

    def test_a_built_tree_hashes_as_the_tree_it_was_copied_from(self):
        source = self.root / 'src'
        (source / 'Project').mkdir(parents=True)
        (source / 'Project' / 'Code.cs').write_text('code\n')
        (source / 'native').mkdir()
        (source / 'native' / 'library.c').write_text('int x;\n')
        clean = build.source_digest(source)
        for generated in ('Project/bin/Release/Code.dll', 'Project/obj/project.assets.json', 'native/out/libdrivelinux_altstack.so', 'Project/packages.lock.json'):
            (source / generated).parent.mkdir(parents=True, exist_ok=True)
            (source / generated).write_text('built\n')
        self.assertEqual(clean, build.source_digest(source))
        (source / 'Project' / 'Code.cs').write_text('changed\n')
        self.assertNotEqual(clean, build.source_digest(source))

    def test_a_control_whose_text_moved_is_found_before_anything_runs(self):
        import negative_controls
        (self.root / 'A.cs').write_text('a\n')
        (self.root / 'B.cs').write_text('no longer here\n')
        with mock.patch.object(negative_controls, 'CONTROLS', self.CONTROLS):
            self.assertEqual([('second', 'B.cs', 'c')], negative_controls.stale_texts(self.root))

    def test_every_shipped_control_names_tests_and_edits_once(self):
        import negative_controls
        names = [control[0] for control in negative_controls.CONTROLS]
        self.assertEqual(len(names), len(set(names)))
        for name, _, edits, project, tests in negative_controls.CONTROLS:
            self.assertTrue(edits and tests and project.endswith('.Tests'), name)


class PackagePinTests(unittest.TestCase):
    def test_a_missing_or_empty_pin_refuses_the_package_and_names_its_digest(self):
        for pins in ({}, {'package_sha256': ''}):
            with self.assertRaisesRegex(build.BuildError, 'no pinned digest.*' + 'a' * 64):
                build.check_package_pin(pins, 'a' * 64)

    def test_a_package_other_than_the_pinned_one_is_refused(self):
        with self.assertRaisesRegex(build.BuildError, 'not the pinned'):
            build.check_package_pin({'package_sha256': 'b' * 64}, 'a' * 64)

    def test_the_pinned_package_passes(self):
        self.assertEqual('a' * 64, build.check_package_pin({'package_sha256': 'a' * 64}, 'a' * 64))


class UpstreamTreeTests(unittest.TestCase):
    """GitHub's answer is the only source of a commit's tree, so an answer that cannot be had or does not fit stops the build."""

    @staticmethod
    def answering(payload):
        response = mock.MagicMock()
        response.__enter__.return_value = io.BytesIO(json.dumps(payload).encode())
        return response

    def test_an_unreachable_github_stops_the_build(self):
        with mock.patch.object(build.urllib.request, 'urlopen', side_effect=OSError('unreachable')):
            with self.assertRaisesRegex(build.BuildError, 'could not give the tree'):
                build.upstream_tree('ProtonDriveApps/sdk', 'c' * 40)

    def test_an_answer_for_another_commit_stops_the_build(self):
        with mock.patch.object(build.urllib.request, 'urlopen', return_value=self.answering({'sha': 'd' * 40, 'tree': {'sha': 'e' * 40}})):
            with self.assertRaisesRegex(build.BuildError, 'answered for'):
                build.upstream_tree('ProtonDriveApps/sdk', 'c' * 40)

    def test_the_commits_tree_is_returned(self):
        with mock.patch.object(build.urllib.request, 'urlopen', return_value=self.answering({'sha': 'c' * 40, 'tree': {'sha': 'e' * 40}})):
            self.assertEqual('e' * 40, build.upstream_tree('ProtonDriveApps/sdk', 'c' * 40))


class ConfineBuildRootTests(TemporaryDirectoryTest):
    """A build root is used only when no account but the building user and root can change it or reach into it."""

    def setUp(self):
        # Beneath the sticky /tmp, so what the tests read of the ancestors does not depend on where TMPDIR points.
        self._directory = tempfile.TemporaryDirectory(dir='/tmp')
        self.root = Path(self._directory.name)

    def build_root(self, mode=0o700, parent_mode=0o700):
        parent = self.root / 'parent'
        parent.mkdir()
        parent.chmod(parent_mode)
        root = parent / 'build'
        root.mkdir()
        root.chmod(mode)
        return root

    def test_a_closed_build_root_passes(self):
        build.confine_build_root(self.build_root())

    def test_a_build_root_other_accounts_can_enter_is_refused(self):
        with self.assertRaisesRegex(build.BuildError, r'build \(drwxr-xr-x\) is open to other accounts; close it with chmod go='):
            build.confine_build_root(self.build_root(mode=0o755))

    def test_group_access_counts_only_for_a_group_holding_the_user_alone(self):
        root = self.build_root(mode=0o770)
        with mock.patch.object(build, 'private_group', return_value=True):
            build.confine_build_root(root)
        with mock.patch.object(build, 'private_group', return_value=False):
            with self.assertRaisesRegex(build.BuildError, r'build \(drwxrwx---\) is open to other accounts'):
                build.confine_build_root(root)

    def test_an_ancestor_other_accounts_can_write_is_refused_unless_sticky(self):
        root = self.build_root(parent_mode=0o777)
        with self.assertRaisesRegex(build.BuildError, r'parent \(drwxrwxrwx\) can be written by other accounts'):
            build.confine_build_root(root)
        (self.root / 'parent').chmod(0o1777)
        build.confine_build_root(root)

    def test_an_ancestor_with_an_access_acl_is_refused(self):
        root = self.build_root()
        # With a named entry for nobody the mode's group bits show only the ACL's mask, which the private-group rule would pass.
        subprocess.run(['setfacl', '-m', 'u:65534:rwx', str(self.root / 'parent')], check=True, capture_output=True)
        with self.assertRaisesRegex(build.BuildError, 'parent carries an access ACL'):
            build.confine_build_root(root)

    def test_a_directory_owned_by_another_account_is_refused(self):
        root = self.build_root()
        owner = os.getuid()
        with mock.patch.object(build.os, 'getuid', return_value=owner + 1):
            with self.assertRaisesRegex(build.BuildError, f'belongs to uid {owner}, which could replace the build root'):
                build.confine_build_root(root)

    def test_a_link_on_the_way_to_the_build_root_is_refused(self):
        self.build_root()
        (self.root / 'link').symlink_to(self.root / 'parent')
        with self.assertRaisesRegex(build.BuildError, 'link is not a directory'):
            build.confine_build_root(self.root / 'link' / 'build')

    def test_a_missing_build_root_is_created_closed_to_other_accounts(self):
        root = self.root / 'new' / 'a-long-build-root'
        previous = os.umask(0o002)
        try:
            build.prepare_build_root(root)
        finally:
            os.umask(previous)
        self.assertEqual(stat.S_IMODE(root.stat().st_mode), 0o700)
        self.assertTrue((root / 'logs').is_dir())

    def test_a_group_is_private_only_when_it_holds_the_user_alone(self):
        user = SimpleNamespace(pw_name='builder', pw_uid=1000, pw_gid=1000)
        other = SimpleNamespace(pw_name='other', pw_uid=1001, pw_gid=1001)
        cases = ((['builder'], [user, other], True), ([], [user, other], True), (['other'], [user, other], False),
                 ([], [user, SimpleNamespace(pw_name='other', pw_uid=1001, pw_gid=1000)], False))
        for members, accounts, private in cases:
            with mock.patch.object(build.grp, 'getgrgid', return_value=SimpleNamespace(gr_mem=members)), \
                    mock.patch.object(build.pwd, 'getpwuid', return_value=user), mock.patch.object(build.pwd, 'getpwall', return_value=accounts):
                self.assertEqual(build.private_group(1000, 1000), private, (members, [account.pw_name for account in accounts]))
        with mock.patch.object(build.grp, 'getgrgid', side_effect=KeyError(1000)):
            self.assertFalse(build.private_group(1000, 1000))


class BuildRootTests(unittest.TestCase):
    def test_a_build_root_inside_the_source_is_refused(self):
        completed = subprocess.run([sys.executable, '-B', build.__file__, '--build-root', str(build.SOURCE_DIR / 'build-here')],
                                   capture_output=True, text=True, check=False)
        self.assertEqual(completed.returncode, 1)
        self.assertIn(f'must lie outside {build.SOURCE_DIR}', completed.stderr)

    def test_a_build_root_holding_the_source_or_inside_the_evidence_is_refused_before_anything_is_made(self):
        with self.assertRaisesRegex(build.BuildError, 'must not hold the source tree'):
            build.prepare_build_root(build.SOURCE_DIR.parent)
        with tempfile.TemporaryDirectory(dir='/tmp') as parent:
            evidence = Path(parent) / 'evidence'
            target = evidence / 'a-long-build-root'
            with self.assertRaisesRegex(build.BuildError, f'must lie outside {evidence}'):
                build.prepare_build_root(target, evidence)
            self.assertFalse(target.exists())

    def test_a_build_root_on_a_network_or_fuse_file_system_is_refused(self):
        for kind in ('fuse.sshfs', 'fuse', 'nfs4', 'cifs'):
            with self.subTest(kind=kind), mock.patch.object(build, 'file_system_type', return_value=kind):
                with tempfile.TemporaryDirectory(dir='/tmp') as parent:
                    target = Path(parent) / 'a-long-build-root'
                    with self.assertRaisesRegex(build.BuildError, 'machine-local'):
                        build.prepare_build_root(target)
                    self.assertFalse(target.exists())

    def test_a_local_file_system_is_accepted_and_the_root_made_closed(self):
        with mock.patch.object(build, 'file_system_type', return_value='ext4'), tempfile.TemporaryDirectory(dir='/tmp') as parent:
            target = Path(parent) / 'a-long-build-root'
            with mock.patch.object(build, 'confine_build_root'):
                build.prepare_build_root(target)
            self.assertEqual(0o700, stat.S_IMODE(target.stat().st_mode))

    def test_a_name_the_release_would_be_refused_for_is_refused_before_anything_is_made(self):
        for name in ('build', 'release', 'averylongnamewithonlyletters', 'short-1'):
            with self.subTest(name=name), tempfile.TemporaryDirectory(dir='/tmp') as parent:
                target = Path(parent) / name
                with self.assertRaisesRegex(build.BuildError, 'would occur in the assemblies'):
                    build.prepare_build_root(target)
                self.assertFalse(target.exists())

    def test_a_host_refusing_namespaces_refuses_a_tested_build_and_says_how_to_allow_them(self):
        with mock.patch.object(build, 'isolated', return_value=(['true'], False)):
            with self.assertRaisesRegex(build.BuildError, 'refuses unprivileged user namespaces.*kernel.apparmor_restrict_unprivileged_userns=0'):
                build.require_isolation()
        with mock.patch.object(build, 'isolated', return_value=(['unshare'], True)):
            build.require_isolation()

    def test_the_default_build_root_is_the_users_own_and_names_no_machine(self):
        self.assertEqual(Path.home() / '.cache' / 'proton-drive-linux-build', build.DEFAULT_BUILD_ROOT)

    def test_the_release_workflow_builds_in_a_root_the_build_accepts_and_publishes_from_that_root(self):
        workflow = (build.SOURCE_DIR / '.github' / 'workflows' / 'release.yml').read_text()
        named = re.findall(r'--build-root "\$RUNNER_TEMP/([^"/]+)"', workflow)
        self.assertEqual(1, len(named))
        root = named[0]
        self.assertTrue(len(root) >= build.BUILD_ROOT_NAME_LENGTH and not root.isalpha(), f'{root!r} would be refused as a build root')
        used = set(re.findall(r'\$\{\{ runner\.temp \}\}/([^/\s]+)/', workflow)) | set(re.findall(r'"\$RUNNER_TEMP/([^"/]+)"', workflow))
        self.assertEqual({root, 'evidence'}, used)

    def test_the_file_system_of_a_path_is_that_of_the_longest_mount_holding_it(self):
        table = ('21 1 8:1 / / rw,relatime - ext4 /dev/sda1 rw\n'
                 '22 21 0:50 / /mnt/drive rw,relatime - fuse.sshfs host:/mnt/drive rw\n'
                 '23 22 8:2 / /mnt/drive/inner rw - ext4 /dev/sdb1 rw\n'
                 '24 21 0:51 / /mnt/with\\040space rw - nfs4 server:/share rw\n'
                 '25 21 0:52 / /mnt/stacked rw - ext4 /dev/sdc1 rw\n'
                 '26 25 0:53 / /mnt/stacked rw - tmpfs tmpfs rw\n')
        with tempfile.TemporaryDirectory(dir='/tmp') as parent:
            path = Path(parent) / 'mountinfo'
            path.write_text(table)
            for target, expected in (('/', 'ext4'), ('/home/someone/.cache/build', 'ext4'), ('/mnt/drive', 'fuse.sshfs'), ('/mnt/drive/absent/build', 'fuse.sshfs'),
                                     ('/mnt/drive/inner/build', 'ext4'), ('/mnt/driven', 'ext4'), ('/mnt/with space/build', 'nfs4'), ('/mnt/stacked/build', 'tmpfs')):
                with self.subTest(target=target):
                    self.assertEqual(expected, build.file_system_type(Path(target), path))

    def test_the_pins_hold_every_upstream_input_themselves(self):
        """The upstream inputs are read from pins.json alone, so a clone of the source builds without any file beside it."""
        self.assertEqual({'repositories'}, set(build.PINS['sources']))

    def test_every_restore_names_the_client_configuration(self):
        self.assertEqual(build.config_flags(Path('/b')), ['--configfile', '/b/src/nuget.config'])


class RuntimeChannelTests(unittest.TestCase):
    """The pinned runtime is held to its channel's security releases before anything is built."""

    METADATA = {
        'latest-runtime': '10.0.14',
        'latest-release-date': '2026-10-25',
        'releases': [
            {'release-version': '10.0.14', 'security': True},
            {'release-version': '10.0.13', 'security': False},
            {'release-version': '10.0.12', 'security': True},
            {'release-version': '10.0.0-rc.2.25502.107', 'security': False},
        ],
    }

    @staticmethod
    def answer(body):
        response = mock.MagicMock()
        response.read.return_value = body
        response.__enter__.return_value = response
        return response

    def test_a_runtime_behind_a_security_release_is_refused_unless_it_is_named(self):
        with mock.patch.dict(build.PINS['dotnet'], {'runtime': '10.0.13'}), \
                mock.patch('urllib.request.urlopen', return_value=self.answer(json.dumps(self.METADATA).encode())) as opened:
            with self.assertRaisesRegex(build.BuildError, 'behind the security release 10.0.14'):
                build.check_runtime_channel(None)
            with self.assertRaisesRegex(build.BuildError, 'behind the security release 10.0.14'):
                build.check_runtime_channel('10.0.12')
            record = build.check_runtime_channel('10.0.13')
        self.assertEqual((record['security_releases_after_pin'], record['accepted_runtime']), (['10.0.14'], '10.0.13'))
        self.assertEqual(opened.call_args.args[0], 'https://builds.dotnet.microsoft.com/dotnet/release-metadata/10.0/releases.json')
        self.assertEqual(opened.call_args.kwargs['timeout'], build.CHANNEL_TIMEOUT)

    def test_a_current_runtime_builds_and_the_receipt_records_the_channel(self):
        with mock.patch.dict(build.PINS['dotnet'], {'runtime': '10.0.14'}), \
                mock.patch('urllib.request.urlopen', return_value=self.answer(json.dumps(self.METADATA).encode())):
            record = build.check_runtime_channel(None)
        self.assertEqual((record['read'], record['latest_runtime'], record['security_releases_after_pin'], record['accepted_runtime']),
                         (True, '10.0.14', [], None))

    def test_a_channel_that_cannot_be_read_is_refused_unless_the_runtime_is_named(self):
        with mock.patch.dict(build.PINS['dotnet'], {'runtime': '10.0.14'}):
            for effect in ({'side_effect': OSError('network is unreachable')}, {'return_value': self.answer(b'not json')}):
                with mock.patch('urllib.request.urlopen', **effect):
                    with self.assertRaisesRegex(build.BuildError, 'could not be read'):
                        build.check_runtime_channel(None)
                    record = build.check_runtime_channel('10.0.14')
                self.assertEqual((record['read'], record['accepted_runtime']), (False, '10.0.14'))

    def test_the_pinned_runtime_is_the_one_its_sdk_carries(self):
        self.assertEqual((build.PINS['dotnet']['sdk'], build.PINS['dotnet']['runtime']), ('10.0.405', '10.0.16'))
        self.assertIn(build.PINS['dotnet']['sdk'], build.PINS['dotnet']['archive'])
        self.assertIn(build.PINS['dotnet']['sdk'], build.PINS['dotnet']['url'])


class UntouchedTestsTests(TemporaryDirectoryTest):
    """A control proves nothing about a test that already fails or never ran, so the runner refuses to begin on one."""

    def test_a_test_that_fails_or_never_ran_on_the_untouched_tree_is_named(self):
        import negative_controls
        (self.root / 'logs').mkdir()

        def run_tests(_root, _env, _project, _tests, log):
            log.write_text('passed A.B.Passes\nfailed A.B.Fails\npassed A.B.Mixed(x: 1)\nfailed A.B.Mixed(x: 2)\n')
            return 1

        controls = [('c', 'f', [], 'P', ['Passes', 'Fails', 'Mixed', 'Never'])]
        with mock.patch.object(build, 'run'), mock.patch.object(negative_controls, 'run_tests', run_tests):
            self.assertEqual(['P.Fails', 'P.Mixed', 'P.Never'], negative_controls.tests_not_passing_untouched(self.root, {}, controls))

    def test_tests_that_all_pass_on_the_untouched_tree_name_nothing(self):
        import negative_controls
        (self.root / 'logs').mkdir()

        def run_tests(_root, _env, _project, _tests, log):
            log.write_text('passed A.B.Passes\n')
            return 0

        with mock.patch.object(build, 'run'), mock.patch.object(negative_controls, 'run_tests', run_tests):
            self.assertEqual([], negative_controls.tests_not_passing_untouched(self.root, {}, [('c', 'f', [], 'P', ['Passes'])]))


if __name__ == '__main__':
    unittest.main()
