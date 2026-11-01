#!/bin/bash
set -euo pipefail
umask 0007
test "$(id -u)" != 0
test -f .runner
test -f .credentials

# Registration and work survive image replacement; two containers must not share them.
exec 9>/var/lib/v8-ci-worker/.docker-runner.lock
flock -n 9 || { echo 'Another Docker runner owns this worker home' >&2; exit 1; }
cp -a --no-preserve=ownership /home/runner/bin /home/runner/externals .
cp --preserve=mode,timestamps /home/runner/*.sh /home/runner/*.template .
printf 'Official GitHub Actions Runner version: %s\n' "$(./bin/Runner.Listener --version)"
exec ./run.sh
