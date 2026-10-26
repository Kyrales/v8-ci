[CmdletBinding()]
param([switch]$PrepareOnly, [switch]$Execute)
$ErrorActionPreference = 'Stop'
if ($PrepareOnly -eq $Execute) { throw 'Choose exactly one of -PrepareOnly or -Execute.' }
$repo = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$prepared = Join-Path $repo '.superpowers/sdd/2026-10-26-sonarqube/linux-acceptance-resume'
$archive = Join-Path $prepared 'resume.tar.gz'
if ($PrepareOnly) {
    New-Item -ItemType Directory -Force -Path $prepared | Out-Null
    Copy-Item (Join-Path $repo 'build/release/linux/musl/v8-ci') (Join-Path $prepared 'v8-ci')
    Copy-Item (Join-Path $PSScriptRoot 'acceptance-linux.py') $prepared
    & tar.exe -czf $archive -C $prepared v8-ci acceptance-linux.py
    if ($LASTEXITCODE -ne 0) { throw 'Resume archive failed' }
    @{ archive_sha256=(Get-FileHash $archive).Hash.ToLowerInvariant(); cli_source_commit=(& git -C $repo rev-parse HEAD); binary_sha256=(Get-FileHash (Join-Path $prepared 'v8-ci')).Hash } |
        ConvertTo-Json | Set-Content (Join-Path $prepared 'manifest.json')
    Get-Content (Join-Path $prepared 'manifest.json')
    exit 0
}
$manifest = Get-Content -Raw (Join-Path $prepared 'manifest.json') | ConvertFrom-Json
if ((Get-FileHash $archive).Hash.ToLowerInvariant() -ne $manifest.archive_sha256) { throw 'Prepared archive changed.' }
$packet = [Convert]::ToBase64String([IO.File]::ReadAllBytes($archive), [Base64FormattingOptions]::InsertLineBreaks)
$payload = @'
set -euo pipefail
umask 077
test "$(hostname)" = dockerman
test "$(id -u)" = 0
cd /srv/v8-ci-gitlab/work/sonar-acceptance-20261026
test -f analysis-token.json
test -f acceptance-linux.py
test "$(git -C checkout rev-parse HEAD)" = c67d978e2abda1dd7b3ad6d4de8dc2e662b6c37d
base64 --decode > resume.tar.gz <<'V8_CI_RESUME_PACKET'
'@
$payload += "`n$packet`nV8_CI_RESUME_PACKET`n"
$payload += "printf '%s  resume.tar.gz\n' '" + $manifest.archive_sha256 + "' | sha256sum --check --status`n"
$payload += "tar -xzf resume.tar.gz`nchmod 755 v8-ci`ncp acceptance-linux.py docker-observer`nchmod 700 docker-observer`npython3 acceptance-linux.py`nexit 0`n"
$payload = $payload.Replace("`r`n", "`n")
$payload | & 'C:\WINDOWS\System32\OpenSSH\ssh.exe' -F NUL -T -o BatchMode=yes -o StrictHostKeyChecking=yes -o IdentitiesOnly=yes -o IdentityAgent=none -o PreferredAuthentications=publickey -o GlobalKnownHostsFile=NUL -o 'UserKnownHostsFile=C:/Users/Oleg/.codex/skills/docker/references/known_hosts' -o UpdateHostKeys=no -o ConnectTimeout=10 -i 'C:\Users\Oleg\.ssh\docker\ssh_dockerman' 'root@192.168.1.59' 'bash -se'
if ($LASTEXITCODE -ne 0) { throw "Acceptance stopped with SSH exit $LASTEXITCODE. Inspect before further mutations." }
