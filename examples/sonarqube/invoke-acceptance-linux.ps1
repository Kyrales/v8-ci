[CmdletBinding()]
param([switch]$PrepareOnly, [switch]$Execute)
$ErrorActionPreference = 'Stop'
if ($PrepareOnly -eq $Execute) { throw 'Choose exactly one of -PrepareOnly or -Execute.' }
$repo = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$prepared = Join-Path $repo '.superpowers/sdd/2026-10-26-sonarqube/linux-acceptance-package'
$archive = Join-Path $prepared 'package.tar.gz'
if ($PrepareOnly) {
    New-Item -ItemType Directory -Force -Path $prepared | Out-Null
    Copy-Item (Join-Path $repo 'build/release/linux/musl/v8-ci') (Join-Path $prepared 'v8-ci')
    Copy-Item (Join-Path $PSScriptRoot 'acceptance-linux.py') $prepared
    Copy-Item (Join-Path $PSScriptRoot 'acceptance-linux.sh') $prepared
    & git -C 'F:/1C/Projects/v8_ci_gitlab' bundle create (Join-Path $prepared 'project.bundle') develop
    if ($LASTEXITCODE -ne 0) { throw 'Git bundle failed' }
    & tar.exe -czf $archive -C $prepared v8-ci project.bundle acceptance-linux.py acceptance-linux.sh
    if ($LASTEXITCODE -ne 0) { throw 'Acceptance archive failed' }
    $manifest = @{ archive_sha256=(Get-FileHash $archive -Algorithm SHA256).Hash.ToLowerInvariant(); source_commit=(& git -C 'F:/1C/Projects/v8_ci_gitlab' rev-parse develop); binary_sha256=(Get-FileHash (Join-Path $prepared 'v8-ci')).Hash; cli_source_commit=(& git -C $repo rev-parse HEAD) }
    $manifest | ConvertTo-Json | Set-Content (Join-Path $prepared 'manifest.json')
    $manifest | ConvertTo-Json
    exit 0
}
if (-not (Test-Path -LiteralPath 'C:/Users/Oleg/.ssh/docker/ssh_dockerman')) { throw 'Configured SSH identity missing.' }
$manifest = Get-Content -Raw (Join-Path $prepared 'manifest.json') | ConvertFrom-Json
if ((Get-FileHash $archive).Hash.ToLowerInvariant() -ne $manifest.archive_sha256) { throw 'Prepared archive changed.' }
$packet = [Convert]::ToBase64String([IO.File]::ReadAllBytes($archive), [Base64FormattingOptions]::InsertLineBreaks)
$payload = @'
set -euo pipefail
umask 077
test "$(hostname)" = dockerman
test "$(id -u)" = 0
test ! -e /srv/v8-ci-gitlab/work/sonar-acceptance-20261026
mkdir -m 700 /srv/v8-ci-gitlab/work/sonar-acceptance-20261026
cd /srv/v8-ci-gitlab/work/sonar-acceptance-20261026
base64 --decode > package.tar.gz <<'V8_CI_ACCEPTANCE_PACKET'
'@
$payload += "`n$packet`nV8_CI_ACCEPTANCE_PACKET`n"
$payload += "printf '%s  package.tar.gz\n' '" + $manifest.archive_sha256 + "' | sha256sum --check --status`n"
$payload += "tar -xzf package.tar.gz`nbash acceptance-linux.sh`nexit 0`n"
$payload = $payload.Replace("`r`n", "`n")
$payload | & 'C:\WINDOWS\System32\OpenSSH\ssh.exe' -F NUL -T -o BatchMode=yes -o StrictHostKeyChecking=yes -o IdentitiesOnly=yes -o IdentityAgent=none -o PreferredAuthentications=publickey -o GlobalKnownHostsFile=NUL -o 'UserKnownHostsFile=C:/Users/Oleg/.codex/skills/docker/references/known_hosts' -o UpdateHostKeys=no -o ConnectTimeout=10 -i 'C:\Users\Oleg\.ssh\docker\ssh_dockerman' 'root@192.168.1.59' 'bash -se'
if ($LASTEXITCODE -ne 0) { throw "Acceptance stopped with SSH exit $LASTEXITCODE. Inspect before further mutations." }
