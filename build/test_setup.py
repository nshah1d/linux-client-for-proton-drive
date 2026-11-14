"""Tests of the setup the launcher's sign-in runs as root, run as the user against temporary paths with systemd stood in."""
import grp
import importlib.machinery
import importlib.util
import io
import pathlib
import pwd
import tempfile
import unittest
from unittest import mock

SETUP = pathlib.Path(__file__).resolve().parents[1] / 'src' / 'DriveLinux.Service' / 'Deploy' / 'drive-linux-setup'
_loader = importlib.machinery.SourceFileLoader('drive_linux_setup', str(SETUP))
_spec = importlib.util.spec_from_loader(_loader.name, _loader)
setup = importlib.util.module_from_spec(_spec)
_loader.exec_module(setup)


def entry(name='someone', uid=1234, gid=1234, home='/home/someone'):
    return pwd.struct_passwd((name, 'x', uid, gid, '', home, '/bin/sh'))


class Recorder:
    """Stands in for subprocess.run: records each command, writes the output file an encrypt names, and answers decrypt as told."""

    def __init__(self, opens=True):
        self.commands = []
        self.inputs = []
        self.opens = opens

    def __call__(self, command, input=None, check=False, **_):
        self.commands.append(command)
        self.inputs.append(input)
        if command[:2] == ['systemd-creds', 'encrypt']:
            pathlib.Path(command[-1]).write_bytes(b'sealed')
        returncode = 0 if command[:2] != ['systemd-creds', 'decrypt'] or self.opens else 1
        return mock.Mock(returncode=returncode)

    def ran(self, *prefix):
        return [command for command in self.commands if command[:len(prefix)] == list(prefix)]


class AccountTests(unittest.TestCase):
    """The service runs as the account that signs in, never root, and only as an account a unit can carry."""

    def resolve(self, name='someone', found=None, group='someone'):
        with mock.patch.object(setup.pwd, 'getpwnam', return_value=found or entry()), \
                mock.patch.object(setup.grp, 'getgrgid', return_value=grp.struct_group((group, 'x', 1234, []))):
            return setup.signing_in_account(name)

    def test_the_account_is_the_one_signing_in(self):
        self.assertEqual({'user': 'someone', 'group': 'someone', 'home': '/home/someone'}, self.resolve())

    def test_an_unknown_account_is_refused(self):
        with mock.patch.object(setup.pwd, 'getpwnam', side_effect=KeyError('nobody here')), self.assertRaises(SystemExit):
            setup.signing_in_account('ghost')

    def test_root_is_never_the_account_the_service_runs_as(self):
        with self.assertRaises(SystemExit):
            self.resolve('root', found=entry('root', uid=0, gid=0, home='/root'), group='root')

    def test_an_account_that_cannot_be_written_into_a_unit_is_refused(self):
        for found, group in ((entry('some one'), 'someone'), (entry('someone', home='/home/some one'), 'someone'), (entry('someone'), 'domain users'), (entry('12345'), 'someone'), (entry('someone'), '1234')):
            with self.subTest(name=found.pw_name, home=found.pw_dir, group=group), self.assertRaises(SystemExit):
                self.resolve('someone', found=found, group=group)


