#!/usr/bin/env python3
"""Operator acceptance on a dedicated checkout; never run on a developer checkout."""
import json
import os
from pathlib import Path
import subprocess
import sys
import time

ROOT = Path(__file__).resolve().parent
DOCKER = '/usr/bin/docker'

def wrapper():
    args = sys.argv[1:]
    token = json.loads((ROOT / 'analysis-token.json').read_text())['token']
    scanner = '/opt/sonar-scanner/bin/sonar-scanner' in args
    source = next((a for a in args if a.startswith('type=') and 'target=/usr/src,' in a), '')
    record = {'scanner': scanner, 'token_in_args': bool(token and any(token in a for a in args)),
              'transport': 'mount' if source.startswith('type=bind,') else 'copy' if source else None,
              'source_copy': any(':/v8-ci-sonar-source/' in a for a in args),
              'state_mask': any('target=/usr/src/build/v8-ci,' in a and 'readonly' in a for a in args)}
    with (ROOT / 'docker-observed.jsonl').open('a') as output:
        output.write(json.dumps(record) + '\n')
    if scanner:
        (ROOT / 'scanner-name').write_text(args[args.index('--name') + 1])
    if 'start' in args and (ROOT / 'delay-scanner').exists() and (ROOT / 'scanner-name').exists():
        if args[-1] == (ROOT / 'scanner-name').read_text():
            (ROOT / 'delay-entered').touch()
            time.sleep(90)
    if 'start' in args and (ROOT / 'scanner-name').exists() and args[-1] == (ROOT / 'scanner-name').read_text():
        process = subprocess.Popen([DOCKER, *args])
        observed = leaked = False
        top_codes = set()
        prefix = args[:args.index('start')]
        while process.poll() is None:
            probe = subprocess.run([DOCKER, *prefix, 'top', args[-1]],
                                   stdout=subprocess.PIPE, stderr=subprocess.DEVNULL)
            top_codes.add(probe.returncode)
            top = probe.stdout
            observed |= b'java' in top
            leaked |= bool(token and token.encode() in top)
            time.sleep(.2)
        with (ROOT / 'docker-observed.jsonl').open('a') as output:
            output.write(json.dumps({'scanner': False, 'token_in_args': False,
                                     'jvm_observed': observed, 'token_in_jvm_args': leaked,
                                     'top_exit_codes': sorted(top_codes)}) + '\n')
        return process.wait()
    return subprocess.call([DOCKER, *args])

def api(path):
    data = subprocess.check_output(['curl', '--fail', '--silent', '--show-error', '--max-time', '30',
        '--config', '/srv/sonarqube/.admin-curl.cfg', 'http://192.168.1.59:9000/' + path])
    return json.loads(data)

