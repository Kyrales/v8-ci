#!/usr/bin/env bash
set -euo pipefail
umask 077
test "$(hostname)" = dockerman
test "$(id -u)" = 0
cd /srv/v8-ci-gitlab/work/sonar-acceptance-20261026
test ! -e checkout
test ! -e analysis-token.json
chmod 755 v8-ci
cp acceptance-linux.py docker-observer
chmod 700 docker-observer
umask 022
git clone --branch develop project.bundle checkout
umask 077
python3 - <<'PY'
import json
from pathlib import Path
root = Path.cwd()
(root / 'policy.json').write_text(json.dumps({'allowed_env':['SONAR_TOKEN'], 'mount_roots':[str(root / 'checkout')]}))
PY
docker pull sonarsource/sonar-scanner-cli:12.3.0.4285_8.1.0@sha256:47956b669bf486bdad919e1cbd0533223515aa0b6d1d31763e5a3754942df6d7
curl --fail-with-body --silent --show-error --max-time 30 --config /srv/sonarqube/.admin-curl.cfg \
  --request POST http://192.168.1.59:9000/api/projects/create \
  --data-urlencode project=v8_ci_gitlab --data-urlencode name=v8_ci_gitlab \
  --data-urlencode mainBranch=develop --data-urlencode visibility=private --output project-created.json
curl --fail-with-body --silent --show-error --max-time 30 --config /srv/sonarqube/.admin-curl.cfg \
  --request POST http://192.168.1.59:9000/api/user_tokens/generate \
  --data-urlencode name=v8-ci-acceptance-20261026 --data-urlencode type=PROJECT_ANALYSIS_TOKEN \
  --data-urlencode projectKey=v8_ci_gitlab --data-urlencode expirationDate=2027-01-24 --output analysis-token.json
chmod 600 analysis-token.json
python3 acceptance-linux.py
exit 0
