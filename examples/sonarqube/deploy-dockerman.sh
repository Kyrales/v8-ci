#!/usr/bin/env bash
set -euo pipefail
umask 077
cd /srv/sonarqube
test "$(hostname)" = dockerman
test "$(id -u)" = 0
test -f compose.yaml
test ! -e .env

password=$(openssl rand -hex 32)
printf 'SONAR_BIND_IP=192.168.1.59\nPOSTGRES_PASSWORD=%s\n' "$password" > .env
unset password
chmod 600 .env

curl --fail --location --silent --show-error --retry 3 --connect-timeout 15 --max-time 300 \
  https://github.com/1c-syntax/sonar-bsl-plugin-community/releases/download/v1.20.0/sonar-communitybsl-plugin-1.20.0.jar \
  --output sonar-communitybsl-plugin-1.20.0.jar.part
printf '%s  %s\n' 595f741afd49bc7f1869b3f82f623821d519cecb399c56f154e55ea83dc7057b sonar-communitybsl-plugin-1.20.0.jar.part | sha256sum --check --status
mv sonar-communitybsl-plugin-1.20.0.jar.part sonar-communitybsl-plugin-1.20.0.jar
chmod 644 sonar-communitybsl-plugin-1.20.0.jar

docker compose config --quiet
docker compose pull
docker compose create
# The stopped container has initialized its named extensions volume from the image.
# Copy only the extra plugin; retain the bundled Community Branch Plugin.
docker compose cp sonar-communitybsl-plugin-1.20.0.jar sonarqube:/opt/sonarqube/extensions/plugins/sonar-communitybsl-plugin-1.20.0.jar
docker compose up -d --wait --wait-timeout 600

# Fresh instance only. Keep the new password out of argv and command output.
{ printf 'Aa1!'; openssl rand -hex 32 | tr -d '\n'; } > .admin-password
printf 'user = "admin:admin"\n' > .bootstrap-curl.cfg
curl --fail --silent --show-error --connect-timeout 10 --max-time 60 \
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
  http://192.168.1.59:9000/api/system/status
printf '\n'
curl --fail --silent --show-error --connect-timeout 10 --max-time 30 \
  --config .admin-curl.cfg http://192.168.1.59:9000/api/plugins/installed
printf '\nAdmin password: protected file /srv/sonarqube/.admin-password (not printed).\n'
