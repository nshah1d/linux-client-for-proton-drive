"""Admits a release tag only as the trust root allows: in the repository it names, at the package's version, and signed by
an allowed signer within that signer's validity window.

Usage: python3 build/verify_tag.py <trust root> <tag>

The release workflow runs this before it builds anything, with GITHUB_REPOSITORY naming the repository it runs in. Every
check reads the trust root alone, so a fork that replaces that file admits its own signers under its own repository and
refuses this one's, and this one refuses a fork's tags.
"""
import json
import os
import pathlib
import subprocess
import sys
import tempfile

sys.dont_write_bytecode = True
sys.path.insert(0, str(pathlib.Path(__file__).resolve().parent))
import build  # noqa: E402


def allowed_signers(signers):
    """The allowed-signers text git reads: one line a signer, limited to git's namespace and to the signer's validity window."""
    lines = []
    for signer in signers:
        options = ['namespaces="git"', f'valid-after="{signer["valid_after"]}"']
        if signer.get('valid_before'):
            options.append(f'valid-before="{signer["valid_before"]}"')
        lines.append(f'{signer["principal"]} {",".join(options)} {signer["key"]}')
    return '\n'.join(lines) + '\n'


def check(trust_root, tag, repository, source):
    """
    Refuses, naming why, a run in a repository other than the trust root's, a trust root that admits no signer, a tag other
    than `v` and the package's version, and a tag git does not verify against the allowed signers; git checks each key's
    window against the tag's own date. Returns the tag when every check holds.
    """
    trust = json.loads(pathlib.Path(trust_root).read_text())
    if repository != trust['repository']:
        raise SystemExit(f'This workflow runs in {repository}, but the trust root names {trust["repository"]}. '
                         'A fork releases under its own name by replacing .github/release-trust.json with its own.')
    if not trust['signers']:
        raise SystemExit('The trust root admits no signer, so no tag can be released.')
    version = build.package_version(source)
    if tag != f'v{version}':
        raise SystemExit(f'The tag {tag} does not name the package\'s version, v{version}.')
    with tempfile.NamedTemporaryFile('w', suffix='.allowed_signers') as signers:
        signers.write(allowed_signers(trust['signers']))
        signers.flush()
        verified = subprocess.run(['git', '-c', f'gpg.ssh.allowedSignersFile={signers.name}', 'verify-tag', tag],
                                  cwd=source, capture_output=True, text=True, check=False)
    if verified.returncode != 0:
        raise SystemExit(f'The tag {tag} is not signed by a signer the trust root admits: {verified.stderr.strip()}')
    return tag


def main(argv):
    if len(argv) != 2:
        raise SystemExit(__doc__.strip().splitlines()[2])
    repository = os.environ.get('GITHUB_REPOSITORY')
    if not repository:
        raise SystemExit('GITHUB_REPOSITORY names no repository, so the trust root cannot be checked against it.')
    print(f'{check(argv[0], argv[1], repository, pathlib.Path(__file__).resolve().parents[1])} is signed by a signer the trust root admits')


if __name__ == '__main__':
    main(sys.argv[1:])