def execute(name, original, transport='auto', expect_success=True, delayed=False, cancel=False):
    config = ROOT / 'checkout/v8ci.yaml'
    text = original.replace('transport: auto', 'transport: ' + transport)
    if delayed:
        text = text.replace('timeout: 10m', 'timeout: 120s' if cancel else 'timeout: 15s')
    config.write_text(text)
    for filename in ['docker-observed.jsonl', 'scanner-name', 'delay-entered', 'delay-scanner']:
        (ROOT / filename).unlink(missing_ok=True)
    if delayed:
        (ROOT / 'delay-scanner').touch()
    runs = ROOT / 'checkout/build/v8-ci'
    before = set(runs.iterdir()) if runs.exists() else set()
    command = [str(ROOT / 'v8-ci'), '--config', str(config), '--policy', str(ROOT / 'policy.json'),
               '--gui-events', '--gui-control', 'run', 'ci-linux', '--profile', 'file', '--only-stage', 'sonar.scan']
    with (ROOT / (name + '.log')).open('w') as log:
        process = subprocess.Popen(command, stdin=subprocess.PIPE, stdout=log, stderr=log, env=os.environ.copy())
        if delayed:
            deadline = time.monotonic() + 45
            while not (ROOT / 'delay-entered').exists() and process.poll() is None and time.monotonic() < deadline:
                time.sleep(.1)
            assert (ROOT / 'delay-entered').exists(), 'controlled probe never reached created scanner'
            if cancel:
                process.stdin.write(b'{"protocol":1,"command":"cancel"}\n')
                process.stdin.flush()
        code = process.wait(timeout=720)
    assert (code == 0) == expect_success, 'unexpected exit in ' + name + '; inspect protected log'
    if cancel:
        assert code == 130, 'cancellation lost exit 130'
    after = set(runs.iterdir()) - before
    assert len(after) == 1, 'expected exactly one new run'
    run = after.pop()
    result_file = run / 'results/sonar/sonar.scan/result.json'
    result = json.loads(result_file.read_text()) if result_file.exists() else None
    if expect_success:
        assert result and result['status'] == 'submitted'
    else:
        assert not result or result['status'] == 'failed'
    owned = run / 'sonar-resources.json'
    if owned.exists():
        state = json.loads(owned.read_text())
        assert state['cleanup'] == 'clean', 'cleanup requires reconciliation'
        for command in [[DOCKER, 'ps', '-aq'], [DOCKER, 'volume', 'ls', '-q']]:
            left = subprocess.check_output([*command, '--filter', 'label=io.v8-ci.sonar.owner=' + state['nonce']])
            assert not left.strip(), 'owned resources remain'
    observations = [json.loads(line) for line in (ROOT / 'docker-observed.jsonl').read_text().splitlines()] if (ROOT / 'docker-observed.jsonl').exists() else []
    assert not any(r['token_in_args'] for r in observations), 'token appeared in Docker argv'
    assert not any(r.get('token_in_jvm_args') for r in observations), 'token appeared in JVM argv'
    assert os.environ['SONAR_TOKEN'] not in (ROOT / (name + '.log')).read_text(), 'token appeared in log'
    scans = [r for r in observations if r['scanner']]
    if expect_success:
        assert any(r.get('jvm_observed') for r in observations), 'no actual JVM observed'
        expected = 'mount' if name == 'linux-mount' else 'copy'
        assert len(scans) == 1 and scans[0]['transport'] == expected
        if expected == 'mount':
            assert scans[0]['state_mask'] and not any(r.get('source_copy') for r in observations)
    entry = {'case': name, 'exit': code, 'run_root': str(run), 'result': result,
             'observed': observations, 'commit': subprocess.check_output(['git', '-C', str(config.parent), 'rev-parse', 'HEAD']).decode().strip()}
    (ROOT / (name + '.json')).write_text(json.dumps(entry, indent=2))
    print(json.dumps({'case': name, 'exit': code, 'result': result}), flush=True)
    return result

def main():
    assert str(ROOT) == '/srv/v8-ci-gitlab/work/sonar-acceptance-20261026'
    os.environ['SONAR_TOKEN'] = json.loads((ROOT / 'analysis-token.json').read_text())['token']
    os.environ['V8_CI_DOCKER'] = str(ROOT / 'docker-observer')
    os.environ['CI_COMMIT_BRANCH'] = 'develop'
    config = ROOT / 'checkout/v8ci.yaml'
    original = config.read_text()
    template = config.parent / 'tools/ci/.env.example'
    template_backup = template.read_bytes()
    template.unlink()
    build = config.parent / 'build'
    build.mkdir(exist_ok=True)
    build_mode = build.stat().st_mode & 0o777
    build.chmod(0o755)
    try:
        result = execute('linux-mount', original)
        from urllib.parse import urlencode
        task = result['submission']['ce_task_id']
        deadline = time.monotonic() + 300
        while True:
            status = api('api/ce/task?' + urlencode({'id': task}))['task']
            if status['status'] in ['SUCCESS', 'FAILED', 'CANCELED']:
                break
            assert time.monotonic() < deadline, 'server processing timed out'
            time.sleep(2)
        assert status['status'] == 'SUCCESS', 'server rejected analysis'
        (ROOT / 'server-task.json').write_text(json.dumps(status, indent=2))
        measures = api('api/measures/component?' + urlencode({'component': 'v8_ci_gitlab', 'branch': 'develop', 'metricKeys': 'ncloc,files,violations'}))
        assert any(m['metric'] == 'ncloc' and int(m['value']) > 0 for m in measures['component']['measures'])
        (ROOT / 'server-measures.json').write_text(json.dumps(measures, indent=2))
        execute('linux-copy', original, 'copy')
        (config.parent / '.env').write_text('ACCEPTANCE_CANARY=excluded\n')
        execute('linux-auto-excluded', original)
        execute('linux-forced-mount-excluded', original, 'mount', False)
        (config.parent / '.env').unlink()
        execute('linux-timeout', original, expect_success=False, delayed=True)
        execute('linux-cancel', original, expect_success=False, delayed=True, cancel=True)
        execute('linux-retry', original, 'copy')
    finally:
        build.chmod(build_mode)
        template.write_bytes(template_backup)
        config.write_text(original)
        (config.parent / '.env').unlink(missing_ok=True)
        (ROOT / 'delay-scanner').unlink(missing_ok=True)

if __name__ == '__main__':
    sys.exit(wrapper() if Path(sys.argv[0]).name == 'docker-observer' else main())
