#!/usr/bin/env python3
"""Operator-reviewed dockerman CLI/policy activation, without restarting runner."""
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess

TOOLS = Path('/srv/v8-ci-gitlab/tools')
ROOT = Path('/srv/v8-ci-gitlab/work/sonar-acceptance-20261026')
BACKUP = TOOLS / 'sonar-backup-0.1.19-20261026'
LOCK = Path('/srv/v8-ci-gitlab/locks/image-activation.lock')
SHA = 'aa62803c0aae29da9ec81d74afe15b103b6278f6e814f3cab30b3d881aa51263'
OLD = {
    'v8-ci': '82feeb3fe0c5140ac340e73044d44fc2a1b10e7c043ae9f3bf3c78abc168b890',
    'v8-ci-policy.yaml': 'dc56d68aad8d3927bc09f9a6af4cec09f70972d8bb0101d1313ab6ef62346169',
}


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def runner():
    return subprocess.check_output([
        'docker', 'inspect', 'v8-ci-runner-1', '--format',
        '{{.Id}}|{{.State.Running}}|{{.State.StartedAt}}']).decode().strip()


def main():
    assert os.getuid() == 0
    assert subprocess.check_output(['hostname']).decode().strip() == 'dockerman'
    assert digest(ROOT / 'v8-ci') == SHA
    assert subprocess.check_output([str(ROOT / 'v8-ci'), '--version']).decode().strip() == 'v8-ci 0.1.19'
    for name, expected in OLD.items():
        assert digest(TOOLS / name) == expected, 'Installed state changed: ' + name
    original = runner()
    assert '|true|' in original
    assert not BACKUP.exists(), 'Inspect existing backup before repeating activation'
    policy = (TOOLS / 'v8-ci-policy.yaml').read_text()
    assert policy.count('allowed_env:\n') == 1 and 'SONAR_TOKEN' not in policy
    policy = policy.replace('allowed_env:\n', 'allowed_env:\n  - SONAR_TOKEN\n', 1)
    assert policy.count('mount_roots: []\n') == 1
    policy = policy.replace('mount_roots: []\n', 'mount_roots:\n  - /srv/v8-ci-gitlab/work\n', 1)
    names = ['v8-ci', 'v8-ci-policy.yaml', 'v8-ci-release.properties']
    LOCK.mkdir()
    backed = False
    changed = False
    try:
        BACKUP.mkdir(mode=0o700)
        for name in names:
            shutil.copy2(TOOLS / name, BACKUP / name)
        backed = True
        shutil.copy2(ROOT / 'v8-ci', TOOLS / 'v8-ci.sonar-new')
        (TOOLS / 'v8-ci.sonar-new').chmod(0o755)
        (TOOLS / 'v8-ci-policy.yaml.sonar-new').write_text(policy)
        (TOOLS / 'v8-ci-policy.yaml.sonar-new').chmod(0o644)
        (TOOLS / 'v8-ci-release.properties.sonar-new').write_text('version=v0.1.19\nsha256=' + SHA + '\n')
        (TOOLS / 'v8-ci-release.properties.sonar-new').chmod(0o644)
        changed = True
        for name in names:
            os.replace(TOOLS / (name + '.sonar-new'), TOOLS / name)
        assert digest(TOOLS / 'v8-ci') == SHA
        assert subprocess.check_output([str(TOOLS / 'v8-ci'), '--version']).decode().strip() == 'v8-ci 0.1.19'
        assert runner() == original, 'Runner restarted during activation'
        print(json.dumps({'installed': '0.1.19', 'sha256': SHA,
                          'sonar_token_allowed': True, 'backup': str(BACKUP),
                          'runner_unchanged': True}))
    except BaseException:
        if backed and changed:
            for name in names:
                shutil.copy2(BACKUP / name, TOOLS / (name + '.sonar-rollback'))
                os.replace(TOOLS / (name + '.sonar-rollback'), TOOLS / name)
            for name, expected in OLD.items():
                assert digest(TOOLS / name) == expected, 'ROLLBACK FAILED: ' + name
            print('ROLLBACK VERIFIED')
        raise
    finally:
        for name in names:
            (TOOLS / (name + '.sonar-new')).unlink(missing_ok=True)
        LOCK.rmdir()


if __name__ == '__main__':
    main()
