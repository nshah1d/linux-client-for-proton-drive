"""Tests of the release tag check, against a git repository and signing keys made for each test in a temporary folder."""
import json
import pathlib
import subprocess
import sys
import tempfile
import unittest

sys.dont_write_bytecode = True
sys.path.insert(0, str(pathlib.Path(__file__).resolve().parent))
import build  # noqa: E402
import verify_tag  # noqa: E402

REPOSITORY = 'owner/project'


class VerifyTagTests(unittest.TestCase):
    def setUp(self):
        self.work = tempfile.TemporaryDirectory()
        root = pathlib.Path(self.work.name)
        self.repo = root / 'repo'
        signin = self.repo / build.APP_VERSION_SOURCE
        signin.parent.mkdir(parents=True)
        signin.write_text('    public const string AppVersion = "external-drive-drive_linux@1.0.0";\n')
        self.git('init', '-q')
        self.git('add', '.')
        self.git('commit', '-q', '-m', 'release')
        self.keys = {}
        for name in ('maintainer', 'stranger'):
            path = root / name
            subprocess.run(['ssh-keygen', '-q', '-t', 'ed25519', '-N', '', '-C', name, '-f', str(path)], check=True)
            self.keys[name] = path
        self.trust = root / 'release-trust.json'
        self.write_trust(signers=[self.signer('maintainer')])

    def tearDown(self):
        self.work.cleanup()

    def git(self, *arguments, key=None):
        signing = ['-c', 'gpg.format=ssh', '-c', f'user.signingkey={key}'] if key else []
        subprocess.run(['git', '-c', 'user.name=Maintainer', '-c', 'user.email=maintainer@example.org', *signing, *arguments],
                       cwd=self.repo, check=True, capture_output=True)

    def signer(self, name, valid_after='20260101', valid_before=None):
        public = self.keys[name].with_suffix('.pub').read_text().split()
        return {'principal': name, 'key': f'{public[0]} {public[1]}', 'valid_after': valid_after, 'valid_before': valid_before}

    def write_trust(self, signers, repository=REPOSITORY):
        self.trust.write_text(json.dumps({'repository': repository, 'signer_workflow': f'{repository}/.github/workflows/release.yml', 'signers': signers}))

    def check(self, tag='v1.0.0', repository=REPOSITORY):
        return verify_tag.check(self.trust, tag, repository, self.repo)

    def test_a_tag_signed_by_an_admitted_signer_at_the_packages_version_is_admitted(self):
        self.git('tag', '-s', 'v1.0.0', '-m', 'v1.0.0', key=self.keys['maintainer'])

        self.assertEqual('v1.0.0', self.check())

    def test_an_unsigned_tag_is_refused(self):
        self.git('tag', '-a', 'v1.0.0', '-m', 'v1.0.0')

        with self.assertRaisesRegex(SystemExit, 'not signed by a signer the trust root admits'):
            self.check()

    def test_a_tag_signed_by_a_key_the_trust_root_does_not_hold_is_refused(self):
        self.git('tag', '-s', 'v1.0.0', '-m', 'v1.0.0', key=self.keys['stranger'])

        with self.assertRaisesRegex(SystemExit, 'not signed by a signer the trust root admits'):
            self.check()

    def test_a_key_outside_its_window_is_refused(self):
        self.write_trust(signers=[self.signer('maintainer', valid_after='20990101')])
        self.git('tag', '-s', 'v1.0.0', '-m', 'v1.0.0', key=self.keys['maintainer'])

        with self.assertRaisesRegex(SystemExit, 'not signed by a signer the trust root admits'):
            self.check()

    def test_a_run_in_another_repository_is_refused_before_the_tag_is_read(self):
        self.git('tag', '-s', 'v1.0.0', '-m', 'v1.0.0', key=self.keys['maintainer'])

        with self.assertRaisesRegex(SystemExit, 'replacing .github/release-trust.json'):
            self.check(repository='fork/project')

    def test_a_tag_not_naming_the_packages_version_is_refused(self):
        self.git('tag', '-s', 'v1.0.1', '-m', 'v1.0.1', key=self.keys['maintainer'])

        with self.assertRaisesRegex(SystemExit, 'does not name the package\'s version, v1.0.0'):
            self.check(tag='v1.0.1')

    def test_a_trust_root_admitting_no_signer_refuses_every_tag(self):
        self.write_trust(signers=[])
        self.git('tag', '-s', 'v1.0.0', '-m', 'v1.0.0', key=self.keys['maintainer'])

        with self.assertRaisesRegex(SystemExit, 'admits no signer'):
            self.check()

    def test_the_allowed_signers_lines_carry_the_namespace_and_the_window(self):
        line = verify_tag.allowed_signers([{'principal': 'p', 'key': 'ssh-ed25519 AAAA', 'valid_after': '20260101', 'valid_before': '20270101'}])

        self.assertEqual('p namespaces="git",valid-after="20260101",valid-before="20270101" ssh-ed25519 AAAA\n', line)


if __name__ == '__main__':
    unittest.main()
