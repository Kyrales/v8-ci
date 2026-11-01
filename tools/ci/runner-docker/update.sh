#!/bin/bash
# Run as an administrator on homelander, with no workflows being started.
set -euo pipefail
test "$(hostname)" = homelander
test "$(id -u)" = 0
cd /opt/v8-ci-runner-docker
exec 9>.update.lock
flock -n 9 || { echo 'An update is already running' >&2; exit 1; }

check_idle() {
    if pgrep -u v8-ci-worker -f '/bin/Runner.Worker' >/dev/null; then
        echo 'Runner is busy; wait for workflows to finish' >&2
        return 1
    fi
    python3 /opt/v8-ci-infra/controller.py status | python3 -c '
import json, sys
s = json.load(sys.stdin)
assert s["complete"] and not s["leases"] and not s["session"], "Controller is busy or uncertain"
assert s["phase"] in ("OFF", "IDLE"), "Controller is not idle"
'
}

check_idle
previous=$(docker inspect github-runner --format '{{.Image}}')
docker image tag "$previous" local/github-runner:previous
# Pull the official latest runner base and refresh build dependencies.
docker compose build --pull --no-cache runner
check_idle
rollback() {
    result=$?
    if [ "$result" -ne 0 ]; then
        docker compose stop runner
        docker image tag local/github-runner:previous local/github-runner:latest
        docker compose up -d --no-build runner
        echo 'Update failed; previous image restored' >&2
    fi
    exit "$result"
}
trap rollback EXIT
docker compose up -d --no-build --force-recreate runner
for attempt in $(seq 1 60); do
    if [ "$(docker inspect github-runner --format '{{.State.Health.Status}}')" = healthy ]; then
        docker exec github-runner ./bin/Runner.Listener --version
        trap - EXIT
        exit 0
    fi
    sleep 2
done
echo 'Runner did not become healthy' >&2
exit 1
