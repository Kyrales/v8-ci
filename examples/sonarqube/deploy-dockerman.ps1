$ErrorActionPreference = 'Stop'
$compose = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'compose.yaml'))
$install = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'deploy-dockerman.sh'))
if (-not (Test-Path -LiteralPath 'C:\Users\Oleg\.ssh\docker\ssh_dockerman')) { throw 'Configured SSH identity is missing.' }
$preamble = @'
set -euo pipefail
umask 077
test "$(hostname)" = dockerman
test "$(id -u)" = 0
test ! -e /srv/sonarqube
containers=$(docker ps -aq --filter label=com.docker.compose.project=sonarqube)
volumes=$(docker volume ls -q --filter label=com.docker.compose.project=sonarqube)
test -z "$containers"
test -z "$volumes"
install -d -m 700 /srv/sonarqube
cat > /srv/sonarqube/compose.yaml <<'V8_CI_SONAR_COMPOSE'
'@
$payload = ($preamble + "`n" + $compose.TrimEnd() + "`nV8_CI_SONAR_COMPOSE`n" + $install + "`nexit 0`n").Replace("`r`n", "`n")
$payload | & 'C:\WINDOWS\System32\OpenSSH\ssh.exe' -F NUL -T -o BatchMode=yes -o StrictHostKeyChecking=yes -o IdentitiesOnly=yes -o IdentityAgent=none -o PreferredAuthentications=publickey -o GlobalKnownHostsFile=NUL -o 'UserKnownHostsFile=C:/Users/Oleg/.codex/skills/docker/references/known_hosts' -o UpdateHostKeys=no -o ConnectTimeout=10 -i 'C:\Users\Oleg\.ssh\docker\ssh_dockerman' 'root@192.168.1.59' 'bash -se'
if ($LASTEXITCODE -ne 0) { throw "SonarQube deployment stopped: SSH exit $LASTEXITCODE. Inspect state before further mutations." }