class TreeTests(unittest.TestCase):
    """The trees the service may write in are the account's data folders and those named, never the system's."""

    def setUp(self):
        self.work = tempfile.TemporaryDirectory()
        self.home = pathlib.Path(self.work.name).resolve() / 'home'
        self.home.mkdir()

    def tearDown(self):
        self.work.cleanup()

    def test_the_system_is_never_a_writable_tree(self):
        for tree in ('/etc', '/usr', '/usr/local', '/boot', '/opt/drive-linux', '/opt/drive-linux/service', '/proc', '/sys', '/root'):
            with self.subTest(tree=tree), mock.patch.object(setup.os.path, 'realpath', return_value=tree), \
                    mock.patch.object(setup.os.path, 'isdir', return_value=True), self.assertRaises(SystemExit):
                setup.check_writable(tree)

    def test_a_tree_a_unit_could_not_carry_is_refused_and_one_it_can_is_taken(self):
        for name in ('a:b', 'a%b', 'a$b', 'a"b', "a'b", 'a\\b', 'a`b', 'a\tb'):
            tree = self.home / name
            tree.mkdir()
            with self.subTest(tree=name), self.assertRaises(SystemExit):
                setup.check_writable(str(tree))
        for name in ('Imágenes', 'Área de Trabalho'):
            (self.home / name).mkdir()
            setup.check_writable(str(self.home / name))

    def test_a_link_given_as_a_tree_is_refused_naming_where_it_leads(self):
        (self.home / 'real').mkdir()
        (self.home / 'link').symlink_to(self.home / 'real')

        with self.assertRaisesRegex(SystemExit, 'name the directory it leads to'):
            setup.check_writable(str(self.home / 'link'))

    def test_the_standard_folders_are_those_that_exist(self):
        for name in ('Desktop', 'Documents'):
            (self.home / name).mkdir()

        self.assertEqual([str(self.home / 'Desktop'), str(self.home / 'Documents')], setup.standard_trees(str(self.home)))

    def test_the_standard_folders_follow_the_names_the_desktop_gives_them(self):
        for name in ('Escritorio', 'Documents'):
            (self.home / name).mkdir()
        (self.home / '.config').mkdir()
        (self.home / '.config' / 'user-dirs.dirs').write_text('# from the desktop\nXDG_DESKTOP_DIR="$HOME/Escritorio"\nXDG_DOWNLOAD_DIR="$HOME/"\nXDG_MUSIC_DIR="/etc"\n')

        self.assertEqual([str(self.home / 'Escritorio'), str(self.home / 'Documents')], setup.standard_trees(str(self.home)))

    def test_a_standard_folder_that_leads_outside_the_home_is_left_out_saying_so(self):
        outside = pathlib.Path(self.work.name).resolve() / 'outside'
        outside.mkdir()
        (self.home / 'Desktop').symlink_to(outside)

        with mock.patch('sys.stderr', new=io.StringIO()) as said:
            self.assertEqual([], setup.standard_trees(str(self.home)))
        self.assertIn(str(self.home / 'Desktop'), said.getvalue())

    def test_a_standard_folder_linked_within_the_home_is_taken_where_it_lies(self):
        (self.home / 'real').mkdir()
        (self.home / 'Desktop').symlink_to(self.home / 'real')

        self.assertEqual([str(self.home / 'real')], setup.standard_trees(str(self.home)))


class DropInTests(unittest.TestCase):
    """The drop-in carries the account, the trees as systemd reads them and the hidden keys, and reads back as written."""

    account = {'user': 'someone', 'group': 'staff', 'home': '/home/odd;(name)&more'}

    def test_a_tree_holding_a_space_is_quoted_and_a_plain_one_is_not(self):
        text = setup.render_drop_in(self.account, ['/home/someone/Área de Trabalho', '/mnt/data'])

        self.assertEqual('[Service]\nUser=someone\nGroup=staff\nBindPaths="/home/someone/Área de Trabalho" /mnt/data\n'
                         'InaccessiblePaths=-/home/odd;(name)&more/.ssh -/home/odd;(name)&more/.gnupg\n', text)

    def test_the_drop_in_reads_back_as_it_was_written(self):
        trees = ['/home/someone/Área de Trabalho', '/mnt/data']

        self.assertEqual(('someone', trees), setup.read_drop_in(setup.render_drop_in(self.account, trees)))


