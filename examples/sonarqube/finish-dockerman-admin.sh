#!/usr/bin/env bash
# Resume only the admin bootstrap after a rejected fresh-install password.
set -euo pipefail
umask 077
test "$(hostname)" = dockerman
test "$(id -u)" = 0
cd /srv/sonarqube
test -f .bootstrap-curl.cfg
test ! -e .admin-curl.cfg
{ printf 'Aa1!'; openssl rand -hex 32 | tr -d '\n'; } > .admin-password
curl --fail-with-body --silent --show-error --connect-timeout 10 --max-time 60 \
  --config .bootstrap-curl.cfg --request POST http://192.168.1.59:9000/api/users/change_password \
  --data-urlencode login=admin --data-urlencode previousPassword=admin \
  --data-urlencode password@.admin-password --output /dev/null
{
  printf 'user = "admin:'
  cat .admin-password
  printf '"\n'
} > .admin-curl.cfg
rm -- .bootstrap-curl.cfg
chmod 600 .admin-password .admin-curl.cfg
docker compose ps
curl --fail --silent --show-error --connect-timeout 10 --max-time 30 \
  --config .admin-curl.cfg http://192.168.1.59:9000/api/authentication/validate
printf '\n'
curl --fail --silent --show-error --connect-timeout 10 --max-time 30 \
  --config .admin-curl.cfg http://192.168.1.59:9000/api/plugins/installed
printf '\nAdmin password: protected file /srv/sonarqube/.admin-password (not printed).\n'
exit 0
