"""Prepare a shared observe config locally without printing installed secrets."""
import argparse
import copy
import json
import os
from pathlib import Path

V8 = 'Kyrales/v8-ci'
MERILO = 'Kyrales/Merilo_1C'


class PreparationError(ValueError):
    pass


def prepare(existing, example, *, v8_uid=997, merilo_uid=1107, controller_uid=999,
            merilo_runner='merilo-linux-homelander'):
    uids = (v8_uid, merilo_uid, controller_uid)
    if any(type(uid) is not int or uid <= 0 for uid in uids) or len(set(uids)) != 3:
        raise PreparationError('distinct-positive-uids-required')
    result = copy.deepcopy(existing)
    github = result.get('github')
    if (not isinstance(github, dict) or 'repositories' in github
            or github.get('repository', V8) != V8
            or not isinstance(github.get('jobs'), dict) or not github['jobs']):
        raise PreparationError('legacy-v8-ci-job-map-required')
    runner = result.get('linux_runner_name')
    if not isinstance(runner, str) or not runner or not merilo_runner or runner == merilo_runner:
        raise PreparationError('distinct-runner-names-required')
    # This file is an installed-controller candidate, never a replacement for
    # existing secrets, VM settings, state/socket paths or trust configuration.
    v8 = dict(jobs=copy.deepcopy(github['jobs']))
    if 'trusted_dispatch_branches' in github:
        v8['trusted_dispatch_branches'] = copy.deepcopy(github['trusted_dispatch_branches'])
    try:
        repositories = example['github']['repositories']
        if set(repositories) != {V8, MERILO}:
            raise PreparationError('explicit-two-repository-example-required')
        merilo = copy.deepcopy(repositories[MERILO])
        if not isinstance(merilo['jobs'], dict) or not merilo['jobs']:
            raise PreparationError('merilo-job-map-required')
    except (KeyError, TypeError):
        raise PreparationError('invalid-shared-example') from None
    github['repositories'] = {V8: v8, MERILO: merilo}
    result['workers'] = {V8: dict(uid=v8_uid, runner_name=runner),
                         MERILO: dict(uid=merilo_uid, runner_name=merilo_runner)}
    result['controller_uid'] = controller_uid
    result['mode'] = 'observe'
    return result


def write_candidate(path, value):
    # O_EXCL also rejects existing symlinks. No automatic directory creation and
    # no overwrite: the caller must select an explicit new review output.
    fd = os.open(path, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600)
    with os.fdopen(fd, 'w', encoding='utf-8', newline='\n') as stream:
        json.dump(value, stream, indent=2)
        stream.write('\n')
        stream.flush()
        os.fsync(stream.fileno())


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--existing', required=True, type=Path)
    parser.add_argument('--output', required=True, type=Path)
    parser.add_argument('--example', type=Path,
                        default=Path(__file__).with_name('shared-controller.example.json'))
    parser.add_argument('--v8-uid', type=int, default=997)
    parser.add_argument('--merilo-uid', type=int, default=1107)
    parser.add_argument('--controller-uid', type=int, default=999)
    parser.add_argument('--merilo-runner', default='merilo-linux-homelander')
    args = parser.parse_args()
    try:
        existing = json.loads(args.existing.read_text(encoding='utf-8'))
        example = json.loads(args.example.read_text(encoding='utf-8'))
        candidate = prepare(existing, example, v8_uid=args.v8_uid, merilo_uid=args.merilo_uid,
                            controller_uid=args.controller_uid, merilo_runner=args.merilo_runner)
        write_candidate(args.output, candidate)
    except (OSError, ValueError, TypeError):
        parser.exit(1, 'Configuration preparation failed; input/output were not deployed.\n')
    print('Prepared observe configuration; no deployment performed.')


if __name__ == '__main__':
    main()