class MainTests(unittest.TestCase):
    """A sign-in's setup writes the drop-in and makes the key, keeps what an earlier one recorded, and refuses a second account."""

    def setUp(self):
        self.work = tempfile.TemporaryDirectory()
        root = pathlib.Path(self.work.name).resolve()
        self.home = root / 'home' / 'someone'
        (self.home / 'Documents').mkdir(parents=True)
        self.data = root / 'data'
        self.data.mkdir()
        self.drop_in = root / 'etc' / 'drive-linux.service.d' / 'account.conf'
        self.credential = root / 'credstore' / 'drive-linux.cred'
        self.session = root / 'state' / 'session.store'
        self.session.parent.mkdir()
        for name, value in (('DROP_IN', self.drop_in), ('CREDENTIAL', self.credential), ('SESSION', self.session)):
            patcher = mock.patch.object(setup, name, value)
            patcher.start()
            self.addCleanup(patcher.stop)
        patches =(mock.patch.object(setup.os, 'geteuid', return_value=0),
                   mock.patch.object(setup.pwd, 'getpwnam', side_effect=lambda name: entry(name, home=str(self.home.parent / name))),
                   mock.patch.object(setup.grp, 'getgrgid', return_value=grp.struct_group(('staff', 'x', 1234, []))))
        for patcher in patches:
            patcher.start()
            self.addCleanup(patcher.stop)

    def tearDown(self):
        self.work.cleanup()

    def test_a_first_sign_in_writes_the_drop_in_and_makes_a_key_bound_to_no_pcr(self):
        run = Recorder()

        setup.main(['--account', 'someone', '--writable', str(self.data)], run=run)

        self.assertEqual(f'[Service]\nUser=someone\nGroup=staff\nBindPaths={self.home / "Documents"} {self.data}\n'
                         f'InaccessiblePaths=-{self.home}/.ssh -{self.home}/.gnupg\n', self.drop_in.read_text())
        self.assertEqual(0o644, self.drop_in.stat().st_mode & 0o777)
        self.assertEqual([['systemctl', 'daemon-reload']], run.ran('systemctl'))
        encrypt = run.ran('systemd-creds', 'encrypt')
        self.assertEqual(1, len(encrypt))
        self.assertIn('--with-key=auto', encrypt[0])
        self.assertIn('--tpm2-pcrs=', encrypt[0])
        self.assertEqual(32, len(run.inputs[run.commands.index(encrypt[0])]))
        self.assertEqual(b'sealed', self.credential.read_bytes())
        self.assertEqual(0o600, self.credential.stat().st_mode & 0o777)

    def test_a_later_sign_in_keeps_the_trees_recorded_and_a_key_that_opens(self):
        setup.main(['--account', 'someone', '--writable', str(self.data)], run=Recorder())
        written = self.drop_in.read_text()
        run = Recorder()

        setup.main(['--account', 'someone'], run=run)

        self.assertEqual(written, self.drop_in.read_text())
        self.assertEqual([], run.ran('systemctl'))
        self.assertEqual([], run.ran('systemd-creds', 'encrypt'))

    def test_a_recorded_tree_no_longer_usable_is_left_out_saying_so(self):
        setup.main(['--account', 'someone', '--writable', str(self.data)], run=Recorder())
        self.data.rmdir()

        with mock.patch('sys.stderr', new=io.StringIO()) as said:
            setup.main(['--account', 'someone'], run=Recorder())

        self.assertNotIn(str(self.data), self.drop_in.read_text())
        self.assertIn(str(self.data), said.getvalue())

    def test_a_second_account_is_refused_naming_the_account_to_use_and_nothing_changes(self):
        setup.main(['--account', 'someone'], run=Recorder())
        written = self.drop_in.read_text()
        (self.home.parent / 'other').mkdir()
        run = Recorder()

        with self.assertRaisesRegex(SystemExit, 'syncs as someone'):
            setup.main(['--account', 'other'], run=run)

        self.assertEqual(written, self.drop_in.read_text())
        self.assertEqual([], run.commands)

    def test_a_key_that_no_longer_opens_is_set_aside_with_its_session_and_replaced(self):
        setup.main(['--account', 'someone'], run=Recorder())
        self.session.write_bytes(b'old session')

        with mock.patch('sys.stderr', new=io.StringIO()) as said:
            setup.main(['--account', 'someone'], run=Recorder(opens=False))

        self.assertEqual(b'sealed', self.credential.with_name('drive-linux.cred.unopenable').read_bytes())
        self.assertEqual(b'old session', self.session.with_name('session.store.unopenable').read_bytes())
        self.assertFalse(self.session.exists())
        self.assertTrue(self.credential.exists())
        self.assertIn('a new key was made', said.getvalue())

    def test_a_folder_that_cannot_be_given_is_refused_before_anything_is_written(self):
        run = Recorder()

        with self.assertRaises(SystemExit):
            setup.main(['--account', 'someone', '--writable', '/etc'], run=run)

        self.assertFalse(self.drop_in.exists())
        self.assertEqual([], run.commands)

    def test_the_setup_refuses_to_run_without_root(self):
        with mock.patch.object(setup.os, 'geteuid', return_value=1234), self.assertRaises(SystemExit):
            setup.main(['--account', 'someone'], run=Recorder())


if __name__ == '__main__':
    unittest.main()
