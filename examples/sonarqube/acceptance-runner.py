#!/usr/bin/env python3
"""Approved operator probe: execute the existing acceptance CLI inside the runner."""
import json
import hashlib
import os
from pathlib import Path
import subprocess

ROOT = Path('/srv/v8-ci-gitlab/work/sonar-acceptance-20261026')
RUNNER = 'fea3102a5cbfe8061de86de3ed96834c78770c7b6dd8667f907b3cd6a9520e6a'
COMMIT = 'c67d978e2abda1dd7b3ad6d4de8dc2e662b6c37d'


def main():
    assert subprocess.check_output(['hostname']).decode().strip() == 'dockerman'
    assert os.getuid() == 0
    info = json.loads(subprocess.check_output([
        'docker', 'inspect', RUNNER, '--format',
        '{{json .State.Running}}']))
    assert info is True, 'approved runner is no longer running'
    checkout = ROOT / 'checkout'
    assert subprocess.check_output(['git', '-C', str(checkout), 'rev-parse', 'HEAD']).decode().strip() == COMMIT
    env = os.environ.copy()
    env['SONAR_TOKEN'] = json.loads((ROOT / 'analysis-token.json').read_text())['token']
    env.pop('V8_CI_DOCKER', None)
    template = checkout / 'tools/ci/.env.example'
    template_bytes = template.read_bytes()
    build = checkout / 'build'
    previous_mode = build.stat().st_mode & 0o777
    before = set((build / 'v8-ci').iterdir())
    try:
        template.unlink()
        build.chmod(0o755)
        with (ROOT / 'runner-mount.log').open('w') as log:
            code = subprocess.run([
                'docker', 'exec', '--user', '0', '--workdir', str(checkout),
                '--env', 'SONAR_TOKEN', '--env', 'CI_COMMIT_BRANCH=develop',
                '--env', 'V8_CI_DOCKER=docker', RUNNER,
                str(ROOT / 'v8-ci'), '--config', str(checkout / 'v8ci.yaml'),
                '--policy', str(ROOT / 'policy.json'), '--gui-events',
                'run', 'ci-linux', '--profile', 'file', '--only-stage', 'sonar.scan',
            ], env=env, stdout=log, stderr=log, timeout=720).returncode
    finally:
        template.write_bytes(template_bytes)
        build.chmod(previous_mode)
    assert code == 0, 'runner analysis failed; inspect protected runner-mount.log'
    assert env['SONAR_TOKEN'] not in (ROOT / 'runner-mount.log').read_text()
    fresh = set((build / 'v8-ci').iterdir()) - before
    assert len(fresh) == 1
    run = fresh.pop()
    assert not any(env['SONAR_TOKEN'] in log.read_text() for log in run.rglob('*.log'))
    result = json.loads((run / 'results/sonar/sonar.scan/result.json').read_text())
    resources = json.loads((run / 'sonar-resources.json').read_text())
    assert result['status'] == 'submitted'
    assert resources['cleanup'] == 'clean'
    assert not any(v.endswith('-source') for v in resources['volumes']), 'Auto fell back to Copy'
    for command in [['docker', 'ps', '-aq'], ['docker', 'volume', 'ls', '-q']]:
        assert not subprocess.check_output([
            *command, '--filter', 'label=io.v8-ci.sonar.owner=' + resources['nonce']]).strip()
    evidence = {'case': 'runner-mount', 'exit': code, 'runner_id': RUNNER,
                'commit': COMMIT, 'run_root': str(run), 'result': result,
                'resources': resources, 'token_in_log': False}
    with (ROOT / 'v8-ci').open('rb') as binary:
        evidence['cli_sha256'] = hashlib.file_digest(binary, 'sha256').hexdigest()
    (ROOT / 'runner-mount.json').write_text(json.dumps(evidence, indent=2))
    print(json.dumps(evidence))


if __name__ == '__main__':
    main()
